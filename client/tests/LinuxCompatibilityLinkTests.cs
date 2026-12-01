using Wpilib.Installer;

internal static class LinuxCompatibilityLinkTests
{
    public static void Run()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var work = new Workspace();
        string home = Path.Combine(work.Path, "home");
        string data = Path.Combine(work.Path, "data");
        string root = Path.Combine(data, "wpilib", "2027_alpha7");
        string path = Path.Combine(home, "wpilib", "2027_alpha7");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "project.txt"), "preserved");
        void Require(bool condition)
        {
            if (!condition)
                throw new Exception("Linux compatibility contract failed");
        }
        void Reject(Action action)
        {
            try
            {
                action();
            }
            catch (IOException)
            {
                return;
            }
            throw new Exception("Unsafe compatibility path accepted");
        }
        Require(LinuxCompatibilityLink.ForRoot(root, "2027_alpha7", home, data) == path);
        Require(LinuxCompatibilityLink.ForRoot(work.Path, "2027_alpha7", home, data) is null);
        Require(LinuxCompatibilityLink.ForRoot(path, "2027_alpha7", home, home) is null);
        LinuxCompatibilityLink.Require(root, path, "2027_alpha7", home);
        Require(!Directory.Exists(Path.GetDirectoryName(path)));
        // A crash after publication can repeat it without replacing the alias.
        Reject(() =>
            LinuxCompatibilityLink.Publish(root, path, "2027_alpha7", home, _ =>
                throw new IOException("interruption")
            )
        );
        Require(new FileInfo(path).LinkTarget == root);
        LinuxCompatibilityLink.Publish(root, path, "2027_alpha7", home, _ => { });
        Require(File.ReadAllText(Path.Combine(path, "project.txt")) == "preserved");
        File.Delete(path);
        // Equivalent relative aliases can be reused without being rewritten.
        string relative = Path.GetRelativePath(Path.GetDirectoryName(path)!, root);
        Directory.CreateSymbolicLink(path, relative);
        LinuxCompatibilityLink.Publish(root, path, "2027_alpha7", home, _ => { });
        Require(new FileInfo(path).LinkTarget == relative);
        File.Delete(path);
        foreach (var type in new[] { "file", "directory", "link" })
        {
            if (type == "file")
                File.WriteAllText(path, "foreign");
            else if (type == "directory")
                Directory.CreateDirectory(path);
            else
                Directory.CreateSymbolicLink(path, Path.Combine(work.Path, "missing"));
            Reject(() => LinuxCompatibilityLink.Publish(root, path, "2027_alpha7", home, _ => { }));
            if (type == "directory")
                Directory.Delete(path);
            else
                File.Delete(path);
        }
        string parent = Path.GetDirectoryName(path)!;
        Directory.Delete(parent);
        Directory.CreateSymbolicLink(parent, data);
        Reject(() => LinuxCompatibilityLink.Publish(root, path, "2027_alpha7", home, _ => { }));
        File.Delete(parent);
        Reject(() =>
            LinuxCompatibilityLink.Require(
                root,
                Path.Combine(work.Path, "outside"),
                "2027_alpha7",
                home
            )
        );
        Require(File.ReadAllText(Path.Combine(root, "project.txt")) == "preserved");
        Console.WriteLine("Passed Linux compatibility alias publication and conflict contracts");
    }
}
