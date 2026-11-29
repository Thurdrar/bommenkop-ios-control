using System.IO;
using System.Text.RegularExpressions;

namespace Bommenkop;

internal static class ServerRequirements
{
    /// <summary>Validate the real server dependency JARs, not assumed copies of the player versions.</summary>
    internal static async Task ValidateAsync(string workspace, List<LocalMod> inventory, List<DeploymentAsset> assets,
        List<ServerFile> files, string folder, IManagedServer server, IProgress<string> progress, CancellationToken token)
    {
        JarMetadata[] incoming = assets.Where(a => a.Server).Select(a => JarRequirements.Read(a.LocalPath)).ToArray();
        if (incoming.Length == 0) return;
        string[] changed = incoming.SelectMany(j => j.Provides).Select(p => p.Id).ToArray();
        var local = new List<(LocalMod Mod, JarMetadata Metadata)>();
        foreach (LocalMod mod in inventory)
            try { local.Add((mod, JarRequirements.Read(Path.Combine(workspace, "mods", mod.Name)))); }
            catch (Exception error) when (error is IOException or InvalidDataException or Tomlyn.TomlException) { }
        var actual = new List<JarMetadata>(incoming);
        var checkedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var replaced = assets.Where(a => a.Old is not null).Select(a => a.Old!.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var requiredIds = incoming.SelectMany(j => j.Requires).Where(r => r.Side != "CLIENT" && r.Type is "required" or "incompatible")
            .Select(r => r.Id).Where(id => id is not ("minecraft" or "neoforge" or "java" or "fml") && !changed.Contains(id)).ToHashSet();
        // Include installed mods whose declared bounds constrain a version being replaced.
        var reverse = local.Where(p => !replaced.Contains(p.Mod.Name) && p.Metadata.Requires.Any(r => r.Side != "CLIENT" && changed.Contains(r.Id)))
            .SelectMany(p => p.Metadata.Provides).Select(p => p.Id);
        foreach (string id in requiredIds.Concat(reverse).Distinct())
        {
            var names = local.Where(p => p.Metadata.Provides.Any(m => m.Id == id)).Select(p => p.Mod.Name).ToArray();
            var possible = files.Where(f => f.IsFile && f.Name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && names.Any(name =>
            {
                string prefix = Regex.Replace(name, @"[-_](?=\d).*", "");
                return f.Name == name || f.Name.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) || f.Name.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase);
            })).ToArray();
            if (possible.Length > 4) throw new IOException("Several server files could provide " + id + ". Resolve duplicates before deploying.");
            foreach (ServerFile file in possible)
            {
                if (!checkedFiles.Add(file.Name)) continue;
                if (Path.GetFileName(file.Name) != file.Name || file.Size is <= 0 or > Pack.ModLimit) throw new IOException("Invalid server dependency file.");
                string destination = Path.Combine(folder, "server-dependencies", file.Name); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                progress.Report("Checking actual server dependency · " + file.Name);
                await server.DownloadAsync("/mods/" + file.Name, destination, file.Size, token);
                if (new FileInfo(destination).Length != file.Size) throw new IOException("A server dependency changed while checking it.");
                JarMetadata jar = JarRequirements.Read(destination);
                if (!jar.Provides.Any(m => m.Id == id)) continue;
                actual.Add(jar);
            }
        }
        var index = JarRequirements.Index(actual);
        var issue = incoming.SelectMany(j => JarRequirements.Problems(j, index, "SERVER")).Concat(
            actual.Except(incoming).SelectMany(j => JarRequirements.Problems(j, index, "SERVER")).Where(p => p.DependencyId is not null && changed.Contains(p.DependencyId))).FirstOrDefault();
        if (issue is not null) throw new InvalidDataException("Server requirements: " + issue.Message + " No update was deployed.");
    }
}
