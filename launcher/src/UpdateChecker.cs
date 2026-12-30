using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("RouteTests")]

namespace StarCodeDev;

public sealed class ToolConfig
{
    [JsonPropertyName("tool_id")] public string ToolId { get; init; } = "";
    [JsonPropertyName("tool_name")] public string ToolName { get; init; } = "";
    [JsonPropertyName("version")] public string Version { get; init; } = "";
    [JsonPropertyName("repository")] public string Repository { get; init; } = "";
    [JsonPropertyName("asset_prefix")] public string AssetPrefix { get; init; } = "";
    [JsonPropertyName("executable")] public string Executable { get; init; } = "";
    [JsonPropertyName("arguments")] public string[] Arguments { get; init; } = [];
    [JsonPropertyName("processes")] public string[] Processes { get; init; } = [];
    [JsonPropertyName("public_key")] public string PublicKey { get; init; } = "";
    [JsonPropertyName("update_seconds")] public int UpdateSeconds { get; init; } = 1800;
    [JsonPropertyName("release_tag")] public string? ReleaseTag { get; init; }
    [JsonPropertyName("launch_on_start")] public bool LaunchOnStart { get; init; } = true;
    // 包内预置的 GitHub 加速镜像前缀；缺省时由 UpdateChecker 的内置列表兜底。
    [JsonPropertyName("mirrors")] public string[]? Mirrors { get; init; }
}

public sealed class UpdateManifest
{
    [JsonPropertyName("schema")] public int Schema { get; init; }
    [JsonPropertyName("tool_id")] public string ToolId { get; init; } = "";
    [JsonPropertyName("version")] public string Version { get; init; } = "";
    [JsonPropertyName("asset")] public string Asset { get; init; } = "";
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonPropertyName("size")] public long Size { get; init; }
    [JsonPropertyName("repository")] public string Repository { get; init; } = "";
    [JsonPropertyName("tag")] public string Tag { get; init; } = "";
    public string SigningPayload() => string.Join('\n', ToolId, Version, Asset, Sha256, Size) + "\n";
}

public sealed class UpdateChecker
{
    private const string GitHubBase = "https://github.com";
    private const int MaxMirrorRetries = 1;
    // 预置加速镜像通道（按预设顺序依次尝试）；可通过 STARCODEDEV_UPDATE_MIRRORS 覆盖（逗号/分号分隔，空串禁用）。
    private static readonly string[] BuiltInMirrors =
    {
        "https://ghproxy.net",
        "https://gh-proxy.com"
    };
    private static readonly Regex StrictVersion = new(@"^\d+\.\d+\.\d+$", RegexOptions.Compiled);
    private static readonly Regex StrictRepo = new(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled);
    private readonly HttpClient http;

    public UpdateChecker()
    {
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("StarCodeDev-Updater/1");
        // HttpClient.Timeout 覆盖整个响应体读取，大安装包下载超过 30 秒会被中途取消；
        // 因此全局不设超时：元数据请求在 GetAsync 内单独限时，下载由调用方 CancellationToken 限时。
        http.Timeout = Timeout.InfiniteTimeSpan;
    }

    private static void ValidateUrl(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && url.IsLoopback))
            throw new InvalidOperationException("更新地址必须是 HTTPS（仅允许回环地址用于本地测试）。");
    }

    private async Task<byte[]> GetAsync(Uri url, int maxBytes = 1024 * 1024, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeoutCts.Token;
        for (var i = 0; i < 6; i++)
        {
            ValidateUrl(url);
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var location = response.Headers.Location ?? throw new IOException("下载重定向缺少目标。");
                url = new Uri(url, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maxBytes) throw new IOException("下载超过允许大小。");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, token)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > maxBytes) throw new IOException("下载超过允许大小。");
            }
            return ms.ToArray();
        }
        throw new IOException("更新下载重定向次数过多。");
    }

    // 构造加速镜像路由候选：镜像前缀 + 原始直连地址；仅在默认 GitHub 直连或显式设置镜像环境变量时启用。
    internal static List<string> BuildMirrorBases(string directBase, ToolConfig cfg)
    {
        var configured = Environment.GetEnvironmentVariable("STARCODEDEV_UPDATE_MIRRORS");
        string[] mirrors;
        if (configured != null)
        {
            mirrors = configured.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        else
        {
            if (!string.Equals(directBase, GitHubBase, StringComparison.OrdinalIgnoreCase))
                return [];
            mirrors = cfg.Mirrors is { Length: > 0 } ? cfg.Mirrors : BuiltInMirrors;
        }

        var result = new List<string>();
        foreach (var raw in mirrors)
        {
            var prefix = raw?.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(prefix)) continue;
            var candidate = prefix + "/" + directBase;
            if (string.Equals(candidate, directBase + "/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            {
                Log.Write($"忽略非法加速镜像地址：{raw}");
                continue;
            }
            var allowed = uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
            if (!allowed)
            {
                Log.Write($"忽略非 HTTPS 加速镜像地址：{raw}");
                continue;
            }
            if (!result.Contains(candidate, StringComparer.OrdinalIgnoreCase)) result.Add(candidate);
        }
        return result;
    }

    // 更新路由：加速镜像按预设顺序依次尝试；整条镜像链路最多重试 1 次；仍失败回退直连兜底。
    private async Task<T> ExecuteWithMirrorRouteAsync<T>(
        string directBase,
        ToolConfig cfg,
        Func<string, CancellationToken, Task<T>> request,
        CancellationToken ct)
    {
        var mirrorBases = BuildMirrorBases(directBase, cfg);
        if (mirrorBases.Count == 0)
            return await request(directBase, ct).ConfigureAwait(false);
        for (var round = 0; round <= MaxMirrorRetries; round++)
        {
            foreach (var mirrorBase in mirrorBases)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    return await request(mirrorBase, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    Log.Write($"加速镜像请求失败（{mirrorBase}，第 {round + 1} 轮）：{e.Message}，切换下一个候选。");
                }
            }
        }
        try
        {
            return await request(directBase, ct).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Write($"加速镜像链路不可用，回退直连仍失败：{e.Message}");
            throw;
        }
    }

    private async Task ExecuteWithMirrorRouteAsync(
        string directBase,
        ToolConfig cfg,
        Func<string, CancellationToken, Task> request,
        CancellationToken ct)
    {
        await ExecuteWithMirrorRouteAsync<bool>(directBase, cfg, async (routeBase, token) =>
        {
            await request(routeBase, token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task<UpdateManifest?> LatestAsync(ToolConfig cfg, CancellationToken ct)
    {
        if (!StrictRepo.IsMatch(cfg.Repository) || cfg.Repository.Contains(".."))
            throw new InvalidDataException("更新仓库名不合法。");
        // 默认直接走 github.com 的 latest/download 302 跳资产 CDN，避免 api.github.com 匿名 60 次/小时限流。
        // 同一仓库多桌面变体（如 pmvault 原生版/浏览器版）可通过 release_tag 指定独立固定频道 tag。
        var baseUrl = Environment.GetEnvironmentVariable("STARCODEDEV_UPDATE_BASE_URL")?.TrimEnd('/') ?? GitHubBase;
        var channel = string.IsNullOrWhiteSpace(cfg.ReleaseTag) ? "latest" : "tags/" + Uri.EscapeDataString(cfg.ReleaseTag);
        return await ExecuteWithMirrorRouteAsync(baseUrl, cfg, async (routeBase, token) =>
        {
            var prefix = channel == "latest"
                ? $"{routeBase}/{cfg.Repository}/releases/latest/download/"
                : $"{routeBase}/{cfg.Repository}/releases/download/{Uri.EscapeDataString(cfg.ReleaseTag!)}/";
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(await GetAsync(new Uri(prefix + "update.json"), ct: token))
                ?? throw new InvalidDataException("更新清单为空。");
            var signatureBytes = await GetAsync(new Uri(prefix + "update.json.sig"), 4096, token);
            var signature = Convert.FromBase64String(Encoding.UTF8.GetString(signatureBytes).Trim());
            var publicKey = Convert.FromBase64String(cfg.PublicKey);
            if (publicKey.Length != 32 || signature.Length != 64) throw new InvalidDataException("更新公钥或签名长度错误。");
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey));
            var payload = Encoding.UTF8.GetBytes(manifest.SigningPayload());
            verifier.BlockUpdate(payload, 0, payload.Length);
            if (!verifier.VerifySignature(signature)) throw new InvalidDataException("更新清单签名无效，已阻止安装。");
            var expectedTag = string.IsNullOrWhiteSpace(cfg.ReleaseTag) ? "v" + manifest.Version : cfg.ReleaseTag;
            if (manifest.Schema != 1 || manifest.ToolId != cfg.ToolId || manifest.Repository != cfg.Repository ||
                manifest.Asset != $"{cfg.AssetPrefix}-{manifest.Version}-setup.exe" ||
                manifest.Size <= 0 || manifest.Size > 4L * 1024 * 1024 * 1024 ||
                manifest.Tag != expectedTag ||
                !Regex.IsMatch(manifest.Version, @"^\d+\.\d+\.\d+$") ||
                !Regex.IsMatch(cfg.AssetPrefix, @"^[A-Za-z0-9_.-]+$"))
                throw new InvalidDataException("更新清单与当前工具不匹配或字段非法。");
            if (!StrictVersion.IsMatch(manifest.Version) || !StrictVersion.IsMatch(cfg.Version) ||
                !Version.TryParse(manifest.Version, out var latest) || !Version.TryParse(cfg.Version, out var current))
                throw new InvalidDataException("更新版本号必须是严格的 x.y.z。");
            if (latest <= current)
            {
                Log.Write($"远端版本 {manifest.Version} 不大于当前版本 {cfg.Version}，跳过。");
                return null;
            }
            if (manifest.Sha256.Length != 64 || !manifest.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("更新包 SHA-256 格式错误。");
            return manifest;
        }, ct).ConfigureAwait(false);
    }

    private async Task DownloadFromBaseAsync(ToolConfig cfg, UpdateManifest manifest, string target, string routeBase, CancellationToken ct)
    {
        // 固定频道变体（tag 带斜杠由仓库方预先建好的 release tag）也走标准 releases/download/{tag} 下载路径。
        var url = new Uri($"{routeBase}/{manifest.Repository}/releases/download/{Uri.EscapeDataString(manifest.Tag)}/{Uri.EscapeDataString(manifest.Asset)}");
        try
        {
            for (var redirects = 0; redirects < 6; redirects++)
            {
                ValidateUrl(url);
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    var location = response.Headers.Location ?? throw new IOException("下载重定向缺少目标。");
                    url = new Uri(url, location);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                long length = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    length += read;
                    if (length > manifest.Size) throw new InvalidDataException("更新包大小超过清单，已阻止安装。");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                await output.FlushAsync(ct);
                if (length != manifest.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新包大小或 SHA-256 不匹配，已阻止安装。");
                return;
            }
            throw new IOException("更新下载重定向次数过多。");
        }
        catch
        {
            if (File.Exists(target)) File.Delete(target);
            throw;
        }
    }

    public async Task DownloadAsync(ToolConfig cfg, UpdateManifest manifest, string target, CancellationToken ct)
    {
        var baseUrl = Environment.GetEnvironmentVariable("STARCODEDEV_UPDATE_DOWNLOAD_BASE_URL")?.TrimEnd('/') ?? GitHubBase;
        try
        {
            await ExecuteWithMirrorRouteAsync(baseUrl, cfg,
                (routeBase, token) => DownloadFromBaseAsync(cfg, manifest, target, routeBase, token), ct)
                .ConfigureAwait(false);
        }
        catch
        {
            if (File.Exists(target)) File.Delete(target);
            throw;
        }
    }
}
