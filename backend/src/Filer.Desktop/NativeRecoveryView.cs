using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Filer.Desktop;

/// <summary>A WPF error page that remains usable when the WebView cannot render.</summary>
internal sealed class NativeRecoveryView : Grid
{
    private const int ScreenshotLimit = 900 * 1024;
    private readonly Window _owner;
    private readonly string _error;
    private readonly Border _card;
    private readonly Func<string, CancellationToken, Task<string>> _submitFeedback;

    internal NativeRecoveryView(Window owner, string title, string detail, Action? retry,
        Func<string, CancellationToken, Task<string>> submitFeedback)
    {
        _owner = owner;
        _error = title + "：" + detail;
        _submitFeedback = submitFeedback;
        Background = SystemColors.WindowBrush;
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(Paragraph(detail));
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        if (retry is not null)
        {
            var reload = ActionButton("重新加载界面");
            reload.Click += (_, _) =>
            {
                try { retry(); }
                catch (InvalidOperationException) { reload.IsEnabled = false; }
                catch (System.Runtime.InteropServices.COMException) { reload.IsEnabled = false; }
            };
            actions.Children.Add(reload);
        }
        var feedback = ActionButton("打开反馈");
        feedback.Click += (_, _) => OpenFeedback();
        actions.Children.Add(feedback);
        var close = ActionButton("关闭 Filer");
        close.Click += (_, _) => owner.Close();
        actions.Children.Add(close);
        stack.Children.Add(actions);

        _card = new Border
        {
            Child = stack, Background = SystemColors.WindowBrush,
            BorderBrush = SystemColors.ActiveBorderBrush, BorderThickness = new Thickness(1),
            Padding = new Thickness(24), MaxWidth = 560, Margin = new Thickness(20),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        };
        Children.Add(_card);
    }

    private void OpenFeedback()
    {
        // Capture only the host-owned error card, never the desktop, another
        // application's window, normal file listing, or the feedback form.
        var (preview, png) = TryCaptureErrorCard();
        var form = new StackPanel { Margin = new Thickness(20) };
        form.Children.Add(Paragraph("提交会附版本及安装环境、近 30 分钟最多 64 条操作摘要（含此前运行的最近一次启动或渲染故障等；记录阶段、耗时、网络路由类别和状态码）及近 3 天告警计数。不上传日志原文、账号或路径。截图仅含此错误页，可检查或移除。"));
        var description = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = 2000,
            MinHeight = 88, MaxHeight = 138, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        System.Windows.Automation.AutomationProperties.SetName(description, "反馈正文");
        form.Children.Add(description);
        form.Children.Add(Paragraph(_error));

        var review = new CheckBox { Content = "我已检查截图，确认可以发送", Margin = new Thickness(0, 8, 0, 0) };
        var image = new Image { Source = preview, MaxHeight = 160, Stretch = Stretch.Uniform, Margin = new Thickness(0, 8, 0, 0) };
        var remove = ActionButton("移除截图");
        if (png is not null)
        {
            form.Children.Add(image);
            form.Children.Add(remove);
            form.Children.Add(review);
        }

        var status = Paragraph("");
        form.Children.Add(status);
        var submit = ActionButton("提交反馈");
        var cancel = ActionButton("关闭");
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(submit);
        actions.Children.Add(cancel);
        form.Children.Add(actions);

        var dialog = new Window
        {
            Owner = _owner, Title = "Filer 反馈", Width = 530, MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 60),
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        using var closed = new CancellationTokenSource();
        dialog.Closed += (_, _) => closed.Cancel();
        bool sending = false, sent = false;
        void Refresh() => submit.IsEnabled = !sending && !sent && !string.IsNullOrWhiteSpace(description.Text)
            && (png is null || review.IsChecked == true);
        description.TextChanged += (_, _) => Refresh();
        review.Checked += (_, _) => Refresh();
        review.Unchecked += (_, _) => Refresh();
        remove.Click += (_, _) =>
        {
            png = null;
            image.Source = null;
            image.Visibility = remove.Visibility = review.Visibility = Visibility.Collapsed;
            Refresh();
        };
        cancel.Click += (_, _) => dialog.Close();
        submit.Click += async (_, _) =>
        {
            if (!submit.IsEnabled) return;
            sending = true;
            Refresh();
            remove.IsEnabled = review.IsEnabled = description.IsEnabled = false;
            status.Text = "正在提交反馈…";
            try
            {
                var request = JsonSerializer.Serialize(new
                {
                    id = 1,
                    method = "diagnostics.submitFeedback",
                    @params = new
                    {
                        category = "bug",
                        body = description.Text.Trim(),
                        errorMessage = _error.Length <= 500 ? _error : _error[..500],
                        includeEnvironment = true,
                        includeExceptionContext = true,
                        includeLogs = true,
                        attachments = png is null ? [] : new[] { new { type = "image/png", data = png } },
                    },
                });
                var json = await _submitFeedback(request, closed.Token);
                if (closed.IsCancellationRequested) return;
                using var response = JsonDocument.Parse(json);
                if (response.RootElement.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("id", out var id) && id.TryGetGuid(out var receipt))
                {
                    sent = true;
                    status.Text = $"反馈已收到，回执：{receipt}";
                }
                else
                {
                    status.Text = "未确认反馈送达，内容已保留，请重试。";
                }
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!closed.IsCancellationRequested)
                    status.Text = "未确认反馈送达，内容已保留，请重试。";
            }
            finally
            {
                sending = false;
                if (!closed.IsCancellationRequested)
                {
                    remove.IsEnabled = review.IsEnabled = description.IsEnabled = !sent;
                    Refresh();
                }
            }
        };
        Refresh();
        dialog.ShowDialog();
    }

    private (BitmapSource? Preview, byte[]? Png) TryCaptureErrorCard()
    {
        try
        {
            var width = _card.ActualWidth;
            var height = _card.ActualHeight;
            if (width <= 0 || height <= 0) return (null, null);
            var scale = Math.Min(1, Math.Min(1200 / width, 800 / height));
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
                context.DrawRectangle(new VisualBrush(_card), null, new Rect(0, 0, width * scale, height * scale));
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
                96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.Length <= ScreenshotLimit ? (bitmap, stream.ToArray()) : (null, null);
        }
        catch (Exception)
        {
            // Failure to capture must not prevent sending a text-only report.
            return (null, null);
        }
    }

    private static Button ActionButton(string content) =>
        new() { Content = content, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 8, 8, 0) };

    private static TextBlock Paragraph(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10) };
}
