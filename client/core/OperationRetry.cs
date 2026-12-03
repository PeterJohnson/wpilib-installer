namespace Wpilib.Installer;

/// <summary>
/// Retains user intent for another attempt, never approval or verifier output.
/// Both capture and replay copy mutable lists so subsequent UI edits cannot
/// silently change the request represented by the Retry button.
/// </summary>
public sealed class OperationRetry
{
    readonly Request intent;

    public OperationRetry(Request request) => intent = Intent(request);

    public string Command => intent.Command!;

    public Request CreateRequest() => Intent(intent);

    static Request Intent(Request request) =>
        new()
        {
            Command = request.Command,
            Root = request.Root,
            Bundle = request.Bundle,
            Online = request.Online,
            Cached = request.Cached,
            Packages = [.. request.Packages],
            Assets = [.. request.Assets],
            DownloadAssets = request.DownloadAssets,
            Profile = request.Profile,
        };
}
