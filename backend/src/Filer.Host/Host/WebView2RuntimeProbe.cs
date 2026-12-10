namespace Filer.Host.Host;

public sealed record WebView2RuntimeStatus(
    bool IsAvailable,
    string? InstalledVersion,
    string? ErrorMessage = null);

public static class WebView2RuntimeProbe
{
    public const string OfficialDownloadPageUrl =
        "https://developer.microsoft.com/microsoft-edge/webview2/";

    public const string EvergreenBootstrapperUrl =
        "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    /// <summary>
    /// Evaluates WebView2 Runtime availability using the supplied version-resolver delegate
    /// (typically <c>CoreWebView2Environment.GetAvailableBrowserVersionString</c> on Windows).
    /// </summary>
    public static WebView2RuntimeStatus Check(Func<string?> getAvailableBrowserVersion)
    {
        ArgumentNullException.ThrowIfNull(getAvailableBrowserVersion);

        try
        {
            var version = getAvailableBrowserVersion();
            if (string.IsNullOrWhiteSpace(version))
            {
                return new WebView2RuntimeStatus(
                    IsAvailable: false,
                    InstalledVersion: null,
                    ErrorMessage: "WebView2 Runtime version string was empty.");
            }

            return new WebView2RuntimeStatus(
                IsAvailable: true,
                InstalledVersion: version.Trim(),
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            return new WebView2RuntimeStatus(
                IsAvailable: false,
                InstalledVersion: null,
                ErrorMessage: ex.Message);
        }
    }

    public static string BuildMissingRuntimeTitle() =>
        "缺少 Microsoft Edge WebView2 运行时";

    public static string BuildMissingRuntimeMessage(string? detail = null)
    {
        var lines = new List<string>
        {
            "Filer 需要 Microsoft Edge WebView2 Runtime 才能渲染桌面界面，当前系统未检测到可用的 WebView2 运行时。",
            string.Empty,
            "请前往 Microsoft 官方页面下载并安装 Evergreen WebView2 Runtime（安装完成后重新启动 Filer）：",
            OfficialDownloadPageUrl,
        };

        if (!string.IsNullOrWhiteSpace(detail))
        {
            lines.Add(string.Empty);
            lines.Add($"检测详情：{detail.Trim()}");
        }

        lines.Add(string.Empty);
        lines.Add("是否立即在浏览器中打开官方下载页面？");

        return string.Join(Environment.NewLine, lines);
    }
}
