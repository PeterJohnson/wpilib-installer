using System.Net;

namespace Wpilib.Installer;

/// <summary>
/// Short recovery guidance for the UI. Keep the original exception in details;
/// classify by exception type, never by text supplied by a package or server.
/// </summary>
public static class OperationFailure
{
    public static string Summary(Exception error, bool changesStarted)
    {
        if (error is RecoveryRequiredException)
        {
            return "An interrupted installation needs recovery. Choose Recover interrupted operation to inspect its saved evidence before making more changes.";
        }
        if (changesStarted)
        {
            return "Package changes may have completed. Open details and inspect the installation before trying another operation.";
        }
        return error switch
        {
            ExistingInstallationException =>
                "This folder contains an existing installation. Remove the previous installation first, preserving your projects, then retry.",
            RootUpdatePendingException =>
                "Package source verification needs another step. Progress is saved. Retry to continue.",
            FileNotFoundException or DirectoryNotFoundException =>
                "A required file or folder is missing. Check the selected folder, bundle and downloaded archives.",
            UnauthorizedAccessException =>
                "Permission was denied. Check access to the selected files and installation folder.",
            InvalidDataException =>
                "A package file is incomplete or invalid. Download a complete copy or choose another source.",
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
                "TLS certificate validation failed. Check the server name, system clock and Network settings. Certificate checks cannot be bypassed.",
            HttpRequestException
            {
                StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            } =>
                "The package server denied access. Check your connection settings or contact the publisher.",
            HttpRequestException =>
                "The package server could not complete the request. Check your connection or proxy, then retry.",
            TaskCanceledException or TimeoutException =>
                "The request timed out. Check your connection, then retry.",
            _ =>
                "Package verification or preparation failed. Open details for the reason before retrying.",
        };
    }
}
