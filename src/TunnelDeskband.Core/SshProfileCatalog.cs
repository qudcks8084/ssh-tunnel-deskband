using System.Diagnostics;
using System.Globalization;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace TunnelDeskband.Core;

public sealed record SshCatalogResult(IReadOnlyList<SshProfile> Profiles, IReadOnlyList<string> Errors);

public sealed partial class SshProfileCatalog(string sshExecutable, string configPath)
{
    private readonly string _configPath = Path.GetFullPath(configPath);

    public async Task<SshCatalogResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profiles = new List<SshProfile>();
        var errors = new List<string>();
        try
        {
            var sshDirectory = Path.GetDirectoryName(_configPath)!;
            ReadAliases(_configPath, sshDirectory, aliases, 0, cancellationToken);
        }
        catch (Exception error) when (
            error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return new SshCatalogResult([], [error.Message]);
        }

        foreach (var alias in aliases.Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var profile = await ResolveAsync(alias, cancellationToken).ConfigureAwait(false);
                if (profile is not null)
                    profiles.Add(profile);
            }
            catch (Exception error) when (error is TimeoutException or InvalidDataException)
            {
                errors.Add($"{alias}: {error.Message}");
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                errors.Add($"OpenSSH 클라이언트를 실행할 수 없습니다. {error.Message}");
                break;
            }
        }

        return new SshCatalogResult(profiles, errors);
    }

    private static void ReadAliases(
        string path, string sshDirectory, HashSet<string> aliases, int depth, CancellationToken cancellationToken)
    {
        if (depth > 16)
            throw new InvalidDataException($"SSH Include 경로가 너무 깊습니다. {path}");

        foreach (var line in File.ReadLines(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directive = DirectivePattern().Match(line);
            if (!directive.Success)
                continue;

            var arguments = ArgumentPattern().Matches(directive.Groups[2].Value)
                .TakeWhile(match => match.Value != "#")
                .Select(match => match.Value.Trim('"', '\''));
            if (directive.Groups[1].Value.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var alias in arguments.Where(alias => AliasPattern().IsMatch(alias)))
                    aliases.Add(alias);
            }
            else
            {
                foreach (var argument in arguments)
                {
                    foreach (var included in ExpandIncludes(argument, sshDirectory))
                        ReadAliases(included, sshDirectory, aliases, depth + 1, cancellationToken);
                }
            }
        }
    }

    private static IEnumerable<string> ExpandIncludes(string pattern, string sshDirectory)
    {
        if (pattern.StartsWith("~/", StringComparison.Ordinal) || pattern.StartsWith(@"~\", StringComparison.Ordinal))
            pattern = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), pattern[2..]);

        var fullPattern = Path.IsPathFullyQualified(pattern) ? pattern : Path.Combine(sshDirectory, pattern);
        var root = Path.GetPathRoot(fullPattern)!;
        var parts = fullPattern[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return ExpandPath(root, parts, 0);
    }

    private static IEnumerable<string> ExpandPath(string directory, string[] parts, int index)
    {
        if (index == parts.Length)
        {
            if (File.Exists(directory))
                yield return directory;
            yield break;
        }

        var part = parts[index];
        if (part.IndexOfAny(['*', '?', '[']) < 0)
        {
            foreach (var file in ExpandPath(Path.Combine(directory, part), parts, index + 1))
                yield return file;
            yield break;
        }

        if (!Directory.Exists(directory))
            yield break;

        foreach (var entry in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            if (name.StartsWith('.') && !part.StartsWith('.'))
                continue;
            if (!MatchesGlob(part, name))
                continue;
            foreach (var file in ExpandPath(entry, parts, index + 1))
                yield return file;
        }
    }

    private static bool MatchesGlob(string pattern, string name)
    {
        if (!pattern.Contains('['))
            return FileSystemName.MatchesSimpleExpression(pattern, name, OperatingSystem.IsWindows());

        var expression = GlobPartPattern().Replace(pattern, token => token.Value switch
        {
            "*" => ".*",
            "?" => ".",
            _ when token.Value.Length > 1 && token.Value.StartsWith("[!", StringComparison.Ordinal) =>
                "[^" + token.Value[2..],
            _ when token.Value.Length > 1 => token.Value,
            _ => Regex.Escape(token.Value)
        });
        var options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
        if (OperatingSystem.IsWindows())
            options |= RegexOptions.IgnoreCase;
        try
        {
            return Regex.IsMatch(name, $@"\A{expression}\z", options, TimeSpan.FromMilliseconds(50));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private async Task<SshProfile?> ResolveAsync(string alias, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = sshExecutable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var argument in new[] { "-G", "-T", "-F", _configPath, "--", alias })
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new InvalidDataException("OpenSSH 실행에 실패했습니다.");
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
        string output;
        string error;
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), outputTask, errorTask).ConfigureAwait(false);
            output = await outputTask.ConfigureAwait(false);
            error = await errorTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("SSH 설정 확인 시간이 초과되었습니다.");
        }

        if (process.ExitCode != 0)
        {
            var reason = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? $"ssh -G 종료 코드 {process.ExitCode}";
            throw new InvalidDataException(reason);
        }

        var host = alias;
        var user = "";
        var port = 22;
        var clearForwards = false;
        var forwards = new List<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOf(' ');
            if (separator < 0)
                continue;

            var value = line[(separator + 1)..];
            switch (line[..separator])
            {
                case "hostname": host = value; break;
                case "user": user = value; break;
                case "port" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number):
                    port = number;
                    break;
                case "clearallforwardings": clearForwards = value == "yes"; break;
                case "localforward": forwards.Add($"-L {value}"); break;
                case "remoteforward": forwards.Add($"-R {value}"); break;
                case "dynamicforward": forwards.Add($"-D {value}"); break;
            }
        }

        return clearForwards || forwards.Count == 0
            ? null
            : new SshProfile(alias, host, user, port, forwards.AsReadOnly(), _configPath);
    }

    [GeneratedRegex(@"^\s*(Host|Include)(?:\s*=\s*|\s+)(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DirectivePattern();

    [GeneratedRegex("""(?:"[^"]*"|'[^']*'|[^\s#'"]+)+|#""")]
    private static partial Regex ArgumentPattern();

    [GeneratedRegex(@"\[[^\]]+\]|.")]
    private static partial Regex GlobPartPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]*\z")]
    private static partial Regex AliasPattern();
}
