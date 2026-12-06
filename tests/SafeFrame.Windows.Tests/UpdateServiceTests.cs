using System.Net;
using System.Security.Cryptography;
using SafeFrame.Core.Updates;
using SafeFrame.Windows.Games;
using SafeFrame.Windows.Updates;

namespace SafeFrame.Windows.Tests;

/// <summary>Update flow against an in-memory HTTP handler. No network, nothing installed.</summary>
public class UpdateServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sf-up-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class FakeServer : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Files.TryGetValue(request.RequestUri!.ToString(), out var b)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(b) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private const string ManifestUrl = "https://github.com/x/safeframe/releases/latest/download/manifest.json";
    private const string MsiUrl = "https://github.com/x/safeframe/releases/download/v9.0.0/SafeFrame.msi";

    private static (UpdateService Svc, FakeServer Server, byte[] Msi) Setup(Action<byte[]>? tamper = null, long? size = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var msi = new byte[4096];
        RandomNumberGenerator.Fill(msi);
        var manifest = new UpdateManifest { Version = "9.0.0", InstallerUrl = MsiUrl, Sha256 = Convert.ToHexString(SHA256.HashData(msi)), Size = size ?? msi.Length };
        var server = new FakeServer();
        server.Files[ManifestUrl] = System.Text.Encoding.UTF8.GetBytes(UpdateVerifier.Sign(manifest, key));
        var served = (byte[])msi.Clone();
        tamper?.Invoke(served);
        server.Files[MsiUrl] = served;
        var cfg = new UpdateConfig(ManifestUrl, key.ExportSubjectPublicKeyInfo(), new[] { "github.com" });
        return (new UpdateService(cfg, new HttpClient(server), new ExecutableInspector(), new Version(1, 0)), server, msi);
    }

    [Fact]
    public async Task Development_build_makes_no_request()
    {
        var server = new FakeServer();
        var svc = new UpdateService(new UpdateConfig("", Array.Empty<byte>(), Array.Empty<string>()), new HttpClient(server), new ExecutableInspector());
        var r = await svc.CheckAsync(CancellationToken.None);
        Assert.False(r.Available);
        Assert.Empty(server.Requests);
        Assert.False(UpdateConfig.FromAssembly().IsConfigured); // this repo's builds have no update key
    }

    [Fact]
    public async Task Check_finds_signed_update_and_sends_no_identifiers()
    {
        var (svc, server, _) = Setup();
        var r = await svc.CheckAsync(CancellationToken.None);
        Assert.True(r.Available, r.Message);
        var req = Assert.Single(server.Requests);
        Assert.Equal(ManifestUrl, req.RequestUri!.ToString());
        Assert.Equal("SafeFrame", req.Headers.UserAgent.ToString());
        Assert.Empty(req.RequestUri.Query);
    }

    [Fact]
    public async Task Tampered_download_is_rejected_and_deleted()
    {
        var (svc, _, _) = Setup(tamper: b => b[0] ^= 0xFF);
        var m = (await svc.CheckAsync(CancellationToken.None)).Manifest!;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DownloadAsync(m, _dir, CancellationToken.None));
        Assert.Contains("doesn't match", ex.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Larger_than_signed_size_is_rejected()
    {
        var (svc, _, _) = Setup(size: 100);
        var m = (await svc.CheckAsync(CancellationToken.None)).Manifest!;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DownloadAsync(m, _dir, CancellationToken.None));
        Assert.Contains("larger", ex.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Installer_swapped_after_verification_is_not_started()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "SafeFrame-9.0.0.msi");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        var m = new UpdateManifest { Version = "9.0.0", InstallerUrl = MsiUrl, Sha256 = new string('0', 64), Size = 3 };
        // The hash check happens before msiexec would be started, so nothing is launched here.
        var ex = Assert.Throws<InvalidOperationException>(() => UpdateService.LaunchInstaller(path, m));
        Assert.Contains("changed after it was verified", ex.Message);
        File.Delete(path); // the lock was released
    }

    [Fact]
    public async Task Correct_but_unsigned_installer_is_still_rejected()
    {
        var (svc, _, _) = Setup();
        var m = (await svc.CheckAsync(CancellationToken.None)).Manifest!;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DownloadAsync(m, _dir, CancellationToken.None));
        Assert.True(ex.Message.Contains("publisher") || ex.Message.Contains("development"), ex.Message);
        Assert.Empty(Directory.GetFiles(_dir));
    }
}
