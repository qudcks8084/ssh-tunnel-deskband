using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using TunnelDeskband.Core;

namespace TunnelDeskband;

public sealed class MainViewModel : ObservableModel, IAsyncDisposable
{
    private static readonly string ConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
    private static readonly string SshExecutable = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly SshProfileCatalog _catalog = new(SshExecutable, ConfigPath);
    private readonly TunnelSupervisor _supervisor = new(SshExecutable);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly AsyncCommand _reloadCommand;
    private readonly AsyncCommand _connectCommand;
    private readonly AsyncCommand _disconnectCommand;
    private Task<SshCatalogResult>? _catalogLoad;
    private ProfileRow? _selectedProfile;
    private string _catalogStatus = "SSH 설정을 읽는 중입니다.";
    private bool _loading;
    private bool _disposed;

    public MainViewModel()
    {
        _reloadCommand = new AsyncCommand(ReloadAsync, () => !_loading && !_disposed);
        _connectCommand = new AsyncCommand(ConnectAsync, CanConnect);
        _disconnectCommand = new AsyncCommand(DisconnectAsync, CanDisconnect);
        _supervisor.Changed += OnSessionChanged;
    }

    public ObservableCollection<ProfileRow> Profiles { get; } = [];
    public ICommand ReloadCommand => _reloadCommand;
    public ICommand ConnectCommand => _connectCommand;
    public ICommand DisconnectCommand => _disconnectCommand;
    public string CatalogStatus { get => _catalogStatus; private set => Set(ref _catalogStatus, value); }

    public string Summary
    {
        get
        {
            var running = Profiles.Count(profile => profile.State == TunnelState.Running);
            var requested = Profiles.Count(profile => profile.State != TunnelState.Idle);
            return requested == running
                ? $"SSH 연결 {running}/{Profiles.Count}"
                : $"SSH 연결 {running}/{Profiles.Count} · 대기 {requested - running}";
        }
    }

    public ProfileRow? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (Set(ref _selectedProfile, value))
                UpdateCommands();
        }
    }

    public Task InitializeAsync() => ReloadAsync();

    private async Task ReloadAsync()
    {
        if (_loading || _disposed)
            return;

        _loading = true;
        UpdateCommands();
        CatalogStatus = "SSH 설정을 읽는 중입니다.";
        try
        {
            var token = _lifetime.Token;
            _catalogLoad = Task.Run(() => _catalog.LoadAsync(token), token);
            var result = await _catalogLoad;
            if (_disposed)
                return;

            ApplyCatalog(result);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error)
        {
            CatalogStatus = $"SSH 설정을 읽을 수 없습니다. {error.Message}";
        }
        finally
        {
            _catalogLoad = null;
            _loading = false;
            UpdateCommands();
        }
    }

    private void ApplyCatalog(SshCatalogResult result)
    {
        var selectedAlias = SelectedProfile?.Alias;
        var previous = Profiles.ToDictionary(row => row.Alias, StringComparer.OrdinalIgnoreCase);
        var rows = new List<ProfileRow>();
        foreach (var profile in result.Profiles)
        {
            var row = previous.Remove(profile.Alias, out var existing)
                ? existing
                : new ProfileRow(profile);
            row.SetProfile(profile);
            rows.Add(row);
        }
        foreach (var row in previous.Values.Where(row => row.State != TunnelState.Idle))
        {
            row.SetProfile(null);
            rows.Add(row);
        }

        Profiles.Clear();
        foreach (var row in rows)
            Profiles.Add(row);
        SelectedProfile = Profiles.FirstOrDefault(row =>
            string.Equals(row.Alias, selectedAlias, StringComparison.OrdinalIgnoreCase)) ?? Profiles.FirstOrDefault();

        CatalogStatus = result.Errors.Count > 0
            ? $"프로필 {result.Profiles.Count}개 · 읽기 오류 {result.Errors.Count}건\n{result.Errors[0]}"
            : result.Profiles.Count == 0
                ? "포트 포워딩이 설정된 SSH 별칭이 없습니다."
                : $"프로필 {result.Profiles.Count}개";
        Notify(nameof(Summary));
    }

    private bool CanConnect() => !_disposed && !_loading &&
        SelectedProfile is { State: TunnelState.Idle, Available: true, Stopping: false };

    private bool CanDisconnect() => !_disposed &&
        SelectedProfile is { State: not TunnelState.Idle, Stopping: false };

    private Task ConnectAsync()
    {
        if (CanConnect() && SelectedProfile is { } row)
        {
            row.SetSession(TunnelState.Connecting, null);
            UpdateSessionDisplay();
            try
            {
                _supervisor.Start(row.Profile);
            }
            catch (Exception error)
            {
                row.SetSession(TunnelState.Idle, error.Message);
                UpdateSessionDisplay();
            }
        }
        return Task.CompletedTask;
    }

    private async Task DisconnectAsync()
    {
        if (!CanDisconnect() || SelectedProfile is not { } row)
            return;

        row.Stopping = true;
        UpdateCommands();
        try
        {
            await _supervisor.StopAsync(row.Alias);
        }
        catch (Exception error)
        {
            row.Stopping = false;
            row.SetSession(row.State, error.Message);
            UpdateCommands();
        }
    }

    private void OnSessionChanged(TunnelSnapshot snapshot) =>
        _dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));

    private void ApplySnapshot(TunnelSnapshot snapshot)
    {
        if (_disposed)
            return;
        var row = Profiles.FirstOrDefault(profile =>
            string.Equals(profile.Alias, snapshot.Alias, StringComparison.OrdinalIgnoreCase));
        if (row is null || row.Stopping && snapshot.State != TunnelState.Idle)
            return;

        if (snapshot.State == TunnelState.Idle)
            row.Stopping = false;
        row.SetSession(snapshot.State, snapshot.Detail);
        if (!row.Available && snapshot.State == TunnelState.Idle)
        {
            var wasSelected = ReferenceEquals(row, SelectedProfile);
            Profiles.Remove(row);
            if (wasSelected)
                SelectedProfile = Profiles.FirstOrDefault();
        }
        UpdateSessionDisplay();
    }

    private void UpdateSessionDisplay()
    {
        Notify(nameof(Summary));
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        _reloadCommand.Refresh();
        _connectCommand.Refresh();
        _disconnectCommand.Refresh();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _supervisor.Changed -= OnSessionChanged;
        _lifetime.Cancel();
        UpdateCommands();
        try
        {
            var stop = _supervisor.DisposeAsync();
            try
            {
                if (_catalogLoad is { } pending)
                    await pending;
            }
            catch (Exception)
            {
                // ReloadAsync observes and reports the catalog result.
            }
            finally
            {
                await stop;
            }
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private sealed class AsyncCommand(Func<Task> execute, Func<bool> canExecute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => canExecute();
        public async void Execute(object? parameter)
        {
            if (CanExecute(parameter))
                await execute();
        }
        public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class ProfileRow(SshProfile profile) : ObservableModel
{
    private string? _sessionDetail;

    internal SshProfile Profile { get; private set; } = profile;
    internal bool Available { get; private set; } = true;
    internal bool Stopping { get; set; }
    internal TunnelState State { get; private set; }
    public string Alias => Profile.Alias;
    public string Target =>
        $"{Profile.User}@{(Profile.HostName.Contains(':') ? $"[{Profile.HostName}]" : Profile.HostName)}:{Profile.Port}";
    public string Forwards => string.Join(Environment.NewLine, Profile.Forwards);
    public string Status => State switch
    {
        TunnelState.Connecting => "연결 중",
        TunnelState.Running => "실행 중",
        TunnelState.RetryWaiting => "재연결 대기",
        _ => "연결 안 됨"
    };
    public string? Detail => Available ? _sessionDetail :
        $"현재 SSH 설정에서 프로필을 확인할 수 없습니다.\n{_sessionDetail}".TrimEnd();

    internal void SetProfile(SshProfile? updated)
    {
        Available = updated is not null;
        if (updated is not null)
            Profile = updated;
        Notify(nameof(Alias));
        Notify(nameof(Target));
        Notify(nameof(Forwards));
        Notify(nameof(Detail));
    }

    internal void SetSession(TunnelState state, string? detail)
    {
        State = state;
        _sessionDetail = detail;
        Notify(nameof(Status));
        Notify(nameof(Detail));
    }
}

public abstract class ObservableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        Notify(property);
        return true;
    }

    protected void Notify(string? property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
