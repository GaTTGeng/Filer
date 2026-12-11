namespace Filer.Host.Storage.Cloud;

/// <summary>
/// Host abstraction that opens an embedded browser (WebView2 in Filer.Desktop) so the user
/// can sign in to a cloud drive and automatically capture session credentials.
/// </summary>
public interface IWebLoginBroker
{
    bool IsSupported { get; }

    Task<WebLoginCaptureOutput> CaptureAsync(
        CloudWebLoginRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default headless implementation used when running without the WPF desktop shell.
/// </summary>
public sealed class NoOpWebLoginBroker : IWebLoginBroker
{
    public static NoOpWebLoginBroker Instance { get; } = new();

    public bool IsSupported => false;

    public Task<WebLoginCaptureOutput> CaptureAsync(
        CloudWebLoginRequest request,
        CancellationToken cancellationToken = default)
    {
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "当前运行环境不支持应用内网页登录，请在桌面客户端中打开或展开高级设置手动输入凭据。");
    }
}

/// <summary>
/// Built-in cloud drive presets for WebDAV login and mounting.
/// Presets without an official public WebDAV endpoint require the user to supply their own
/// WebDAV service URL before launching login and mounting.
/// </summary>
public static class WebDavPresetCatalog
{
    public static IReadOnlyList<WebDavPresetDto> All { get; } =
    [
        new()
        {
            Id = "jianguoyun",
            Name = "坚果云",
            Badge = "官方直连",
            Description = "登录坚果云账号后直接连接云盘",
            DefaultDisplayName = "坚果云",
            DefaultEndpoint = "https://dav.jianguoyun.com/dav",
            EndpointPlaceholder = "https://dav.jianguoyun.com/dav",
            RequiresEndpointConfiguration = false,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = "https://www.jianguoyun.com/d/login",
            SupportsWebLogin = true,
            PreferredAuthMode = "web_login",
            CaptureCookieNames = ["session", "nutstore_session"],
            CaptureTokenKeys = ["token", "access_token"],
        },
        new()
        {
            Id = "baidu",
            Name = "百度网盘",
            Badge = "需配置服务地址",
            Description = "填写已部署的 WebDAV 服务地址后，登录账号并连接",
            DefaultDisplayName = "百度网盘",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = "例如 https://dav.example.com/dav/baidu",
            RequiresEndpointConfiguration = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = "https://pan.baidu.com/",
            SupportsWebLogin = true,
            PreferredAuthMode = "web_login",
            CaptureCookieNames = ["BDUSS", "STOKEN", "PTOKEN", "token", "session"],
            CaptureTokenKeys = ["token", "access_token", "auth_token"],
        },
        new()
        {
            Id = "aliyun",
            Name = "阿里云盘",
            Badge = "需配置服务地址",
            Description = "填写已部署的 WebDAV 服务地址后，登录账号并连接",
            DefaultDisplayName = "阿里云盘",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = "例如 https://dav.example.com/dav/aliyun",
            RequiresEndpointConfiguration = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = "https://www.alipan.com/sign/in",
            SupportsWebLogin = true,
            PreferredAuthMode = "web_login",
            CaptureCookieNames = ["token", "session", "ctoken"],
            CaptureTokenKeys = ["token", "access_token", "refresh_token"],
        },
        new()
        {
            Id = "onedrive",
            Name = "OneDrive",
            Badge = "需配置服务地址",
            Description = "填写已部署的 WebDAV 服务地址后，登录账号并连接",
            DefaultDisplayName = "OneDrive",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = "例如 https://dav.example.com/dav/onedrive",
            RequiresEndpointConfiguration = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = "https://onedrive.live.com/",
            SupportsWebLogin = true,
            PreferredAuthMode = "web_login",
            CaptureCookieNames = ["FedAuth", "rtFa", "MSPAuth", "token"],
            CaptureTokenKeys = ["token", "access_token"],
        },
        new()
        {
            Id = "nextcloud",
            Name = "Nextcloud",
            Badge = "私有云",
            Description = "填写 Nextcloud WebDAV 地址后，登录账号并连接",
            DefaultDisplayName = "Nextcloud",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = "https://cloud.example.com/remote.php/dav/files/username",
            RequiresEndpointConfiguration = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = "https://cloud.example.com/login",
            SupportsWebLogin = true,
            PreferredAuthMode = "web_login",
            CaptureCookieNames = ["oc_sessionPassphrase", "nc_token", "nc_username", "oc_username"],
            CaptureTokenKeys = ["token", "access_token"],
        },
        new()
        {
            Id = "webdav",
            Name = "WebDAV",
            Badge = "自定义",
            Description = "连接任意 WebDAV 网盘或 NAS",
            DefaultDisplayName = "WebDAV 云盘",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = "https://dav.example.com/dav",
            RequiresEndpointConfiguration = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = string.Empty,
            SupportsWebLogin = true,
            PreferredAuthMode = "web_login",
            CaptureCookieNames = [],
            CaptureTokenKeys = ["token", "access_token", "auth_token", "jwt"],
        },
    ];

    public static WebDavPresetDto? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return All.FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
