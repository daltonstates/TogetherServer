using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TogetherServer;

internal sealed class CustomConsoleFileSource
{
    private const int AnchorBytes = 64;
    private const int MaximumReadPerPoll = 256 * 1024;
    private readonly string path;
    private readonly byte[] anchor = new byte[AnchorBytes];
    private int anchorLength;
    private FileIdentity? lastFile;
    private long cursor;
    private bool skipFirstFile;

    internal CustomConsoleFileSource(string workingDirectory, string? relative, string ownedLogPath)
    {
        if (string.IsNullOrEmpty(relative) || relative.Length > 1024 || Path.IsPathRooted(relative) ||
            relative.Any(character => char.IsControl(character) ||
                character is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*'))
            throw new InvalidDataException("The Custom log must be a relative file under the working directory.");
        var parts = relative.Split('/');
        if (parts.Any(part => part.Length is 0 or > 255 || part is "." or ".." ||
            part.EndsWith(' ') || part.EndsWith('.') || IsDeviceName(part)))
            throw new InvalidDataException("The Custom log path contains an unsupported component.");
        path = Path.GetFullPath(Path.Combine(workingDirectory, Path.Combine(parts)));
        if (path.Equals(ownedLogPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Custom log source cannot be its own capture output.");
    }

    internal void Checkpoint()
    {
        try
        {
            using var stream = OpenRead(out var identity);
            lastFile = identity;
            cursor = stream.Length;
            stream.Position = Math.Max(0, cursor - AnchorBytes);
            anchorLength = (int)(cursor - stream.Position);
            stream.ReadExactly(anchor.AsSpan(0, anchorLength));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidDataException)
        {
            // An uninspected preexisting log may contain output from earlier runs.
            lastFile = null;
            skipFirstFile = true;
        }
    }

    internal async Task FollowAsync(Action<ReadOnlyMemory<byte>> append, Action rotated,
        Action unavailable, CancellationToken stopping)
    {
        var bytes = new byte[8192];
        var compare = new byte[AnchorBytes];
        var reportedUnavailable = false;
        while (true)
        {
            // One last bounded read after the exact game exits gives the server a chance to flush.
            var finish = stopping.IsCancellationRequested;
            var readToken = finish ? CancellationToken.None : stopping;
            try
            {
                using var stream = OpenRead(out var identity);
                if (lastFile != identity || !await ContainsAnchorAsync(stream, compare, readToken))
                {
                    if (lastFile is not null) rotated();
                    cursor = 0;
                    anchorLength = 0;
                    lastFile = identity;
                }
                if (skipFirstFile)
                {
                    skipFirstFile = false;
                    cursor = stream.Length;
                    stream.Position = Math.Max(0, cursor - AnchorBytes);
                    var count = (int)(cursor - stream.Position);
                    await stream.ReadExactlyAsync(anchor.AsMemory(0, count), readToken);
                    anchorLength = count;
                }

                stream.Position = cursor;
                for (var total = 0; total < MaximumReadPerPoll;)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(0,
                        Math.Min(bytes.Length, MaximumReadPerPoll - total)), readToken);
                    if (read == 0) break;
                    append(bytes.AsMemory(0, read));
                    RememberAnchor(bytes.AsSpan(0, read));
                    cursor += read;
                    total += read;
                }
                reportedUnavailable = false;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3) { }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or
                                       InvalidDataException)
            {
                if (!reportedUnavailable) unavailable();
                reportedUnavailable = true;
            }

            if (finish) return;
            try { await Task.Delay(200, stopping); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        }
    }

    private async Task<bool> ContainsAnchorAsync(FileStream stream, byte[] compare,
        CancellationToken cancellationToken)
    {
        if (stream.Length < cursor) return false;
        stream.Position = cursor - anchorLength;
        try { await stream.ReadExactlyAsync(compare.AsMemory(0, anchorLength), cancellationToken); }
        catch (EndOfStreamException) { return false; }
        return compare.AsSpan(0, anchorLength).SequenceEqual(anchor.AsSpan(0, anchorLength));
    }

    private void RememberAnchor(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= AnchorBytes)
        {
            bytes[^AnchorBytes..].CopyTo(anchor);
            anchorLength = AnchorBytes;
            return;
        }
        var keep = Math.Min(anchorLength, AnchorBytes - bytes.Length);
        anchor.AsSpan(anchorLength - keep, keep).CopyTo(anchor);
        bytes.CopyTo(anchor.AsSpan(keep));
        anchorLength = keep + bytes.Length;
    }

    private FileStream OpenRead(out FileIdentity identity)
    {
        // Check the path's directories before the open, then obtain the actual handle
        // path and attributes before reading. Allow the game to append or rotate its log.
        RequireUnlinkedDirectories(path);
        var handle = CreateFileW(path, 0x80000000 /* GENERIC_READ */, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0x40200000 /* overlapped + open reparse point */, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            identity = VerifyRegularFile(handle, path);
            RequireUnlinkedDirectories(path);
            return new FileStream(handle, FileAccess.Read, 8192, isAsync: true);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static FileStream OpenOwnedOutput(string path)
    {
        RequireUnlinkedDirectories(path);
        var handle = CreateFileW(path, 0xC0000000 /* GENERIC_READ | GENERIC_WRITE */,
            FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.CreateNew,
            0x40200000 /* overlapped + open reparse point */, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            VerifyRegularFile(handle, path);
            RequireUnlinkedDirectories(path);
            return new FileStream(handle, FileAccess.Write, 64 * 1024, isAsync: true);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static void RequireUnlinkedDirectories(string path)
    {
        for (var directory = new FileInfo(path).Directory; directory is not null; directory = directory.Parent)
        {
            // Missing directories can be created by the server after launch.
            if (!directory.Exists) continue;
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The Custom capture path contains a filesystem link.");
        }
    }

    internal static FileIdentity VerifyRegularFile(SafeFileHandle handle, string expectedPath)
    {
        if (GetFileType(handle) != 1 /* disk */)
            throw new InvalidDataException("The Custom capture source is not a disk file.");
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            info.Links != 1)
            throw new InvalidDataException("The Custom capture file cannot be linked.");
        var resolved = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
        if (length >= resolved.Capacity && length <= 32000)
        {
            resolved.EnsureCapacity((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, resolved, (uint)resolved.Capacity, 0);
        }
        if (length == 0 || length >= resolved.Capacity)
            throw new InvalidDataException("The Custom capture file path could not be verified.");
        var fullName = resolved.ToString();
        if (fullName.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            fullName = @"\\" + fullName[8..];
        else if (fullName.StartsWith(@"\\?\", StringComparison.Ordinal))
            fullName = fullName[4..];
        if (!string.Equals(fullName, expectedPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Custom capture file resolves outside its configured path.");
        return new(info.VolumeSerial, info.IndexHigh, info.IndexLow,
            info.CreationTime.dwHighDateTime, info.CreationTime.dwLowDateTime);
    }

    private static bool IsDeviceName(string part)
    {
        var stem = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³');
    }

    internal readonly record struct FileIdentity(uint Volume, uint IndexHigh, uint IndexLow,
        int CreationHigh, int CreationLow);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccess;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWrite;
        internal uint VolumeSerial, FileSizeHigh, FileSizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr attributes,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path,
        uint capacity, uint flags);
}
