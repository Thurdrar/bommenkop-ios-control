using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Bommenkop;

internal sealed record CompatibilityResult(bool CanDeploy, string State, string Detail, int DependencyChanges = 0, MrVersion[]? RequiredUpdates = null);

internal sealed class CompatibilityReview
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> cacheLocks = new();
    private readonly OnlineUpdates service;
    private readonly List<LocalMod> inventory;
    private readonly Dictionary<string, JarMetadata> installedJars = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModUpdate> installedProjects;
    private readonly string workspace;
    private readonly HttpMessageHandler? downloadHandler;
    private readonly string cacheRoot;

    internal CompatibilityReview(OnlineUpdates service, string workspace, List<LocalMod> inventory, IEnumerable<ModUpdate> rows,
        HttpMessageHandler? downloadHandler = null, string? cacheRoot = null)
    {
        this.service = service; this.workspace = workspace; this.inventory = inventory; this.downloadHandler = downloadHandler;
        this.cacheRoot = cacheRoot ?? Path.Combine(Pack.Data, "Publisher", "VerifiedDownloads");
        installedProjects = rows.Where(r => r.InstalledProject is not null).GroupBy(r => r.InstalledProject!)
            .ToDictionary(g => g.Key, g => g.First());
        foreach (LocalMod mod in inventory)
        {
            try { installedJars[mod.Name] = JarRequirements.Read(Path.Combine(workspace, "mods", mod.Name)); }
            catch (Exception error) when (error is IOException or InvalidDataException or Tomlyn.TomlException) { }
            if (mod.PublishedFile?.SourceProject is string project)
                installedProjects.TryAdd(project, new ModUpdate(mod, "Current", mod.Version, mod.Version, "Modrinth", "", null)
                { InstalledProject = project, InstalledSourceVersion = mod.PublishedFile.SourceVersion });
        }
    }

    internal async Task<CompatibilityResult> CheckAsync(MrVersion selected, LocalMod? old, IProgress<string> progress, CancellationToken token)
    {
        try
        {
            var queue = new Queue<(MrVersion Version, LocalMod? Old)>(); queue.Enqueue((selected, old));
            var assets = new Dictionary<string, DeploymentAsset>();
            var metadata = new Dictionary<string, JarMetadata>();
            var sources = new Dictionary<string, MrVersion>();
            var pinned = new Dictionary<string, string>();
            while (true)
            {
                while (queue.TryDequeue(out var pending))
                {
                    token.ThrowIfCancellationRequested();
                    if (sources.TryGetValue(pending.Version.ProjectId, out var prior))
                    {
                        if (prior.Id != pending.Version.Id) return new(false, "Dependency blocked", "The update requests conflicting versions of the same dependency.");
                        continue;
                    }
                    if (sources.Count >= 20) return new(false, "Needs verification", "This update has more than 20 dependencies. Review it manually.");
                    if (!OnlineUpdates.Compatible(pending.Version)) return new(false, "Version blocked", "A required release does not target stable Minecraft 1.21.1 / NeoForge.");
                    MrProject project = await service.ProjectAsync(pending.Version.ProjectId, token);
                    if (project.Id != pending.Version.ProjectId) throw new InvalidDataException("The mod service returned another project.");
                    progress.Report("Checking JAR requirements · " + project.Title);
                    DeploymentAsset asset = await FetchCachedAsync(pending.Version, project, pending.Old, progress, token);
                    JarMetadata jar = JarRequirements.Read(asset.LocalPath);
                    sources.Add(project.Id, pending.Version); assets.Add(project.Id, asset); metadata.Add(project.Id, jar);
                    foreach (MrDependency dependency in pending.Version.Dependencies ?? [])
                    {
                        if (dependency.Type != "required") continue;
                        if (dependency.ProjectId is null && dependency.VersionId is null)
                            return new(false, "Needs verification", project.Title + " declares a required dependency without a downloadable source.");
                        ModUpdate? existing = dependency.ProjectId is null ? null : installedProjects.GetValueOrDefault(dependency.ProjectId);
                        if (existing is not null && (dependency.VersionId is null || existing.InstalledSourceVersion == dependency.VersionId)) continue;
                        MrVersion required = dependency.VersionId is not null ? await service.VersionAsync(dependency.VersionId, token)
                            : await service.LatestAsync(dependency.ProjectId!, token);
                        if (dependency.ProjectId is not null && required.ProjectId != dependency.ProjectId)
                            throw new InvalidDataException("A dependency resolved to the wrong project.");
                        if (dependency.VersionId is not null) pinned[required.ProjectId] = required.Id;
                        queue.Enqueue((required, existing?.Mod));
                    }
                }

                string[] replaced = assets.Values.Where(a => a.Old is not null).Select(a => a.Old!.Name).ToArray();
                JarMetadata[] retained = installedJars.Where(p => !replaced.Contains(p.Key, StringComparer.OrdinalIgnoreCase)).Select(p => p.Value).ToArray();
                var index = JarRequirements.Index(retained.Concat(metadata.Values));
                if (metadata.Values.SelectMany(m => m.Provides).Where(p => !p.Bundled).GroupBy(m => m.Id).Any(g => g.Count() > 1)
                    || metadata.Values.SelectMany(m => m.Provides).Where(p => !p.Bundled).Any(p => retained.SelectMany(j => j.Provides).Any(m => !m.Bundled && m.Id == p.Id)))
                    return new(false, "Dependency blocked", "The update would provide the same mod ID twice.");
                string[] changedIds = metadata.Values.SelectMany(m => m.Provides).Select(m => m.Id).ToArray();
                var problems = metadata.SelectMany(p => JarRequirements.Problems(p.Value, index,
                    assets[p.Key].Client && assets[p.Key].Server ? "BOTH" : assets[p.Key].Client ? "CLIENT" : "SERVER")).Concat(
                    retained.SelectMany(j => JarRequirements.Problems(j, index)).Where(p => p.DependencyId is not null && changedIds.Contains(p.DependencyId))).ToArray();
                RequirementProblem? problem = problems.FirstOrDefault();
                if (problem is null)
                {
                    foreach (var source in sources.Values)
                        foreach (MrDependency conflict in source.Dependencies ?? [])
                            if (conflict.Type == "incompatible" && conflict.ProjectId is string project &&
                                (sources.TryGetValue(project, out var planned) && (conflict.VersionId is null || conflict.VersionId == planned.Id)
                                 || installedProjects.TryGetValue(project, out var installed) && !sources.ContainsKey(project)
                                 && (conflict.VersionId is null || conflict.VersionId == installed.InstalledSourceVersion)))
                                return new(false, "Dependency blocked", "The release declares an incompatibility with another mod in this pack.");
                    int dependencies = assets.Count - 1;
                    return new(true, "Update available", $"JAR requirements match Minecraft {Pack.Minecraft} and NeoForge {Pack.NeoForge}. "
                        + (dependencies == 0 ? "Required mod versions checked." : $"Includes {dependencies} verified dependency update{(dependencies == 1 ? "" : "s")}.")
                        + " Server files are checked again before deployment.", dependencies, sources.Values.Where(v => v.ProjectId != selected.ProjectId).ToArray());
                }
                if (problem.DependencyId is "neoforge" or "minecraft" or "java" or "fml") return new(false, problem.State, problem.Message);
                // A dependency may be installed, yet too old for the new JAR. Try its latest stable compatible file.
                ModUpdate? outdated = installedProjects.Values.FirstOrDefault(r => r.Mod.ModId == problem.DependencyId ||
                    installedJars.GetValueOrDefault(r.Mod.Name)?.Provides.Any(p => p.Id == problem.DependencyId) == true);
                if (problem.State == "Dependency blocked" && outdated?.InstalledProject is string id && !sources.ContainsKey(id) && !pinned.ContainsKey(id))
                {
                    MrVersion upgrade = await service.LatestAsync(id, token);
                    if (upgrade.Id != outdated.InstalledSourceVersion) { queue.Enqueue((upgrade, outdated.Mod)); continue; }
                }
                return new(false, problem.State, problem.Message);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or Tomlyn.TomlException or System.Text.Json.JsonException or TaskCanceledException)
        {
            string state = error.Message.Contains("needs neoforge", StringComparison.OrdinalIgnoreCase) ? "NeoForge blocked" : "Needs verification";
            return new(false, state, error.Message);
        }
    }

    private async Task<DeploymentAsset> FetchCachedAsync(MrVersion version, MrProject project, LocalMod? old, IProgress<string> progress, CancellationToken token)
    {
        string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version.ProjectId + ":" + version.Id))).ToLowerInvariant();
        var gate = cacheLocks.GetOrAdd(identity, _ => new SemaphoreSlim(1, 1)); await gate.WaitAsync(token);
        try { return await ModrinthDownload.FetchAsync(version, project, old, Path.Combine(cacheRoot, identity), progress, token, downloadHandler, reuseCache: true); }
        finally { gate.Release(); }
    }

    internal static void ValidatePlan(string workspace, List<LocalMod> inventory, List<DeploymentAsset> assets)
    {
        var replaced = assets.Where(a => a.Old is not null).Select(a => a.Old!.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retained = new List<JarMetadata>();
        foreach (LocalMod mod in inventory.Where(m => !replaced.Contains(m.Name)))
            try { retained.Add(JarRequirements.Read(Path.Combine(workspace, "mods", mod.Name))); }
            catch (Exception error) when (error is IOException or InvalidDataException or Tomlyn.TomlException) { }
        JarMetadata[] incoming = assets.Select(a => JarRequirements.Read(a.LocalPath)).ToArray();
        var index = JarRequirements.Index(retained.Concat(incoming));
        string[] changed = incoming.SelectMany(j => j.Provides).Select(p => p.Id).ToArray();
        var issue = incoming.SelectMany(j => JarRequirements.Problems(j, index)).Concat(
            retained.SelectMany(j => JarRequirements.Problems(j, index)).Where(p => p.DependencyId is not null && changed.Contains(p.DependencyId))).FirstOrDefault();
        if (issue is not null) throw new InvalidDataException(issue.Message + " No update was deployed.");
    }
}
