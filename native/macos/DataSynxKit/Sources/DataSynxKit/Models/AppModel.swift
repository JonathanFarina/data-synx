import DataSynxAgentAPI
import Foundation

/// The main window's sections (D-66).
public enum Section: String, CaseIterable, Identifiable, Sendable {
    case overview, sharing, problems, history, security
    public var id: String { rawValue }
    public var title: String {
        switch self {
        case .overview: return "Overview"
        case .sharing: return "Sharing"
        case .problems: return "Problems"
        case .history: return "History & Trash"
        case .security: return "Security"
        }
    }
}

/// The whole app (F-8.18): makes sure the agent runs, shows onboarding until syncing has started, then the main window's
/// sections and the menu bar. Signing out anywhere goes back to onboarding. `datasynx:` links open the right section
/// (and wait for setup to finish if they arrive before).
@MainActor
@Observable
public final class AppModel: AgentCalling {
    public enum Phase: Equatable, Sendable {
        case starting
        case unavailable(String)
        case onboarding
        case ready
    }

    public var busy = false
    public var error = ""
    public private(set) var phase: Phase = .starting
    public var section: Section = .overview

    public private(set) var onboarding: OnboardingModel?
    /// The account was just set to be deleted from this Mac (F-3.9): when, for the welcome screen.
    public private(set) var accountDeletedOn: Date?
    public private(set) var status: StatusModel?
    public private(set) var sharing: SharingModel?
    public private(set) var problems: ProblemsModel?
    public private(set) var history: HistoryModel?
    public private(set) var security: SecurityModel?
    public private(set) var settings: SettingsModel?

    public let connection: AgentConnection
    public let desktop: any Desktop
    private let ensureAgent: @MainActor () async -> Bool
    private let appPath: String?
    private let now: @Sendable () -> Date
    private var watchTask: Task<Void, Never>?
    private var pendingLink: AppLink?
    /// Raised to open the main window (a link arrived, or the user asked from the menu bar).
    public var windowRequests = 0

    public init(connection: AgentConnection, desktop: any Desktop, appPath: String?,
                ensureAgent: (@MainActor () async -> Bool)? = nil, now: @escaping @Sendable () -> Date = Date.init) {
        self.connection = connection
        self.desktop = desktop
        self.appPath = appPath
        self.now = now
        self.ensureAgent = ensureAgent ?? { [connection] in await AgentLauncher.ensureCurrent(connection) }
    }

    public var client: AgentClient { connection.client }

    /// Sidebar badges.
    public func badge(_ section: Section) -> Int {
        switch section {
        case .overview, .history: return 0
        case .sharing: return sharing?.attentionCount ?? 0
        case .problems: return status?.problemCount ?? 0
        case .security: return security?.approvals.count ?? 0
        }
    }

    /// What the menu bar's attention row says, or "" when nothing needs the user.
    public var attentionSummary: String {
        var parts: [String] = []
        let problems = badge(.problems), invites = sharing?.invitations.count ?? 0, devices = badge(.security)
        if problems > 0 { parts.append(Format.count(problems, "problem", "problems")) }
        if invites > 0 { parts.append(Format.count(invites, "invitation", "invitations")) }
        if devices > 0 { parts.append(Format.count(devices, "device waiting", "devices waiting")) }
        guard !parts.isEmpty else { return "" }
        let total = problems + invites + devices
        return parts.joined(separator: " and ") + (total == 1 ? " needs you" : " need you")
    }

    /// Starts (or retries): the agent running, then onboarding or the main window.
    public func start() async {
        phase = .starting
        busy = true
        let running = await ensureAgent()
        busy = false
        guard running else {
            phase = .unavailable("DataSynx's background service isn't running and couldn't be started. Reinstall DataSynx, or start it with: datasynx-agent serve")
            return
        }
        await showOnboarding()
    }

    private func showOnboarding() async {
        stopWatching()
        clearSections()
        let model = OnboardingModel(client: client)
        model.accountDeletedOn = accountDeletedOn
        model.onFinished = { [weak self] in self?.showReady() }
        onboarding = model
        phase = .onboarding
        await model.load()
    }

    private func clearSections() {
        status = nil; sharing = nil; problems = nil; history = nil; security = nil; settings = nil
    }

    private func showReady() {
        stopWatching()
        let status = StatusModel(client: client, now: now)
        status.onSignedOut = { [weak self] in
            guard let self, self.phase == .ready else { return }
            Task { await self.showOnboarding() }
        }
        status.onChange = { [weak self] in
            Task { await self?.refreshBadges() }
        }
        self.status = status
        sharing = SharingModel(client: client, now: now)
        problems = ProblemsModel(client: client, now: now)
        history = HistoryModel(client: client, now: now)
        security = SecurityModel(client: client, now: now)
        let settings = SettingsModel(client: client, appPath: appPath, now: now)
        settings.onSignedOut = { [weak self] in
            Task { await self?.showOnboarding() }
        }
        settings.onAccountDeleted = { [weak self] deletesOn in
            guard let self else { return }
            self.accountDeletedOn = deletesOn
            if let onboarding = self.onboarding {
                onboarding.accountDeletedOn = deletesOn // the status watch got there first
            } else {
                Task { await self.showOnboarding() }
            }
        }
        self.settings = settings
        onboarding = nil
        phase = .ready
        watchTask = Task { await status.watch() }
        Task {
            await settings.registerApp()
            await refreshBadges()
            if let link = pendingLink {
                pendingLink = nil
                await open(link)
            }
        }
    }

    /// The watch on the agent's status, for tests to await.
    var watching: Task<Void, Never>? { watchTask }

    /// Reloads what the badges count: invitations and shares needing the user, devices waiting.
    public func refreshBadges() async {
        guard phase == .ready else { return }
        await sharing?.load()
        await security?.refreshApprovals()
    }

    /// Loads the section about to be shown.
    public func show(_ section: Section) async {
        self.section = section
        switch section {
        case .overview: await status?.refreshActivity()
        case .sharing: await sharing?.load()
        case .problems: await problems?.load()
        case .history: await history?.load()
        case .security: await security?.load()
        }
    }

    /// Opens a `datasynx:` (or public) link. - Returns: whether it was one.
    @discardableResult
    public func openLink(_ text: String) async -> Bool {
        guard let link = AppLink.parse(text) else { return false }
        if case let .publicLink(url) = link {
            desktop.openURL(url)
            return true
        }
        guard phase == .ready else {
            pendingLink = link // after setup or start-up
            return true
        }
        await open(link)
        return true
    }

    private func open(_ link: AppLink) async {
        windowRequests += 1
        switch link {
        case .shares:
            sharing?.tab = .withMe
            await show(.sharing)
        case let .share(path):
            await show(.sharing)
            sharing?.prepareShare(path: path)
        case let .link(path):
            await show(.sharing)
            sharing?.prepareLink(path: path)
        case let .history(path):
            section = .history
            await history?.load()
            await history?.showHistory(of: path)
        case .publicLink:
            break
        }
    }

    public func signOut() async {
        if await run({ _ = try await client.signOut(Datasynx_Agent_V1_SignOutRequest()) }) {
            await showOnboarding()
        }
    }

    public func openFolder() {
        if let root = status?.syncRoot, !root.isEmpty { desktop.open(path: root) }
    }

    private func stopWatching() {
        watchTask?.cancel()
        watchTask = nil
    }
}
