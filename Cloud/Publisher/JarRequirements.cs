using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace Bommenkop;

internal sealed record ProvidedMod(string Id, string Version, bool Bundled = false);
internal sealed record ModRequirement(string Owner, string Id, string Range, string Type, string Side);
internal sealed record JarMetadata(string Path, ProvidedMod[] Provides, ModRequirement[] Requires, string Loader, string LoaderRange);
internal sealed record RequirementProblem(string State, string Message, string? DependencyId = null);

/// <summary>Reads declarations as data; it never loads or executes a downloaded mod.</summary>
internal static class JarRequirements
{
    internal static JarMetadata Read(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return Read(zip, path);
    }

    private static JarMetadata Read(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
        if (entry is not { Length: > 0 and < 262144 }) throw new InvalidDataException("The JAR has no readable NeoForge descriptor.");
        TomlTable root;
        try
        {
            using var reader = new StreamReader(entry.Open());
            root = TomlSerializer.Deserialize(reader.ReadToEnd(), JarTomlContext.Default.TomlTable) ?? throw new InvalidDataException("Empty mod descriptor.");
        }
        catch (TomlException error) { throw new InvalidDataException("The mod's requirements could not be parsed: " + error.Message); }
        string jarVersion = "";
        if (zip.GetEntry("META-INF/MANIFEST.MF") is { Length: < 65536 } manifest)
        {
            using var reader = new StreamReader(manifest.Open());
            jarVersion = Regex.Match(reader.ReadToEnd(), @"(?m)^Implementation-Version:\s*([^\r\n]+)").Groups[1].Value.Trim();
        }
        var provided = Tables(Get(root, "mods")).Select(t => new ProvidedMod(Text(t, "modId"),
            Text(t, "version").Replace("${file.jarVersion}", jarVersion, StringComparison.Ordinal))).ToList();
        if (provided.Count == 0 || provided.Any(m => !Regex.IsMatch(m.Id, @"\A[a-z][a-z0-9_]{1,63}\z")))
            throw new InvalidDataException("The JAR has no valid declared mod IDs.");
        var requires = DeclaredRequirements(root);

        // Bundled NeoForge mods satisfy dependencies too (for example Create's embedded libraries).
        if (zip.GetEntry("META-INF/jarjar/metadata.json") is { Length: < 262144 } jarjar)
        {
            using var input = jarjar.Open(); using JsonDocument json = JsonDocument.Parse(input);
            if (json.RootElement.TryGetProperty("jars", out JsonElement jars))
            {
                long expanded = 0;
                if (jars.GetArrayLength() > 80) throw new InvalidDataException("Too many bundled libraries to verify automatically.");
                foreach (JsonElement nested in jars.EnumerateArray())
                {
                    if (!nested.TryGetProperty("path", out JsonElement name)) continue;
                    var child = zip.GetEntry(name.GetString() ?? "");
                    if (child is null) throw new InvalidDataException("A declared bundled library is missing from the JAR.");
                    if (child.Length > 32 * 1024 * 1024 || (expanded += child.Length) > 96 * 1024 * 1024)
                        throw new InvalidDataException("Bundled libraries are too large to verify automatically. Review this release manually.");
                    using var memory = new MemoryStream(); using (var stream = child.Open()) stream.CopyTo(memory);
                    memory.Position = 0; using var bundled = new ZipArchive(memory, ZipArchiveMode.Read);
                    if (bundled.GetEntry("META-INF/neoforge.mods.toml") is null && bundled.GetEntry("META-INF/mods.toml") is null) continue;
                    // Read bundled declarations too, without recursively extracting or executing their code.
                    var metadata = ReadDescriptorOnly(bundled, path + "!" + child.FullName);
                    provided.AddRange(metadata.Provides.Select(p => p with { Bundled = true }));
                    requires.AddRange(metadata.Requires);
                    if (metadata.Loader is not ("javafml" or "lowcodefml")) throw new InvalidDataException("A bundled mod uses an unverified language loader: " + metadata.Loader);
                    requires.Add(new(metadata.Provides.FirstOrDefault()?.Id ?? "Bundled mod", "fml", metadata.LoaderRange, "required", "BOTH"));
                }
            }
        }
        return new(path, provided.ToArray(), requires.ToArray(), Text(root, "modLoader", "javafml"), Text(root, "loaderVersion", "[0,)"));
    }

    private static JarMetadata ReadDescriptorOnly(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
        if (entry is not { Length: > 0 and < 262144 }) throw new InvalidDataException("Unreadable bundled mod descriptor.");
        using var reader = new StreamReader(entry.Open());
        TomlTable root = TomlSerializer.Deserialize(reader.ReadToEnd(), JarTomlContext.Default.TomlTable) ?? throw new InvalidDataException("Empty bundled descriptor.");
        string version = "";
        if (zip.GetEntry("META-INF/MANIFEST.MF") is { Length: < 65536 } manifest)
        { using var text = new StreamReader(manifest.Open()); version = Regex.Match(text.ReadToEnd(), @"(?m)^Implementation-Version:\s*([^\r\n]+)").Groups[1].Value.Trim(); }
        return new(path, Tables(Get(root, "mods")).Select(t => new ProvidedMod(Text(t, "modId"),
            Text(t, "version").Replace("${file.jarVersion}", version, StringComparison.Ordinal))).ToArray(), DeclaredRequirements(root).ToArray(),
            Text(root, "modLoader", "javafml"), Text(root, "loaderVersion", "[0,)"));
    }

    private static List<ModRequirement> DeclaredRequirements(TomlTable root)
    {
        var result = new List<ModRequirement>();
        if (Get(root, "dependencies") is TomlTable dependencies)
            foreach (var owner in dependencies)
                foreach (TomlTable table in Tables(owner.Value))
                {
                    string type = Text(table, "type");
                    if (type.Length == 0) type = Get(table, "mandatory") is false ? "optional" : "required";
                    result.Add(new(owner.Key, Text(table, "modId"), Text(table, "versionRange", "[0,)"), type, Text(table, "side", "BOTH").ToUpperInvariant()));
                }
        if (Get(root, "features") is TomlTable features)
            foreach (var owner in features)
                if (owner.Value is TomlTable feature && feature.TryGetValue("javaVersion", out object? range))
                    result.Add(new(owner.Key, "java", range?.ToString() ?? "", "required", "BOTH"));
        return result;
    }

    private static IEnumerable<TomlTable> Tables(object? value) => value is IEnumerable list
        ? list.Cast<object?>().OfType<TomlTable>() : [];
    private static object? Get(TomlTable table, string key) => table.TryGetValue(key, out object? value) ? value : null;
    private static string Text(TomlTable table, string key, string fallback = "") => Get(table, key)?.ToString() ?? fallback;

    internal static Dictionary<string, ProvidedMod> Index(IEnumerable<JarMetadata> jars)
    {
        var result = new Dictionary<string, ProvidedMod>(StringComparer.Ordinal);
        foreach (var item in jars.SelectMany(j => j.Provides)) result.TryAdd(item.Id, item);
        result["minecraft"] = new("minecraft", Pack.Minecraft);
        result["neoforge"] = new("neoforge", Pack.NeoForge);
        result["java"] = new("java", "21");
        result["fml"] = new("fml", "4");
        return result;
    }

    internal static RequirementProblem? RuntimeProblem(JarMetadata jar)
    {
        if (jar.Loader is not ("javafml" or "lowcodefml"))
            return new("Needs verification", "This mod uses the " + jar.Loader + " language loader. Its installed loader version must be verified.");
        if (Contains("4", jar.LoaderRange) != true)
            return new("Needs verification", "This mod requires language loader " + jar.LoaderRange + "; this pack uses FML 4.");
        return Problems(jar, Index([])).FirstOrDefault(p => p.DependencyId is "neoforge" or "minecraft" or "java" or "fml");
    }

    internal static IEnumerable<RequirementProblem> Problems(JarMetadata jar, IReadOnlyDictionary<string, ProvidedMod> installed,
        string side = "BOTH")
    {
        foreach (ModRequirement requirement in jar.Requires)
        {
            if (side != "BOTH" && requirement.Side != "BOTH" && requirement.Side != side) continue;
            if (requirement.Type is not ("required" or "incompatible")) continue;
            bool present = installed.TryGetValue(requirement.Id, out ProvidedMod? found);
            if (!present && requirement.Type == "incompatible") continue;
            if (!present)
            { yield return new("Missing dependency", $"{requirement.Owner} needs {requirement.Id} {requirement.Range}.", requirement.Id); continue; }
            bool? accepts = Contains(found!.Version, requirement.Range);
            if (accepts is null)
            { yield return new("Needs verification", $"Cannot verify {requirement.Id} {found.Version} against {requirement.Range}.", requirement.Id); continue; }
            bool invalid = requirement.Type == "required" ? !accepts.Value : accepts.Value;
            if (invalid)
            {
                string state = requirement.Id == "neoforge" ? "NeoForge blocked" : "Dependency blocked";
                string detail = requirement.Type == "required"
                    ? $"{requirement.Owner} needs {requirement.Id} {requirement.Range}; the pack has {found.Version}."
                    : $"{requirement.Owner} is incompatible with {requirement.Id} {found.Version}.";
                yield return new(state, detail, requirement.Id);
            }
        }
    }

    // Maven-style numeric bounds and ordinary qualifiers. Unknown syntax fails closed.
    // Numeric components are compared naturally; missing components equal zero (21.1 = 21.1.0).
    internal static bool? Contains(string installed, string specification)
    {
        if (installed.Length == 0 || installed.Contains("${", StringComparison.Ordinal)) return null;
        string range = specification.Trim();
        var intervals = Regex.Matches(range, @"[\[\(][^\]\)]*[\]\)]");
        if (intervals.Count == 0 || Regex.Replace(range, @"[\[\(][^\]\)]*[\]\)]|\s|,", "").Length != 0) return null;
        bool uncertain = false;
        foreach (Match interval in intervals)
        {
            string text = interval.Value; string[] bounds = text[1..^1].Split(',');
            if (bounds.Length == 1)
            {
                if (text[0] != '[' || text[^1] != ']') return null;
                int? comparison = Compare(installed, bounds[0].Trim());
                if (comparison == 0) return true;
                if (comparison is null) uncertain = true;
                continue;
            }
            if (bounds.Length != 2) return null;
            bool matches = true, unknown = false;
            for (int index = 0; index < 2; index++)
            {
                if (bounds[index].Trim().Length == 0) continue;
                int? comparison = Compare(installed, bounds[index].Trim());
                if (comparison is null) { unknown = true; continue; }
                if (index == 0 && (comparison < 0 || comparison == 0 && text[0] != '[')) matches = false;
                if (index == 1 && (comparison > 0 || comparison == 0 && text[^1] != ']')) matches = false;
            }
            if (matches && !unknown) return true;
            uncertain |= matches && unknown;
        }
        return uncertain ? null : false;
    }

    private static int? Compare(string left, string right)
    {
        if (left == right) return 0;
        Match a = Regex.Match(left, @"\A(?<n>\d+(?:[.\-_]\d+)*)(?<q>.*)\z");
        Match b = Regex.Match(right, @"\A(?<n>\d+(?:[.\-_]\d+)*)(?<q>.*)\z");
        if (!a.Success || !b.Success) return null;
        string[] x = Regex.Split(a.Groups["n"].Value, @"[.\-_]"), y = Regex.Split(b.Groups["n"].Value, @"[.\-_]");
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            if (!long.TryParse(i < x.Length ? x[i] : "0", out long p) || !long.TryParse(i < y.Length ? y[i] : "0", out long q)) return null;
            if (p != q) return p.CompareTo(q);
        }
        string suffixA = a.Groups["q"].Value.TrimStart('-', '.', '_').ToLowerInvariant();
        string suffixB = b.Groups["q"].Value.TrimStart('-', '.', '_').ToLowerInvariant();
        if (suffixA == suffixB) return 0;
        int? Rank(string suffix) => suffix switch { "" or "final" or "ga" or "release" => 0, "snapshot" => -1, _ => null };
        int? rankA = Rank(suffixA), rankB = Rank(suffixB);
        return rankA.HasValue && rankB.HasValue ? rankA.Value.CompareTo(rankB.Value) : null;
    }
}
