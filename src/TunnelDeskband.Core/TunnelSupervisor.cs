using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace TunnelDeskband.Core;

public enum TunnelState { Idle, Connecting, Running, RetryWaiting }

public sealed record TunnelSnapshot(string Alias, TunnelState State, string? Detail = null);

public sealed class TunnelSupervisor(string sshExecutable) : IAsyncDisposable
{
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StableRun = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StderrDrainGrace = TimeSpan.FromMilliseconds(250);
    private const int MaximumRetrySeconds = 30;
    private const int StderrLimit = 4096;

    private readonly string _sshExecutable = string.IsNullOrWhiteSpace(sshExecutable)
        ? throw new ArgumentException("SSH 실행 파일을 지정해야 합니다.", nameof(sshExecutable))
        : sshExecutable;
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<TunnelSnapshot> _snapshots = new();
    private bool _publishing;
    private Task? _disposeTask;

    /// <summary>Delivers ordered snapshots on a thread-pool thread.</summary>
    public event Action<TunnelSnapshot>? Changed;

    public void Start(SshProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string alias = profile.Alias;
        if (string.IsNullOrEmpty(alias) || !(char.IsAsciiLetterOrDigit(alias[0]) || alias[0] == '_') ||
            alias.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
        {
            throw new ArgumentException("SSH 프로필의 별칭이 올바르지 않습니다.", nameof(profile));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
            if (_sessions.TryGetValue(alias, out var current) && !current.StopRequested.Task.IsCompleted)
                return;

            var session = new Session(alias, CreateStartInfo(profile));
            _sessions[alias] = session;
            // A restart requested during Stop must wait for the previous process to be reaped.
            session.Completion = Task.Run(() => SuperviseAsync(session, current?.Completion ?? Task.CompletedTask));
        }
    }

    public Task StopAsync(string alias)
    {
        ArgumentNullException.ThrowIfNull(alias);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(alias, out var session))
                return Task.CompletedTask;

            session.StopRequested.TrySetResult();
            return session.Completion;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                var completions = new List<Task>(_sessions.Count);
                foreach (var session in _sessions.Values)
                {
                    session.StopRequested.TrySetResult();
                    completions.Add(session.Completion);
                }

                _disposeTask = Task.WhenAll(completions);
            }

            return new ValueTask(_disposeTask);
        }
    }

    private ProcessStartInfo CreateStartInfo(SshProfile profile)
    {
        var startInfo = new ProcessStartInfo(_sshExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };

        // OpenSSH resolves the host, authentication, proxies, and forwards from this config.
        string[] arguments =
        [
            "-N", "-T", "-F", Path.GetFullPath(profile.ConfigPath),
            "-o", "BatchMode=yes",
            "-o", "ExitOnForwardFailure=yes",
            "-o", "StrictHostKeyChecking=yes",
            "-o", "ServerAliveInterval=15",
            "-o", "ServerAliveCountMax=3",
            "-o", "ConnectTimeout=10",
            "-o", "ControlMaster=no",
            "-o", "ControlPath=none",
            "-o", "ControlPersist=no",
            "-o", "ForkAfterAuthentication=no",
            "-o", "PermitLocalCommand=no",
            "--",
            profile.Alias,
        ];

        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        return startInfo;
    }

    private async Task SuperviseAsync(Session session, Task previous)
    {
        Task stopRequested = session.StopRequested.Task;
        int retrySeconds = 1;
        try
        {
            await previous.ConfigureAwait(false);
            while (PublishActive(session, TunnelState.Connecting))
            {
                var (failure, stable) = await RunAttemptAsync(session, stopRequested).ConfigureAwait(false);
                if (stable)
                    retrySeconds = 1;

                if (!PublishActive(session, TunnelState.RetryWaiting, $"{failure}\n{retrySeconds}초 후 다시 연결합니다."))
                    return;

                using var retryTimer = new CancellationTokenSource();
                Task delay = Task.Delay(TimeSpan.FromSeconds(retrySeconds), retryTimer.Token);
                if (await Task.WhenAny(delay, stopRequested).ConfigureAwait(false) == stopRequested)
                {
                    retryTimer.Cancel();
                    return;
                }

                retrySeconds = Math.Min(retrySeconds * 2, MaximumRetrySeconds);
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_sessions[session.Alias] == session)
                {
                    _sessions.Remove(session.Alias);
                    EnqueueSnapshot(new TunnelSnapshot(session.Alias, TunnelState.Idle));
                }
            }
        }
    }

    private async Task<(string? Failure, bool Stable)> RunAttemptAsync(Session session, Task stopRequested)
    {
        using var process = new Process { StartInfo = session.StartInfo };
        try
        {
            if (stopRequested.IsCompleted)
                return (null, false);

            if (!process.Start())
                return ("SSH 실행 파일을 시작하지 못했습니다.", false);
        }
        catch (Win32Exception ex)
        {
            return ($"SSH를 시작하지 못했습니다. {ex.Message}", false);
        }

        long startedAt = Stopwatch.GetTimestamp();
        using var stderrCancellation = new CancellationTokenSource();
        StreamReader? stderr = null;
        try
        {
            var tail = new StringBuilder(StderrLimit);
            stderr = process.StandardError;
            Task drain = ReadStderrAsync(stderr, tail, stderrCancellation.Token);
            process.StandardInput.Close();
            Task exited = process.WaitForExitAsync();
            using (var graceTimer = new CancellationTokenSource())
            {
                Task grace = Task.Delay(StartupGrace, graceTimer.Token);
                Task first = await Task.WhenAny(exited, stopRequested, grace).ConfigureAwait(false);
                graceTimer.Cancel();
                if (first == grace && !process.HasExited)
                    PublishActive(session, TunnelState.Running);
            }

            if (await Task.WhenAny(exited, stopRequested).ConfigureAwait(false) == stopRequested)
                return (null, false);

            await exited.ConfigureAwait(false);
            bool stable = Stopwatch.GetElapsedTime(startedAt) >= StableRun;
            try
            {
                // A proxy subprocess may still hold the stderr pipe open after SSH exits.
                await drain.WaitAsync(StderrDrainGrace).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            string diagnostic;
            lock (tail)
                diagnostic = tail.ToString().Trim();

            string failure = $"SSH가 종료되었습니다 (종료 코드 {process.ExitCode}).";
            if (diagnostic.Length != 0)
                failure = $"{failure}\n{diagnostic}";

            return (failure, stable);
        }
        finally
        {
            stderrCancellation.Cancel();
            try
            {
                await StopProcessAsync(process).ConfigureAwait(false);
            }
            finally
            {
                stderr?.Dispose();
            }
        }
    }

    private static async Task ReadStderrAsync(StreamReader reader, StringBuilder tail, CancellationToken cancellationToken)
    {
        var buffer = new char[1024];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
            {
                lock (tail)
                {
                    int overflow = tail.Length + count - StderrLimit;
                    if (overflow > 0)
                        tail.Remove(0, overflow);

                    tail.Append(buffer, 0, count);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Keep the text already read if a pipe is closed during cleanup.
        }
    }

    private static async Task StopProcessAsync(Process process)
    {
        if (process.HasExited)
            return;

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when ((ex is InvalidOperationException or Win32Exception) && process.HasExited)
        {
            // SSH exited between the liveness check and Kill.
        }

        await process.WaitForExitAsync().ConfigureAwait(false);
    }

    private bool PublishActive(Session session, TunnelState state, string? detail = null)
    {
        lock (_gate)
        {
            if (session.StopRequested.Task.IsCompleted)
                return false;

            EnqueueSnapshot(new TunnelSnapshot(session.Alias, state, detail));
            return true;
        }
    }

    // Called under _gate. User code runs outside the gate and outside the supervised task.
    private void EnqueueSnapshot(TunnelSnapshot snapshot)
    {
        _snapshots.Enqueue(snapshot);
        if (!_publishing)
        {
            _publishing = true;
            _ = Task.Run(PublishSnapshots);
        }
    }

    private void PublishSnapshots()
    {
        while (true)
        {
            TunnelSnapshot snapshot;
            lock (_gate)
            {
                if (_snapshots.Count == 0)
                {
                    _publishing = false;
                    return;
                }

                snapshot = _snapshots.Dequeue();
            }

            if (Changed is { } subscribers)
            {
                foreach (Action<TunnelSnapshot> subscriber in subscribers.GetInvocationList())
                {
                    try
                    {
                        subscriber(snapshot);
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceError("SSH 터널 상태 알림 처리 중 오류가 발생했습니다. {0}", ex);
                    }
                }
            }
        }
    }

    private sealed class Session(string alias, ProcessStartInfo startInfo)
    {
        public string Alias { get; } = alias;
        public ProcessStartInfo StartInfo { get; } = startInfo;
        public TaskCompletionSource StopRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion { get; set; } = Task.CompletedTask;
    }
}
