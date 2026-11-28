import DataSynxAgentAPI
import Foundation

/// What deleting the account will do, shown before asking for the password (F-3.9).
public struct DeletionPreview: Equatable, Sendable {
    public let devices: Int
    public let shares: Int
    public let links: Int
    public let twoStep: Bool
    public let deletesOn: Date
}

public struct DeviceRow: Identifiable, Equatable, Sendable {
    public let id: Data
    public let name: String
    public let current: Bool
    public let seen: String
}

/// Settings (F-8.18, as F-8.4): General, Account, Devices, Sync and Network. Each change is applied as it's made: the
/// whole set goes to the agent (`SetPreferences`), and what the agent applied is shown.
@MainActor
@Observable
public final class SettingsModel: AgentCalling, FolderTreeOwner {
    public enum Tab: String, CaseIterable, Sendable { case general, account, devices, sync, network }
    public enum Proxy: String, CaseIterable, Sendable { case system, none, manual }

    public var busy = false
    public var error = ""
    public var done = ""
    public var tab: Tab = .general

    public private(set) var startAtLogin = false
    public private(set) var pauseOnBattery = false
    public private(set) var pauseOnMetered = false
    public private(set) var shareDiagnostics = false
    public private(set) var batterySupported = false
    public private(set) var meteredSupported = false
    /// MB/s; nil: no limit.
    public private(set) var uploadLimit: Double?
    public private(set) var downloadLimit: Double?
    public private(set) var proxy: Proxy = .system
    public var proxyURL = ""
    public var ignorePatterns = ""

    public private(set) var folder = ""
    public private(set) var server = ""
    public private(set) var accountEmail = ""
    public private(set) var devices: [DeviceRow] = []
    public private(set) var remoteFolders: [RemoteFolderNode] = []

    private var loaded = Datasynx_Agent_V1_Preferences()
    private let client: AgentClient
    private let appPath: String?
    private let now: @Sendable () -> Date
    /// Called after signing out from here (the app goes back to onboarding).
    var onSignedOut: (@MainActor () -> Void)?
    /// Called once the account is set to be deleted (this Mac is signed out), with when it will be.
    var onAccountDeleted: (@MainActor (Date) -> Void)?

    /// Deleting the account (F-3.9): what it will do, then the password (and code) to confirm.
    public private(set) var deletionPreview: DeletionPreview?
    public var deletionPassword = ""
    public var deletionCode = ""

    public init(client: AgentClient, appPath: String?, now: @escaping @Sendable () -> Date = Date.init) {
        self.client = client
        self.appPath = appPath
        self.now = now
    }

    public func load() async {
        await run {
            show(try await client.getPreferences(Datasynx_Agent_V1_GetPreferencesRequest()))
            let setup = try await client.getSetup(Datasynx_Agent_V1_GetSetupRequest())
            folder = setup.folder
            server = setup.server
            accountEmail = setup.accountEmail
            try await loadDevices()
        }
        await run {
            remoteFolders = try await listFolders(parent: Data()).map { RemoteFolderNode($0, client: client, owner: self) }
            for node in remoteFolders { await node.loadChildren() }
        }
    }

    /// Sets this app as the one started at login (`--background`), keeping everything else.
    public func registerApp() async {
        guard let appPath, !appPath.isEmpty else { return }
        await run {
            let current = try await client.getPreferences(Datasynx_Agent_V1_GetPreferencesRequest())
            guard current.appPath != appPath else { return }
            var request = current
            request.appPath = appPath
            show(try await client.setPreferences(request))
        }
    }

    func listFolders(parent: Data) async throws -> [Datasynx_Agent_V1_RemoteFolder] {
        var request = Datasynx_Agent_V1_ListRemoteFoldersRequest()
        request.parentID = parent
        return try await client.listRemoteFolders(request).folders
    }

    private func show(_ p: Datasynx_Agent_V1_Preferences) {
        loaded = p
        startAtLogin = p.startAtLogin
        pauseOnBattery = p.pauseOnBattery
        pauseOnMetered = p.pauseOnMetered
        shareDiagnostics = p.shareDiagnostics
        batterySupported = p.batterySupported
        meteredSupported = p.meteredSupported
        uploadLimit = p.uploadLimitBytesPerSecond == 0 ? nil : Double(p.uploadLimitBytesPerSecond) / 1e6
        downloadLimit = p.downloadLimitBytesPerSecond == 0 ? nil : Double(p.downloadLimitBytesPerSecond) / 1e6
        switch p.proxyMode {
        case .none: proxy = .none
        case .manual: proxy = .manual
        default: proxy = .system
        }
        proxyURL = p.proxyURL
        ignorePatterns = p.ignorePatterns.joined(separator: "\n")
    }

    private func loadDevices() async throws {
        let at = now()
        devices = try await client.listAccountDevices(Datasynx_Agent_V1_ListAccountDevicesRequest()).devices.map { d in
            DeviceRow(id: d.deviceID, name: d.name, current: d.current,
                      seen: d.current ? "This Mac" : d.lastSeenUnixSeconds == 0 ? "Never seen" : "Last seen " + Format.ago(unixSeconds: d.lastSeenUnixSeconds, now: at))
        }
    }

    // MARK: Changes, applied at once

    public func setStartAtLogin(_ on: Bool) async { await apply { $0.startAtLogin = on } }
    public func setPauseOnBattery(_ on: Bool) async { await apply { $0.pauseOnBattery = on } }
    public func setPauseOnMetered(_ on: Bool) async { await apply { $0.pauseOnMetered = on } }
    public func setShareDiagnostics(_ on: Bool) async { await apply { $0.shareDiagnostics = on } }

    /// MB/s, or nil for no limit.
    public func setUploadLimit(_ mbps: Double?) async {
        guard let bytes = Self.bytes(mbps) else { error = "A limit is a number of MB/s above 0."; return }
        await apply { $0.uploadLimitBytesPerSecond = bytes }
    }

    public func setDownloadLimit(_ mbps: Double?) async {
        guard let bytes = Self.bytes(mbps) else { error = "A limit is a number of MB/s above 0."; return }
        await apply { $0.downloadLimitBytesPerSecond = bytes }
    }

    static func bytes(_ mbps: Double?) -> UInt64? {
        guard let mbps else { return 0 }
        guard mbps.isFinite, mbps > 0, mbps < 1e9 else { return nil }
        return UInt64((mbps * 1e6).rounded())
    }

    public func setProxy(_ mode: Proxy) async {
        if mode == .manual, proxyURL.trimmingCharacters(in: .whitespaces).isEmpty {
            proxy = .manual // shown, applied once an address is entered
            return
        }
        await apply { p in
            p.proxyMode = mode == .manual ? .manual : mode == .none ? .none : .system
            p.proxyURL = mode == .manual ? self.proxyURL.trimmingCharacters(in: .whitespaces) : ""
        }
    }

    /// The proxy address field was committed.
    public func commitProxyURL() async {
        guard proxy == .manual, !proxyURL.trimmingCharacters(in: .whitespaces).isEmpty else { return }
        await setProxy(.manual)
    }

    /// The ignore-patterns field was committed.
    public func commitIgnorePatterns() async {
        await apply { p in
            p.ignorePatterns = self.ignorePatterns.split(separator: "\n").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        }
    }

    private func apply(_ change: (inout Datasynx_Agent_V1_Preferences) -> Void) async {
        var request = loaded
        request.appPath = appPath ?? loaded.appPath
        change(&request)
        let before = loaded
        let ok = await run { show(try await client.setPreferences(request)) }
        if !ok { show(before) } // put the controls back as the agent has them
    }

    // MARK: Folder, devices, account

    /// Moves the sync folder into `parent` (keeping its name).
    public func moveFolder(into parent: String) async {
        let name = URL(filePath: folder).lastPathComponent
        var request = Datasynx_Agent_V1_MoveFolderRequest()
        request.path = URL(filePath: parent).appending(path: name).path(percentEncoded: false)
        done = ""
        await run {
            folder = try await client.moveFolder(request).path
            done = "Moved. Syncing continues from the new place."
        }
    }

    public func rename(_ device: DeviceRow, to name: String) async {
        let trimmed = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { error = "Give the device a name."; return }
        var request = Datasynx_Agent_V1_RenameAccountDeviceRequest()
        request.deviceID = device.id
        request.name = trimmed
        await run {
            _ = try await client.renameAccountDevice(request)
            try await loadDevices()
        }
    }

    public func revoke(_ device: DeviceRow) async {
        var request = Datasynx_Agent_V1_RevokeAccountDeviceRequest()
        request.deviceID = device.id
        await run {
            _ = try await client.revokeAccountDevice(request)
            try await loadDevices()
        }
    }

    public func signOut() async {
        if await run({ _ = try await client.signOut(Datasynx_Agent_V1_SignOutRequest()) }) {
            onSignedOut?()
        }
    }

    // MARK: Deleting the account (F-3.9)

    /// How long after asking an account is deleted (the server's grace period).
    public static let deletionGrace: TimeInterval = 7 * 24 * 3600

    /// Gathers what deleting would affect: devices, the shares and links this account made, and whether a code is needed.
    public func prepareDeletion() async {
        deletionPreview = nil
        deletionPassword = ""
        deletionCode = ""
        await run {
            let security = try await client.getSecurity(Datasynx_Agent_V1_GetSecurityRequest())
            let shares = try await client.listOwnedShares(Datasynx_Agent_V1_ListOwnedSharesRequest()).shares
                .filter { $0.byMe && [.invited, .pending, .active].contains($0.status) }.count
            let links = try await client.listLinks(Datasynx_Agent_V1_ListLinksRequest()).links.filter { $0.status == .active }.count
            try await loadDevices()
            deletionPreview = DeletionPreview(devices: devices.count, shares: shares, links: links, twoStep: security.mfaEnabled,
                                              deletesOn: now().addingTimeInterval(Self.deletionGrace))
        }
    }

    /// Asks to delete the account with the password (and code). Every device is signed out; the files here stay.
    @discardableResult
    public func deleteAccount() async -> Bool {
        guard let preview = deletionPreview else { return false }
        guard !deletionPassword.isEmpty else { error = "Enter your password."; return false }
        let code = deletionCode.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !preview.twoStep || !code.isEmpty else { error = "Enter a code from your authenticator app, or a backup code."; return false }
        var request = Datasynx_Agent_V1_DeleteAccountRequest()
        request.currentPassword = deletionPassword
        request.code = code
        var deletesOn: Date?
        let ok = await run {
            let response = try await client.deleteAccount(request)
            deletesOn = Date(timeIntervalSince1970: TimeInterval(response.deletesUnixSeconds))
        }
        deletionPassword = ""
        deletionCode = ""
        if ok, let deletesOn {
            deletionPreview = nil
            onAccountDeleted?(deletesOn)
        }
        return ok
    }
}
