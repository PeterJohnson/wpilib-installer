using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace Wpilib.Installer;

internal static partial class WindowsShortcut
{
    // The shell owns .lnk serialization. Generated COM wrappers also work in NativeAOT.
    [SupportedOSPlatform("windows")]
    internal static byte[] Create(string executable, string[] arguments, string work)
    {
        int initialized = CoInitializeEx(IntPtr.Zero, 0);
        if (initialized < 0 && initialized != unchecked((int)0x80010106))
        {
            Marshal.ThrowExceptionForHR(initialized);
        }
        try
        {
            Guid clsid = new("00021401-0000-0000-C000-000000000046");
            Guid iid = typeof(IShellLinkW).GUID;
            Marshal.ThrowExceptionForHR(
                CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out var pointer)
            );
            object instance;
            try
            {
                instance = new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(
                    pointer,
                    CreateObjectFlags.UniqueInstance
                );
            }
            finally
            {
                Marshal.Release(pointer);
            }
            var link = (IShellLinkW)instance;
            var persist = (IPersistFile)instance;
            Marshal.ThrowExceptionForHR(link.SetPath(executable));
            Marshal.ThrowExceptionForHR(
                link.SetArguments(string.Join(' ', arguments.Select(Quote)))
            );
            Marshal.ThrowExceptionForHR(link.SetIconLocation(executable, 0));
            string temporary = Path.Combine(work, Guid.NewGuid().ToString("N") + ".lnk");
            try
            {
                Marshal.ThrowExceptionForHR(persist.Save(temporary, true));
                return Storage.ReadBounded(temporary, 128 * 1024, "shell link");
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        finally
        {
            if (initialized >= 0)
            {
                CoUninitialize();
            }
        }
    }

    internal static string Quote(string value)
    {
        Archive.Require(
            !value.Contains('"') && !value.Any(char.IsControl),
            "Invalid Windows shortcut argument"
        );
        int trailing = value.Length - value.TrimEnd('\\').Length;
        return "\"" + value + new string('\\', trailing) + "\"";
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr reserved, uint mode);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        ref Guid clsid,
        IntPtr outer,
        uint context,
        ref Guid iid,
        out IntPtr pointer
    );
}
