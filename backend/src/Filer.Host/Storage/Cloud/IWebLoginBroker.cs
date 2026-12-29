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
/// Managed presets sign in through the provider and use the local gateway for file operations.
/// </summary>
public static class WebDavPresetCatalog
{
    // Older clients can still resolve Jianguoyun without adding a seventh picker entry.
    private static readonly WebDavPresetDto Jianguoyun = new()
    {
        Id = "jianguoyun",
        Name = "坚果云",
        Badge = "官方直连",
        Description = "登录坚果云账号后直接连接云盘",
        DefaultDisplayName = "坚果云",
        DefaultEndpoint = "https://dav.jianguoyun.com/dav",
        EndpointPlaceholder = "https://dav.jianguoyun.com/dav",
        RequiresEndpointConfiguration = false,
        UsesBuiltInGateway = false,
        DefaultRoot = StoragePath.Root,
        DefaultLoginUrl = "https://www.jianguoyun.com/d/login",
        SupportsWebLogin = true,
        PreferredAuthMode = "web_login",
        CaptureCookieNames = ["session", "nutstore_session"],
        CaptureTokenKeys = ["token", "access_token"],
    };

    private static readonly WebDavPresetDto GenericWebDav = new()
        {
            Id = "webdav",
            Name = "WebDAV",
            Badge = "自定义",
            Description = "连接任意 WebDAV 网盘或 NAS",
            DefaultDisplayName = "WebDAV 云盘",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = "https://dav.example.com/dav",
            RequiresEndpointConfiguration = true,
            UsesBuiltInGateway = false,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = string.Empty,
            SupportsWebLogin = true,
            PreferredAuthMode = "web_login",
            CaptureCookieNames = [],
            CaptureTokenKeys = ["token", "access_token", "auth_token", "jwt"],
        };

    public static IReadOnlyList<WebDavPresetDto> All { get; } =
    [
        new()
        {
            Id = GoogleDriveAuthorization.PresetId,
            UnavailableReason = GoogleDriveAuthorization.Unavailable,
            Name = "Google Drive",
            Badge = "内置网关",
            Description = "在系统浏览器中授权访问所有云端硬盘文件。内置 OpenList 网关会在本机保存授权并自动续期。",
            DefaultDisplayName = "Google Drive",
            EndpointPlaceholder = string.Empty,
            UsesBuiltInGateway = true,
            PreferredAuthMode = "builtin_gateway",
        },
        new()
        {
            Id = "baidu",
            Name = "百度网盘",
            Badge = "账号登录",
            Description = "登录百度网盘账号后自动挂载",
            DefaultDisplayName = "百度网盘",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = string.Empty,
            RequiresEndpointConfiguration = false,
            UsesBuiltInGateway = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = string.Empty,
            SupportsWebLogin = true,
            PreferredAuthMode = "builtin_gateway",
            CaptureCookieNames = [],
            CaptureTokenKeys = [],
        },
        new()
        {
            Id = "aliyun",
            Name = "阿里云盘",
            Badge = "账号登录",
            Description = "登录阿里云盘账号后自动挂载",
            DefaultDisplayName = "阿里云盘",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = string.Empty,
            RequiresEndpointConfiguration = false,
            UsesBuiltInGateway = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = string.Empty,
            SupportsWebLogin = true,
            PreferredAuthMode = "builtin_gateway",
            CaptureCookieNames = [],
            CaptureTokenKeys = [],
        },
        new()
        {
            Id = "onedrive",
            Name = "OneDrive",
            Badge = "账号登录",
            Description = "登录OneDrive账号后自动挂载",
            DefaultDisplayName = "OneDrive",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = string.Empty,
            RequiresEndpointConfiguration = false,
            UsesBuiltInGateway = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = string.Empty,
            SupportsWebLogin = true,
            PreferredAuthMode = "builtin_gateway",
            CaptureCookieNames = [],
            CaptureTokenKeys = [],
        },
        new()
        {
            Id = "nextcloud",
            Name = "移动云盘",
            Badge = "暂不可用",
            Description = "通过内置网关连接移动云盘",
            UnavailableReason = "当前内置网关无法使用移动云盘的网页登录结果，暂不支持新建挂载。已有挂载不受此限制。",
            DefaultDisplayName = "移动云盘",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = string.Empty,
            RequiresEndpointConfiguration = false,
            UsesBuiltInGateway = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = string.Empty,
            SupportsWebLogin = false,
            PreferredAuthMode = "builtin_gateway",
            CaptureCookieNames = [],
            CaptureTokenKeys = [],
        },
        new()
        {
            Id = "quark",
            Name = "夸克网盘",
            Badge = "账号登录",
            Description = "登录夸克网盘账号后自动挂载",
            DefaultDisplayName = "夸克网盘",
            DefaultEndpoint = string.Empty,
            EndpointPlaceholder = string.Empty,
            RequiresEndpointConfiguration = false,
            UsesBuiltInGateway = true,
            DefaultRoot = StoragePath.Root,
            DefaultLoginUrl = string.Empty,
            SupportsWebLogin = true,
            PreferredAuthMode = "builtin_gateway",
            CaptureCookieNames = [],
            CaptureTokenKeys = [],
        },
        GenericWebDav,
    ];

    public static WebDavPresetDto? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var key = id.Trim();
        return string.Equals(key, Jianguoyun.Id, StringComparison.OrdinalIgnoreCase)
            ? Jianguoyun
            : string.Equals(key, GenericWebDav.Id, StringComparison.OrdinalIgnoreCase)
                ? GenericWebDav
                : All.FirstOrDefault(p => string.Equals(p.Id, key, StringComparison.OrdinalIgnoreCase));
    }
}
