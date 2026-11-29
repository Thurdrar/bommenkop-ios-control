import SwiftUI
import BommenkopCore

@MainActor
final class CloudSession: ObservableObject {
    @Published var scan: CloudScan?
    @Published var job: CloudJob?
    @Published var plan: CloudPlan?
    @Published var error: String?
    @Published var message: String?
    @Published var busy = false
    @Published var ready = false
    @Published var recoveryNeeded = false
    private let api = CloudAPI()

    func load(key: String) async {
        guard !busy else { return }
        busy = true; error = nil
        defer { busy = false }
        do {
            let health = try await api.health(key: key)
            ready = health.ready; scan = health.lastScan; recoveryNeeded = health.recoveryNeeded
            job = health.activeJob
            if let job, !job.finished { try await watch(job.id, key: key) }
            else if let job, job.state == "complete" { apply(job.result) }
        } catch is CancellationError { }
        catch { self.error = error.localizedDescription }
    }
    func run(_ action: String, key: String, selections: [String] = []) async {
        guard !busy else { return }
        busy = true; error = nil; message = nil
        if action == "scan" || action == "prepare" { plan = nil }
        defer { busy = false }
        do {
            let id = try await api.start(action, key: key, selections: selections, plan: plan)
            try await watch(id, key: key)
            if action == "deploy" || action == "recover" { plan = nil }
            let health = try await api.health(key: key)
            recoveryNeeded = health.recoveryNeeded
            if action == "scan" { scan = health.lastScan ?? scan }
        } catch is CancellationError { }
        catch { self.error = error.localizedDescription }
    }
    private func watch(_ id: String, key: String) async throws {
        while !Task.isCancelled {
            let current = try await api.job(id, key: key); job = current
            if current.state == "failed" { throw CloudFailure.service(current.error ?? "The update stopped. Review recovery before retrying.") }
            if current.state == "complete" { apply(current.result); return }
            try await Task.sleep(nanoseconds: 2_000_000_000)
        }
        throw CancellationError()
    }
    private func apply(_ result: CloudResult?) {
        if let value = result?.scan() { scan = value }
        if let value = result?.plan() { plan = value }
        if let value = result?.message { message = value }
    }
    static func date(_ value: String) -> Date? {
        let formatter = ISO8601DateFormatter(); formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = formatter.date(from: value) { return date }
        formatter.formatOptions = [.withInternetDateTime]; return formatter.date(from: value)
    }
}

struct UpdatesView: View {
    @EnvironmentObject private var store: RealmStore
    @Environment(\.scenePhase) private var phase
    @StateObject private var cloud = CloudSession()
    @State private var selected = Set<String>()
    @State private var filter = ""
    @State private var onlyUpdates = true
    @State private var confirming = false

    private var available: [CloudMod] { cloud.scan?.mods.filter(\.available) ?? [] }
    private var rows: [CloudMod] {
        (cloud.scan?.mods ?? []).filter { (!onlyUpdates || $0.state != "Current")
            && (filter.isEmpty || $0.name.localizedCaseInsensitiveContains(filter)) }
    }
    var body: some View {
        ZStack {
            RealmBackground()
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    RealmCard {
                        HStack(alignment: .top) {
                            VStack(alignment: .leading, spacing: 6) {
                                SectionEyebrow(text: "Bommenkop cloud forge")
                                Text("Your realm. Always current.").font(.title2.bold())
                                Text("Review mods, update the server, and publish to every player launcher from your iPhone.")
                                    .font(.subheadline).foregroundStyle(Palette.muted)
                            }
                            Spacer(minLength: 8)
                            Image(systemName: "arrow.triangle.2.circlepath.circle.fill").font(.system(size: 46)).foregroundStyle(Palette.cyan)
                        }
                        HStack {
                            Label("\(Realm.minecraft) · NeoForge", systemImage: "cube")
                            Spacer()
                            Label("Cloud", systemImage: "cloud.fill").foregroundStyle(Palette.cyan)
                        }.font(.caption).padding(.top, 12)
                    }
                    if !store.cloudConnected {
                        MessageCard(title: "Waiting for secure setup", message: "Your private owner connection enables cloud updates. It is saved in this iPhone’s Keychain during setup.")
                    } else {
                        updateControls
                        if let error = cloud.error {
                            MessageCard(title: "Action needs attention", message: error)
                            Button("Refresh cloud status") { Task { if let key = try? store.currentPublishingKey() { await cloud.load(key: key) } } }
                                .buttonStyle(.bordered)
                        }
                        if let message = cloud.message { MessageCard(title: "Update complete", message: message) }
                        if cloud.recoveryNeeded {
                            RealmCard {
                                Label("An update needs recovery", systemImage: "arrow.uturn.backward.circle").font(.headline).foregroundStyle(Palette.gold)
                                Text("The previous deployment did not finish. Recover it before installing another update.").font(.subheadline).foregroundStyle(Palette.muted)
                                Button("Recover previous update") { run("recover") }.buttonStyle(.bordered).disabled(cloud.busy)
                            }
                        }
                        if let plan = cloud.plan { review(plan) }
                        if let scan = cloud.scan {
                            Text("PLAYER RELEASE \(scan.releaseVersion) · \(scan.mods.count) MODS").font(.caption.bold()).foregroundStyle(Palette.muted)
                            ForEach(scan.notices, id: \.self) { Text($0).font(.caption).foregroundStyle(Palette.gold) }
                            Toggle("Hide mods already current", isOn: $onlyUpdates).font(.subheadline).tint(Palette.cyan)
                            ForEach(rows) { row($0) }
                            if rows.isEmpty { Text("No mods match this view.").foregroundStyle(Palette.muted).padding(.vertical, 16) }
                        }
                    }
                    RealmCard {
                        SectionEyebrow(text: "More control")
                        NavigationLink { ModsView() } label: { Label("Browse mod library", systemImage: "shippingbox") }
                            .font(.headline).padding(.vertical, 6)
                        Button { store.openPanel("files") } label: { Label("Server files & resource packs", systemImage: "folder") }
                            .padding(.vertical, 6)
                        Text("Custom server mods and files are managed in the hosting panel. Compatible public mod releases use the cloud forge above.")
                            .font(.caption).foregroundStyle(Palette.muted)
                    }
                }.padding(20).frame(maxWidth: 760)
            }.refreshable { if let key = try? store.currentPublishingKey() { await cloud.load(key: key) } }
        }
        .navigationTitle("Updates").navigationBarTitleDisplayMode(.inline)
        .searchable(text: $filter, prompt: "Find a mod update")
        .task(id: "\(phase == .active)-\(store.connectionRevision)") {
            guard phase == .active, let key = try? store.currentPublishingKey() else { return }
            await cloud.load(key: key)
            let checked = cloud.scan.flatMap { CloudSession.date($0.checkedAt) } ?? .distantPast
            if cloud.ready, !cloud.recoveryNeeded, cloud.error == nil, checked < Date().addingTimeInterval(-1800), cloud.plan == nil {
                await cloud.run("scan", key: key)
            }
        }
        .onChange(of: cloud.scan?.checkedAt) { _ in selected = [] }
        .confirmationDialog("Deploy this update?", isPresented: $confirming, titleVisibility: .visible) {
            Button("Update server & publish to players") { run("deploy") }
            Button("Cancel", role: .cancel) { }
        } message: {
            Text(cloud.plan?.wasRunning == true
                ? "The server will stop for installation, then restart. Players receive the new pack through their launcher."
                : "The selected mods will be installed and published to player launchers. The server will stay offline.")
        }
    }
    private var updateControls: some View {
        RealmCard {
            HStack {
                Text("\(available.count)").font(.system(size: 40, weight: .bold, design: .rounded)).foregroundStyle(Palette.cyan)
                VStack(alignment: .leading, spacing: 3) {
                    Text("compatible updates").font(.headline)
                    Text("JAR requirements and dependencies checked").font(.caption).foregroundStyle(Palette.muted)
                }
                Spacer()
            }
            if cloud.busy {
                HStack(spacing: 12) { ProgressView(); Text(cloud.job?.phase ?? "Contacting the cloud forge…").font(.subheadline) }.padding(.top, 12)
                Text("The job continues in the cloud if you close the app.").font(.caption).foregroundStyle(Palette.muted)
            } else {
                Button { run("scan") } label: { Label("Scan for updates", systemImage: "arrow.clockwise") }
                    .buttonStyle(AccentButton()).disabled(!cloud.ready || cloud.recoveryNeeded).padding(.top, 10)
                if !available.isEmpty {
                    HStack {
                        Button(selected.isEmpty ? "Select compatible updates" : "Clear selection") {
                            selected = selected.isEmpty ? Set(available.prefix(20).map(\.id)) : []
                        }
                        Spacer()
                        Text("\(selected.count) selected").foregroundStyle(Palette.muted)
                    }.font(.caption).padding(.top, 8)
                    Button("Review \(selected.count) updates") { run("prepare", selections: Array(selected).sorted()) }
                        .buttonStyle(.bordered).disabled(selected.isEmpty || cloud.recoveryNeeded)
                }
            }
        }
    }
    private func row(_ mod: CloudMod) -> some View {
        RealmCard {
            HStack(spacing: 12) {
                AsyncImage(url: mod.icon) { image in image.resizable().scaledToFit() } placeholder: {
                    Image(systemName: "cube.transparent").foregroundStyle(Palette.cyan).font(.title2)
                }.frame(width: 40, height: 40).clipShape(RoundedRectangle(cornerRadius: 8))
                VStack(alignment: .leading, spacing: 4) {
                    Text(mod.name).font(.headline)
                    Text(mod.available ? "\(mod.installed) → \(mod.latest)" : mod.installed).font(.caption.monospaced()).foregroundStyle(Palette.muted)
                }
                Spacer(minLength: 4)
                if mod.available {
                    Button {
                        if selected.contains(mod.id) { selected.remove(mod.id) }
                        else if selected.count < 20 { selected.insert(mod.id) }
                    } label: {
                        Image(systemName: selected.contains(mod.id) ? "checkmark.circle.fill" : "circle")
                            .font(.title2).frame(width: 44, height: 44)
                    }.disabled(cloud.busy).accessibilityLabel("Select \(mod.name)")
                }
            }
            Text(mod.state).font(.caption.bold()).foregroundStyle(mod.available ? Palette.cyan : Palette.gold).padding(.top, 6)
            DisclosureGroup("Compatibility details") { Text(mod.detail).font(.caption).foregroundStyle(Palette.muted).padding(.top, 5) }.font(.caption)
        }
    }
    private func review(_ plan: CloudPlan) -> some View {
        RealmCard {
            SectionEyebrow(text: "Ready for your review")
            Text("Release \(plan.releaseVersion)").font(.title2.bold()).padding(.top, 5)
            Text("\(plan.serverChanges) server changes · \(plan.changes.count) verified files").font(.subheadline).foregroundStyle(Palette.cyan)
            ForEach(plan.changes) { change in
                VStack(alignment: .leading, spacing: 4) {
                    Text(change.name).font(.headline)
                    Text(change.after).font(.caption.monospaced()).foregroundStyle(Palette.muted)
                    Text([change.client ? "Players" : nil, change.server ? "Server" : nil].compactMap { $0 }.joined(separator: " + "))
                        .font(.caption2.bold()).foregroundStyle(Palette.cyan)
                }.padding(.vertical, 6)
            }
            Text(plan.wasRunning ? "Server stops briefly and restarts after publication." : "Server stays offline.")
                .font(.caption).foregroundStyle(Palette.gold)
            Button("Deploy reviewed update") { confirming = true }.buttonStyle(AccentButton())
                .disabled(cloud.busy || (CloudSession.date(plan.expiresAt) ?? .distantPast) < Date()).padding(.top, 10)
            Button("Discard review") { cloud.plan = nil }.font(.caption).disabled(cloud.busy)
        }
    }
    private func run(_ action: String, selections: [String] = []) {
        Task { if let key = try? store.currentPublishingKey() { await cloud.run(action, key: key, selections: selections) } }
    }
}
