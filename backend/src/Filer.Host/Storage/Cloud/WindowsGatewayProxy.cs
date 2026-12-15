using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Filer.Host.Storage.Cloud;

/// <summary>
/// OpenList is a Go child process: it reads proxy environment variables, not the
/// desktop user's Windows proxy settings. Import only static settings we can
/// represent without dropping a bypass rule or changing an explicit override.
/// </summary>
internal static class WindowsGatewayProxy
{
    internal static void ConfigureGoogleRouting(IDictionary<string, string?> environment)
    {
        // Mark this before importing fallback variables for other providers.
        // The patched bundled OpenList honors this only for Google HTTPS hosts.
        var explicitHttps = environment.Any(entry =>
            (entry.Key.Equals("HTTPS_PROXY", StringComparison.OrdinalIgnoreCase) ||
             entry.Key.Equals("ALL_PROXY", StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(entry.Value));
        environment["FILER_GOOGLE_WINDOWS_PROXY"] = explicitHttps ? "0" : "1";
    }

    [SupportedOSPlatform("windows")]
    internal static void ApplyForOpenList(IDictionary<string, string?> environment)
    {
        ConfigureGoogleRouting(environment);
        Apply(environment);
    }

    [SupportedOSPlatform("windows")]
    internal static void Apply(IDictionary<string, string?> environment)
    {
        WinHttpProxyConfig config = default;
        try
        {
            if (!WinHttpGetIEProxyConfigForCurrentUser(ref config))
                return;

            ApplyWindowsSettings(environment, config.AutoDetect != 0,
                Marshal.PtrToStringUni(config.AutoConfigUrl), Marshal.PtrToStringUni(config.Proxy),
                Marshal.PtrToStringUni(config.ProxyBypass));
        }
        finally
        {
            if (config.AutoConfigUrl != IntPtr.Zero) GlobalFree(config.AutoConfigUrl);
            if (config.Proxy != IntPtr.Zero) GlobalFree(config.Proxy);
            if (config.ProxyBypass != IntPtr.Zero) GlobalFree(config.ProxyBypass);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinHttpProxyConfig
    {
        public int AutoDetect;
        public IntPtr AutoConfigUrl;
        public IntPtr Proxy;
        public IntPtr ProxyBypass;
    }

    [DllImport("winhttp.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinHttpGetIEProxyConfigForCurrentUser(ref WinHttpProxyConfig config);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GlobalFree(IntPtr memory);

    internal static bool ApplyWindowsSettings(
        IDictionary<string, string?> environment, bool autoDetect, string? autoConfigUrl,
        string? server, string? overrideList)
        => !autoDetect && string.IsNullOrEmpty(autoConfigUrl) &&
            ApplyStaticSettings(environment, server, overrideList);

    internal static bool ApplyStaticSettings(
        IDictionary<string, string?> environment, string? server, string? overrideList)
    {
        if (environment.Any(entry =>
                !string.IsNullOrWhiteSpace(entry.Value) &&
                (entry.Key.Equals("HTTPS_PROXY", StringComparison.OrdinalIgnoreCase) ||
                 entry.Key.Equals("ALL_PROXY", StringComparison.OrdinalIgnoreCase))) ||
            string.IsNullOrWhiteSpace(server))
            return false;

        var parts = server.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var https = parts.Length == 1 && !parts[0].Contains('=') ? parts[0] :
            parts.FirstOrDefault(part => part.StartsWith("https=", StringComparison.OrdinalIgnoreCase))?[6..];
        if (string.IsNullOrWhiteSpace(https)) return false;
        if (!https.Contains("://", StringComparison.Ordinal)) https = "http://" + https;
        if (!Uri.TryCreate(https, UriKind.Absolute, out var proxy) ||
            proxy.Scheme is not ("http" or "https") || proxy.UserInfo.Length != 0 ||
            proxy.AbsolutePath != "/" || proxy.Query.Length != 0 || proxy.Fragment.Length != 0)
            return false;

        var bypass = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost", "127.0.0.1", "::1",
        };
        foreach (var rule in (overrideList ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryTranslateBypass(rule, out var translated)) return false;
            bypass.Add(translated);
        }

        var existing = environment.Where(pair => pair.Key.Equals("NO_PROXY", StringComparison.OrdinalIgnoreCase))
            .Select(pair => (pair.Value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToArray();
        if (environment.Any(entry => entry.Key.Equals("HTTP_PROXY", StringComparison.OrdinalIgnoreCase) &&
                                     !string.IsNullOrWhiteSpace(entry.Value)))
        {
            // Go shares NO_PROXY between HTTP and HTTPS. Do not rewrite it when
            // HTTP is explicitly configured, and only import if no new rules are needed.
            if (existing.Length != 1 ||
                !bypass.IsSubsetOf(new HashSet<string>(existing[0], StringComparer.OrdinalIgnoreCase)))
                return false;
        }
        else
        {
            foreach (var rules in existing) bypass.UnionWith(rules);
            environment["NO_PROXY"] = string.Join(",", bypass);
        }

        environment["HTTPS_PROXY"] = proxy.GetLeftPart(UriPartial.Authority);
        return true;
    }

    private static bool TryTranslateBypass(string value, out string result)
    {
        result = value;
        if (value is "*" || value.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(value.Trim('[', ']'), out _))
            return true;
        if (value.StartsWith("*.", StringComparison.Ordinal) && Uri.CheckHostName(value[2..]) == UriHostNameType.Dns)
        {
            result = value[1..]; // Go's leading-dot rule matches subdomains only.
            return true;
        }
        if (value.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefix = value[..^2].Split('.');
            if (prefix.Length is >= 1 and <= 3 &&
                prefix.All(part => byte.TryParse(part, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out _) &&
                    (part.Length == 1 || part[0] != '0')))
            {
                result = $"{string.Join('.', prefix.Concat(Enumerable.Repeat("0", 4 - prefix.Length)))}/{prefix.Length * 8}";
                return true;
            }
        }

        // PAC, <local>, exact DNS-name patterns and richer wildcard rules cannot
        // be represented exactly with Go's NO_PROXY. Leave the process alone.
        return false;
    }
}
