namespace Wpilib.Installer.Launcher;

internal static class ProcessOutput
{
    // Output delivery is not process ownership. If the consumer fails (for
    // example a full redirected log file), keep draining until the child exits.
    // Otherwise its next write can block forever while the launcher waits for it.
    public static async Task<IOException?> Forward(Stream source, Stream destination)
    {
        IOException? failure = null;
        var buffer = new byte[64 * 1024];
        int count;
        while ((count = await source.ReadAsync(buffer)) != 0)
        {
            if (failure is not null)
            {
                continue;
            }
            try
            {
                await destination.WriteAsync(buffer.AsMemory(0, count));
            }
            catch (IOException error)
            {
                failure = error;
            }
            catch (ObjectDisposedException error)
            {
                failure = new IOException("Output reader disconnected", error);
            }
        }
        return failure;
    }
}
