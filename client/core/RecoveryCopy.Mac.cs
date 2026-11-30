using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Wpilib.Installer;

internal static partial class RecoveryCopy
{
    static void CopyMac(
        FileStream input,
        FileStream output,
        CancellationToken token,
        Action<long>? progress
    )
    {
        var state = CopyStateAllocate();
        if (state == IntPtr.Zero)
            throw NativeFailure("allocate file copy state");
        ExceptionDispatchInfo? callbackError = null;
        MacCopyCallback callback = (what, stage, copyState, source, destination, context) =>
        {
            // Never unwind a managed exception through the native copy callback.
            try
            {
                token.ThrowIfCancellationRequested();
                if (stage == 3) // COPYFILE_ERR: do not skip metadata failures.
                    return 2;
                if (what == 4 && stage == 4) // COPYFILE_COPY_DATA / PROGRESS
                {
                    CheckNative(CopyStateGet(copyState, 8, out long copied), "read copy progress");
                    progress?.Invoke(copied);
                    token.ThrowIfCancellationRequested();
                }
                return 0;
            }
            catch (Exception error)
            {
                callbackError = ExceptionDispatchInfo.Capture(error);
                return 2; // COPYFILE_QUIT
            }
        };
        try
        {
            CheckNative(
                CopyStateSet(state, 6, Marshal.GetFunctionPointerForDelegate(callback)),
                "set copy progress callback"
            );
            int result = CopyFileDescriptors(Descriptor(input), Descriptor(output), state, 15); // ACL | STAT | XATTR | DATA
            var failure = result < 0 ? NativeFailure("copy file and macOS metadata") : null;
            callbackError?.Throw();
            token.ThrowIfCancellationRequested();
            if (failure != null)
                throw failure;
        }
        finally
        {
            GC.KeepAlive(callback);
            CopyStateFree(state);
        }
    }

    static string MacAcl(int descriptor) => MacAcl(GetAcl(descriptor));

    static string MacAcl(IntPtr acl)
    {
        if (acl == IntPtr.Zero)
        {
            // An existing object's FILESEC_ACL property may be absent (ENOENT).
            // Path callers separately check type before and after capture, so a
            // deleted path cannot pass as an empty ACL. Other errors stay fatal.
            if (Marshal.GetLastPInvokeError() == 2)
                return "";
            throw NativeFailure("read file ACL");
        }
        try
        {
            var text = AclText(acl, out nint size);
            if (text == IntPtr.Zero)
                throw NativeFailure("read ACL text");
            try
            {
                Archive.Require(size >= 0 && size <= 1024 * 1024, "ACL exceeded backup limit");
                var bytes = new byte[(int)size];
                Marshal.Copy(text, bytes, 0, bytes.Length);
                return StrictUtf8.GetString(bytes);
            }
            finally
            {
                AclFree(text);
            }
        }
        finally
        {
            AclFree(acl);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int MacCopyCallback(
        int what,
        int stage,
        IntPtr state,
        IntPtr source,
        IntPtr destination,
        IntPtr context
    );
    const string MacLibrary = "/usr/lib/libSystem.B.dylib";

    [DllImport(MacLibrary, EntryPoint = "copyfile_state_alloc", SetLastError = true)]
    static extern IntPtr CopyStateAllocate();

    [DllImport(MacLibrary, EntryPoint = "copyfile_state_free")]
    static extern int CopyStateFree(IntPtr state);

    [DllImport(MacLibrary, EntryPoint = "copyfile_state_set", SetLastError = true)]
    static extern int CopyStateSet(IntPtr state, uint flag, IntPtr value);

    [DllImport(MacLibrary, EntryPoint = "copyfile_state_get", SetLastError = true)]
    static extern int CopyStateGet(IntPtr state, uint flag, out long value);

    [DllImport(MacLibrary, EntryPoint = "fcopyfile", SetLastError = true)]
    static extern int CopyFileDescriptors(int source, int destination, IntPtr state, uint flags);

    [DllImport(MacLibrary, EntryPoint = "acl_get_fd", SetLastError = true)]
    static extern IntPtr GetAcl(int descriptor);

    [DllImport(MacLibrary, EntryPoint = "acl_to_text", SetLastError = true)]
    static extern IntPtr AclText(IntPtr acl, out nint length);

    [DllImport(MacLibrary, EntryPoint = "acl_free")]
    static extern int AclFree(IntPtr value);
}
