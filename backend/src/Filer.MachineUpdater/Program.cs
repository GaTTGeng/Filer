using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using Filer.Host.Updates;

namespace Filer.MachineUpdater;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return 2;
        var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var root = MachineUpdateProtocol.InstallRoot;
        if (args is ["--verify-root"])
        {
            try { MachineUpdateService.VerifyExistingRoot(root); return 0; }
            catch { return 2; }
        }
        if (args is ["--stop"] or ["--remove"])
        {
            try { return ControlService(args[0]); }
            catch { return 2; }
        }
        if (!string.Equals(directory, Path.Combine(root, MachineUpdateProtocol.WorkerDirectory),
                StringComparison.OrdinalIgnoreCase) || !MachineUpdateProtocol.IsManagedRoot(root))
            return 2;
        try
        {
            MachineUpdateService.RequireProtectedTree(root, directory);
            if (args is ["--register"]) return RegisterService(directory);
            if (args is ["--ping"])
                return new MachineUpdateClient().CallAsync(new("ping")).GetAwaiter().GetResult().Result == "ok" ? 0 : 2;
            if (args is ["--status"])
            {
                var localVersion = FileVersionInfo.GetVersionInfo(Path.Combine(root, "Filer.Desktop.dll"))
                    .ProductVersion?.Split('+')[0];
                if (!SemanticVersion.TryParse(localVersion, out var local)) return 2;
                var reply = new MachineUpdateClient().CallAsync(new("status", Channel: local.IsPrerelease ? "preview" : "stable"))
                    .GetAwaiter().GetResult();
                Console.WriteLine(reply.Result);
                return reply.Result == "ready" ? 0 : 2;
            }
            if (args.Length != 0) return 2;
            using var identity = WindowsIdentity.GetCurrent();
            if (!identity.IsSystem) return 2;
            ServiceBase.Run(new MachineUpdateService(root, directory));
            return 0;
        }
        catch { return 2; }
    }

    private static string SystemSc => Path.Combine(Environment.SystemDirectory, "sc.exe");

    private static int Sc(params string[] args)
    {
        var info = new ProcessStartInfo(SystemSc) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Service manager not available.");
        if (!process.WaitForExit(15_000)) throw new System.TimeoutException("Service manager did not finish.");
        return process.ExitCode;
    }

    private static int ControlService(string action)
    {
        using var service = new ServiceController(MachineUpdateProtocol.ServiceName);
        try
        {
            if (service.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
                service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
        }
        catch (InvalidOperationException ex) when (ex.InnerException is System.ComponentModel.Win32Exception
            { NativeErrorCode: 1060 }) { return 0; }
        return action == "--remove" ? Sc("delete", MachineUpdateProtocol.ServiceName) : 0;
    }

    private static int RegisterService(string directory)
    {
        var stopped = ControlService("--remove");
        if (stopped != 0) return stopped;
        var imagePath = "\"" + Path.Combine(directory, "Filer.MachineUpdater.exe") + "\"";
        var created = Sc("create", MachineUpdateProtocol.ServiceName, "binPath=", imagePath,
            "start=", "auto", "obj=", "LocalSystem", "DisplayName=", "Filer signed update service");
        if (created != 0) return created;
        var started = Sc("start", MachineUpdateProtocol.ServiceName);
        if (started != 0)
        {
            _ = Sc("delete", MachineUpdateProtocol.ServiceName);
            return started;
        }
        using var service = new ServiceController(MachineUpdateProtocol.ServiceName);
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
        return 0;
    }
}

internal sealed class MachineUpdateService : ServiceBase
{
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier InteractiveSid = new(WellKnownSidType.InteractiveSid, null);
    private static readonly SecurityIdentifier NetworkSid = new(WellKnownSidType.NetworkSid, null);
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const FileSystemRights WriteMask = FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories |
        FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership | (FileSystemRights)0x40000000;
    private const string FeedRoot = "https://124.222.25.118:8443/filer/updates";
    private readonly RestartLayout _layout;
    private readonly string _directory;
    private readonly string _key;
    private readonly SemanticVersion _bootstrap;
    private readonly string _channel;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private string StatePath(string channel) => Path.Combine(_directory, $"state-{channel}.json");

    private sealed record State(long Sequence, string? PendingSlot = null, string? RequestedBy = null);

    internal MachineUpdateService(string root, string directory)
    {
        ServiceName = MachineUpdateProtocol.ServiceName;
        _layout = new RestartLayout(root);
        _directory = directory;
        _key = File.ReadAllText(Path.Combine(directory, MachineUpdateProtocol.PublicKeyFile));
        var version = FileVersionInfo.GetVersionInfo(Path.Combine(root, "Filer.Desktop.dll")).ProductVersion?.Split('+')[0];
        if (!SemanticVersion.TryParse(version, out _bootstrap))
            throw new InvalidDataException("Invalid initial version.");
        _channel = _bootstrap.IsPrerelease ? "preview" : "stable";
        _http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
                AppUpdateService.ValidateServerCertificate(request.RequestUri?.Host, cert, errors),
        }) { Timeout = TimeSpan.FromSeconds(12) };
    }

    protected override void OnStart(string[] args) => _loop = Task.Run(() => RunAsync(_stop.Token));

    protected override void OnStop()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(4)); } catch (AggregateException) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Cancel();
            _http.Dispose();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }

    private static bool Trusted(SecurityIdentifier sid) => sid.Equals(SystemSid) || sid.Equals(AdminSid) ||
        sid.Value == TrustedInstaller;

    private static void RequireProtected(FileSystemInfo entry)
    {
        if (!entry.Exists || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Unexpected machine update directory or file.");

        var acl = entry is DirectoryInfo dir
            ? (FileSystemSecurity)dir.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
            : ((FileInfo)entry).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Trusted(owner))
            throw new UnauthorizedAccessException("Unsafe machine update owner.");
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
                (rule.FileSystemRights & WriteMask) != 0 &&
                rule.IdentityReference is SecurityIdentifier sid && !Trusted(sid))
                throw new UnauthorizedAccessException("Unsafe machine update permissions.");
        }
    }

    internal static void VerifyExistingRoot(string root)
    {
        RequireProtected(new DirectoryInfo(Path.GetDirectoryName(root)!));
        if (new DirectoryInfo(root).Exists)
        {
            RequireProtected(new DirectoryInfo(root));
            var updater = Path.Combine(root, MachineUpdateProtocol.WorkerDirectory);
            if (new DirectoryInfo(updater).Exists) RequireProtectedTree(root, updater);
        }
    }

    internal static void RequireProtectedTree(string root, string workerDirectory)
    {
        RequireProtected(new DirectoryInfo(root));
        RequireProtected(new FileInfo(Path.Combine(root, "Filer.Desktop.dll")));
        RequireProtected(new DirectoryInfo(workerDirectory));
        var directories = new Stack<DirectoryInfo>();
        directories.Push(new DirectoryInfo(workerDirectory));
        while (directories.TryPop(out var directory))
        {
            foreach (var child in directory.EnumerateFileSystemInfos())
            {
                RequireProtected(child);
                if (child is DirectoryInfo subdirectory) directories.Push(subdirectory);
            }
        }
        var slots = new DirectoryInfo(Path.Combine(root, RestartLayout.DirectoryName));
        if (slots.Exists)
        {
            RequireProtected(slots);
            foreach (var entry in slots.EnumerateFileSystemInfos("*", new EnumerationOptions
                { RecurseSubdirectories = false, AttributesToSkip = 0 })) RequireProtected(entry);
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.SetOwner(SystemSid);
        acl.AddAccessRule(new PipeAccessRule(NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(SystemSid, PipeAccessRights.FullControl, AccessControlType.Allow));
        // No CreateNewInstance right for interactive callers.
        foreach (var sid in new[] { InteractiveSid, AdminSid })
            acl.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.Read | PipeAccessRights.WriteData |
                PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(MachineUpdateProtocol.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 64 * 1024, 64 * 1024, acl);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lifetime.CancelAfter(TimeSpan.FromMinutes(6));
                // Read a bounded frame before impersonating; named pipe identification is
                // used only to bind a staged attempt to its initiating Windows account.
                var request = await MachineUpdateProtocol.ReadAsync<MachineUpdateRequest>(pipe, lifetime.Token)
                    .ConfigureAwait(false);
                string? caller = null;
                pipe.RunAsClient(() => { using var identity = WindowsIdentity.GetCurrent(true);
                    caller = identity?.User?.Value; });
                if (caller is null) continue;
                MachineUpdateReply reply;
                try { reply = await HandleAsync(request, caller, pipe, lifetime.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { reply = new("failed"); }
                await MachineUpdateProtocol.SendAsync(pipe, reply, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<MachineUpdateReply> HandleAsync(MachineUpdateRequest request, string caller, NamedPipeServerStream pipe,
        CancellationToken ct)
    {
        if (request.Operation == "ping") return new("ok");
        if (request.Operation is not ("status" or "prepare" or "confirm")) return new("failed");
        if (!_layout.IsSupportedBase()) return new("failed");

        var channel = request.Channel;
        if (request.Operation != "status")
        {
            if (!SemanticVersion.TryParse(request.Version, out var requested) || requested.ToString() != request.Version)
                return new("failed");
            channel = requested.IsPrerelease ? "preview" : "stable";
        }
        if (channel is not ("stable" or "preview")) return new("failed");
        if (request.Operation == "confirm")
        {
            var state = ReadState(channel);
            var pending = _layout.PendingSlot;
            if (state?.RequestedBy != caller || state.PendingSlot != request.Slot ||
                pending is null || pending.Id != request.Slot || pending.Version != request.Version ||
                !IsTrialCaller(pipe, _layout.Resolve(pending)) ||
                !_layout.Confirm(_layout.SlotDirectory(pending), pending.Version, pending.Id, pruneOldSlots: false))
                return new("failed");
            return new("confirmed");
        }

        if (channel == "preview" && (_channel != "preview" ||
            !SemanticVersion.TryParse(_layout.ActiveVersion ?? _bootstrap.ToString(), out var running) ||
            !running.IsPrerelease)) return new("unenrolled");

        var origin = ReadState(_channel);
        SignedMachineRelease? baseline = null;
        if (origin is null)
        {
            // No first-install floor can be inferred from an arbitrary future preview.
            baseline = await ReadFeedAsync(_channel, ct).ConfigureAwait(false);
            if (baseline?.Version != _bootstrap.ToString()) return new("unenrolled");
            origin = new State(baseline.Sequence);
            WriteState(_channel, origin);
        }

        var release = channel == _channel && baseline is not null
            ? baseline : await ReadFeedAsync(channel, ct).ConfigureAwait(false);
        var floor = channel == _channel ? origin.Sequence : ReadState(channel)?.Sequence ?? 0;
        if (request.Operation == "status")
            return new("ready", Version: IsCandidate(release, floor) ? release!.Version : null);

        if (!IsCandidate(release, floor) || release!.Version != request.Version) return new("not-authorized");
        return await PrepareAsync(release, caller, pipe, ct).ConfigureAwait(false);
    }

    private static bool IsTrialCaller(NamedPipeServerStream pipe, string? expectedExecutable)
    {
        if (expectedExecutable is null || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) ||
            pid is 0 or > int.MaxValue) return false;
        using var process = Process.GetProcessById((int)pid);
        return string.Equals(process.MainModule?.FileName, expectedExecutable, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    private bool IsCandidate(SignedMachineRelease? release, long floor) =>
        release is not null && release.Sequence > floor &&
        SemanticVersion.TryParse(_layout.ActiveVersion ?? _bootstrap.ToString(), out var installed) &&
        release.AllowsUpgradeFrom(installed);

    private async Task<SignedMachineRelease?> ReadFeedAsync(string channel, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        ct = timeout.Token;
        var segment = channel == "preview" ? "/preview" : "";
        using var response = await _http.GetAsync(FeedRoot + segment + "/machine/latest.json",
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength is > SignedMachineRelease.MaxEnvelopeBytes)
            throw new InvalidDataException("Oversized machine update envelope.");
        using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = new byte[SignedMachineRelease.MaxEnvelopeBytes + 1];
        var count = await body.ReadAtLeastAsync(bytes, bytes.Length, false, ct)
            .ConfigureAwait(false);
        return SignedMachineRelease.VerifyEnvelope(bytes.AsSpan(0, count), _key, channel, 0, DateTimeOffset.UtcNow);
    }

    private async Task<MachineUpdateReply> PrepareAsync(SignedMachineRelease release, string caller, Stream pipe,
        CancellationToken ct)
    {
        var work = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var package = Path.Combine(work, release.Installer);
        var installerExited = true;
        try
        {
            await using (var target = new FileStream(package, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                await MachineUpdateProtocol.SendAsync(pipe, new MachineUpdateReply("send"), ct).ConfigureAwait(false);
                var buffer = new byte[65536];
                for (long remaining = release.Size; remaining > 0;)
                {
                    var length = (int)Math.Min(buffer.Length, remaining);
                    await pipe.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                    await target.WriteAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                    remaining -= length;
                }
                await target.FlushAsync(ct).ConfigureAwait(false);
            }
            await using var locked = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            await release.VerifyInstallerAsync(locked, ct).ConfigureAwait(false);
            var identity = FileVersionInfo.GetVersionInfo(package);
            if (release.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
                !DefaultUpdateEnvironment.HasInstallerIdentity(identity.FileDescription, identity.ProductVersion, release.Version))
                throw new InvalidDataException("Invalid setup identity.");

            using var lease = _layout.Begin(release.Version, out var slot);
            var slotDirectory = _layout.SlotDirectory(slot);
            if (Directory.Exists(slotDirectory)) throw new InvalidDataException("Update path already exists.");
            var setup = RestartTransaction.StartInfo(package);
            foreach (var argument in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOCLOSEAPPLICATIONS",
                         "/NORESTARTAPPLICATIONS", "/ALLUSERS", "/FILER_MACHINE_SLOT=" + slot.Id, "/DIR=" + slotDirectory })
                setup.ArgumentList.Add(argument);
            using var process = Process.Start(setup) ?? throw new IOException("Setup could not start.");
            installerExited = false;
            // Never activate an attempt if the installer did not finish in time.
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            installerExited = true;
            if (process.ExitCode != 0 || _layout.Resolve(slot) is null ||
                release.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                return new("failed");
            WriteState(release.Channel, new State(release.Sequence, slot.Id, caller));
            return new("staged", slot.Id, slot.Version);
        }
        finally
        {
            if (installerExited)
                try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private State? ReadState(string channel)
    {
        var path = StatePath(channel);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length is < 1 or > 1024) throw new InvalidDataException("Invalid state.");
        var state = JsonSerializer.Deserialize<State>(File.ReadAllBytes(path));
        return state is { Sequence: > 0 } ? state : throw new InvalidDataException("Invalid state.");
    }

    private void WriteState(string channel, State state)
    {
        var temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, state);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, StatePath(channel), overwrite: true);
    }
}
