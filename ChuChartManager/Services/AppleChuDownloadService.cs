using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChuChartManager.Services;

public sealed class AppleChuDownloadService
{
    private const string CosFeedUrl =
        "https://munet-version-config-1251600285.cos.ap-shanghai.myqcloud.com/applechu.json";
    private const string Repository = "MuNET-OSS/AppleChu";
    private const string Workflow = "build.yml";
    private const string PackageAsset = "AppleChu.zip";
    private const string CiArtifactName = "AppleChu";
    private const string GameProxyAsset = AppleChuBinaryService.GameProxyAsset;
    private const string AmdaemonProxyAsset = AppleChuBinaryService.AmdaemonProxyAsset;
    private const string ConfigGuiAsset = AppleChuBinaryService.ConfigGuiAsset;
    private const int MaximumDownloadLength = 64 * 1024 * 1024;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(2);
    private static readonly HttpClient Http = CreateHttpClient();

    public sealed record ReleaseChannel(string Version, long? PublishedAt = null);
    public sealed record CiChannel(string Version, string Commit, DateTimeOffset CreatedAt, long? PublishedAt = null);
    public sealed record ChannelInfo(ReleaseChannel? Release, CiChannel? Ci);

    public sealed record DownloadResult(
        byte[]? GameProxy,
        byte[]? AmdaemonProxy,
        byte[]? ConfigGui,
        bool UsePostUpdateDlls);

    private sealed record CosFeed(
        [property: JsonPropertyName("release")] CosFeedEntry? Release,
        [property: JsonPropertyName("ci")] CosFeedEntry? Ci);

    private sealed record CosFeedEntry(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("sha256")] string Sha256,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("url")] string Url,
        [property: JsonPropertyName("publishedAt")] long PublishedAt);

    private sealed record ReleaseDescriptor(string Version, AssetDescriptor Package);
    private sealed record CiDescriptor(
        long RunId,
        int RunNumber,
        string Commit,
        DateTimeOffset CreatedAt,
        AssetDescriptor Package);
    private sealed record AssetDescriptor(string Name, string Url, string? Digest, AssetSource Source);

    private sealed record Snapshot(
        CosFeed? Cos,
        ReleaseDescriptor? GithubRelease,
        CiDescriptor? GithubCi);

    private enum AssetSource
    {
        Cos,
        Release,
        Ci,
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("assets")] GitHubReleaseAsset[]? Assets);

    private sealed record GitHubReleaseAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string DownloadUrl,
        [property: JsonPropertyName("digest")] string? Digest);

    private sealed record WorkflowRunsResponse(
        [property: JsonPropertyName("workflow_runs")] GitHubWorkflowRun[]? WorkflowRuns);

    private sealed record GitHubWorkflowRun(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("run_number")] int RunNumber,
        [property: JsonPropertyName("head_branch")] string HeadBranch,
        [property: JsonPropertyName("head_sha")] string HeadSha,
        [property: JsonPropertyName("event")] string Event,
        [property: JsonPropertyName("conclusion")] string? Conclusion,
        [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

    private sealed record ArtifactsResponse(
        [property: JsonPropertyName("artifacts")] GitHubArtifact[]? Artifacts);

    private sealed record GitHubArtifact(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("expired")] bool Expired,
        [property: JsonPropertyName("digest")] string? Digest,
        [property: JsonPropertyName("workflow_run")] ArtifactWorkflowRun? WorkflowRun);

    private sealed record ArtifactWorkflowRun([property: JsonPropertyName("id")] long Id);

    private readonly SemaphoreSlim cacheLock = new(1, 1);
    private Snapshot? cachedSnapshot;
    private DateTimeOffset cacheExpiresAt;

    public async Task<ChannelInfo> GetChannelsAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken);

        ReleaseChannel? release = null;
        if (snapshot.Cos?.Release != null)
            release = new ReleaseChannel(snapshot.Cos.Release.Version, snapshot.Cos.Release.PublishedAt);
        else if (snapshot.GithubRelease != null)
            release = new ReleaseChannel(snapshot.GithubRelease.Version);

        CiChannel? ci = null;
        if (snapshot.Cos?.Ci != null)
        {
            var ver = snapshot.Cos.Ci.Version;
            var commit = ExtractGitHashFromVersion(ver);
            var createdAt = snapshot.Cos.Ci.PublishedAt > 0
                ? DateTimeOffset.FromUnixTimeSeconds(snapshot.Cos.Ci.PublishedAt)
                : DateTimeOffset.UtcNow;
            ci = new CiChannel(ver, commit, createdAt, snapshot.Cos.Ci.PublishedAt);
        }
        else if (snapshot.GithubCi != null)
        {
            ci = new CiChannel(
                $"CI #{snapshot.GithubCi.RunNumber}",
                snapshot.GithubCi.Commit,
                snapshot.GithubCi.CreatedAt,
                snapshot.GithubCi.CreatedAt.ToUnixTimeSeconds());
        }

        return new ChannelInfo(release, ci);
    }

    public async Task<byte[]> DownloadGuiAsync(
        string channel,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var normalized = NormalizeChannel(channel);

        var cosEntry = normalized == "ci" ? snapshot.Cos?.Ci : snapshot.Cos?.Release;
        if (cosEntry != null)
            return await DownloadCosExeAsync(cosEntry, cancellationToken);

        var bundle = await DownloadFromGithubZipAsync(snapshot, normalized, cancellationToken);
        return bundle.ConfigGui
               ?? throw new InvalidDataException($"{PackageAsset} 中未包含 {ConfigGuiAsset}");
    }

    public async Task<DownloadResult> DownloadInstallAsync(
        string channel,
        bool hasExistingDlls,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var normalized = NormalizeChannel(channel);
        var cosEntry = normalized == "ci" ? snapshot.Cos?.Ci : snapshot.Cos?.Release;

        if (hasExistingDlls && cosEntry != null)
        {
            var exe = await DownloadCosExeAsync(cosEntry, cancellationToken);
            return new DownloadResult(null, null, exe, UsePostUpdateDlls: true);
        }

        try
        {
            var zipBundle = await DownloadFromGithubZipAsync(snapshot, normalized, cancellationToken);
            if (zipBundle.ConfigGui == null && cosEntry != null)
            {
                var exe = await DownloadCosExeAsync(cosEntry, cancellationToken);
                return zipBundle with { ConfigGui = exe };
            }
            return zipBundle;
        }
        catch when (cosEntry != null)
        {
            var exe = await DownloadCosExeAsync(cosEntry, cancellationToken);
            return new DownloadResult(null, null, exe, UsePostUpdateDlls: hasExistingDlls);
        }
    }

    private static string NormalizeChannel(string channel) =>
        channel.ToLowerInvariant() switch
        {
            "release" => "release",
            "ci" => "ci",
            _ => throw new ArgumentException("无效的 AppleChu 下载渠道", nameof(channel)),
        };

    private async Task<Snapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        if (cachedSnapshot != null && DateTimeOffset.UtcNow < cacheExpiresAt)
            return cachedSnapshot;

        await cacheLock.WaitAsync(cancellationToken);
        try
        {
            if (cachedSnapshot != null && DateTimeOffset.UtcNow < cacheExpiresAt)
                return cachedSnapshot;

            var cos = await GetCosFeedAsync(cancellationToken);
            ReleaseDescriptor? ghRelease = null;
            CiDescriptor? ghCi = null;

            // 仅 COS 缺失渠道时回退 GitHub 避免限流超时
            if (cos?.Release == null || cos?.Ci == null)
            {
                var releaseTask = cos?.Release == null
                    ? GetLatestReleaseAsync(cancellationToken)
                    : Task.FromResult<ReleaseDescriptor?>(null);
                var ciTask = cos?.Ci == null
                    ? GetLatestCiAsync(cancellationToken)
                    : Task.FromResult<CiDescriptor?>(null);
                await Task.WhenAll(releaseTask, ciTask);
                ghRelease = await releaseTask;
                ghCi = await ciTask;
            }

            cachedSnapshot = new Snapshot(cos, ghRelease, ghCi);
            cacheExpiresAt = DateTimeOffset.UtcNow.Add(CacheLifetime);
            return cachedSnapshot;
        }
        finally
        {
            cacheLock.Release();
        }
    }

    private async Task<DownloadResult> DownloadFromGithubZipAsync(
        Snapshot snapshot,
        string normalizedChannel,
        CancellationToken cancellationToken)
    {
        AssetDescriptor? asset = normalizedChannel == "ci"
            ? snapshot.GithubCi?.Package
            : snapshot.GithubRelease?.Package;

        if (asset == null)
        {
            if (normalizedChannel == "ci")
                asset = (await GetLatestCiAsync(cancellationToken))?.Package;
            else
                asset = (await GetLatestReleaseAsync(cancellationToken))?.Package;
        }

        if (asset == null)
        {
            throw new InvalidOperationException(normalizedChannel == "ci"
                ? "没有可用的 AppleChu CI 构建"
                : "没有可用的 AppleChu Release 构建");
        }

        var zipBytes = await DownloadAssetAsync(asset, cancellationToken);
        return ExtractPackage(zipBytes);
    }

    private static async Task<CosFeed?> GetCosFeedAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            return await GetJsonAsync<CosFeed>(CosFeedUrl, timeoutCts.Token);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<byte[]> DownloadCosExeAsync(
        CosFeedEntry entry,
        CancellationToken cancellationToken)
    {
        if (!IsAllowedCosUrl(entry.Url))
            throw new InvalidDataException("AppleChu COS 下载地址无效");

        var asset = new AssetDescriptor(
            ConfigGuiAsset,
            entry.Url,
            string.IsNullOrWhiteSpace(entry.Sha256) ? null : $"sha256:{entry.Sha256}",
            AssetSource.Cos);
        return await DownloadAssetAsync(asset, cancellationToken);
    }

    private static async Task<ReleaseDescriptor?> GetLatestReleaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            var release = await GetJsonAsync<GitHubRelease>(
                $"https://api.github.com/repos/{Repository}/releases/latest",
                cancellationToken);
            var package = FindReleaseAsset(release, PackageAsset);
            return release == null || package == null
                ? null
                : new ReleaseDescriptor(release.TagName, package);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<CiDescriptor?> GetLatestCiAsync(CancellationToken cancellationToken)
    {
        try
        {
            var runs = await GetJsonAsync<WorkflowRunsResponse>(
                $"https://api.github.com/repos/{Repository}/actions/workflows/{Workflow}/runs" +
                "?branch=main&status=success&event=push&per_page=1",
                cancellationToken);
            var run = runs?.WorkflowRuns?.FirstOrDefault(item =>
                item.HeadBranch == "main"
                && item.Event == "push"
                && item.Conclusion == "success");
            if (run == null || run.HeadSha.Length < 7)
                return null;

            var artifactResponse = await GetJsonAsync<ArtifactsResponse>(
                $"https://api.github.com/repos/{Repository}/actions/runs/{run.Id}/artifacts?per_page=100",
                cancellationToken);
            var package = FindCiArtifact(artifactResponse, run.Id);
            if (package == null)
                return null;

            return new CiDescriptor(run.Id, run.RunNumber, run.HeadSha, run.CreatedAt, package);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AssetDescriptor? FindReleaseAsset(GitHubRelease? release, string name)
    {
        var asset = release?.Assets?.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (asset == null || !IsAllowedReleaseUrl(asset.DownloadUrl))
            return null;
        return new AssetDescriptor(name, asset.DownloadUrl, asset.Digest, AssetSource.Release);
    }

    private static AssetDescriptor? FindCiArtifact(ArtifactsResponse? response, long runId)
    {
        var artifact = response?.Artifacts?.FirstOrDefault(item =>
            !item.Expired
            && item.WorkflowRun?.Id == runId
            && string.Equals(item.Name, CiArtifactName, StringComparison.OrdinalIgnoreCase));
        if (artifact?.Digest == null)
            return null;

        var encodedName = Uri.EscapeDataString(CiArtifactName);
        var url = $"https://nightly.link/{Repository}/actions/runs/{runId}/{encodedName}.zip";
        return new AssetDescriptor(PackageAsset, url, artifact.Digest, AssetSource.Ci);
    }

    private static async Task<byte[]> DownloadAssetAsync(
        AssetDescriptor asset,
        CancellationToken cancellationToken)
    {
        if (asset.Source == AssetSource.Cos && !IsAllowedCosUrl(asset.Url))
            throw new InvalidDataException("AppleChu COS 下载地址无效");
        if (asset.Source == AssetSource.Ci && !IsAllowedCiUrl(asset.Url))
            throw new InvalidDataException("AppleChu CI 下载地址无效");
        if (asset.Source == AssetSource.Release && !IsAllowedReleaseUrl(asset.Url))
            throw new InvalidDataException("AppleChu Release 下载地址无效");

        var bytes = await Http.GetByteArrayAsync(asset.Url, cancellationToken);
        if (bytes.Length == 0 || bytes.Length > MaximumDownloadLength)
            throw new InvalidDataException($"{asset.Name} 下载文件大小无效");
        if (!VerifyDigest(bytes, asset.Digest, asset.Source != AssetSource.Release))
            throw new InvalidDataException($"{asset.Name} 校验失败，文件可能已损坏或被篡改");
        return bytes;
    }

    private static DownloadResult ExtractPackage(byte[] archiveBytes)
    {
        using var stream = new MemoryStream(archiveBytes, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entries = archive.Entries
            .Where(entry => !string.IsNullOrEmpty(entry.Name))
            .ToArray();

        byte[]? gameProxy = null;
        byte[]? amdaemonProxy = null;
        byte[]? configGui = null;

        foreach (var entry in entries)
        {
            if (entry.Length <= 0 || entry.Length > MaximumDownloadLength)
                throw new InvalidDataException($"{PackageAsset} 中的 {entry.FullName} 大小无效");

            if (string.Equals(entry.Name, GameProxyAsset, StringComparison.OrdinalIgnoreCase))
                gameProxy = ReadEntry(entry);
            else if (string.Equals(entry.Name, AmdaemonProxyAsset, StringComparison.OrdinalIgnoreCase))
                amdaemonProxy = ReadEntry(entry);
            else if (string.Equals(entry.Name, ConfigGuiAsset, StringComparison.OrdinalIgnoreCase))
                configGui = ReadEntry(entry);
        }

        if (gameProxy == null || amdaemonProxy == null)
            throw new InvalidDataException($"{PackageAsset} 缺少必需的 {GameProxyAsset} 或 {AmdaemonProxyAsset}");

        return new DownloadResult(gameProxy, amdaemonProxy, configGui, UsePostUpdateDlls: false);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var input = entry.Open();
        using var output = new MemoryStream(checked((int)entry.Length));
        input.CopyTo(output);
        return output.ToArray();
    }

    private static bool VerifyDigest(byte[] data, string? digest, bool required)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return !required;
        if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            return false;

        var expected = digest["sha256:".Length..];
        var actual = Convert.ToHexString(SHA256.HashData(data));
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractGitHashFromVersion(string version)
    {
        var idx = version.LastIndexOf("-g", StringComparison.Ordinal);
        return idx >= 0 && idx + 2 < version.Length ? version[(idx + 2)..] : "";
    }

    private static bool IsAllowedCosUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.EndsWith(".myqcloud.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsAllowedReleaseUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith(
            $"/{Repository}/releases/download/",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsAllowedCiUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("nightly.link", StringComparison.OrdinalIgnoreCase)
        && uri.AbsolutePath.StartsWith(
            $"/{Repository}/actions/runs/",
            StringComparison.OrdinalIgnoreCase);

    private static async Task<T?> GetJsonAsync<T>(string url, CancellationToken cancellationToken)
    {
        var json = await Http.GetStringAsync(url, cancellationToken);
        return JsonSerializer.Deserialize<T>(json);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ChuChartManager");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }
}
