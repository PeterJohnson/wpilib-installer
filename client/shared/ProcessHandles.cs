using System.Diagnostics;

namespace Wpilib.Installer.Processes;

internal static class ProcessHandles
{
    public static void OnlyStandard(ProcessStartInfo start)
    {
        if (OperatingSystem.IsWindows())
        {
            // StartDetached assigns NUL to standard streams, but Windows still
            // inherits other inheritable handles unless this list is explicit.
            // In particular, an old stdout pipe must not stay open in a tool
            // after its launching manager has returned the command result.
            // Explicitly redirected standard streams remain inherited normally.
            start.InheritedHandles = [];
        }
    }
}
