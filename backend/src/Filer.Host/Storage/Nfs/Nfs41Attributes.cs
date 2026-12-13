using NfsSharp.Protocol;
using static Filer.Host.Storage.Nfs.Nfs41Channel;
using A = NfsSharp.Protocol.NfsV4Attr;

namespace Filer.Host.Storage.Nfs;

/// <summary>Map only the attributes used by the storage provider, in bitmap order (RFC 8881 §5).</summary>
internal static class Nfs41Attributes
{
    // RFC 5662 §2.2: these attribute positions differ from the experimental
    // constants in NfsSharp.Protocol 1.3 (19 is FILEHANDLE, 51 is TIME_DELTA).
    private const uint Fileid = 20, FilesAvail = 21, FilesFree = 22, FilesTotal = 23;
    private const uint TimeMetadata = 52, TimeModify = 53;

    internal static readonly NfsV4Bitmap Node = NfsV4Bitmap.Of(
        A.Type, A.Size, Fileid, A.Mode, A.Owner, A.OwnerGroup, A.TimeAccess, TimeMetadata, TimeModify);
    internal static readonly NfsV4Bitmap Directory = NfsV4Bitmap.Of(
        A.Type, A.Size, A.RdattrError, Fileid, A.Mode, A.Owner, A.OwnerGroup, A.TimeAccess, TimeMetadata, TimeModify);
    internal static readonly NfsV4Bitmap Space = NfsV4Bitmap.Of(
        FilesAvail, FilesFree, FilesTotal, A.SpaceAvail, A.SpaceFree, A.SpaceTotal);

    internal static NfsV4Bitmap Bitmap(XdrReader r)
    {
        var count = r.UInt();
        Require(count <= 4);
        var masks = new uint[count];
        for (var i = 0; i < count; i++) masks[i] = r.UInt();
        return new NfsV4Bitmap(masks);
    }

    private static XdrReader Values(XdrReader r, NfsV4Bitmap requested, out NfsV4Bitmap actual)
    {
        actual = Bitmap(r);
        var allowed = requested.Masks;
        var words = actual.Masks;
        for (var i = 0; i < words.Length; i++)
            Require((words[i] & ~allowed.ElementAtOrDefault(i)) == 0);
        return new XdrReader(r.Opaque());
    }

    internal static NfsFattr? ReadNode(XdrReader reader)
    {
        var r = Values(reader, Directory, out var attrs);
        var type = attrs.HasAttr(A.Type) ? (NfsType)r.UInt() : NfsType.None;
        var size = attrs.HasAttr(A.Size) ? checked((long)r.ULong()) : 0;
        if (attrs.HasAttr(A.RdattrError) && r.UInt() != 0) return null;
        if (type == NfsType.None || (type == NfsType.Reg && !attrs.HasAttr(A.Size))) return null;
        var id = attrs.HasAttr(Fileid) ? r.ULong() : 0;
        var mode = attrs.HasAttr(A.Mode) ? r.UInt() : uint.MaxValue;
        // Do not invent UID 0 for NFSv4 principals such as "alice@example.org".
        var uid = attrs.HasAttr(A.Owner) && uint.TryParse(r.Str(), out var u) ? u : uint.MaxValue;
        var gid = attrs.HasAttr(A.OwnerGroup) && uint.TryParse(r.Str(), out var g) ? g : uint.MaxValue;
        var atime = attrs.HasAttr(A.TimeAccess) ? ReadTime(r) : null;
        var ctime = attrs.HasAttr(TimeMetadata) ? ReadTime(r) : null;
        var mtime = attrs.HasAttr(TimeModify) ? ReadTime(r) : null;
        Require(r.Remaining == 0);
        return new NfsFattr(type, size, mtime?.ToDateTimeUtc())
        {
            FileId = id, Mode = mode, Uid = uid, Gid = gid,
            AtimeTimestamp = atime, CtimeTimestamp = ctime, MtimeTimestamp = mtime,
        };
    }

    private static NfsTimestamp? ReadTime(XdrReader r)
    {
        var seconds = r.ULong();
        var nanos = r.UInt();
        Require(nanos < 1_000_000_000);
        return seconds <= uint.MaxValue ? new NfsTimestamp((uint)seconds, nanos) : null;
    }

    internal static NfsFileSystemStat ReadSpace(XdrReader reader)
    {
        var r = Values(reader, Space, out var attrs);
        ulong Read(uint attr) => attrs.HasAttr(attr) ? r.ULong() : 0;
        var availableFiles = Read(FilesAvail);
        var freeFiles = Read(FilesFree);
        var totalFiles = Read(FilesTotal);
        var available = Read(A.SpaceAvail);
        var free = Read(A.SpaceFree);
        var total = Read(A.SpaceTotal);
        Require(r.Remaining == 0);
        return new NfsFileSystemStat(total, free, available, totalFiles, freeFiles, availableFiles, TimeSpan.Zero);
    }

    internal static readonly NfsV4Bitmap Permissions = NfsV4Bitmap.Of(A.Acl, A.Owner, A.OwnerGroup);

    internal static NfsAclDto ReadPermissions(XdrReader reader)
    {
        var r = Values(reader, Permissions, out var attrs);
        List<NfsAceDto>? entries = null;
        if (attrs.HasAttr(A.Acl))
        {
            var count = r.UInt();
            Require(count <= 4096);
            entries = new List<NfsAceDto>((int)count);
            for (var i = 0; i < count; i++)
                entries.Add(new NfsAceDto(r.UInt(), r.UInt(), r.UInt(), r.Str()));
        }
        var owner = attrs.HasAttr(A.Owner) ? r.Str() : null;
        var group = attrs.HasAttr(A.OwnerGroup) ? r.Str() : null;
        Require(r.Remaining == 0);
        return new NfsAclDto(owner, group, entries);
    }

    internal static void WriteMode(XdrWriter writer, uint mode)
    {
        NfsV4Bitmap.Of(A.Mode).Encode(writer);
        var values = new XdrWriter();
        values.UInt(mode & 0xfff);
        writer.Opaque(values.ToArray());
    }

    internal static void WriteHandleGuard(XdrWriter writer, byte[] handle)
    {
        NfsV4Bitmap.Of(19).Encode(writer); // FATTR4_FILEHANDLE (RFC 8881 §18.31)
        var values = new XdrWriter();
        values.Opaque(handle);
        writer.Opaque(values.ToArray());
    }

    internal static void WriteTruncate(XdrWriter writer, int? mode)
    {
        var attrs = mode.HasValue ? NfsV4Bitmap.Of(A.Size, A.Mode) : NfsV4Bitmap.Of(A.Size);
        attrs.Encode(writer);
        var values = new XdrWriter();
        values.ULong(0);
        if (mode.HasValue) values.UInt((uint)mode.Value);
        writer.Opaque(values.ToArray());
    }

    internal static void WriteGuard(XdrWriter writer, NfsTimestamp time)
    {
        NfsV4Bitmap.Of(TimeMetadata).Encode(writer);
        var values = new XdrWriter();
        values.ULong(time.Seconds);
        values.UInt(time.Nanoseconds);
        writer.Opaque(values.ToArray());
    }
}
