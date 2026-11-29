using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bommenkop;

internal sealed record WorkerConnection(string HostingKey, string PublishingKey);
internal sealed record CloudRequest(string Action, string[]? Selections = null, string? PlanId = null, string? PlanDigest = null);
internal sealed record CloudMod(string Id, string Name, string File, string Installed, string Latest, string State,
    string Detail, bool Available, string? IconUrl);
internal sealed record CloudScan(long ReleaseId, string ReleaseVersion, DateTimeOffset CheckedAt, CloudMod[] Mods, string[] Notices);
internal sealed record SavedScan(PublishedRelease Before, UpdateReport Report);
internal sealed record CloudChange(string Name, string? Before, string After, bool Client, bool Server);
internal sealed record CloudPlan(string PlanId, string Digest, string ReleaseVersion, bool WasRunning,
    int ServerChanges, CloudChange[] Changes, DateTimeOffset ExpiresAt, string Summary);
internal sealed record CloudState(string Id, string State, string Phase, DateTimeOffset UpdatedAt,
    object? Result = null, string? Error = null);
internal sealed record RecoveryMessage(string Message);
internal sealed record CloudDeploymentResult(long? ReleaseId, string? ReleaseVersion, DateTimeOffset? CheckedAt,
    CloudMod[]? Mods, string[]? Notices, string Message);

internal static class Program
{
    private static string root = "", job = "", id = "";
    private static WorkerConnection connection = new("", "");
    private static DateTimeOffset lastProgress;

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--health"]) { Console.WriteLine("Bommenkop cloud worker 2.0.0 · ready"); return 0; }
        if (args is ["--self-test"]) { WorkerChecks.Run(); return 0; }
        if (args.Length != 2 || !Regex.IsMatch(args[1], "\\A[0-9a-f]{32}\\z")) return 2;
        root = Path.GetFullPath(args[0]); id = args[1]; job = Path.Combine(root, "jobs", id);
        if (!Directory.Exists(job)) return 2;
        Environment.SetEnvironmentVariable("BOMMENKOP_DATA", Path.Combine(root, "data"));
        Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR", Path.Combine(root, "runtime"));
        DeploymentRunner.JournalPath = Path.Combine(root, "deployment-journal.json");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(25));
        try
        {
            using var exclusive = new FileStream(Path.Combine(root, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            connection = Read<WorkerConnection>(Path.Combine(root, "connection.json"), 8192);
            CloudRequest request = Read<CloudRequest>(Path.Combine(job, "request.json"), 32768);
            SetState("running", "Connecting to Bommenkop…");
            using var server = new ManagedServer(connection.HostingKey);
            using var releases = new ReleaseClient();
            IProgress<string> progress = new SynchronousProgress(Progress);
            object result;
            switch (request.Action)
            {
                case "scan": result = await Scan(releases, progress, timeout.Token); break;
                case "prepare": result = await Prepare(request, releases, server, progress, timeout.Token); break;
                case "deploy":
                    DeploymentPlan plan = LoadPlan(request);
                    DeploymentOutcome outcome = await DeploymentRunner.RunAsync(plan, server, releases.LatestAsync,
                        (release, previous, token) => releases.PublishAsync(release, connection.PublishingKey, previous, token), progress, timeout.Token);
                    try
                    {
                        CloudScan fresh = await Scan(releases, progress, timeout.Token);
                        result = new CloudDeploymentResult(fresh.ReleaseId, fresh.ReleaseVersion, fresh.CheckedAt, fresh.Mods, fresh.Notices, outcome.Message);
                    }
                    catch (Exception)
                    {
                        // Publication is already committed. A later read-only scan failure
                        // must not misreport the completed deployment as failed.
                        result = new CloudDeploymentResult(null, null, null, null, null,
                            outcome.Message + " Refresh the mod scan to check remaining updates.");
                    }
                    break;
                case "recover":
                    result = (object?)await DeploymentRunner.RecoverAsync(server, releases.LatestAsync, progress, timeout.Token)
                        ?? new RecoveryMessage("The previous files were restored. The server remains stopped.");
                    break;
                default: throw new InvalidDataException("Unknown update action.");
            }
            SetState("complete", "Finished", result);
            return 0;
        }
        catch (Exception error)
        {
            string message = error is OperationCanceledException ? "The update timed out. Check recovery before starting another update." : error.Message;
            foreach (string value in new[] { connection.HostingKey, connection.PublishingKey }.Where(v => v.Length > 0))
                message = message.Replace(value, "[redacted]", StringComparison.Ordinal);
            SetState("failed", "Update stopped", error: message);
            return 1;
        }
    }

    private static async Task<CloudScan> Scan(ReleaseClient releases, IProgress<string> progress, CancellationToken token)
    {
        if (DeploymentRunner.Pending() is not null) throw new IOException("Recover the unfinished deployment before scanning again.");
        PublishedRelease before = await releases.LatestAsync(token) ?? throw new IOException("No player release is published.");
        string workspace = File.Exists(Path.Combine(root, "workspace-path.json"))
            ? Read<string>(Path.Combine(root, "workspace-path.json"), 8192) : Path.Combine(root, "workspace");
        if (!Path.GetFullPath(workspace).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidDataException("Invalid workspace.");
        bool ready = false;
        try
        {
            Release existing = await ModWorkspace.ScanAsync(workspace, before.Release.Version, "", token);
            ready = Pack.Files(existing).OrderBy(Pack.ProjectKey).SequenceEqual(Pack.Files(before.Release).OrderBy(Pack.ProjectKey));
        }
        catch (Exception error) when (error is IOException or InvalidDataException) { }
        if (!ready)
        {
            // A release gets its own workspace; independent desktop edits are never overwritten.
            workspace = Path.Combine(root, "workspaces", before.Id.ToString());
            await ModWorkspace.InitializeAsync(workspace, before, "", progress, token);
        }
        AtomicFile.Write(Path.Combine(root, "workspace-path.json"), JsonSerializer.SerializeToUtf8Bytes(workspace, Pack.Json));
        List<LocalMod> inventory = await ModWorkspace.InventoryAsync(workspace, token);
        using var service = new OnlineUpdates();
        UpdateReport report = await service.CheckAsync(inventory, "", progress, token, workspace);
        var saved = new SavedScan(before, report);
        AtomicFile.Write(Path.Combine(root, "scan.json"), JsonSerializer.SerializeToUtf8Bytes(saved, Pack.Json));
        CloudScan summary = Summary(saved);
        AtomicFile.Write(Path.Combine(root, "latest-scan.json"), JsonSerializer.SerializeToUtf8Bytes(summary, Pack.Json));
        return summary;
    }

    private static async Task<CloudPlan> Prepare(CloudRequest request, ReleaseClient releases, IManagedServer server,
        IProgress<string> progress, CancellationToken token)
    {
        if (DeploymentRunner.Pending() is not null) throw new IOException("Recover the unfinished deployment first.");
        SavedScan saved = Read<SavedScan>(Path.Combine(root, "scan.json"), 8 * Pack.ManifestLimit);
        if (saved.Report.CheckedAt < DateTimeOffset.UtcNow.AddMinutes(-30)) throw new IOException("Scan for updates again; this result is more than thirty minutes old.");
        if ((await releases.LatestAsync(token))?.Id != saved.Before.Id) throw new IOException("The published pack changed. Scan again before updating.");
        string[] selection = request.Selections ?? [];
        if (selection.Length is < 1 or > 20 || selection.Distinct().Count() != selection.Length) throw new InvalidDataException("Select one to twenty different compatible updates.");
        List<ModUpdate> selected = saved.Report.Mods.Where(m => m.Available && selection.Contains(SelectionId(m))).ToList();
        if (selected.Count != selection.Length) throw new InvalidDataException("A selected update is not available or compatible. Scan again.");
        string workspace = Read<string>(Path.Combine(root, "workspace-path.json"), 8192);
        if (!Path.GetFullPath(workspace).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new InvalidDataException("Invalid workspace.");
        List<LocalMod> inventory = await ModWorkspace.InventoryAsync(workspace, token);
        DeploymentPlan plan = await DeploymentPlanner.PrepareManyAsync(workspace, saved.Before, selected, inventory, saved.Report.Mods, server, progress, token);
        string path = Path.Combine(plan.Folder, "plan.json");
        string digest = await DeploymentPlanner.HashAsync(path, token);
        return new CloudPlan(plan.Id, digest, plan.After.Version, plan.WasRunning, plan.Server.Count,
            plan.Assets.Select(a => new CloudChange(a.Title, a.Old?.Name, a.File.Name, a.Client, a.Server)).ToArray(),
            DateTimeOffset.UtcNow.AddMinutes(30), plan.Description);
    }

    private static DeploymentPlan LoadPlan(CloudRequest request)
    {
        if (request.PlanId is null || !Regex.IsMatch(request.PlanId, "\\A[0-9a-f]{32}\\z")
            || request.PlanDigest is null || !Regex.IsMatch(request.PlanDigest, "\\A[0-9a-f]{64}\\z")) throw new InvalidDataException("Review the update plan before deploying.");
        string path = Path.Combine(Pack.Data, "Publisher", "Deployments", request.PlanId, "plan.json");
        if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddMinutes(-30)) throw new IOException("The prepared update expired. Prepare it again.");
        string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(digest), Convert.FromHexString(request.PlanDigest))) throw new InvalidDataException("The prepared update changed. Review again.");
        DeploymentPlan plan = Read<DeploymentPlan>(path, 8 * Pack.ManifestLimit);
        if (plan.Id != request.PlanId) throw new InvalidDataException("Invalid update plan.");
        return plan;
    }

    private static CloudScan Summary(SavedScan saved) => new(saved.Before.Id, saved.Before.Release.Version, saved.Report.CheckedAt,
        saved.Report.Mods.Select(m => new CloudMod(SelectionId(m), m.Name, m.Mod.Name, m.Installed, m.Latest,
            m.State, m.Detail, m.Available, m.IconUrl)).OrderBy(m => !m.Available).ThenBy(m => m.Name).ToArray(), saved.Report.Notices);
    private static string SelectionId(ModUpdate mod) => mod.Download is { } v ? v.ProjectId + ":" + v.Id : mod.Mod.Name;
    private static T Read<T>(string path, int limit)
    {
        if (!File.Exists(path) || new FileInfo(path).Length > limit) throw new IOException("Required cloud update data is missing or too large. Scan again.");
        return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Pack.Json) ?? throw new InvalidDataException("Unreadable cloud update data.");
    }
    private static void Progress(string message)
    {
        if (DateTimeOffset.UtcNow - lastProgress < TimeSpan.FromMilliseconds(500)) return;
        lastProgress = DateTimeOffset.UtcNow; SetState("running", message);
    }
    private static void SetState(string state, string phase, object? result = null, string? error = null) =>
        AtomicFile.Write(Path.Combine(job, "status.json"), JsonSerializer.SerializeToUtf8Bytes(new CloudState(id, state, phase, DateTimeOffset.UtcNow, result, error), Pack.Json));
    private sealed class SynchronousProgress(Action<string> callback) : IProgress<string> { public void Report(string value) => callback(value); }
}
