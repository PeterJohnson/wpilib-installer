using Wpilib.Installer;

/// <summary>Localizable phases without interpreting publisher or worker log text.</summary>
internal static class ProgressText
{
    static string Bytes(long count) =>
        count < 1024 ? F("{0:N0} bytes", count)
        : count < 1024 * 1024 ? F("{0:N1} KiB", count / 1024.0)
        : F("{0:N1} MiB", count / (1024.0 * 1024));

    public static string Describe(OperationProgress progress) =>
        progress.Stage switch
        {
            OperationStage.CheckingInstallation => T("Checking the installation…"),
            OperationStage.CheckingSource => T("Checking package sources and verifying metadata…"),
            OperationStage.CopyingBundle => F(
                "Copying offline bundle: {0} of {1}. Verification follows.",
                Bytes(progress.Bytes),
                Bytes(progress.TotalBytes ?? 0)
            ),
            OperationStage.Planning => T("Checking package choices, dependencies and free space…"),
            OperationStage.PreparingPackages when progress.TotalBytes is > 0 => F(
                "Downloading and checking package files: {0:N0}% ({1} of {2}).",
                100.0 * progress.Bytes / progress.TotalBytes.Value,
                Bytes(progress.Bytes),
                Bytes(progress.TotalBytes.Value)
            ),
            OperationStage.PreparingPackages => progress.Bytes > 0
                ? F(
                    "Downloading and verifying package files… {0} downloaded this attempt.",
                    Bytes(progress.Bytes)
                )
                : T("Preparing and verifying package files… Cached files are checked before use."),
            OperationStage.ApplyingPackages => T(
                "Applying package changes. Cancellation is unavailable until this step finishes."
            ),
            OperationStage.SavingInstallation => T(
                "Checking installed packages and saving maintenance files. Please keep this window open."
            ),
            OperationStage.InspectingCache => T("Finding downloaded cache files for review…"),
            OperationStage.CleaningCache => T(
                "Removing reviewed cache files. Please wait for cleanup to finish."
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(progress)),
        };
}
