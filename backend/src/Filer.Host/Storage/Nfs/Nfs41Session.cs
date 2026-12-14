using NfsSharp.Protocol;
using static Filer.Host.Storage.Nfs.Nfs41Channel;
using static Filer.Host.Storage.Nfs.Nfs41Attributes;
using OpCode = NfsSharp.Protocol.NfsV4Op;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// NFSv4.1 adapter for Filer. Anchor every path walk to the mounted directory's filehandle.
/// Only discovery and mount start at the server pseudo-root; neither invokes MOUNT or Portmap.
/// </summary>
internal sealed partial class Nfs41Session(NfsMountConfigDto config, TimeSpan timeout) : INfsClientSession
{
    private readonly Nfs41Channel _channel = new(config, timeout);
    private byte[]? _root;
    private byte[] Root => _root ?? throw new StorageException(StorageErrorCode.VolumeNotMounted, "NFSv4.1 未挂载。");
    public bool IsConnected => _channel.IsConnected;
    public bool IsMounted => IsConnected && _root is not null;
    public Task ConnectAsync(string server, CancellationToken cancellationToken = default) =>
        _channel.ConnectAsync(server, cancellationToken);

    public async Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken ct = default)
    {
        // Discovery uses a temporary read-only session, not a mounted provider.
        // Walk only the requested path; a server may deny READDIR on its ancestors.
        var directory = await LookupAsync(null, config.ExportPath, ct).ConfigureAwait(false);
        var entries = await ReadDirectoryAsync(directory, ct).ConfigureAwait(false);
        var prefix = config.ExportPath == "/" ? "/" : config.ExportPath + "/";
        return entries.Where(e => e.Attr?.Type == NfsType.Dir && !e.Name.Contains('\\') && e.Name == e.Name.Trim())
            .Select(e => new NfsExport(prefix + e.Name, [])).ToArray();
    }

    public async Task MountDeviceAsync(string exportPath, CancellationToken ct = default)
    {
        var handle = await LookupAsync(null, exportPath, ct).ConfigureAwait(false);
        var attr = await GetAttributesAsync(handle, ct).ConfigureAwait(false);
        if (attr.Type != NfsType.Dir) throw Failure(OpCode.Lookup, NfsV4Status.NotDir);
        _root = handle;
    }

    public Task UnMountDeviceAsync(CancellationToken ct = default)
    {
        _root = null;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => _channel.DisposeAsync();

    private static Op Put(byte[]? handle) => handle is null
        ? new(OpCode.PutRootFh)
        : new(OpCode.Putfh, w => w.Opaque(handle));

    private async Task<byte[]> LookupAsync(byte[]? start, string path, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p == ".." || p.Contains('\0')))
            throw new StorageException(StorageErrorCode.InvalidPath, "NFSv4.1 路径不能包含上级目录或空字符。");
        var handle = start;
        // Bound each COMPOUND to the fore channel's guaranteed operation count.
        foreach (var part in parts.Where(p => p != "."))
        {
            await _channel.CallAsync(ct, Put(handle), new Op(OpCode.Lookup, w => w.Str(part)),
                new Op(OpCode.GetFh, Read: r => handle = r.Opaque(128))).ConfigureAwait(false);
        }
        if (handle is null)
            await _channel.CallAsync(ct, Put(null), new Op(OpCode.GetFh, Read: r => handle = r.Opaque(128))).ConfigureAwait(false);
        return handle!;
    }

    private async Task<(byte[] Directory, string Name)> ParentAsync(string path, CancellationToken ct)
    {
        var slash = path.LastIndexOf('/');
        var name = path[(slash + 1)..];
        if (name is "" or "." or ".." || name.Contains('\0'))
            throw new StorageException(StorageErrorCode.InvalidPath, "无效的 NFSv4.1 文件名。");
        var parent = slash < 0 ? Root : await LookupAsync(Root, path[..slash], ct).ConfigureAwait(false);
        return (parent, name);
    }

    public async Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken ct = default)
    {
        var handle = await LookupAsync(Root, path, ct).ConfigureAwait(false);
        NfsFileSystemStat? stat = null;
        await _channel.CallAsync(ct, Put(handle), new Op(OpCode.GetAttr, Space.Encode, r => stat = ReadSpace(r))).ConfigureAwait(false);
        return stat!;
    }

    private async Task<NfsFattr> GetAttributesAsync(byte[] handle, CancellationToken ct)
    {
        NfsFattr? attr = null;
        await _channel.CallAsync(ct, Put(handle), new Op(OpCode.GetAttr, Node.Encode, r => attr = ReadNode(r))).ConfigureAwait(false);
        return attr ?? throw Failure(OpCode.GetAttr, NfsV4Status.AttrNotSupp);
    }

    public async Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken ct = default) =>
        await GetAttributesAsync(await LookupAsync(Root, path, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    internal async Task<NfsAclDto> GetAclAsync(string path, CancellationToken ct)
    {
        var handle = await LookupAsync(Root, path, ct).ConfigureAwait(false);
        NfsAclDto? result = null;
        await _channel.CallAsync(ct, Put(handle), new Op(OpCode.GetAttr, Permissions.Encode,
            r => result = ReadPermissions(r))).ConfigureAwait(false);
        return result!;
    }

    public async Task<string> ReadLinkAsync(string path, CancellationToken ct = default)
    {
        var handle = await LookupAsync(Root, path, ct).ConfigureAwait(false);
        string? target = null;
        await _channel.CallAsync(ct, Put(handle), new Op(OpCode.ReadLink, Read: r => target = r.Str())).ConfigureAwait(false);
        return target!;
    }

    public async Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken ct = default) =>
        (await ReadDirPlusAsync(path, ct).ConfigureAwait(false)).Select(e => new NfsEntry(e.Name, e.FileId)).ToArray();

    public async Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken ct = default) =>
        await ReadDirectoryAsync(await LookupAsync(Root, path, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    private async Task<List<NfsEntryPlus>> ReadDirectoryAsync(byte[] handle, CancellationToken ct)
    {
        var entries = new List<NfsEntryPlus>();
        var verifier = new byte[8];
        ulong cookie = 0;
        var seen = new HashSet<ulong>();
        var eof = false;
        do
        {
            var before = entries.Count;
            await _channel.CallAsync(ct, Put(handle), new Op(OpCode.ReadDir, w =>
            {
                w.ULong(cookie);
                w.FixedBytes(verifier);
                w.UInt((uint)_channel.ReadSize / 2);
                w.UInt((uint)_channel.ReadSize);
                Nfs41Attributes.Directory.Encode(w);
            }, r =>
            {
                verifier = r.FixedBytes(8);
                while (r.Bool())
                {
                    cookie = r.ULong();
                    Require(cookie > 2 && seen.Add(cookie) && seen.Count <= 1_000_000);
                    var name = r.Str();
                    Require(name is not ("" or "." or "..") && !name.Contains('/') && !name.Contains('\0'));
                    var attr = ReadNode(r);
                    entries.Add(new NfsEntryPlus(name, attr?.FileId ?? 0, attr, null));
                }
                eof = r.Bool();
                Require(eof || entries.Count > before);
            })).ConfigureAwait(false);
        } while (!eof);
        return entries;
    }
}
