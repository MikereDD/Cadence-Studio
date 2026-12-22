using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadenceStudio.Core.Updates;
using CadenceStudio.Core.Updates.Installer;

// F-08: the production HTTPS transport, end to end with discovery and installer authentication.
// Usage: CadenceStudio.InstallerFeed.Tests [evidence.json]
var location = UpdateIsolationHarness.BindOrInherit("installer-feed-tests");
var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "CadenceStudio-feed-work-" + Guid.NewGuid().ToString("N"))).FullName;
using var key = ECDsa.Create();
key.ImportFromPem(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "test-only-private.pem")));
using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var fingerprint = Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
var results = new List<(string Name, bool Pass, string Detail)>();
const string Current = "1.8.1", Target = "1.8.2";
var fileName = InstallerUpdateProtocol.ExpectedInstallerFileName(Target, UpdateMaterials.Architecture);
var installerUrl = InstallerUpdateProtocol.ExpectedDownloadUrl(Target, fileName);
var manifestUrl = HttpsInstallerUpdateFeed.ManifestEndpoint.ToString();
var installer = RandomNumberGenerator.GetBytes(700_001);
var installerSignature = Sign(installer);
const string Storage = "https://release-assets.githubusercontent.com/github-production-release-asset/1/2?sig=abc%2B";
var second = TimeSpan.FromSeconds(1);

// ---- transport configuration
await Check("T.production-handler-and-endpoints", () =>
{
    using var handler = HttpsInstallerUpdateFeed.CreateHandler();
    Require(!handler.AllowAutoRedirect && handler.AutomaticDecompression == DecompressionMethods.None && !handler.UseCookies, "handler");
    Require(handler.ConnectCallback is null && handler.SslOptions.RemoteCertificateValidationCallback is null && handler.SslOptions.CertificateChainPolicy is null &&
        handler.Credentials is null, "production handler must use the system's own TLS validation");
    foreach (var endpoint in new[] { HttpsInstallerUpdateFeed.ManifestEndpoint, HttpsInstallerUpdateFeed.ManifestSignatureEndpoint })
        Require(endpoint is { Scheme: "https", Host: "raw.githubusercontent.com", IsDefaultPort: true }, endpoint.ToString());
    return Task.FromResult(manifestUrl);
});

// ---- metadata
await Check("M.manifest-and-signature-retrieved-and-authenticated", async () =>
{
    using var github = new LoopbackGitHub();
    var manifest = Publish(github, 10);
    var result = await Discover(github, "ok");
    Require(result.State == InstallerCheckState.UpdateAvailable && result.ManifestBytes!.SequenceEqual(manifest), result.State + " " + result.Message);
    Require(github.Requests.SequenceEqual([manifestUrl, HttpsInstallerUpdateFeed.ManifestSignatureEndpoint.ToString()]), string.Join(",", github.Requests));
    Require(github.Headers.All(h => h.Contains("Cache-Control: no-cache") && !h.Contains("Cookie:") && !h.Contains("Accept-Encoding")), "headers");
    return "exact published bytes, two requests";
});
await Check("M.unpublished-is-unavailable", async () =>
{
    using var github = new LoopbackGitHub();
    Require((await Discover(github, "404")).State == InstallerCheckState.Unavailable, "manifest 404");
    var manifest = Manifest(10);
    github.Route(manifestUrl, manifest);
    Require((await Discover(github, "404")).State == InstallerCheckState.Unavailable, "signature 404");
    return "missing manifest or signature: Unavailable";
});
foreach (var (name, responder) in new (string, LoopbackGitHub.Responder)[]
{
    ("http-500", LoopbackGitHub.Respond(500, [])),
    ("http-206", LoopbackGitHub.Respond(206, Manifest(10))),
    ("redirect-same-origin", LoopbackGitHub.Redirect(manifestUrl + "?again")),
    ("redirect-elsewhere", LoopbackGitHub.Redirect("https://evil.example/installer-manifest.json")),
    ("content-encoding", LoopbackGitHub.Respond(200, Manifest(10), "Content-Encoding: gzip\r\n")),
    ("oversize", LoopbackGitHub.Respond(200, new byte[InstallerUpdateProtocol.MaximumManifestBytes + 1])),
    ("oversize-unsized", LoopbackGitHub.Unsized(new byte[InstallerUpdateProtocol.MaximumManifestBytes + 1])),
    ("empty", LoopbackGitHub.Respond(200, [])),
    ("truncated", LoopbackGitHub.Respond(200, Manifest(10)[..50], contentLength: 500)),
    ("connection-dropped", (_, _) => throw new IOException()),
    ("stalled-body", LoopbackGitHub.Stall(Manifest(10), 50)),
    ("stalled-headers", (_, token) => Task.Delay(Timeout.Infinite, token)),
})
    await Check("M.fails-closed." + name, async () =>
    {
        using var github = new LoopbackGitHub();
        Publish(github, 10);
        github.Route(manifestUrl, responder);
        var clock = Stopwatch.StartNew();
        var result = await Discover(github, name, metadata: second);
        Require(result.State == InstallerCheckState.Failed && result.Selection is null && clock.Elapsed < TimeSpan.FromSeconds(10), result.State + " " + result.Message);
        Require(new ManifestReplayStateStore(Store(name)).Current() is null, "trust state advanced");
        Require(!github.Requests.Any(r => r.Contains("evil")), "followed a metadata redirect");
        return result.Message;
    });
await Check("M.tls-identity-enforced", async () =>
{
    using var wrongName = new LoopbackGitHub("evil.example");
    Publish(wrongName, 10);
    var name = await Discover(wrongName, "tls");
    using var other = new LoopbackGitHub();
    using var github = new LoopbackGitHub();
    Publish(github, 10);
    var root = await Discover(github, "tls", trust: other.Root);
    Require(name.State == InstallerCheckState.Failed && root.State == InstallerCheckState.Failed && wrongName.Requests.IsEmpty && github.Requests.IsEmpty, name.State + " " + root.State);
    return "wrong host name and untrusted root refused before any request was sent";
});
await Check("M.cancellation-is-reported-as-cancellation", async () =>
{
    using var github = new LoopbackGitHub();
    using var cancel = new CancellationTokenSource();
    github.Route(manifestUrl, LoopbackGitHub.Stall(Manifest(10), 50, cancel.Cancel));
    await Throws<OperationCanceledException>(() => Discover(github, "cancel", token: cancel.Token));
    Publish(github, 10);
    Require((await Discover(github, "cancel")).State == InstallerCheckState.UpdateAvailable, "retry");
    return "cancelled mid-body, retry succeeded";
});
await Check("M.invalid-signatures-rejected", async () =>
{
    using var github = new LoopbackGitHub();
    var manifest = Publish(github, 10);
    var signatureUrl = HttpsInstallerUpdateFeed.ManifestSignatureEndpoint.ToString();
    var tampered = (byte[])manifest.Clone();
    tampered[^3] ^= 1;
    var good = Sign(manifest);
    var flipped = (byte[])good.Clone();
    flipped[^1] ^= 1;
    foreach (var (what, body, signature) in new[]
    {
        ("unknown signer", manifest, Sign(manifest, stranger)), ("flipped signature bit", manifest, flipped), ("tampered manifest", tampered, good),
        ("not a signature", manifest, new byte[] { 1, 2, 3 }), ("trailing byte", (byte[])[.. manifest, 32], good)
    })
    {
        github.Route(manifestUrl, body);
        github.Route(signatureUrl, signature);
        var result = await Discover(github, "sig");
        Require(result.State == InstallerCheckState.Rejected && result.Selection is null, what + ": " + result.State + " " + result.Message);
    }
    Require(new ManifestReplayStateStore(Store("sig")).Current() is null, "trust state advanced");
    return "5 variants rejected, trust state untouched";
});
await Check("M.replay-equivocation-and-downgrade-rejected", async () =>
{
    using var github = new LoopbackGitHub();
    Publish(github, 20);
    Require((await Discover(github, "replay")).State == InstallerCheckState.UpdateAvailable, "first");
    Require((await Discover(github, "replay")).State == InstallerCheckState.UpdateAvailable, "same document again");
    Publish(github, 19);
    var older = await Discover(github, "replay");
    Require(older.State == InstallerCheckState.Rejected, "older: " + older.State);
    Publish(github, 20, publishedAt: "2026-12-20T13:00:00Z");
    var twin = await Discover(github, "replay");
    Require(twin.State == InstallerCheckState.Rejected, "equivocation: " + twin.State);
    Publish(github, 21);
    Require((await Discover(github, "replay", installed: "1.8.9")) is { State: InstallerCheckState.Current } newer && newer.Message.Contains("newer"), "downgrade");
    return older.Message + " | " + twin.Message;
});

// ---- installer download
await Check("D.direct-and-redirected-download-authenticated", async () =>
{
    using var github = new LoopbackGitHub();
    var package = await Selected(github, "direct");
    await Download(github, package, "direct");
    github.Route(installerUrl, LoopbackGitHub.Redirect(Storage));
    github.Route(Storage, LoopbackGitHub.Redirect("https://objects.githubusercontent.com/x"));
    github.Route("https://objects.githubusercontent.com/x", LoopbackGitHub.Redirect("/y", 307));
    github.Route("https://objects.githubusercontent.com/y", LoopbackGitHub.Unsized(installer));
    github.Requests.Clear();
    var path = await Download(github, package, "redirected");
    Require(File.ReadAllBytes(path).SequenceEqual(installer) && github.Requests.First() == installerUrl && github.Requests.Contains(Storage), string.Join(",", github.Requests));
    return "direct, and via 3 approved redirects without Content-Length";
});
foreach (var (name, target) in new[]
{
    ("other-host", "https://evil.example/x"), ("plain-http", "http://release-assets.githubusercontent.com/x"),
    ("port", "https://release-assets.githubusercontent.com:8443/x"), ("user-info", "https://a@release-assets.githubusercontent.com/x"),
    ("fragment", "https://release-assets.githubusercontent.com/x#y"), ("suffix-host", "https://release-assets.githubusercontent.com.evil.example/x"),
    ("back-to-github", "https://github.com/other/repo/x"), ("raw-content", "https://raw.githubusercontent.com/other/x"),
    ("relative", "/other/repo/releases/download/x"), ("no-location", ""),
})
    await Check("D.redirect-refused." + name, async () =>
    {
        using var github = new LoopbackGitHub();
        var package = await Selected(github, name);
        github.Route(installerUrl, LoopbackGitHub.Redirect(target));
        github.Dialed.Clear();
        var message = await Refused<InvalidDataException>(github, package, name);
        Require(github.Dialed.SequenceEqual(["github.com:443"]), "dialed " + string.Join(",", github.Dialed));
        return message;
    });
await Check("D.redirect-loop-bounded", async () =>
{
    using var github = new LoopbackGitHub();
    var package = await Selected(github, "loop");
    github.Route(installerUrl, LoopbackGitHub.Redirect(Storage));
    github.Route(Storage, LoopbackGitHub.Redirect(Storage));
    github.Requests.Clear();
    var message = await Refused<InvalidDataException>(github, package, "loop");
    Require(github.Requests.Count == 4, github.Requests.Count + " requests");
    return message;
});
await Check("D.initial-origin-refused", async () =>
{
    using var github = new LoopbackGitHub();
    var feed = Feed(github);
    foreach (var url in new[] { "http://github.com/x", "https://github.com:444/x", "https://evil.example/x", "https://u@github.com/x", "https://github.com/x#f", "file:///c:/x", "relative", "https://raw.githubusercontent.com/x" })
        await Throws<InvalidDataException>(() => feed.DownloadAsync(url, Path.Combine(work, "never.bin"), 5, default));
    Require(github.Dialed.IsEmpty && !File.Exists(Path.Combine(work, "never.bin")), "contacted a server");
    return "8 origins refused without a connection";
});
foreach (var (name, responder, invalid) in new (string, LoopbackGitHub.Responder, bool)[]
{
    ("http-404", LoopbackGitHub.Respond(404, []), false), ("http-503", LoopbackGitHub.Respond(503, []), false),
    ("content-length-mismatch", LoopbackGitHub.Respond(200, installer[..^1]), true),
    ("content-encoding", LoopbackGitHub.Respond(200, installer, "Content-Encoding: br\r\n"), true),
    ("oversize-unsized", LoopbackGitHub.Unsized([.. installer, 1]), true), ("short-unsized", LoopbackGitHub.Unsized(installer[..^1]), true),
    ("interrupted", LoopbackGitHub.Respond(200, installer[..300_000], contentLength: installer.Length), false),
    ("stalled", LoopbackGitHub.Stall(installer, 300_000), false),
})
    await Check("D.failure-leaves-nothing-and-retry-succeeds." + name, async () =>
    {
        using var github = new LoopbackGitHub();
        var package = await Selected(github, name);
        github.Route(installerUrl, responder);
        var message = invalid ? await Refused<InvalidDataException>(github, package, name) : await Refused<IOException>(github, package, name);
        github.Route(installerUrl, installer);
        await Download(github, package, name);
        return message;
    });
await Check("D.corrupted-payloads-refused-before-use", async () =>
{
    using var github = new LoopbackGitHub();
    var package = await Selected(github, "corrupt");
    var bad = (byte[])installer.Clone();
    bad[350_000] ^= 1;
    github.Route(installerUrl, bad);
    var payload = (await Throws<InvalidDataException>(() => Download(github, package, "corrupt-installer"))).Message;
    github.Route(installerUrl, installer);
    var signature = (byte[])installerSignature.Clone();
    signature[^1] ^= 1;
    github.Route(installerUrl + ".sig", signature);
    var detached = (await Throws<InvalidDataException>(() => Download(github, package, "corrupt-signature"))).Message;
    // Every hash in the authenticated manifest agrees, but the detached signature is not the release identity's.
    var foreign = Sign(installer, stranger);
    Publish(github, 11, signature: foreign);
    var forged = await Discover(github, "corrupt");
    var signer = (await Throws<InvalidDataException>(() => Download(github, forged.Selection!.Manifest.Installer, "foreign-signer"))).Message;
    return payload + " | " + detached + " | " + signer;
});
await Check("D.cancellation-mid-download-then-recovery", async () =>
{
    using var github = new LoopbackGitHub();
    var package = await Selected(github, "cancel-download");
    using var cancel = new CancellationTokenSource();
    github.Route(installerUrl, LoopbackGitHub.Stall(installer, 300_000, () => cancel.CancelAfter(200)));
    var path = Path.Combine(work, "cancel-download", package.FileName);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    await Throws<OperationCanceledException>(() => Feed(github).DownloadAsync(package.DownloadUrl, path, package.Size, cancel.Token));
    Require(!File.Exists(path), "partial file left");
    github.Route(installerUrl, installer);
    await Download(github, package, "cancel-download");
    return "nothing left behind, retry authenticated";
});
await Check("D.existing-file-never-overwritten-or-deleted", async () =>
{
    using var github = new LoopbackGitHub();
    var package = await Selected(github, "existing");
    var path = Path.Combine(work, "existing.exe");
    File.WriteAllText(path, "mine");
    await Throws<IOException>(() => Feed(github).DownloadAsync(package.DownloadUrl, path, package.Size, default));
    Require(File.ReadAllText(path) == "mine", "existing file changed");
    return "kept";
});

var failed = results.Count(r => !r.Pass);
Console.WriteLine($"{results.Count - failed}/{results.Count} passed");
if (args.Length > 0)
    File.WriteAllText(Path.GetFullPath(args[0]), JsonSerializer.Serialize(new
    {
        suite = "CadenceStudio.InstallerFeed.Tests", utc = DateTimeOffset.UtcNow, transport = "loopback TLS, qualification trust anchor; not production HTTPS verification",
        isolationRoot = location.ProfileRoot, passed = results.Count - failed, failed, results = results.Select(r => new { name = r.Name, pass = r.Pass, detail = r.Detail })
    }, new JsonSerializerOptions { WriteIndented = true }));
return failed == 0 ? 0 : 1;

async Task Check(string name, Func<Task<string>> body)
{
    try { var detail = await body(); results.Add((name, true, detail)); Console.WriteLine($"PASS {name} {detail}"); }
    catch (Exception exception) { results.Add((name, false, exception.Message)); Console.WriteLine($"FAIL {name}: {exception}"); }
}
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException("Requirement failed: " + message); }
static async Task<T> Throws<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T expected) { return expected; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
byte[] Sign(byte[] bytes, ECDsa? signer = null) => (signer ?? key).SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
string Store(string label) => Path.Combine(work, "trust-" + label);
HttpsInstallerUpdateFeed Feed(LoopbackGitHub github, TimeSpan? metadata = null, System.Security.Cryptography.X509Certificates.X509Certificate2? trust = null, TimeSpan? download = null) =>
    new(github.Attach(HttpsInstallerUpdateFeed.CreateHandler(), trust), metadata ?? TimeSpan.FromSeconds(15), download ?? TimeSpan.FromSeconds(30));
Task<InstallerCheckResult> Discover(LoopbackGitHub github, string store, string installed = Current, TimeSpan? metadata = null,
    System.Security.Cryptography.X509Certificates.X509Certificate2? trust = null, CancellationToken token = default) =>
    new InstallerUpdateDiscovery(Feed(github, metadata, trust), new ManifestReplayStateStore(Store(store))).CheckAsync(installed, token);
byte[] Publish(LoopbackGitHub github, long sequence, string publishedAt = "2026-12-20T12:00:00Z", byte[]? signature = null)
{
    var manifest = Manifest(sequence, publishedAt, signature);
    github.Route(manifestUrl, manifest);
    github.Route(HttpsInstallerUpdateFeed.ManifestSignatureEndpoint.ToString(), Sign(manifest));
    github.Route(installerUrl, installer);
    github.Route(installerUrl + ".sig", signature ?? installerSignature);
    return manifest;
}
async Task<InstallerPackage> Selected(LoopbackGitHub github, string store)
{
    Publish(github, 10);
    var result = await Discover(github, "select-" + store);
    Require(result.State == InstallerCheckState.UpdateAvailable, result.Message);
    return result.Selection!.Manifest.Installer;
}
// The product's own download-and-authenticate step.
async Task<string> Download(LoopbackGitHub github, InstallerPackage package, string label)
{
    var directory = Directory.CreateDirectory(Path.Combine(work, "materials-" + label)).FullName;
    var path = Path.Combine(directory, package.FileName);
    await InstallerUpdateHandoff.DownloadMaterialsAsync(Feed(github, download: TimeSpan.FromSeconds(3)), package, path, path + ".sig", default);
    return path;
}
async Task<string> Refused<T>(LoopbackGitHub github, InstallerPackage package, string label) where T : Exception
{
    var exception = await Throws<T>(() => Download(github, package, label));
    var left = Directory.GetFiles(Path.Combine(work, "materials-" + label));
    Require(left.Length == 0, "left behind: " + string.Join(",", left));
    return exception.Message;
}
byte[] Manifest(long sequence, string publishedAt = "2026-12-20T12:00:00Z", byte[]? signature = null)
{
    var detached = signature ?? installerSignature;
    return Encoding.UTF8.GetBytes(new JsonObject
    {
        ["schemaVersion"] = 4, ["manifestSequence"] = sequence, ["appId"] = "cadence-studio", ["displayName"] = "Cadence Studio",
        ["platform"] = "windows", ["architecture"] = UpdateMaterials.Architecture, ["channel"] = "stable", ["version"] = Target,
        ["publishedAt"] = publishedAt, ["minimumVersion"] = Current, ["updaterProtocolVersion"] = 4,
        ["minimumUpdaterProtocolVersion"] = 4, ["mandatory"] = false, ["mandatoryReason"] = null,
        ["releaseNotesUrl"] = "docs/releases/v" + Target + ".md", ["changelogUrl"] = "CHANGELOG.md",
        ["installer"] = new JsonObject
        {
            ["packageKind"] = "inno-setup", ["installScope"] = "per-user", ["innoAppId"] = InstallerUpdateProtocol.InnoAppId,
            ["fileName"] = fileName, ["downloadUrl"] = installerUrl, ["size"] = installer.Length, ["sha256"] = Hex(installer),
            ["signature"] = new JsonObject
            {
                ["algorithm"] = "ecdsa-sha256", ["fileName"] = fileName + ".sig", ["downloadUrl"] = installerUrl + ".sig",
                ["size"] = detached.Length, ["sha256"] = Hex(detached), ["keyId"] = "cadence-test-only", ["publicKeySha256"] = fingerprint
            },
            ["authenticodeSignerThumbprint"] = null
        },
        ["source"] = new JsonObject { ["repositoryUrl"] = "https://github.com/MikereDD/Cadence-Studio", ["tag"] = "v" + Target, ["commit"] = new string('a', 40) },
        ["rollback"] = new JsonObject { ["supported"] = true, ["retainVersions"] = 1, ["minimumRollbackVersion"] = Current }
    }.ToJsonString());
}
