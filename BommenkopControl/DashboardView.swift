import SwiftUI
import BommenkopCore

struct DashboardView: View {
    @EnvironmentObject private var store: RealmStore
    @State private var pendingPower: PowerAction?

    private var stateLabel: String {
        if !store.connected { return "Connect your realm" }
        if store.statusError != nil { return "Connection unavailable" }
        return store.resources?.currentState.capitalized ?? "Checking server"
    }

    var body: some View {
        ZStack {
            RealmBackground()
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    HStack(spacing: 15) {
                        CrystalMark().frame(width: 64, height: 64)
                        VStack(alignment: .leading, spacing: 5) {
                            SectionEyebrow(text: "Your realm, anywhere")
                            Text("Bommenkop").font(.largeTitle.weight(.heavy)).minimumScaleFactor(0.75).lineLimit(1)
                            Text("OWNER CONTROL").font(.caption2.weight(.semibold)).tracking(3).foregroundStyle(Palette.muted)
                        }
                    }.padding(.vertical, 10)

                    RealmCard {
                        HStack {
                            SectionEyebrow(text: "Server status")
                            Spacer()
                            if store.refreshing { ProgressView().controlSize(.small) }
                        }
                        HStack(spacing: 10) {
                            Circle().fill(store.statusError == nil && store.resources?.running == true ? Palette.cyan : Palette.gold)
                                .frame(width: 9, height: 9)
                            Text(stateLabel).font(.title2.bold())
                        }.padding(.top, 8)
                        Text(Realm.address).font(.caption.monospaced()).foregroundStyle(Palette.muted).textSelection(.enabled)
                        if let time = store.lastReading {
                            Text("Last reading \(time, style: .relative) ago").font(.caption2).foregroundStyle(Palette.muted).padding(.top, 3)
                        }
                        if store.connected {
                            HStack(spacing: 10) {
                                ForEach(PowerAction.allCases) { action in
                                    Button { pendingPower = action } label: {
                                        Label(action.title, systemImage: action == .start ? "play.fill" : action == .restart ? "arrow.clockwise" : "stop.fill")
                                            .font(.caption.bold()).frame(maxWidth: .infinity, minHeight: 44)
                                    }.buttonStyle(.bordered)
                                        .tint(action == .stop ? .red : Palette.cyan)
                                        .disabled(store.changingPower || store.statusError != nil || store.resources == nil
                                                  || (action == .start && store.resources?.currentState != "offline")
                                                  || (action != .start && store.resources?.currentState == "offline"))
                                }
                            }.padding(.top, 12)
                        } else {
                            Text("Sign in to your hosting panel for full control, or connect a Client API key for native status and console.")
                                .font(.subheadline).foregroundStyle(Palette.muted).padding(.top, 8)
                            Button("Open hosting panel") { store.openPanel() }.buttonStyle(AccentButton()).padding(.top, 10)
                            Button("Connect native controls") { store.tab = .settings }.font(.subheadline).padding(.top, 8)
                        }
                    }

                    if let error = store.statusError {
                        MessageCard(title: "Couldn’t refresh status", message: error, symbol: "wifi.exclamationmark")
                    }
                    if let resources = store.resources, store.statusError == nil {
                        LazyVGrid(columns: [GridItem(.flexible()), GridItem(.flexible())], spacing: 12) {
                            metric("CPU", value: String(format: "%.1f%%", resources.resources.cpuAbsolute), symbol: "cpu")
                            metric("Memory", value: bytes(resources.resources.memoryBytes), symbol: "memorychip")
                            metric("Disk used", value: bytes(resources.resources.diskBytes), symbol: "internaldrive")
                            metric("Uptime", value: uptime(resources.resources.uptime), symbol: "clock")
                        }
                    }

                    SectionEyebrow(text: "Realm tools").padding(.top, 4)
                    LazyVGrid(columns: [GridItem(.flexible()), GridItem(.flexible())], spacing: 12) {
                        tool("Live console", detail: "Logs & commands", symbol: "terminal") { store.tab = .console }
                        tool("Server files", detail: "Mods & configuration", symbol: "folder") { store.openPanel("files") }
                        tool("Backups", detail: "Recovery & snapshots", symbol: "externaldrive") { store.openPanel("backups") }
                        tool("Mod library", detail: "Pack & discovery", symbol: "shippingbox") { store.tab = .mods }
                    }

                    RealmCard {
                        SectionEyebrow(text: "Published modpack")
                        if let pack = store.published?.release {
                            Text("Release \(pack.version)").font(.title3.bold()).padding(.top, 6)
                            Text("\(pack.mods.count) mods · Minecraft \(pack.minecraft)").font(.subheadline).foregroundStyle(Palette.muted)
                            Text("NeoForge \(pack.neoforge)").font(.caption.monospaced()).foregroundStyle(Palette.muted)
                            if !pack.notes.isEmpty { Text(pack.notes).font(.subheadline).padding(.top, 8) }
                        } else {
                            Text(store.packError ?? "Loading your published pack…").font(.subheadline).foregroundStyle(Palette.muted).padding(.top, 8)
                        }
                    }
                    Text("BOMMENKOP · CONTROL YOUR WORLD").font(.caption2.weight(.medium)).tracking(2)
                        .foregroundStyle(Palette.muted).frame(maxWidth: .infinity).padding(.vertical, 12)
                }.padding(20).frame(maxWidth: 720)
            }.refreshable { await store.refreshStatus(); await store.refreshPack() }
        }
        .toolbar(.hidden, for: .navigationBar)
        .confirmationDialog(pendingPower.map { "\($0.title) Bommenkop?" } ?? "Server power",
                            isPresented: Binding(get: { pendingPower != nil }, set: { if !$0 { pendingPower = nil } }),
                            titleVisibility: .visible) {
            if let action = pendingPower {
                Button(action.title, role: action == .stop ? .destructive : nil) {
                    pendingPower = nil
                    Task { await store.power(action) }
                }
            }
            Button("Cancel", role: .cancel) { pendingPower = nil }
        } message: { Text("Stopping or restarting disconnects players. Nothing happens until you confirm.") }
    }

    private func metric(_ label: String, value: String, symbol: String) -> some View {
        RealmCard {
            Label(label, systemImage: symbol).font(.caption).foregroundStyle(Palette.muted)
            Text(value).font(.title3.monospacedDigit().bold()).padding(.top, 5)
        }
    }

    private func tool(_ title: String, detail: String, symbol: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            RealmCard {
                Image(systemName: symbol).font(.title2).foregroundStyle(Palette.cyan)
                Text(title).font(.subheadline.bold()).foregroundStyle(.white).padding(.top, 7)
                Text(detail).font(.caption).foregroundStyle(Palette.muted)
            }
        }.buttonStyle(.plain)
    }

    private func bytes(_ number: Int64) -> String { ByteCountFormatter.string(fromByteCount: number, countStyle: .binary) }
    private func uptime(_ milliseconds: Int64?) -> String {
        guard let milliseconds else { return "—" }
        let minutes = max(0, milliseconds / 60_000)
        return minutes >= 60 ? "\(minutes / 60)h \(minutes % 60)m" : "\(minutes)m"
    }
}
