using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Best-effort process inspection supplements OS file locking. Only explicitly
// approved process identities receive a normal close request. Protected processes
// and applications that refuse to close remain blockers.
internal static partial class RunningApplications
{
    static IEnumerable<string> Changed(
        JsonObject? before,
        JsonObject after,
        IEnumerable<string> selected
    ) =>
        selected.Where(id =>
            before?[id] is null
            || after[id] is null
            || !JsonNode.DeepEquals(before[id]?["version"], after[id]?["version"])
            || !JsonNode.DeepEquals(before[id]?["file_records"], after[id]?["file_records"])
        );

    internal static void RequireClosed(
        string root,
        JsonObject? before,
        JsonObject after,
        IEnumerable<string> selected
    ) => RequireClosed(root, before, Changed(before, after, selected));

    internal static JsonArray Describe(
        string root,
        JsonObject? before,
        JsonObject after,
        IEnumerable<string> selected
    ) => Find(root, before, Changed(before, after, selected));

    internal static HashSet<string> Executables(JsonObject? packages, IEnumerable<string> selected)
    {
        var paths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        if (packages is null)
        {
            return paths;
        }
        var components = selected.ToHashSet(StringComparer.Ordinal);
        // Gradle daemons execute the installed JVM while loading Gradle-owned jars.
        if (components.Contains("org.wpilib.gradle"))
            components.Add("org.wpilib.jdk");
        // Language servers and extension hosts run inside the installed editor.
        if (components.Any(id => id.StartsWith("org.wpilib.vscode.", StringComparison.Ordinal)))
        {
            components.Add("org.wpilib.vscode");
        }
        foreach (string id in components)
        {
            if (packages[id]?["file_records"] is not JsonObject records)
            {
                continue;
            }
            foreach (var (name, record) in records)
            {
                if (
                    record?["type"]?.GetValue<string>() == "file"
                    && (
                        record["executable"]?.GetValue<bool>() == true
                        || OperatingSystem.IsWindows()
                            && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    )
                )
                {
                    paths.Add(name);
                }
            }
        }
        return paths;
    }

    internal static string StartIdentity(Process process)
    {
        if (!OperatingSystem.IsLinux())
        {
            return process
                .StartTime.ToUniversalTime()
                .Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        // Linux Process.StartTime estimates boot wall time in each caller. Use
        // the kernel's starttime ticks and boot identity across the GUI/worker.
        string stat = System.Text.Encoding.UTF8.GetString(
            Storage.ReadBounded("/proc/" + process.Id + "/stat", 16384, "process identity")
        );
        int end = stat.LastIndexOf(')');
        Archive.Require(end > 0, "Invalid process identity");
        var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Archive.Require(
            fields.Length > 19 && ulong.TryParse(fields[19], out var ticks) && ticks > 0,
            "Invalid process start counter"
        );
        string boot = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
        Archive.Require(Guid.TryParseExact(boot, "D", out _), "Invalid boot identity");
        return boot + ":" + fields[19];
    }

    static string Identity(string root, Process process, string path) =>
        Storage.Hash(
            Archive.Canonical(
                new JsonObject
                {
                    ["root"] = Path.GetFullPath(root),
                    ["pid"] = process.Id,
                    ["started"] = StartIdentity(process),
                    ["executable"] = path,
                }
            )
        );

    static JsonArray Find(string root, JsonObject? packages, IEnumerable<string> selected)
    {
        var executables = Executables(packages, selected);
        var active = new JsonArray();
        if (executables.Count == 0)
        {
            return active;
        }
        // Process paths come from the kernel. macOS temporary directories, for
        // example, can be spelled /var/... by the caller and /private/var/... by
        // the kernel. Resolve the comparison root without changing write paths
        // or the root bound into the user's approval token.
        string comparisonRoot = ComparisonRoot(root);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    string? relative = path is null
                        ? null
                        : Path.GetRelativePath(comparisonRoot, path).Replace('\\', '/');
                    if (relative is not null && executables.Contains(relative))
                    {
                        string ownedPath = executables.First(value =>
                            string.Equals(
                                value,
                                relative,
                                OperatingSystem.IsWindows()
                                    ? StringComparison.OrdinalIgnoreCase
                                    : StringComparison.Ordinal
                            )
                        );
                        string name = packages!
                            .First(p => p.Value?["file_records"]?[ownedPath] is not null)
                            .Key;
                        active.Add(
                            (JsonNode)
                                new JsonObject
                                {
                                    ["pid"] = process.Id,
                                    ["name"] = packages![name]?["name"]?.DeepClone()
                                        ?? JsonValue.Create(name),
                                    ["path"] = relative,
                                    ["token"] = Identity(root, process, path!),
                                }
                        );
                    }
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Win32Exception) { } // Another user's protected process.
                catch (InvalidOperationException) { } // Process exited while enumerating.
            }
        }
        return active;
    }

    internal static string ComparisonRoot(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.GetFullPath(root);
        }
        nint resolved = RealPath(root, 0);
        if (resolved == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        try
        {
            return Marshal.PtrToStringUTF8(resolved)
                ?? throw new IOException("Could not resolve the installation process path");
        }
        finally
        {
            Free(resolved);
        }
    }

    internal static void RequireClosed(
        string root,
        JsonObject? packages,
        IEnumerable<string> selected
    )
    {
        var active = Find(root, packages, selected);
        Archive.Require(
            active.Count == 0,
            "Close running installed applications or approve closing them in the change review before continuing. Process IDs: "
                + string.Join(", ", active.Select(p => p!["pid"]!.GetValue<int>()).Order())
        );
    }

    internal static async Task CloseApproved(
        string root,
        JsonObject? before,
        JsonObject after,
        IEnumerable<string> selected,
        IEnumerable<string> approved,
        Action<string> log,
        CancellationToken token
    )
    {
        var consent = approved.ToHashSet(StringComparer.Ordinal);
        Archive.Require(
            consent.Count <= 256
                && consent.All(value =>
                    value.Length == 64
                    && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
                ),
            "Invalid application shutdown approval"
        );
        var active = Describe(root, before, after, selected);
        // No process is touched if any affected application lacks current consent.
        Archive.Require(
            active.All(p => consent.Contains(Files.Text(p!["token"]))),
            "Close running installed applications or review and approve closing them before continuing."
        );
        await GradleDaemons.StopApproved(
            root,
            before,
            active,
            () =>
                Describe(root, before, after, selected)
                    .All(p => consent.Contains(Files.Text(p!["token"]))),
            log,
            token
        );
        foreach (var entry in active)
        {
            token.ThrowIfCancellationRequested();
            Process process;
            try
            {
                process = Process.GetProcessById(entry!["pid"]!.GetValue<int>());
            }
            catch (ArgumentException)
            {
                continue;
            }
            using (process)
            {
                try
                {
                    if (process.HasExited)
                    {
                        continue;
                    }
                    string? path = process.MainModule?.FileName;
                    Archive.Require(
                        path is not null
                            && Identity(root, process, path) == Files.Text(entry!["token"]),
                        "A running application changed. Review a new plan before closing it."
                    );
                    log("Closing " + Files.Text(entry!["name"]) + " (process " + process.Id + ")…");
                    if (OperatingSystem.IsWindows())
                    {
                        Archive.Require(
                            process.CloseMainWindow(),
                            "This application has no window that can be closed. Stop it manually before retrying: "
                                + Files.Text(entry["name"])
                        );
                    }
                    else if (Signal(process.Id, 15) != 0 && Marshal.GetLastPInvokeError() != 3)
                    {
                        throw new Win32Exception(Marshal.GetLastPInvokeError());
                    }
                    try
                    {
                        await process
                            .WaitForExitAsync(token)
                            .WaitAsync(TimeSpan.FromSeconds(15), token);
                    }
                    catch (TimeoutException)
                    {
                        throw new IOException(
                            "The application is still running. Save your work, close it, and retry: "
                                + Files.Text(entry["name"])
                        );
                    }
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
        }
        RequireClosed(root, before, after, selected);
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Signal(int pid, int signal);

    [LibraryImport(
        "libc",
        EntryPoint = "realpath",
        StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true
    )]
    private static partial nint RealPath(string path, nint buffer);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void Free(nint pointer);
}
