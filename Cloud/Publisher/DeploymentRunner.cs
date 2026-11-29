using System.IO;
using System.Text.Json;

namespace Bommenkop;

internal sealed record DeploymentJournal(DeploymentPlan Plan, string Phase, string? Message = null);
internal sealed record DeploymentOutcome(PublishedRelease Release, string Message);

internal static class DeploymentRunner
{
    internal static string JournalPath { get; set; } = Path.Combine(Pack.Data, "Publisher", "deployment-journal.json");
    internal static DeploymentJournal? Pending()
    {
        if (!File.Exists(JournalPath)) return null;
        DeploymentJournal? journal = JsonSerializer.Deserialize<DeploymentJournal>(File.ReadAllBytes(JournalPath), Pack.Json);
        return journal?.Phase is "Complete" or "Rolled back" ? null : journal;
    }

    internal static string? LastSuccess(long releaseId)
    {
        if (!File.Exists(JournalPath)) return null;
        DeploymentJournal? journal = JsonSerializer.Deserialize<DeploymentJournal>(File.ReadAllBytes(JournalPath), Pack.Json);
        return journal is { Phase: "Complete", Message: not null } && journal.Plan.After.Version is { } version
            ? "Last deployment · " + journal.Message : null;
    }

    internal static async Task<DeploymentOutcome> RunAsync(DeploymentPlan plan, IManagedServer server,
        Func<CancellationToken, Task<PublishedRelease?>> latest,
        Func<Release, long, CancellationToken, Task<PublishedRelease>> publish,
        IProgress<string> progress, CancellationToken token)
    {
        if (Pending() is not null) throw new IOException("Recover the previous deployment before starting another update.");
        if ((await latest(token))?.Id != plan.Before.Id) throw new IOException("The live pack changed after preparation. Preview the update again.");
        if (await server.StateAsync(token) != (plan.WasRunning ? "running" : "offline")) throw new IOException("The server state changed. Preview the update again.");
        await VerifyWorkspaceAsync(plan, token);
        string catalog = Path.Combine(plan.Workspace, ModWorkspace.CatalogName);
        File.Copy(catalog, Path.Combine(plan.Folder, "catalog-before.json"), overwrite: false);
        Save(plan, "Preparing");
        string remote = "/.bommenkop-updates/" + plan.Id;
        bool changed = false, publishing = false;
        try
        {
            if (plan.WasRunning && plan.Server.Count > 0)
            {
                progress.Report("Stopping the server gracefully for the update…"); await server.PowerAsync("stop", token);
                await WaitOfflineAsync(server, token);
            }
            if (plan.Server.Count > 0)
            {
                List<ServerFile> root = await server.ListAsync("/", token);
                if (!root.Any(f => f.Name == ".bommenkop-updates" && !f.IsFile)) await server.CreateFolderAsync("/", ".bommenkop-updates", token);
                await server.CreateFolderAsync("/.bommenkop-updates", plan.Id, token);
                await server.CreateFolderAsync(remote, "new", token); await server.CreateFolderAsync(remote, "old", token);
                await server.CreateFolderAsync(remote, "failed", token);
                foreach (RemoteSwap swap in plan.Server.Where(s => !s.AlreadyCurrent))
                {
                    DeploymentAsset asset = plan.Assets[swap.Asset];
                    progress.Report("Uploading and checking server JAR · " + asset.Title);
                    await server.UploadAsync(asset.LocalPath, remote + "/new", token);
                    string verify = Path.Combine(plan.Folder, "verify-" + asset.File.Name);
                    await server.DownloadAsync(remote + "/new/" + asset.File.Name, verify, asset.File.Size, token);
                    if (!await ModWorkspace.MatchesAsync(verify, asset.File, token)) throw new IOException("The server upload failed its integrity check. Active mods were not replaced.");
                }
            }
            token.ThrowIfCancellationRequested();
            if (plan.Server.Count > 0 && await server.StateAsync(token) != "offline") throw new IOException("The server was started while the update was preparing. Stop it and preview again.");
            Save(plan, "Replacing files"); changed = true;
            foreach (RemoteSwap swap in plan.Server)
            {
                DeploymentAsset asset = plan.Assets[swap.Asset];
                foreach (RemoteOld old in swap.OldFiles)
                {
                    progress.Report("Replacing server mod · " + old.Name);
                    // Compare with the read-only preparation snapshot immediately before moving it.
                    string recheck = Path.Combine(plan.Folder, "check-" + old.Name);
                    await server.DownloadAsync("/mods/" + old.Name, recheck, old.Size, token);
                    if (await DeploymentPlanner.HashAsync(recheck, token) != old.Sha256) throw new IOException("A server mod changed after preparation. The update will be rolled back.");
                    await server.RenameAsync("/mods/" + old.Name, remote + "/old/" + old.Name, token);
                }
                if (!swap.AlreadyCurrent) await server.RenameAsync(remote + "/new/" + asset.File.Name, "/mods/" + asset.File.Name, token);
            }
            CommitLocal(plan);
            Save(plan, "Publishing"); publishing = true;
            PublishedRelease result;
            try { result = await publish(plan.After, plan.Before.Id, token); }
            catch
            {
                PublishedRelease? actual;
                try { actual = await latest(CancellationToken.None); }
                catch { Save(plan, "Publication uncertain", "Server files are staged; the server stays offline until publication is checked."); throw new PublicationUncertainException(); }
                if (actual?.Release.DeploymentId == plan.Id) result = actual;
                else if (actual?.Id == plan.Before.Id) { publishing = false; throw; }
                else { Save(plan, "Publication uncertain", "Another release appeared. Recover or review the current server files before restarting."); throw new PublicationUncertainException(); }
            }
            Save(plan, "Published");
            string message = await FinishAsync(plan, server, progress);
            Save(plan, "Complete", message);
            return new DeploymentOutcome(result, message);
        }
        catch (PublicationUncertainException)
        { throw new IOException("The release response was lost. The server stays offline. Click Recover update to check whether publication succeeded; no second release will be created."); }
        catch (Exception error)
        {
            if (publishing) throw;
            try
            {
                if (changed) { await RestoreServerAsync(plan, server, progress); RestoreLocal(plan); }
                if (plan.WasRunning && plan.Server.Count > 0 && await server.StateAsync(CancellationToken.None) == "offline") await server.PowerAsync("start", CancellationToken.None);
                Save(plan, "Rolled back", error.Message);
            }
            catch { Save(plan, "Recovery needed", "An interrupted replacement needs recovery. Keep the server stopped."); throw new IOException("The update stopped before completion. Keep the server stopped and click Recover update to restore or finish it."); }
            throw;
        }
    }

    internal static async Task<DeploymentOutcome?> RecoverAsync(IManagedServer server,
        Func<CancellationToken, Task<PublishedRelease?>> latest, IProgress<string> progress, CancellationToken token)
    {
        DeploymentJournal journal = Pending() ?? throw new IOException("There is no unfinished deployment.");
        DeploymentPlan plan = journal.Plan;
        PublishedRelease? actual = await latest(token);
        if (actual?.Release.DeploymentId == plan.Id)
        {
            // The client commit precedes publication. It is never replayed over later local edits.
            string message = await FinishAsync(plan, server, progress); Save(plan, "Complete", message);
            return new DeploymentOutcome(actual, message);
        }
        if (actual?.Id != plan.Before.Id) throw new IOException("The release changed independently. Keep the server stopped and review this deployment before recovery.");
        if (await server.StateAsync(token) != "offline" && plan.Server.Count > 0) throw new IOException("Stop the server in the panel before recovering an interrupted deployment.");
        if (journal.Phase is not "Preparing") { await RestoreServerAsync(plan, server, progress); RestoreLocal(plan); }
        Save(plan, "Rolled back", "Recovered the previous server and client files. The server was left stopped.");
        return null;
    }

    private static async Task VerifyWorkspaceAsync(DeploymentPlan plan, CancellationToken token)
    {
        Release scanned = await ModWorkspace.ScanAsync(plan.Workspace, plan.After.Version, "", token);
        if (!Pack.Files(scanned).OrderBy(Pack.ProjectKey).SequenceEqual(Pack.Files(plan.Before.Release).OrderBy(Pack.ProjectKey)))
            throw new IOException("Your publishing folder changed after preparation. Preview again.");
        foreach (DeploymentAsset asset in plan.Assets)
        {
            if (!await ModWorkspace.MatchesAsync(asset.LocalPath, asset.File, token)) throw new IOException("A prepared download changed. Preview again.");
            if (asset.Old?.PublishedFile is { } old && !await ModWorkspace.MatchesAsync(Path.Combine(plan.Workspace, "mods", old.Name), old, token))
                throw new IOException("Your local mods changed after preparation. Preview again.");
        }
    }

    private static void CommitLocal(DeploymentPlan plan)
    {
        string backup = Path.Combine(plan.Folder, "client-old"); Directory.CreateDirectory(backup);
        foreach (DeploymentAsset asset in plan.Assets.Where(a => a.Client))
        {
            if (asset.Old is not null) File.Move(Path.Combine(plan.Workspace, "mods", asset.Old.Name), Path.Combine(backup, asset.Old.Name));
            File.Copy(asset.LocalPath, Path.Combine(plan.Workspace, "mods", asset.File.Name), overwrite: false);
            ModWorkspace.Register(plan.Workspace, asset.File);
        }
    }

    private static void RestoreLocal(DeploymentPlan plan)
    {
        foreach (DeploymentAsset asset in plan.Assets.Where(a => a.Client))
        {
            string active = Path.Combine(plan.Workspace, "mods", asset.File.Name);
            string old = asset.Old is null ? "" : Path.Combine(plan.Folder, "client-old", asset.Old.Name);
            if (File.Exists(active))
            {
                string hash = DeploymentPlanner.HashAsync(active, CancellationToken.None).GetAwaiter().GetResult();
                if (hash == asset.File.Sha256) File.Delete(active);
                else if (asset.Old?.PublishedFile?.Sha256 != hash || asset.Old.Name != asset.File.Name)
                    throw new IOException("An active client file changed; it will not be overwritten during recovery.");
            }
            if (File.Exists(old)) File.Move(old, Path.Combine(plan.Workspace, "mods", asset.Old!.Name), overwrite: false);
        }
        string saved = Path.Combine(plan.Folder, "catalog-before.json");
        if (File.Exists(saved)) AtomicFile.Write(Path.Combine(plan.Workspace, ModWorkspace.CatalogName), File.ReadAllBytes(saved));
    }

    private static async Task RestoreServerAsync(DeploymentPlan plan, IManagedServer server, IProgress<string> progress)
    {
        string remote = "/.bommenkop-updates/" + plan.Id;
        foreach (RemoteSwap swap in plan.Server.AsEnumerable().Reverse())
        {
            DeploymentAsset asset = plan.Assets[swap.Asset];
            List<ServerFile> active = await server.ListAsync("/mods", CancellationToken.None);
            if (!swap.AlreadyCurrent && active.Any(f => f.Name == asset.File.Name))
            {
                progress.Report("Recovering server mod · " + asset.Title);
                string check = Path.Combine(plan.Folder, "recover-" + Guid.NewGuid().ToString("N") + ".jar");
                long limit = Math.Max(asset.File.Size, swap.OldFiles.Where(f => f.Name == asset.File.Name).Select(f => f.Size).DefaultIfEmpty(0).Max());
                await server.DownloadAsync("/mods/" + asset.File.Name, check, limit, CancellationToken.None);
                string hash = await DeploymentPlanner.HashAsync(check, CancellationToken.None);
                if (hash == asset.File.Sha256)
                    await server.RenameAsync("/mods/" + asset.File.Name, remote + "/failed/" + asset.File.Name, CancellationToken.None);
                else if (!swap.OldFiles.Any(f => f.Name == asset.File.Name && f.Sha256 == hash))
                    throw new IOException("A server JAR changed independently. Recovery will not replace it.");
            }
            foreach (RemoteOld old in swap.OldFiles)
            {
                active = await server.ListAsync("/mods", CancellationToken.None);
                if (active.Any(f => f.Name == old.Name))
                {
                    string oldCheck = Path.Combine(plan.Folder, "old-check-" + Guid.NewGuid().ToString("N") + ".jar");
                    await server.DownloadAsync("/mods/" + old.Name, oldCheck, old.Size, CancellationToken.None);
                    if (await DeploymentPlanner.HashAsync(oldCheck, CancellationToken.None) != old.Sha256) throw new IOException("An old server mod changed independently; it will not be overwritten.");
                    continue;
                }
                List<ServerFile> saved = await server.ListAsync(remote + "/old", CancellationToken.None);
                if (!saved.Any(f => f.Name == old.Name)) await server.UploadAsync(old.LocalPath, remote + "/old", CancellationToken.None);
                await server.RenameAsync(remote + "/old/" + old.Name, "/mods/" + old.Name, CancellationToken.None);
            }
        }
    }

    private static async Task<string> FinishAsync(DeploymentPlan plan, IManagedServer server, IProgress<string> progress)
    {
        bool cleanup = true;
        foreach (RemoteSwap swap in plan.Server)
            foreach (RemoteOld old in swap.OldFiles)
                try { await server.DeleteAsync("/.bommenkop-updates/" + plan.Id + "/old", old.Name, CancellationToken.None); }
                catch (IOException) { cleanup = false; }
        if (plan.WasRunning && plan.Server.Count > 0)
        {
            progress.Report("Update published · restarting the server…");
            if (await server.StateAsync(CancellationToken.None) == "offline") await server.PowerAsync("start", CancellationToken.None);
        }
        return $"Release {plan.After.Version} deployed to the player launcher and server. Old JARs removed from active mods. "
            + (plan.WasRunning ? "Server restart requested." : "Server remains offline.")
            + (cleanup ? "" : " An old recovery copy remains outside mods because the host refused cleanup.");
    }

    private static async Task WaitOfflineAsync(IManagedServer server, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(90);
        while (await server.StateAsync(token) != "offline")
        {
            if (DateTime.UtcNow > deadline) throw new IOException("The server did not stop in time. Its active mod files were left unchanged.");
            await Task.Delay(1000, token);
        }
    }

    private static void Save(DeploymentPlan plan, string phase, string? message = null) =>
        AtomicFile.Write(JournalPath, JsonSerializer.SerializeToUtf8Bytes(new DeploymentJournal(plan, phase, message), Pack.Json));
    private sealed class PublicationUncertainException : IOException;
}
