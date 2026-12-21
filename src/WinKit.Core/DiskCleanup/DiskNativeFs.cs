using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace WinKit.Core.DiskCleanup;

/// <summary>
/// Safe local filesystem helpers for DiskCleanup: validates canonical local paths,
/// checks every ancestor for reparse points before entering, never follows symlinks
/// or junctions, and never downgrades Recycle Bin moves to permanent deletion.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe class DiskNativeFs
{
    internal const uint FileAttributeReadOnly = 0x00000001;
    internal const uint FileAttributeDirectory = 0x00000010;
    internal const uint FileAttributeReparsePoint = 0x00000400;
    internal const uint InvalidFileAttributes = 0xFFFFFFFF;
    internal const int MaxPathLength = 32700;
    internal const int MaxDepth = 256;

    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const uint FindFirstExLargeFetch = 2;
    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;
    private const ushort FofNoRecursion = 0x1000;
    private const uint SherbNoConfirmation = 0x00000001;
    private const uint SherbNoProgressUi = 0x00000002;
    private const uint SherbNoSound = 0x00000004;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    { "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$" };

    internal sealed record FoundEntry(string Name, uint Attributes, long SizeBytes, DateTime LastWriteTimeUtc)
    {
        public bool IsDirectory => (Attributes & FileAttributeDirectory) != 0;
        public bool IsReparsePoint => (Attributes & FileAttributeReparsePoint) != 0;
        public bool IsReadOnly => (Attributes & FileAttributeReadOnly) != 0;
    }

    internal static string NormalizeLocalPath(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new DiskSafetyException("请输入或选择有效的本地磁盘或文件夹路径。");
        var trimmed = input;
        if (trimmed.Length > MaxPathLength || trimmed.Contains('/')
            || trimmed.StartsWith(@"\\?", StringComparison.Ordinal)
            || trimmed.StartsWith(@"\\.", StringComparison.Ordinal)
            || trimmed.StartsWith(@"\??", StringComparison.Ordinal))
            throw new DiskSafetyException("仅接受规范本地绝对路径（如 C:\\ 或 D:\\目录），不接受设备路径、扩展路径或正斜杠。");

        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            trimmed += @"\";

        if (trimmed.Length < 3 || !char.IsAsciiLetter(trimmed[0]) || trimmed[1] != ':' || trimmed[2] != '\\')
            throw new DiskSafetyException("仅接受形如 C:\\ 或 D:\\目录 的本地绝对路径。");

        var anchor = char.ToUpperInvariant(trimmed[0]) + @":\";
        var remainder = trimmed[3..];
        if (remainder.EndsWith('\\')) remainder = remainder[..^1];
        if (remainder.Length == 0) return anchor;

        var components = remainder.Split('\\');
        if (components.Length > MaxDepth)
            throw new DiskSafetyException("路径超过安全目录深度限制（256 层）。");
        foreach (var component in components) ValidateComponent(component);
        return anchor + string.Join(@"\", components);
    }

    internal static void ValidateComponent(string name)
    {
        if (name.Length is 0 or > 255 || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ')
            || name.Any(c => c < 32 || "\\/:*?\"<>|".Contains(c)))
            throw new DiskSafetyException("路径包含不规范、歧义或不安全的名称。");
        var baseName = name.Split('.')[0];
        var reserved = ReservedNames.Contains(baseName)
            || (baseName.Length == 4
                && (baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                    || baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && "123456789¹²³".Contains(baseName[3]));
        if (reserved)
            throw new DiskSafetyException("路径包含 Windows 保留设备名，请使用「NUL 文件清理」处理保留名文件。");
    }

    internal static string ToExtended(string canonicalPath) =>
        canonicalPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? canonicalPath : @"\\?\" + canonicalPath;

    internal static string Combine(string parent, string name) =>
        parent.EndsWith('\\') ? parent + name : parent + @"\" + name;

    internal static bool IsPathInsideRoot(string candidatePath, string rootPath)
    {
        var prefix = rootPath.EndsWith('\\') ? rootPath : rootPath + @"\";
        return candidatePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && candidatePath.Length > prefix.Length;
    }

    internal static void EnsureSafeDirectoryChain(string canonicalDirectory, bool allowMissingLeaf = false)
    {
        var anchor = canonicalDirectory[..3];
        var anchorAttrs = GetFileAttributesW(ToExtended(anchor));
        if (anchorAttrs == InvalidFileAttributes)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法访问磁盘根 {anchor}");
        if ((anchorAttrs & FileAttributeDirectory) == 0 || (anchorAttrs & FileAttributeReparsePoint) != 0)
            throw new DiskSafetyException($"路径根 {anchor} 不是普通目录或是重解析点，已拒绝访问。");

        if (canonicalDirectory.Length <= 3) return;
        var parts = canonicalDirectory[3..].Split('\\');
        var current = anchor;
        for (var i = 0; i < parts.Length; i++)
        {
            current = Combine(current, parts[i]);
            var attrs = GetFileAttributesW(ToExtended(current));
            if (attrs == InvalidFileAttributes)
            {
                var error = Marshal.GetLastWin32Error();
                if (allowMissingLeaf && i == parts.Length - 1 && error is 2 or 3) return;
                throw new Win32Exception(error, $"无法访问目录 {current}");
            }
            if ((attrs & FileAttributeReparsePoint) != 0)
                throw new DiskSafetyException($"路径 {current} 为符号链接、目录联接或其他重解析点，已拒绝跟随。");
            if ((attrs & FileAttributeDirectory) == 0)
                throw new DiskSafetyException($"路径 {current} 不是普通目录。");
        }
    }

    internal static bool TryGetAttributes(string canonicalPath, out uint attributes, out int errorCode)
    {
        attributes = GetFileAttributesW(ToExtended(canonicalPath));
        if (attributes != InvalidFileAttributes)
        {
            errorCode = 0;
            return true;
        }
        errorCode = Marshal.GetLastWin32Error();
        return false;
    }

    internal static bool TryGetFileStat(string canonicalPath, out uint attributes, out long sizeBytes, out DateTime lastWriteTimeUtc, out int errorCode)
    {
        if (GetFileAttributesExW(ToExtended(canonicalPath), 0, out var data))
        {
            attributes = data.FileAttributes;
            sizeBytes = ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
            var fileTime = ((long)data.LastWriteTimeHigh << 32) | data.LastWriteTimeLow;
            lastWriteTimeUtc = DateTime.FromFileTimeUtc(fileTime);
            errorCode = 0;
            return true;
        }
        attributes = InvalidFileAttributes;
        sizeBytes = 0;
        lastWriteTimeUtc = default;
        errorCode = Marshal.GetLastWin32Error();
        return false;
    }

    internal static IEnumerable<FoundEntry> EnumerateDirectory(string canonicalDirectory)
    {
        var searchPattern = Combine(ToExtended(canonicalDirectory), "*");
        var handle = FindFirstFileExW(searchPattern, FindExInfoBasic, out var data, FindExSearchNameMatch, IntPtr.Zero, FindFirstExLargeFetch);
        if (handle == new IntPtr(-1))
        {
            var error = Marshal.GetLastWin32Error();
            if (error is 2 or 18) yield break;
            throw new Win32Exception(error);
        }

        try
        {
            do
            {
                var name = GetFileName(ref data);
                if (name is not "." and not "..")
                {
                    var size = ((long)data.FileSizeHigh << 32) | data.FileSizeLow;
                    var writeTime = ((long)data.LastWriteTimeHigh << 32) | data.LastWriteTimeLow;
                    yield return new FoundEntry(name, data.FileAttributes, size, DateTime.FromFileTimeUtc(writeTime));
                }
            }
            while (FindNextFileW(handle, out data));

            var endError = Marshal.GetLastWin32Error();
            if (endError is not 0 and not 18) throw new Win32Exception(endError);
        }
        finally { FindClose(handle); }
    }

    internal static bool TryDeleteOrdinaryFile(string canonicalPath, out int errorCode)
    {
        if (DeleteFileW(ToExtended(canonicalPath)))
        {
            errorCode = 0;
            return true;
        }
        errorCode = Marshal.GetLastWin32Error();
        return false;
    }

    internal static bool TryRemoveEmptyDirectory(string canonicalPath) =>
        RemoveDirectoryW(ToExtended(canonicalPath));

    internal static (long Bytes, long Items) QueryRecycleBin()
    {
        var info = new ShQueryRbInfo { Size = (uint)sizeof(ShQueryRbInfo) };
        var hr = SHQueryRecycleBinW(null, ref info);
        if (hr != 0) throw new IOException($"无法读取回收站状态（HRESULT 0x{hr:X8}）。");
        return (Math.Max(0, info.SizeBytes), Math.Max(0, info.NumItems));
    }

    internal static void EmptyRecycleBin()
    {
        var hr = SHEmptyRecycleBinW(IntPtr.Zero, null, SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);
        // E_UNEXPECTED (0x8000FFFF) can occur if the recycle bin is already empty on some Windows builds.
        if (hr != 0 && hr != unchecked((int)0x8000FFFF))
            throw new IOException($"清空回收站失败（HRESULT 0x{hr:X8}）。");
    }

    internal static (bool Succeeded, string Message) MoveToRecycleBin(string canonicalFilePath)
    {
        // SHFileOperationW cannot reliably recycle extended/overlong paths. Fail closed instead of permanent delete.
        if (canonicalFilePath.Length >= 255)
            return (false, "文件路径过长（≥255 字符），Windows 回收站不支持直接移入；已拒绝降级为永久删除，请打开所在位置手动处理。");

        var doubleNullPath = canonicalFilePath + "\0\0";
        fixed (char* pathPtr = doubleNullPath)
        {
            var op = new ShFileOpStruct
            {
                Hwnd = IntPtr.Zero,
                Func = FoDelete,
                From = pathPtr,
                To = null,
                Flags = (ushort)(FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent | FofNoRecursion),
                AnyOperationsAborted = 0
            };
            var result = SHFileOperationW(ref op);
            if (result != 0 || op.AnyOperationsAborted != 0)
                return (false, $"移入回收站未完成（Shell 错误码 {result}）。文件可能被占用、超过回收站容量或所在磁盘未启用回收站，未转为永久删除。");
        }

        if (TryGetAttributes(canonicalFilePath, out _, out _))
            return (false, "移入回收站后文件仍然存在（可能被占用或无权限），未确认成功。");
        return (true, "已移入回收站，可在 Windows 回收站中还原。");
    }

    private static string GetFileName(ref Win32FindData data)
    {
        fixed (char* ptr = data.FileName)
            return new string(ptr);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindData
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint FileSizeHigh, FileSizeLow;
        public uint Reserved0, Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileAttributeData
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint FileSizeHigh, FileSizeLow;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct ShQueryRbInfo
    {
        public uint Size;
        public long SizeBytes;
        public long NumItems;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Hwnd;
        public uint Func;
        public char* From;
        public char* To;
        public ushort Flags;
        public int AnyOperationsAborted;
        public IntPtr NameMappings;
        public char* ProgressTitle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributesExW(string fileName, int infoLevelId, out Win32FileAttributeData fileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileExW(string fileName, int infoLevelId, out Win32FindData findFileData,
        int searchOp, IntPtr searchFilter, uint additionalFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileW(IntPtr findFileHandle, out Win32FindData findFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr findFileHandle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteFileW(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDirectoryW(string pathName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? rootPath, ref ShQueryRbInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? rootPath, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShFileOpStruct fileOp);
}

internal sealed class DiskSafetyException(string message) : Exception(message);
