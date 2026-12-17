using Filer.Host.Host;

namespace Filer.Host.Tests;

public sealed class FrontendTargetResolverTests
{
    [Fact]
    public void AutoMode_UsesDevServerInDebugAndVirtualHostInRelease()
    {
        var options = new FrontendLaunchOptions();

        var debugTarget = FrontendTargetResolver.Resolve(options, isDebugBuild: true, baseDirectory: Path.GetTempPath());
        Assert.Equal(FrontendMode.Development, debugTarget.ResolvedMode);
        Assert.Equal(new Uri("http://localhost:3000/"), debugTarget.EntryUri);
        Assert.False(debugTarget.UseVirtualHostMapping);

        var releaseTarget = FrontendTargetResolver.Resolve(options, isDebugBuild: false, baseDirectory: Path.GetTempPath());
        Assert.Equal(FrontendMode.Production, releaseTarget.ResolvedMode);
        Assert.Equal(new Uri("https://app.filer.local/index.html"), releaseTarget.EntryUri);
        Assert.True(releaseTarget.UseVirtualHostMapping);
    }

    [Fact]
    public void ParseOptions_RespectsEnvVarsAndCliOverrides()
    {
        var env = new Dictionary<string, string?>
        {
            ["FILER_UI_MODE"] = "prod",
            ["FILER_DEV_SERVER_URL"] = "http://127.0.0.1:4173",
        };

        var fromEnv = FrontendTargetResolver.ParseOptions([], key => env.GetValueOrDefault(key));
        Assert.Equal(FrontendMode.Production, fromEnv.Mode);
        Assert.Equal("http://127.0.0.1:4173", fromEnv.DevServerUrl);

        var overridden = FrontendTargetResolver.ParseOptions(
            ["--dev", "--dev-url=http://localhost:5173"],
            key => env.GetValueOrDefault(key));
        Assert.Equal(FrontendMode.Development, overridden.Mode);
        Assert.Equal("http://localhost:5173", overridden.DevServerUrl);
    }

    [Fact]
    public void Resolve_FindsPackagedDistDirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"filer-dist-test-{Guid.NewGuid():N}");
        var distDir = Path.Combine(tempRoot, "dist");
        Directory.CreateDirectory(distDir);
        File.WriteAllText(Path.Combine(distDir, "index.html"), "<!doctype html>");

        try
        {
            var options = new FrontendLaunchOptions(Mode: FrontendMode.Production);
            var target = FrontendTargetResolver.Resolve(options, isDebugBuild: true, baseDirectory: tempRoot);

            Assert.Equal(FrontendMode.Production, target.ResolvedMode);
            Assert.Equal(Path.GetFullPath(distDir), target.DistDirectory);
            Assert.True(target.UseVirtualHostMapping);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Resolve_FindsFrontendDistFromNestedBackendOutputDirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"filer-frontend-dist-test-{Guid.NewGuid():N}");
        var frontendDist = Path.Combine(tempRoot, "frontend", "dist");
        var nestedBin = Path.Combine(tempRoot, "backend", "src", "Filer.Desktop", "bin", "Release", "net10.0-windows");
        Directory.CreateDirectory(frontendDist);
        Directory.CreateDirectory(nestedBin);
        File.WriteAllText(Path.Combine(frontendDist, "index.html"), "<!doctype html>");

        try
        {
            var options = new FrontendLaunchOptions(Mode: FrontendMode.Production);
            var target = FrontendTargetResolver.Resolve(options, isDebugBuild: false, baseDirectory: nestedBin);

            Assert.Equal(FrontendMode.Production, target.ResolvedMode);
            Assert.Equal(Path.GetFullPath(frontendDist), target.DistDirectory);
            Assert.True(target.UseVirtualHostMapping);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
