using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>Bounded object positions, including resumed prefixes and verified cached files.
/// Absolute positions can move backwards when a server restarts a transfer; retries
/// and shared objects must never count the same bytes twice.</summary>
internal sealed class PackageProgress
{
    readonly object gate = new();
    readonly Dictionary<string, (long Size, long Position)> objects = new();
    readonly OperationControl control;
    long completed;

    internal PackageProgress(IEnumerable<JsonNode> records, OperationControl control)
    {
        this.control = control;
        foreach (var record in records)
        {
            var hash = Files.Text(record["sha256"]);
            long size = record["size"]!.GetValue<long>();
            Archive.Require(size >= 0, "Invalid package progress size");
            if (objects.TryGetValue(hash, out var existing))
                Archive.Require(existing.Size == size, "Conflicting package progress sizes");
            else
                objects.Add(hash, (size, 0));
        }
        control.Stage(
            OperationStage.PreparingPackages,
            objects.Count == 0 ? null : objects.Values.Sum(v => v.Size)
        );
    }

    internal void Report(JsonNode record, long position)
    {
        lock (gate)
        {
            var hash = Files.Text(record["sha256"]);
            var item = objects[hash];
            Archive.Require(
                position >= 0 && position <= item.Size,
                "Invalid package progress position"
            );
            completed = checked(completed + position - item.Position);
            objects[hash] = (item.Size, position);
            control.PackageBytes(completed);
        }
    }
}
