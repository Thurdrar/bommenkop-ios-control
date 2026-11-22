import SwiftUI
import BommenkopCore

private enum LibraryMode: String, CaseIterable, Identifiable {
    case pack = "Published pack", discover = "Discover"
    var id: String { rawValue }
}

@MainActor
private final class CatalogueStore: ObservableObject {
    @Published var page: CataloguePage?
    @Published var loading = false
    @Published var error: String?
    private let api = RealmAPI()
    private var revision = UUID()

    func load(query: String, sort: CatalogueSort, offset: Int, debounce: Bool = false) async {
        let current = UUID()
        revision = current
        loading = true
        page = nil
        error = nil
        defer { if current == revision { loading = false } }
        do {
            if debounce { try await Task.sleep(nanoseconds: 450_000_000) }
            let result = try await api.catalogue(query: query, sort: sort, offset: offset)
            try Task.checkCancellation()
            guard revision == current else { return }
            page = result
        } catch is CancellationError { }
        catch { if !Task.isCancelled, revision == current { self.error = error.localizedDescription } }
    }
}

struct ModsView: View {
    @EnvironmentObject private var store: RealmStore
    @StateObject private var catalogue = CatalogueStore()
    @State private var mode: LibraryMode = .pack
    @State private var query = ""
    @State private var sort: CatalogueSort = .updated
    @State private var offset = 0
    @State private var retry = 0
    @State private var selected: PackMod?

    private var filteredMods: [PackMod] {
        (store.published?.release.mods ?? []).filter { query.isEmpty || $0.name.localizedCaseInsensitiveContains(query) }
            .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    var body: some View {
        ZStack {
            RealmBackground()
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    Picker("Mod library", selection: $mode) {
                        ForEach(LibraryMode.allCases) { Text($0.rawValue).tag($0) }
                    }.pickerStyle(.segmented)
                    if mode == .pack { publishedContent }
                    else { discoveryContent }
                }.padding(20).frame(maxWidth: 720)
            }.refreshable {
                if mode == .pack { await store.refreshPack() }
                else { await catalogue.load(query: query, sort: sort, offset: offset) }
            }
        }
        .navigationTitle("Mod library").navigationBarTitleDisplayMode(.inline)
        .searchable(text: $query, placement: .navigationBarDrawer(displayMode: .always), prompt: "Find a mod")
        .onChange(of: query) { _ in offset = 0 }
        .onChange(of: sort) { _ in offset = 0 }
        .onChange(of: mode) { _ in offset = 0 }
        .task(id: "\(mode.rawValue)|\(query)|\(sort.rawValue)|\(offset)|\(retry)") {
            if mode == .discover { await catalogue.load(query: query, sort: sort, offset: offset, debounce: true) }
        }
        .sheet(item: $selected) { mod in
            NavigationStack {
                ZStack {
                    RealmBackground()
                    ScrollView {
                        VStack(alignment: .leading, spacing: 18) {
                            Image(systemName: "shippingbox.fill").font(.largeTitle).foregroundStyle(Palette.cyan)
                            Text(mod.displayName).font(.title2.bold())
                            RealmCard {
                                SectionEyebrow(text: "Published file")
                                Text(mod.name).font(.subheadline.monospaced()).textSelection(.enabled).padding(.top, 7)
                                LabeledContent("Size", value: ByteCountFormatter.string(fromByteCount: mod.size, countStyle: .file)).padding(.top, 10)
                                LabeledContent("Source", value: mod.source == "modrinth" ? "Modrinth" : "CurseForge CDN")
                                Text("SHA-256").font(.caption.bold()).foregroundStyle(Palette.muted).padding(.top, 10)
                                Text(mod.sha256).font(.caption2.monospaced()).textSelection(.enabled)
                            }
                            if let page = mod.projectPage { Link("Open mod page", destination: page).buttonStyle(.bordered) }
                        }.padding(22)
                    }
                }.navigationTitle("Pack mod").navigationBarTitleDisplayMode(.inline)
                    .toolbar { ToolbarItem(placement: .navigationBarTrailing) { Button("Done") { selected = nil } } }
            }.tint(Palette.cyan).preferredColorScheme(.dark)
        }
    }

    @ViewBuilder private var publishedContent: some View {
        if let pack = store.published?.release {
            RealmCard {
                SectionEyebrow(text: "Live player release")
                HStack(alignment: .firstTextBaseline) {
                    Text(pack.version).font(.largeTitle.monospacedDigit().bold())
                    Spacer()
                    Text("\(pack.mods.count) mods").foregroundStyle(Palette.cyan).font(.headline)
                }.padding(.top, 6)
                Text("Minecraft \(pack.minecraft) · NeoForge \(pack.neoforge)").font(.caption).foregroundStyle(Palette.muted)
                if !pack.notes.isEmpty { Text(pack.notes).font(.subheadline).padding(.top, 8) }
            }
            if let error = store.packError { MessageCard(title: "Previous release shown", message: error) }
            ForEach(filteredMods) { mod in
                Button { selected = mod } label: {
                    HStack(spacing: 12) {
                        Image(systemName: "cube.transparent").font(.title2).foregroundStyle(Palette.cyan).frame(width: 36)
                        VStack(alignment: .leading, spacing: 5) {
                            Text(mod.displayName).font(.subheadline.weight(.semibold)).foregroundStyle(.white).lineLimit(2)
                            Text(ByteCountFormatter.string(fromByteCount: mod.size, countStyle: .file))
                                .font(.caption).foregroundStyle(Palette.muted)
                        }
                        Spacer(minLength: 0)
                        Image(systemName: "chevron.right").font(.caption).foregroundStyle(Palette.muted)
                    }.padding(15).frame(maxWidth: .infinity, alignment: .leading)
                        .background(Palette.surface, in: RoundedRectangle(cornerRadius: 15))
                }.buttonStyle(.plain)
            }
            if filteredMods.isEmpty { Text("No published mods match your search.").foregroundStyle(Palette.muted).padding(.vertical, 16) }
        } else if let error = store.packError {
            MessageCard(title: "Couldn’t load your pack", message: error)
            Button("Try again") { Task { await store.refreshPack() } }.buttonStyle(AccentButton())
        } else { ProgressView("Loading the published modpack…").frame(maxWidth: .infinity).padding(40) }
    }

    @ViewBuilder private var discoveryContent: some View {
        RealmCard {
            SectionEyebrow(text: "Discover your next addition")
            Text("Minecraft \(Realm.minecraft) · NeoForge").font(.headline).padding(.top, 6)
            Text("Browse new and updated Modrinth projects for your game version. Publisher checks the actual JAR requirements before deployment.")
                .font(.caption).foregroundStyle(Palette.muted).padding(.top, 5)
            Picker("Sort mods", selection: $sort) {
                ForEach(CatalogueSort.allCases) { Text($0.title).tag($0) }
            }.pickerStyle(.menu).padding(.top, 7)
        }
        if catalogue.loading { ProgressView("Checking Modrinth…").frame(maxWidth: .infinity).padding(30) }
        if let error = catalogue.error {
            MessageCard(title: "Catalogue unavailable", message: error)
            Button("Try again") { retry += 1 }.buttonStyle(AccentButton())
        }
        if let page = catalogue.page {
            Text("\(page.totalHits.formatted()) projects · page \(offset / 20 + 1)")
                .font(.caption).foregroundStyle(Palette.muted)
            ForEach(page.hits) { mod in
                Link(destination: mod.page) {
                    RealmCard {
                        HStack(alignment: .top, spacing: 12) {
                            AsyncImage(url: mod.icon) { image in image.resizable().scaledToFit() } placeholder: {
                                Image(systemName: "shippingbox").foregroundStyle(Palette.cyan).font(.title2)
                            }.frame(width: 44, height: 44).clipShape(RoundedRectangle(cornerRadius: 10))
                            VStack(alignment: .leading, spacing: 5) {
                                Text(mod.title).font(.headline).foregroundStyle(.white)
                                Text("by \(mod.author)").font(.caption).foregroundStyle(Palette.cyan)
                            }
                            Spacer(minLength: 0)
                            Image(systemName: "arrow.up.right").font(.caption).foregroundStyle(Palette.muted)
                        }
                        Text(mod.description).font(.subheadline).foregroundStyle(Palette.muted).lineLimit(3).padding(.top, 10)
                        Text("\(mod.downloads.formatted()) downloads · Open mod page")
                            .font(.caption2).foregroundStyle(Palette.muted).padding(.top, 9)
                    }
                }.buttonStyle(.plain)
            }
            if page.hits.isEmpty { Text("No matching mods found.").foregroundStyle(Palette.muted).padding(.vertical, 20) }
            HStack {
                Button { offset = max(0, offset - 20) } label: { Label("Previous", systemImage: "chevron.left") }
                    .disabled(offset == 0)
                Spacer()
                Button { offset += 20 } label: { Label("Next", systemImage: "chevron.right") }
                    .disabled(offset + 20 >= page.totalHits)
            }.buttonStyle(.bordered).padding(.vertical, 10)
        }
    }
}
