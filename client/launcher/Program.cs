using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using Wpilib.Installer.Launcher;

// One public executable; native GUI libraries and Qt stay in a private per-run directory.
// Fresh extraction avoids treating a writable persistent executable cache as trusted.
var root = Directory.CreateTempSubdirectory("wpilib-csharp-app-").FullName;
try
{
    using var stream = Assembly
        .GetExecutingAssembly()
        .GetManifestResourceStream("application.zip")!;
    using var archive = new ZipArchive(stream);
    const string privateMacPath = "WPILib Client.app/Contents/MacOS/wpilib-client";
    bool macBundle = OperatingSystem.IsMacOS() && archive.GetEntry(privateMacPath) is not null;
    bool cli =
        args.Contains("--command")
        || args.Contains("--private-coordinator")
        || (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal));
    foreach (var entry in archive.Entries)
    {
        // CLI operations never initialize Avalonia rendering. OpenSSL and the
        // private application (including worker resources) are still extracted.
        if (
            cli
            && !macBundle
            && (
                entry.FullName.StartsWith("x11-compat/", StringComparison.Ordinal)
                || Path.GetFileNameWithoutExtension(entry.FullName)
                    is "libSkiaSharp"
                        or "libHarfBuzzSharp"
                        or "libAvaloniaNative"
            )
        )
        {
            continue;
        }
        var path = Path.GetFullPath(Path.Combine(root, entry.FullName));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new IOException("invalid compiled payload path");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        entry.ExtractToFile(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, (UnixFileMode)((entry.ExternalAttributes >> 16) & 511));
        }
    }
    var exe = Path.Combine(root, "wpilib-client" + (OperatingSystem.IsWindows() ? ".exe" : ""));
    if (macBundle)
    {
        // A signed private bundle carries its own offline notarization ticket.
        // Extract the complete bundle even for CLI commands to preserve its seal.
        exe = Path.Combine(root, privateMacPath);
    }
    var command = new ProcessStartInfo(exe)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    // Retain this public executable for maintenance, never the temporary private client.
    command.Environment["WPILIB_MANAGER_APPLICATION"] = Environment.ProcessPath!;
    command.Environment["WPILIB_MANAGER_LAUNCHER_PID"] = Environment.ProcessId.ToString(
        System.Globalization.CultureInfo.InvariantCulture
    );
    if (OperatingSystem.IsLinux())
    {
        var paths = root;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) && !cli)
        {
            if (
                System.Runtime.InteropServices.NativeLibrary.TryLoad(
                    "libxkbcommon-x11.so.0",
                    out var host
                )
            )
            {
                System.Runtime.InteropServices.NativeLibrary.Free(host);
            }
            else
            {
                paths += ":" + Path.Combine(root, "x11-compat");
            }
        }
        command.Environment["LD_LIBRARY_PATH"] = paths;
    }
    foreach (var arg in args)
    {
        command.ArgumentList.Add(arg);
    }
    Wpilib.Installer.Processes.ProcessHandles.OnlyStandard(command);
    using var child = Process.Start(command)!;
    var stdout = ProcessOutput.Forward(
        child.StandardOutput.BaseStream,
        Console.OpenStandardOutput()
    );
    var stderr = ProcessOutput.Forward(child.StandardError.BaseStream, Console.OpenStandardError());
    await child.WaitForExitAsync();
    var delivery = await Task.WhenAll(stdout, stderr);
    if (delivery.Any(error => error is not null))
    {
        try
        {
            // Do not describe an output failure as an interrupted installation.
            // The child has already finished and committed its own result.
            Console.Error.WriteLine(
                $"The application finished with exit code {child.ExitCode}, but its output could not be delivered. Check the installation before repeating package changes."
            );
        }
        catch (IOException) { }
        return child.ExitCode == 0 ? 1 : child.ExitCode;
    }
    return child.ExitCode;
}
finally
{
    if (!OperatingSystem.IsWindows())
    {
        Directory.Delete(root, true);
    }
    else
    {
        // Windows may signal process exit before image mappings/AV handles release.
        // Cleanup must not replace an already-completed CLI result with fail-fast.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                Directory.Delete(root, true);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 7)
                {
                    Console.Error.WriteLine($"Temporary application cleanup deferred: {e.Message}");
                }
                else
                {
                    await Task.Delay(100 * (attempt + 1));
                }
            }
        }
    }
}
