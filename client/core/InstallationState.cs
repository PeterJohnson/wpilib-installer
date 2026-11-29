using System.Text.Json.Nodes;

namespace Wpilib.Installer;

public static class InstallationState
{
    // This local aggregate contains the installed file records from multiple
    // publishers. Individual network/TUF metadata still uses Storage.Limit.
    // Keep the existing on-disk schema, with a separate bounded aggregate size.
    public const int Limit = 64 * 1024 * 1024;

    public static JsonObject Read(string path) =>
        Storage.Object(Storage.ReadBounded(path, Limit, "installation state"));

    public static byte[] Encode(JsonObject state)
    {
        var bytes = Archive.Canonical(state);
        Archive.Require(
            bytes.Length <= Limit,
            "Installation state would exceed 64 MiB; reduce the package selection before applying changes"
        );
        return bytes;
    }
}
