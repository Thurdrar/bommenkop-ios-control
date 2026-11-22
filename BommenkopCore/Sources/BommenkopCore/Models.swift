import Foundation

public struct PublishedPack: Decodable {
    public let id: Int64
    public let release: PackRelease

    public func validate() throws {
        guard id > 0 else { throw ControlError.invalidRelease }
        try release.validate()
    }
}

public struct PackRelease: Decodable {
    public let schema: Int
    public let version, minecraft, neoforge, server, notes: String
    public let mods: [PackMod]

    public func validate() throws {
        guard [1, 2].contains(schema), minecraft == Realm.minecraft, server == Realm.address,
              neoforge.range(of: #"^21\.1\.[0-9]{1,5}$"#, options: .regularExpression) != nil,
              version.range(of: #"^[a-zA-Z0-9][a-zA-Z0-9._+-]{0,57}$"#, options: .regularExpression) != nil,
              notes.count <= 4_000, !mods.isEmpty, mods.count <= 500 else { throw ControlError.invalidRelease }
        var names = Set<String>()
        var projects = Set<String>()
        for mod in mods {
            guard mod.isValid, names.insert(mod.name.lowercased()).inserted,
                  projects.insert(mod.projectKey).inserted,
                  schema != 1 || mod.source == "curseforge" else { throw ControlError.invalidRelease }
        }
    }
}

public struct PackMod: Decodable, Identifiable {
    public let name, sha256, url: String
    public let size: Int64
    public let projectId, fileId: Int
    public let provider, sourceProject, sourceVersion: String?
    public var id: String { name }
    public var source: String { provider ?? "curseforge" }
    public var projectKey: String { projectId > 0 ? "cf:\(projectId)" : "mr:\(sourceProject ?? "")" }
    public var displayName: String { String(name.dropLast(4)) }
    public var projectPage: URL? {
        source == "modrinth" ? sourceProject.flatMap { URL(string: "https://modrinth.com/mod/\($0)") } : nil
    }

    public var isValid: Bool {
        guard name.range(of: #"^[\p{L}\p{N}_][\p{L}\p{N} .!()_+@-]{0,174}\.jar$"#, options: .regularExpression) != nil,
              sha256.range(of: #"^[0-9a-f]{64}$"#, options: .regularExpression) != nil,
              size > 0, size <= 512 * 1024 * 1024,
              let link = URL(string: url), link.scheme == "https", link.user == nil, link.password == nil,
              link.port == nil || link.port == 443, link.query == nil, link.fragment == nil else { return false }
        let path = link.path.removingPercentEncoding ?? link.path
        if source == "curseforge" {
            guard projectId > 0, fileId > 0,
                  ["edge.forgecdn.net", "mediafilez.forgecdn.net", "media.forgecdn.net"].contains(link.host ?? "") else { return false }
            return path == "/files/\(fileId / 1000)/\(String(format: "%03d", fileId % 1000))/\(name)"
                || path == "/files/\(fileId / 1000)/\(fileId % 1000)/\(name)"
        }
        guard source == "modrinth", projectId >= 0, fileId == 0, link.host == "cdn.modrinth.com",
              let project = sourceProject, let version = sourceVersion,
              project.range(of: #"^[a-zA-Z0-9]{8}$"#, options: .regularExpression) != nil,
              version.range(of: #"^[a-zA-Z0-9]{8}$"#, options: .regularExpression) != nil else { return false }
        return path == "/data/\(project)/versions/\(version)/\(name)"
    }
}

public struct ServerResources: Decodable {
    public let currentState: String
    public let isSuspended: Bool
    public let resources: ResourceValues
    enum CodingKeys: String, CodingKey {
        case currentState = "current_state", isSuspended = "is_suspended", resources
    }
    public var running: Bool { currentState == "running" }
}

public struct ResourceValues: Decodable {
    public let memoryBytes, diskBytes: Int64
    public let cpuAbsolute: Double
    public let uptime: Int64?
    enum CodingKeys: String, CodingKey {
        case memoryBytes = "memory_bytes", diskBytes = "disk_bytes", cpuAbsolute = "cpu_absolute", uptime
    }
}

public struct SocketCredentials: Decodable {
    public let token: String
    public let socket: URL
    public func validate() throws {
        guard !token.isEmpty, Realm.isConsoleSocket(socket) else { throw ControlError.unsafeAddress }
    }
}

public struct AttributeEnvelope<T: Decodable>: Decodable { public let attributes: T }
public struct DataEnvelope<T: Decodable>: Decodable { public let data: T }

public enum CatalogueSort: String, CaseIterable, Identifiable {
    case updated, newest, downloads, relevance
    public var id: String { rawValue }
    public var title: String {
        switch self {
        case .updated: return "Recently updated"
        case .newest: return "Newest mods"
        case .downloads: return "Most downloaded"
        case .relevance: return "Best match"
        }
    }
}

public struct CataloguePage: Decodable {
    public let hits: [CatalogueMod]
    public let offset, limit, totalHits: Int
    enum CodingKeys: String, CodingKey { case hits, offset, limit, totalHits = "total_hits" }
}

public struct CatalogueMod: Decodable, Identifiable {
    public let projectId, slug, title, description, author, projectType: String
    public let downloads: Int64
    public let versions, categories: [String]
    public let dateCreated, dateModified: String
    public let iconUrl: String?
    public var id: String { projectId }
    public var page: URL { URL(string: "https://modrinth.com/mod/\(projectId)")! }
    public var icon: URL? {
        guard let raw = iconUrl, let url = URL(string: raw), Realm.isModrinthIcon(url) else { return nil }
        return url
    }
    public var matchesTarget: Bool {
        projectType == "mod" && versions.contains(Realm.minecraft) && categories.contains("neoforge")
            && projectId.range(of: #"^[a-zA-Z0-9]{8}$"#, options: .regularExpression) != nil
    }
    enum CodingKeys: String, CodingKey {
        case projectId = "project_id", slug, title, description, author, downloads
        case projectType = "project_type", versions, categories
        case dateCreated = "date_created", dateModified = "date_modified", iconUrl = "icon_url"
    }
}
