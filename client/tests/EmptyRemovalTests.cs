using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class EmptyRemovalTests
{
    static async Task Reject(Func<Task<JsonObject>> action)
    {
        try
        {
            await action();
        }
        catch (IOException)
        {
            return;
        }
        throw new Exception("Invalid empty-removal request was accepted");
    }

    public static async Task Run()
    {
        using var work = new Workspace();
        var root = Path.Combine(work.Path, "installation");
        Directory.CreateDirectory(root);
        var source = new JsonObject
        {
            ["registry_id"] = "empty-removal-fixture",
            ["season"] = "2027",
            ["channel"] = "test",
            ["target"] = Installation.Target,
            ["public_key"] = "fixture-only",
        };
        var binding = source.DeepClone().AsObject();
        binding.Remove("public_key");
        binding["archive_key"] = "fixture-only";
        var state = new JsonObject
        {
            ["schema"] = 1,
            ["binding"] = binding,
            ["packages"] = new JsonObject(),
            ["inventory"] = new JsonObject(),
            ["registry"] = new JsonObject
            {
                ["registry_id"] = "empty-removal-fixture",
                ["registry_revision"] = 1,
                ["registry_sha256"] = new string('a', 64),
            },
        };
        var path = Path.Combine(root, ".wpilib-manager.json");
        var bytes = InstallationState.Encode(state);
        File.WriteAllBytes(path, bytes);
        var userFile = Path.Combine(root, "user-project.txt");
        File.WriteAllText(userFile, "preserve user files");
        var resource = Installation.Resource;
        try
        {
            // Deliberately provide no worker, retained bundle or public application.
            // An empty removal must read only bootstrap and installed records.
            Installation.Resource = name =>
                name == "bootstrap.json"
                    ? new MemoryStream(Archive.Canonical(source))
                    : throw new Exception("Empty removal requested a worker resource");
            async Task<JsonObject> Execute(string command, string? expected = null)
            {
                using var control = new OperationControl();
                var result = await Installation.Execute(
                    new Request
                    {
                        Root = root,
                        Command = command,
                        Operation = command == "plan" ? "uninstall" : null,
                        ExpectedPlan = expected,
                    },
                    _ => { },
                    control
                );
                if (control.HasStartedApplying)
                    throw new Exception("Empty removal crossed the mutation boundary");
                return result;
            }

            var plan = await Execute("plan");
            if (plan["changes"]!.AsArray().Count != 0 || plan["changed"]!.GetValue<bool>())
                throw new Exception("Empty removal proposed changes");
            var approved = Files.Text(plan["plan_id"]);
            foreach (var expected in new[] { null, approved })
            {
                var result = await Execute("uninstall", expected);
                if (
                    result["changed"]!.GetValue<bool>()
                    || result["inventory"]!.AsObject().Count != 0
                )
                    throw new Exception("Empty removal changed inventory");
            }
            await Reject(() => Execute("uninstall", new string('0', 64)));
            await Reject(() => Execute("remove"));
            if (
                !File.ReadAllBytes(path).SequenceEqual(bytes)
                || File.ReadAllText(userFile) != "preserve user files"
                || Directory.GetFileSystemEntries(root).Length != 2
                || Directory.Exists(Path.Combine(work.Path, ".installation.operation"))
            )
                throw new Exception("Empty removal altered the installation or created a journal");

            // Local state and actual Qt inventory still have to agree. The no-op
            // must not hide a damaged installation or act on a different scope.
            state["packages"]!["org.example.tool"] = new JsonObject
            {
                ["id"] = "org.example.tool",
                ["version"] = "1.0.0",
            };
            File.WriteAllBytes(path, InstallationState.Encode(state));
            await Reject(() => Execute("uninstall", approved));
            state["packages"] = new JsonObject();
            state["binding"]!["channel"] = "different";
            File.WriteAllBytes(path, InstallationState.Encode(state));
            await Reject(() => Execute("uninstall", approved));
            File.Delete(path);
            await Reject(() => Execute("uninstall"));
        }
        finally
        {
            Installation.Resource = resource;
        }
        Console.WriteLine(
            "Passed empty-removal consent, plan binding, inventory and no-mutation contracts"
        );
    }
}
