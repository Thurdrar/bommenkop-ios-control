using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Bommenkop;

public sealed record SignedLauncherRelease(string Payload, string Signature);

public sealed record LauncherRelease(int Schema, string Product, string Version, long Size, string Sha256)
{
    [JsonIgnore]
    public string FileName => $"Bommenkop-Player-Setup-{Version}.msi";
    [JsonIgnore]
    public Uri DownloadUrl => new(new Uri(Pack.Endpoint), FileName);
}

public static partial class LauncherUpdates
{
    public const long MaximumBytes = 150L * 1024 * 1024;
    public const string PublicKey = """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEA29bQMaU89Abi/mUBzSfZ
        NJp2QCFTKcSLXHtHeU0kzShUkQH64VkAngkXk1gi3WafoRMw9RZBALVbd6owDw4o
        BLjp+cbYUv8+bFHOnkCN8iCS5VY7Bptbe5p7EgUhh8airGZAw1mX26X9LNjaSeCh
        lrvuRmujGHYakYmiaqyTx+gBsAGI2hSjKTpLrudFsPR6wEZnafRUBKNNoRNVMNS2
        HZS/pmxS5N6QPdS2hMjsbaHbpQU8C9X4YuvCnetuqn8W3Lv7RlB1GyaSk7Q9vz0F
        AV3xZToWrL0QkcVxMUWk9Rtho0bdClwLK17/rvCJA2SYg+06hMROaBOo+x2ZZ8cY
        tt+AEqi6Jk6Gjwg0YM4RZ85QFGI3+fxlDSe7B7ZlQ1rNKIYSiGuEiyV7Wb3QZwRW
        ZtYjpOv+SK2np/ZkG4OKUs7pxHC3PYUO88ZtVtyxNpbPS4/tkBcnaJaHA3S6ol9Q
        4jRU3oqi+b2wodlKSnyJmDq+swgX2Tmjvrr0ypVZOGv1AgMBAAE=
        -----END PUBLIC KEY-----
        """;

    public static Version ParseVersion(string value)
    {
        if (value is null || !VersionPattern().IsMatch(value) || !Version.TryParse(value, out Version? version)
            || version.Major > 255 || version.Minor > 255 || version.Build > 65535)
            throw new InvalidDataException("The launcher version is invalid.");
        return version;
    }

    public static LauncherRelease Verify(SignedLauncherRelease signed)
    {
        try
        {
            if (signed.Payload is null || signed.Payload.Length > 8192 || signed.Signature is null || signed.Signature.Length > 1024)
                throw new InvalidDataException("The launcher update document is invalid.");
            byte[] payload = Convert.FromBase64String(signed.Payload);
            using var rsa = RSA.Create();
            rsa.ImportFromPem(PublicKey);
            if (!rsa.VerifyData(payload, Convert.FromBase64String(signed.Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new InvalidDataException("The launcher update signature could not be verified.");
            LauncherRelease release = JsonSerializer.Deserialize<LauncherRelease>(payload, Pack.Json)
                ?? throw new InvalidDataException("The launcher update document is empty.");
            Validate(release);
            return release;
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException)
        {
            throw new InvalidDataException("The launcher update signature or document is invalid.", error);
        }
    }

    public static void Validate(LauncherRelease release)
    {
        ParseVersion(release.Version);
        if (release.Schema != 1 || release.Product != "Player" || release.Size is < 1_000_000 or > MaximumBytes
            || release.Sha256 is null || !DigestPattern().IsMatch(release.Sha256))
            throw new InvalidDataException("The launcher update is invalid or belongs to a different application.");
    }

    public static async Task<bool> MatchesAsync(string path, LauncherRelease release, CancellationToken token)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != release.Size) return false;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        byte[] digest = await SHA256.HashDataAsync(file, token);
        return CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(release.Sha256));
    }

    public static async Task<string> DownloadAsync(LauncherRelease release, string directory,
        IProgress<InstallProgress> progress, CancellationToken token, HttpMessageHandler? transport = null)
    {
        Validate(release);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        token = deadline.Token;
        Directory.CreateDirectory(directory);
        string final = Path.Combine(directory, release.FileName);
        if (await MatchesAsync(final, release, token)) return final;
        string partial = Path.Combine(directory, ".download-" + Guid.NewGuid().ToString("N") + ".partial");
        using var http = new HttpClient(transport ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromMinutes(5),
        };
        try
        {
            using var response = await http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException($"The launcher download returned HTTP {(int)response.StatusCode}. Please retry.");
            if (response.Content.Headers.ContentLength is { } advertised && advertised != release.Size)
                throw new InvalidDataException("The launcher download has a different size from its signed release.");
            await using (Stream source = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                var buffer = new byte[65536];
                long total = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > release.Size) throw new InvalidDataException("The launcher download exceeded its signed size.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    progress.Report(new InstallProgress((int)total, (int)release.Size,
                        $"Downloading launcher {release.Version} · {(100d * total / release.Size).ToString("N0", CultureInfo.CurrentCulture)}%"));
                }
                if (total != release.Size) throw new InvalidDataException("The launcher download was incomplete. Please retry.");
            }
            if (!await MatchesAsync(partial, release, token))
                throw new InvalidDataException("The launcher download did not pass its SHA-256 check. Your current launcher is unchanged.");
            token.ThrowIfCancellationRequested();
            File.Move(partial, final, overwrite: true);
            return final;
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    [GeneratedRegex(@"\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();
}
