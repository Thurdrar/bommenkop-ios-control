import SwiftUI
import BommenkopCore

enum AppTab: Hashable { case overview, mods, console, hosting, settings }

@MainActor
final class RealmStore: ObservableObject {
    @Published var tab: AppTab = .overview
    @Published private(set) var resources: ServerResources?
    @Published private(set) var published: PublishedPack?
    @Published private(set) var lastReading: Date?
    @Published private(set) var statusError: String?
    @Published private(set) var packError: String?
    @Published private(set) var connected = false
    @Published private(set) var refreshing = false
    @Published private(set) var changingPower = false
    @Published var notice: String?
    @Published var connectionRevision = 0
    let api = RealmAPI()
    let hosting = HostingSession()
    private var key: String?

    init() {
        do {
            key = try KeychainStore.read()
            connected = key != nil
        } catch { notice = error.localizedDescription }
    }

    func currentKey() throws -> String {
        guard let key else { throw ControlError.missingKey }
        return key
    }

    func connect(_ candidate: String) async throws {
        let value = try RealmAPI.validateKey(candidate)
        let result = try await api.resources(key: value)
        try Task.checkCancellation()
        try KeychainStore.save(value)
        key = value
        connected = true
        resources = result
        lastReading = Date()
        statusError = nil
        connectionRevision += 1
    }

    func disconnect() throws {
        try KeychainStore.delete()
        key = nil
        connected = false
        resources = nil
        lastReading = nil
        statusError = nil
        connectionRevision += 1
    }

    func refreshStatus() async {
        guard let key, !refreshing else { return }
        refreshing = true
        defer { refreshing = false }
        let revision = connectionRevision
        do {
            let reading = try await api.resources(key: key)
            try Task.checkCancellation()
            guard revision == connectionRevision else { return }
            resources = reading
            lastReading = Date()
            statusError = nil
        } catch is CancellationError { }
        catch {
            guard !Task.isCancelled, revision == connectionRevision else { return }
            statusError = error.localizedDescription
        }
    }

    func refreshPack() async {
        do {
            let pack = try await api.publishedPack()
            try Task.checkCancellation()
            published = pack
            packError = nil
        } catch is CancellationError { }
        catch { if !Task.isCancelled { packError = error.localizedDescription } }
    }

    func power(_ action: PowerAction) async {
        guard !changingPower else { return }
        changingPower = true
        defer { changingPower = false }
        do {
            try await api.power(action, key: currentKey())
            notice = "\(action.title) requested. The hosting server is processing it."
            await refreshStatus()
        } catch { notice = error.localizedDescription }
    }

    func openPanel(_ section: String = "") {
        hosting.open(Realm.panelURL(section: section))
        tab = .hosting
    }
}
