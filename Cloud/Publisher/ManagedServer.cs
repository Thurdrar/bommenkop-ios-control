using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Bommenkop;

internal sealed record ServerFile(string Name, long Size, bool IsFile);
internal sealed record ServerFolderRequest(string Root, string Name);
internal sealed record ServerRenameFile(string From, string To);
internal sealed record ServerRenameRequest(string Root, ServerRenameFile[] Files);
internal sealed record ServerDeleteRequest(string Root, string[] Files);
internal sealed record ServerPowerRequest(string Signal);
internal interface IManagedServer : IDisposable
{
    Task<string> StateAsync(CancellationToken token);
    Task<List<ServerFile>> ListAsync(string directory, CancellationToken token);
    Task DownloadAsync(string path, string destination, long maxBytes, CancellationToken token);
    Task CreateFolderAsync(string parent, string name, CancellationToken token);
    Task UploadAsync(string path, string directory, CancellationToken token);
    Task RenameAsync(string from, string to, CancellationToken token);
    Task DeleteAsync(string directory, string name, CancellationToken token);
    Task PowerAsync(string signal, CancellationToken token);
}

/// <summary>Uses the owner's existing first-party hosting session, only for this server and origin.</summary>
internal sealed class ManagedServer : IManagedServer
{
    private readonly HttpClient http;
    private readonly HttpClient transfers;
    private readonly string prefix;

    internal ManagedServer(Uri panel, CookieContainer cookies, string xsrf)
    {
        string[] segments = panel.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (panel.IdnHost != "game.koopjeserver.nl" || segments.Length < 2 || segments[0] != "server"
            || segments[1] != "51fbd4e3") throw new InvalidDataException("The connection must point to your Bommenkop hosting panel.");
        http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false })
        { BaseAddress = new Uri(panel.GetLeftPart(UriPartial.Authority)), Timeout = TimeSpan.FromSeconds(40) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        http.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
        http.DefaultRequestHeaders.Add("X-XSRF-TOKEN", xsrf);
        http.DefaultRequestHeaders.Referrer = panel;
        prefix = "/api/client/servers/" + segments[1] + "/";
        transfers = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(5) };
    }

    internal ManagedServer(HttpMessageHandler handler, HttpMessageHandler transferHandler)
    {
        http = new HttpClient(handler) { BaseAddress = new Uri("https://game.koopjeserver.nl") };
        prefix = "/api/client/servers/51fbd4e3/"; transfers = new HttpClient(transferHandler);
    }

    internal ManagedServer(string clientKey)
    {
        if (clientKey.Length is < 24 or > 256 || clientKey.Any(char.IsWhiteSpace))
            throw new InvalidDataException("A valid hosting Client API key is required.");
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { BaseAddress = new Uri("https://game.koopjeserver.nl"), Timeout = TimeSpan.FromSeconds(40) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clientKey);
        prefix = "/api/client/servers/51fbd4e3/";
        transfers = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromMinutes(5) };
    }

    public async Task<string> StateAsync(CancellationToken token)
    {
        using JsonDocument result = await JsonAsync(HttpMethod.Get, "resources", null, token);
        return result.RootElement.GetProperty("attributes").GetProperty("current_state").GetString() ?? "unknown";
    }

    public async Task<List<ServerFile>> ListAsync(string directory, CancellationToken token)
    {
        using JsonDocument result = await JsonAsync(HttpMethod.Get, "files/list?directory=" + Uri.EscapeDataString(directory), null, token);
        return result.RootElement.GetProperty("data").EnumerateArray().Select(entry => entry.GetProperty("attributes"))
            .Select(file => new ServerFile(file.GetProperty("name").GetString()!, file.GetProperty("size").GetInt64(), file.GetProperty("is_file").GetBoolean())).ToList();
    }

    public async Task DownloadAsync(string path, string destination, long maxBytes, CancellationToken token)
    {
        using JsonDocument result = await JsonAsync(HttpMethod.Get, "files/download?file=" + Uri.EscapeDataString(path), null, token);
        Uri uri = TransferUri(result);
        using HttpResponseMessage response = await transfers.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"The server file download returned HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > maxBytes) throw new IOException("The server file exceeds its expected size.");
        await using Stream input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        byte[] buffer = new byte[65536]; long total = 0; int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            total += count; if (total > maxBytes) throw new IOException("The server file exceeds its expected size.");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
        }
    }

    public async Task CreateFolderAsync(string parent, string name, CancellationToken token) =>
        await EmptyAsync(HttpMethod.Post, "files/create-folder", new ServerFolderRequest(parent, name), token);

    public async Task UploadAsync(string path, string directory, CancellationToken token)
    {
        using JsonDocument result = await JsonAsync(HttpMethod.Get, "files/upload", null, token);
        Uri uri = TransferUri(result);
        var target = new Uri(uri.AbsoluteUri + (uri.Query.Length == 0 ? "?" : "&") + "directory=" + Uri.EscapeDataString(directory));
        await using var stream = File.OpenRead(path);
        using var form = new MultipartFormDataContent();
        var content = new StreamContent(stream); content.Headers.ContentType = new MediaTypeHeaderValue("application/java-archive");
        form.Add(content, "files", Path.GetFileName(path));
        using HttpResponseMessage response = await transfers.PostAsync(target, form, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"The server upload returned HTTP {(int)response.StatusCode}. Your active mods have not been changed.");
    }

    public async Task RenameAsync(string from, string to, CancellationToken token) =>
        await EmptyAsync(HttpMethod.Put, "files/rename", new ServerRenameRequest("/", [new ServerRenameFile(from.TrimStart('/'), to.TrimStart('/'))]), token);

    public async Task DeleteAsync(string directory, string name, CancellationToken token) =>
        await EmptyAsync(HttpMethod.Post, "files/delete", new ServerDeleteRequest(directory, [name]), token);

    public async Task PowerAsync(string signal, CancellationToken token)
    {
        if (signal is not ("start" or "stop")) throw new InvalidDataException("Unsupported update power action.");
        await EmptyAsync(HttpMethod.Post, "power", new ServerPowerRequest(signal), token);
    }

    private async Task EmptyAsync(HttpMethod method, string resource, object body, CancellationToken token)
    {
        using HttpResponseMessage response = await SendAsync(method, resource, body, token);
    }

    private async Task<JsonDocument> JsonAsync(HttpMethod method, string resource, object? body, CancellationToken token)
    {
        using HttpResponseMessage response = await SendAsync(method, resource, body, token);
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(token);
        if (bytes.Length > Pack.ManifestLimit) throw new IOException("The hosting response is too large.");
        return JsonDocument.Parse(bytes);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string resource, object? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, prefix + resource);
        if (body is not null) request.Content = JsonContent.Create(body, options: Pack.Json);
        HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || response.StatusCode == (HttpStatusCode)419
            || response.Content.Headers.ContentType?.MediaType == "text/html")
        { response.Dispose(); throw new IOException("Sign in to your Bommenkop hosting panel on the right, then retry the update."); }
        if (!response.IsSuccessStatusCode)
        { int status = (int)response.StatusCode; response.Dispose(); throw new IOException($"The hosting API returned HTTP {status}. Check your server access and retry."); }
        return response;
    }

    private static Uri TransferUri(JsonDocument result)
    {
        string? text = result.RootElement.GetProperty("attributes").GetProperty("url").GetString();
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || uri.Scheme != "https" || uri.UserInfo.Length > 0
            || !(uri.IdnHost == "koopjeserver.nl" || uri.IdnHost.EndsWith(".koopjeserver.nl", StringComparison.Ordinal)))
            throw new IOException("The hosting service returned an unexpected file-transfer destination.");
        return uri;
    }

    public void Dispose() { http.Dispose(); transfers.Dispose(); }
}
