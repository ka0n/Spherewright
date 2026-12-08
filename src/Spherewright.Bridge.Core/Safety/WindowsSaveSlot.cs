using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Spherewright.Bridge.Core.Safety;

// Hold each ancestor and the file with read sharing only. The caller supplies
// a protected root on a fixed local drive and retains this guard with the file.
internal sealed class WindowsSaveSlot : IDisposable
{
    private const uint ReadAttributes = 0x80;
    private const uint ListDirectory = 0x01;
    private const uint GenericRead = 0x80000000;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint SequentialScan = 0x08000000;
    private const int MaximumDirectoryDepth = 16;
    private readonly List<SafeFileHandle> _directories = new List<SafeFileHandle>();

    internal static string RequireFixedPath(string protectedRoot, string fixedSlot)
    {
        if (protectedRoot is null || protectedRoot.Length < 4 || protectedRoot.Length > 240
            || !((protectedRoot[0] >= 'a' && protectedRoot[0] <= 'z')
                || (protectedRoot[0] >= 'A' && protectedRoot[0] <= 'Z'))
            || protectedRoot[1] != ':' || protectedRoot[2] != '\\')
            throw new ArgumentException("A bounded, absolute local Windows directory is required.", nameof(protectedRoot));
        if (!IsPlainName(fixedSlot) || !fixedSlot.EndsWith(".dsv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A single fixed native save filename is required.", nameof(fixedSlot));

        var root = protectedRoot.TrimEnd('\\');
        if (root.Length < 4 || root.Length + fixedSlot.Length + 1 > 259)
            throw new ArgumentException("The protected root and fixed slot must be bounded.", nameof(protectedRoot));

        var parts = root.Substring(3).Split('\\');
        if (parts.Length > MaximumDirectoryDepth || parts.Any(part => !IsPlainName(part))
            || Path.GetFullPath(root) != root)
            throw new ArgumentException("The protected root must be a canonical local directory.", nameof(protectedRoot));
        return Path.Combine(root, fixedSlot);
    }

    private static bool IsPlainName(string name)
    {
        if (string.IsNullOrEmpty(name) || name[name.Length - 1] == '.' || name[name.Length - 1] == ' '
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;

        // Win32 also recognizes device aliases with extensions or a superscript port number.
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem != "CON" && stem != "PRN" && stem != "AUX" && stem != "NUL"
            && stem != "CONIN$" && stem != "CONOUT$"
            && !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
                || stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    internal FileStream OpenRead(string fixedPath, Action checkBudget, out DateTimeOffset writtenAt)
    {
        HoldAncestors(fixedPath, checkBudget);
        return OpenHeldFile(fixedPath, checkBudget, out writtenAt);
    }

    internal void HoldAncestors(string fixedPath, Action checkBudget)
    {
        var drive = fixedPath.Substring(0, 3);
        checkBudget();
        if (new DriveInfo(drive).DriveType != DriveType.Fixed)
            throw new InvalidDataException("Save verification requires a fixed local drive.");

        var parent = Path.GetDirectoryName(fixedPath)!;
        var directory = drive;
        _directories.Add(OpenChecked(directory, isDirectory: true, out _));
        foreach (var component in parent.Substring(3).Split('\\'))
        {
            checkBudget();
            directory = Path.Combine(directory, component);
            _directories.Add(OpenChecked(directory, isDirectory: true, out _));
        }
    }

    internal FileStream OpenHeldFile(string fixedPath, Action checkBudget, out DateTimeOffset writtenAt)
    {
        checkBudget();
        var handle = OpenChecked(fixedPath, isDirectory: false, out var information);
        try
        {
            RequireExactFinalPath(handle, fixedPath);
            writtenAt = WriteTime(information);
            return new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static DateTimeOffset CheckHeldWriterFile(FileStream file, string fixedPath, Action checkBudget)
    {
        checkBudget();
        if (!file.CanRead || !file.CanSeek)
            throw new InvalidDataException("The original writer handle must support bounded reading and seeking.");
        var handle = file.SafeFileHandle;
        var information = ReadInformation(handle, isDirectory: false);
        RequireExactFinalPath(handle, fixedPath);
        return WriteTime(information);
    }

    private static void RequireExactFinalPath(SafeFileHandle handle, string fixedPath)
    {
        var actual = new StringBuilder(264);
        var length = GetFinalPathNameByHandle(handle, actual, (uint)actual.Capacity, 0);
        if (length == 0 || length >= actual.Capacity
            || !string.Equals(actual.ToString(), @"\\?\" + fixedPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The verified handle did not resolve to the configured native slot.");
    }

    internal static void RequireUnchanged(FileStream file, DateTimeOffset writtenAt)
    {
        var information = ReadInformation(file.SafeFileHandle, isDirectory: false);
        if (WriteTime(information) != writtenAt)
            throw new InvalidDataException("The save write time changed during verification.");
    }

    private static DateTimeOffset WriteTime(FileInformation information) =>
        new DateTimeOffset(DateTime.FromFileTimeUtc(((long)information.WriteHigh << 32) | information.WriteLow));

    private static SafeFileHandle OpenChecked(string path, bool isDirectory, out FileInformation information)
    {
        var handle = CreateFile(path, isDirectory ? ReadAttributes | ListDirectory : GenericRead, FileShare.Read, IntPtr.Zero,
            OpenExisting, OpenReparsePoint | (isDirectory ? BackupSemantics : SequentialScan), IntPtr.Zero);
        try
        {
            information = ReadInformation(handle, isDirectory);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static FileInformation ReadInformation(SafeFileHandle handle, bool isDirectory)
    {
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var information))
            throw new IOException("Unable to hold the configured Windows verification slot.",
                new Win32Exception(Marshal.GetLastWin32Error()));

        var attributes = information.Attributes;
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
            || ((attributes & FileAttributes.Directory) != 0) != isDirectory
            || (!isDirectory && information.LinkCount != 1))
            throw new InvalidDataException("The verification slot contains a reparse point or an unsupported file.");
        return information;
    }

    public void Dispose()
    {
        for (var index = _directories.Count - 1; index >= 0; index--)
            _directories[index].Dispose();
        _directories.Clear();
    }

    // Win32 BY_HANDLE_FILE_INFORMATION. DWORD pairs represent the three FILETIMEs.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal FileAttributes Attributes;
        private readonly uint _creationLow, _creationHigh, _accessLow, _accessHigh;
        internal uint WriteLow, WriteHigh;
        private readonly uint _volume, _sizeHigh, _sizeLow;
        internal uint LinkCount;
        private readonly uint _indexHigh, _indexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint pathSize, uint flags);
}
