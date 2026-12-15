using System.Net;
using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Filer.Host.Tests;

public sealed class FeedbackSubmissionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("filer-feedback-").FullName;
    private const string Id = "10f1f99c-0260-44a2-8193-c414224ce251";
    private const string Receipt = """{"id":"10f1f99c-0260-44a2-8193-c414224ce251"}""";

    private sealed class Transport : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.Created;
        public string Body { get; set; } = Receipt;
        public bool Timeout { get; set; }
        public Uri? Address { get; private set; }
        public string? Payload { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Address = request.RequestUri;
            Payload = await request.Content!.ReadAsStringAsync(ct);
            if (Timeout) throw new TaskCanceledException("synthetic timeout");
            return new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
        }
    }

    private async Task<JsonElement> Submit(Transport transport, object form, string url = FeedbackSubmission.DefaultUrl, FilerLogHost? suppliedHost = null)
    {
        using var client = new HttpClient(transport, disposeHandler: false);
        using var host = suppliedHost ?? FilerLogHost.CreateNull(_directory);
        using var dispatcher = new BridgeDispatcher(logHost: host);
        FeedbackSubmission.Register(dispatcher, client, url);
        var request = JsonSerializer.Serialize(new { id = 1, method = "diagnostics.submitFeedback", @params = form });
        using var doc = JsonDocument.Parse(await dispatcher.DispatchJsonAsync(request));
        return doc.RootElement.Clone();
    }

    private static object Basic => new { category = "bug", body = "synthetic input", attachments = Array.Empty<object>() };

    [Fact]
    public async Task SendsOnlySelectedFieldsAndNoLogsByDefault()
    {
        File.WriteAllText(Path.Combine(_directory, "filer-" + DateTime.Today.ToString("yyyyMMdd") + ".log"), "private");
        var transport = new Transport();
        var result = await Submit(transport, new
        {
            category = "feature", body = "change", contact = "test@example.invalid",
            attachments = new[] { new { type = "text/plain", data = "aGVsbG8=", name = "secret.txt" } },
            url = "https://invalid.invalid", diagnostics = "do not send",
        });
        Assert.Equal(Id, result.GetProperty("result").GetProperty("id").GetString());
        Assert.Equal("https://api.filer.dpdns.org/filer/feedback", FeedbackSubmission.DefaultUrl);
        Assert.Equal(FeedbackSubmission.DefaultUrl, transport.Address?.AbsoluteUri);
        Assert.DoesNotContain("/updates", transport.Address!.AbsolutePath);
        using var json = JsonDocument.Parse(transport.Payload!);
        var payload = json.RootElement;
        Assert.Equal("change", payload.GetProperty("body").GetString());
        Assert.Equal("feature", payload.GetProperty("category").GetString());
        Assert.Equal("test@example.invalid", payload.GetProperty("contact").GetString());
        Assert.Equal("aGVsbG8=", payload.GetProperty("attachments")[0].GetProperty("data").GetString());
        Assert.DoesNotContain("secret.txt", transport.Payload);
        Assert.False(payload.TryGetProperty("diagnostics", out _));
    }

    [Fact]
    public async Task SubmitsBoundedExceptionContextWithOnlyKnownEventsAndEnvironment()
    {
        var now = new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
        using var host = FilerLogHost.CreateRollingFile(new RollingFileLoggerOptions { LogDirectory = _directory }, () => now);
        var log = host.CreateLogger("Filer.Host.Storage.Cloud");
        log.LogWarning("Old exception with private data: {Value}", "secret-old");
        now = now.AddMinutes(40);
        for (var i = 0; i < 16; i++) log.LogInformation("Private metadata {Name}", "secret-before");
        log.LogInformation("Google Drive authorization completed.");
        log.LogWarning("Google Drive storage registration failed ({ErrorType}).", "HttpRequestException");
        for (var i = 0; i < 15; i++) log.LogInformation("Private metadata {Name}", "secret-after");

        var transport = new Transport();
        var result = await Submit(transport, new
        {
            category = "bug", body = "synthetic example", attachments = Array.Empty<object>(),
            errorMessage = "GATEWAY-403", includeEnvironment = true, includeExceptionContext = true,
            environment = new { machine = "secret-injected" },
            exceptionContext = new[] { "secret-injected" },
        }, suppliedHost: host);
        Assert.True(result.GetProperty("result").GetProperty("diagnosticsIncluded").GetBoolean());
        using var doc = JsonDocument.Parse(transport.Payload!);
        var payload = doc.RootElement;
        Assert.Equal("GATEWAY-403", payload.GetProperty("errorMessage").GetString());
        Assert.Contains(payload.GetProperty("environment").GetProperty("installScope").GetString(),
            new[] { "machine", "user", "portable", "unknown" });
        var events = payload.GetProperty("exceptionContext");
        Assert.Equal(21, events.GetArrayLength());
        Assert.Equal("google_authorized", events[9].GetProperty("event").GetString());
        Assert.True(events[10].GetProperty("anchor").GetBoolean());
        Assert.Single(events.EnumerateArray(), x => x.GetProperty("anchor").GetBoolean());
        Assert.Equal("google_registration_failed", events[10].GetProperty("event").GetString());
        Assert.Equal("HttpRequestException", events[10].GetProperty("error").GetString());
        Assert.False(payload.TryGetProperty("diagnostics", out _));
        Assert.DoesNotContain("secret", transport.Payload);
    }

    [Fact]
    public async Task AcceptsErrorPageScreenshotAndRedactsPrefilledErrorBeforeUpload()
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a3eQAAAAASUVORK5CYII=";
        var transport = new Transport();
        var reply = await Submit(transport, new
        {
            category = "bug", body = "recovering from a renderer crash",
            errorMessage = "Error 0x37 at C:\\Users\\Private\\secret.txt",
            includeEnvironment = true, includeExceptionContext = true,
            attachments = new[] { new { type = "image/png", data = png, name = "local-filename.png" } },
        });

        Assert.Equal(Id, reply.GetProperty("result").GetProperty("id").GetString());
        Assert.True(reply.GetProperty("result").GetProperty("contentRedacted").GetBoolean());
        using var payload = JsonDocument.Parse(transport.Payload!);
        var root = payload.RootElement;
        Assert.Contains("0x37", root.GetProperty("errorMessage").GetString());
        Assert.Equal(png, root.GetProperty("attachments")[0].GetProperty("data").GetString());
        Assert.DoesNotContain("secret.txt", transport.Payload);
        Assert.DoesNotContain("local-filename.png", transport.Payload);
        Assert.False(root.TryGetProperty("diagnostics", out _));
    }

    [Fact]
    public async Task RedactsUrlsInErrorTextWithoutLosingNearbyErrorCode()
    {
        var transport = new Transport();
        var result = await Submit(transport, new
        {
            category = "bug", body = "example", attachments = Array.Empty<object>(),
            errorMessage = "Request failed for https://private.invalid/ with GATEWAY-403",
        });
        Assert.True(result.GetProperty("result").GetProperty("contentRedacted").GetBoolean());
        using var doc = JsonDocument.Parse(transport.Payload!);
        Assert.Equal("Request failed for *** with GATEWAY-403",
            doc.RootElement.GetProperty("errorMessage").GetString());
    }

    [Fact]
    public async Task OptInSendsOnlyAllowlistedCountersFromThreeLocalDaysIncludingRolledFiles()
    {
        var today = new DateTime(2026, 12, 14);
        for (var day = 0; day < 4; day++)
        {
            var date = today.AddDays(-day);
            await File.WriteAllTextAsync(Path.Combine(_directory, $"filer-{date:yyyyMMdd}.2.log"),
                $"{date:yyyy-MM-dd} 01:02:03.000 +08:00 [ERR] Filer.Host.Storage.Cloud.Test - password=secret\n" +
                $"{date:yyyy-MM-dd} 01:02:03.000 +08:00 [WRN] Filer.Frontend - Bearer token\n" +
                $"{date:yyyy-MM-dd} 01:02:03.000 +08:00 [INF] Filer.Frontend - C:\\Users\\personal\n" +
                $"{date:yyyy-MM-dd} 01:02:03.000 +08:00 [ERR] Filer.Unknown - user@example.invalid\n");
        }
        using var host = FilerLogHost.CreateNull(_directory);
        var logs = await FeedbackDiagnostics.CollectAsync(host, today, default);
        Assert.Equal(6, logs.Count);
        Assert.All(logs, entry =>
        {
            Assert.Contains(entry.Day, new[] { "2026-12-14", "2026-12-13", "2026-12-12" });
            Assert.Contains(entry.Area, new[] { "Frontend", "Storage" });
            Assert.Contains(entry.Level, new[] { "ERR", "WRN" });
            Assert.Equal(1, entry.Count);
        });

        var now = DateTime.Today;
        await File.WriteAllTextAsync(Path.Combine(_directory, $"filer-{now:yyyyMMdd}.log"),
            $"{now:yyyy-MM-dd} 10:20:30.000 +08:00 [ERR] Filer.Host.Storage.Test - access_token=secret");
        var transport = new Transport();
        var result = await Submit(transport, new
        {
            category = "other", body = "synthetic input", attachments = Array.Empty<object>(), includeLogs = true,
        });
        Assert.True(result.GetProperty("result").GetProperty("diagnosticsIncluded").GetBoolean());
        Assert.Contains("diagnostics", transport.Payload);
        Assert.DoesNotContain("secret", transport.Payload);
        Assert.DoesNotContain("token", transport.Payload);
        Assert.DoesNotContain("personal", transport.Payload);
        Assert.DoesNotContain("@example", transport.Payload);
    }

    [Theory]
    [InlineData("access_token=synthetic")]
    [InlineData("password: hello")]
    [InlineData("Authorization: Bearer example")]
    [InlineData("C:\\Users\\Name\\Desktop")]
    [InlineData("user@example.invalid")]
    [InlineData("https://storage.invalid/secret")]
    [InlineData("AKIAEXAMPLE123456789")]
    [InlineData("password:\nsecret-split")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nshort-secret\n-----END RSA PRIVATE KEY-----")]
    public async Task RedactsSensitiveBodyAndTextAttachmentsBeforeUpload(string field)
    {
        var transport = new Transport();
        var content = "before\n" + field + "\nafter";
        var attachment = new { type = "text/plain", data = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) };
        var result = await Submit(transport, new { category = "bug", body = content, attachments = new[] { attachment } });
        Assert.True(result.GetProperty("result").GetProperty("contentRedacted").GetBoolean());
        using var doc = JsonDocument.Parse(transport.Payload!);
        var sent = doc.RootElement.GetProperty("body").GetString()!;
        Assert.StartsWith("before\n***", sent);
        Assert.EndsWith("\nafter", sent);
        var bytes = doc.RootElement.GetProperty("attachments")[0].GetProperty("data").GetBytesFromBase64();
        Assert.Equal(sent, Encoding.UTF8.GetString(bytes));
    }

    [Theory]
    [InlineData("password: |\n  value-one\n\n  value-two\nnext: GATEWAY-403", "***\n***\n\n***\nnext: GATEWAY-403")]
    [InlineData("  token: >- # note\r\n    alpha\r\n    beta\r\n  next: GATEWAY-403", "***\r\n***\r\n***\r\n  next: GATEWAY-403")]
    [InlineData("  api_key: |2-\n    fragment\nnext: GATEWAY-403", "***\n***\nnext: GATEWAY-403")]
    [InlineData("password:\ntoken: |\n  secret-fragment\nnext: GATEWAY-403", "***\n***\n***\nnext: GATEWAY-403")]
    public async Task RedactsWholeCredentialBlockInBodyErrorAndTextAttachment(string original, string expected)
    {
        var transport = new Transport();
        var attachment = new { type = "text/plain", data = Convert.ToBase64String(Encoding.UTF8.GetBytes(original)) };
        var result = await Submit(transport, new
        {
            category = "bug", body = original, errorMessage = "Report\n" + original, attachments = new[] { attachment },
        });
        Assert.True(result.GetProperty("result").GetProperty("contentRedacted").GetBoolean());
        using var doc = JsonDocument.Parse(transport.Payload!);
        Assert.Equal(expected, doc.RootElement.GetProperty("body").GetString());
        Assert.Equal("Report\n" + expected, doc.RootElement.GetProperty("errorMessage").GetString());
        Assert.Equal(expected, Encoding.UTF8.GetString(
            doc.RootElement.GetProperty("attachments")[0].GetProperty("data").GetBytesFromBase64()));
    }

    [Fact]
    public async Task RejectsInvalidDestinationAndTooManyOrTooLargeAttachments()
    {
        var transport = new Transport();
        await Submit(transport, Basic, "http://example.invalid/filer/feedback");
        await Submit(transport, Basic, "https://example.invalid/filer/updates");
        var file = new { type = "text/plain", data = "YQ==" };
        await Submit(transport, new { category = "feature", body = "example", attachments = Enumerable.Repeat(file, 6) });
        await Submit(transport, new
        {
            category = "bug", body = "example",
            attachments = new[] { new { type = "text/plain", data = Convert.ToBase64String(new byte[65537]) } },
        });
        Assert.Null(transport.Address);
    }

    [Theory]
    [InlineData(200, Receipt)]
    [InlineData(201, "{}")]
    [InlineData(201, "malformed")]
    [InlineData(403, "raw error")]
    [InlineData(413, "raw error")]
    [InlineData(429, "raw error")]
    [InlineData(503, "raw error")]
    public async Task OnlyCreatedWithReceiptCountsAsSuccess(int code, string body)
    {
        var response = await Submit(new Transport { Status = (HttpStatusCode)code, Body = body }, Basic);
        Assert.True(response.TryGetProperty("error", out _));
        Assert.DoesNotContain("raw error", response.ToString());
    }

    [Fact]
    public async Task TimeoutIsRetryableAndDoesNotConfirmDelivery()
    {
        var transport = new Transport { Timeout = true };
        var response = await Submit(transport, Basic);
        Assert.Equal(RpcErrorCodes.NetworkTimeout, response.GetProperty("error").GetProperty("code").GetInt32());
        transport.Timeout = false;
        Assert.True((await Submit(transport, Basic)).TryGetProperty("result", out _));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
