using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bommenkop;

internal sealed record WorkspaceCatalog(int Schema, string Neoforge, List<ModFile> Files);

internal sealed record LocalMod(string Name, string Title, string Version, string ModId, string Sha1,
    string Sha256, long Size, string? UpdateUrl, string? Homepage, ModFile? PublishedFile);

/// <summary>A publisher-owned workspace. It never needs the CurseForge app or its profile database.</summary>
internal static partial class ModWorkspace
{
    internal static string DefaultPath => Path.Combine(Pack.Data, "Publisher", "Modpack");
    internal const string CatalogName = "bommenkop-pack.json";

    internal static async Task InitializeAsync(string root, PublishedRelease published, string source,
        IProgress<string> progress, CancellationToken token)
    {
        Pack.Validate(published.Release);
        root = Path.GetFullPath(root);
        if (File.Exists(Path.Combine(root, CatalogName))) return;
        EnsureDirectory(root);
        string mods = Path.Combine(root, "mods");
        EnsureDirectory(mods);
        // Prepare first imports in a separate folder, so cancellation cannot leave a publishable partial pack.
        if (!Directory.EnumerateFiles(mods, "*.jar").Any())
        {
            string staging = Path.Combine(root, ".initial-import");
            EnsureDirectory(staging);
            string stagingMods = Path.Combine(staging, "mods");
            EnsureDirectory(stagingMods);
            int copied = 0;
            foreach (ModFile mod in Pack.Files(published.Release))
            {
                token.ThrowIfCancellationRequested();
                string original = Path.Combine(source, "mods", mod.Name);
                if (!await MatchesAsync(original, mod, token)) continue;
                string destination = Path.Combine(stagingMods, mod.Name);
                if (File.Exists(destination))
                {
                    if (await MatchesAsync(destination, mod, token)) { copied++; continue; }
                    throw new IOException("A previous import contains a changed file. Choose a new empty publishing folder.");
                }
                File.Copy(original, destination, overwrite: false);
                if (!await MatchesAsync(destination, mod, token)) throw new IOException("A source mod changed during import. Retry the import.");
                progress.Report($"Preparing the independent modpack · {++copied}/{Pack.Files(published.Release).Count}");
            }
            using var installer = new PackInstaller(staging);
            await installer.ApplyAsync(published, new Progress<InstallProgress>(p => progress.Report(p.Message)), token);
            token.ThrowIfCancellationRequested();
            if (Directory.EnumerateFileSystemEntries(mods).Any()) throw new IOException("The destination changed during import. Choose another empty folder.");
            Directory.Delete(mods); // Empty only. Never remove the owner's existing files.
            Directory.Move(stagingMods, mods);
        }
        SaveCatalog(root, new WorkspaceCatalog(1, published.Release.Neoforge, Pack.Files(published.Release)));
    }

    internal static WorkspaceCatalog ReadCatalog(string root)
    {
        string path = Path.Combine(Path.GetFullPath(root), CatalogName);
        if (!File.Exists(path)) throw new IOException("Prepare this folder from the published Bommenkop release first.");
        if (new FileInfo(path).Length > Pack.ManifestLimit) throw new InvalidDataException("The workspace catalogue is too large.");
        WorkspaceCatalog catalog = JsonSerializer.Deserialize<WorkspaceCatalog>(File.ReadAllBytes(path), Pack.Json)
            ?? throw new InvalidDataException("The workspace catalogue is unreadable.");
        if (catalog.Schema != 1 || !Pack.IsNeoForge(catalog.Neoforge)) throw new InvalidDataException("Unsupported modpack catalogue.");
        // History may contain several files for one project; validate each individual source record.
        foreach (ModFile file in catalog.Files)
            Pack.ValidateFile(file);
        return catalog;
    }

    internal static async Task<List<LocalMod>> InventoryAsync(string root, CancellationToken token)
    {
        WorkspaceCatalog catalog = ReadCatalog(root);
        string mods = Path.Combine(Path.GetFullPath(root), "mods");
        RejectLink(mods);
        var known = catalog.Files.GroupBy(m => m.Sha256, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var result = new List<LocalMod>();
        foreach (string path in Directory.EnumerateFiles(mods, "*.jar").Order(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            RejectLink(path);
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > Pack.ModLimit) throw new InvalidDataException($"Invalid mod size: {info.Name}");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            string sha1 = Convert.ToHexString(await SHA1.HashDataAsync(stream, token)).ToLowerInvariant();
            stream.Position = 0;
            string sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
            ModFile? published = known.GetValueOrDefault(sha256)?.FirstOrDefault(f => f.Name == info.Name && f.Size == info.Length);
            stream.Position = 0;
            string title = Path.GetFileNameWithoutExtension(info.Name), version = "Unknown", modId = "";
            string? update = null, homepage = null;
            try
            {
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                ZipArchiveEntry? descriptor = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
                if (descriptor is { Length: < 262144 })
                {
                    using var reader = new StreamReader(descriptor.Open());
                    string toml = await reader.ReadToEndAsync(token);
                    title = Value(toml, "displayName") ?? title;
                    version = Value(toml, "version") ?? version;
                    modId = Value(toml, "modId") ?? "";
                    update = Value(toml, "updateJSONURL");
                    homepage = Value(toml, "displayURL");
                    if (version.Contains("${", StringComparison.Ordinal))
                    {
                        ZipArchiveEntry? manifest = zip.GetEntry("META-INF/MANIFEST.MF");
                        if (manifest is { Length: < 65536 })
                        {
                            using var manifestReader = new StreamReader(manifest.Open());
                            string text = await manifestReader.ReadToEndAsync(token);
                            version = Regex.Match(text, @"(?m)^Implementation-Version:\s*([^\r\n]+)").Groups[1].Value.Trim();
                        }
                        if (version.Length == 0 || version.Contains("${", StringComparison.Ordinal)) version = "See filename";
                    }
                }
            }
            catch (InvalidDataException) { throw new InvalidDataException($"{info.Name} is not a readable mod JAR."); }
            result.Add(new LocalMod(info.Name, title, version, modId, sha1, sha256, info.Length, update, homepage, published));
        }
        if (result.Count is 0 or > 500) throw new InvalidDataException("The workspace needs 1–500 active mod JARs.");
        return result;
    }

    internal static async Task<Release> ScanAsync(string root, string version, string notes, CancellationToken token)
    {
        List<LocalMod> inventory = await InventoryAsync(root, token);
        LocalMod? unknown = inventory.FirstOrDefault(m => m.PublishedFile is null);
        if (unknown is not null)
            throw new InvalidDataException($"{unknown.Name} has no verified publication source. Import its Modrinth release, or restore its approved version.");
        var release = new Release(2, version, Pack.Minecraft, ReadCatalog(root).Neoforge, Pack.Server, notes,
            inventory.Select(m => m.PublishedFile!).Where(m => m.Provider != "bommenkop").ToList())
        { OwnedMods = inventory.Select(m => m.PublishedFile!).Where(m => m.Provider == "bommenkop").ToList() };
        Pack.Validate(release);
        return release;
    }

    internal static void Register(string root, ModFile mod)
    {
        WorkspaceCatalog catalog = ReadCatalog(root);
        Pack.ValidateFile(mod);
        var files = catalog.Files.Where(f => f.Name != mod.Name || f.Sha256 != mod.Sha256).Append(mod).ToList();
        SaveCatalog(root, catalog with { Files = files });
    }

    internal static async Task<bool> MatchesAsync(string path, ModFile mod, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        RejectLink(path);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return input.Length == mod.Size && Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(mod.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static void SaveCatalog(string root, WorkspaceCatalog catalog) =>
        AtomicFile.Write(Path.Combine(root, CatalogName), JsonSerializer.SerializeToUtf8Bytes(catalog, Pack.Json));

    private static string? Value(string toml, string key) =>
        Regex.Match(toml, "(?m)^\\s*" + Regex.Escape(key) + "\\s*=\\s*[\"']([^\"'\\r\\n]*)[\"']").Groups[1] is { Success: true } match ? match.Value.Trim() : null;

    private static void EnsureDirectory(string path) { Directory.CreateDirectory(path); RejectLink(path); }
    internal static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Choose an ordinary folder or file instead of a symbolic link.");
    }
}
