using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class InstallationStateTests
{
    public static void Run()
    {
        using var workspace = new Workspace();
        var path = Path.Combine(workspace.Path, "state.json");
        // A combined installation can exceed one publisher's metadata limit.
        // Preserve all records through a real atomic write/read and maintenance
        // rewrite, without widening reads of untrusted network metadata.
        var state = new JsonObject
        {
            ["schema"] = 1,
            ["packages"] = new JsonObject
            {
                ["org.example.sdk"] = new JsonObject
                {
                    ["version"] = "1.0.0",
                    ["records"] = new string('x', Storage.Limit),
                },
            },
        };
        Storage.Write(path, InstallationState.Encode(state));
        Reject(() => Storage.Object(path), "Aggregate state widened network metadata reads");
        var loaded = InstallationState.Read(path);
        if (!JsonNode.DeepEquals(state, loaded))
        {
            throw new Exception("Large installed state did not round-trip");
        }
        loaded["packages"]!["org.example.sdk"]!["version"] = "2.0.0";
        Storage.Write(path, InstallationState.Encode(loaded));
        if (
            Files.Text(InstallationState.Read(path)["packages"]!["org.example.sdk"]!["version"])
            != "2.0.0"
        )
        {
            throw new Exception("Large installed state could not be maintained");
        }
        // Oversized local input fails before parsing or allocating its body.
        using (var stream = File.OpenWrite(path))
        {
            stream.SetLength((long)InstallationState.Limit + 1);
        }
        Reject(() => InstallationState.Read(path), "Local state size limit was ignored");
        state["packages"] = new JsonObject
        {
            ["oversized"] = new string('x', InstallationState.Limit),
        };
        Reject(() => InstallationState.Encode(state), "Oversized planned state was accepted");
        Console.WriteLine("Passed aggregate installation state bounds and maintenance");
    }

    private static void Reject(Action action, string message)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
            return;
        }
        throw new Exception(message);
    }
}
