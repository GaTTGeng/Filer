using System.Buffers.Binary;
using Filer.Host.Updates;
using Xunit;

namespace Filer.Host.Tests;

public sealed class MachineUpdateProtocolTests
{
    [Fact]
    public async Task FrameRoundTripsAControlRequestAndLeavesTheInstallerBytesUnread()
    {
        var request = new MachineUpdateRequest("prepare", "1.4.0-release.g0123456789ab");
        using var pipe = new MemoryStream();
        await MachineUpdateProtocol.SendAsync(pipe, request, CancellationToken.None);
        pipe.Write(new byte[] { 7, 8, 9 });
        pipe.Position = 0;
        Assert.Equal(request, await MachineUpdateProtocol.ReadAsync<MachineUpdateRequest>(pipe, CancellationToken.None));
        Assert.Equal(7, pipe.ReadByte());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1025)]
    [InlineData(int.MaxValue)]
    public async Task ControlFrameRejectsInvalidSizesWithoutReadingOrAllocatingThePayload(int size)
    {
        var frame = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, size);
        using var pipe = new MemoryStream(frame);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => MachineUpdateProtocol.ReadAsync<MachineUpdateRequest>(pipe, CancellationToken.None));
    }
}
