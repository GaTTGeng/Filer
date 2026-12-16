using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Filer.Host.Bridge;
using Filer.Host.Updates;

namespace Filer.Host.Diagnostics;

internal static class FeedbackSubmission
{
    internal const string DefaultUrl = "https://api.filer.dpdns.org/filer/feedback";
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 4096,
    };

    private sealed record Attachment(string Type, byte[] Data);
    private sealed record Form(string Category, string Body, string? Contact, Attachment[] Attachments, bool IncludeLogs,
        string? ErrorMessage, bool IncludeEnvironment, bool IncludeExceptionContext);
    private sealed record ClientEnvironment(string? AppVersion, string InstallScope, string? WindowsVersion, string? Architecture);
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

                var body = RedactText(form.Body);
                var errorInput = string.IsNullOrWhiteSpace(form.ErrorMessage) ? null : form.ErrorMessage.Trim();
                var errorMessage = errorInput is null ? null : RedactText(errorInput);
                var changed = body != form.Body || errorMessage != errorInput;
                var attachments = form.Attachments.Select(item =>
                {
                    if (item.Type != "text/plain") return item;
                    var original = new UTF8Encoding(false, true).GetString(item.Data);
                    var safeText = RedactText(original);
                    if (original == safeText) return item;
                    changed = true;
                    return item with { Data = Encoding.UTF8.GetBytes(safeText) };
                }).ToArray();

                // Take the in-memory snapshot before file I/O so rotation or background
                // activity while submitting cannot shift the failure window.
                var timeline = form.IncludeExceptionContext ? dispatcher.LogHost.GetFeedbackCapture() : null;
                var history = form.IncludeLogs
                    ? await FeedbackDiagnostics.CollectAsync(dispatcher.LogHost, DateTime.Today, ct).ConfigureAwait(false)
                    : null;

                var events = timeline?.Entries;
                var logs = history?.Entries;
                var capture = timeline is null && history is null ? null : new
                {
                    Version = 2,
                    Context = timeline?.State ?? "notRequested",
                    History = history?.State ?? "notRequested",
                };

                using var response = await (client ?? Client).PostAsJsonAsync(uri, new
                {
                    form.Category,
                    Body = body,
                    form.Contact,
                    ErrorMessage = errorMessage,
                    Environment = form.IncludeEnvironment ? GetEnvironment(dispatcher.UpdateService) : null,
                    Attachments = attachments,
                    Capture = capture,
                    Diagnostics = logs is { Count: > 0 } ? logs : null,
                    ExceptionContext = events is { Count: > 0 } ? events : null,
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
                return new
                {
                    id = receipt.Id,
                    diagnosticsIncluded = logs is { Count: > 0 } || events is { Count: > 0 },
                    eventCount = events?.Count ?? 0,
                    summaryCount = logs?.Count ?? 0,
                    capture,
                    contentRedacted = changed,
                };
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

    private static ClientEnvironment GetEnvironment(AppUpdateService updates)
    {
        var status = updates.GetStatus();
        var scope = status.InstallScope is "machine" or "user" or "portable" ? status.InstallScope : "unknown";
        var version = RestartLayout.ValidVersion(status.CurrentVersion) && status.CurrentVersion.Length <= 64
            ? status.CurrentVersion : null;
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm => "arm",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        var os = System.Environment.OSVersion.Version;
        var windowsVersion = OperatingSystem.IsWindows() ? os.ToString(os.Build >= 0 ? 3 : 2) : null;
        return new ClientEnvironment(version, scope, windowsVersion, architecture);
    }

    private static BridgeException NotConfirmed() =>
        new(RpcErrorCodes.NetworkUnreachable, "未收到反馈服务确认，请检查网络后重试。");

    private static BridgeException InvalidForm() =>
        new(RpcErrorCodes.InvalidParams, "请检查反馈正文、错误提示、联系方式和附件格式或大小。");

    // Only redact the outgoing copy. Never forward original filenames.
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

    private const string Hidden = "***";
    private static readonly Regex PemStart = new(@"-----BEGIN[^\r\n]*PRIVATE\s+KEY", MatchOptions);
    private static readonly Regex PemEnd = new(@"-----END[^\r\n]*PRIVATE\s+KEY", MatchOptions);

    private static readonly Regex InlinePrivate = new(
        """
        [a-z]+://[^\s<>"']*
        | (?:[a-z]:[\\/]|\\\\|/(?:home|users)/)[^\r\n]*
        | [\w.+-]+@[\w.-]+
        | \b(?:\d{1,3}\.){3}\d{1,3}\b
        | 1[3-9]\d{9}
        | [a-z0-9_+/=-]{40,}
        """, MatchOptions);

    private static string RedactText(string value)
    {
        var keyBlock = false;
        var skipValue = false;
        int? credentialIndent = null;
        // Keep line separators and all untouched text exactly as provided.
        var safe = Regex.Replace(value, @"[^\r\n]+", reported =>
        {
            var original = reported.Value;
            // A short continuation line can be smaller than the usual marker.
            // Keep both the validated character count and the UTF-8 byte budget.
            var marker = original.Length < Hidden.Length ? "*" : Hidden;
            var normalized = original.Normalize(NormalizationForm.FormKC);
            if (keyBlock || PemStart.IsMatch(normalized))
            {
                keyBlock = !PemEnd.IsMatch(normalized);
                return marker;
            }

            var indent = normalized.Length - normalized.TrimStart(' ', '\t').Length;
            if (credentialIndent is { } parentIndent)
            {
                if (string.IsNullOrWhiteSpace(normalized)) return original;
                // Hide the whole indented value of a credential (including YAML |, >,
                // chomping/indent modifiers and comments) until a sibling dedents.
                if (indent > parentIndent)
                {
                    skipValue = false;
                    return marker;
                }

                credentialIndent = null;
            }

            if (Credential.IsMatch(normalized))
            {
                credentialIndent = indent;
                var trimmed = normalized.TrimEnd();
                skipValue = trimmed.EndsWith(':') || trimmed.EndsWith('=') ||
                    trimmed.EndsWith("Bearer", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.EndsWith("Basic", StringComparison.OrdinalIgnoreCase);
                return marker;
            }

            if (skipValue)
            {
                if (string.IsNullOrWhiteSpace(normalized)) return original;
                skipValue = false;
                credentialIndent = indent;
                return marker;
            }

            if (!PrivateInfo.IsMatch(normalized)) return original;
            var cleaned = InlinePrivate.Replace(normalized, Hidden);
            // NFKC can expand characters. Fall back to a marker rather than growing
            // text or attachments beyond their already checked transport limits.
            return Sensitive(cleaned) || cleaned.Length > original.Length ||
                Encoding.UTF8.GetByteCount(cleaned) > Encoding.UTF8.GetByteCount(original) ? Hidden : cleaned;
        }, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        // A pattern may span multiple lines even though redaction is line-based.
        return Sensitive(safe) ? Hidden : safe;
    }

    private static void Validate(Form form)
    {
        if (form.Category is not ("bug" or "feature" or "performance" or "other") ||
            string.IsNullOrWhiteSpace(form.Body) || form.Body.Length > 2000 ||
            form.Attachments is not { Length: <= 5 })
            throw InvalidForm();
        if (form.Body.Contains('\0')) throw InvalidForm();
        if (form.ErrorMessage is { } errorMessage)
        {
            if (errorMessage.Length > 500 || errorMessage.Contains('\0')) throw InvalidForm();
        }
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
                if (new UTF8Encoding(false, true).GetString(item.Data).Contains('\0')) throw InvalidForm();
            }
            else if (item.Type != "image/png" ||
                     !item.Data.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw InvalidForm();
        }
    }
}
