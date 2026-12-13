using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using NfsSharp.Protocol;

namespace Filer.Host.Storage.Nfs;

internal sealed class Nfs41DisconnectedException(Exception inner) : IOException("NFSv4.1 连接中断，请重连。", inner);

/// <summary>
/// Filer's single-slot NFSv4.1 fore channel (RFC 8881 §§2.10, 18.35–37, 18.46).
/// No callbacks, delegations or replay: an uncertain result retires the connection and
/// requires explicit reconnect. Never repeat a mutation on a new server session.
/// </summary>
internal sealed class Nfs41Channel(NfsMountConfigDto config, TimeSpan timeout) : IAsyncDisposable
{
    internal readonly record struct Op(NfsV4Op Code, Action<XdrWriter>? Write = null, Action<XdrReader>? Read = null);

    private const int MaxRecord = 256 * 1024;
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly TcpClient _client = new() { NoDelay = true };
    private readonly byte[] _credentials = RpcAuthSys.Encode(0, Environment.MachineName, (uint)config.Uid, (uint)config.Gid, []);
    private uint _xid;
    private uint _sequence = 1;
    private byte[]? _session;
    private int _disposed;
    internal ulong ClientId { get; private set; }
    internal int ReadSize { get; private set; }
    internal int WriteSize { get; private set; }
    internal bool IsConnected => _session is not null && Volatile.Read(ref _disposed) == 0 && _client.Connected;

    internal async Task ConnectAsync(string host, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await _client.ConnectAsync(host, config.Port, limit.Token).ConfigureAwait(false);
            uint createSequence = 0;
            await CallAsync(limit.Token, new Op(NfsV4Op.ExchangeId, w =>
            {
                w.FixedBytes(RandomNumberGenerator.GetBytes(8));
                w.Opaque(Guid.NewGuid().ToByteArray()); // fresh owner: no prior opens to reclaim
                w.UInt(0); // flags
                w.UInt(0); // SP4_NONE
                w.UInt(0); // no implementation ID
            }, r =>
            {
                ClientId = r.ULong();
                createSequence = r.UInt();
                r.UInt();
                Require(r.UInt() == 0); // SP4_NONE
                r.ULong();
                r.SkipOpaque(1024); // server owner
                r.SkipOpaque(1024); // server scope
                var implementations = r.UInt();
                Require(implementations <= 1);
                if (implementations == 1)
                {
                    r.SkipOpaque();
                    r.SkipOpaque();
                    r.FixedBytes(12);
                }
            })).ConfigureAwait(false);

            await CallAsync(limit.Token, new Op(NfsV4Op.CreateSession, w =>
            {
                w.ULong(ClientId);
                w.UInt(createSequence);
                w.UInt(0); // fore channel only
                WriteChannel(w);
                WriteChannel(w);
                w.UInt(0); // no callback program
                w.UInt(1);
                w.UInt(0); // AUTH_NONE for unused backchannel
            }, r =>
            {
                _session = r.FixedBytes(16);
                Require(r.UInt() == createSequence);
                r.UInt();
                var (request, response, operations, slots) = ReadChannel(r);
                Require(request >= 8192 && response >= 8192 && operations >= 6 && slots >= 1);
                WriteSize = (int)Math.Min(65536, request - 2048);
                ReadSize = (int)Math.Min(65536, response - 2048);
                ReadChannel(r);
            })).ConfigureAwait(false);

            await CallAsync(limit.Token, new Op(NfsV4Op.ReclaimComplete, w => w.Bool(false))).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"NFSv4.1 TCP {config.Port} 连接超时。", ex);
        }
    }

    private static void WriteChannel(XdrWriter w)
    {
        w.UInt(0); // header padding
        w.UInt(MaxRecord);
        w.UInt(MaxRecord);
        w.UInt(4096); // maximum cached reply
        w.UInt(16); // maximum operations
        w.UInt(1); // exactly one outstanding request
        w.UInt(0); // no RDMA
    }

    private static (uint Request, uint Response, uint Operations, uint Slots) ReadChannel(XdrReader r)
    {
        r.UInt();
        var request = r.UInt();
        var response = r.UInt();
        r.UInt();
        var operations = r.UInt();
        var slots = r.UInt();
        Require(r.UInt() == 0);
        return (request, response, operations, slots);
    }

    private Op Sequence(byte[] session) => new(NfsV4Op.Sequence, w =>
    {
        w.FixedBytes(session);
        w.UInt(_sequence);
        w.UInt(0); // slot
        w.UInt(0); // highest slot
        w.Bool(false);
    }, r =>
    {
        Require(r.FixedBytes(16).AsSpan().SequenceEqual(session));
        Require(r.UInt() == _sequence && r.UInt() == 0);
        r.UInt(); // highest slot
        r.UInt(); // target highest slot
        r.UInt(); // status flags
        _sequence = unchecked(_sequence + 1);
    });

    internal async Task CallAsync(CancellationToken ct, params Op[] ops)
    {
        await _slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            if (ops[0].Code is not (NfsV4Op.ExchangeId or NfsV4Op.CreateSession or NfsV4Op.DestroySession or NfsV4Op.DestroyClientId))
            {
                if (_session is null) throw new IOException("NFSv4.1 会话已失效，请重新连接。");
                ops = [Sequence(_session), .. ops];
            }

            var xid = unchecked(++_xid);
            var writer = new XdrWriter();
            writer.UInt(xid);
            writer.UInt(0); // CALL
            writer.UInt(2); // ONC RPC
            writer.UInt(100003);
            writer.UInt(4);
            writer.UInt(1); // NFSPROC4_COMPOUND
            writer.UInt(1); // AUTH_SYS
            writer.Opaque(_credentials);
            writer.UInt(0);
            writer.UInt(0);
            writer.Str(string.Empty);
            writer.UInt(1); // minor version
            writer.UInt((uint)ops.Length);
            foreach (var op in ops)
            {
                writer.UInt((uint)op.Code);
                op.Write?.Invoke(writer);
            }

            var stream = _client.GetStream();
            var message = writer.ToArray();
            Require(message.Length <= MaxRecord);
            var marker = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(marker, 0x80000000u | (uint)message.Length);
            await stream.WriteAsync(marker, limit.Token).ConfigureAwait(false);
            await stream.WriteAsync(message, limit.Token).ConfigureAwait(false);

            var reply = await ReadRecordAsync(stream, limit.Token).ConfigureAwait(false);
            var r = RpcReplyParser.Decode(reply, xid).Body;
            var status = r.UInt();
            Require(r.Str().Length == 0);
            var count = r.UInt();
            Require(count <= ops.Length);
            if (count == 0 && status == NfsV4Status.MinorVersMismatch)
                throw Failure(ops[0].Code, status);
            Require(count > 0);
            for (var i = 0; i < count; i++)
            {
                var op = ops[i];
                Require(r.UInt() == (uint)op.Code);
                var opStatus = r.UInt();
                if (opStatus != 0)
                {
                    Require(i + 1 == count && status == opStatus);
                    if (op.Code == NfsV4Op.Sequence || opStatus is NfsV4Status.Expired or NfsV4Status.StaleClientId)
                        throw new IOException($"NFSv4.1 会话失效 ({opStatus})，请重新连接。");
                    throw Failure(op.Code, opStatus);
                }
                op.Read?.Invoke(r);
            }
            Require(count == ops.Length && status == 0 && r.Remaining == 0);
        }
        catch (NfsException ex) when (ex.Status.HasValue)
        {
            // A valid server rejection still consumed its SEQUENCE.
            throw;
        }
        catch (Exception ex)
        {
            _session = null;
            _client.Dispose();
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                throw new TimeoutException("NFSv4.1 请求超时，请重新连接。", ex);
            if (ex is IOException or SocketException or ObjectDisposedException)
                throw new Nfs41DisconnectedException(ex);
            throw;
        }
        finally
        {
            _slot.Release();
        }
    }

    internal static async Task<byte[]> ReadRecordAsync(Stream stream, CancellationToken ct)
    {
        var marker = new byte[4];
        using var record = new MemoryStream();
        for (var i = 0; i < 1024; i++)
        {
            await stream.ReadExactlyAsync(marker, ct).ConfigureAwait(false);
            var header = BinaryPrimitives.ReadUInt32BigEndian(marker);
            var length = (int)(header & 0x7fffffff);
            Require(length <= MaxRecord - record.Length);
            var start = (int)record.Length;
            record.SetLength(start + length);
            await stream.ReadExactlyAsync(record.GetBuffer().AsMemory(start, length), ct).ConfigureAwait(false);
            if ((header & 0x80000000) != 0) return record.ToArray();
        }
        throw new InvalidDataException("NFSv4.1 RPC 消息分片过多。");
    }

    internal static NfsException Failure(NfsV4Op op, uint status) =>
        new($"NFSv4.1 {op}: {NfsV4Status.Describe(status)}", status);

    internal static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("NFSv4.1 服务端返回了无效或不支持的响应。");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (_session is { } session)
            {
                await CallAsync(deadline.Token, new Op(NfsV4Op.DestroySession, w => w.FixedBytes(session))).ConfigureAwait(false);
                _session = null;
                await CallAsync(deadline.Token, new Op(NfsV4Op.DestroyClientId, w => w.ULong(ClientId))).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or NfsException or OperationCanceledException or ObjectDisposedException or TimeoutException)
        {
            // If the server is unreachable, its lease will expire.
        }
        finally
        {
            _client.Dispose();
        }
    }
}
