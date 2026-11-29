using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Bommenkop;

internal sealed record DeploymentAsset(LocalMod? Old, ModFile File, string LocalPath, string ModId,
    bool Client, bool Server, string Title);

internal static class ModrinthDownload
{
    internal static async Task<DeploymentAsset> FetchAsync(MrVersion version, MrProject project, LocalMod? old,
        string folder, IProgress<string> progress, CancellationToken token, HttpMessageHandler? handler = null, bool reuseCache = false)
    {
        if (!OnlineUpdates.Compatible(version) || project.Id != version.ProjectId)
            throw new InvalidDataException("This release does not target Minecraft 1.21.1 and NeoForge.");
        if (project.ClientSide is not ("required" or "optional" or "unsupported") || project.ServerSide is not ("required" or "optional" or "unsupported"))
            throw new InvalidDataException("This project's client/server requirements are unknown. Its placement must be verified before deployment.");
        MrFile[] jars = version.Files.Where(f => f.Filename.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)).ToArray();
        MrFile[] primary = jars.Where(f => f.Primary).ToArray();
        MrFile selected = primary.Length == 1 ? primary[0] : jars.Length == 1 ? jars[0]
            : throw new InvalidDataException("The release contains several JAR variants without one primary file. Select its exact Modrinth version.");
        if (selected.Hashes is null || !selected.Hashes.TryGetValue("sha512", out string? sha512)
            || !Regex.IsMatch(sha512, "\\A[0-9a-fA-F]{128}\\z")) throw new InvalidDataException("The official release has no SHA-512 integrity hash.");
        var file = new ModFile(selected.Filename, new string('0', 64), selected.Size, selected.Url ?? "", old?.PublishedFile?.ProjectId ?? 0, 0)
        { Provider = "modrinth", SourceProject = version.ProjectId, SourceVersion = version.Id };
        Pack.Validate(new Release(2, "1.0.0", Pack.Minecraft, Pack.NeoForge, Pack.Server, "", [file]));
        Directory.CreateDirectory(folder); ModWorkspace.RejectLink(folder);
        string path = Path.Combine(folder, file.Name);
        if (File.Exists(path) && !reuseCache) throw new IOException("A file with this name is already in the deployment. Check for duplicate mod projects.");
        bool integrityVerified = false;
        try
        {
            if (!File.Exists(path))
            {
            using var http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, disposeHandler: handler is null) { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("BommenkopPublisher/1.5.0 (https://arcanoxis.com/bommenkop/)");
            using HttpResponseMessage response = await http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long expected && expected != file.Size) throw new InvalidDataException("The official mod download size changed.");
            await using (Stream input = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                byte[] buffer = new byte[65536]; long total = 0; int count;
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    total += count; if (total > file.Size) throw new InvalidDataException("The mod download exceeded its official size.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    progress.Report($"Downloading {project.Title} · {total * 100 / file.Size}%");
                }
                if (total != file.Size) throw new InvalidDataException("The mod download was interrupted. Retry the update.");
            }
            }
            await using (var verify = File.OpenRead(path))
            {
                if (verify.Length != file.Size) throw new InvalidDataException("The cached mod file no longer matches its official size. Check again to download it afresh.");
                if (!Convert.ToHexString(await SHA512.HashDataAsync(verify, token)).Equals(sha512, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The mod download failed Modrinth's SHA-512 check.");
                integrityVerified = true;
                verify.Position = 0;
                file = file with { Sha256 = Convert.ToHexString(await SHA256.HashDataAsync(verify, token)).ToLowerInvariant() };
            }
            string modId = ReadModId(path);
            CheckRuntime(path);
            if (old is not null && old.ModId.Length > 0 && old.ModId != modId)
                throw new InvalidDataException("The new JAR has a different NeoForge mod ID. It will not replace the selected mod.");
            if (old is not null && project.ClientSide == "unsupported") throw new InvalidDataException("This project declares server-only use, but the mod is currently in your player pack. Review its client/server placement before updating.");
            return new DeploymentAsset(old, file, path, modId, project.ClientSide != "unsupported", project.ServerSide != "unsupported", project.Title);
        }
        catch { if (File.Exists(path) && (!reuseCache || !integrityVerified)) File.Delete(path); throw; }
    }

    internal static string ReadModId(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        ZipArchiveEntry? descriptor = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
        if (descriptor is not { Length: > 0 and < 262144 }) throw new InvalidDataException("The download is not a readable NeoForge mod.");
        using var reader = new StreamReader(descriptor.Open()); string toml = reader.ReadToEnd();
        Match match = Regex.Match(toml, "(?m)^\\s*modId\\s*=\\s*[\"']([^\"'\\r\\n]+)[\"']");
        if (!match.Success || !Regex.IsMatch(match.Groups[1].Value, "\\A[a-z][a-z0-9_]{1,63}\\z")) throw new InvalidDataException("The JAR has no valid mod ID.");
        return match.Groups[1].Value;
    }

    internal static void CheckRuntime(string path)
    {
        RequirementProblem? problem = JarRequirements.RuntimeProblem(JarRequirements.Read(path));
        if (problem is not null) throw new InvalidDataException(problem.Message);
    }

    internal static bool InRange(string installed, string range)
    {
        return JarRequirements.Contains(installed, range) == true;
    }
}
