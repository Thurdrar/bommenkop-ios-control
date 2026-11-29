using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Bommenkop;

internal sealed record ModUpdate(LocalMod Mod, string State, string Installed, string Latest, string Source,
    string Detail, string? Link, MrVersion? Download = null)
{
    public string Name => Mod.Title;
    public bool RequirementsChecked { get; init; }
    public MrVersion[]? RequiredUpdates { get; init; }
    public string? IconUrl { get; init; }
    public Uri? IconSource => ModIcons.Safe(IconUrl);
    public string InitialsVisibility => IconSource is null ? "Visible" : "Collapsed";
    public bool Available => State == "Update available" && RequirementsChecked && Download is not null;
    public bool Verified => Available || State == "Current";
    public bool Blocked => Download is not null && !Available;
    public string Initials => string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(s => char.ToUpperInvariant(s[0])));
    public string StateColor => Available ? "#99E5DE" : Blocked ? "#F3BD7A" : Verified ? "#A6B8D4" : "#B4A4CF";
    public string VersionLine => Download is null ? Installed : Installed + "  →  " + Latest;
    public string? InstalledProject { get; init; }
    public string? InstalledSourceVersion { get; init; }
    public override string ToString() => $"{Name} · {State} · {Installed}";
}

internal sealed record UpdateReport(DateTimeOffset CheckedAt, List<ModUpdate> Mods, string[] Notices);
internal sealed record CfRelease(int ProjectId, int Id, string Name, string DisplayName, long Size, string Sha1,
    string? DownloadUrl, DateTimeOffset Date, string Website);

internal sealed class OnlineUpdates : IDisposable
{
    private readonly HttpClient http;
    internal OnlineUpdates(HttpMessageHandler? handler = null)
    {
        http = handler is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(35);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BommenkopPublisher/1.3.0 (https://arcanoxis.com/bommenkop/)");
    }

    internal async Task<UpdateReport> CheckAsync(List<LocalMod> inventory, string curseForgeKey,
        IProgress<string> progress, CancellationToken token, string? workspace = null,
        HttpMessageHandler? downloadHandler = null, string? cacheRoot = null)
    {
        var notices = new List<string>();
        Dictionary<string, MrVersion> installed = [], latest = [];
        progress.Report("Identifying exact mod files on Modrinth…");
        try
        {
            string[] hashes = inventory.Where(m => m.PublishedFile?.Provider != "bommenkop").Select(m => m.Sha1).ToArray();
            installed = await PostAsync<Dictionary<string, MrVersion>>("https://api.modrinth.com/v2/version_files",
                new ModrinthHashLookup(hashes, "sha1"), token);
            latest = await PostAsync<Dictionary<string, MrVersion>>("https://api.modrinth.com/v2/version_files/update",
                new ModrinthUpdateLookup(hashes, "sha1", ["neoforge"], [Pack.Minecraft], ["release"]), token);
        }
        catch (Exception error) when (SourceFailure(error, token))
        {
            notices.Add("Modrinth could not be checked this time. Retry when its service is available.");
        }
        var identities = inventory.Where(m => installed.ContainsKey(m.Sha1)).Select(m =>
            new ModUpdate(m, "Current", installed[m.Sha1].Number, "", "Modrinth", "", null)
            { InstalledProject = installed[m.Sha1].ProjectId, InstalledSourceVersion = installed[m.Sha1].Id }).ToArray();
        Dictionary<string, MrProject> projects = [];
        try { projects = (await ProjectsAsync(installed.Values.Select(v => v.ProjectId).Distinct().ToArray(), token)).ToDictionary(p => p.Id); }
        catch (Exception error) when (SourceFailure(error, token)) { } // Icons never determine update eligibility.
        CompatibilityReview? requirements = workspace is null ? null : await Task.Run(() =>
            new CompatibilityReview(this, workspace, inventory, identities, downloadHandler, cacheRoot), token);
        var rows = new System.Collections.Concurrent.ConcurrentBag<ModUpdate>();
        int complete = 0;
        await Parallel.ForEachAsync(inventory, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (mod, cancel) =>
        {
            ModUpdate? row = null;
            if (mod.PublishedFile?.Provider == "bommenkop")
                row = new(mod, "Current", mod.PublishedFile.SourceVersion ?? mod.Version, mod.PublishedFile.SourceVersion ?? mod.Version,
                    "Bommenkop", "First-party mod distributed with the signed Bommenkop launcher release.", null);
            if (installed.TryGetValue(mod.Sha1, out MrVersion? old))
            {
                if (latest.TryGetValue(mod.Sha1, out MrVersion? next) && Compatible(next))
                    row = Compare(mod, old, next);
                else row = new(mod, "Not verified", old.Number, "—", "Modrinth", "No stable NeoForge 1.21.1 release was returned. This is not an up-to-date result.", MrLink(old));
                row = row with { InstalledProject = old.ProjectId, InstalledSourceVersion = old.Id, IconUrl = projects.GetValueOrDefault(old.ProjectId)?.IconUrl };
                if (row.Download is not null && requirements is not null)
                {
                    CompatibilityResult result = await requirements.CheckAsync(row.Download, mod, progress, cancel);
                    row = row with { State = result.State, Detail = result.Detail, RequirementsChecked = result.CanDeploy, RequiredUpdates = result.RequiredUpdates };
                }
            }
            if ((row is null || !row.Verified && row.Download is null) && mod.UpdateUrl is not null)
            {
                try
                {
                    ModUpdate? feed = await AuthorFeedAsync(mod, cancel);
                    if (feed is not null) row = feed with { InstalledProject = row?.InstalledProject, InstalledSourceVersion = row?.InstalledSourceVersion };
                }
                catch (Exception error) when (SourceFailure(error, cancel)) { }
            }
            row ??= new(mod, "Not verified", mod.Version, "—", "Website", "No exact compatible release could be verified. This mod is not counted as up to date.", SafeWebsite(mod.Homepage));
            rows.Add(row);
            progress.Report($"Checking compatible releases · {Interlocked.Increment(ref complete)}/{inventory.Count}");
        });
        token.ThrowIfCancellationRequested();
        return new UpdateReport(DateTimeOffset.Now, rows.OrderByDescending(r => r.Available).ThenByDescending(r => r.Blocked).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList(), notices.ToArray());
    }

    internal static bool Compatible(MrVersion version) => version.Type == "release" && version.GameVersions.Contains(Pack.Minecraft, StringComparer.Ordinal)
        && version.Loaders.Contains("neoforge", StringComparer.OrdinalIgnoreCase) && version.Files.Any(f => f.Filename.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));

    internal static ModUpdate Compare(LocalMod mod, MrVersion installed, MrVersion latest)
    {
        if (installed.ProjectId != latest.ProjectId || !Compatible(latest))
            return new(mod, "Not verified", installed.Number, "—", "Modrinth", "The candidate has a different project, Minecraft version or loader.", MrLink(installed));
        bool newer = installed.Id != latest.Id && latest.Date > installed.Date;
        // A newer installed beta must never be silently downgraded to an older stable release.
        bool same = installed.Id == latest.Id;
        return new(mod, newer ? "Requirements not checked" : same ? "Current" : "Not verified", installed.Number,
            newer ? latest.Number : same ? installed.Number : "—", "Modrinth",
            newer ? "A newer release is listed. Its JAR and dependency requirements must match your current pack before deployment is enabled."
                : same ? "Matches the newest compatible stable release returned by Modrinth."
                : "The installed version is newer or incomparable with the stable channel; no downgrade is suggested.", MrLink(newer ? latest : installed), newer ? latest : null);
    }

    internal async Task<List<CfRelease>> CurseForgeFilesAsync(int projectId, string apiKey, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.curseforge.com/v1/mods/{projectId}/files?gameVersion={Pack.Minecraft}&modLoaderType=6&pageSize=50");
        request.Headers.Add("x-api-key", apiKey);
        using JsonDocument json = await SendJsonAsync(request, token);
        return json.RootElement.GetProperty("data").EnumerateArray().Where(CfCompatible).Select(f => ParseCf(f, projectId))
            .OrderByDescending(f => f.Date).ToList();
    }

    internal async Task<CfRelease> CurseForgeFileAsync(int projectId, int fileId, string apiKey, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.curseforge.com/v1/mods/{projectId}/files/{fileId}");
        request.Headers.Add("x-api-key", apiKey);
        using JsonDocument json = await SendJsonAsync(request, token);
        JsonElement file = json.RootElement.GetProperty("data");
        if (!CfCompatible(file) || file.GetProperty("id").GetInt32() != fileId)
            throw new InvalidDataException("Choose a stable Minecraft 1.21.1 NeoForge file, not Forge, Fabric or another game version.");
        return ParseCf(file, projectId);
    }

    internal static bool CfCompatible(JsonElement file) => file.GetProperty("releaseType").GetInt32() == 1
        && file.GetProperty("isAvailable").GetBoolean()
        && (!file.TryGetProperty("isAlternate", out JsonElement alternate) || !alternate.GetBoolean())
        && file.GetProperty("gameVersions").EnumerateArray().Any(v => v.GetString() == Pack.Minecraft)
        && file.GetProperty("gameVersions").EnumerateArray().Any(v => string.Equals(v.GetString(), "NeoForge", StringComparison.OrdinalIgnoreCase));

    private static CfRelease ParseCf(JsonElement file, int projectId)
    {
        if (file.GetProperty("modId").GetInt32() != projectId) throw new InvalidDataException("CurseForge returned another project.");
        int id = file.GetProperty("id").GetInt32();
        string sha1 = file.GetProperty("hashes").EnumerateArray().Where(h => h.GetProperty("algo").GetInt32() == 1)
            .Select(h => h.GetProperty("value").GetString()).FirstOrDefault() ?? "";
        if (!Regex.IsMatch(sha1, "\\A[0-9a-fA-F]{40}\\z")) throw new InvalidDataException("The release has no usable official file hash.");
        return new CfRelease(projectId, id, file.GetProperty("fileName").GetString()!, file.GetProperty("displayName").GetString()!,
            file.GetProperty("fileLength").GetInt64(), sha1.ToLowerInvariant(), file.GetProperty("downloadUrl").GetString(),
            file.GetProperty("fileDate").GetDateTimeOffset(), $"https://www.curseforge.com/projects/{projectId}/files/{id}");
    }

    private async Task<ModUpdate?> AuthorFeedAsync(LocalMod mod, CancellationToken token)
    {
        string? url = SafeWebsite(mod.UpdateUrl);
        if (url is null) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using JsonDocument json = await SendJsonAsync(request, token);
        JsonElement root = json.RootElement;
        if (!root.TryGetProperty("promos", out JsonElement promos)) return null;
        string? next = promos.TryGetProperty(Pack.Minecraft + "-recommended", out JsonElement recommended) ? recommended.GetString() : null;
        if (next is null) return null; // A latest-only author feed may contain a prerelease.
        int? comparison = CompareNumericVersions(next, mod.Version);
        if (comparison is null || comparison < 0) return null;
        string? link = root.TryGetProperty("homepage", out JsonElement homepage) ? SafeWebsite(homepage.GetString()) : SafeWebsite(mod.Homepage);
        return new(mod, comparison > 0 ? "Author recommendation" : "Not verified", mod.Version, next, "Author feed",
            "Author-recommended version for Minecraft 1.21.1. Loader compatibility must be confirmed on its release page before import.", link);
    }

    internal static int? CompareNumericVersions(string left, string right)
    {
        // Be conservative: Maven suffixes and embedded game versions cannot be ordered as System.Version.
        if (!Regex.IsMatch(left, "\\A[0-9]+(?:\\.[0-9]+){1,4}\\z") || !Regex.IsMatch(right, "\\A[0-9]+(?:\\.[0-9]+){1,4}\\z")) return null;
        string[] a = left.Split('.'), b = right.Split('.');
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            if (!int.TryParse(i < a.Length ? a[i] : "0", out int x) || !int.TryParse(i < b.Length ? b[i] : "0", out int y)) return null;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    private static bool SourceFailure(Exception error, CancellationToken token) => !token.IsCancellationRequested
        && error is IOException or InvalidDataException or HttpRequestException or JsonException or TaskCanceledException or KeyNotFoundException or InvalidOperationException or FormatException;

    internal static string? SafeWebsite(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || uri.Scheme != "https" || !uri.IsDefaultPort
            || uri.UserInfo.Length > 0 || uri.HostNameType != UriHostNameType.Dns || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || !uri.Host.Contains('.') || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return null;
        return uri.AbsoluteUri;
    }

    private static string MrLink(MrVersion version) => $"https://modrinth.com/mod/{Uri.EscapeDataString(version.ProjectId)}/version/{Uri.EscapeDataString(version.Id)}";

    private async Task<T> PostAsync<T>(string url, object body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, options: Pack.Json) };
        using JsonDocument json = await SendJsonAsync(request, token);
        return json.RootElement.Deserialize<T>(Pack.Json) ?? throw new InvalidDataException("The mod service returned no results.");
    }

    internal async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken token)
    {
        using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new IOException("The mod service is rate limiting requests; retry later.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 8 * 1024 * 1024) throw new InvalidDataException("The mod service response is too large.");
        using var memory = new MemoryStream();
        await using Stream stream = await response.Content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) > 0)
        {
            if (memory.Length + count > 8 * 1024 * 1024) throw new InvalidDataException("The mod service response is too large.");
            memory.Write(buffer, 0, count);
        }
        return JsonDocument.Parse(memory.ToArray());
    }

    public void Dispose() => http.Dispose();

    internal async Task<MrVersion> VersionAsync(string id, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.modrinth.com/v2/version/" + Uri.EscapeDataString(id));
        using JsonDocument json = await SendJsonAsync(request, token);
        return json.RootElement.Deserialize<MrVersion>(Pack.Json) ?? throw new InvalidDataException("Modrinth returned no release.");
    }

    internal async Task<MrProject> ProjectAsync(string id, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(id));
        using JsonDocument json = await SendJsonAsync(request, token);
        return json.RootElement.Deserialize<MrProject>(Pack.Json) ?? throw new InvalidDataException("Modrinth returned no project.");
    }

    internal async Task<MrProject[]> ProjectsAsync(string[] ids, CancellationToken token)
    {
        if (ids.Length == 0) return [];
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.modrinth.com/v2/projects?ids=" + Uri.EscapeDataString(JsonSerializer.Serialize(ids)));
        using JsonDocument json = await SendJsonAsync(request, token);
        return json.RootElement.Deserialize<MrProject[]>(Pack.Json) ?? [];
    }

    internal async Task<MrVersion> LatestAsync(string project, CancellationToken token)
    {
        string query = "?loaders=" + Uri.EscapeDataString("[\"neoforge\"]") + "&game_versions=" + Uri.EscapeDataString("[\"" + Pack.Minecraft + "\"]") + "&include_changelog=false";
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(project) + "/version" + query);
        using JsonDocument json = await SendJsonAsync(request, token);
        return json.RootElement.Deserialize<List<MrVersion>>(Pack.Json)?.Where(Compatible).OrderByDescending(v => v.Date).FirstOrDefault()
            ?? throw new InvalidDataException("No stable Minecraft 1.21.1 NeoForge release was found for a required dependency.");
    }

    internal async Task<Dictionary<string, MrVersion>> IdentifyAsync(string[] hashes, CancellationToken token) =>
        await PostAsync<Dictionary<string, MrVersion>>("https://api.modrinth.com/v2/version_files", new ModrinthHashLookup(hashes, "sha1"), token);
}

internal sealed record MrFile([property: JsonPropertyName("filename")] string Filename,
    Dictionary<string, string>? Hashes = null, long Size = 0, string? Url = null, bool Primary = false);
internal sealed record ModrinthHashLookup(string[] Hashes, string Algorithm);
internal sealed record ModrinthUpdateLookup(string[] Hashes, string Algorithm, string[] Loaders,
    [property: JsonPropertyName("game_versions")] string[] GameVersions,
    [property: JsonPropertyName("version_types")] string[] VersionTypes);
internal sealed record MrVersion(string Id, [property: JsonPropertyName("project_id")] string ProjectId,
    [property: JsonPropertyName("version_number")] string Number,
    [property: JsonPropertyName("date_published")] DateTimeOffset Date,
    [property: JsonPropertyName("version_type")] string Type,
    [property: JsonPropertyName("game_versions")] string[] GameVersions, string[] Loaders, MrFile[] Files,
    MrDependency[]? Dependencies = null);
internal sealed record MrDependency([property: JsonPropertyName("project_id")] string? ProjectId,
    [property: JsonPropertyName("version_id")] string? VersionId,
    [property: JsonPropertyName("dependency_type")] string Type);
internal sealed record MrProject(string Id, string Title,
    [property: JsonPropertyName("client_side")] string ClientSide,
    [property: JsonPropertyName("server_side")] string ServerSide,
    [property: JsonPropertyName("icon_url")] string? IconUrl = null);

