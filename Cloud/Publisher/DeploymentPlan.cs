using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bommenkop;

internal sealed record RemoteOld(string Name, long Size, string Sha256, string LocalPath);
internal sealed record RemoteSwap(int Asset, List<RemoteOld> OldFiles, bool AlreadyCurrent);
internal sealed record DeploymentPlan(string Id, string Workspace, string Folder, PublishedRelease Before,
    Release After, List<DeploymentAsset> Assets, List<RemoteSwap> Server, bool WasRunning)
{
    public string Description => string.Join("\n", Assets.Select(a => $"{a.Title}: {a.Old?.Name ?? "new dependency"} → {a.File.Name}"))
        + $"\n\nPlayer release: {After.Version} · {Pack.Files(After).Count} mods\nServer: {Server.Count} mod changes · "
        + (WasRunning ? "stops for the update, then restarts" : "stays offline");
}

internal static class DeploymentPlanner
{
    internal static Task<DeploymentPlan> PrepareAsync(string workspace, PublishedRelease before, ModUpdate selected,
        List<LocalMod> inventory, List<ModUpdate> rows, IManagedServer server, IProgress<string> progress, CancellationToken token) =>
        PrepareManyAsync(workspace, before, [selected], inventory, rows, server, progress, token);

    internal static async Task<DeploymentPlan> PrepareManyAsync(string workspace, PublishedRelease before, IReadOnlyList<ModUpdate> selections,
        List<LocalMod> inventory, List<ModUpdate> rows, IManagedServer server, IProgress<string> progress, CancellationToken token)
    {
        if (selections.Count is < 1 or > 20 || selections.Any(s => s.Download is null))
            throw new IOException("Select between one and twenty verified downloadable Modrinth updates.");
        if (inventory.Any(m => m.PublishedFile is null) || !inventory.Select(m => m.PublishedFile!).OrderBy(Pack.ProjectKey).SequenceEqual(Pack.Files(before.Release).OrderBy(Pack.ProjectKey)))
            throw new IOException("Your publishing folder differs from the live pack. Publish or restore those changes before a combined update.");
        string state = await server.StateAsync(token);
        if (state is not ("offline" or "running")) throw new IOException("Wait until the server has finished starting or stopping, then retry.");
        string id = Guid.NewGuid().ToString("N");
        string folder = Path.Combine(Pack.Data, "Publisher", "Deployments", id); Directory.CreateDirectory(folder);
        using var service = new OnlineUpdates();
        var installed = rows.Where(r => r.InstalledProject is not null).GroupBy(r => r.InstalledProject!)
            .ToDictionary(g => g.Key, g => g.First());
        foreach (LocalMod mod in inventory.Where(m => m.PublishedFile?.Provider != "bommenkop" && m.PublishedFile?.SourceProject is not null))
            installed.TryAdd(mod.PublishedFile!.SourceProject!, new ModUpdate(mod, "Current", mod.Version, mod.Version, "Modrinth", "", null)
                { InstalledProject = mod.PublishedFile.SourceProject, InstalledSourceVersion = mod.PublishedFile.SourceVersion });
        var queue = new Queue<(MrVersion Version, LocalMod? Old)>();
        foreach (ModUpdate selected in selections)
        {
            queue.Enqueue((selected.Download!, selected.Mod.PublishedFile is null ? null : selected.Mod));
            foreach (MrVersion dependency in selected.RequiredUpdates ?? [])
                queue.Enqueue((dependency, installed.GetValueOrDefault(dependency.ProjectId)?.Mod));
        }
        var planned = new Dictionary<string, string>(); var dates = new Dictionary<string, DateTimeOffset>();
        var incompatible = new HashSet<string>(); var assets = new List<DeploymentAsset>();
        while (queue.TryDequeue(out var entry))
        {
            token.ThrowIfCancellationRequested();
            if (planned.TryGetValue(entry.Version.ProjectId, out string? version))
            {
                if (version != entry.Version.Id) throw new IOException("Required mods request conflicting dependency versions. No files were changed.");
                continue;
            }
            if (planned.Count >= 20) throw new IOException("The update has too many dependencies for an automatic deployment.");
            planned.Add(entry.Version.ProjectId, entry.Version.Id);
            dates[entry.Version.Id] = entry.Version.Date;
            MrProject project = await service.ProjectAsync(entry.Version.ProjectId, token);
            progress.Report("Verifying " + project.Title + " and its dependencies…");
            DeploymentAsset asset = await ModrinthDownload.FetchAsync(entry.Version, project, entry.Old, Path.Combine(folder, "new"), progress, token);
            assets.Add(asset);
            foreach (MrDependency dependency in entry.Version.Dependencies ?? [])
            {
                if (dependency.Type == "incompatible" && dependency.ProjectId is not null) incompatible.Add(dependency.ProjectId);
                if (dependency.Type == "incompatible" && dependency.ProjectId is not null && installed.ContainsKey(dependency.ProjectId))
                    throw new IOException($"{project.Title} lists an installed mod as incompatible. Review its release before deploying.");
                if (dependency.Type != "required") continue;
                if (dependency.ProjectId is null && dependency.VersionId is null) throw new IOException("A required dependency has no verifiable release.");
                ModUpdate? existing = dependency.ProjectId is null ? null : installed.GetValueOrDefault(dependency.ProjectId);
                if (existing is not null && (dependency.VersionId is null || dependency.VersionId == existing.InstalledSourceVersion)) continue;
                MrVersion required = dependency.VersionId is not null ? await service.VersionAsync(dependency.VersionId, token)
                    : await service.LatestAsync(dependency.ProjectId!, token);
                if (!OnlineUpdates.Compatible(required) || (dependency.ProjectId is not null && required.ProjectId != dependency.ProjectId))
                    throw new IOException("A required dependency is not a stable NeoForge 1.21.1 release.");
                queue.Enqueue((required, existing?.Mod));
            }
        }
        if (planned.Keys.Any(incompatible.Contains)) throw new IOException("The required updates conflict with each other. No active files were changed.");
        var replaced = assets.Where(a => a.Old is not null).Select(a => a.Old!.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (assets.GroupBy(a => a.ModId).Any(g => g.Count() > 1) || assets.Any(a => inventory.Any(m => !replaced.Contains(m.Name) && m.ModId == a.ModId)))
            throw new IOException("This update would create duplicate mod IDs. Review the dependency mapping before deploying.");
        CompatibilityReview.ValidatePlan(workspace, inventory, assets);
        List<ModFile> client = before.Release.Mods.Where(m => !replaced.Contains(m.Name)).Concat(assets.Where(a => a.Client).Select(a => a.File)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
        string number = NextVersion(before.Release.Version);
        var after = before.Release with { Schema = 2, Version = number, Mods = client, DeploymentId = id,
            Notes = "Updated " + string.Join(", ", assets.Select(a => a.Title)) + ". Verified stable Minecraft 1.21.1 / NeoForge files; server and player pack updated together." };
        Pack.Validate(after);
        var swaps = new List<RemoteSwap>();
        List<ServerFile> files = await server.ListAsync("/mods", token);
        Directory.CreateDirectory(Path.Combine(folder, "server-old"));
        for (int index = 0; index < assets.Count; index++)
        {
            DeploymentAsset asset = assets[index];
            if (!asset.Server) continue;
            string prefix = Regex.Replace(asset.Old?.Name ?? asset.File.Name, @"[-_](?=\d).*", "");
            var candidates = files.Where(f => f.IsFile && f.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
                && (f.Name == asset.File.Name || f.Name == asset.Old?.Name || f.Name.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase)
                    || f.Name.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase))).ToList();
            var oldFiles = new List<RemoteOld>(); bool already = false;
            foreach (ServerFile file in candidates)
            {
                if (Path.GetFileName(file.Name) != file.Name || file.Size is <= 0 or > Pack.ModLimit) throw new IOException("Unexpected server mod filename or size.");
                string local = Path.Combine(folder, "server-old", file.Name);
                progress.Report("Checking server copy · " + file.Name);
                await server.DownloadAsync("/mods/" + file.Name, local, file.Size, token);
                if (new FileInfo(local).Length != file.Size) throw new IOException("The server mod changed while preparing the update.");
                if (ModrinthDownload.ReadModId(local) != asset.ModId) continue;
                string hash = await HashAsync(local, token);
                if (hash == asset.File.Sha256 && file.Name == asset.File.Name) { already = true; continue; }
                // Exact source hashes distinguish a server ahead of the client from a version that should be replaced.
                await using var input = File.OpenRead(local);
                string sha1 = Convert.ToHexString(await SHA1.HashDataAsync(input, token)).ToLowerInvariant();
                Dictionary<string, MrVersion> identified = await service.IdentifyAsync([sha1], token);
                if (identified.TryGetValue(sha1, out MrVersion? remote) && (remote.ProjectId != asset.File.SourceProject || remote.Date > dates[asset.File.SourceVersion!]))
                    throw new IOException("The server has a newer or different release of " + asset.Title + ". No downgrade was performed.");
                oldFiles.Add(new RemoteOld(file.Name, file.Size, hash, local));
            }
            if (asset.Old is not null && oldFiles.Count == 0 && !already)
                throw new IOException($"Could not match {asset.Title} to its server JAR. Open the server mods folder and check its filename before deploying.");
            swaps.Add(new RemoteSwap(index, oldFiles, already));
        }
        await ServerRequirements.ValidateAsync(workspace, inventory, assets, files, folder, server, progress, token);
        var plan = new DeploymentPlan(id, workspace, folder, before, after, assets, swaps, state == "running");
        File.WriteAllBytes(Path.Combine(folder, "plan.json"), JsonSerializer.SerializeToUtf8Bytes(plan, Pack.Json));
        return plan;

    }

    internal static string NextVersion(string current) => Version.TryParse(current, out Version? parsed)
        ? $"{parsed.Major}.{Math.Max(0, parsed.Minor)}.{Math.Max(0, parsed.Build) + 1}" : "update-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal static async Task<string> HashAsync(string file, CancellationToken token)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
    }
}
