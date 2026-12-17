using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AskKey.Broker.Runtime;

internal sealed record BrokerRunExecutable(
    ulong Volume, ulong FileIdLow, ulong FileIdHigh, long Length, long Written, long Changed, string ContentDigest)
{
    public static BrokerRunExecutable Capture(string path)
    {
        using var handle = Open(path, BrokerTextRuntimeError.UnresolvedExecutable);
        return Read(handle, BrokerTextRuntimeError.UnresolvedExecutable);
    }

    public SpawnTarget OpenForSpawn(string path)
    {
        using var opened = Open(path, BrokerTextRuntimeError.ExecutableChanged);
        var finalPath = FinalPath(opened.SafeFileHandle);
        var resources = new List<IDisposable>();
        try
        {
            var ancestors = new Stack<string>();
            for (var directory = Path.GetDirectoryName(finalPath); directory is not null;
                 directory = Path.GetDirectoryName(directory)) ancestors.Push(directory);
            foreach (var directory in ancestors)
            {
                // FILE_TRAVERSE participates in sharing checks; attributes-only handles do not.
                var guard = CreateFileW(directory, 0x20, FileShare.ReadWrite, IntPtr.Zero, 3,
                    0x02200000, IntPtr.Zero); // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
                resources.Add(guard);
                if (guard.IsInvalid
                    || !GetFileInformationByHandleEx(guard, 9, out FileAttributeTagInfo attributes,
                        (uint)Marshal.SizeOf<FileAttributeTagInfo>())
                    || ((FileAttributes)attributes.FileAttributes & FileAttributes.Directory) == 0
                    || (attributes.ReparseTag & 0x20000000) != 0) // name-surrogate reparses can redirect this path
                {
                    throw new BrokerTextRuntimeException(BrokerTextRuntimeError.ExecutableChanged);
                }
            }
            // Reopen after pinning ancestors so the path CreateProcess uses is bound to this file.
            var target = Open(finalPath, BrokerTextRuntimeError.ExecutableChanged);
            resources.Add(target);
            if (this != Read(target, BrokerTextRuntimeError.ExecutableChanged))
                throw new BrokerTextRuntimeException(BrokerTextRuntimeError.ExecutableChanged);
            return new SpawnTarget(finalPath, resources);
        }
        catch
        {
            for (var index = resources.Count - 1; index >= 0; index--) resources[index].Dispose();
            throw;
        }
    }

    public sealed class SpawnTarget(string path, List<IDisposable> resources) : IDisposable
    {
        public string Path { get; } = path;

        public void Dispose()
        {
            for (var index = resources.Count - 1; index >= 0; index--) resources[index].Dispose();
            resources.Clear();
        }
    }

    private static FileStream Open(string path, BrokerTextRuntimeError error)
    {
        try
        {
            // Share only reads through CreateProcess, so this file cannot be rewritten or replaced.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or global::System.Security.SecurityException)
        {
            throw new BrokerTextRuntimeException(error);
        }
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0); // normalized DOS/UNC path
        if (length == 0 || length >= buffer.Capacity)
            throw new BrokerTextRuntimeException(BrokerTextRuntimeError.ExecutableChanged);
        return buffer.ToString();
    }

    private static BrokerRunExecutable Read(FileStream stream, BrokerTextRuntimeError error)
    {
        try
        {
            var handle = stream.SafeFileHandle;
            if (!GetFileInformationByHandleEx(handle, 18, out FileIdInfo identity, (uint)Marshal.SizeOf<FileIdInfo>())
                || !GetFileInformationByHandleEx(handle, 0, out FileBasicInfo basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
            {
                throw new BrokerTextRuntimeException(error);
            }
            // Windows permits restoring ChangeTime along with LastWriteTime after an in-place write.
            return new BrokerRunExecutable(identity.VolumeSerialNumber, identity.FileIdLow, identity.FileIdHigh,
                stream.Length, basic.LastWriteTime, basic.ChangeTime, Convert.ToHexStringLower(SHA256.HashData(stream)));
        }
        catch (IOException)
        {
            throw new BrokerTextRuntimeException(error);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber, FileIdLow, FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes, ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle handle, int kind, out FileIdInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle handle, int kind, out FileBasicInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle handle, int kind, out FileAttributeTagInfo info, uint size);
}
