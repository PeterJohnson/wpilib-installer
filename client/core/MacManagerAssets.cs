namespace Wpilib.Installer;

// The public app has one executable and these bounded companion files. Paths are
// compiled here, never supplied by a journal or package publisher.
internal static class MacManagerAssets
{
    public static readonly IReadOnlyDictionary<string, string> Paths = new Dictionary<
        string,
        string
    >
    {
        ["plist"] = "Info.plist",
        ["mac-icon"] = "Resources/wpilib.icns",
        ["mac-signature"] = "_CodeSignature/CodeResources",
        ["mac-ticket"] = "CodeResources",
    };

    public static string Relative(string name) => "WPILib Manager.app/Contents/" + Paths[name];

    public static Dictionary<string, string> Collect(string application, string root)
    {
        var contents = Path.GetDirectoryName(Path.GetDirectoryName(application)!)!;
        var result = new Dictionary<string, string>();
        foreach (var (name, relative) in Paths)
        {
            var source = RecoveryFiles.Under(contents, relative);
            var destination = RecoveryFiles.Under(root, Relative(name));
            var sourceRecord = RecoveryFiles.Record(source);
            var installedRecord = RecoveryFiles.Record(destination);
            Archive.Require(
                sourceRecord is not null || name != "plist" && installedRecord is null,
                "The public manager is missing retained macOS signing assets: " + relative
            );
            if (sourceRecord is not null)
                result.Add(name, source);
        }
        return result;
    }
}
