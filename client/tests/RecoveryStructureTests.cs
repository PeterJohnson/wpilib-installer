using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class RecoveryStructureTests
{
    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new IOException("Recovery structure contract failed: " + message);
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
        throw new IOException("Unsupported recovery metadata was accepted");
    }

    public static JsonArray Run()
    {
        var checks = new JsonArray();
        void Passed(string name)
        {
            checks.Add((JsonNode)name);
            Console.WriteLine("Passed: " + name);
        }
        using var work = new Workspace();
        var directory = Path.Combine(work.Path, "directory-測試");
        Directory.CreateDirectory(directory);
        var child = Path.Combine(directory, "unrelated.txt");
        File.WriteAllText(child, "not part of directory metadata");
        var target = Path.Combine(work.Path, "target.txt");
        File.WriteAllText(target, "must not be read through a link");
        byte[] values = [0, 1, 2, 255];
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(directory + ":user-notes", values);
            File.WriteAllBytes(directory + ":empty", []);
            SetDirectoryAcl(directory);
            Directory.SetCreationTimeUtc(
                directory,
                new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc)
            );
        }
        else
        {
            RecoveryCopyTests.SetAttribute(directory, "user.wpilib-notes", values);
            RecoveryCopyTests.SetAttribute(directory, "user.wpilib-empty", []);
            RecoveryCopyTests.SetAttribute(target, "user.target-only", [9, 8, 7]);
            if (OperatingSystem.IsLinux())
            {
                RecoveryCopyTests.SetLinuxAcl(directory);
                File.SetUnixFileMode(directory, (UnixFileMode)488); // 0750, retaining named ACEs.
                var acl = RecoveryCopyTests.GetAttribute(directory, "system.posix_acl_access");
                RecoveryCopyTests.SetAttribute(directory, "system.posix_acl_default", acl);
            }
            else
            {
                File.SetUnixFileMode(directory, (UnixFileMode)488);
                RecoveryCopyTests.RunTool(
                    "chmod",
                    "+a",
                    "everyone allow read,readattr,readextattr,readsecurity",
                    directory
                );
            }
        }
        Directory.SetLastWriteTimeUtc(
            directory,
            new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc)
        );
        var record = RecoveryCopy.InspectStructure(directory, link: false);
        Require(
            JsonNode.DeepEquals(record, RecoveryCopy.InspectStructure(directory, false)),
            "stable repeated capture"
        );
        var metadata = record["metadata"]!.AsObject();
        if (OperatingSystem.IsWindows())
        {
            Require(
                Decode(metadata["streams"]![":user-notes:$DATA"]).SequenceEqual(values),
                "directory stream bytes"
            );
            Require(
                Decode(metadata["streams"]![":empty:$DATA"]).Length == 0,
                "empty directory stream"
            );
            VerifyDirectoryAcl(directory, Decode(metadata["security"]));
            Require(
                metadata["creation_time"]!.GetValue<long>()
                    == Directory.GetCreationTimeUtc(directory).ToFileTimeUtc(),
                "directory creation time"
            );
            Passed("directory owner group DACL timestamps and alternate streams captured");
        }
        else
        {
            Require(
                Decode(metadata["xattrs"]!["user.wpilib-notes"]).SequenceEqual(values),
                "directory attribute bytes"
            );
            Require(
                Decode(metadata["xattrs"]!["user.wpilib-empty"]).Length == 0,
                "empty directory attribute"
            );
            Require((metadata["mode"]!.GetValue<uint>() & 0xfff) == 488, "directory mode");
            if (OperatingSystem.IsLinux())
                foreach (
                    var name in new[] { "system.posix_acl_access", "system.posix_acl_default" }
                )
                    Require(
                        Decode(metadata["xattrs"]![name])
                            .SequenceEqual(RecoveryCopyTests.GetAttribute(directory, name)),
                        "access/default POSIX ACL bytes"
                    );
            else
                Require(
                    Files.Text(metadata["acl"]).Contains("allow", StringComparison.Ordinal),
                    "macOS directory ACL text"
                );
            Passed("directory ownership mode time attributes and ACL values captured");
        }
        Require(
            !record.ToJsonString().Contains("unrelated.txt", StringComparison.Ordinal),
            "directory children are not enumerated"
        );
        File.WriteAllText(child, "a child's bytes do not change its parent's metadata");
        Require(
            JsonNode.DeepEquals(record, RecoveryCopy.InspectStructure(directory, false)),
            "child bytes excluded"
        );
        Passed("directory capture does not traverse or copy children");
        if (OperatingSystem.IsWindows())
            File.WriteAllBytes(directory + ":user-notes", [5]);
        else
            RecoveryCopyTests.SetAttribute(directory, "user.wpilib-notes", [5]);
        Require(
            !JsonNode.DeepEquals(record, RecoveryCopy.InspectStructure(directory, false)),
            "changed metadata detected"
        );
        Require(
            Decode(
                    metadata[OperatingSystem.IsWindows() ? "streams" : "xattrs"]![
                        OperatingSystem.IsWindows() ? ":user-notes:$DATA" : "user.wpilib-notes"
                    ]
                )
                .SequenceEqual(values),
            "captured metadata is independent"
        );
        Passed("metadata changes detected while saved values remain independent");

        var link = Path.Combine(work.Path, "link");
        File.CreateSymbolicLink(link, "target.txt");
        var linked = RecoveryCopy.InspectStructure(link, true);
        File.WriteAllText(target, "changed target bytes");
        Require(
            JsonNode.DeepEquals(linked, RecoveryCopy.InspectStructure(link, true)),
            "link target bytes excluded"
        );
        File.Delete(target);
        Require(
            JsonNode.DeepEquals(linked, RecoveryCopy.InspectStructure(link, true)),
            "dangling link retains its own metadata"
        );
        if (OperatingSystem.IsWindows())
            Require(
                Decode(linked["metadata"]!["reparse"]).Length > 8,
                "complete symlink reparse record"
            );
        else
            Require(
                linked["metadata"]!["xattrs"]!["user.target-only"] is null
                    && Files.Text(linked["target"]) == "target.txt",
                "target attributes excluded"
            );
        Passed("relative and dangling symlinks captured without target data or metadata");
        if (OperatingSystem.IsMacOS())
        {
            RecoveryCopyTests.SetAttribute(link, "user.link-only", [7, 6]);
            var changed = RecoveryCopy.InspectStructure(link, true);
            Require(
                Decode(changed["metadata"]!["xattrs"]!["user.link-only"])
                    .SequenceEqual(new byte[] { 7, 6 }),
                "link attributes captured"
            );
            Passed("macOS link attributes retained on the link itself");
        }
        var directoryLink = Path.Combine(work.Path, "directory-link");
        Directory.CreateSymbolicLink(directoryLink, directory);
        var directoryLinked = RecoveryCopy.InspectStructure(directoryLink, true);
        Require(
            Files.Text(directoryLinked["kind"]) == "link",
            "directory symlink is not a directory snapshot"
        );
        Reject<IOException>(() => RecoveryCopy.InspectStructure(directoryLink, false));
        Reject<IOException>(() => RecoveryCopy.InspectStructure(directory, true));
        Reject<IOException>(() => RecoveryCopy.InspectStructure(child, false));
        Passed("directory symlinks remain links and wrong filesystem types are rejected");
        if (OperatingSystem.IsWindows())
        {
            var junction = Path.Combine(work.Path, "junction");
            RecoveryCopyTests.RunTool("cmd.exe", "/d", "/c", "mklink", "/j", junction, directory);
            var junctionRecord = RecoveryCopy.InspectStructure(junction, true);
            Require(
                BitConverter.ToUInt32(Decode(junctionRecord["metadata"]!["reparse"])) == 0xa0000003,
                "junction tag preserved"
            );
            Directory.Delete(junction);
            Passed("Windows junction retains native tag and target without traversal");
        }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Reject<OperationCanceledException>(() =>
            RecoveryCopy.InspectStructure(directory, false, cancellation.Token)
        );
        Passed("cancelled structure capture stops before metadata reads");
        return checks;
    }

    static byte[] Decode(JsonNode? value) => Convert.FromBase64String(Files.Text(value));

    [SupportedOSPlatform("windows")]
    static void SetDirectoryAcl(string path)
    {
        var info = new DirectoryInfo(path);
        var security = info.GetAccessControl();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(
            new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        );
        info.SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    static void VerifyDirectoryAcl(string path, byte[] bytes)
    {
        var captured = new RawSecurityDescriptor(bytes, 0);
        var actual = new DirectoryInfo(path).GetAccessControl(
            AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access
        );
        Require(
            captured.GetSddlForm(AccessControlSections.All)
                == actual.GetSecurityDescriptorSddlForm(AccessControlSections.All),
            "directory security descriptor"
        );
        Require(
            (captured.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0,
            "DACL protection"
        );
    }
}
