using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Filer.Host.Updates;

namespace Filer.Host.Tests;

public sealed class SignedMachineReleaseTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Installer = "Filer installer fixture"u8.ToArray();

    private static Dictionary<string, object> Metadata(string version = "1.4.0", string channel = "stable") => new()
    {
        ["format"] = SignedMachineRelease.Format,
        ["channel"] = channel,
        ["version"] = version,
        ["sequence"] = 42,
        ["issued_at"] = "2026-12-13T00:00:00Z",
        ["expires_at"] = "2026-12-21T00:00:00Z",
        ["installer"] = $"Filer-{version}-win-x64-setup.exe",
        ["size"] = Installer.Length,
        ["sha256"] = Convert.ToHexString(SHA256.HashData(Installer)).ToLowerInvariant(),
    };

    private static byte[] Sign(RSA signer, byte[] data) =>
        signer.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);

    [Fact]
    public async Task ValidIndependentSignatureBindsExactInstallerBytes()
    {
        using var signer = RSA.Create(3072);
        var data = JsonSerializer.SerializeToUtf8Bytes(Metadata());
        var release = SignedMachineRelease.Verify(data, Sign(signer, data), signer.ExportSubjectPublicKeyInfoPem(), "stable", 41, Now);
        Assert.True(release.AllowsUpgradeFrom(new SemanticVersion(1, 3, 1)));
        Assert.False(release.AllowsUpgradeFrom(new SemanticVersion(1, 4, 0)));
        await release.VerifyInstallerAsync(new MemoryStream(Installer, writable: false));

        var altered = (byte[])Installer.Clone();
        altered[0] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => release.VerifyInstallerAsync(new MemoryStream(altered)));
        await Assert.ThrowsAsync<InvalidDataException>(() => release.VerifyInstallerAsync(new MemoryStream([])));
    }

    [Fact]
    public void MirrorCannotSubstituteMetadataOrChooseItsOwnSigningKey()
    {
        using var signer = RSA.Create(3072);
        using var other = RSA.Create(3072);
        var data = JsonSerializer.SerializeToUtf8Bytes(Metadata());
        var key = signer.ExportSubjectPublicKeyInfoPem();
        var signature = Sign(signer, data);
        var altered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data).Replace("1.4.0", "1.4.1"));
        Assert.Throws<InvalidDataException>(() => SignedMachineRelease.Verify(altered, signature, key, "stable", 0, Now));
        Assert.Throws<InvalidDataException>(() => SignedMachineRelease.Verify(data, Sign(other, data), key, "stable", 0, Now));

        var duplicate = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data).Insert(1, "\"sequence\":43,"));
        Assert.Throws<InvalidDataException>(() => SignedMachineRelease.Verify(duplicate, Sign(signer, duplicate), key, "stable", 0, Now));
        Assert.Throws<InvalidDataException>(() => SignedMachineRelease.Verify(data, signature, key, "stable", 42, Now));
        Assert.Throws<InvalidDataException>(() => SignedMachineRelease.Verify(data, signature, key, "preview", 0, Now));
        Assert.Throws<InvalidDataException>(() => SignedMachineRelease.Verify(data, signature, key, "stable", 0, Now.AddDays(15)));
    }

    [Theory]
    [InlineData("1.4.0-pre.g012345")]
    [InlineData("1.4.0-release.g0123456789ab")]
    public void AtomicEnvelopeBindsPreviewAndRejectsAmbiguousOrStaleData(string version)
    {
        using var signer = RSA.Create(3072);
        var key = signer.ExportSubjectPublicKeyInfoPem();
        var manifest = Encoding.ASCII.GetBytes(JsonSerializer.Serialize(Metadata(version, "preview")) + "\n");
        var signature = Sign(signer, manifest);
        var envelope = "{\"manifest\":\"" + Convert.ToBase64String(manifest) +
            "\",\"signature\":\"" + Convert.ToBase64String(signature) + "\"}\n";
        SignedMachineRelease Read(string json, string channel = "preview", long sequence = 41) =>
            SignedMachineRelease.VerifyEnvelope(Encoding.ASCII.GetBytes(json), key, channel, sequence, Now);

        var release = Read(envelope);
        Assert.Equal(version, release.Version);
        Assert.True(release.AllowsUpgradeFrom(new SemanticVersion(1, 4, 0, "release.gffffffffffff")));
        Assert.False(release.AllowsUpgradeFrom(new SemanticVersion(1, 4, 0)));
        Assert.False(release.AllowsUpgradeFrom(new SemanticVersion(1, 4, 0, version.Split('-', 2)[1])));
        Assert.Throws<InvalidDataException>(() => Read(envelope, "stable"));
        Assert.Throws<InvalidDataException>(() => Read(envelope, sequence: 42));
        Assert.Throws<InvalidDataException>(() => Read(envelope.Insert(1, "\"manifest\":\"\", ")));
        Assert.Throws<InvalidDataException>(() => Read(envelope.Insert(1, "\"url\":\"untrusted\",")));
        Assert.Throws<InvalidDataException>(() => Read(envelope.Insert(13, " ")));
        Assert.Throws<InvalidDataException>(() => Read("{\"manifest\":\"bad!\",\"signature\":\"\"}\n"));
        Assert.Throws<InvalidDataException>(() => Read(new string(' ', SignedMachineRelease.MaxEnvelopeBytes + 1)));
    }

    [Theory]
    [InlineData("installer", "../Filer-1.4.0-win-x64-setup.exe")]
    [InlineData("version", "1.03.2")]
    [InlineData("version", "1.3.2")]
    [InlineData("issued_at", "2026-12-14T03:00:00Z")]
    [InlineData("expires_at", "2027-02-14T00:00:00Z")]
    [InlineData("sha256", "not-a-hash")]
    public void RejectsInvalidMetadataEvenIfCorrectlySigned(string field, string value)
    {
        using var signer = RSA.Create(3072);
        var metadata = Metadata();
        metadata[field] = value;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(metadata);
        Assert.Throws<InvalidDataException>(() =>
            SignedMachineRelease.Verify(bytes, Sign(signer, bytes), signer.ExportSubjectPublicKeyInfoPem(), "stable", 0, Now));
    }
}
