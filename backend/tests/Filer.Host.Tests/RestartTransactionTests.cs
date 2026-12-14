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
    [InlineData("Filer Setup (restart-v1)", "1.3.1", "1.3.1", true)]
    [InlineData("Filer Setup (restart-v1)  ", "1.3.1  ", "1.3.1", true)]
    [InlineData("Filer Setup (restart-v1) ", Preview + "   ", Preview, true)]
    [InlineData("Filer Setup ", "1.3.1 ", "1.3.1", false)]
    [InlineData("Filer Setup (restart-v2) ", "1.3.1 ", "1.3.1", false)]
    [InlineData("Filer Setup (restart-v1) ", "1.3.10 ", "1.3.1", false)]
    [InlineData("Filer Setup (restart-v1) ", Preview, "1.4.0", false)]
    [InlineData(" Filer Setup (restart-v1)", "1.3.1", "1.3.1", false)]
    [InlineData("Filer Setup (restart-v1)", "1.3.1\t", "1.3.1", false)]
    [InlineData(null, "1.3.1", "1.3.1", false)]
    [InlineData("Filer Setup (restart-v1)", null, "1.3.1", false)]
    public void InstallerIdentityIgnoresOnlyResourcePadding(string? description, string? version, string expected, bool valid)
    {
        Assert.Equal(valid, DefaultUpdateEnvironment.HasInstallerIdentity(description, version, expected));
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
        transaction.Run((start, _) =>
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
    [InlineData(false)]
    [InlineData(true)]
    public void BackgroundUpdateNeverReopensFallbackAndCommitsOnlyAfterAHiddenTrial(bool healthy)
    {
        var previous = Activate("1.4.0");
        using var transaction = new RestartTransaction(_layout, _package, Preview, machine: true);
        var attemptedLaunch = false;
        void Run() => transaction.RunMachine(Preview,
            () =>
            {
                using var lease = _layout.Begin(Preview, out var slot);
                var target = _layout.SlotDirectory(slot);
                StageFiles(target, Preview);
                File.WriteAllText(Path.Combine(target, "dist", "filer-background-update-v1.txt"), "v1");
                return new MachineUpdateReply("staged", slot.Id, slot.Version);
            },
            (start, slot) =>
            {
                attemptedLaunch = true;
                Assert.Contains(RestartTransaction.BackgroundTrialArgument, start.ArgumentList);
                Assert.Equal(previous, _layout.ActiveExecutable());
                if (!healthy) return false;
                return _layout.Confirm(Path.GetDirectoryName(start.FileName)!, Preview,
                    start.Environment[RestartLayout.TrialVariable]);
            }, _ => throw new Exception("The old window must not reopen"), reopen: false);

        if (healthy) Run();
        else Assert.Throws<IOException>(Run);
        Assert.True(attemptedLaunch);
        Assert.Equal(healthy ? Preview : "1.4.0", _layout.ActiveVersion);
    }

    [Fact]
    public void LegacyCandidateIsNotLaunchedOnNormalExit()
    {
        var previous = Activate("1.4.0");
        using var transaction = new RestartTransaction(_layout, _package, Preview);
        Assert.Throws<InvalidDataException>(() => transaction.Run((setup, _) =>
        {
            var target = setup.ArgumentList.Single(arg => arg.StartsWith("/DIR="))[5..];
            StageFiles(target, Preview);
            return true;
        }, _ => throw new Exception("No visible launch is allowed"), reopen: false));
        Assert.Equal(previous, _layout.ActiveExecutable());
    }

    [Theory]
    [InlineData("not-authorized")]
    [InlineData("failed")]
    [InlineData("staged-without-slot")]
    [InlineData("invalid-frame")]
    public void RejectedMachineStageReopensBootstrapAndPreservesTheActiveVersion(string rejection)
    {
        var previous = Activate("1.4.0");
        using var transaction = new RestartTransaction(_layout, _package, "1.4.1", machine: true);
        var recovered = new List<string>();
        var launchAttempts = 0;
        transaction.RunMachine("1.4.1",
            () => rejection == "invalid-frame" ? throw new InvalidDataException("Bad stage reply.") :
                new MachineUpdateReply(rejection == "staged-without-slot" ? "staged" : rejection),
            (_, _) => { launchAttempts++; return false; },
            start => { recovered.Add(start.FileName); return true; });
        Assert.Equal(new[] { _layout.Bootstrap }, recovered);
        Assert.Equal(0, launchAttempts);
        Assert.Equal(previous, _layout.ActiveExecutable());
    }

    [Theory]
    [InlineData("setup")]
    [InlineData("missing")]
    [InlineData("wrong-version")]
    [InlineData("exit")]
    public void FailureRestartsViaBootstrapOnlyOnce_WithoutChangingPointer(string failure)
    {
        var previous = Activate("1.3.0");
        var fallbackCount = 0;
        string? attempted = null;
        using var transaction = new RestartTransaction(_layout, _package, Preview);
        transaction.Run((setup, _) =>
        {
            attempted = setup.ArgumentList.Single(a => a.StartsWith("/DIR="))[5..];
            if (failure != "missing") StageFiles(attempted, failure == "wrong-version" ? "1.2.0" : Preview);
            return failure != "setup";
        }, start =>
        {
            if (start.FileName == _layout.Bootstrap)
            {
                fallbackCount++;
                Assert.False(start.Environment.ContainsKey(RestartLayout.TrialVariable));
                return true;
            }
            return false;
        });
        Assert.Equal(1, fallbackCount);
        Assert.NotNull(attempted);
        Assert.False(Directory.Exists(attempted));
        Assert.True(File.Exists(previous));
        Assert.Equal(previous, _layout.ActiveExecutable());
        Assert.Equal(Preview, _layout.InterruptedVersion);
    }

    [Fact]
    public void TimedOutStageRestoresOnceWithoutRemovingLivePayload()
    {
        var previous = Activate("1.3.0");
        using var transaction = new RestartTransaction(_layout, _package, Preview);
        string? attempted = null;
        var restored = 0;
        transaction.Run((setup, onTimeout) =>
        {
            attempted = setup.ArgumentList.Single(arg => arg.StartsWith("/DIR="))[5..];
            StageFiles(attempted, Preview);
            onTimeout(); // Model a still-running installer past the UI deadline.
            Assert.Equal(1, restored);
            Assert.True(Directory.Exists(attempted));
            Assert.Throws<IOException>(() => _layout.Begin(Preview, out _));
            return false; // Installer has now exited.
        }, child =>
        {
            Assert.Equal(_layout.Bootstrap, child.FileName);
            restored++;
            return true;
        });
        Assert.Equal(1, restored);
        Assert.NotNull(attempted);
        Assert.False(Directory.Exists(attempted));
        Assert.Equal(previous, _layout.ActiveExecutable());
        Assert.Equal(Preview, _layout.InterruptedVersion);
    }

    [Fact]
    public void UncertainCandidateLifetimeDoesNotDeletePayload()
    {
        var previous = Activate("1.3.0");
        using var transaction = new RestartTransaction(_layout, _package, Preview);
        string? attempted = null;
        transaction.Run((setup, _) =>
        {
            attempted = setup.ArgumentList.Single(arg => arg.StartsWith("/DIR="))[5..];
            StageFiles(attempted, Preview);
            return true;
        }, child =>
        {
            if (child.FileName == _layout.Bootstrap) return true;
            throw new IOException("Could not observe candidate process exit.");
        });
        Assert.NotNull(attempted);
        Assert.True(Directory.Exists(attempted));
        Assert.Equal(previous, _layout.ActiveExecutable());
        Assert.Equal(Preview, _layout.InterruptedVersion);
    }

    [Fact]
    public void FailureCleanupDoesNotTraverseReparseEntries()
    {
        if (OperatingSystem.IsWindows()) return;
        var previous = Activate("1.3.0");
        using var transaction = new RestartTransaction(_layout, _package, Preview);
        string? attempted = null;
        transaction.Run((setup, _) =>
        {
            attempted = setup.ArgumentList.Single(arg => arg.StartsWith("/DIR="))[5..];
            StageFiles(attempted, Preview);
            Directory.CreateSymbolicLink(Path.Combine(attempted, "linked"), Path.GetDirectoryName(previous)!);
            return false;
        }, child => child.FileName == _layout.Bootstrap);
        Assert.NotNull(attempted);
        Assert.True(Directory.Exists(attempted));
        Assert.Equal(previous, _layout.ActiveExecutable());
        Assert.True(File.Exists(previous));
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
