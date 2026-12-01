using System.Net;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static class CoordinatorFailure
{
    // Only local exception types select guidance. Never infer an error category
    // from text supplied by a publisher, proxy or package.
    public static JsonObject Encode(Exception error) =>
        new()
        {
            ["kind"] = "error",
            ["category"] = error switch
            {
                RecoveryRequiredException => "recovery-required",
                ExistingInstallationException => "existing-installation",
                RootUpdatePendingException => "root-pending",
                FileNotFoundException => "file-missing",
                DirectoryNotFoundException => "directory-missing",
                UnauthorizedAccessException => "permission",
                InvalidDataException => "invalid-data",
                HttpRequestException => "http",
                TaskCanceledException => "task-cancelled",
                OperationCanceledException => "cancelled",
                TimeoutException => "timeout",
                _ => "io",
            },
            ["installation"] = error switch
            {
                RecoveryRequiredException recovery => recovery.Root,
                ExistingInstallationException existing => existing.Root,
                _ => null,
            },
            ["message"] = error.Message,
            ["details"] = error.ToString(),
            ["http_error"] = error is HttpRequestException http ? (int)http.HttpRequestError : null,
            ["http_status"] = error is HttpRequestException { StatusCode: { } status }
                ? (int)status
                : null,
        };

    public static Exception Decode(JsonObject value) =>
        Files.Text(value["category"]) switch
        {
            "recovery-required" => new RecoveryRequiredException(Files.Text(value["installation"])),
            "existing-installation" => new ExistingInstallationException(
                Files.Text(value["installation"])
            ),
            "root-pending" => new RootUpdatePendingException(),
            "file-missing" => new FileNotFoundException(Files.Text(value["message"])),
            "directory-missing" => new DirectoryNotFoundException(Files.Text(value["message"])),
            "permission" => new UnauthorizedAccessException(Files.Text(value["message"])),
            "invalid-data" => new InvalidDataException(Files.Text(value["message"])),
            "http" => new HttpRequestException(
                (HttpRequestError)value["http_error"]!.GetValue<int>(),
                Files.Text(value["message"]),
                null,
                value["http_status"] is null
                    ? null
                    : (HttpStatusCode)value["http_status"]!.GetValue<int>()
            ),
            "task-cancelled" => new TaskCanceledException(Files.Text(value["message"])),
            "cancelled" => new OperationCanceledException(Files.Text(value["message"])),
            "timeout" => new TimeoutException(Files.Text(value["message"])),
            "io" => new IOException(Files.Text(value["message"])),
            _ => new IOException("Unsupported private coordinator failure category"),
        };
}
