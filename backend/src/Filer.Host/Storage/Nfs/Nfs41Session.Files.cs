using NfsSharp.Protocol;
using static Filer.Host.Storage.Nfs.Nfs41Channel;
using static Filer.Host.Storage.Nfs.Nfs41Attributes;
using OpCode = NfsSharp.Protocol.NfsV4Op;

namespace Filer.Host.Storage.Nfs;

internal sealed partial class Nfs41Session
{
    private static void ChangeInfo(XdrReader r)
    {
        r.Bool();
        r.ULong();
        r.ULong();
    }

    private void Writable()
    {
        if (config.ReadOnly) throw new StorageException(StorageErrorCode.ReadOnlyVolume, "NFSv4.1 挂载为只读。");
    }

    public Task ChmodAsync(string path, uint mode, CancellationToken ct = default) =>
        SetModeAsync(path, new NfsSetAttributes { Mode = mode }, null, ct);

    public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken ct = default) =>
        SetModeAsync(path, attributes, null, ct);

    public Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken ct = default) =>
        SetModeAsync(path, attributes, guardCtime, ct);

    private async Task SetModeAsync(string path, NfsSetAttributes attributes, NfsTimestamp? guard, CancellationToken ct)
    {
        Writable();
        if (attributes.Mode is not { } mode || attributes != new NfsSetAttributes { Mode = mode })
            throw new StorageException(StorageErrorCode.UnsupportedOperation, "NFSv4.1 仅支持修改 POSIX 权限位。");
        var handle = await LookupAsync(Root, path, ct).ConfigureAwait(false);
        var set = new Op(OpCode.SetAttr, w =>
        {
            NfsV4StateId.Anonymous.Encode(w);
            WriteMode(w, mode);
        }, r => Require(Bitmap(r).HasAttr(NfsV4Attr.Mode)));
        if (guard is { } time)
            await _channel.CallAsync(ct, Put(handle), new Op(OpCode.Verify, w => WriteGuard(w, time)), set).ConfigureAwait(false);
        else
            await _channel.CallAsync(ct, Put(handle), set).ConfigureAwait(false);
    }

    public async Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken ct = default)
    {
        Writable();
        var (parent, name) = await ParentAsync(path, ct).ConfigureAwait(false);
        byte[]? handle = null;
        await _channel.CallAsync(ct, Put(parent), new Op(OpCode.Create, w =>
        {
            w.UInt((uint)NfsV4FType.Dir);
            w.Str(name);
            WriteMode(w, 0x1ed); // 0755
        }, r =>
        {
            ChangeInfo(r);
            Bitmap(r);
        }), new Op(OpCode.GetFh, Read: r => handle = r.Opaque(128))).ConfigureAwait(false);
        return new NfsLookup(handle!, null);
    }

    public async Task MoveAsync(string sourcePath, string targetPath, CancellationToken ct = default)
    {
        Writable();
        var (from, oldName) = await ParentAsync(sourcePath, ct).ConfigureAwait(false);
        var (to, newName) = await ParentAsync(targetPath, ct).ConfigureAwait(false);
        await RenameAsync(from, oldName, to, newName, ct).ConfigureAwait(false);
    }

    private Task RenameAsync(byte[] from, string oldName, byte[] to, string newName, CancellationToken ct) =>
        _channel.CallAsync(ct, Put(from), new Op(OpCode.SaveFh), Put(to), new Op(OpCode.Rename, w =>
        {
            w.Str(oldName);
            w.Str(newName);
        }, r =>
        {
            ChangeInfo(r);
            ChangeInfo(r);
        }));

    public async Task DeleteFileAsync(string path, CancellationToken ct = default)
    {
        Writable();
        var (parent, name) = await ParentAsync(path, ct).ConfigureAwait(false);
        await RemoveAsync(parent, name, ct).ConfigureAwait(false);
    }

    public Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken ct = default) =>
        recursive ? throw new NotSupportedException("Recursive deletion is handled by NfsStorageProvider.") : DeleteFileAsync(path, ct);

    private Task RemoveAsync(byte[] parent, string name, CancellationToken ct) =>
        _channel.CallAsync(ct, Put(parent), new Op(OpCode.Remove, w => w.Str(name), ChangeInfo));

    // A distinct open owner per operation avoids sharing state across concurrent streams.
    private sealed record OpenFile(byte[] Handle, NfsV4StateId State);

    private async Task<OpenFile> OpenAsync(byte[] handle, string? createName, CancellationToken ct, bool writeExisting = false)
    {
        var create = createName is not null;
        var access = create || writeExisting ? NfsV4OpenShareAccess.Write : NfsV4OpenShareAccess.Read;
        NfsV4StateId? state = null;
        await _channel.CallAsync(ct, Put(handle), new Op(OpCode.Open, w =>
        {
            w.UInt(0);
            w.UInt(0x0400u | (uint)access); // WANT_NO_DELEG
            w.UInt((uint)NfsV4OpenShareDeny.None);
            w.ULong(_channel.ClientId);
            w.Opaque(Guid.NewGuid().ToByteArray());
            w.Bool(create);
            if (create)
            {
                w.UInt((uint)NfsV4CreateMode.Guarded);
                WriteMode(w, 0x180); // 0600: never expose a staging file to other users
                w.UInt((uint)NfsV4OpenClaimType.Null);
                w.Str(createName!);
            }
            else w.UInt(4); // CLAIM_FH: bind reads and truncation to the looked-up file
        }, r =>
        {
            state = NfsV4StateId.Decode(r);
            ChangeInfo(r);
            r.UInt();
            Bitmap(r);
            var delegation = r.UInt();
            Require(delegation is 0 or 3); // NONE or NONE_EXT
            if (delegation == 3 && r.UInt() is 1 or 2) r.Bool();
        }), new Op(OpCode.GetFh, Read: r => handle = r.Opaque(128))).ConfigureAwait(false);
        return new OpenFile(handle, state!);
    }

    private Task CloseAsync(OpenFile file) =>
        _channel.CallAsync(CancellationToken.None, Put(file.Handle), new Op(OpCode.Close, w =>
        {
            w.UInt(0);
            file.State.Encode(w);
        }, r => NfsV4StateId.Decode(r)));

    public async Task<NfsLookup> CreateFileAsync(string path, CancellationToken ct = default)
    {
        Writable();
        var (parent, name) = await ParentAsync(path, ct).ConfigureAwait(false);
        var file = await OpenAsync(parent, name, ct).ConfigureAwait(false);
        await CloseAsync(file).ConfigureAwait(false);
        return new NfsLookup(file.Handle, null);
    }

    internal async Task<NfsFattr> CreateOrTruncateAsync(string path, int? mode, CancellationToken ct)
    {
        Writable();
        var (parent, name) = await ParentAsync(path, ct).ConfigureAwait(false);
        byte[]? handle;
        try
        {
            handle = await LookupAsync(parent, name, ct).ConfigureAwait(false);
        }
        catch (NfsException ex) when (ex.Status == NfsV4Status.NoEnt)
        {
            // Keep GUARDED on a miss. Never turn a concurrent create into a truncation.
            handle = null;
        }

        if (handle is not null)
        {
            var attr = await GetAttributesAsync(handle, ct).ConfigureAwait(false);
            if (attr.Type != NfsType.Reg)
                throw Failure(OpCode.Open, attr.Type == NfsType.Dir ? NfsV4Status.IsDir : NfsV4Status.BadType);
        }
        var file = handle is null
            ? await OpenAsync(parent, name, ct).ConfigureAwait(false)
            : await OpenAsync(handle, null, ct, writeExisting: true).ConfigureAwait(false);
        try
        {
            if (handle is not null || mode.HasValue)
            {
                // Verify the name still denotes this open file. Never retry SETATTR by path.
                await _channel.CallAsync(ct, Put(parent), new Op(OpCode.Lookup, w => w.Str(name)),
                    new Op(OpCode.Verify, w => WriteHandleGuard(w, handle ?? file.Handle)),
                    new Op(OpCode.SetAttr, w =>
                    {
                        file.State.Encode(w);
                        if (handle is null) WriteMode(w, (uint)mode!.Value);
                        else WriteTruncate(w, mode);
                    }, r =>
                    {
                        var set = Bitmap(r);
                        Require(handle is null || set.HasAttr(NfsV4Attr.Size));
                        Require(!mode.HasValue || set.HasAttr(NfsV4Attr.Mode));
                    })).ConfigureAwait(false);
            }
        }
        finally
        {
            if (IsConnected) await CloseAsync(file).ConfigureAwait(false);
        }
        return await GetAttributesAsync(file.Handle, ct).ConfigureAwait(false);
    }

    public async Task<NfsLookup> OpenFileAsync(string path, CancellationToken ct = default)
    {
        var handle = await LookupAsync(Root, path, ct).ConfigureAwait(false);
        var attr = await GetAttributesAsync(handle, ct).ConfigureAwait(false);
        if (attr.Type != NfsType.Reg) throw Failure(OpCode.Open, attr.Type == NfsType.Dir ? NfsV4Status.IsDir : NfsV4Status.BadType);
        return new NfsLookup(handle, attr);
    }

    public async Task<(int BytesRead, bool Eof)> ReadAtAsync(
        byte[] fileHandle, ulong offset, byte[] buffer, int bufferOffset, int count, CancellationToken ct = default)
    {
        var target = buffer.AsMemory(bufferOffset, count);
        var file = await OpenAsync(fileHandle, null, ct).ConfigureAwait(false);
        try
        {
            return await ReadChunkAsync(file, offset, target, ct).ConfigureAwait(false);
        }
        finally
        {
            if (IsConnected) await CloseAsync(file).ConfigureAwait(false);
        }
    }

    private async Task<(int Count, bool Eof)> ReadChunkAsync(OpenFile file, ulong offset, Memory<byte> target, CancellationToken ct)
    {
        var requested = Math.Min(target.Length, _channel.ReadSize);
        var count = 0;
        var eof = false;
        await _channel.CallAsync(ct, Put(file.Handle), new Op(OpCode.Read, w =>
        {
            file.State.Encode(w);
            w.ULong(offset);
            w.UInt((uint)requested);
        }, r =>
        {
            eof = r.Bool();
            var bytes = r.Opaque(requested);
            count = bytes.Length;
            Require(eof || count != 0 || requested == 0);
            bytes.CopyTo(target);
        })).ConfigureAwait(false);
        return (count, eof);
    }

    public async Task ReadAsync(string path, Stream destination, CancellationToken ct = default)
    {
        var lookup = await OpenFileAsync(path, ct).ConfigureAwait(false);
        var file = await OpenAsync(lookup.Handle, null, ct).ConfigureAwait(false);
        try
        {
            var buffer = new byte[_channel.ReadSize];
            ulong offset = 0;
            while (true)
            {
                var (read, eof) = await ReadChunkAsync(file, offset, buffer, ct).ConfigureAwait(false);
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                offset += (uint)read;
                if (eof) break;
            }
        }
        finally
        {
            if (IsConnected) await CloseAsync(file).ConfigureAwait(false);
        }
    }

    public Task WriteSafelyAsync(string path, Stream source, CancellationToken ct = default) =>
        PublishAsync(path, source, new WriteFileOptions(), ct);

    public Task WriteAsync(string path, Stream source, CancellationToken ct = default) =>
        WriteSafelyAsync(path, source, ct);

    internal async Task PublishAsync(string path, Stream source, WriteFileOptions options, CancellationToken ct)
    {
        Writable();
        var (parent, name) = await ParentAsync(path, ct).ConfigureAwait(false);
        var staging = $".filer-{Guid.NewGuid():N}.tmp";
        var file = await OpenAsync(parent, staging, ct).ConfigureAwait(false);
        var renamed = false;
        try
        {
            try
            {
                var buffer = new byte[_channel.WriteSize];
                ulong offset = 0;
                int length;
                while ((length = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                {
                    var start = 0;
                    while (start < length)
                    {
                        await _channel.CallAsync(ct, Put(file.Handle), new Op(OpCode.Write, w =>
                        {
                            file.State.Encode(w);
                            w.ULong(offset);
                            w.UInt((uint)NfsWriteStableHow.FileSync);
                            w.Opaque(buffer.AsSpan(start, length - start));
                        }, r =>
                        {
                            var written = r.UInt();
                            Require(written > 0 && written <= length - start);
                            Require(r.UInt() == (uint)NfsWriteStableHow.FileSync);
                            r.FixedBytes(8);
                            offset += written;
                            start += (int)written;
                        })).ConfigureAwait(false);
                    }
                }
                if (options.ExpectedLength is long expected && (long)offset != expected)
                    throw new IOException("NFSv4.1 传输长度与预期不一致，未发布目标文件。");
            }
            finally
            {
                if (IsConnected) await CloseAsync(file).ConfigureAwait(false);
            }

            if (options.Overwrite)
            {
                await RenameAsync(parent, staging, parent, name, ct).ConfigureAwait(false);
                renamed = true;
            }
            else
            {
                // LINK fails atomically if the destination appeared during upload; never
                // fall back to RENAME on servers without hard-link support.
                await _channel.CallAsync(ct, Put(file.Handle), new Op(OpCode.SaveFh), Put(parent),
                    new Op(OpCode.Link, w => w.Str(name), ChangeInfo)).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!renamed && IsConnected)
            {
                try { await RemoveAsync(parent, staging, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Best effort only; never mask the transfer result. */ }
            }
        }
    }

    public async Task CommitAsync(string path, ulong offset = 0, uint count = 0, CancellationToken ct = default)
    {
        Writable();
        var handle = await LookupAsync(Root, path, ct).ConfigureAwait(false);
        await _channel.CallAsync(ct, Put(handle), new Op(OpCode.Commit, w =>
        {
            w.ULong(offset);
            w.UInt(count);
        }, r => r.FixedBytes(8))).ConfigureAwait(false);
    }
}
