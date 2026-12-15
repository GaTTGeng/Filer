using System.Diagnostics;
using Filer.Host.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;

namespace Filer.Host.Updates;

internal sealed record MachineUpdateRequest(string Operation, string? Version = null, string? Slot = null, string? Channel = null);
internal sealed record MachineUpdateReply(string Result, string? Slot = null, string? Version = null);

internal static class MachineUpdateProtocol
{
    internal const string ServiceName = "FilerMachineUpdate";
    internal const string PipeName = "Filer.MachineUpdate.v1";
    internal const string WorkerDirectory = "machine-updater";
    internal const string PublicKeyFile = "machine-update-public.pem";
    private const int FrameLimit = 1024;

    internal static async Task SendAsync<T>(Stream stream, T value, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length is < 1 or > FrameLimit) throw new InvalidDataException("Invalid update frame.");
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, payload.Length);
        await stream.WriteAsync(length, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        var length = new byte[4];
        await stream.ReadExactlyAsync(length, ct).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadInt32LittleEndian(length);
        if (count is < 1 or > FrameLimit) throw new InvalidDataException("Invalid update frame.");
        var payload = new byte[count];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, new JsonSerializerOptions
            { MaxDepth = 3 }) ?? throw new InvalidDataException("Invalid update frame.");
    }

    internal static string InstallRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Filer");

    internal static bool IsManagedRoot(string root)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            !string.Equals(root, InstallRoot, StringComparison.OrdinalIgnoreCase) ||
            !RestartLayout.SafePath(Path.Combine(root, WorkerDirectory)))
            return false;
        var key = new FileInfo(Path.Combine(root, WorkerDirectory, PublicKeyFile));
        return key.Exists && key.Length is > 0 and <= 8192 &&
            !key.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            DefaultUpdateEnvironment.TryReadInstallScopeMetadata(root) == UpdateInstallScopes.Machine;
    }
}

internal sealed class MachineUpdateClient(ILogger? logger = null)
{
    internal async Task<MachineUpdateReply> CallAsync(MachineUpdateRequest request, Stream? package = null,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var operation = request.Operation switch
        {
            "status" => "update.machine.status",
            "prepare" => "update.machine.prepare",
            "confirm" => "update.machine.confirm",
            "ping" => "update.machine.ping",
            _ => "update.machine.other",
        };
        var trace = OperationLog.CurrentId ?? Guid.NewGuid().ToString("N");
        var clock = Stopwatch.StartNew();
        var stage = "pipe_connect";

        void Record(string outcome, string? error = null)
        {
            if (logger is not null)
                OperationLog.Write(logger, "machine_update_rpc", operation, stage, outcome,
                    errorType: error, elapsedMs: clock.ElapsedMilliseconds, correlationId: trace);
        }

        MachineUpdateReply RecordReply(MachineUpdateReply reply)
        {
            var error = reply.Result switch
            {
                "ok" or "ready" or "staged" or "confirmed" => null,
                "unenrolled" => "NotEnrolled",
                "not-authorized" => "NotAuthorized",
                "failed" => "StageFailed",
                _ => "UpdateRejected",
            };
            Record(error is null ? "success" : "failure", error);
            return reply;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(6));
            using var pipe = await ConnectAsync(timeout.Token).ConfigureAwait(false);
            stage = "pipe_request";
            await MachineUpdateProtocol.SendAsync(pipe, request, timeout.Token).ConfigureAwait(false);
            if (package is not null)
            {
                stage = "pipe_reply";
                var ready = await MachineUpdateProtocol.ReadAsync<MachineUpdateReply>(pipe, timeout.Token)
                    .ConfigureAwait(false);
                if (ready.Result != "send") return RecordReply(ready);
                stage = "pipe_transfer";
                package.Position = 0;
                await package.CopyToAsync(pipe, timeout.Token).ConfigureAwait(false);
                await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            stage = "pipe_reply";
            return RecordReply(await MachineUpdateProtocol.ReadAsync<MachineUpdateReply>(pipe, timeout.Token)
                .ConfigureAwait(false));
        }
        catch (Exception error)
        {
            var kind = error switch
            {
                OperationCanceledException when ct.IsCancellationRequested => null,
                OperationCanceledException or TimeoutException => "Timeout",
                UnauthorizedAccessException => "AccessDenied",
                InvalidDataException or JsonException => "InvalidReply",
                IOException => "IoError",
                _ => "Unexpected",
            };
            Record(kind is null ? "canceled" : "failure", kind);
            throw;
        }
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken ct)
    {
        const uint read = 0x80000000, writeData = 0x0002, synchronize = 0x00100000;
        const uint openExisting = 3, overlapped = 0x40000000;
        const uint securitySqosPresent = 0x00100000, securityIdentification = 0x00010000;
        var path = @"\\.\pipe\" + MachineUpdateProtocol.PipeName;
        for (var i = 0; i < 30; i++)
        {
            ct.ThrowIfCancellationRequested();
            // Do not ask for GENERIC_WRITE; on a pipe that also requests the right
            // to create a server instance. This client only writes data.
            var handle = CreateFileW(path, read | writeData | synchronize, 0, IntPtr.Zero,
                openExisting, overlapped | securitySqosPresent | securityIdentification, IntPtr.Zero);
            if (!handle.IsInvalid) return new NamedPipeClientStream(PipeDirection.InOut, true, true, handle);
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is not (2 or 231))
                throw new IOException("无法连接系统级更新服务。", new System.ComponentModel.Win32Exception(error));
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("未找到系统级更新服务。");
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
}
