using System.Diagnostics;

namespace Filer.Host.Updates;

public interface IRestartUpdateHost
{
    void PrepareRestart(RestartTransaction transaction);
}

/// <summary>Owns the package read lock from verification until the staging process exits.</summary>
public sealed class RestartTransaction : IDisposable
{
    private readonly RestartLayout _layout;
    private readonly RestartLayout.Slot _slot;
    private readonly FileStream _lease;
    private readonly FileStream _package;

    internal RestartTransaction(RestartLayout layout, string package, string version)
    {
        _layout = layout;
        _package = File.Open(package, FileMode.Open, FileAccess.Read, FileShare.Read);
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
    public void CompleteShutdown()
    {
        Run(Stage, Launch);
    }

    // A false step result is only returned after its process has exited or was never started.
    // An exception while its lifetime is uncertain must not permit payload removal.
    internal void Run(Func<ProcessStartInfo, Action, bool> stage, Func<ProcessStartInfo, bool> launch)
    {
        var settled = false;
        var recoveryAttempted = false;
        var recoveryStarted = false;

        void RestoreOnce()
        {
            if (recoveryAttempted) return;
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
            var candidate = StartInfo(entry);
            candidate.Environment.Remove("FILER_UI_MODE");
            candidate.Environment.Remove("FILER_DEV_SERVER_URL");
            candidate.Environment.Remove("FILER_DIST_DIR");
            candidate.ArgumentList.Add("--prod");
            candidate.Environment[RestartLayout.TrialVariable] = _slot.Id;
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
            RestoreOnce();
            if (!recoveryStarted)
                throw new InvalidOperationException("更新未完成，请从原快捷方式打开 Filer。", error);
        }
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
        _lease.Dispose();
    }
}
