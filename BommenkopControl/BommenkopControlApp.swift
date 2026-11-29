import SwiftUI

@main
struct BommenkopControlApp: App {
    @StateObject private var store = RealmStore()

    var body: some Scene {
        WindowGroup {
            RootView().environmentObject(store).preferredColorScheme(.dark).tint(Palette.cyan)
        }
    }
}

struct RootView: View {
    @EnvironmentObject private var store: RealmStore
    @Environment(\.scenePhase) private var phase

    var body: some View {
        TabView(selection: $store.tab) {
            NavigationStack { DashboardView() }
                .tabItem { Label("Realm", systemImage: "hexagon.fill") }.tag(AppTab.overview)
            NavigationStack { UpdatesView() }
                .tabItem { Label("Updates", systemImage: "arrow.triangle.2.circlepath") }.tag(AppTab.mods)
            NavigationStack { ConsoleView() }
                .tabItem { Label("Console", systemImage: "terminal") }.tag(AppTab.console)
            NavigationStack { HostingView(session: store.hosting) }
                .tabItem { Label("Panel", systemImage: "server.rack") }.tag(AppTab.hosting)
            NavigationStack { SettingsView() }
                .tabItem { Label("Settings", systemImage: "slider.horizontal.3") }.tag(AppTab.settings)
        }
        .toolbarBackground(Palette.surface, for: .tabBar)
        .toolbarBackground(.visible, for: .tabBar)
        .task { await store.importPendingConnection(); await store.refreshPack() }
        .onChange(of: phase) { value in
            if value == .active { Task { await store.importPendingConnection() } }
        }
        .task(id: "\(phase == .active)-\(store.connectionRevision)") {
            guard phase == .active else { return }
            while !Task.isCancelled {
                await store.refreshStatus()
                do { try await Task.sleep(nanoseconds: 15_000_000_000) }
                catch { return }
            }
        }
        .alert("Bommenkop", isPresented: Binding(get: { store.notice != nil }, set: { if !$0 { store.notice = nil } })) {
            Button("OK") { store.notice = nil }
        } message: { Text(store.notice ?? "") }
    }
}
