using Wpilib.Installer;

internal static class RetryTests
{
    public static void Run()
    {
        var original = new Request
        {
            Command = "install",
            Root = "/selected installation",
            Bundle = "/original bundle.zip",
            Packages = ["org.wpilib.java"],
            Assets = ["/browser archive.zip"],
            Profile = "java",
            ExpectedPlan = "approved-plan",
            AcceptLicenses = true,
            CloseApplications = [new string('a', 64)],
            ConfirmCacheCleanup = true,
            UiReport = "report.json",
            UiCommand = "install",
            UiCancelOn = "Downloading",
            Operation = "install",
        };
        var retry = new OperationRetry(original);
        original.Packages.Clear();
        original.Assets.Clear();
        original.Root = "/changed installation";
        var replay = retry.CreateRequest();
        if (
            retry.Command != "install"
            || replay.Root != "/selected installation"
            || replay.Bundle != "/original bundle.zip"
            || replay.Profile != "java"
            || !replay.Packages.SequenceEqual(["org.wpilib.java"])
            || !replay.Assets.SequenceEqual(["/browser archive.zip"])
        )
        {
            throw new Exception("Retry did not preserve the original user intent");
        }
        if (
            replay.ExpectedPlan is not null
            || replay.CloseApplications.Count != 0
            || replay.AcceptLicenses
            || replay.ConfirmCacheCleanup
            || replay.Operation is not null
            || replay.UiReport is not null
            || replay.UiCommand is not null
            || replay.UiCancelOn is not null
        )
        {
            throw new Exception("Retry retained approval or automation authority");
        }
        replay.Packages.Clear();
        replay.Assets.Clear();
        if (retry.CreateRequest().Packages.Count != 1 || retry.CreateRequest().Assets.Count != 1)
        {
            throw new Exception("A replay mutated the retained intent");
        }
        foreach (bool cached in new[] { false, true })
        {
            var source = new OperationRetry(
                new Request
                {
                    Command = "update",
                    Online = !cached,
                    Cached = cached,
                }
            ).CreateRequest();
            if (source.Online != !cached || source.Cached != cached)
            {
                throw new Exception("Retry changed the requested online/cache policy");
            }
        }
        using var operation = new OperationControl();
        if (operation.HasStartedApplying)
        {
            throw new Exception("Preparation incorrectly disallows retry");
        }
        operation.BeginApply();
        if (!operation.HasStartedApplying)
        {
            throw new Exception("Apply boundary did not disable retry");
        }
        // A verification failure must never be presented as a harmless outage,
        // and a failure after mutation must not invite a blind retry.
        if (
            !OperationFailure
                .Summary(new IOException("signature threshold failure"), false)
                .Contains("verification")
        )
        {
            throw new Exception("Verification failure was misclassified");
        }
        if (
            !OperationFailure
                .Summary(new HttpRequestException("network failed"), true)
                .Contains("inspect the installation")
        )
        {
            throw new Exception("Post-apply failure offered unsafe retry guidance");
        }
        if (
            OperationFailure
                .Summary(new InvalidDataException("untrusted detail"), false)
                .Contains("untrusted detail")
        )
        {
            throw new Exception("Untrusted diagnostic text replaced recovery guidance");
        }
        var pending = new RootUpdatePendingException();
        var continuing = OperationFailure.Summary(pending, false);
        if (
            pending.Message != "root-update-pending"
            || !continuing.Contains("Progress is saved. Retry to continue.")
            || OperationFailure.Summary(new IOException(pending.Message), false) == continuing
            || !OperationFailure.Summary(pending, true).Contains("inspect the installation")
        )
        {
            throw new Exception("Root-history continuation lost its typed, pre-apply guidance");
        }
        Console.WriteLine("Passed retry intent, approval reset and apply-boundary contracts");
    }
}
