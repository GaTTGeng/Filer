using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Filer.Host.Updates;

/// <summary>Verifies Filer release authorization independently of the transport and of the checksum file.</summary>
internal sealed record SignedMachineRelease(string Version, string Channel, long Sequence,
    DateTimeOffset ExpiresAtUtc, string Installer, long Size, string Sha256)
{
    internal const string Format = "filer-machine-update-v1";
    internal const int MaxEnvelopeBytes = 32 * 1024;
    internal const int MaxMetadataBytes = 16 * 1024;
    internal const long MaxPackageBytes = 1024L * 1024 * 1024;
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(30);

    // The mirror publishes a single atomic envelope; only the manifest contains
    // release identity. URL and trust anchor are never supplied by this envelope.
    internal static SignedMachineRelease VerifyEnvelope(ReadOnlySpan<byte> envelope, string trustedPublicKeyPem,
        string authorizedChannel, long priorSequence, DateTimeOffset now)
    {
        if (envelope.Length is 0 or > MaxEnvelopeBytes)
            throw new InvalidDataException("Invalid machine authorization envelope size.");
        try
        {
            using var doc = JsonDocument.Parse(envelope.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
            var root = doc.RootElement;
            var manifest = root.GetProperty("manifest").GetBytesFromBase64();
            var signature = root.GetProperty("signature").GetBytesFromBase64();
            var canonical = "{\"manifest\":\"" + Convert.ToBase64String(manifest) +
                "\",\"signature\":\"" + Convert.ToBase64String(signature) + "\"}\n";
            if (!envelope.SequenceEqual(Encoding.ASCII.GetBytes(canonical)))
                throw new InvalidDataException("Noncanonical machine authorization envelope.");
            return Verify(manifest, signature, trustedPublicKeyPem, authorizedChannel, priorSequence, now);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("Invalid machine authorization envelope.", ex);
        }
    }

    // In production the public key and the prior sequence must come from administrator-protected
    // configuration/state, never from the downloaded release or the initiating desktop process.
    internal static SignedMachineRelease Verify(ReadOnlySpan<byte> metadata, ReadOnlySpan<byte> signature,
        string trustedPublicKeyPem, string authorizedChannel, long priorSequence, DateTimeOffset now)
    {
        if (metadata.Length is 0 or > MaxMetadataBytes || signature.Length is < 384 or > 1024 ||
            authorizedChannel is not ("stable" or "preview") || priorSequence < 0 ||
            !trustedPublicKeyPem.StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid signed update input.");

        using var key = RSA.Create();
        try
        {
            key.ImportFromPem(trustedPublicKeyPem);
            if (key.KeySize is < 3072 or > 8192 || signature.Length != key.KeySize / 8 ||
                !key.VerifyData(metadata, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new InvalidDataException("Update signature does not match the trusted Filer release key.");
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new InvalidDataException("Invalid Filer release key or signature.", ex);
        }

        try
        {
            using var doc = JsonDocument.Parse(metadata.ToArray(), new JsonDocumentOptions { MaxDepth = 2 });
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in doc.RootElement.EnumerateObject())
                if (!fields.TryAdd(property.Name, property.Value))
                    throw new InvalidDataException("Duplicate signed update field.");

            if (fields.Count != 9 || fields["format"].GetString() != Format ||
                fields["channel"].GetString() != authorizedChannel)
                throw new InvalidDataException("Unexpected signed update format or channel.");

            var version = fields["version"].GetString();
            if (!RestartLayout.ValidVersion(version) || !SemanticVersion.TryParse(version, out var semver) ||
                semver.ToString() != version || (authorizedChannel == "preview") != semver.IsPrerelease ||
                new SemanticVersion(semver.Major, semver.Minor, semver.Patch) < new SemanticVersion(1, 4, 0))
                throw new InvalidDataException("Invalid signed update version.");

            var sequence = fields["sequence"].GetInt64();
            if (sequence <= priorSequence)
                throw new InvalidDataException("Signed update is older than or equal to the accepted sequence.");

            if (!ParseUtc(fields["issued_at"].GetString(), out var issued) ||
                !ParseUtc(fields["expires_at"].GetString(), out var expires) ||
                issued > now.AddMinutes(10) || expires <= now ||
                expires <= issued || expires - issued > MaxLifetime)
                throw new InvalidDataException("Signed update is expired or outside the expected time window.");

            var name = fields["installer"].GetString();
            var size = fields["size"].GetInt64();
            var hash = fields["sha256"].GetString();
            if (name != $"Filer-{version}-win-x64-setup.exe" || size is <= 0 or > MaxPackageBytes ||
                hash is not { Length: 64 } || hash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new InvalidDataException("Invalid signed installer metadata.");

            return new SignedMachineRelease(version!, authorizedChannel, sequence, expires, name, size, hash);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("Invalid signed update metadata.", ex);
        }
    }

    internal bool AllowsUpgradeFrom(SemanticVersion installed)
    {
        if (!SemanticVersion.TryParse(Version, out var candidate) || candidate == installed)
            return false;
        var installedBase = new SemanticVersion(installed.Major, installed.Minor, installed.Patch);
        var candidateBase = new SemanticVersion(candidate.Major, candidate.Minor, candidate.Patch);
        return Channel == "preview" && installed.IsPrerelease ? candidateBase >= installedBase : candidate > installed;
    }

    internal async Task VerifyInstallerAsync(Stream installer, CancellationToken cancellationToken = default)
    {
        if (!installer.CanRead || !installer.CanSeek || installer.Position != 0 || installer.Length != Size)
            throw new InvalidDataException("Installer size does not match the signed Filer release.");

        var actual = await SHA256.HashDataAsync(installer, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(Sha256), actual))
            throw new InvalidDataException("Installer bytes do not match the signed Filer release.");
    }

    private static bool ParseUtc(string? value, out DateTimeOffset time) =>
        DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
}
