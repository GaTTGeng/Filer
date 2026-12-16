using System.Text.Json;
using System.Text.RegularExpressions;
using Filer.Host.Config;
using Filer.Host.Transfer;

namespace Filer.Host.Updates;

public sealed partial class AppUpdateService
{
    private readonly TransferManager? _transfers;
    private CancellationTokenSource _channelLifetime = new();
    private bool _installing;

    public UpdatePreferencesDto UpdatePreferences(UpdatePreferencesPatchDto patch)
    {
        if (patch.PreviewEnabled is null)
        {
            return _configStore.UpdateUpdatePreferences(patch);
        }

        CancellationTokenSource previous;
        UpdatePreferencesDto saved;
        lock (_stateGate)
        {
            if (_installing)
            {
                throw new InvalidOperationException("安装程序已启动，暂时不能切换更新通道。");
            }

            saved = _configStore.UpdateUpdatePreferences(patch);
            previous = _channelLifetime;
            _channelLifetime = new();
            _lastCheck = null;
            _lastCheckEndpointUrl = null;
            _verifiedInstallerPath = null;
            _verifiedInstallerVersion = null;
            _verifiedInstallerSha256 = null;
            _progress = new();
        }

        // Cancel outside the lock: callbacks can synchronously re-enter the updater.
        previous.Cancel();
        previous.Dispose();
        return saved;
    }

    private CancellationTokenSource BeginOperation(CancellationToken ct, out CancellationToken channel)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            channel = _channelLifetime.Token;
            return CancellationTokenSource.CreateLinkedTokenSource(ct, channel);
        }
    }

    private void RequireCurrentChannel(CancellationToken channel)
    {
        // Called under _stateGate. A token also distinguishes OFF → ON → OFF from no change.
        if (_disposed || channel != _channelLifetime.Token)
        {
            throw new OperationCanceledException("更新通道已切换。", channel);
        }
    }

    private static string PreviewEndpoint(string stable)
    {
        const string suffix = "/releases/latest";
        if (stable == DefaultGitHubLatestReleaseUrl)
        {
            return stable[..^"/latest".Length] + "?per_page=100";
        }

        if (!stable.EndsWith(suffix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("未配置独立的预览版更新源。");
        }

        return stable[..^suffix.Length] + "/preview" + suffix;
    }

    private static EndpointProbeResult SelectPreview(JsonElement json, Uri endpoint, SemanticVersion current)
    {
        var releases = json.ValueKind == JsonValueKind.Array
            ? json.Deserialize<GitHubReleaseDto[]>(GitHubJsonOptions) ?? []
            : [json.Deserialize<GitHubReleaseDto>(GitHubJsonOptions)!];

        var latest = releases
            .Where(dto => dto is not null && IsBoundPreview(dto, endpoint) &&
                SemanticVersion.TryParse(dto.TagName, out var candidate) && CanUsePreview(current, candidate))
            .OrderByDescending(dto => dto.PublishedAt)
            .ThenByDescending(dto => dto.Id)
            .FirstOrDefault();

        if (latest is null || !SemanticVersion.TryParse(latest.TagName, out var version))
        {
            return EndpointProbeResult.DraftOrPrerelease();
        }

        return EndpointProbeResult.Succeeded(BuildReleaseInfo(latest, version), version);
    }

    private static bool CanUsePreview(SemanticVersion current, SemanticVersion candidate)
    {
        var currentBase = new SemanticVersion(current.Major, current.Minor, current.Patch);
        var candidateBase = new SemanticVersion(candidate.Major, candidate.Minor, candidate.Patch);
        // A preview of an already installed stable version does not replace that stable version.
        return current.IsPrerelease ? candidateBase >= currentBase : candidateBase > currentBase;
    }

    private static bool IsBoundPreview(GitHubReleaseDto dto, Uri endpoint)
    {
        if (dto.Draft || !dto.Prerelease || dto.PublishedAt is null || dto.Id <= 0 ||
            dto.Assets is null || dto.TargetCommitish is not { } sha ||
            !Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z") ||
            !SemanticVersion.TryParse(dto.TagName, out var version) ||
            dto.TagName != $"v{version}" || version.Prerelease != "release.g" + sha[..12])
        {
            return false;
        }

        // Do not let an unbound installer or cross-channel SHA256SUMS file enter the cache.
        var root = endpoint.Host == "api.github.com"
            ? $"https://github.com/{DefaultRepositoryOwner}/{DefaultRepositoryName}"
            : endpoint.GetLeftPart(UriPartial.Path).Split("/releases/", StringSplitOptions.None)[0];
        var assetRoot = $"{root}/releases/download/{dto.TagName}/";
        var expected = $"Filer-{version}-win-x64-setup.exe";
        return dto.Assets.Count(a => a.Name == expected) == 1 &&
               dto.Assets.Count(a => a.Name == "SHA256SUMS.txt") == 1 &&
               dto.Assets.All(a => a.Name is not null && a.Size > 0 &&
                   a.BrowserDownloadUrl == assetRoot + a.Name &&
                   (a.Name == expected || a.Name == "SHA256SUMS.txt" ||
                    a.Name == $"Filer-{version}-win-x64-portable.zip"));
    }

    private static EndpointProbeResult SelectFirstStable(
        JsonElement json, DateTimeOffset cutoff, SemanticVersion current, string? authorizedVersion)
    {
        var releases = json.Deserialize<GitHubReleaseDto[]>(GitHubJsonOptions) ?? [];
        foreach (var dto in releases.Where(r => r is { Draft: false, Prerelease: false } && r.PublishedAt > cutoff)
                     .OrderBy(r => r.PublishedAt).ThenBy(r => r.Id))
        {
            if (!SemanticVersion.TryParse(dto.TagName, out var version) || version.IsPrerelease ||
                (authorizedVersion is not null && $"v{authorizedVersion}" != dto.TagName) ||
                (!current.IsPrerelease && version <= current))
            {
                continue;
            }

            var release = BuildReleaseInfo(dto, version);
            if (release.InstallerAsset?.Name == $"Filer-{version}-win-x64-setup.exe" &&
                release.ChecksumsAsset is not null &&
                IsHttpsUri(release.InstallerAsset.DownloadUrl, out _) && IsHttpsUri(release.ChecksumsAsset.DownloadUrl, out _))
            {
                return EndpointProbeResult.Succeeded(release, version);
            }
        }
        return EndpointProbeResult.DraftOrPrerelease();
    }

    internal async Task<EndpointProbeResult> ProbeStableReturnAsync(
        string stable, DateTimeOffset cutoff, SemanticVersion current, CancellationToken ct,
        string? authorizedVersion = null)
    {
        // A device may have been offline for several releases. /latest alone would skip the first one.
        if (stable.EndsWith("/releases/latest", StringComparison.Ordinal))
        {
            var github = stable == DefaultGitHubLatestReleaseUrl;
            var root = stable[..^"/latest".Length];
            var best = EndpointProbeResult.DraftOrPrerelease();
            for (var page = 1; page <= 20; page++)
            {
                // Never follow a URL supplied in the Link header; use the original trusted origin.
                var url = github ? $"{root}?per_page=100&page={page}" : $"{root}/history";
                var candidate = await ProbeEndpointReleaseAsync(url, current, ct, stableCutoff: cutoff, authorizedVersion: authorizedVersion)
                    .ConfigureAwait(false);
                if (candidate.Error is not null)
                {
                    if (page == 1) break; // Older mirrors may not expose a history feed.
                    return candidate;
                }

                // An authorized release is unique; do not let another release or page hide it.
                if (authorizedVersion is not null && candidate.Release is not null) return candidate;

                if (candidate.Release is { } release &&
                    (best.Release is null || release.PublishedAtUtc < best.Release.PublishedAtUtc ||
                     (release.PublishedAtUtc == best.Release.PublishedAtUtc && release.ReleaseId < best.Release.ReleaseId)))
                {
                    best = candidate;
                }
                if (!github || !candidate.HasNextPage)
                {
                    return best;
                }
                if (page == 20) return EndpointProbeResult.Failed("更新历史分页过多，未能确认首个适用正式版。");
            }
        }
        return await ProbeEndpointReleaseAsync(stable, current, ct).ConfigureAwait(false);
    }

    private async Task<UpdateCheckResult> CheckChannelAsync(
        UpdatePreferencesDto preferences,
        SemanticVersion current,
        UpdateInstallationInfo installation,
        bool includeSkipped,
        CancellationToken channel,
        CancellationToken ct,
        string? machineCandidate = null)
    {
        var preview = preferences.PreviewEnabled;
        var probes = await Task.WhenAll(_latestReleaseUrls.Select(async stable =>
        {
            var probe = preview
                ? machineCandidate is null
                    ? await ProbeEndpointReleaseAsync(PreviewEndpoint(stable), current, ct, preview: true).ConfigureAwait(false)
                    : await ProbeMachineReleaseAsync(stable, machineCandidate, current, ct).ConfigureAwait(false)
                : await ProbeStableReturnAsync(stable, preferences.StableReturnAfterUtc!.Value, current, ct,
                    authorizedVersion: machineCandidate).ConfigureAwait(false);
            return (stable, probe);
        })).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Check both feeds: a stale mirror must not hide a newer publication.
        var candidates = probes.Where(x => x.probe.Release is { PublishedAtUtc: not null,
            InstallerAsset: not null, ChecksumsAsset: not null } &&
            (machineCandidate is null || x.probe.Release.Version == machineCandidate));
        var selected = preview
            ? candidates.OrderByDescending(x => x.probe.Release!.PublishedAtUtc)
                .ThenByDescending(x => x.probe.Release!.ReleaseId).FirstOrDefault()
            : candidates.Where(x => x.probe.Release!.PublishedAtUtc > preferences.StableReturnAfterUtc &&
                    (current.IsPrerelease || x.probe.ParsedVersion > current))
                .OrderBy(x => x.probe.Release!.PublishedAtUtc).ThenBy(x => x.probe.Release!.ReleaseId).FirstOrDefault();

        var release = selected.probe.Release;
        var installedVersion = current.ToString();
        // One feed may still describe the running preview while another offers an update.
        // Record only trusted candidates for the running version, not what we may install.
        var runningPreview = preview && current.IsPrerelease
            ? candidates.Where(x => x.probe.Release!.Version == installedVersion)
                .Select(x => x.probe.Release!)
                .OrderByDescending(r => r.PublishedAtUtc).ThenByDescending(r => r.ReleaseId).FirstOrDefault()
            : null;
        string? error = null;
        if (release is null)
        {
            if (probes.All(x => x.probe.Error is not null))
            {
                error = "无法连接到更新源，请检查网络连接后重试。";
            }
            else if (preview)
            {
                error = "暂无可用的预览版，请稍后重试。";
            }
        }

        var now = DateTimeOffset.UtcNow;
        lock (_stateGate)
        {
            RequireCurrentChannel(channel);
            // Another check may have observed the installed preview while our probes were in flight.
            var latest = preferences;
            if (error is null)
            {
                latest = RecordLastChecked(now, runningPreview) ?? preferences;
            }

            var skipped = preview && !includeSkipped && release is not null && latest.SkippedVersion == release.Version;
            var newer = release is not null && release.Version != installedVersion &&
                        (!preview || !current.IsPrerelease || latest.PreviewPublishedAtUtc is null ||
                         release.PublishedAtUtc > latest.PreviewPublishedAtUtc ||
                         (release.PublishedAtUtc == latest.PreviewPublishedAtUtc &&
                          release.ReleaseId >= latest.PreviewReleaseId));
            return StoreCheckResult(channel, new UpdateCheckResult
            {
                CurrentVersion = installedVersion,
                InstallKind = installation.InstallKind,
                InstallScope = installation.InstallScope,
                UpdateAvailable = newer && !skipped,
                IsSkipped = skipped,
                CheckedAtUtc = now,
                Release = release,
                DownloadedFilePath = release is not null && release.Version == _verifiedInstallerVersion &&
                    File.Exists(_verifiedInstallerPath) ? _verifiedInstallerPath : null,
                Error = error,
            }, selected.stable);
        }
    }
}
