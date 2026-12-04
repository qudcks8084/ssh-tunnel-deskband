namespace TunnelDeskband.Core;

public sealed record SshProfile(
    string Alias, string HostName, string User, int Port, IReadOnlyList<string> Forwards, string ConfigPath);
