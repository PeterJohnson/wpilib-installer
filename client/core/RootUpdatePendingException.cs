namespace Wpilib.Installer;

/// <summary>
/// A bounded root-history pass stopped before reaching the repository's head.
/// The catalog layer persists verified progress before exposing this condition.
/// Keep the CLI identifier stable; the GUI classifies the type, not server text.
/// </summary>
public sealed class RootUpdatePendingException : IOException
{
    public RootUpdatePendingException()
        : base("root-update-pending") { }
}
