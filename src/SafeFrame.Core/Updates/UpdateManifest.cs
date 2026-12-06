using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafeFrame.Core.Updates;

/// <summary>What a release publishes. Signed as exact UTF-8 bytes, so no JSON canonicalisation is needed.</summary>
public sealed record UpdateManifest
{
    public required string Version { get; init; }
    public required string InstallerUrl { get; init; }
    public required string Sha256 { get; init; }
    public required long Size { get; init; }
    public string Notes { get; init; } = "";
    public DateTimeOffset Published { get; init; }
}

/// <summary>Wire format: { "manifest": base64(manifest JSON bytes), "signature": base64(ECDSA P-256 / SHA-256, IEEE P1363) }.</summary>
public sealed record SignedManifestEnvelope
{
    public required string Manifest { get; init; }
    public required string Signature { get; init; }
}

/// <summary>
/// Verifies a signed update manifest. Nothing in the manifest is trusted until the signature
/// checks out against the public key compiled into SafeFrame. Downgrades, non-HTTPS URLs and
/// hosts outside the allowlist are refused.
/// </summary>
public static class UpdateVerifier
{
    public const int MaxEnvelopeBytes = 64 * 1024;
    public const long MaxInstallerBytes = 500L * 1024 * 1024;

    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static bool TryVerify(string envelopeJson, byte[] publicKeySpki, Version currentVersion, IReadOnlyCollection<string> allowedHosts,
        out UpdateManifest? manifest, out string error)
    {
        manifest = null;
        if (publicKeySpki.Length == 0) { error = "Updates aren't configured in this build."; return false; }
        if (Encoding.UTF8.GetByteCount(envelopeJson) > MaxEnvelopeBytes) { error = "Update information is too large."; return false; }

        byte[] body, sig;
        try
        {
            var env = JsonSerializer.Deserialize<SignedManifestEnvelope>(envelopeJson, Strict) ?? throw new JsonException();
            body = Convert.FromBase64String(env.Manifest);
            sig = Convert.FromBase64String(env.Signature);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentNullException)
        { error = "Update information is malformed."; return false; }

        using (var ecdsa = ECDsa.Create())
        {
            try { ecdsa.ImportSubjectPublicKeyInfo(publicKeySpki, out _); }
            catch (CryptographicException) { error = "Update key is invalid."; return false; }
            if (!ecdsa.VerifyData(body, sig, HashAlgorithmName.SHA256))
            { error = "Update information failed its signature check and was ignored."; return false; }
        }

        UpdateManifest m;
        try { m = JsonSerializer.Deserialize<UpdateManifest>(body, Strict) ?? throw new JsonException(); }
        catch (JsonException) { error = "Signed update information is malformed."; return false; }

        if (!System.Version.TryParse(m.Version, out var v)) { error = "Invalid version."; return false; }
        if (v <= currentVersion) { error = $"You have the latest version ({currentVersion})."; manifest = m; return false; }
        if (!Uri.TryCreate(m.InstallerUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
        { error = "The update download address isn't HTTPS."; return false; }
        if (!allowedHosts.Contains(url.Host, StringComparer.OrdinalIgnoreCase)) { error = "The update download host isn't trusted."; return false; }
        if (!url.AbsolutePath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) { error = "The update isn't an .msi installer."; return false; }
        if (m.Sha256.Length != 64 || !m.Sha256.All(Uri.IsHexDigit)) { error = "Invalid installer hash."; return false; }
        if (m.Size <= 0 || m.Size > MaxInstallerBytes) { error = "Invalid installer size."; return false; }

        manifest = m;
        error = "";
        return true;
    }

    /// <summary>Release tooling: sign manifest bytes (used by tests and scripts/New-UpdateManifest).</summary>
    public static string Sign(UpdateManifest manifest, ECDsa privateKey)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(manifest, Strict);
        var sig = privateKey.SignData(body, HashAlgorithmName.SHA256);
        return JsonSerializer.Serialize(new SignedManifestEnvelope { Manifest = Convert.ToBase64String(body), Signature = Convert.ToBase64String(sig) }, Strict);
    }
}
