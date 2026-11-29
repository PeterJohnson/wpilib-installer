using System.Runtime.InteropServices;

/// <summary>
/// Keep the bundled text shaper's internal calls bound to its own ABI. Host
/// FreeType can load another HarfBuzz globally; mixing the two libraries' font
/// objects aborts during text layout on newer Linux desktops.
/// </summary>
internal static class LinuxTextRuntime
{
    static IntPtr library;

    public static void Initialize()
    {
        if (!OperatingSystem.IsLinux() || library != IntPtr.Zero)
        {
            return;
        }
        const string name = "libHarfBuzzSharp.so";
        var path = Path.Combine(AppContext.BaseDirectory, name);
        if (!File.Exists(path))
        {
            // Managed developer builds keep NuGet native assets under runtimes/;
            // the public native application always extracts the flat layout.
            var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            path = Path.Combine(
                AppContext.BaseDirectory,
                "runtimes",
                "linux-" + architecture,
                "native",
                name
            );
        }
        if (!File.Exists(path))
        {
            throw new DllNotFoundException("The bundled Linux text runtime is missing");
        }

        // Resolve all relocations now and prefer this library's definitions over
        // global host symbols. Keep the handle for the GUI process lifetime;
        // HarfBuzzSharp subsequently opens the same file through normal P/Invoke.
        const int rtldNow = 2,
            rtldDeepBind = 8;
        library = Dlopen(path, rtldNow | rtldDeepBind);
        if (library == IntPtr.Zero)
        {
            throw new DllNotFoundException(
                "Cannot load the bundled Linux text runtime: " + Marshal.PtrToStringUTF8(Dlerror())
            );
        }
    }

    [DllImport("libdl.so.2", EntryPoint = "dlopen")]
    static extern IntPtr Dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, int flags);

    [DllImport("libdl.so.2", EntryPoint = "dlerror")]
    static extern IntPtr Dlerror();
}
