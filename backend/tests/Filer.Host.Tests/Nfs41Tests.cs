using System.Net.Sockets;
using Filer.Host.Storage;
using Filer.Host.Storage.Nfs;
using NfsSharp.Protocol;

namespace Filer.Host.Tests;

public sealed class Nfs41Tests
{
    private static NfsMountConfigDto Direct => new()
    {
        Host = "test.invalid", Protocol = "NFSv4.1", Port = 3049, PortmapPort = -1, ExportPath = "/archive",
    };

    [Fact]
    public async Task SelectsDirectSession_IgnoresPortmap_AndPreservesDistinctVolumeIds()
    {
        var config = NfsConfigValidator.NormalizeAndValidate(Direct, true);
        Assert.Equal(3049, config.Port);
        Assert.Equal(NfsConfigValidator.Protocol41, config.Protocol);
        Assert.False(config.DirectoryCache);
        await using var session = new NfsSharpClientFactory().CreateSession(config);
        Assert.IsType<Nfs41Session>(session);
        Assert.False(session.IsConnected);
        var v3 = config with { Protocol = NfsConfigValidator.DefaultProtocol, Port = 2049 };
        var v41 = config with { Port = 2049 };
        Assert.NotEqual(NfsVolumeManager.BuildDeterministicVolumeId(v3), NfsVolumeManager.BuildDeterministicVolumeId(v41));
        Assert.NotEqual(NfsVolumeManager.BuildDeterministicVolumeId(config), NfsVolumeManager.BuildDeterministicVolumeId(v41));
        Assert.Throws<StorageException>(() => NfsConfigValidator.NormalizeAndValidate(config with { PrivilegedSourcePort = true }, true));
        Assert.Throws<StorageException>(() => NfsConfigValidator.NormalizeAndValidate(config with { ExportPath = "/a/../b" }, true));
        Assert.Throws<StorageException>(() => NfsConfigValidator.NormalizeAndValidate(config with { AuthMode = "RPCSEC_GSS" }, true));
    }

    [Fact]
    public void DirectConnectionErrors_DoNotRecommendV3Services()
    {
        var context = StorageErrorContext.FromNfsConfig(NfsConfigValidator.NormalizeAndValidate(Direct, true), "mount");
        foreach (var ex in new Exception[] { new SocketException((int)SocketError.ConnectionRefused), new TimeoutException() })
        {
            var mapped = StorageErrorMapper.FromException(ex, context: context);
            Assert.Contains("3049", mapped.Message);
            Assert.DoesNotContain("Portmap", mapped.Message);
            Assert.DoesNotContain("mountd", mapped.Message);
            Assert.True(mapped.Retryable);
        }
        var denied = StorageErrorMapper.FromException(new NfsException("denied", NfsV4Status.WrongSec), context: context);
        Assert.Equal(StorageErrorCode.PermissionDenied, denied.ErrorCode);
    }

    [Fact]
    public async Task ReassemblesFragmentsAndRejectsExcessiveRecordLength()
    {
        using var fragments = new MemoryStream([0, 0, 0, 2, 1, 2, 128, 0, 0, 2, 3, 4]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await Nfs41Channel.ReadRecordAsync(fragments, default));
        using var oversized = new MemoryStream([128, 4, 0, 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Nfs41Channel.ReadRecordAsync(oversized, default));
    }

    [Fact]
    public void OverwriteGuardsTheFilehandle_AndDoesNotResetModeByDefault()
    {
        byte[] handle = [9, 7, 2, 0, 1];
        var request = new XdrWriter();
        Nfs41Attributes.WriteHandleGuard(request, handle);
        Nfs41Attributes.WriteTruncate(request, null);
        var reader = new XdrReader(request.ToArray());
        Assert.True(Nfs41Attributes.Bitmap(reader).HasAttr(19)); // filehandle, not fileid
        var guard = new XdrReader(reader.Opaque());
        Assert.Equal(handle, guard.Opaque());
        Assert.Equal(0, guard.Remaining);
        var update = Nfs41Attributes.Bitmap(reader);
        Assert.True(update.HasAttr(NfsV4Attr.Size));
        Assert.False(update.HasAttr(NfsV4Attr.Mode));
        Assert.Equal(new byte[8], reader.Opaque());
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void AclPreservesPrincipalNamesAndOrderedAllowDenyEntries()
    {
        var attrs = new XdrWriter();
        NfsV4Bitmap.Of(12, 36, 37).Encode(attrs);
        var values = new XdrWriter();
        values.UInt(2);
        foreach (var type in new uint[] { 1, 0 })
        {
            values.UInt(type);
            values.UInt(0);
            values.UInt(3);
            values.Str("OWNER@");
        }
        values.Str("name@example.org");
        values.Str("team@example.org");
        attrs.Opaque(values.ToArray());
        var acl = Nfs41Attributes.ReadPermissions(new XdrReader(attrs.ToArray()));
        Assert.Equal("name@example.org", acl.Owner);
        Assert.Equal("team@example.org", acl.Group);
        Assert.Equal([new NfsAceDto(1, 0, 3, "OWNER@"), new NfsAceDto(0, 0, 3, "OWNER@")], acl.Entries);
    }
}
