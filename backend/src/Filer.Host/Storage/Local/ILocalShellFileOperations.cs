using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Filer.Host.Storage.Local;

/// <summary>
/// Abstraction for OS shell file deletion, Recycle Bin, default-app launch, and Explorer reveal operations
/// so <see cref="LocalStorageProvider"/> and <see cref="Bridge.BridgeDispatcher"/> remain unit-testable on non-Windows hosts.
/// </summary>
public interface ILocalShellFileOperations
{
    bool SupportsRecycleBin { get; }

    void MoveToRecycleBin(string nativePath);

    void DeletePermanently(string nativePath, bool recursive);

    RecycleBinInfoDto GetRecycleBinInfo();

    void OpenRecycleBin();

    void EmptyRecycleBin();

    IReadOnlyList<RecycleBinItemDto> ListRecycleBinItems() =>
        throw new StorageException(StorageErrorCode.UnsupportedOperation, "当前系统不支持列出回收站项目。");

    void RestoreRecycleBinItems(IReadOnlyList<string> ids) =>
        throw new StorageException(StorageErrorCode.UnsupportedOperation, "当前系统不支持还原回收站项目。");

    void DeleteRecycleBinItemsPermanently(IReadOnlyList<string> ids) =>
        throw new StorageException(StorageErrorCode.UnsupportedOperation, "当前系统不支持删除回收站项目。");

    void OpenWithDefaultApp(string nativePath);

    void RevealInExplorer(string nativePath);

    void OpenDirectory(string nativePath) => RevealInExplorer(nativePath);
}

/// <summary>
/// Default local shell file operation service backed by Windows Shell APIs
/// (<c>IFileOperation</c> with <c>SHFileOperationW</c> fallback, <c>SHQueryRecycleBinW</c>,
/// <c>SHEmptyRecycleBinW</c>, and Explorer <c>shell:RecycleBinFolder</c>).
/// </summary>
public sealed partial class WindowsShellFileOperations : ILocalShellFileOperations
{
    public static WindowsShellFileOperations Instance { get; } = new();

    public bool SupportsRecycleBin => OperatingSystem.IsWindows();

    public void MoveToRecycleBin(string nativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePath);

        if (!OperatingSystem.IsWindows())
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                "当前操作系统不支持 Windows 回收站操作。",
                path: nativePath);
        }

        var shellPath = PrepareShellPath(nativePath);
        MoveToRecycleBinWindows(shellPath, nativePath);
    }

    [SupportedOSPlatform("windows")]
    private static void MoveToRecycleBinWindows(string shellPath, string nativePath)
    {
        ExecuteOnStaThread(() =>
        {
            if (TryDeleteWithIFileOperation(shellPath, moveToRecycleBin: true, out var hr, out var aborted))
            {
                if (aborted)
                {
                    throw new StorageException(
                        StorageErrorCode.Cancelled,
                        "移至回收站操作已取消。",
                        path: nativePath);
                }

                return;
            }

            // Only fall back to SHFileOperationW when IFileOperation COM activation itself is unavailable.
            // If IFileOperation rejected the item (e.g. unrecyclable drive/network share under FOFX_RECYCLEONDELETE),
            // do not bypass that safeguard with a fallback that could silently permanently delete.
            const int RegDbEClassNotReg = unchecked((int)0x80040154);
            var stripped = WindowsLongPath.StripExtendedPrefix(shellPath);
            if (hr == RegDbEClassNotReg &&
                stripped.Length < 260 &&
                TryDeleteWithSHFileOperation(stripped, moveToRecycleBin: true, out _, out var shAborted))
            {
                if (shAborted)
                {
                    throw new StorageException(
                        StorageErrorCode.Cancelled,
                        "移至回收站操作已取消。",
                        path: nativePath);
                }

                return;
            }

            throw MapShellFailure("移至 Windows 回收站失败。", hr, nativePath);
        });
    }

    [SupportedOSPlatform("windows")]
    private static bool TryDeletePermanentlyWindows(string shellPath, out bool shellAborted)
    {
        var succeeded = false;
        var aborted = false;
        try
        {
            ExecuteOnStaThread(() =>
            {
                succeeded = TryDeleteWithIFileOperation(
                    shellPath,
                    moveToRecycleBin: false,
                    out _,
                    out aborted);
            });
        }
        catch
        {
            succeeded = false;
        }

        shellAborted = aborted;
        return succeeded;
    }

    public void DeletePermanently(string nativePath, bool recursive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePath);

        var ioPath = WindowsLongPath.ToIoPath(nativePath);
        var isDirectory = Directory.Exists(ioPath);
        var isFile = !isDirectory && (File.Exists(ioPath) || IsBrokenSymlink(ioPath));

        if (!isDirectory && !isFile)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"路径 '{nativePath}' 不存在。",
                path: nativePath);
        }

        if (isDirectory && !recursive)
        {
            // Check emptiness before invoking Shell/IO delete so non-recursive delete preserves DirectoryNotEmpty semantics.
            var info = new DirectoryInfo(ioPath);
            if (info.LinkTarget is null && info.EnumerateFileSystemInfos().Any())
            {
                throw new StorageException(
                    StorageErrorCode.DirectoryNotEmpty,
                    $"目录 '{nativePath}' 非空，无法执行非递归永久删除。",
                    path: nativePath);
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var shellPath = PrepareShellPath(nativePath);
            if (TryDeletePermanentlyWindows(shellPath, out var shellAborted))
            {
                if (shellAborted)
                {
                    throw new StorageException(
                        StorageErrorCode.Cancelled,
                        "永久删除操作已取消。",
                        path: nativePath);
                }

                return;
            }
        }

        DeleteWithSystemIo(ioPath, isDirectory, recursive);
    }

    public RecycleBinInfoDto GetRecycleBinInfo()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new RecycleBinInfoDto
            {
                Supported = false,
                ItemCount = 0,
                TotalBytes = 0,
            };
        }

        var info = new ShQueryRbInfo
        {
            cbSize = Marshal.SizeOf<ShQueryRbInfo>(),
        };

        var hr = SHQueryRecycleBinW(null, ref info);
        if (hr < 0)
        {
            return new RecycleBinInfoDto
            {
                Supported = true,
                ItemCount = 0,
                TotalBytes = 0,
            };
        }

        return new RecycleBinInfoDto
        {
            Supported = true,
            ItemCount = Math.Max(0, info.i64NumItems),
            TotalBytes = Math.Max(0, info.i64Size),
        };
    }

    public void OpenRecycleBin()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                "仅 Windows 系统支持打开系统回收站。");
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = "shell:RecycleBinFolder",
            UseShellExecute = true,
        });
    }

    public void EmptyRecycleBin()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                "仅 Windows 系统支持清空系统回收站。");
        }

        const uint flags = SherbNoConfirmation | SherbNoProgressUi | SherbNoSound;
        var hr = SHEmptyRecycleBinW(IntPtr.Zero, null, flags);

        // E_UNEXPECTED (0x8000FFFF) is returned by SHEmptyRecycleBin when the Recycle Bin is already empty.
        const int EUnexpected = unchecked((int)0x8000FFFF);
        if (hr < 0 && hr != EUnexpected)
        {
            throw MapShellFailure("清空 Windows 回收站失败。", hr, null);
        }
    }

    public void OpenWithDefaultApp(string nativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePath);

        if (!OperatingSystem.IsWindows())
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                "仅 Windows 系统支持调用系统默认程序打开文件。",
                path: nativePath);
        }

        var ioPath = WindowsLongPath.ToIoPath(nativePath);
        if (!File.Exists(ioPath) && !Directory.Exists(ioPath))
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"路径 '{nativePath}' 不存在。",
                path: nativePath);
        }

        var shellPath = PrepareShellPath(nativePath);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = shellPath,
                WorkingDirectory = Path.GetDirectoryName(shellPath) ?? string.Empty,
                UseShellExecute = true,
            });
        }
        catch (Win32Exception ex)
        {
            throw MapShellLaunchException(ex, nativePath);
        }
    }

    public void RevealInExplorer(string nativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePath);

        if (!OperatingSystem.IsWindows())
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                "仅 Windows 系统支持在资源管理器中显示。",
                path: nativePath);
        }

        var ioPath = WindowsLongPath.ToIoPath(nativePath);
        if (!File.Exists(ioPath) && !Directory.Exists(ioPath) && !IsBrokenSymlink(ioPath))
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"路径 '{nativePath}' 不存在。",
                path: nativePath);
        }

        var shellPath = PrepareShellPath(nativePath);
        var arguments = BuildExplorerRevealArguments(shellPath);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = arguments,
                UseShellExecute = true,
            });
        }
        catch (Win32Exception ex)
        {
            throw MapShellLaunchException(ex, nativePath);
        }
    }

    public void OpenDirectory(string nativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativePath);

        if (!OperatingSystem.IsWindows())
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                "仅 Windows 系统支持在资源管理器中打开目录。",
                path: nativePath);
        }

        var ioPath = WindowsLongPath.ToIoPath(nativePath);
        Directory.CreateDirectory(ioPath);

        var shellPath = PrepareShellPath(nativePath);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{shellPath}\"",
                UseShellExecute = true,
            });
        }
        catch (Win32Exception ex)
        {
            throw MapShellLaunchException(ex, nativePath);
        }
    }

    public static string BuildExplorerRevealArguments(string shellPath)
    {
        var trimmed = shellPath.Trim();
        // Drive roots such as "C:\" cannot be selected inside a parent folder; open the drive directly.
        if (trimmed.Length == 3 &&
            char.IsAsciiLetter(trimmed[0]) &&
            trimmed[1] == ':' &&
            (trimmed[2] == '\\' || trimmed[2] == '/'))
        {
            return $"\"{trimmed}\"";
        }

        return $"/select,\"{trimmed}\"";
    }

    private static StorageException MapShellLaunchException(Win32Exception ex, string nativePath)
    {
        const int ErrorFileNotFound = 2;
        const int ErrorPathNotFound = 3;
        const int ErrorAccessDenied = 5;
        const int ErrorNoAssociation = 1155;
        const int ErrorCancelled = 1223;

        return ex.NativeErrorCode switch
        {
            ErrorFileNotFound or ErrorPathNotFound => new StorageException(
                StorageErrorCode.PathNotFound,
                $"找不到指定路径 '{nativePath}'。",
                path: nativePath,
                innerException: ex),
            ErrorAccessDenied => new StorageException(
                StorageErrorCode.PermissionDenied,
                $"没有权限打开 '{nativePath}'。",
                path: nativePath,
                innerException: ex),
            ErrorNoAssociation => new StorageException(
                StorageErrorCode.UnsupportedOperation,
                "没有找到与该文件关联的系统默认程序。",
                path: nativePath,
                innerException: ex),
            ErrorCancelled => new StorageException(
                StorageErrorCode.Cancelled,
                "打开操作已取消。",
                path: nativePath,
                innerException: ex),
            _ => new StorageException(
                StorageErrorCode.IoError,
                $"调用 Windows Shell 打开失败：{ex.Message}",
                path: nativePath,
                innerException: ex),
        };
    }

    private static string PrepareShellPath(string nativePath) =>
        WindowsLongPath.StripExtendedPrefix(nativePath);

    private static void DeleteWithSystemIo(string ioPath, bool isDirectory, bool recursive)
    {
        if (isDirectory)
        {
            var dirInfo = new DirectoryInfo(ioPath);
            if (dirInfo.LinkTarget is not null || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(ioPath, recursive: false);
                return;
            }

            if (recursive)
            {
                ClearReadOnlyAttributesRecursive(dirInfo);
            }

            Directory.Delete(ioPath, recursive);
        }
        else
        {
            ClearReadOnlyAttribute(ioPath);
            File.Delete(ioPath);
        }
    }

    internal static void ClearReadOnlyAttributesRecursive(DirectoryInfo directory)
    {
        try
        {
            foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.None,
            }))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                if (entry is DirectoryInfo subDir)
                {
                    ClearReadOnlyAttributesRecursive(subDir);
                }

                if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                }
            }

            if ((directory.Attributes & FileAttributes.ReadOnly) != 0)
            {
                directory.Attributes &= ~FileAttributes.ReadOnly;
            }
        }
        catch
        {
            // Best-effort attribute cleanup; actual delete call will report permission/IO errors.
        }
    }

    internal static void ClearReadOnlyAttribute(string filePath)
    {
        try
        {
            var attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static bool IsBrokenSymlink(string ioPath)
    {
        try
        {
            return new FileInfo(ioPath).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ExecuteOnStaThread(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            action();
            return;
        }

        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        })
        {
            IsBackground = true,
            Name = "Filer.ShellFileOperation.STA",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryDeleteWithIFileOperation(
        string path,
        bool moveToRecycleBin,
        out int hresult,
        out bool aborted)
    {
        hresult = 0;
        aborted = false;

        IFileOperation? fileOp = null;
        IShellItem? shellItem = null;
        try
        {
            var fileOpType = Type.GetTypeFromCLSID(ClsidFileOperation);
            if (fileOpType is null)
            {
                hresult = unchecked((int)0x80040154); // REGDB_E_CLASSNOTREG
                return false;
            }

            fileOp = (IFileOperation?)Activator.CreateInstance(fileOpType);
            if (fileOp is null)
            {
                hresult = unchecked((int)0x80004005); // E_FAIL
                return false;
            }

            var flags = FofSilent | FofNoConfirmation | FofNoErrorUi;
            if (moveToRecycleBin)
            {
                flags |= FofAllowUndo | FofxRecycleOnDelete;
            }

            hresult = fileOp.SetOperationFlags(flags);
            if (hresult < 0)
            {
                return false;
            }

            var shellItemGuid = IidIShellItem;
            hresult = SHCreateItemFromParsingName(path, IntPtr.Zero, ref shellItemGuid, out shellItem);
            if (hresult < 0 || shellItem is null)
            {
                return false;
            }

            hresult = fileOp.DeleteItem(shellItem, IntPtr.Zero);
            if (hresult < 0)
            {
                return false;
            }

            hresult = fileOp.PerformOperations();
            if (hresult < 0)
            {
                return false;
            }

            fileOp.GetAnyOperationsAborted(out aborted);
            return true;
        }
        catch (COMException ex)
        {
            hresult = ex.HResult;
            return false;
        }
        finally
        {
            if (shellItem is not null && Marshal.IsComObject(shellItem))
            {
                Marshal.ReleaseComObject(shellItem);
            }

            if (fileOp is not null && Marshal.IsComObject(fileOp))
            {
                Marshal.ReleaseComObject(fileOp);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryDeleteWithSHFileOperation(
        string path,
        bool moveToRecycleBin,
        out int errorCode,
        out bool aborted)
    {
        var flags = (ushort)(FofSilent | FofNoConfirmation | FofNoErrorUi);
        if (moveToRecycleBin)
        {
            // FOF_WANTNUKEWARNING overrides FOF_NOCONFIRMATION if the item cannot be recycled,
            // preventing silent permanent deletion on unrecyclable locations.
            flags |= (ushort)(FofAllowUndo | FofWantNukeWarning);
        }

        var op = new ShFileOpStruct
        {
            hwnd = IntPtr.Zero,
            wFunc = FoDelete,
            pFrom = path + "\0\0",
            pTo = null,
            fFlags = flags,
            fAnyOperationsAborted = false,
            hNameMappings = IntPtr.Zero,
            lpszProgressTitle = null,
        };

        errorCode = SHFileOperationW(ref op);
        aborted = op.fAnyOperationsAborted;
        return errorCode == 0;
    }

    private static StorageException MapShellFailure(string fallbackMessage, int hresult, string? path)
    {
        const int HResultAccessDenied = unchecked((int)0x80070005);
        const int HResultFileNotFound = unchecked((int)0x80070002);
        const int HResultPathNotFound = unchecked((int)0x80070003);
        const int HResultCancelled = unchecked((int)0x800704C7);
        const int HResultCopyEngineCancelled = unchecked((int)0x80270000);
        const int HResultRecycleBinNotFound = unchecked((int)0x80270022);
        const int HResultRecycleSizeTooBig = unchecked((int)0x80270024);
        const int HResultRecyclePathTooLong = unchecked((int)0x80270025);

        var code = hresult switch
        {
            HResultAccessDenied => StorageErrorCode.PermissionDenied,
            HResultFileNotFound or HResultPathNotFound => StorageErrorCode.PathNotFound,
            HResultCancelled or HResultCopyEngineCancelled => StorageErrorCode.Cancelled,
            HResultRecycleBinNotFound or HResultRecycleSizeTooBig or HResultRecyclePathTooLong => StorageErrorCode.UnsupportedOperation,
            _ => StorageErrorCode.IoError,
        };

        return new StorageException(
            code,
            fallbackMessage,
            path: path,
            details: $"HResult=0x{hresult:X8}");
    }

    // ---- Shell32 / IFileOperation interop declarations ----

    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private const uint FoDelete = 0x0003;
    private const uint FofSilent = 0x0004;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofAllowUndo = 0x0040;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofWantNukeWarning = 0x4000;
    private const uint FofxRecycleOnDelete = 0x00080000;

    private const uint SherbNoConfirmation = 0x00000001;
    private const uint SherbNoProgressUi = 0x00000002;
    private const uint SherbNoSound = 0x00000004;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShFileOpStruct lpFileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(
        [MarshalAs(UnmanagedType.LPWStr)] string? pszRootPath,
        ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.LPWStr)] string? pszRootPath,
        uint dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(IntPtr popd);
        [PreserveSig] int SetProperties(IntPtr pproparray);
        [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IntPtr pfopsItem);
        [PreserveSig] int MoveItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, IntPtr pfopsItem);
        [PreserveSig] int CopyItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
        [PreserveSig] int DeleteItems(IntPtr punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IntPtr pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }
}
