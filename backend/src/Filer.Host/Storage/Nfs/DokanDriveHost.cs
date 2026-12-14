using System.Runtime.InteropServices;
using DokanNet;
using DokanNet.Logging;

namespace Filer.Host.Storage.Nfs;

/// <summary>Optional desktop-only host. Disposing a lease must only close its own instance.</summary>
public interface INfsDriveHost : IDisposable
{
    IDisposable Mount(NfsStorageProvider provider, string letter, CancellationToken lifetime, Action stopped);
}

public sealed class DokanDriveHost : INfsDriveHost
{
    private Dokan? _runtime;
    private static readonly Lazy<bool> Resolver = new(() =>
    {
        NativeLibrary.SetDllImportResolver(typeof(Dokan).Assembly, (name, assembly, searchPath) =>
            string.Equals(name, "dokan2.dll", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "dokan2", StringComparison.OrdinalIgnoreCase)
                ? NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "dokan2.dll"))
                : IntPtr.Zero);
        return true;
    });

    public IDisposable Mount(NfsStorageProvider provider, string letter, CancellationToken lifetime, Action stopped)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(Environment.SystemDirectory, "dokan2.dll")))
            throw new StorageException(StorageErrorCode.UnsupportedOperation,
                "请先在 Windows 中单独安装官方 Dokany 2.x 驱动。", provider.VolumeId);

        if (letter is not ("W:" or "V:" or "U:" or "T:") ||
            (!provider.Config.ReadOnly && (provider.Config.DirectoryCache || provider.Session is not INfsDriveWriter)) ||
            provider.Config.Protocol != "NFSv3 (TCP)" || !provider.IsMounted ||
            provider.ConnectionState != VolumeConnectionState.Connected)
            throw new StorageException(StorageErrorCode.InvalidOperation, "请检查盘符和 NFSv3 挂载配置。", provider.VolumeId);

        try
        {
            if (Environment.GetLogicalDrives().Contains(letter + @"\", StringComparer.OrdinalIgnoreCase))
                throw new StorageException(StorageErrorCode.AlreadyExists, $"盘符 {letter} 已被占用。", provider.VolumeId);

            _ = Resolver.Value;
            _runtime ??= new Dokan(new NullLogger());
            var instance = new DokanInstanceBuilder(_runtime)
                .ConfigureOptions(options =>
                {
                    options.MountPoint = letter + @"\";
                    options.Options = DokanOptions.CurrentSession;
                    if (provider.Config.ReadOnly) options.Options |= DokanOptions.WriteProtection;
                    options.TimeOut = TimeSpan.FromSeconds(30);
                })
                .Build(provider.Config.ReadOnly
                    ? new ReadOnlyNfsDrive(provider, lifetime, stopped)
                    : new WritableNfsDrive(provider, lifetime, stopped));

            // DokanInstance.Dispose closes its own handle, never an unrelated mount by letter.
            if (instance.IsFileSystemRunning()) return instance;
            instance.Dispose();
            throw new IOException("Dokan instance stopped during mount.");
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw new StorageException(StorageErrorCode.IoError,
                $"无法映射到 {letter}，请检查 Dokany 2.x 驱动及盘符占用情况。", provider.VolumeId, innerException: ex);
        }
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) _runtime?.Dispose();
    }
}
