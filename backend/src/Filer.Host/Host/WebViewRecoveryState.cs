namespace Filer.Host.Host;

public sealed record WebViewFailurePage(string Title, string Detail, bool AllowRetry);

/// <summary>Recovery for one WebView, including callbacks queued before the browser exited.</summary>
public sealed class WebViewRecoveryState
{
    public bool BrowserExited { get; private set; }

    // Use the SDK event names so the host does not need a Windows-only WebView2 dependency.
    public WebViewFailurePage? OnProcessFailed(string kind, string reason)
    {
        if (BrowserExited) return null;
        switch (kind)
        {
            case "BrowserProcessExited":
                // The control is closed. Only a new WebView can navigate again.
                BrowserExited = true;
                return new("界面浏览器进程意外退出",
                    $"WebView2 浏览器进程已退出（原因：{reason}）。可以打开反馈，或关闭 Filer 后重新启动。",
                    AllowRetry: false);
            case "RenderProcessExited":
                return new("界面渲染进程意外中断",
                    $"WebView2 渲染进程已异常退出（原因：{reason}）。可以尝试重新加载界面，也可以打开反馈。",
                    AllowRetry: true);
            case "RenderProcessUnresponsive":
                return new("界面渲染进程无响应",
                    $"WebView2 渲染进程暂时无响应（原因：{reason}）。可以尝试重新加载界面，也可以打开反馈。",
                    AllowRetry: true);
            default:
                return null;
        }
    }
}
