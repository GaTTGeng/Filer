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

    internal void Run(Func<ProcessStartInfo, bool> stage, Func<ProcessStartInfo, bool> launch)
    {
        try
        {
            var slotDir = _layout.SlotDirectory(_slot);
            var setup = StartInfo(_package.Name);
            foreach (var arg in new[] { "/VERYSILENT", "/NORESTART", "/NOCLOSEAPPLICATIONS",
                         "/NORESTARTAPPLICATIONS", "/CURRENTUSER", "/FILER_SLOT=" + _slot.Id, "/DIR=" + slotDir })
                setup.ArgumentList.Add(arg);
            if (!_layout.IsSupportedBase() || Directory.Exists(slotDir) || !stage(setup))
                throw new InvalidOperationException("安装未完成，原版本未被替换。");

            var entry = _layout.Resolve(_slot) ?? throw new InvalidDataException("新版本校验失败。");
            var candidate = StartInfo(entry);
            candidate.Environment.Remove("FILER_UI_MODE");
            candidate.Environment.Remove("FILER_DEV_SERVER_URL");
            candidate.Environment.Remove("FILER_DIST_DIR");
            candidate.ArgumentList.Add("--prod");
            candidate.Environment[RestartLayout.TrialVariable] = _slot.Id;
            if (!launch(candidate) && _layout.InterruptedVersion == _slot.Version)
                throw new InvalidOperationException("新版本未能启动。");
        }
        catch (Exception error)
        {
            // A single ordinary launch goes through the last confirmed pointer. Neither
            // the bootstrap nor an interrupted slot will schedule the failed update again.
            if (!launch(StartInfo(_layout.Bootstrap)))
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

    private static bool Stage(ProcessStartInfo setup)
    {
        using var process = Process.Start(setup);
        return process is not null && process.WaitForExit(300_000) && process.ExitCode == 0;
    }

    private bool Launch(ProcessStartInfo start)
    {
        using var child = Process.Start(start);
        if (child is null) return false;
        if (!start.Environment.ContainsKey(RestartLayout.TrialVariable)) return true;
        // Do not kill a slow startup or open a duplicate window. Only a frontend
        // acknowledgement can commit; until then the shortcut still uses the old copy.
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(45) && _layout.InterruptedVersion == _slot.Version)
            if (child.WaitForExit(200)) return false;
        return true;
    }

    public void Dispose()
    {
        _package.Dispose();
        _lease.Dispose();
    }
}
