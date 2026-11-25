namespace Filer.Host.Host;

public enum FrontendMode
{
    Auto,
    Development,
    Production,
}

public sealed record FrontendLaunchOptions(
    FrontendMode Mode = FrontendMode.Auto,
    string DevServerUrl = "http://localhost:3000",
    string? DistDirectory = null,
    string VirtualHostName = "app.filer.local");

public sealed record FrontendTarget(
    FrontendMode ResolvedMode,
    Uri EntryUri,
    string? DistDirectory,
    string VirtualHostName,
    bool UseVirtualHostMapping);

public static class FrontendTargetResolver
{
    public const string DefaultDevServerUrl = "http://localhost:3000";
    public const string DefaultVirtualHostName = "app.filer.local";

    public static FrontendLaunchOptions ParseOptions(
        string[]? args = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;

        var mode = FrontendMode.Auto;
        var devUrl = DefaultDevServerUrl;
        string? distDir = null;

        var envMode = getEnvironmentVariable("FILER_UI_MODE");
        if (string.Equals(envMode, "dev", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(envMode, "development", StringComparison.OrdinalIgnoreCase))
        {
            mode = FrontendMode.Development;
        }
        else if (string.Equals(envMode, "prod", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(envMode, "production", StringComparison.OrdinalIgnoreCase))
        {
            mode = FrontendMode.Production;
        }

        var envDevUrl = getEnvironmentVariable("FILER_DEV_SERVER_URL");
        if (!string.IsNullOrWhiteSpace(envDevUrl))
        {
            devUrl = envDevUrl.Trim();
        }

        var envDistDir = getEnvironmentVariable("FILER_DIST_DIR");
        if (!string.IsNullOrWhiteSpace(envDistDir))
        {
            distDir = envDistDir.Trim();
        }

        if (args is not null)
        {
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (string.Equals(arg, "--dev", StringComparison.OrdinalIgnoreCase))
                {
                    mode = FrontendMode.Development;
                }
                else if (string.Equals(arg, "--prod", StringComparison.OrdinalIgnoreCase))
                {
                    mode = FrontendMode.Production;
                }
                else if (arg.StartsWith("--dev-url=", StringComparison.OrdinalIgnoreCase))
                {
                    devUrl = arg["--dev-url=".Length..].Trim();
                }
                else if (string.Equals(arg, "--dev-url", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    devUrl = args[++i].Trim();
                }
                else if (arg.StartsWith("--dist-dir=", StringComparison.OrdinalIgnoreCase))
                {
                    distDir = arg["--dist-dir=".Length..].Trim();
                }
                else if (string.Equals(arg, "--dist-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    distDir = args[++i].Trim();
                }
            }
        }

        return new FrontendLaunchOptions(
            Mode: mode,
            DevServerUrl: devUrl,
            DistDirectory: distDir,
            VirtualHostName: DefaultVirtualHostName);
    }

    public static FrontendTarget Resolve(
        FrontendLaunchOptions options,
        bool isDebugBuild,
        string? baseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        baseDirectory ??= AppContext.BaseDirectory;

        var resolvedMode = options.Mode switch
        {
            FrontendMode.Development => FrontendMode.Development,
            FrontendMode.Production => FrontendMode.Production,
            _ => isDebugBuild ? FrontendMode.Development : FrontendMode.Production,
        };

        if (resolvedMode == FrontendMode.Development)
        {
            var devUri = new Uri(options.DevServerUrl, UriKind.Absolute);
            return new FrontendTarget(
                ResolvedMode: FrontendMode.Development,
                EntryUri: devUri,
                DistDirectory: null,
                VirtualHostName: options.VirtualHostName,
                UseVirtualHostMapping: false);
        }

        var resolvedDistDir = FindDistDirectory(options.DistDirectory, baseDirectory);
        var prodUri = new Uri($"https://{options.VirtualHostName}/index.html", UriKind.Absolute);

        return new FrontendTarget(
            ResolvedMode: FrontendMode.Production,
            EntryUri: prodUri,
            DistDirectory: resolvedDistDir,
            VirtualHostName: options.VirtualHostName,
            UseVirtualHostMapping: true);
    }

    public static string? FindDistDirectory(string? explicitDistDirectory, string baseDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDistDirectory))
        {
            var fullExplicit = Path.GetFullPath(explicitDistDirectory);
            if (File.Exists(Path.Combine(fullExplicit, "index.html")))
            {
                return fullExplicit;
            }
        }

        var directCandidates = new[]
        {
            Path.Combine(baseDirectory, "dist"),
            Path.Combine(baseDirectory, "wwwroot"),
        };

        foreach (var candidate in directCandidates)
        {
            if (File.Exists(Path.Combine(candidate, "index.html")))
            {
                return Path.GetFullPath(candidate);
            }
        }

        var current = new DirectoryInfo(baseDirectory);
        for (var depth = 0; depth < 8 && current is not null; depth++)
        {
            var frontendDist = Path.Combine(current.FullName, "frontend", "dist");
            if (File.Exists(Path.Combine(frontendDist, "index.html")))
            {
                return Path.GetFullPath(frontendDist);
            }

            var repoDist = Path.Combine(current.FullName, "dist");
            if (File.Exists(Path.Combine(repoDist, "index.html")))
            {
                return Path.GetFullPath(repoDist);
            }

            current = current.Parent;
        }

        return null;
    }
}
