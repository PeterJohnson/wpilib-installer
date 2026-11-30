namespace Wpilib.Installer;

internal static class CoordinatorEndpoint
{
    // Unix named pipes are filesystem sockets. .NET normally prepends TMPDIR,
    // which can exceed macOS's 104-byte socket-path limit even with a short name.
    // An explicit short path avoids changing the process's other temp locations.
    // CurrentUserOnly and the separate one-time proof still protect the handoff.
    static string Prefix => OperatingSystem.IsWindows() ? "wpilib-op-" : "/tmp/wpilib-op-";

    public static string Create() => Prefix + Guid.NewGuid().ToString("N");

    public static bool IsValid(string name) =>
        name.StartsWith(Prefix, StringComparison.Ordinal)
        && Guid.TryParseExact(name[Prefix.Length..], "N", out _);
}
