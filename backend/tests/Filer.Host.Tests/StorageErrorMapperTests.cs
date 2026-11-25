using System.Net.Sockets;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;

namespace Filer.Host.Tests;

public sealed class StorageErrorMapperTests
{
    [Theory]
    [InlineData(StorageErrorCode.Unknown, "UNKNOWN", RpcErrorCodes.InternalError, false)]
    [InlineData(StorageErrorCode.InvalidPath, "INVALID_PATH", RpcErrorCodes.InvalidParams, false)]
    [InlineData(StorageErrorCode.VolumeNotFound, "VOLUME_NOT_FOUND", RpcErrorCodes.VolumeNotFound, false)]
    [InlineData(StorageErrorCode.VolumeAlreadyRegistered, "VOLUME_ALREADY_REGISTERED", RpcErrorCodes.VolumeAlreadyRegistered, false)]
    [InlineData(StorageErrorCode.VolumeNotMounted, "VOLUME_NOT_MOUNTED", RpcErrorCodes.VolumeNotMounted, false)]
    [InlineData(StorageErrorCode.PathNotFound, "PATH_NOT_FOUND", RpcErrorCodes.PathNotFound, false)]
    [InlineData(StorageErrorCode.PermissionDenied, "PERMISSION_DENIED", RpcErrorCodes.PermissionDenied, false)]
    [InlineData(StorageErrorCode.ReadOnlyVolume, "READ_ONLY_VOLUME", RpcErrorCodes.ReadOnlyVolume, false)]
    [InlineData(StorageErrorCode.AlreadyExists, "ALREADY_EXISTS", RpcErrorCodes.AlreadyExists, false)]
    [InlineData(StorageErrorCode.NotADirectory, "NOT_A_DIRECTORY", RpcErrorCodes.NotADirectory, false)]
    [InlineData(StorageErrorCode.IsADirectory, "IS_A_DIRECTORY", RpcErrorCodes.IsADirectory, false)]
    [InlineData(StorageErrorCode.DirectoryNotEmpty, "DIRECTORY_NOT_EMPTY", RpcErrorCodes.DirectoryNotEmpty, false)]
    [InlineData(StorageErrorCode.InvalidOperation, "INVALID_OPERATION", RpcErrorCodes.InvalidOperation, false)]
    [InlineData(StorageErrorCode.UnsupportedOperation, "UNSUPPORTED_OPERATION", RpcErrorCodes.UnsupportedOperation, false)]
    [InlineData(StorageErrorCode.InsufficientSpace, "INSUFFICIENT_SPACE", RpcErrorCodes.InsufficientSpace, false)]
    [InlineData(StorageErrorCode.NetworkTimeout, "NETWORK_TIMEOUT", RpcErrorCodes.NetworkTimeout, true)]
    [InlineData(StorageErrorCode.NetworkUnreachable, "NETWORK_UNREACHABLE", RpcErrorCodes.NetworkUnreachable, true)]
    [InlineData(StorageErrorCode.Cancelled, "CANCELLED", RpcErrorCodes.Cancelled, false)]
    [InlineData(StorageErrorCode.IoError, "IO_ERROR", RpcErrorCodes.IoError, false)]
    public void ErrorCode_MapsToExpectedJsonStringRpcCodeAndRetryability(
        StorageErrorCode code,
        string expectedJsonString,
        int expectedRpcCode,
        bool expectedRetryable)
    {
        var serialized = JsonSerializer.Serialize(code, BridgeJsonOptions.Default);
        Assert.Equal($"\"{expectedJsonString}\"", serialized);
        Assert.Equal(expectedRpcCode, StorageErrorMapper.GetRpcCode(code));
        Assert.Equal(expectedRetryable, StorageErrorMapper.IsRetryable(code));
    }

    [Fact]
    public void FromException_MapsStandardDotNetExceptionsToStorageErrorCodes()
    {
        AssertMapped(new FileNotFoundException("missing"), StorageErrorCode.PathNotFound, false);
        AssertMapped(new DirectoryNotFoundException("missing dir"), StorageErrorCode.PathNotFound, false);
        AssertMapped(new UnauthorizedAccessException("denied"), StorageErrorCode.PermissionDenied, false);
        AssertMapped(new TimeoutException("timed out"), StorageErrorCode.NetworkTimeout, true);
        AssertMapped(new OperationCanceledException(), StorageErrorCode.Cancelled, false);
        AssertMapped(new SocketException((int)SocketError.TimedOut), StorageErrorCode.NetworkTimeout, true);
        AssertMapped(new SocketException((int)SocketError.HostUnreachable), StorageErrorCode.NetworkUnreachable, true);
        AssertMapped(new NotSupportedException("not supported"), StorageErrorCode.UnsupportedOperation, false);
        AssertMapped(new ArgumentException("bad arg"), StorageErrorCode.InvalidPath, false);
        AssertMapped(new IOException("File already exists"), StorageErrorCode.AlreadyExists, false);
        AssertMapped(new IOException("No space left on device"), StorageErrorCode.InsufficientSpace, false);
        AssertMapped(new IOException("Directory is not empty"), StorageErrorCode.DirectoryNotEmpty, false);
        AssertMapped(new IOException("Read-only file system"), StorageErrorCode.ReadOnlyVolume, false);
        AssertMapped(new IOException("Generic disk read error"), StorageErrorCode.IoError, false);
    }

    [Fact]
    public void FromException_PreservesExistingStorageException()
    {
        var original = new StorageException(
            StorageErrorCode.ReadOnlyVolume,
            "Mounted read-only",
            "vol-nfs-ro",
            "/etc/fstab");

        var mapped = StorageErrorMapper.FromException(original, "ignored", "/ignored");
        Assert.Same(original, mapped);
    }

    private static void AssertMapped(Exception ex, StorageErrorCode expectedCode, bool expectedRetryable)
    {
        var mapped = StorageErrorMapper.FromException(ex, "vol-test", "/a/b");
        Assert.Equal(expectedCode, mapped.ErrorCode);
        Assert.Equal(StorageErrorMapper.GetRpcCode(expectedCode), mapped.RpcCode);
        Assert.Equal(expectedRetryable, mapped.Retryable);
        Assert.Equal("vol-test", mapped.VolumeId);
        Assert.Equal("/a/b", mapped.Path);
    }
}
