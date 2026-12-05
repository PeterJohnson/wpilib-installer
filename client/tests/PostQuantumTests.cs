using System.Text.Json.Nodes;
using Wpilib.Installer;

public static class PostQuantumTests
{
    public static async Task Run(string fixture)
    {
        var data = Storage.Object(fixture);
        foreach (var node in data["cases"]!.AsArray())
        {
            var item = node!.AsObject();
            bool verified = false;
            try
            {
                if (Files.Text(item["kind"]) == "archive")
                {
                    Archive.Signed(item["envelope"]!.AsObject(), Files.Text(item["key"]));
                }
                else
                {
                    TrustHistory.Verify(
                        item["envelope"]!.AsObject(),
                        item["root"]!.AsObject(),
                        Files.Text(item["role"])
                    );
                }
                verified = true;
            }
            catch (Exception error)
                when (error is IOException or ArgumentException or FormatException)
            {
                // Invalid keys, encodings and signatures must fail closed.
            }
            Archive.Require(
                verified == item["valid"]!.GetValue<bool>(),
                "Unexpected verification result: " + Files.Text(item["name"])
            );
        }
        foreach (var mode in new[] { "live", "cache" })
        {
            using var client = new Online(
                Archive.Canonical(data["trust"]!["root"]!),
                Files.Text(data["origin"]),
                Files.Text(data["state"]),
                mode,
                0
            );
            var result = await client.Fetch();
            Archive.Require(
                client.RootVersion == 2 && result["catalog"]!["revision"]!.GetValue<int>() == 1,
                "Post-quantum root rotation/catalog verification failed"
            );
        }
        Console.WriteLine(
            $"Passed {data["cases"]!.AsArray().Count} signature cases and live/cache root rotation."
        );
    }
}
