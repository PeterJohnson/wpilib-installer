using System.ComponentModel;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

public sealed record SpaceRequest(string Purpose, string Path, long Bytes);

public sealed record VolumeCapacity(string Id, string Path, long AvailableBytes, bool ReadOnly);

/// <summary>
/// Conservative additional-space estimates, grouped by the actual filesystem.
/// These are preflight observations, not reservations: quotas, shared storage
/// pools and other processes can still consume space after a successful check.
/// </summary>
public static class DiskSpace
{
    public const long Reserve = 64L * 1024 * 1024;

    public static JsonObject Assess(
        IEnumerable<SpaceRequest> requests,
        Func<string, VolumeCapacity>? probe = null
    )
    {
        probe ??= Inspect;
        var volumes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            Archive.Require(request.Bytes >= 0, "Invalid storage estimate");
            if (request.Bytes == 0)
            {
                continue;
            }
            var capacity = probe(request.Path);
            Archive.Require(capacity.AvailableBytes >= 0, "Invalid filesystem free-space result");
            if (!volumes.TryGetValue(capacity.Id, out var row))
            {
                row = new JsonObject
                {
                    ["filesystem"] = capacity.Id,
                    ["path"] = capacity.Path,
                    ["available_bytes"] = capacity.AvailableBytes,
                    ["read_only"] = capacity.ReadOnly,
                    ["additional_bytes"] = 0L,
                    ["allocations"] = new JsonArray(),
                };
                volumes.Add(capacity.Id, row);
            }
            // Multiple paths can be aliases for one filesystem. Sum allocations
            // there and retain the smallest observed availability during the probe.
            row["available_bytes"] = Math.Min(
                row["available_bytes"]!.GetValue<long>(),
                capacity.AvailableBytes
            );
            row["read_only"] = row["read_only"]!.GetValue<bool>() || capacity.ReadOnly;
            row["additional_bytes"] = checked(
                row["additional_bytes"]!.GetValue<long>() + request.Bytes
            );
            row["allocations"]!
                .AsArray()
                .Add(
                    (JsonNode)
                        new JsonObject
                        {
                            ["purpose"] = request.Purpose,
                            ["path"] = Path.GetFullPath(request.Path),
                            ["bytes"] = request.Bytes,
                        }
                );
        }
        bool sufficient = true;
        foreach (var row in volumes.Values)
        {
            var additional = row["additional_bytes"]!.GetValue<long>();
            var reserve = Math.Max(Reserve, additional / 20);
            var required = checked(additional + reserve);
            var fits =
                !row["read_only"]!.GetValue<bool>()
                && required <= row["available_bytes"]!.GetValue<long>();
            row["reserve_bytes"] = reserve;
            row["required_bytes"] = required;
            row["sufficient"] = fits;
            sufficient &= fits;
        }
        return new JsonObject
        {
            ["kind"] = "additional-space-estimate",
            ["sufficient"] = sufficient,
            ["filesystems"] = new JsonArray(volumes.Values.Select(v => (JsonNode)v).ToArray()),
        };
    }

    public static void RequireEnough(JsonObject estimate)
    {
        foreach (var row in estimate["filesystems"]!.AsArray())
        {
            if (row!["sufficient"]!.GetValue<bool>())
            {
                continue;
            }
            var path = Files.Text(row["path"]);
            if (row["read_only"]!.GetValue<bool>())
            {
                throw new IOException("Storage is read-only: " + path);
            }
            throw new IOException(
                $"Not enough free space at {path}: approximately {Display(row["required_bytes"]!.GetValue<long>())} additional space is needed; {Display(row["available_bytes"]!.GetValue<long>())} is available. Free space or choose another installation/temporary location and try again."
            );
        }
    }

    public static string Display(long bytes) => $"{bytes / (1024.0 * 1024):N1} MiB";

    public static long ExpandedZipBytes(Stream stream, bool metadataOnly = false)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        Archive.Require(zip.Entries.Count <= 200000, "Too many archive members");
        long total = 0;
        foreach (var member in zip.Entries)
        {
            if (
                metadataOnly
                && !(
                    member.FullName.EndsWith("/registry.json", StringComparison.Ordinal)
                    || member.FullName.EndsWith("/bundle-manifest.json", StringComparison.Ordinal)
                    || member.FullName.EndsWith("/release.json", StringComparison.Ordinal)
                    || member.FullName.EndsWith("/Updates.xml", StringComparison.Ordinal)
                )
            )
            {
                continue;
            }
            // Allow for filesystem allocation blocks and directory entries too.
            total = checked(total + member.Length + 4096);
            Archive.Require(
                total <= 101L * 1024 * 1024 * 1024,
                "Archive exceeds storage estimate limit"
            );
        }
        return total;
    }

    public static VolumeCapacity Inspect(string path)
    {
        var existing = Path.GetFullPath(path);
        while (!Directory.Exists(existing))
        {
            existing = Path.GetDirectoryName(existing)
                ?? throw new IOException("Cannot locate storage for " + path);
        }
        if (OperatingSystem.IsWindows())
        {
            if (!GetDiskFreeSpaceEx(existing, out var available, out _, out _))
            {
                throw Failure(existing);
            }
            var root = new char[32768];
            if (!GetVolumePathName(existing, root, (uint)root.Length))
            {
                throw Failure(existing);
            }
            var rootPath = new string(root).TrimEnd('\0');
            var name = new char[1024];
            // UNC shares may have no volume GUID. Their share root still provides
            // a stable grouping key; server-side shared-pool quotas remain external.
            var identity = GetVolumeNameForVolumeMountPoint(rootPath, name, (uint)name.Length)
                ? new string(name).TrimEnd('\0')
                : rootPath.ToUpperInvariant();
            if (!GetVolumeInformation(rootPath, 0, 0, out _, out _, out var flags, 0, 0))
            {
                throw Failure(existing);
            }
            return new VolumeCapacity(
                identity,
                rootPath,
                checked((long)available),
                (flags & 0x80000) != 0
            );
        }
        Archive.Require(IntPtr.Size == 8, "Storage probing requires a supported 64-bit client");
        if (OperatingSystem.IsMacOS())
        {
            if (MacStatVfs(existing, out var stats) != 0)
            {
                throw Failure(existing);
            }
            return Capacity(
                existing,
                stats.FileSystemId,
                stats.AvailableBlocks,
                stats.FragmentSize,
                stats.Flags
            );
        }
        if (LinuxStatVfs(existing, out var linux) != 0)
        {
            throw Failure(existing);
        }
        return Capacity(
            existing,
            linux.FileSystemId,
            linux.AvailableBlocks,
            linux.FragmentSize,
            linux.Flags
        );
    }

    static VolumeCapacity Capacity(
        string path,
        ulong id,
        ulong blocks,
        ulong fragmentSize,
        ulong flags
    )
    {
        Archive.Require(fragmentSize > 0, "Invalid filesystem allocation size");
        return new VolumeCapacity(
            "unix:" + id.ToString("x"),
            path,
            checked((long)(checked(blocks * fragmentSize))),
            (flags & 1) != 0
        );
    }

    static IOException Failure(string path) =>
        new(
            "Cannot inspect storage at "
                + path
                + ": "
                + new Win32Exception(Marshal.GetLastPInvokeError()).Message
        );

    // Linux x64 uses 64-bit fields followed by 24 reserved bytes.
    [StructLayout(LayoutKind.Sequential, Size = 112)]
    struct LinuxFileSystemStats
    {
        public ulong BlockSize,
            FragmentSize,
            Blocks,
            FreeBlocks,
            AvailableBlocks;
        public ulong Files,
            FreeFiles,
            AvailableFiles,
            FileSystemId,
            Flags,
            MaximumNameLength;
    }

    // Darwin's unsigned long fields are 64-bit, but fsblkcnt_t and fsfilcnt_t
    // remain unsigned int (32-bit), including on arm64. Do not share Linux's ABI.
    // https://github.com/apple-oss-distributions/Libc/blob/main/include/sys/statvfs.h
    // https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/_types.h
    [StructLayout(LayoutKind.Sequential)]
    struct MacFileSystemStats
    {
        public ulong BlockSize,
            FragmentSize;
        public uint Blocks,
            FreeBlocks,
            AvailableBlocks,
            Files,
            FreeFiles,
            AvailableFiles;
        public ulong FileSystemId,
            Flags,
            MaximumNameLength;
    }

    [DllImport("libc", EntryPoint = "statvfs", SetLastError = true)]
    static extern int LinuxStatVfs(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out LinuxFileSystemStats stats
    );

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "statvfs", SetLastError = true)]
    static extern int MacStatVfs(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out MacFileSystemStats stats
    );

    [DllImport(
        "kernel32.dll",
        EntryPoint = "GetDiskFreeSpaceExW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpaceEx(
        string path,
        out ulong available,
        out ulong total,
        out ulong free
    );

    [DllImport(
        "kernel32.dll",
        EntryPoint = "GetVolumePathNameW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetVolumePathName(string path, [Out] char[] buffer, uint length);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "GetVolumeNameForVolumeMountPointW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetVolumeNameForVolumeMountPoint(
        string path,
        [Out] char[] buffer,
        uint length
    );

    [DllImport(
        "kernel32.dll",
        EntryPoint = "GetVolumeInformationW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetVolumeInformation(
        string path,
        nint name,
        uint nameLength,
        out uint serial,
        out uint maximumNameLength,
        out uint flags,
        nint format,
        uint formatLength
    );
}
