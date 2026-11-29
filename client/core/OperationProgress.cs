namespace Wpilib.Installer;

public enum OperationStage
{
    CheckingInstallation,
    CheckingSource,
    CopyingBundle,
    Planning,
    PreparingPackages,
    ApplyingPackages,
    SavingInstallation,
    InspectingCache,
    CleaningCache,
}

/// <summary>
/// A snapshot of the current phase, not an estimate of overall completion.
/// Byte counts mean copied bundle bytes or newly downloaded package bytes.
/// Only a bundle copy has a known total; cached/resumed data is not counted
/// as new network traffic. Progress never grants verification or apply consent.
/// </summary>
public sealed record OperationProgress(
    OperationStage Stage,
    long Bytes = 0,
    long? TotalBytes = null
);
