using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Filer.Host.Config;

namespace Filer.Host.Storage.Cloud;

/// <summary>
/// Running child process handle for the built-in cloud WebDAV gateway.
/// Abstracted to allow deterministic unit testing without spawning external binaries.
/// </summary>
public interface IManagedGatewayProcess : IDisposable
{
    int ProcessId { get; }
    bool HasExited { get; }
    int ExitCode { get; }
    event EventHandler? Exited;
    void KillTree();
    Task WaitForExitAsync(CancellationToken cancellationToken = default);
}

public sealed record GatewayCommandResult(int ExitCode, string StandardOutput, string StandardError);

/// <summary>
/// Platform/environment abstraction for locating, installing, and launching
/// the built-in cloud WebDAV gateway (OpenList).
/// </summary>
public interface ICloudGatewayEnvironment
{
    string AppBaseDirectory { get; }
    string ManagedGatewayDirectory { get; }
    string BinaryFileName { get; }
    string ReleaseAssetName { get; }

    int ResolveAvailableLoopbackPort(int preferredPort);

    Task<GatewayCommandResult> RunCommandAsync(
        string filePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string initialAdminPassword,
        CancellationToken cancellationToken = default);

    IManagedGatewayProcess StartServerProcess(
        string filePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        Action<string> onOutputLine,
        Action<string> onErrorLine,
        string? googleBrokerRenewUrl = null);

    void MarkExecutable(string filePath);
}

public sealed class DefaultCloudGatewayEnvironment : ICloudGatewayEnvironment
{
    public DefaultCloudGatewayEnvironment(
        string? appBaseDirectory = null,
        string? managedGatewayDirectory = null)
    {
        AppBaseDirectory = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;
        ManagedGatewayDirectory = string.IsNullOrWhiteSpace(managedGatewayDirectory)
            ? Path.Combine(AppConfigStore.DefaultConfigDirectory, "gateway")
            : managedGatewayDirectory;
    }

    public string AppBaseDirectory { get; }
    public string ManagedGatewayDirectory { get; }
    public string BinaryFileName => OperatingSystem.IsWindows() ? "openlist.exe" : "openlist";

    public string ReleaseAssetName
    {
        get
        {
            var arch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "386",
                _ => "amd64",
            };

            if (OperatingSystem.IsWindows())
            {
                return $"openlist-windows-{arch}.zip";
            }

            if (OperatingSystem.IsMacOS())
            {
                return $"openlist-darwin-{arch}.tar.gz";
            }

            return $"openlist-linux-{arch}.tar.gz";
        }
    }

    public int ResolveAvailableLoopbackPort(int preferredPort)
    {
        if (preferredPort is >= 1024 and <= 65535 && TryBindLoopbackPort(preferredPort))
        {
            return preferredPort;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async Task<GatewayCommandResult> RunCommandAsync(
        string filePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string initialAdminPassword,
        CancellationToken cancellationToken = default)
    {
        var startInfo = CreateStartInfo(filePath, arguments, workingDirectory);
        startInfo.Environment["OPENLIST_ADMIN_PASSWORD"] = initialAdminPassword;
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"无法启动内置网关命令: {filePath}");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new GatewayCommandResult(process.ExitCode, stdout, stderr);
    }

    public IManagedGatewayProcess StartServerProcess(
        string filePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        Action<string> onOutputLine,
        Action<string> onErrorLine,
        string? googleBrokerRenewUrl = null)
    {
        var startInfo = CreateStartInfo(filePath, arguments, workingDirectory);
        startInfo.Environment["FILER_GATEWAY_DIAGNOSTICS"] = "1";
        CloudWebDavGatewayService.ConfigureUploadKey(this, filePath, startInfo.Environment);
        // Do not inherit an override from the desktop's environment.
        const string brokerVariable = "FILER_GOOGLE_BROKER_RENEW_URL";
        startInfo.Environment.Remove(brokerVariable);
        if (googleBrokerRenewUrl is not null)
            startInfo.Environment[brokerVariable] = googleBrokerRenewUrl;
        if (OperatingSystem.IsWindows()) WindowsGatewayProxy.ApplyForOpenList(startInfo.Environment);
        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true,
        };

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onOutputLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onErrorLine(e.Data);
            }
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"无法启动内置 WebDAV 服务: {filePath}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new ManagedProcessWrapper(process);
    }

    public void MarkExecutable(string filePath)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(filePath))
        {
            return;
        }

        try
        {
            var mode = File.GetUnixFileMode(filePath);
            mode |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            File.SetUnixFileMode(filePath, mode);
        }
        catch
        {
            // Best-effort permission update on non-Windows platforms.
        }
    }

    private static bool TryBindLoopbackPort(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string filePath,
        IReadOnlyList<string> arguments,
        string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = filePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    private sealed class ManagedProcessWrapper : IManagedGatewayProcess
    {
        private readonly Process _process;
        private bool _disposed;

        public ManagedProcessWrapper(Process process)
        {
            _process = process;
            _process.Exited += (_, _) => Exited?.Invoke(this, EventArgs.Empty);
        }

        public int ProcessId
        {
            get
            {
                try
                {
                    return _process.Id;
                }
                catch
                {
                    return 0;
                }
            }
        }

        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch
                {
                    return true;
                }
            }
        }

        public int ExitCode
        {
            get
            {
                try
                {
                    return _process.HasExited ? _process.ExitCode : 0;
                }
                catch
                {
                    return -1;
                }
            }
        }

        public event EventHandler? Exited;

        public void KillTree()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore race when process already exited.
            }
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                return _process.HasExited ? Task.CompletedTask : _process.WaitForExitAsync(cancellationToken);
            }
            catch
            {
                return Task.CompletedTask;
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _process.Dispose();
            }
            catch
            {
            }
        }
    }
}
