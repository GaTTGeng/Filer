using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Filer.Host.Storage.Local;

public sealed partial class WindowsShellFileOperations
{
    public IReadOnlyList<RecycleBinItemDto> ListRecycleBinItems()
    {
        if (!OperatingSystem.IsWindows()) throw UnsupportedRecycleBin();
        return NativeRecycleBin.List();
    }

    public void RestoreRecycleBinItems(IReadOnlyList<string> ids) => ChangeRecycleBinItems(ids, restore: true);

    public void DeleteRecycleBinItemsPermanently(IReadOnlyList<string> ids) => ChangeRecycleBinItems(ids, restore: false);

    private static StorageException UnsupportedRecycleBin() =>
        new(StorageErrorCode.UnsupportedOperation, "当前系统不支持 Windows 回收站。");

    private static void ChangeRecycleBinItems(IReadOnlyList<string> ids, bool restore)
    {
        if (!OperatingSystem.IsWindows()) throw UnsupportedRecycleBin();
        var requested = RecycleBinSelection.Validate(ids);
        NativeRecycleBin.Apply(requested, restore);
    }

    [SupportedOSPlatform("windows")]
    private static class NativeRecycleBin
    {
        private static readonly Guid RecycleBin = new("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC");
        private static readonly Guid EnumItems = new("94F60519-2850-4924-AA5A-D15E84868039");
        private static readonly Guid ShellFolderUi = new("3981E225-F559-11D3-8E3A-00C04F6837D5");
        private static readonly Guid Displaced = new("9B174B33-40FF-11D2-A27E-00C04FC30871");
        private static readonly Guid Storage = new("B725F130-47EF-101A-A5F1-02608C9EEBAC");
        private static readonly PropertyKey OriginalDirectory = new(Displaced, 2);
        private static readonly PropertyKey DeletedAt = new(Displaced, 3);
        private static readonly PropertyKey ItemType = new(Storage, 4);
        private static readonly PropertyKey Size = new(Storage, 12);
        private static readonly PropertyKey Attributes = new(Storage, 13);
        private static readonly PropertyKey FileName = new(new Guid("41CF5AE0-F75A-4806-BD87-59C7D9248EB9"), 100);
        private static readonly PropertyKey FileExtension = new(new Guid("E4F10A3C-49E6-405D-8288-A23BD4EEAA6C"), 100);

        internal static IReadOnlyList<RecycleBinItemDto> List()
        {
            var items = new List<RecycleBinItemDto>();
            ExecuteOnStaThread(() => Visit((_, entry) =>
            {
                items.Add(entry);
                return false;
            }));
            return items;
        }

        internal static void Apply(HashSet<string> requested, bool restore)
        {
            try
            {
                ExecuteOnStaThread(() => Change(requested, restore));
            }
            catch (COMException ex)
            {
                throw MapShellFailure("系统回收站操作未完成，请刷新或在资源管理器中重试。", ex.HResult, null);
            }
        }

        // The visitor takes ownership only for selected children. No RCW crosses STA calls.
        private static void Visit(Func<IShellItem, RecycleBinItemDto, bool> retain)
        {
            Marshal.ThrowExceptionForHR(SHGetKnownFolderItem(RecycleBin, 0, IntPtr.Zero, IidIShellItem, out var folder));
            try
            {
                var iterator = Bind<IEnumShellItems>(folder, EnumItems);
                try
                {
                    while (true)
                    {
                        int hr = iterator.Next(1, out var item, out var count);
                        Marshal.ThrowExceptionForHR(hr);
                        if (count == 0) break;
                        bool keep = false;
                        try
                        {
                            keep = retain(item, Describe(item));
                        }
                        finally
                        {
                            if (!keep) Marshal.ReleaseComObject(item);
                        }
                    }
                }
                finally { Marshal.ReleaseComObject(iterator); }
            }
            finally { Marshal.ReleaseComObject(folder); }
        }

        private static T Bind<T>(IShellItem item, Guid handler) where T : class
        {
            var iid = typeof(T).GUID;
            item.BindToHandler(IntPtr.Zero, ref handler, ref iid, out var pointer);
            try { return (T)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
        }

        private static RecycleBinItemDto Describe(IShellItem item)
        {
            var properties = (IShellItem2)item;
            item.GetDisplayName(0, out var name); // SIGDN_NORMALDISPLAY
            if (properties.GetString(FileName, out var fileName) >= 0 &&
                !string.IsNullOrWhiteSpace(fileName) && !fileName.StartsWith("$R", StringComparison.OrdinalIgnoreCase))
            {
                name = fileName;
            }
            else if (properties.GetString(FileExtension, out var extension) >= 0 &&
                !string.IsNullOrEmpty(extension) && extension.StartsWith('.') &&
                !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                // Explorer may hide the extension in SIGDN_NORMALDISPLAY.
                name += extension;
            }

            string? original = null;
            if (properties.GetString(OriginalDirectory, out var parent) >= 0 &&
                !string.IsNullOrWhiteSpace(parent) && !string.IsNullOrWhiteSpace(name) &&
                name is not "." and not ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            {
                original = Path.Combine(parent, name);
            }

            DateTimeOffset? deleted = null;
            if (properties.GetFileTime(DeletedAt, out var time) >= 0 && time > 0)
            {
                try { deleted = DateTimeOffset.FromFileTime(time).ToUniversalTime(); }
                catch (ArgumentOutOfRangeException) { /* Invalid optional metadata. */ }
            }

            long? size = properties.GetUInt64(Size, out var bytes) >= 0 && bytes <= long.MaxValue
                ? (long)bytes : null;
            var type = properties.GetString(ItemType, out var typeName) >= 0 ? typeName : null;
            bool isFolder;
            if (properties.GetUInt32(Attributes, out var attributes) >= 0)
            {
                isFolder = (attributes & (uint)FileAttributes.Directory) != 0;
            }
            else
            {
                const uint SfgaoFolder = 0x20000000;
                item.GetAttributes(SfgaoFolder, out var flags);
                isFolder = (flags & SfgaoFolder) != 0;
            }

            // Hash the Shell's absolute PIDL, not the display name or original path:
            // multiple deleted versions of the same file must remain distinct.
            Marshal.ThrowExceptionForHR(SHGetIDListFromObject(item, out var pidl));
            try
            {
                var identity = new byte[checked((int)ILGetSize(pidl))];
                if (identity.Length <= 2) throw new InvalidDataException("回收站项目缺少有效标识。");
                Marshal.Copy(pidl, identity, 0, identity.Length);
                var id = Convert.ToHexString(SHA256.HashData(identity));
                return new(id, name, original, deleted, size, isFolder, type);
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }

        private static void Change(HashSet<string> requested, bool restore)
        {
            var selected = new List<IShellItem>();
            var entries = new List<RecycleBinItemDto>();
            try
            {
                // Re-enumerate from the current user's known folder. Never parse a
                // client-supplied path or deserialize a PIDL received over the bridge.
                Visit((item, entry) =>
                {
                    if (!requested.Contains(entry.Id)) return false;
                    selected.Add(item);
                    entries.Add(entry);
                    return true;
                });
                RecycleBinSelection.CheckTargets(entries, requested, restore);

                if (restore)
                {
                    foreach (var item in selected) Restore(item);
                }
                else
                {
                    Delete(selected);
                }

                // Some Shell extensions return success after a cancelled/partial operation.
                Visit((_, entry) =>
                {
                    if (requested.Contains(entry.Id))
                    {
                        throw new StorageException(StorageErrorCode.Cancelled,
                            "部分回收站项目未完成操作，请检查刷新后的列表。");
                    }
                    return false;
                });
            }
            finally
            {
                foreach (var item in selected) Marshal.ReleaseComObject(item);
            }
        }

        private static void Restore(IShellItem item)
        {
            // The Shell's canonical verb owns the original destination, collision UI
            // and recycle metadata. Never move the backing file ourselves.
            var menu = Bind<IContextMenu>(item, ShellFolderUi);
            var handle = CreatePopupMenu();
            try
            {
                if (handle == IntPtr.Zero) throw new StorageException(StorageErrorCode.IoError, "无法创建系统还原菜单。");
                Marshal.ThrowExceptionForHR(menu.QueryContextMenu(handle, 0, 1, 0x7FFF, 0));
                var command = new InvokeCommandInfo
                {
                    Size = Marshal.SizeOf<InvokeCommandInfo>(),
                    Mask = 0x100, // CMIC_MASK_NOASYNC; do not suppress collision prompts.
                    Verb = "undelete",
                    Show = 1,
                };
                menu.InvokeCommand(ref command);
            }
            finally
            {
                if (handle != IntPtr.Zero) DestroyMenu(handle);
                Marshal.ReleaseComObject(menu);
            }
        }

        private static void Delete(List<IShellItem> selected)
        {
            var type = Type.GetTypeFromCLSID(ClsidFileOperation, throwOnError: true)!;
            var op = (IFileOperation)Activator.CreateInstance(type)!;
            try
            {
                // The caller already confirmed. Deliberately omit ALLOWUNDO and RECYCLEONDELETE.
                Marshal.ThrowExceptionForHR(op.SetOperationFlags(FofSilent | FofNoConfirmation | FofNoErrorUi));
                foreach (var item in selected)
                    Marshal.ThrowExceptionForHR(op.DeleteItem(item, IntPtr.Zero));
                Marshal.ThrowExceptionForHR(op.PerformOperations());
                Marshal.ThrowExceptionForHR(op.GetAnyOperationsAborted(out var aborted));
                if (aborted)
                    throw new StorageException(StorageErrorCode.Cancelled, "永久删除操作已取消，请检查刷新后的列表。");
            }
            finally { Marshal.ReleaseComObject(op); }
        }

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetKnownFolderItem(in Guid id, uint flags, IntPtr token, in Guid iid, out IShellItem item);

        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetIDListFromObject([MarshalAs(UnmanagedType.IUnknown)] object item, out IntPtr pidl);

        [DllImport("shell32.dll")]
        private static extern uint ILGetSize(IntPtr pidl);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr handle);

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private readonly struct PropertyKey(Guid category, uint id)
        {
            public readonly Guid Category = category;
            public readonly uint Id = id;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct InvokeCommandInfo
        {
            public int Size;
            public uint Mask;
            public IntPtr Owner;
            [MarshalAs(UnmanagedType.LPStr)] public string Verb;
            public IntPtr Parameters, Directory;
            public int Show;
            public uint HotKey;
            public IntPtr Icon;
        }

        [ComImport, Guid("70629033-E363-4A28-A567-0DB78006E6D7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumShellItems
        {
            [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched);
        }

        [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu
        {
            [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
            void InvokeCommand(ref InvokeCommandInfo command);
        }

        [ComImport, Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem2
        {
            // Preserve the five inherited IShellItem slots and the unused property methods.
            void BindToHandler();
            void GetParent();
            void GetDisplayName();
            void GetAttributes();
            void Compare();
            void GetPropertyStore();
            void GetPropertyStoreWithCreateObject();
            void GetPropertyStoreForKeys();
            void GetPropertyDescriptionList();
            void Update();
            void GetProperty();
            void GetClsid();
            [PreserveSig] int GetFileTime(in PropertyKey key, out long time);
            void GetInt32();
            [PreserveSig] int GetString(in PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string value);
            [PreserveSig] int GetUInt32(in PropertyKey key, out uint value);
            [PreserveSig] int GetUInt64(in PropertyKey key, out ulong value);
        }
    }
}
