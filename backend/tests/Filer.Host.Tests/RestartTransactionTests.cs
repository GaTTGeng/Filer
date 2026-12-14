using System.Diagnostics;
using System.Text.Json;
using Filer.Host.Updates;

namespace Filer.Host.Tests;

public sealed class RestartTransactionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Filer test " + Guid.NewGuid().ToString("N"));
    private readonly RestartLayout _layout;
    private readonly string _package;
    private const string Preview = "1.4.0-release.g9876543210ab";

    public RestartTransactionTests()
    {
        Directory.CreateDirectory(_root);
        _layout = new RestartLayout(_root, File.ReadAllText);
        _package = Path.Combine(_root, "fixture.exe");
        File.WriteAllText(_package, "installer fixture");
        File.WriteAllText(_layout.Bootstrap, "original");
        File.WriteAllText(Path.Combine(_root, "restart-layout.txt"), "restart-v1");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static void StageFiles(string dir, string version)
    {
        Directory.CreateDirectory(Path.Combine(dir, "dist"));
        File.WriteAllText(Path.Combine(dir, "dist", "index.html"), "ready");
        File.WriteAllText(Path.Combine(dir, RestartLayout.Executable), "candidate");
        File.WriteAllText(Path.Combine(dir, "Filer.Desktop.dll"), version + "+commit");
    }

    private string Activate(string version)
    {
        using var lease = _layout.Begin(version, out var slot);
        var path = _layout.SlotDirectory(slot);
        StageFiles(path, version);
        Assert.True(_layout.Confirm(path, version, slot.Id));
        return _layout.ActiveExecutable()!;
    }

    [Theory]
    [InlineData("1.3.0", "1.4.0")]
    [InlineData("1.3.0", Preview)]
    [InlineData(Preview, "1.3.1")]
    public void StagesBesideCurrentAndCommitsOnlyAfterBoundStartup(string current, string version)
    {
        var previous = Activate(current);
        using var transaction = new RestartTransaction(_layout, _package, version);
        Assert.Throws<IOException>(() => _layout.Begin(version, out _));
        string? target = null;
        ProcessStartInfo? candidate = null;
        transaction.Run(start =>
        {
            Assert.False(start.UseShellExecute);
            Assert.Equal(_package, start.FileName);
            Assert.Contains("/VERYSILENT", start.ArgumentList);
            Assert.Contains("/NOCLOSEAPPLICATIONS", start.ArgumentList);
            Assert.Contains("/NORESTART", start.ArgumentList);
            Assert.Contains("/CURRENTUSER", start.ArgumentList);
            Assert.DoesNotContain("/FILER_AUTOSTART", start.ArgumentList);
            Assert.DoesNotContain("/FORCECLOSEAPPLICATIONS", start.ArgumentList);
            var id = start.ArgumentList.Single(a => a.StartsWith("/FILER_SLOT=")).Split('=')[1];
            target = Path.Combine(_root, ".filer-versions", id);
            Assert.Contains("/DIR=" + target, start.ArgumentList);
            Assert.Equal(previous, _layout.ActiveExecutable());
            StageFiles(target, version);
            return true;
        }, start => { candidate = start; return true; });

        Assert.NotNull(candidate);
        Assert.NotNull(target);
        Assert.Equal(_root, RestartLayout.InstallationRoot(target + Path.DirectorySeparatorChar));
        Assert.Equal(previous, _layout.ActiveExecutable());
        Assert.Equal(version, _layout.InterruptedVersion);
        Assert.Equal(Path.Combine(target, RestartLayout.Executable), candidate.FileName);
        Assert.False(candidate.UseShellExecute);
        var ticket = candidate.Environment[RestartLayout.TrialVariable];
        Assert.False(_layout.Confirm(target, current, ticket));
        Assert.False(_layout.Confirm(_root, version, ticket));
        Assert.False(_layout.Confirm(target, version, "wrong"));
        Assert.Equal(previous, _layout.ActiveExecutable());
        Assert.True(_layout.Confirm(target, version, ticket));
        Assert.Equal(candidate.FileName, _layout.ActiveExecutable());
        Assert.False(_layout.Confirm(target, version, ticket));
        Assert.Null(_layout.InterruptedVersion);
        Assert.True(File.Exists(previous));
        Assert.Equal("original", File.ReadAllText(_layout.Bootstrap));
    }

    [Theory]
    [InlineData("setup")]
    [InlineData("missing")]
    [InlineData("wrong-version")]
    [InlineData("launch")]
    [InlineData("exit")]
    public void FailureRestartsViaBootstrapOnlyOnce_WithoutChangingPointer(string failure)
    {
        var previous = Activate("1.3.0");
        var fallbackCount = 0;
        using var transaction = new RestartTransaction(_layout, _package, Preview);
        transaction.Run(setup =>
        {
            if (failure == "setup") return false;
            var dir = setup.ArgumentList.Single(a => a.StartsWith("/DIR="))[5..];
            if (failure != "missing") StageFiles(dir, failure == "wrong-version" ? "1.2.0" : Preview);
            return true;
        }, start =>
        {
            if (start.FileName == _layout.Bootstrap)
            {
                fallbackCount++;
                Assert.False(start.Environment.ContainsKey(RestartLayout.TrialVariable));
                return true;
            }
            if (failure == "launch") throw new IOException("launch failed");
            return false;
        });
        Assert.Equal(1, fallbackCount);
        Assert.Equal(previous, _layout.ActiveExecutable());
        Assert.Equal(Preview, _layout.InterruptedVersion);
    }

    [Fact]
    public void InterruptedBeforeSetup_NeverRedirectsOrCommitsAnAbandonedTrial()
    {
        var previous = Activate("1.3.0");
        RestartLayout.Slot old;
        using (_layout.Begin(Preview, out old)) { }
        Assert.Equal(previous, _layout.ActiveExecutable());
        Assert.Equal(Preview, _layout.InterruptedVersion);
        using var retry = _layout.Begin(Preview, out var replacement);
        StageFiles(_layout.SlotDirectory(old), Preview);
        Assert.False(_layout.Confirm(_layout.SlotDirectory(old), Preview, old.Id));
        Assert.NotEqual(old.Id, replacement.Id);
        Assert.Equal(previous, _layout.ActiveExecutable());
    }

    [Fact]
    public void LegacyOrMalformedPointersNeverLaunchAndRecoveryIsExplicit()
    {
        Activate("1.3.0");
        var active = Path.Combine(_root, ".filer-versions", "active.json");
        File.WriteAllText(active, "not-json");
        Assert.Null(_layout.ActiveExecutable());
        File.WriteAllText(active, JsonSerializer.Serialize(new RestartLayout.Slot("../outside", "1.3.0", null)));
        Assert.Null(_layout.ActiveExecutable());
        Assert.Throws<InvalidDataException>(() => _layout.Begin("1.2.0-../payload", out _));
        File.Delete(Path.Combine(_root, "restart-layout.txt"));
        Assert.Throws<InvalidDataException>(() => _layout.Begin("1.4.0", out _));
        Assert.Equal(_root, RestartLayout.InstallationRoot(_root + Path.DirectorySeparatorChar));
        Assert.True(DefaultUpdateEnvironment.IsRecovery(["--recovery"]));
        Assert.False(DefaultUpdateEnvironment.IsRecovery(["--prod"]));
    }

    [Fact]
    public void RedirectRefusesSymlinkInsideCandidate()
    {
        if (OperatingSystem.IsWindows()) return; // Symlinks can require extra privileges.
        var current = Activate(Preview);
        File.CreateSymbolicLink(Path.Combine(Path.GetDirectoryName(current)!, "untrusted.dll"), _layout.Bootstrap);
        Assert.Null(_layout.ActiveExecutable());
    }
}
