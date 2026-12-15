using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace Filer.Host.Updates;

public interface IRestartUpdateHost
{
    void PrepareRestart(RestartTransaction transaction);
}

/// <summary>Owns the package read lock from verification until the staging process exits.</summary>
public sealed class RestartTransaction : IDisposable
{
    public const string BackgroundTrialArgument = "--background-update-trial";
    private const string BackgroundTrialMarker = "filer-background-update-v1.txt";
    private readonly RestartLayout _layout;
    private readonly RestartLayout.Slot _slot;
    private readonly FileStream? _lease;
    private readonly string? _machineVersion;
    private readonly FileStream _package;
    private readonly ILogger? _logger;

    internal RestartTransaction(RestartLayout layout, string package, string version, bool machine = false, ILogger? logger = null)
    {
        _layout = layout;
        _logger = logger;
        _package = File.Open(package, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (machine)
        {
            _machineVersion = version;
            _slot = null!;
            return;
        }
        try
        {
            _lease = layout.Begin(version, out _slot);
        }
        catch
        {
            _package.Dispose();
            throw;
        }
    }

    // Called from desktop OnExit only after closing WebView, saving bounds, stopping
    // transfers and releasing the ordinary application mutex. No process is killed.
    public void CompleteShutdown(bool reopen = true)
    {
        if (_machineVersion is { } version) RunMachine(version, reopen);
        else Run(Stage, Launch, reopen);
    }

    private void RunMachine(string version, bool reopen) => RunMachine(version,
        () => new MachineUpdateClient(_logger).CallAsync(new("prepare", version), _package).GetAwaiter().GetResult(),
        LaunchMachineTrial, start =>
        {
            using var recovery = Start(start);
            return recovery is not null;
        }, reopen);

    internal void RunMachine(string version, Func<MachineUpdateReply> prepare,
        Func<ProcessStartInfo, RestartLayout.Slot, bool> launch, Func<ProcessStartInfo, bool> recover, bool reopen = true)
    {
        try
        {
            var response = prepare();
            var slot = _layout.PendingSlot;
            if (response.Result != "staged" || slot is null || response.Slot != slot.Id ||
                response.Version != version || slot.Version != version || _layout.Resolve(slot) is not { } executable)
                throw new InvalidDataException("系统级更新未获授权或未能完成准备。");
            // The desktop starts its trial as the current user. The broker never launches a desktop.
            var start = TrialStartInfo(executable, slot, reopen);
            if (!launch(start, slot)) throw new IOException("新版本未确认就绪，保留原版本。");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or OperationCanceledException or TimeoutException or
            UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // Active never changes until a healthy candidate confirms this exact slot.
            if (!reopen) throw;
            if (!recover(StartInfo(_layout.Bootstrap)))
                throw new InvalidOperationException("更新未完成，请从原快捷方式打开 Filer。", ex);
        }
    }

    private bool LaunchMachineTrial(ProcessStartInfo start, RestartLayout.Slot slot)
    {
        using var trial = Start(start);
        if (trial is null) return false;
        while (_layout.IsPending(slot))
            if (trial.WaitForExit(200)) return !_layout.IsPending(slot);
        return true;
    }

    // A false step result is only returned after its process has exited or was never started.
    // An exception while its lifetime is uncertain must not permit payload removal.
    internal void Run(Func<ProcessStartInfo, Action, bool> stage, Func<ProcessStartInfo, bool> launch, bool reopen = true)
    {
        var settled = false;
        var recoveryAttempted = false;
        var recoveryStarted = false;

        void RestoreOnce()
        {
            if (!reopen || recoveryAttempted) return;
            recoveryAttempted = true;
            recoveryStarted = launch(StartInfo(_layout.Bootstrap));
        }

        try
        {
            var slotDir = _layout.SlotDirectory(_slot);
            var setup = StartInfo(_package.Name);
            foreach (var arg in new[] { "/VERYSILENT", "/NORESTART", "/NOCLOSEAPPLICATIONS",
                         "/NORESTARTAPPLICATIONS", "/CURRENTUSER", "/FILER_SLOT=" + _slot.Id, "/DIR=" + slotDir })
                setup.ArgumentList.Add(arg);
            if (!_layout.IsSupportedBase() || Directory.Exists(slotDir))
                throw new InvalidOperationException("安装未完成，原版本未被替换。");
            var staged = stage(setup, RestoreOnce);
            settled = true;
            if (!staged) throw new InvalidOperationException("安装未完成，原版本未被替换。");

            var entry = _layout.Resolve(_slot) ?? throw new InvalidDataException("新版本校验失败。");
            var candidate = TrialStartInfo(entry, _slot, reopen);
            settled = false;
            if (!launch(candidate) && _layout.IsPending(_slot))
            {
                settled = true;
                throw new InvalidOperationException("新版本未能启动。");
            }
        }
        catch (Exception error)
        {
            if (settled) _layout.DiscardFailedPayload(_slot);
            if (!reopen) throw;
            RestoreOnce();
            if (!recoveryStarted)
                throw new InvalidOperationException("更新未完成，请从原快捷方式打开 Filer。", error);
        }
    }

    private static ProcessStartInfo TrialStartInfo(string executable, RestartLayout.Slot slot, bool reopen)
    {
        var start = StartInfo(executable);
        start.Environment.Remove("FILER_UI_MODE");
        start.Environment.Remove("FILER_DEV_SERVER_URL");
        start.Environment.Remove("FILER_DIST_DIR");
        start.Environment[RestartLayout.TrialVariable] = slot.Id;
        start.ArgumentList.Add("--prod");
        if (!reopen)
        {
            // Older packages do not recognize this switch and would show a window.
            var marker = Path.Combine(start.WorkingDirectory, "dist", BackgroundTrialMarker);
            if (!File.Exists(marker))
                throw new InvalidDataException("此版本不支持退出后后台更新。");
            start.ArgumentList.Add(BackgroundTrialArgument);
        }
        return start;
    }

    internal static ProcessStartInfo StartInfo(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
        };
        start.Environment.Remove(RestartLayout.TrialVariable);
        return start;
    }

    private static Process? Start(ProcessStartInfo start)
    {
        try { return Process.Start(start); }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static bool Stage(ProcessStartInfo setup, Action onTimeout)
    {
        using var process = Start(setup);
        if (process is null) return false;
        if (process.WaitForExit(300_000)) return process.ExitCode == 0;

        // Restore the usable version promptly, but keep the lease and payload intact
        // until the installer has actually exited. Never activate a timed-out attempt.
        try { onTimeout(); }
        finally { process.WaitForExit(); }
        return false;
    }

    private bool Launch(ProcessStartInfo start)
    {
        using var child = Start(start);
        if (child is null) return false;
        if (!start.Environment.ContainsKey(RestartLayout.TrialVariable)) return true;

        // Keep observing a slow trial. Do not kill it, open a second window, or
        // discard its files until it exits without acknowledging this exact slot.
        while (_layout.IsPending(_slot))
            if (child.WaitForExit(200)) return !_layout.IsPending(_slot);
        return true;
    }

    public void Dispose()
    {
        _package.Dispose();
        _lease?.Dispose();
    }
}
