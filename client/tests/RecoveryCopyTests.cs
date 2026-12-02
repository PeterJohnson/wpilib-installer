using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class RecoveryCopyTests
{
    public static JsonArray Run()
    {
        var checks = new JsonArray();
        void Passed(string name)
        {
            checks.Add((JsonNode)name);
            Console.WriteLine("Passed: " + name);
        }
        string work = Path.Combine(
            Path.GetTempPath(),
            "wpilib-copy-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(work);
        try
        {
            var source = Path.Combine(work, "installed-測試.txt");
            var destination = Path.Combine(work, "backup.txt");
            byte[] bytes = new byte[2 * 1024 * 1024 + 37];
            new Random(42).NextBytes(bytes);
            File.WriteAllBytes(source, bytes);
            File.SetLastWriteTimeUtc(source, new DateTime(2024, 3, 4, 5, 6, 7, DateTimeKind.Utc));
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllBytes(source + ":user-notes", [0, 1, 2, 3, 255]);
                File.WriteAllBytes(source + ":empty", []);
                SetWindowsAcl(source);
            }
            else
            {
                SetAttribute(source, "user.wpilib-notes", [0, 1, 2, 3, 255]);
                SetAttribute(source, "user.wpilib-empty", []);
                if (OperatingSystem.IsLinux())
                    SetLinuxAcl(source);
                else
                {
                    SetAttribute(source, "com.apple.ResourceFork", [3, 2, 1]);
                    SetAttribute(source, "com.apple.cs.CodeDirectory", [5, 4, 3]);
                    RunTool(
                        "chmod",
                        "+a",
                        "everyone allow read,readattr,readextattr,readsecurity",
                        source
                    );
                }
            }
            long lastProgress = -1;
            var record = RecoveryCopy.Create(source, destination, progress: count =>
                lastProgress = count
            );
            Require(File.ReadAllBytes(destination).SequenceEqual(bytes), "actual installed bytes");
            Require(record["sha256"]!.GetValue<string>() == Storage.Hash(bytes), "record hash");
            Require(lastProgress > 0, "copy progress");
            Passed("native copy preserves actual bytes and platform metadata");
            if (OperatingSystem.IsWindows())
            {
                Require(
                    File.ReadAllBytes(destination + ":user-notes")
                        .SequenceEqual(new byte[] { 0, 1, 2, 3, 255 }),
                    "alternate stream"
                );
                Require(new FileInfo(destination + ":empty").Length == 0, "empty stream");
                File.WriteAllText(source + ":user-notes", "changed after backup");
                Require(
                    File.ReadAllBytes(destination + ":user-notes").Length == 5,
                    "stream independence"
                );
                Passed("alternate and empty streams are independent copies");
                Require(
                    new FileInfo(destination).GetAccessControl().AreAccessRulesProtected,
                    "protected DACL remains protected"
                );
                Passed("owner group and protected DACL preserved");
            }
            else
            {
                Require(
                    record["metadata"]!["xattrs"]!["user.wpilib-notes"]![
                        "sha256"
                    ]!.GetValue<string>() == Storage.Hash([0, 1, 2, 3, 255]),
                    "xattr record"
                );
                Require(
                    record["metadata"]!["xattrs"]!["user.wpilib-empty"]!["size"]!.GetValue<int>()
                        == 0,
                    "empty xattr"
                );
                SetAttribute(source, "user.wpilib-notes", [9]);
                Require(
                    GetAttribute(destination, "user.wpilib-notes")
                        .SequenceEqual(new byte[] { 0, 1, 2, 3, 255 }),
                    "attribute independence"
                );
                Passed("extended and empty attributes are independent copies");
                Passed("permissions ownership modification time and ACL preserved");
            }
            File.WriteAllText(source, "user changes made after backup");
            Require(File.ReadAllBytes(destination).SequenceEqual(bytes), "independent backup");
            Passed("later source edits leave backup unchanged");
            var interrupted = RecoveryCopy.Inspect(source);
            string restoration = Path.Combine(work, "restoration-staging");
            Reject<IOException>(() =>
                RecoveryCopy.RestoreFile(destination, record, source, record, restoration)
            );
            Require(!File.Exists(restoration), "stale restore review rejected before staging");
            RecoveryCopy.RestoreFile(destination, record, source, interrupted, restoration);
            RecoveryCopy.Verify(source, record);
            RecoveryCopy.Verify(destination, record);
            File.Delete(source);
            RecoveryCopy.RestoreFile(destination, record, source, null, restoration);
            RecoveryCopy.Verify(source, record);
            Passed(
                "file restoration recovers actual bytes and metadata while retaining the verified backup"
            );
            File.WriteAllText(source, "interrupted bytes");
            interrupted = RecoveryCopy.Inspect(source);
            Reject<InvalidOperationException>(() =>
                RecoveryCopy.RestoreFile(
                    destination,
                    record,
                    source,
                    interrupted,
                    restoration,
                    checkpoint: point =>
                    {
                        if (point == "file-staged")
                            throw new InvalidOperationException("simulated stop");
                    }
                )
            );
            RecoveryCopy.Verify(source, interrupted);
            RecoveryCopy.Verify(destination, record);
            RecoveryCopy.Verify(restoration, record);
            File.Delete(restoration);
            Reject<IOException>(() =>
                RecoveryCopy.RestoreFile(
                    destination,
                    record,
                    source,
                    interrupted,
                    restoration,
                    checkpoint: point =>
                    {
                        if (point == "file-staged")
                            File.WriteAllText(source, "new user edit");
                    }
                )
            );
            Require(File.ReadAllText(source) == "new user edit", "concurrent edit retained");
            File.Delete(restoration);
            Passed(
                "interrupted staging and changed destinations preserve both user files and backup"
            );

            Reject<IOException>(() => RecoveryCopy.Create(source, destination));
            Require(
                File.ReadAllBytes(destination).SequenceEqual(bytes),
                "existing destination retained"
            );
            Passed("existing destination never overwritten or deleted");
            var absent = Path.Combine(work, "cancelled");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                Reject<OperationCanceledException>(() =>
                    RecoveryCopy.Create(source, absent, cancelled.Token)
                );
            }
            Require(!File.Exists(absent), "pre-cancelled destination absent");
            Passed("cancellation before copying creates no file");
            File.WriteAllBytes(source, bytes);
            using (var cancellation = new CancellationTokenSource())
            {
                Reject<OperationCanceledException>(() =>
                    RecoveryCopy.Create(source, absent, cancellation.Token, count =>
                    {
                        if (count > 0)
                            cancellation.Cancel();
                    })
                );
            }
            Require(!File.Exists(absent), "partial cancelled file removed");
            Require(File.ReadAllBytes(source).SequenceEqual(bytes), "cancellation source intact");
            checks.Add(
                (JsonNode)"native progress cancellation preserves source and removes partial copy"
            );
            Reject<InvalidOperationException>(() =>
                RecoveryCopy.Create(source, absent, progress: count =>
                {
                    if (count > 0)
                        throw new InvalidOperationException("test callback");
                })
            );
            Require(!File.Exists(absent), "callback failure partial file removed");
            Passed("callback exceptions do not cross native boundary");

            var empty = Path.Combine(work, "empty");
            File.WriteAllBytes(empty, []);
            RecoveryCopy.Create(empty, Path.Combine(work, "empty-backup"));
            Passed("empty regular file copied");
            if (OperatingSystem.IsWindows())
                File.SetAttributes(empty, FileAttributes.ReadOnly);
            else
                File.SetUnixFileMode(empty, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            RecoveryCopy.Create(empty, Path.Combine(work, "readonly-backup"));
            Passed("read-only file copied flushed and verified");
            var readonlyRecord = RecoveryCopy.Inspect(empty);
            RecoveryCopy.RestoreFile(
                Path.Combine(work, "readonly-backup"),
                readonlyRecord,
                empty,
                readonlyRecord,
                restoration
            );
            Passed("read-only file restoration preserves permissions and attributes");

            if (OperatingSystem.IsWindows())
            {
                var inherited = Path.Combine(work, "automatic-inheritance");
                File.WriteAllText(inherited, "fixture");
                UseAutomaticInheritance(inherited);
                var inheritedRecord = RecoveryCopy.Create(inherited, inherited + "-backup");
                Require(
                    inheritedRecord["metadata"]!["security"]![
                        "dacl_auto_inherited"
                    ]!.GetValue<bool>(),
                    "automatic inheritance fixture"
                );
                Require(
                    !inheritedRecord["metadata"]!["security"]!["dacl_protected"]!.GetValue<bool>(),
                    "unprotected inheritance fixture"
                );
                Passed("automatic and legacy inheritance models retained");
            }
            Reject<IOException>(() => RecoveryCopy.Create(work, absent));
            Passed("directory rejected");
            if (!OperatingSystem.IsWindows())
            {
                var link = Path.Combine(work, "link");
                File.CreateSymbolicLink(link, source);
                Reject<IOException>(() => RecoveryCopy.Create(link, absent));
                Passed("symbolic link rejected");
                var fifo = Path.Combine(work, "fifo");
                Require(MakeFifo(fifo, 384) == 0, "create FIFO");
                Reject<IOException>(() => RecoveryCopy.Create(fifo, absent));
                Passed("FIFO rejected before blocking open");
                Reject<IOException>(() => RecoveryCopy.Create(source, absent, progress: count =>
                    {
                        if (count == 0)
                            SetAttribute(source, "user.changed-during-backup", [1]);
                    }));
                Require(!File.Exists(absent), "changed-source backup not accepted");
                Passed("source metadata changes invalidate backup");
                var replaced = Path.Combine(work, "replaced-source");
                File.WriteAllText(replaced, "original");
                File.SetLastWriteTimeUtc(
                    replaced,
                    new DateTime(2024, 3, 4, 5, 6, 7, DateTimeKind.Utc)
                );
                bool replacedOnce = false;
                var timestamp = File.GetLastWriteTimeUtc(replaced);
                Reject<IOException>(() => RecoveryCopy.Create(replaced, absent, progress: count =>
                    {
                        if (count != 0 || replacedOnce)
                            return;
                        replacedOnce = true;
                        File.Move(replaced, replaced + "-old");
                        File.WriteAllText(replaced, "modified");
                        File.SetLastWriteTimeUtc(replaced, timestamp);
                    }));
                Require(
                    !File.Exists(absent) && File.ReadAllText(replaced) == "modified",
                    "replacement retained and backup rejected"
                );
                Passed("source pathname replacement invalidates backup");
            }
            Console.WriteLine(
                $"Passed {checks.Count} recovery copy checks ({RuntimeInformation.RuntimeIdentifier})"
            );
            return checks;
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(work))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(work, true);
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new IOException("Recovery copy check failed: " + message);
    }

    static void Reject<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new IOException("Expected rejection: " + typeof(T).Name);
    }

    public static void SetAttribute(string path, string name, byte[] bytes)
    {
        int result = OperatingSystem.IsMacOS()
            ? MacSet(path, name, bytes, (nuint)bytes.Length, 0, 1)
            : LinuxSet(path, name, bytes, (nuint)bytes.Length, 0);
        Require(result == 0, "set fixture attribute: " + Marshal.GetLastPInvokeError());
    }

    public static byte[] GetAttribute(string path, string name)
    {
        var bytes = new byte[1024];
        long length = OperatingSystem.IsMacOS()
            ? MacGet(path, name, bytes, (nuint)bytes.Length, 0, 1)
            : LinuxGet(path, name, bytes, (nuint)bytes.Length);
        Require(length >= 0 && length <= bytes.Length, "read copied attribute");
        return bytes.AsSpan(0, (int)length).ToArray();
    }

    public static void SetLinuxAcl(string path)
    {
        // Linux posix_acl_xattr: version 2 followed by tag/permissions/id entries.
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write(2u);
        foreach (
            var (tag, permissions, id) in new (ushort, ushort, uint)[]
            {
                (1, 6, uint.MaxValue),
                (2, 4, 65534),
                (4, 4, uint.MaxValue),
                (16, 4, uint.MaxValue),
                (32, 0, uint.MaxValue),
            }
        )
        {
            writer.Write(tag);
            writer.Write(permissions);
            writer.Write(id);
        }
        SetAttribute(path, "system.posix_acl_access", bytes.ToArray());
    }

    [SupportedOSPlatform("windows")]
    static void UseAutomaticInheritance(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        security.SetAccessRuleProtection(false, true);
        new FileInfo(path).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    static void SetWindowsAcl(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(
            new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl,
                AccessControlType.Allow
            )
        );
        security.AddAccessRule(
            new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.Read,
                AccessControlType.Allow
            )
        );
        new FileInfo(path).SetAccessControl(security);
    }

    public static void RunTool(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool) { UseShellExecute = false };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        Require(process.WaitForExit(10000) && process.ExitCode == 0, "test metadata setup");
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    static extern int LinuxSet(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        int flags
    );

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    static extern nint LinuxGet(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[] value,
        nuint size
    );

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "setxattr", SetLastError = true)]
    static extern int MacSet(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        uint position,
        int options
    );

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getxattr", SetLastError = true)]
    static extern nint MacGet(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[] value,
        nuint size,
        uint position,
        int options
    );
}
