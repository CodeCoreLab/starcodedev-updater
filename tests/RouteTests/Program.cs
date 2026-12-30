using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace StarCodeDev;

public static class Log
{
    public static readonly List<string> Lines = new();
    public static void Write(string message) { lock (Lines) Lines.Add(message); }
    public static void Clear() { lock (Lines) Lines.Clear(); }
}

internal static class Program
{
    private static async Task<int> Main()
    {
        try
        {
            TestBuildMirrorBases();
            await TestMirrorOrderAndDirectFallback();
            await TestMirrorRetryCapAndDirectFallback();
            await TestAllRoutesFail();
            Console.WriteLine("ROUTE TESTS PASS");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("ROUTE TESTS FAIL: " + e);
            return 1;
        }
        finally { Environment.SetEnvironmentVariable("STARCODEDEV_UPDATE_MIRRORS", null); }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void TestBuildMirrorBases()
    {
        Environment.SetEnvironmentVariable("STARCODEDEV_UPDATE_MIRRORS", null);
        var cfg = new ToolConfig { Mirrors = new[] { "https://m1.example", "https://m2.example/" } };
        var bases = UpdateChecker.BuildMirrorBases("https://github.com", cfg);
        Assert(bases.Count == 2 && bases[0] == "https://m1.example/https://github.com" && bases[1] == "https://m2.example/https://github.com",
            "cfg mirrors order mismatch: " + string.Join(" | ", bases));
        var builtin = UpdateChecker.BuildMirrorBases("https://github.com", new ToolConfig());
        Assert(builtin.Count >= 2 && builtin[0].Contains("ghproxy.net") && builtin[1].Contains("gh-proxy.com"),
            "built-in mirrors mismatch: " + string.Join(" | ", builtin));
        Assert(UpdateChecker.BuildMirrorBases("http://127.0.0.1:18761", cfg).Count == 0, "local base should not apply built-in/cfg mirrors");
        Environment.SetEnvironmentVariable("STARCODEDEV_UPDATE_MIRRORS", "http://127.0.0.1:18801;http://127.0.0.1:18802");
        var local = UpdateChecker.BuildMirrorBases("http://127.0.0.1:18761", new ToolConfig());
        Assert(local.Count == 2 && local[0] == "http://127.0.0.1:18801/http://127.0.0.1:18761",
            "env mirror override mismatch: " + string.Join(" | ", local));
        Environment.SetEnvironmentVariable("STARCODEDEV_UPDATE_MIRRORS", null);
    }

    private sealed class Feed
    {
        public byte[] SetupBytes { get; } = Encoding.UTF8.GetBytes("fixture-installer-payload-v0.0.2");
        public byte[] ManifestJson { get; }
        public byte[] ManifestSig { get; }
        public string PublicKey { get; }
        public UpdateManifest Manifest { get; }

        public Feed()
        {
            var gen = new Ed25519KeyPairGenerator();
            gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
            var pair = gen.GenerateKeyPair();
            var pub = ((Ed25519PublicKeyParameters)pair.Public).GetEncoded();
            var priv = (Ed25519PrivateKeyParameters)pair.Private;
            PublicKey = Convert.ToBase64String(pub);
            var hash = Convert.ToHexString(SHA256.HashData(SetupBytes)).ToLowerInvariant();
            Manifest = new UpdateManifest
            {
                Schema = 1, ToolId = "fixture", Version = "0.0.2", Asset = "fixture-0.0.2-setup.exe",
                Sha256 = hash, Size = SetupBytes.Length, Repository = "fixture/repo", Tag = "v0.0.2"
            };
            ManifestJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Manifest));
            var signer = new Ed25519Signer();
            signer.Init(true, priv);
            var payload = Encoding.UTF8.GetBytes(Manifest.SigningPayload());
            signer.BlockUpdate(payload, 0, payload.Length);
            ManifestSig = Encoding.ASCII.GetBytes(Convert.ToBase64String(signer.GenerateSignature()) + "\n");
        }

        public byte[]? Respond(string path)
        {
            if (path.EndsWith("/update.json", StringComparison.Ordinal)) return ManifestJson;
            if (path.EndsWith("/update.json.sig", StringComparison.Ordinal)) return ManifestSig;
            if (path.EndsWith("/fixture-0.0.2-setup.exe", StringComparison.Ordinal)) return SetupBytes;
            return null;
        }
    }

    private static ToolConfig ConfigFor(Feed feed) => new()
    {
        ToolId = "fixture", ToolName = "Update Fixture", Version = "0.0.1", Repository = "fixture/repo",
        AssetPrefix = "fixture", Executable = "FixtureApp.exe", PublicKey = feed.PublicKey
    };

    private static void SetRoutes(MockHttpServer direct, params MockHttpServer[] mirrors)
    {
        var directBase = $"http://127.0.0.1:{direct.Port}";
        Environment.SetEnvironmentVariable("STARCODEDEV_UPDATE_BASE_URL", directBase);
        Environment.SetEnvironmentVariable("STARCODEDEV_UPDATE_DOWNLOAD_BASE_URL", directBase);
        Environment.SetEnvironmentVariable("STARCODEDEV_UPDATE_MIRRORS",
            string.Join(",", mirrors.Select(m => $"http://127.0.0.1:{m.Port}")));
    }

    private static async Task TestMirrorOrderAndDirectFallback()
    {
        Log.Clear();
        var feed = new Feed();
        using var fail1 = new MockHttpServer(_ => null);
        using var good = new MockHttpServer(feed.Respond);
        using var direct = new MockHttpServer(feed.Respond);
        SetRoutes(direct, fail1, good);
        var checker = new UpdateChecker();
        var manifest = await checker.LatestAsync(ConfigFor(feed), CancellationToken.None);
        Assert(manifest?.Version == "0.0.2", "LatestAsync did not succeed via second mirror");
        Assert(fail1.Count == 1 && good.Count == 2 && direct.Count == 0,
            $"mirror order counts wrong: fail1={fail1.Count} good={good.Count} direct={direct.Count}");
        Assert(fail1.Paths[0].Contains("http://127.0.0.1:" + direct.Port), "mirror URL must embed direct URL");
        var target = Path.Combine(Path.GetTempPath(), "route-test-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            await checker.DownloadAsync(ConfigFor(feed), manifest!, target, CancellationToken.None);
            Assert(File.ReadAllBytes(target).SequenceEqual(feed.SetupBytes), "downloaded bytes mismatch");
            Assert(fail1.Count == 2 && good.Count == 3 && direct.Count == 0,
                $"download mirror fallback counts wrong: fail1={fail1.Count} good={good.Count} direct={direct.Count}");
        }
        finally { if (File.Exists(target)) File.Delete(target); }
    }

    private static async Task TestMirrorRetryCapAndDirectFallback()
    {
        Log.Clear();
        var feed = new Feed();
        using var fail1 = new MockHttpServer(_ => null);
        using var fail2 = new MockHttpServer(_ => null);
        using var direct = new MockHttpServer(feed.Respond);
        SetRoutes(direct, fail1, fail2);
        var checker = new UpdateChecker();
        var manifest = await checker.LatestAsync(ConfigFor(feed), CancellationToken.None);
        Assert(manifest?.Version == "0.0.2", "LatestAsync did not fall back to direct");
        Assert(fail1.Count == 2 && fail2.Count == 2 && direct.Count == 2,
            $"metadata retry/direct counts wrong: fail1={fail1.Count} fail2={fail2.Count} direct={direct.Count}");
        Assert(Log.Lines.Any(l => l.Contains("第 2 轮")) && !Log.Lines.Any(l => l.Contains("第 3 轮")),
            "mirror chain must retry exactly once");
        var target = Path.Combine(Path.GetTempPath(), "route-test-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            await checker.DownloadAsync(ConfigFor(feed), manifest!, target, CancellationToken.None);
            Assert(File.ReadAllBytes(target).SequenceEqual(feed.SetupBytes), "downloaded bytes mismatch after direct fallback");
            Assert(fail1.Count == 4 && fail2.Count == 4 && direct.Count == 3,
                $"download retry/direct counts wrong: fail1={fail1.Count} fail2={fail2.Count} direct={direct.Count}");
        }
        finally { if (File.Exists(target)) File.Delete(target); }
    }

    private static async Task TestAllRoutesFail()
    {
        Log.Clear();
        var feed = new Feed();
        using var fail1 = new MockHttpServer(_ => null);
        using var direct = new MockHttpServer(_ => null);
        SetRoutes(direct, fail1);
        var checker = new UpdateChecker();
        var failed = false;
        try { await checker.LatestAsync(ConfigFor(feed), CancellationToken.None); }
        catch (HttpRequestException) { failed = true; }
        Assert(failed, "all-route failure must propagate HTTP error");
        Assert(fail1.Count == 2 && direct.Count == 1, $"all-fail counts wrong: fail1={fail1.Count} direct={direct.Count}");
        Assert(Log.Lines.Any(l => l.Contains("回退直连仍失败")), "missing direct fallback failure log");
    }
}

internal sealed class MockHttpServer : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly Func<string, byte[]?> responder;
    private readonly CancellationTokenSource cts = new();
    private readonly List<string> paths = new();
    private readonly Task loop;

    public MockHttpServer(Func<string, byte[]?> responder)
    {
        this.responder = responder;
        listener.Start();
        loop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public int Count { get { lock (paths) return paths.Count; } }
    public List<string> Paths { get { lock (paths) return paths.ToList(); } }

    private async Task AcceptLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(requestLine)) return;
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false))) { }
            var parts = requestLine.Split(' ');
            var path = parts.Length > 1 ? parts[1] : "/";
            lock (paths) paths.Add(path);
            var body = responder(path);
            var status = body == null ? "503 Service Unavailable" : "200 OK";
            var payload = body ?? Encoding.UTF8.GetBytes("mirror unavailable");
            var head = $"HTTP/1.1 {status}\r\nContent-Length: {payload.Length}\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
            await stream.WriteAsync(payload).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch { }
        finally { client.Dispose(); }
    }

    public void Dispose()
    {
        cts.Cancel();
        listener.Stop();
        try { loop.Wait(1000); } catch { }
        cts.Dispose();
    }
}
