using System.IO.Compression;
using System.Text.Json;

namespace Bommenkop;

internal static class WorkerChecks
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool pass, string name) { if (!pass) throw new InvalidDataException(name); Console.WriteLine("PASS " + name); checks++; }
        T RoundTrip<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))
            ?? throw new InvalidDataException("Contract round trip failed.");
        var file = new ModFile("fixture.jar", new string('a', 64), 123, "https://cdn.modrinth.com/data/AbCd1234/versions/EfGh5678/fixture.jar", 0, 0)
        { Provider = "modrinth", SourceProject = "AbCd1234", SourceVersion = "EfGh5678" };
        var release = new Release(2, "1.0.10", Pack.Minecraft, Pack.NeoForge, Pack.Server, "test", [file]);
        var before = new PublishedRelease(10, release);
        var owned = new ModFile("bommenkop-astralith-2.0.0.jar",new string('c',64),100,
            "https://arcanoxis.com/bommenkop/mods/"+new string('c',64)+"/bommenkop-astralith-2.0.0.jar",0,0)
            {Provider="bommenkop",SourceProject="bommenkop_astralith",SourceVersion="2.0.0"};
        var native = release with { OwnedMods=[owned] };
        Pack.Validate(native);
        Check(RoundTrip(native).OwnedMods.Single()==owned,"native updater preserves first-party client mods across future releases");
        Check(RoundTrip(before).Release.Mods.Single().Sha256 == file.Sha256, "native release contract retains integrity metadata");
        Check(RoundTrip(new PublishRequest(10, release)).PreviousId == 10, "native publication compares the previous release");
        var local = new LocalMod(file.Name, "Fixture", "1.0", "fixture", new string('a',40), file.Sha256, file.Size, null, null, file);
        var version = new MrVersion("EfGh5678", "AbCd1234", "2.0", DateTimeOffset.UtcNow, "release", [Pack.Minecraft], ["neoforge"],
            [new MrFile(file.Name, new Dictionary<string,string>{{"sha512",new string('b',128)}},file.Size,file.Url,true)]);
        var update = new ModUpdate(local, "Update available", "1.0", "2.0", "Modrinth", "test", null, version) { RequirementsChecked = true };
        var report = new UpdateReport(DateTimeOffset.UtcNow, [update], []);
        Check(RoundTrip(new SavedScan(before,report)).Report.Mods.Single().Available, "native scan cache preserves verified update eligibility");
        Check(RoundTrip(new WorkspaceCatalog(1,Pack.NeoForge,[file])).Files.Count == 1,"native workspace catalogue round trip");
        var plan = new DeploymentPlan(new string('a',32),"workspace","folder",before,release,
            [new DeploymentAsset(local,file,"fixture.jar","fixture",true,true,"Fixture")], [new RemoteSwap(0,[new RemoteOld(file.Name,123,file.Sha256,"old.jar")],false)], false);
        Check(RoundTrip(plan).Assets.Single().Server,"native deployment plan preserves server placement");
        Check(RoundTrip(new DeploymentJournal(plan,"Preparing")).Phase == "Preparing","native recovery journal round trip");
        var scan = new CloudScan(10,"1.0.10",DateTimeOffset.UtcNow,[],[]);
        var state = new CloudState(new string('a',32),"complete","Finished",DateTimeOffset.UtcNow,scan);
        Check(RoundTrip(state).Result is JsonElement,"native job status serializes typed results without reflection");
        Check(RoundTrip(new CloudDeploymentResult(11,"1.0.11",DateTimeOffset.UtcNow,[],[],"Published")).ReleaseId == 11,
            "native deployment completion returns the refreshed player release");
        Check(RoundTrip(new CloudRequest("prepare",["AbCd1234:EfGh5678"])).Selections!.Length == 1,"native request round trip");
        Check(JsonSerializer.Serialize(new ServerPowerRequest("stop")).Contains("\"signal\":\"stop\""),"native server control payload keeps exact API shape");
        Check(JsonSerializer.Serialize(new ModrinthUpdateLookup([],"sha1",["neoforge"],[Pack.Minecraft],["release"])).Contains("\"game_versions\""),"native Modrinth compatibility facets keep exact API shape");
        string jar = Path.Combine(Path.GetTempPath(),"bommenkop-aot-"+Guid.NewGuid().ToString("N")+".jar");
        try
        {
            using (var archive = ZipFile.Open(jar,ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("META-INF/neoforge.mods.toml").Open()))
                writer.Write("modLoader=\"javafml\"\nloaderVersion=\"[4,)\"\n[[mods]]\nmodId=\"fixture\"\nversion=\"1.0\"\ndisplayName=\"Fixture\"\n[[dependencies.fixture]]\nmodId=\"neoforge\"\ntype=\"required\"\nversionRange=\"[21.1.265,)\"\nside=\"BOTH\"\n");
            var metadata = JarRequirements.Read(jar);
            Check(metadata.Provides.Single().Id == "fixture" && metadata.Requires.Any(r=>r.Id=="neoforge"),"native TOML parser verifies actual JAR dependency declarations");
        }
        finally { if(File.Exists(jar)) File.Delete(jar); }
        Console.WriteLine(checks+" native cloud contract checks passed.");
    }
}
