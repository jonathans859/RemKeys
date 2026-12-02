using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RemKeysAgent;

/// <summary>
/// One build on offer, as described by the signed feed. Everything the agent
/// later trusts about the download — where it is, how big, which bytes — comes
/// from here, and this only exists once the signature has checked out.
/// </summary>
public sealed class UpdateManifest
{
    /// <summary>Which package this is. Guards against a validly signed manifest
    /// for something else ever being read as an agent update.</summary>
    [JsonPropertyName("product")] public string Product { get; set; } = string.Empty;

    /// <summary>"1.0.512".</summary>
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;

    /// <summary>512 — the commit count, the number that is actually compared.</summary>
    [JsonPropertyName("build")] public int Build { get; set; }

    [JsonPropertyName("commit")] public string Commit { get; set; } = string.Empty;

    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;

    /// <summary>Lower-case hex SHA-256 of the zip.</summary>
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")] public long Size { get; set; }

    /// <summary>Subjects of the agent commits since the previous published build.</summary>
    [JsonPropertyName("notes")] public List<string> Notes { get; set; } = new();
}

/// <summary>
/// The Windows update feed: an <c>update.json</c> on the rolling
/// <c>windows-updates</c> prerelease, written by <c>deploy-windows.yml</c>.
///
/// The file is an envelope — <c>{"manifest": base64, "signature": base64}</c> —
/// so the signature covers exact bytes rather than a re-serialisation of them.
/// The signature is ECDSA P-256 over SHA-256 (DER), made with the
/// <c>WINDOWS_UPDATE_SIGNING_KEY</c> secret and checked against the public key
/// embedded in this exe. Not Ed25519 like the Mac's Sparkle feed: .NET 8 has
/// no Ed25519, and P-256 keeps the agent free of third-party packages.
///
/// HTTPS alone would not be enough. It proves the file came from GitHub, not
/// that this project built it, and what it delivers runs elevated — or as
/// LocalSystem, with lock-screen support on.
/// </summary>
public static class UpdateFeed
{
    public const string DefaultFeedUrl =
        "https://github.com/jonathans859/RemKeys/releases/download/windows-updates/update.json";

    public const string ProductName = "RemKeysAgent-win-x64";

    /// <summary>Generous for a self-contained build (~70 MB) and still a ceiling.</summary>
    public const long MaxPackageBytes = 400L * 1024 * 1024;

    private const string PublicKeyResource = "update-signing-public.pem";

    /// <summary>
    /// The build number of a CI version string ("1.0.512" → 512). Anything
    /// else — "1.0.0-dev" from a local build in particular — has none, and a
    /// build without one never updates itself.
    /// </summary>
    public static bool TryParseBuild(string version, out int build)
    {
        build = 0;
        var match = Regex.Match(version ?? string.Empty, @"^1\.0\.(\d+)$");
        return match.Success && int.TryParse(match.Groups[1].Value, out build) && build > 0;
    }

    public static string FeedUrl(RemKeysOptions options) =>
        string.IsNullOrWhiteSpace(options.UpdateFeedUrl) ? DefaultFeedUrl : options.UpdateFeedUrl.Trim();

    public static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"RemKeysAgent/{AgentVersion.Version}");
        return client;
    }

    /// <summary>Download the feed and return its manifest, or throw saying why not.</summary>
    public static async Task<UpdateManifest> FetchAsync(HttpClient client, string feedUrl, CancellationToken cancellationToken)
    {
        // A cache-buster: the release asset sits behind a CDN, and a stale
        // copy would hide a build for no reason.
        var separator = feedUrl.Contains('?') ? '&' : '?';
        var bytes = await client.GetByteArrayAsync(
            $"{feedUrl}{separator}t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}", cancellationToken);
        return Verify(bytes);
    }

    /// <summary>
    /// Check the envelope's signature and parse what it signs. Public so the
    /// rule lives in one place for both the tray's check and the elevated stager.
    /// </summary>
    public static UpdateManifest Verify(byte[] envelopeBytes)
    {
        Envelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(envelopeBytes);
        }
        catch (JsonException ex)
        {
            throw new UpdateException("The update feed is not valid JSON.", ex);
        }
        if (envelope is null || string.IsNullOrEmpty(envelope.Manifest) || string.IsNullOrEmpty(envelope.Signature))
        {
            throw new UpdateException("The update feed is missing its manifest or its signature.");
        }

        byte[] manifestBytes, signature;
        try
        {
            manifestBytes = Convert.FromBase64String(envelope.Manifest);
            signature = Convert.FromBase64String(envelope.Signature);
        }
        catch (FormatException ex)
        {
            throw new UpdateException("The update feed is not encoded correctly.", ex);
        }

        using (var key = ECDsa.Create())
        {
            key.ImportFromPem(ReadPublicKey());
            if (!key.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.Rfc3279DerSequence))
            {
                throw new UpdateException(
                    "The update feed's signature does not match this agent's update key, so it was ignored.");
            }
        }

        UpdateManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UpdateManifest>(manifestBytes);
        }
        catch (JsonException ex)
        {
            throw new UpdateException("The signed update manifest could not be read.", ex);
        }

        if (manifest is null
            || manifest.Product != ProductName
            || !TryParseBuild(manifest.Version, out var build) || build != manifest.Build
            || !manifest.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || manifest.Sha256.Length != 64
            || manifest.Size <= 0 || manifest.Size > MaxPackageBytes)
        {
            throw new UpdateException("The signed update manifest is incomplete or not for this agent.");
        }

        manifest.Sha256 = manifest.Sha256.ToLowerInvariant();
        return manifest;
    }

    /// <summary>
    /// Download the zip the manifest names into <paramref name="path"/> and
    /// check its size and hash. The partial file is removed on any failure.
    /// </summary>
    public static async Task DownloadAsync(HttpClient client, UpdateManifest manifest, string path,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(manifest.Url, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > manifest.Size)
                    {
                        throw new UpdateException("The download is larger than the signed manifest says.");
                    }
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                if (total != manifest.Size)
                {
                    throw new UpdateException("The download is smaller than the signed manifest says.");
                }
            }

            string actual;
            await using (var check = File.OpenRead(path))
            {
                actual = Convert.ToHexString(await SHA256.HashDataAsync(check, cancellationToken)).ToLowerInvariant();
            }
            if (actual != manifest.Sha256)
            {
                throw new UpdateException("The download does not match the signed manifest's checksum.");
            }
        }
        catch
        {
            try { File.Delete(path); } catch { /* best effort */ }
            throw;
        }
    }

    private static string ReadPublicKey()
    {
        using var stream = typeof(UpdateFeed).Assembly.GetManifestResourceStream(PublicKeyResource)
            ?? throw new UpdateException("This build has no update key embedded.");
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return reader.ReadToEnd();
    }

    private sealed class Envelope
    {
        [JsonPropertyName("manifest")] public string Manifest { get; set; } = string.Empty;
        [JsonPropertyName("signature")] public string Signature { get; set; } = string.Empty;
    }
}

/// <summary>An update step that failed for a reason worth showing the user as is.</summary>
public sealed class UpdateException : Exception
{
    public UpdateException(string message, Exception? inner = null) : base(message, inner) { }
}
