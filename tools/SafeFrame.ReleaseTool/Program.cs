using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using SafeFrame.Core.Updates;

// Maintainer tool. Uses the same UpdateVerifier code as the app, so a manifest that passes
// "verify" here is exactly what the app accepts.
//
//   safeframe-release keygen <private-key.pem>
//   safeframe-release sign --key <pem> --version 1.2.3 --url https://.../SafeFrame-1.2.3-x64.msi --msi <file> [--notes "..."] --out manifest.json
//   safeframe-release verify --manifest manifest.json --public-key <base64 SPKI> --hosts github.com[,..] [--current 0.0.0]

return Run(args);

static int Run(string[] args)
{
    try
    {
        return args.FirstOrDefault() switch
        {
            "keygen" when args.Length == 2 => KeyGen(args[1]),
            "sign" => Sign(Options(args)),
            "verify" => Verify(Options(args)),
            _ => Usage(),
        };
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or CryptographicException or UnauthorizedAccessException or KeyNotFoundException)
    {
        Console.Error.WriteLine("error: " + ex.Message);
        return 1;
    }
}

static int Usage()
{
    Console.Error.WriteLine("""
        safeframe-release keygen <private-key.pem>
        safeframe-release sign --key <pem> --version X.Y.Z --url <https .msi url> --msi <file> [--notes text] --out <manifest.json>
        safeframe-release verify --manifest <file> --public-key <base64> --hosts <h1,h2> [--current X.Y.Z]
        """);
    return 64;
}

static Dictionary<string, string> Options(string[] args)
{
    var d = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 1; i < args.Length; i += 2)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            throw new ArgumentException($"Unexpected argument '{args[i]}'.");
        if (!d.TryAdd(args[i][2..], args[i + 1])) throw new ArgumentException($"Duplicate option {args[i]}.");
    }
    return d;
}

static int KeyGen(string path)
{
    if (File.Exists(path)) throw new IOException($"{path} already exists; refusing to overwrite a key.");
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var pem = key.ExportPkcs8PrivateKeyPem();
    using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
    using (var w = new StreamWriter(fs)) w.Write(pem);
    RestrictToCurrentUser(path);
    Console.WriteLine($"Private key written to {path} (readable only by you). Keep it out of source control;");
    Console.WriteLine("store it as a CI secret (SAFEFRAME_UPDATE_KEY_PEM).");
    Console.WriteLine();
    Console.WriteLine("Public key (pass to Build-Release.ps1 -UpdatePublicKey):");
    Console.WriteLine(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    return 0;
}

static void RestrictToCurrentUser(string path)
{
    if (!OperatingSystem.IsWindows()) return;
    var me = WindowsIdentity.GetCurrent().User!;
    var sec = new FileSecurity();
    sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
    sec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
    new FileInfo(path).SetAccessControl(sec);
}

static int Sign(Dictionary<string, string> o)
{
    using var key = ECDsa.Create();
    key.ImportFromPem(File.ReadAllText(o["key"]));
    var msi = o["msi"];
    var manifest = new UpdateManifest
    {
        Version = o["version"],
        InstallerUrl = o["url"],
        Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(msi))),
        Size = new FileInfo(msi).Length,
        Notes = o.GetValueOrDefault("notes", ""),
        Published = DateTimeOffset.UtcNow,
    };
    var envelope = UpdateVerifier.Sign(manifest, key);

    // Self-check with the app's own verifier before writing anything.
    var host = new Uri(manifest.InstallerUrl).Host;
    if (!UpdateVerifier.TryVerify(envelope, key.ExportSubjectPublicKeyInfo(), new Version(0, 0), new[] { host }, out _, out var err))
        throw new ArgumentException("The manifest would be rejected by SafeFrame: " + err);

    File.WriteAllText(o["out"], envelope);
    Console.WriteLine($"Signed manifest written to {o["out"]} ({manifest.Version}, {manifest.Size} bytes, SHA-256 {manifest.Sha256}).");
    return 0;
}

static int Verify(Dictionary<string, string> o)
{
    var current = Version.Parse(o.GetValueOrDefault("current", "0.0.0"));
    var hosts = o["hosts"].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (UpdateVerifier.TryVerify(File.ReadAllText(o["manifest"]), Convert.FromBase64String(o["public-key"]), current, hosts, out var m, out var err))
    {
        Console.WriteLine($"OK: {m!.Version} -> {m.InstallerUrl} ({m.Size} bytes, SHA-256 {m.Sha256})");
        return 0;
    }
    Console.Error.WriteLine("REJECTED: " + err);
    return 2;
}
