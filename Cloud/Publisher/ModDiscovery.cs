using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bommenkop;

internal sealed record DiscoveryHit([property: JsonPropertyName("project_id")] string ProjectId, string Slug,
    string Title, string Description, string Author, long Downloads,
    [property: JsonPropertyName("date_created")] DateTimeOffset Created,
    [property: JsonPropertyName("date_modified")] DateTimeOffset Modified,
    [property: JsonPropertyName("project_type")] string Type, string[] Versions, string[] Categories,
    [property: JsonPropertyName("icon_url")] string? IconUrl = null)
{
    public Uri? IconSource => ModIcons.Safe(IconUrl);
    public string InitialsVisibility => IconSource is null ? "Visible" : "Collapsed";
    public string Initials => string.Concat(Title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(s => char.ToUpperInvariant(s[0])));
    public string Byline => "by " + Author + "  ·  " + (Downloads >= 1_000_000 ? $"{Downloads / 1_000_000d:0.#}M" : Downloads >= 1000 ? $"{Downloads / 1000d:0.#}K" : Downloads.ToString()) + " downloads";
    public string Badge => Created > DateTimeOffset.UtcNow.AddDays(-7) ? "NEW MOD" : "1.21.1 · NEOFORGE";
    public string UpdatedLabel => $"Updated {Modified:dd MMM}";
    public override string ToString() => Title + " · " + Author;
}
internal sealed record DiscoveryPage(DiscoveryHit[] Hits, int Offset, int Limit, [property: JsonPropertyName("total_hits")] int Total);

internal static class ModIcons
{
    internal static Uri? Safe(string? value) => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme == "https"
        && uri.IdnHost == "cdn.modrinth.com" && uri.IsDefaultPort && uri.UserInfo.Length == 0 ? uri : null;
}

internal static class ModDiscovery
{
    internal const int PageSize = 20;
    internal static Uri SearchUri(string query, string sort, string category, int offset)
    {
        if (sort is not ("updated" or "newest" or "downloads" or "relevance")) throw new ArgumentException("Unknown sort order.");
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (category.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(category, "\\A[a-z-]{1,40}\\z")) throw new ArgumentException("Invalid category.");
        var facets = new List<string[]> { new[] { "project_type:mod" }, new[] { "categories:neoforge" }, new[] { "versions:" + Pack.Minecraft } };
        if (category.Length > 0) facets.Add(["categories:" + category]);
        return new Uri("https://api.modrinth.com/v2/search?facets=" + Uri.EscapeDataString(JsonSerializer.Serialize(facets))
            + "&query=" + Uri.EscapeDataString(query.Trim()[..Math.Min(query.Trim().Length, 120)]) + "&index=" + sort
            + "&offset=" + offset + "&limit=" + PageSize);
    }

    internal static async Task<DiscoveryPage> SearchAsync(OnlineUpdates service, string query, string sort, string category, int offset, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, SearchUri(query, sort, category, offset));
        using JsonDocument json = await service.SendJsonAsync(request, token);
        DiscoveryPage page = json.RootElement.Deserialize<DiscoveryPage>(Pack.Json) ?? throw new InvalidDataException("The catalogue returned no result.");
        if (page.Hits is null || page.Hits.Length > PageSize || page.Total < 0 || page.Offset != offset)
            throw new InvalidDataException("The catalogue returned an invalid page.");
        return page with { Hits = page.Hits.Where(h => h.Type == "mod" && h.Versions.Contains(Pack.Minecraft, StringComparer.Ordinal)
            && h.Categories.Contains("neoforge", StringComparer.OrdinalIgnoreCase) && h.ProjectId.Length is > 0 and < 65).ToArray() };
    }
}
