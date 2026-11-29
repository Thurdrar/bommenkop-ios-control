using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Bommenkop;

public sealed record InstallProgress(int Completed, int Total, string Message);

public sealed class PackInstaller(string gameRoot) : IDisposable
{
    private readonly string root = Path.GetFullPath(gameRoot);
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    public async Task ApplyAsync(PublishedRelease published, IProgress<InstallProgress> progress, CancellationToken token)
    {
        Pack.Validate(published.Release);
        Directory.CreateDirectory(root);
        EnsureRegularDirectory(root);
        string mods = Path.Combine(root, "mods");
        string saved = Path.Combine(root, ".previous-mods");
        string stage = Path.Combine(root, ".incoming-" + Guid.NewGuid().ToString("N"));
        string receipt = Path.Combine(root, ".bommenkop-release.json");

        using var installLock = new FileStream(Path.Combine(root, ".update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        EnsureGameIsClosed();
        EnsureRegularDirectory(mods);
        EnsureRegularDirectory(saved);
        if (!Directory.Exists(mods) && Directory.Exists(saved)) Directory.Move(saved, mods);

        List<ModFile> required = Pack.Files(published.Release);
        progress.Report(new InstallProgress(0, required.Count, "Checking installed mods"));
        var matching = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ModFile mod in required)
        {
            string path = Path.Combine(mods, mod.Name);
            if (await MatchesAsync(path, mod, token)) matching.Add(mod.Name);
        }
        if (matching.Count == required.Count && Directory.EnumerateFiles(mods, "*.jar").Count() == required.Count)
        {
            SaveReceipt();
            return;
        }

        Directory.CreateDirectory(stage);
        try
        {
            int completed = 0;
            await Parallel.ForEachAsync(required, new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = token },
                async (mod, cancel) =>
                {
                    string destination = Path.Combine(stage, mod.Name);
                    if (matching.Contains(mod.Name))
                    {
                        File.Copy(Path.Combine(mods, mod.Name), destination);
                        if (!await MatchesAsync(destination, mod, cancel))
                            throw new IOException($"{mod.Name} changed during the update. Check for updates again.");
                    }
                    else
                    {
                        await DownloadAsync(mod, destination, cancel);
                    }
                    int done = Interlocked.Increment(ref completed);
                    progress.Report(new InstallProgress(done, required.Count, $"Verified {mod.Name}"));
                });

            token.ThrowIfCancellationRequested();
            EnsureGameIsClosed();
            if (Directory.Exists(saved)) Directory.Delete(saved, recursive: true);
            bool moved = Directory.Exists(mods);
            if (moved) Directory.Move(mods, saved);
            try
            {
                Directory.Move(stage, mods);
            }
            catch
            {
                if (moved && !Directory.Exists(mods)) Directory.Move(saved, mods);
                throw;
            }
            SaveReceipt();
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }

        void SaveReceipt() => AtomicFile.Write(receipt, JsonSerializer.SerializeToUtf8Bytes(published, Pack.Json));
    }

    private async Task DownloadAsync(ModFile mod, string destination, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        Uri url = new(mod.Url);
        for (int redirects = 0; redirects <= 4; redirects++)
        {
            if (!Pack.IsDownloadUrl(url, mod))
                throw new InvalidDataException($"The mod host redirected {mod.Name} outside its registered download path.");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("BommenkopLauncher/1.0");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                url = new Uri(url, response.Headers.Location ?? throw new IOException("The mod host gave an empty redirect."));
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new IOException($"The mod host returned HTTP {(int)response.StatusCode} for {mod.Name}.");
            if (response.Content.Headers.ContentLength is long length && length != mod.Size)
                throw new InvalidDataException($"The published download size for {mod.Name} differs.");
            await using (Stream content = await response.Content.ReadAsStreamAsync(deadline.Token))
            await using (var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                var buffer = new byte[65536];
                long written = 0;
                int count;
                while ((count = await content.ReadAsync(buffer, deadline.Token)) > 0)
                {
                    written += count;
                    if (written > mod.Size) throw new InvalidDataException($"The download for {mod.Name} exceeds its expected size.");
                    await file.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
                }
            }
            if (!await MatchesAsync(destination, mod, deadline.Token))
                throw new InvalidDataException($"{mod.Name} failed its integrity check. Your installed pack is still available.");
            return;
        }
        throw new IOException($"The mod host redirected {mod.Name} too many times.");
    }

    internal static async Task<bool> MatchesAsync(string path, ModFile mod, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Remove the linked file {Path.GetFileName(path)} from the Bommenkop mods directory.");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return file.Length == mod.Size && Convert.ToHexString(await SHA256.HashDataAsync(file, token)).Equals(mod.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    public void EnsureGameIsClosed()
    {
        string log = Path.Combine(root, "logs", "latest.log");
        if (!File.Exists(log)) return;
        try
        {
            using var probe = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException("Close the running Bommenkop game before applying an update.", error);
        }
    }

    private static void EnsureRegularDirectory(string directory)
    {
        if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The Bommenkop game directory contains a linked mods or update folder.");
    }

    public void Dispose() => http.Dispose();
}

public static class AtomicFile
{
    public static void Write(string path, byte[] contents)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(contents);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
