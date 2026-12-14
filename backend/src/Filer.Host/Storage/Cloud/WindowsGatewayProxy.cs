using System.Net;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Filer.Host.Storage.Cloud;

/// <summary>
/// OpenList is a Go child process: it reads proxy environment variables, not the
/// desktop user's Windows proxy settings. Import only static settings we can
/// represent without dropping a bypass rule or changing an explicit override.
/// </summary>
internal static class WindowsGatewayProxy
{
    [SupportedOSPlatform("windows")]
    internal static void Apply(IDictionary<string, string?> environment)
    {
        try
        {
            using var options = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (options?.GetValue("ProxyEnable") is not 1 ||
                options.GetValue("AutoDetect") is 1 ||
                options.GetValue("AutoConfigURL") is string { Length: > 0 })
                return;

            ApplyStaticSettings(environment, options.GetValue("ProxyServer") as string,
                options.GetValue("ProxyOverride") as string);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Missing or restricted Windows settings must not stop the gateway.
        }
    }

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
        foreach (var entry in environment.Where(pair => pair.Key.Equals("NO_PROXY", StringComparison.OrdinalIgnoreCase)))
        {
            if (entry.Value is not null)
                bypass.UnionWith(entry.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        foreach (var rule in (overrideList ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryTranslateBypass(rule, out var translated)) return false;
            bypass.Add(translated);
        }

        // Only outbound HTTPS is imported. Keep HTTP and Windows itself unchanged.
        environment["HTTPS_PROXY"] = proxy.GetLeftPart(UriPartial.Authority);
        environment["NO_PROXY"] = string.Join(",", bypass);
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
