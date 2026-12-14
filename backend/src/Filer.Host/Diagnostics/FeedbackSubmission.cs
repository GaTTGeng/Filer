using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Filer.Host.Bridge;
using Filer.Host.Updates;

namespace Filer.Host.Diagnostics;

internal static class FeedbackSubmission
{
    internal const string DefaultUrl = "https://" + AppUpdateService.DefaultDomesticMirrorHost + ":8443/filer/feedback";
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ServerCertificateCustomValidationCallback = (request, cert, _, errors) =>
            AppUpdateService.ValidateServerCertificate(request.RequestUri?.Host, cert, errors),
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 4096,
    };

    private sealed record Attachment(string Type, byte[] Data);
    private sealed record Form(string Category, string Body, string? Contact, Attachment[] Attachments, bool IncludeLogs);
    private sealed record Receipt(Guid Id);
    private const int MiB = 1024 * 1024;

    internal static void Register(BridgeDispatcher dispatcher, HttpClient? client = null, string? url = null)
    {
        dispatcher.Register("diagnostics.submitFeedback", async (parameters, ct) =>
        {
            // Neither the upload destination nor local log paths may come from WebView content.
            var endpoint = url ?? Environment.GetEnvironmentVariable("FILER_FEEDBACK_URL") ?? DefaultUrl;
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                uri.AbsolutePath != "/filer/feedback")
            {
                throw new BridgeException(RpcErrorCodes.InvalidOperation, "反馈服务地址配置无效。");
            }

            try
            {
                var form = parameters?.Deserialize<Form>(BridgeJsonOptions.Default);
                if (form is null) throw InvalidForm();
                Validate(form);

                var logs = form.IncludeLogs
                    ? await FeedbackDiagnostics.CollectAsync(dispatcher.LogHost, DateTime.Today, ct).ConfigureAwait(false)
                    : null;

                using var response = await (client ?? Client).PostAsJsonAsync(uri, new
                {
                    form.Category,
                    form.Body,
                    form.Contact,
                    form.Attachments,
                    Diagnostics = logs,
                }, BridgeJsonOptions.Default, ct).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new BridgeException(RpcErrorCodes.InvalidOperation, "反馈提交过于频繁，请稍后再试。");
                if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                    throw new BridgeException(RpcErrorCodes.InvalidParams, "附件过大，请移除部分附件后重试。");
                if (response.StatusCode != HttpStatusCode.Created ||
                    response.Content.Headers.ContentType?.MediaType != "application/json")
                    throw NotConfirmed();

                var receipt = await response.Content.ReadFromJsonAsync<Receipt>(ct).ConfigureAwait(false);
                if (receipt is null || receipt.Id == Guid.Empty) throw NotConfirmed();
                return new { id = receipt.Id, diagnosticsIncluded = logs is { Count: > 0 } };
            }
            catch (BridgeException) { throw; }
            catch (DecoderFallbackException) { throw InvalidForm(); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new BridgeException(RpcErrorCodes.NetworkTimeout, "反馈提交超时，未确认送达，请稍后重试。");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // The dispatcher logs thrown exceptions. Do not include payloads, paths or server errors.
                throw NotConfirmed();
            }
        });
    }

    private static BridgeException NotConfirmed() =>
        new(RpcErrorCodes.NetworkUnreachable, "未收到反馈服务确认，请检查网络后重试。");

    private static BridgeException InvalidForm() =>
        new(RpcErrorCodes.InvalidParams, "请检查反馈正文、联系方式和附件格式或大小。");

    // Reject suspect input rather than silently changing the user's report. Never forward original filenames.
    private const RegexOptions MatchOptions = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase |
                                              RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking;
    private static readonly Regex Credential = new(
        """
        (?:password|passwd|pwd|secret|token|api[-_ ]?key|access[-_ ]?key|authorization|cookie|credential|密码|令牌|密钥|凭据)["'\s]*[:=：]
        | \b(?:bearer|basic)\s+\S+
        | (?:gh[pousr]_|github_pat_|ya29\.|AKIA|ASIA|AKID|LTAI|AIza|eyJ|sk-)[\w.\-]{8,}
        | -----BEGIN\s+.*PRIVATE\s+KEY
        """, MatchOptions);

    private static readonly Regex PrivateInfo = new(
        """
        (?:[a-z]+://|[a-z]:[\\/]|\\\\|/(?:home|users)/)
        | [\w.+-]+@[\w.-]+
        | \b(?:\d{1,3}\.){3}\d{1,3}\b
        | 1[3-9]\d{9}
        | [a-z0-9_+/=-]{40,}
        """, MatchOptions);

    private static bool Sensitive(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormKC);
        return Credential.IsMatch(normalized) || PrivateInfo.IsMatch(normalized);
    }

    private static void CheckText(string value)
    {
        if (value.Contains('\0') || Sensitive(value))
            throw new BridgeException(RpcErrorCodes.InvalidParams, "检测到可能的敏感信息，请移除正文或文本附件中的凭据、网址、路径及个人信息。");
    }

    private static void Validate(Form form)
    {
        if (form.Category is not ("bug" or "feature" or "performance" or "other") ||
            string.IsNullOrWhiteSpace(form.Body) || form.Body.Length > 2000 ||
            form.Attachments is not { Length: <= 5 })
            throw InvalidForm();
        CheckText(form.Body);
        if (form.Contact is { } contact &&
            (contact.Length > 254 || !Regex.IsMatch(contact, @"\A(?:@?[A-Za-z0-9-]{1,39}|[^\s@:/=]+@[^\s@:/=]+\.[^\s@:/=]+)\z") ||
             contact.Split('@').Any(Sensitive)))
            throw InvalidForm();

        var total = 0;
        foreach (var item in form.Attachments)
        {
            if (item?.Data is not { Length: > 0 and <= MiB } || (total += item.Data.Length) > 2 * MiB)
                throw InvalidForm();
            if (item.Type == "text/plain" && item.Data.Length <= 65536)
            {
                CheckText(new UTF8Encoding(false, true).GetString(item.Data));
            }
            else if (item.Type != "image/png" ||
                     !item.Data.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw InvalidForm();
        }
    }
}
