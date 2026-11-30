using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Wpilib.Installer;

// Journal barriers are separate from ordinary cache writes. A successfully
// returned transition must precede the next destructive action. Unsupported or
// failing barriers are errors, never permission to run Qt without a journal.
internal static class DurableFile
{
    public static void Flush(FileStream stream)
    {
        stream.Flush(true);
        if (OperatingSystem.IsMacOS())
        {
            Check(MacFullSync(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), 51, 0));
        }
    }

    public static void DirectoryBarrier(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Windows transitions use MoveFileExW with WRITE_THROUGH.
        }
        var descriptor = OperatingSystem.IsMacOS() ? MacOpen(directory, 0) : UnixOpen(directory, 0);
        Check(descriptor);
        try
        {
            Check(OperatingSystem.IsMacOS() ? MacSync(descriptor) : UnixSync(descriptor));
        }
        finally
        {
            if (OperatingSystem.IsMacOS())
                MacClose(descriptor);
            else
                UnixClose(descriptor);
        }
    }

    public static void Move(string source, string destination, bool overwrite = false)
    {
        if (OperatingSystem.IsWindows())
        {
            if (
                !WindowsMove(WindowsPath(source), WindowsPath(destination), 8 | (overwrite ? 1 : 0))
            )
            {
                throw Failure();
            }
        }
        else
        {
            if (Directory.Exists(source))
                Directory.Move(source, destination);
            else
                File.Move(source, destination, overwrite);
            DirectoryBarrier(Path.GetDirectoryName(destination)!);
            if (Path.GetDirectoryName(source) != Path.GetDirectoryName(destination))
            {
                DirectoryBarrier(Path.GetDirectoryName(source)!);
            }
            // fsync(directory) orders the name change; macOS also needs a drive
            // cache barrier after that ordering point. Use a regular file handle.
            if (OperatingSystem.IsMacOS() && File.Exists(destination))
            {
                using var file = new FileStream(
                    destination,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read
                );
                Flush(file);
            }
        }
    }

    static string WindowsPath(string path)
    {
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    public static void Write(string path, byte[] bytes)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = NewFile(temporary))
            {
                file.Write(bytes);
                Flush(file);
            }
            Move(temporary, path, true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static FileStream NewFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = (UnixFileMode)384;
        return new FileStream(path, options);
    }

    static void Check(int result)
    {
        if (result < 0)
            throw Failure();
    }

    static IOException Failure() =>
        new(
            "Could not durably save the installation operation",
            new Win32Exception(Marshal.GetLastPInvokeError())
        );

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    static extern int UnixOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    static extern int UnixSync(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    static extern int UnixClose(int descriptor);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "open", SetLastError = true)]
    static extern int MacOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fsync", SetLastError = true)]
    static extern int MacSync(int descriptor);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "close")]
    static extern int MacClose(int descriptor);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fcntl", SetLastError = true)]
    static extern int MacFullSync(int descriptor, int command, int argument);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "MoveFileExW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WindowsMove(string existing, string replacement, int flags);
}
