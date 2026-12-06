using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SafeFrame.Core.Updates;
using Xunit;

namespace SafeFrame.Core.Tests;

public class UpdateVerifierTests
{
    private static readonly string[] Hosts = { "github.com" };
    private static readonly Version Current = new(1, 0, 0);

    private static UpdateManifest Good(string version = "1.1.0", string url = "https://github.com/x/safeframe/releases/download/v1.1.0/SafeFrame.msi") => new()
    {
        Version = version, InstallerUrl = url, Sha256 = new string('A', 64), Size = 1234, Notes = "Fixes", Published = DateTimeOffset.UnixEpoch,
    };

    private static (ECDsa Key, byte[] Pub) NewKey()
    {
        var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (k, k.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public void Valid_signed_manifest_is_accepted()
    {
        var (k, pub) = NewKey();
        Assert.True(UpdateVerifier.TryVerify(UpdateVerifier.Sign(Good(), k), pub, Current, Hosts, out var m, out var err), err);
        Assert.Equal("1.1.0", m!.Version);
    }

    [Fact]
    public void Signature_from_another_key_is_rejected()
    {
        var (attacker, _) = NewKey();
        var (_, pub) = NewKey();
        Assert.False(UpdateVerifier.TryVerify(UpdateVerifier.Sign(Good(), attacker), pub, Current, Hosts, out _, out var err));
        Assert.Contains("signature", err);
    }

    [Fact]
    public void Tampered_manifest_is_rejected()
    {
        var (k, pub) = NewKey();
        var env = JsonSerializer.Deserialize<JsonElement>(UpdateVerifier.Sign(Good(), k));
        var body = Encoding.UTF8.GetString(Convert.FromBase64String(env.GetProperty("manifest").GetString()!))
            .Replace("github.com/x", "github.com/evil");
        var tampered = JsonSerializer.Serialize(new { manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(body)), signature = env.GetProperty("signature").GetString() });
        Assert.False(UpdateVerifier.TryVerify(tampered, pub, Current, Hosts, out _, out var err));
        Assert.Contains("signature", err);
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("0.9.9")]
    public void Same_or_older_versions_are_not_offered(string v)
    {
        var (k, pub) = NewKey();
        Assert.False(UpdateVerifier.TryVerify(UpdateVerifier.Sign(Good(v), k), pub, Current, Hosts, out _, out var err));
        Assert.Contains("latest", err);
    }

    [Theory]
    [InlineData("http://github.com/x/SafeFrame.msi", "HTTPS")]
    [InlineData("https://evil.example/SafeFrame.msi", "host")]
    [InlineData("https://github.com/x/SafeFrame.exe", ".msi")]
    public void Bad_urls_are_rejected_even_when_signed(string url, string expected)
    {
        var (k, pub) = NewKey();
        Assert.False(UpdateVerifier.TryVerify(UpdateVerifier.Sign(Good(url: url), k), pub, Current, Hosts, out _, out var err));
        Assert.Contains(expected, err);
    }

    [Fact]
    public void Bad_hash_or_size_is_rejected()
    {
        var (k, pub) = NewKey();
        Assert.False(UpdateVerifier.TryVerify(UpdateVerifier.Sign(Good() with { Sha256 = "xyz" }, k), pub, Current, Hosts, out _, out _));
        Assert.False(UpdateVerifier.TryVerify(UpdateVerifier.Sign(Good() with { Size = 0 }, k), pub, Current, Hosts, out _, out _));
        Assert.False(UpdateVerifier.TryVerify(UpdateVerifier.Sign(Good() with { Size = UpdateVerifier.MaxInstallerBytes + 1 }, k), pub, Current, Hosts, out _, out _));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"manifest\":\"!!\",\"signature\":\"AA==\"}")]
    [InlineData("{\"manifest\":\"AA==\",\"signature\":\"AA==\",\"extra\":1}")]
    public void Malformed_envelopes_are_rejected(string json)
    {
        var (_, pub) = NewKey();
        Assert.False(UpdateVerifier.TryVerify(json, pub, Current, Hosts, out _, out _));
    }

    [Fact]
    public void Oversized_envelope_and_missing_key_are_rejected()
    {
        var (_, pub) = NewKey();
        Assert.False(UpdateVerifier.TryVerify(new string(' ', UpdateVerifier.MaxEnvelopeBytes + 1), pub, Current, Hosts, out _, out _));
        Assert.False(UpdateVerifier.TryVerify("{}", Array.Empty<byte>(), Current, Hosts, out _, out var err));
        Assert.Contains("configured", err);
    }
}
