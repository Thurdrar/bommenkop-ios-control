using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bommenkop;

public sealed record ModFile(string Name, string Sha256, long Size, string Url, int ProjectId, int FileId)
{
    public string Provider { get; init; } = "curseforge";
    public string? SourceProject { get; init; }
    public string? SourceVersion { get; init; }
}

public sealed record Release(int Schema, string Version, string Minecraft, string Neoforge, string Server,
    string Notes, List<ModFile> Mods)
{
    public SignedLauncherRelease? Launcher { get; init; }
    public string? DeploymentId { get; init; }
    // Kept separate so older launchers can read the manifest and offer their signed app upgrade first.
    public List<ModFile> OwnedMods { get; init; } = [];
}

public sealed record PublishedRelease(long Id, Release Release);
public sealed record PublishRequest(long PreviousId, Release Release);

public static partial class Pack
{
    public const string LegacyEndpoint = "https://arcanoxis.com/bommenkop/api.php";
    public const string Endpoint = "https://arcanoxis.com/bommenkop/api-v2.php";
    public const string Server = "kjsmc02.koopjeserver.nl:28820";
    public const string Minecraft = "1.21.1";
    public const string NeoForge = "21.1.265";
    public const int ManifestLimit = 2 * 1024 * 1024;
    public const long ModLimit = 512L * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly string Data = Environment.GetEnvironmentVariable("BOMMENKOP_DATA") is { Length: > 0 } data
        ? Path.GetFullPath(data) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bommenkop");

    public static void Validate(Release release)
    {
        if (release.Schema is not (1 or 2) || release.Minecraft != Minecraft || !IsNeoForge(release.Neoforge) || release.Server != Server)
            throw new InvalidDataException("The release targets a different Minecraft installation or server.");
        if (release.Version is null || !VersionPattern().IsMatch(release.Version)
            || release.Notes is null || release.Notes.Length > 4000 || release.Mods is not { Count: > 0 and <= 500 }
            || release.OwnedMods is null || release.OwnedMods.Count > 20 || release.Mods.Count + release.OwnedMods.Count > 500)
            throw new InvalidDataException("The release version, notes or mod list is invalid.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projects = new HashSet<string>(StringComparer.Ordinal);
        foreach (ModFile mod in Files(release))
        {
            ValidateFile(mod);
            if (mod is null || mod.Name is null || !NamePattern().IsMatch(mod.Name) || !names.Add(mod.Name)
                || mod.Sha256 is null || !DigestPattern().IsMatch(mod.Sha256) || mod.Size is <= 0 or > ModLimit
                || (release.Schema == 1 && mod.Provider != "curseforge") || !projects.Add(ProjectKey(mod))
                || !Uri.TryCreate(mod.Url, UriKind.Absolute, out Uri? url) || !IsDownloadUrl(url, mod))
                throw new InvalidDataException($"Invalid or duplicate mod in the release: {mod?.Name ?? "unknown"}.");
        }
        if (release.Mods.Any(m => m.Provider == "bommenkop") || release.OwnedMods.Any(m => m.Provider != "bommenkop"))
            throw new InvalidDataException("First-party mods must use the separate Bommenkop mod channel.");
    }

    public static List<ModFile> Files(Release release) => [..release.Mods, ..release.OwnedMods];

    public static void ValidateFile(ModFile mod)
    {
        if (mod is null || mod.Name is null || !NamePattern().IsMatch(mod.Name)
            || mod.Sha256 is null || !DigestPattern().IsMatch(mod.Sha256) || mod.Size is <= 0 or > ModLimit
            || !Uri.TryCreate(mod.Url, UriKind.Absolute, out Uri? uri) || !IsDownloadUrl(uri, mod))
            throw new InvalidDataException("The mod has invalid integrity or source metadata.");
    }

    public static string ProjectKey(ModFile mod) => mod.Provider == "bommenkop" ? "bk:" + mod.SourceProject : mod.ProjectId > 0 ? "cf:" + mod.ProjectId
        : "mr:" + mod.SourceProject;

    public static bool IsDownloadUrl(Uri uri, ModFile mod)
    {
        if (mod.Provider == "bommenkop")
            return mod.ProjectId == 0 && mod.FileId == 0 && mod.SourceProject is not null && mod.SourceVersion is not null
                && OwnedIdPattern().IsMatch(mod.SourceProject) && VersionPattern().IsMatch(mod.SourceVersion)
                && mod.Sha256 is not null && DigestPattern().IsMatch(mod.Sha256)
                && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
                && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.IdnHost == "arcanoxis.com"
                && Uri.UnescapeDataString(uri.AbsolutePath) == $"/bommenkop/mods/{mod.Sha256}/{mod.Name}";
        if (mod.Provider == "curseforge") return mod.ProjectId > 0 && mod.FileId > 0 && IsDownloadUrl(uri, mod.FileId, mod.Name);
        if (mod.Provider != "modrinth" || mod.ProjectId < 0 || mod.FileId != 0
            || mod.SourceProject is null || mod.SourceVersion is null
            || !SourceIdPattern().IsMatch(mod.SourceProject) || !SourceIdPattern().IsMatch(mod.SourceVersion)) return false;
        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0
            && uri.Fragment.Length == 0 && uri.IdnHost == "cdn.modrinth.com"
            && Uri.UnescapeDataString(uri.AbsolutePath) == $"/data/{mod.SourceProject}/versions/{mod.SourceVersion}/{mod.Name}";
    }

    public static bool IsDownloadUrl(Uri uri, int fileId, string name)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || uri.Fragment.Length != 0 || uri.Query.Length != 0
            || uri.IdnHost is not ("edge.forgecdn.net" or "mediafilez.forgecdn.net" or "media.forgecdn.net"))
            return false;
        string path = Uri.UnescapeDataString(uri.AbsolutePath);
        return path == $"/files/{fileId / 1000}/{fileId % 1000:D3}/{name}"
            || path == $"/files/{fileId / 1000}/{fileId % 1000}/{name}";
    }

    public static bool IsNeoForge(string? value) => value is not null && NeoForgePattern().IsMatch(value);

    [GeneratedRegex(@"\A21\.1\.[0-9]{1,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NeoForgePattern();

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9._+-]{0,57}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A(?!(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\.)[\p{L}\p{N}_][\p{L}\p{N} .!()_+@-]{0,174}\.jar\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex DigestPattern();

    [GeneratedRegex(@"\A[a-zA-Z0-9]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SourceIdPattern();

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{1,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnedIdPattern();
}

public sealed class ReleaseClient : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly Uri endpoint;

    public ReleaseClient(string endpoint = Pack.Endpoint)
    {
        this.endpoint = new Uri(endpoint, UriKind.Absolute);
        if (this.endpoint.Scheme != Uri.UriSchemeHttps || this.endpoint.UserInfo.Length != 0)
            throw new ArgumentException("The release endpoint must use HTTPS.", nameof(endpoint));
        http.Timeout = TimeSpan.FromSeconds(30);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BommenkopLauncher/1.0");
    }

    public Task<PublishedRelease?> LatestAsync(CancellationToken token) => SendAsync(null, null, null, token);

    public async Task<PublishedRelease> PublishAsync(Release release, string key, long previousId, CancellationToken token)
    {
        Pack.Validate(release);
        return await SendAsync(release, key, previousId, token) ?? throw new IOException("Publishing returned no release.");
    }

    private async Task<PublishedRelease?> SendAsync(Release? release, string? key, long? previousId, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        token = deadline.Token;
        using var request = new HttpRequestMessage(release is null ? HttpMethod.Get : HttpMethod.Post, endpoint);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        if (release is not null)
        {
            request.Headers.Add("X-Bommenkop-Publish-Key", key);
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new PublishRequest(previousId!.Value, release), Pack.Json));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound && release is null && response.Content.Headers.ContentType?.MediaType == "application/json")
            return null;
        if (response.StatusCode == HttpStatusCode.Conflict)
            throw new IOException("A release was published since the last scan, or this version already exists. Scan again and use a fresh version.");
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new IOException("STRATO rejected the publishing key. Check the key in Publisher settings.");
        if (!response.IsSuccessStatusCode)
            throw new IOException($"The release service returned HTTP {(int)response.StatusCode}. Try again in a moment.");
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new IOException("STRATO did not return a release document.");

        await using Stream body = await response.Content.ReadAsStreamAsync(token);
        using var result = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        while ((count = await body.ReadAsync(buffer, token)) > 0)
        {
            if (result.Length + count > Pack.ManifestLimit) throw new InvalidDataException("The release is too large.");
            result.Write(buffer, 0, count);
        }
        var value = JsonSerializer.Deserialize<PublishedRelease>(result.GetBuffer().AsSpan(0, (int)result.Length), Pack.Json);
        if (value is not { Id: > 0, Release: not null }) throw new InvalidDataException("The release response is invalid.");
        Pack.Validate(value.Release);
        return value;
    }

    public void Dispose() => http.Dispose();
}
