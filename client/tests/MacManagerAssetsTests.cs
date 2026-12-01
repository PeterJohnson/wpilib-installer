using Wpilib.Installer;

static class MacManagerAssetsTests
{
    public static void Run()
    {
        var temporary = Directory.CreateTempSubdirectory("mac-manager-assets-").FullName;
        try
        {
            var contents = Path.Combine(temporary, "source.app", "Contents");
            var executable = Path.Combine(contents, "MacOS", "wpilib-manager");
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            Directory.CreateDirectory(Path.Combine(contents, "_CodeSignature"));
            File.WriteAllText(executable, "fixture executable");
            var root = Path.Combine(temporary, "installed");
            Directory.CreateDirectory(root);
            foreach (var (_, path) in MacManagerAssets.Paths)
                File.WriteAllText(Path.Combine(contents, path), path);
            var collected = MacManagerAssets.Collect(executable, root);
            if (collected.Count != 3 || !collected.ContainsKey("mac-ticket"))
                throw new Exception("Missing macOS signature or notarization asset");
            foreach (var (name, source) in collected)
            {
                var destination = Path.Combine(root, MacManagerAssets.Relative(name));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }
            File.Delete(collected["mac-ticket"]);
            try
            {
                MacManagerAssets.Collect(executable, root);
                throw new Exception("Unsigned replacement silently dropped the retained ticket");
            }
            catch (IOException) { }
            if (!File.Exists(Path.Combine(root, MacManagerAssets.Relative("mac-ticket"))))
                throw new Exception("Retained ticket was changed during validation");
        }
        finally
        {
            Directory.Delete(temporary, true);
        }
        Console.WriteLine("Passed retained macOS signing asset contracts");
    }
}
