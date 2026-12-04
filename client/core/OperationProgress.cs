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
/// Byte counts mean copied bundle bytes or package object positions, including
/// resumed prefixes and verified cached objects when a package total is supplied.
/// Without a total, package bytes count new network traffic only.
/// Progress never grants verification or apply consent.
/// </summary>
public sealed record OperationProgress(
    OperationStage Stage,
    long Bytes = 0,
    long? TotalBytes = null
);
