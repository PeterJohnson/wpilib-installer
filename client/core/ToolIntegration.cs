using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static class ToolIntegration
{
    internal static readonly string[] Names =
    [
        "glass",
        "outlineviewer",
        "sysid",
        "datalogtool",
        "wpical",
        "elastic",
        "advantagescope",
    ];

    internal static string Executable(string name)
    {
        Archive.Require(Names.Contains(name), "Unsupported installed tool");
        string os =
            OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : "linux";
        string prefix = "tools/" + name + "/";
        if (name == "elastic")
            return prefix
                + (
                    os == "windows" ? "elastic_dashboard.exe"
                    : os == "macos" ? "elastic_dashboard.app/Contents/MacOS/elastic_dashboard"
                    : "elastic_dashboard"
                );
        if (name == "advantagescope")
            return prefix
                + (
                    os == "windows" ? "AdvantageScope (WPILib).exe"
                    : os == "macos" ? "AdvantageScope (WPILib).app/Contents/MacOS/AdvantageScope"
                    : "advantagescope-wpilib"
                );
        if (os == "macos")
        {
            string app = name switch
            {
                "glass" => "Glass",
                "outlineviewer" => "OutlineViewer",
                "sysid" => "SysId",
                "datalogtool" => "DataLogTool",
                _ => "wpical",
            };
            return prefix + "osx/universal/" + app + ".app/Contents/MacOS/" + name;
        }
        return prefix + os + "/x86-64/" + name + (os == "windows" ? ".exe" : "");
    }

    internal static ProcessStartInfo Prepare(
        string root,
        JsonObject packages,
        string name,
        string profile
    )
    {
        string executable = Executable(name);
        var package = packages["org.wpilib." + name]?.AsObject()
            ?? throw new IOException("Install this tool before launching it");
        var start = new ProcessStartInfo(EditorIntegration.Owned(root, package, executable))
        {
            UseShellExecute = false,
            StartDetached = true,
        };
        RecoveryFiles.Directory(profile);
        Directory.CreateDirectory(profile);
        start.WorkingDirectory = profile;
        if (name is not "elastic" and not "advantagescope")
        {
            if (name == "datalogtool")
                start.ArgumentList.Add("--save-dir");
            start.ArgumentList.Add(profile);
        }
        // Dashboard preferences retain their normal per-user OS locations. The
        // five native tools receive an explicit writable settings directory.
        start.Environment.Remove("LD_LIBRARY_PATH");
        start.Environment.Remove("QT_QPA_PLATFORM");
        start.Environment.Remove("WPILIB_MANAGER_APPLICATION");
        NetworkTransport.RemoveCredentialEnvironment(start);
        Processes.ProcessHandles.OnlyStandard(start);
        return start;
    }
}
