using System;
using System.Drawing;
using System.IO;
using System.Linq;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Filer.Desktop;

internal sealed class NativeTray : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Icon? _ownedIcon;
    private readonly Forms.ContextMenuStrip _menu = new()
    {
        ShowImageMargin = false,
        ShowCheckMargin = true,
        Renderer = new Forms.ToolStripProfessionalRenderer { RoundedEdges = true },
    };
    private readonly Action<string, object?> _sendAction;
    private readonly Action _activate;
    private readonly Action _quit;
    private readonly Func<bool> _windowVisible;
    private readonly Func<bool> _canSend;
    private TrayMenuSnapshot? _snapshot;
    private TrayPreferencesDto _config = new();
    private string _tooltip = "Filer";
    private bool _menuOpen;

    public NativeTray(Action<string, object?> sendAction, Action activate, Action quit, Func<bool> windowVisible, Func<bool> canSend)
    {
        _sendAction = sendAction;
        _activate = activate;
        _quit = quit;
        _windowVisible = windowVisible;
        _canSend = canSend;
        _ownedIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        _icon = new Forms.NotifyIcon
        {
            Icon = _ownedIcon ?? SystemIcons.Application,
            Text = "Filer",
            ContextMenuStrip = _menu,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button != Forms.MouseButtons.Left) return;
            if (!Ready) { _activate(); return; }
            _sendAction("toggle_window", null);
        };
        _icon.BalloonTipClicked += (_, _) => _activate();
        _menu.Opening += (_, _) => RebuildMenu();
        _menu.Opened += (_, _) =>
        {
            _menuOpen = true;
            _icon.Text = string.Empty;
        };
        _menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            _icon.Text = _tooltip;
        };
        RebuildMenu();
    }

    public bool Ready => _snapshot is not null && _canSend();
    public bool Visible => _icon.Visible;
    public void Configure(TrayPreferencesDto preferences)
    {
        _config = preferences;
        _icon.Visible = preferences.ShowTrayIcon;
    }

    public void SyncMenu(TrayMenuSnapshot snapshot)
    {
        _snapshot = snapshot;
        var version = Trim(snapshot.AppVersion, 48);
        _tooltip = version.Length == 0 ? "Filer" : $"Filer · {version}";
        if (!_menuOpen) _icon.Text = _tooltip;
    }

    private void RebuildMenu()
    {
        while (_menu.Items.Count > 0)
        {
            var old = _menu.Items[0];
            _menu.Items.RemoveAt(0);
            old.Dispose();
        }

        void Add(string label, string action, object? payload = null, bool check = false)
        {
            var item = new Forms.ToolStripMenuItem(label) { Checked = check };
            item.Click += (_, _) => _sendAction(action, payload);
            _menu.Items.Add(item);
        }

        var snapshot = _snapshot;
        if (snapshot is null || !Ready)
        {
            _menu.Items.Add("显示 Filer", null, (_, _) => _activate());
            _menu.Items.Add("退出 Filer", null, (_, _) => _quit());
            ApplyMenuAppearance(_menu);
            return;
        }

        if (_windowVisible()) Add("隐藏到系统托盘", "hide_to_tray");
        else Add("显示 Filer", "show_window");
        Add("新建标签页", "new_tab");
        var locations = new Forms.ToolStripMenuItem("快速访问");
        foreach (var (label, type) in new[] { ("最近使用", "recents"), ("星标收藏", "favorites"), ("废纸篓", "trash") })
            locations.DropDownItems.Add(label, null, (_, _) => _sendAction("open_location", new { locationType = type }));
        _menu.Items.Add(locations);

        var volumes = new Forms.ToolStripMenuItem("挂载与存储卷");
        volumes.DropDownItems.Add("挂载 NFS", null, (_, _) => _sendAction("open_mount_nfs", null));
        volumes.DropDownItems.Add("连接云盘", null, (_, _) => _sendAction("open_mount_cloud", null));
        foreach (var volume in (snapshot.MountedRemoteVolumes ?? []).Where(v => v is { Id.Length: > 0 and <= 256 }).Take(24))
        {
            var label = Trim(volume.Name, 80).Replace("&", "&&");
            var action = volume.Mounted ? "open_volume" : "reconnect_volume";
            if (label.Length > 0)
                volumes.DropDownItems.Add(label, null, (_, _) => _sendAction(action, new { volumeId = volume.Id, category = volume.Category }));
        }
        _menu.Items.Add(volumes);

        var count = Math.Clamp(snapshot.ActiveTransferCount, 0, 999);
        Add(count > 0 ? $"传输队列 ({count})" : "传输队列", "open_transfers");
        _menu.Items.Add(new Forms.ToolStripSeparator());
        Add("开机自动启动", "toggle_launch_at_startup", check: _config.LaunchAtStartup);
        var closeMenu = new Forms.ToolStripMenuItem("关闭窗口时");
        foreach (var (label, action) in new[] { ("每次询问", "ask"), ("隐藏到托盘", "minimize_to_tray"), ("退出 Filer", "exit") })
        {
            var item = new Forms.ToolStripMenuItem(label) { Checked = _config.CloseAction == action };
            item.Click += (_, _) => _sendAction("set_close_action", new { closeAction = action });
            closeMenu.DropDownItems.Add(item);
        }
        _menu.Items.Add(closeMenu);
        Add(string.IsNullOrEmpty(snapshot.UpdateAvailableVersion) ? "检查更新" : "有可用更新", "check_updates");
        Add("托盘与偏好设置", "open_tray_settings");
        Add("提交反馈", "open_feedback");
        _menu.Items.Add(new Forms.ToolStripSeparator());
        Add("退出 Filer", "quit");
        ApplyMenuAppearance(_menu);
    }

    private static void ApplyMenuAppearance(Forms.ToolStrip menu)
    {
        foreach (Forms.ToolStripItem item in menu.Items)
        {
            if (item is not Forms.ToolStripMenuItem entry) continue;
            entry.Padding = new Forms.Padding(8, 3, 8, 3);
            if (!entry.HasDropDownItems) continue;
            if (entry.DropDown is Forms.ToolStripDropDownMenu submenu)
            {
                submenu.ShowImageMargin = false;
                submenu.ShowCheckMargin = true;
            }
            entry.DropDown.Renderer = menu.Renderer;
            ApplyMenuAppearance(entry.DropDown);
        }
    }

    public bool ShowBalloon(TrayBalloonRequest request)
    {
        if (!Visible || !_config.ShowTrayBalloonNotifications) return false;
        var text = Trim(request.Message, 240);
        if (text.Length == 0) return false;
        _icon.ShowBalloonTip(5000, Trim(request.Title, 60), text,
            request.Tone == "warning" ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
        return true;
    }

    internal static bool SetAutoStart(bool enabled)
    {
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string name = "Filer";
        using var run = Registry.CurrentUser.CreateSubKey(key);
        if (enabled)
        {
            var executable = Filer.Host.Updates.DefaultUpdateEnvironment.GetBootstrapExecutable(AppContext.BaseDirectory);
            if (!File.Exists(executable))
                throw new FileNotFoundException("Filer 启动程序不在安装目录中。");
            run.SetValue(name, $"\"{executable}\" --startup", RegistryValueKind.String);
        }
        else
        {
            run.DeleteValue(name, throwOnMissingValue: false);
        }
        return run.GetValue(name) is string;
    }

    private static string Trim(string? value, int limit)
    {
        var text = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Replace("\0", "").Trim();
        return text.Length > limit ? text[..limit] : text;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _menu.Dispose();
        _icon.Dispose();
        _ownedIcon?.Dispose();
    }
}
