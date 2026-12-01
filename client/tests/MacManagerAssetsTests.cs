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
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(contents, path))!);
                File.WriteAllText(Path.Combine(contents, path), path);
            }
            var collected = MacManagerAssets.Collect(executable, root);
            if (
                collected.Count != 4
                || !collected.ContainsKey("mac-ticket")
                || !collected.ContainsKey("mac-icon")
            )
                throw new Exception("Missing macOS icon, signature or notarization asset");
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
            File.Copy(
                Path.Combine(root, MacManagerAssets.Relative("mac-ticket")),
                collected["mac-ticket"]
            );
            File.Delete(collected["mac-icon"]);
            try
            {
                MacManagerAssets.Collect(executable, root);
                throw new Exception("Replacement silently dropped the retained app icon");
            }
            catch (IOException) { }
        }
        finally
        {
            Directory.Delete(temporary, true);
        }
        Console.WriteLine("Passed retained macOS signing asset contracts");
    }
}
