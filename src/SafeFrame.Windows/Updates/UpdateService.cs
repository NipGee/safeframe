using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using SafeFrame.Core.Games;
using SafeFrame.Core.Updates;

namespace SafeFrame.Windows.Updates;

/// <summary>Release-time settings baked into the assembly (see SafeFrame.Windows.csproj). Empty in development builds.</summary>
public sealed record UpdateConfig(string ManifestUrl, byte[] PublicKey, IReadOnlyCollection<string> AllowedHosts)
{
    public bool IsConfigured => ManifestUrl.Length > 0 && PublicKey.Length > 0;

    public static UpdateConfig FromAssembly()
    {
        string Get(string key) => typeof(UpdateConfig).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == key)?.Value ?? "";
        byte[] key;
        try { key = Convert.FromBase64String(Get("SafeFrame.UpdatePublicKey")); } catch (FormatException) { key = Array.Empty<byte>(); }
        var hosts = Get("SafeFrame.UpdateHosts").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new UpdateConfig(Get("SafeFrame.UpdateManifestUrl"), key, hosts);
    }

    public static Version CurrentVersion =>
        typeof(UpdateConfig).Assembly.GetName().Version ?? new Version(0, 0);
}

public sealed record UpdateCheckResult(bool Available, UpdateManifest? Manifest, string Message);

/// <summary>
/// User-initiated only: SafeFrame never checks in the background. The request carries no
/// identifiers (generic User-Agent, no cookies, no query string). Installation requires the
/// downloaded MSI to match the signed hash and size AND carry the same Authenticode signer as
/// the running app; development (unsigned) builds therefore can't install updates.
/// </summary>
public sealed class UpdateService
{
    private readonly UpdateConfig _config;
    private readonly HttpClient _http;
    private readonly IExecutableInspector _inspector;
    private readonly Version _current;

    public UpdateService(UpdateConfig config, HttpClient http, IExecutableInspector inspector, Version? currentVersion = null)
    {
        _config = config;
        _http = http;
        _inspector = inspector;
        _current = currentVersion ?? UpdateConfig.CurrentVersion;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SafeFrame");
        _http.Timeout = TimeSpan.FromSeconds(60);
    }

    public bool IsConfigured => _config.IsConfigured;

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct)
    {
        if (!_config.IsConfigured) return new(false, null, "Updates aren't configured in this build (development build).");
        string text;
        try
        {
            using var resp = await _http.GetAsync(_config.ManifestUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return new(false, null, $"The update server answered {(int)resp.StatusCode}.");
            if (resp.Content.Headers.ContentLength > UpdateVerifier.MaxEnvelopeBytes) return new(false, null, "Update information is too large.");
            var bytes = await ReadCapped(await resp.Content.ReadAsStreamAsync(ct), UpdateVerifier.MaxEnvelopeBytes, ct);
            if (bytes is null) return new(false, null, "Update information is too large.");
            text = System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        { return new(false, null, "Couldn't reach the update server: " + ex.Message); }

        var ok = UpdateVerifier.TryVerify(text, _config.PublicKey, _current, _config.AllowedHosts, out var m, out var error);
        return ok ? new(true, m, $"SafeFrame {m!.Version} is available.") : new(false, null, error);
    }

    /// <summary>Downloads and verifies the installer. Returns its path; throws if any check fails (the file is then deleted).</summary>
    public async Task<string> DownloadAsync(UpdateManifest m, string downloadDirectory, CancellationToken ct)
    {
        Directory.CreateDirectory(downloadDirectory);
        var path = Path.Combine(downloadDirectory, $"SafeFrame-{m.Version}.msi");
        if (File.Exists(path)) File.Delete(path);
        try
        {
            using (var resp = await _http.GetAsync(m.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buf = new byte[81920];
                long total = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    total += n;
                    if (total > m.Size) throw new InvalidOperationException("The download is larger than the signed size.");
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                }
                if (total != m.Size) throw new InvalidOperationException("The download is incomplete.");
            }
            VerifyInstaller(path, m);
            return path;
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { }
            throw;
        }
    }

    public void VerifyInstaller(string path, UpdateManifest m)
    {
        string hash;
        using (var fs = File.OpenRead(path)) hash = Convert.ToHexString(SHA256.HashData(fs));
        if (!string.Equals(hash, m.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The installer doesn't match the signed update information.");
        var installer = _inspector.Inspect(path);
        var self = _inspector.Inspect(Environment.ProcessPath ?? throw new InvalidOperationException("Unknown app path."));
        if (!self.SignatureValid)
            throw new InvalidOperationException("This is an unsigned development build; it can't verify installers and won't install updates.");
        if (!installer.SignatureValid || installer.SignerSubject is null || !string.Equals(installer.SignerSubject, self.SignerSubject, StringComparison.Ordinal))
            throw new InvalidOperationException("The installer isn't signed by the same publisher as SafeFrame.");
    }

    /// <summary>
    /// Starts the verified MSI with Windows Installer (which shows its own UI and UAC prompt).
    /// The file is locked against writes/deletes and re-hashed through that same handle first, and
    /// the lock is held until msiexec exits, so it can't be swapped between check and install.
    /// </summary>
    public static void LaunchInstaller(string verifiedMsiPath, UpdateManifest m)
    {
        var lockHandle = new FileStream(verifiedMsiPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(lockHandle));
            if (!string.Equals(hash, m.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The installer changed after it was verified; it was not started.");

            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = false };
            psi.ArgumentList.Add("/i");
            psi.ArgumentList.Add(verifiedMsiPath);
            var p = Process.Start(psi) ?? throw new InvalidOperationException("Windows Installer didn't start.");
            _ = Task.Run(async () =>
            {
                using (p)
                using (lockHandle)
                {
                    try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromHours(2)); }
                    catch (TimeoutException) { }
                }
            });
        }
        catch
        {
            lockHandle.Dispose();
            throw;
        }
    }

    private static async Task<byte[]?> ReadCapped(Stream s, int max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}
