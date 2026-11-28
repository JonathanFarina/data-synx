import DataSynxAgentAPI
import Foundation
import GRPCCore

/// One folder in the account, for choosing what syncs (first run and Settings › Sync). Ticking or unticking tells the
/// agent at once; a refused change puts the box back.
@MainActor
@Observable
public final class RemoteFolderNode: Identifiable {
    public let id: Data
    public let name: String
    public let hasFolders: Bool
    public private(set) var children: [RemoteFolderNode]? = nil
    public private(set) var included: Bool

    private let client: AgentClient
    private unowned let owner: any FolderTreeOwner

    init(_ folder: Datasynx_Agent_V1_RemoteFolder, client: AgentClient, owner: any FolderTreeOwner) {
        id = folder.nodeID
        name = folder.name
        hasFolders = folder.hasFolders_p
        included = !folder.excluded
        self.client = client
        self.owner = owner
    }

    /// Includes or leaves out this folder (and so everything in it).
    public func setIncluded(_ value: Bool) async {
        guard value != included else { return }
        included = value
        var request = Datasynx_Agent_V1_SetExcludedRequest()
        request.nodeID = id
        request.excluded = !value
        let ok = await owner.run { _ = try await self.client.setExcluded(request) }
        if !ok { included = !value }
    }

    /// Loads the folders inside (once).
    public func loadChildren() async {
        guard children == nil, hasFolders else { return }
        await owner.run {
            let list = try await self.owner.listFolders(parent: self.id)
            self.children = list.map { RemoteFolderNode($0, client: self.client, owner: self.owner) }
        }
    }
}

/// What owns a folder tree: it runs the calls (showing errors) and lists folders.
@MainActor
protocol FolderTreeOwner: AgentCalling {
    func listFolders(parent: Data) async throws -> [Datasynx_Agent_V1_RemoteFolder]
}

/// First run (F-8.18, as F-8.2): sign in (with a two-step code, or approval from another device) or create an account
/// (recovery key shown, three of its words checked, email confirmed), then choose the folder and what syncs.
@MainActor
@Observable
public final class OnboardingModel: AgentCalling, FolderTreeOwner {
    public enum Step: Equatable, Sendable {
        case welcome, signIn, mfa, keepAccount, leftToDelete, waitingApproval, signUp, recoveryKey, confirmRecoveryKey, verifyEmail, folder, selection, finished
    }

    public var busy = false
    public var error = ""
    public var step: Step = .welcome

    public var server = "https://"
    public var email = ""
    public var password = ""
    public var passwordAgain = ""
    public var deviceName: String
    public var code = ""
    public var useBackupCode = false
    public private(set) var recoveryWords: [String] = []
    public var recoveryKeySaved = false
    public private(set) var wordChecks: [Int] = []
    public var wordAnswers: [Int: String] = [:]
    public var verificationLink = ""
    public var folder = ""
    public private(set) var folderNote = ""
    public private(set) var remoteFolders: [RemoteFolderNode] = []
    public private(set) var accountEmail = ""
    public private(set) var approvalPhrase = ""
    /// The account being signed in to is waiting to be deleted then (F-3.9): keep it, or leave it.
    public private(set) var deletionDate: Date?
    /// This Mac's account was just set to be deleted (from Settings): when, for the welcome screen.
    public var accountDeletedOn: Date?

    private let client: AgentClient
    private let positions: (Int, Int) -> [Int]
    var approvalPollInterval: Duration = .seconds(2)
    var notReadyRetry: Duration = .milliseconds(500)
    private var approvalTask: Task<Void, Never>?
    /// Called when setup is finished and syncing has started.
    var onFinished: (@MainActor () -> Void)?

    public init(client: AgentClient, deviceName: String = Host.current().localizedName ?? "Mac",
                positions: @escaping (Int, Int) -> [Int] = OnboardingModel.randomPositions) {
        self.client = client
        self.deviceName = deviceName
        self.positions = positions
    }

    public nonisolated static func randomPositions(_ count: Int, _ of: Int) -> [Int] {
        Array(Array(1...max(of, 1)).shuffled().prefix(min(count, of))).sorted()
    }

    public var recoveryKeyText: String { recoveryWords.joined(separator: " ") }

    /// Picks up wherever the agent is: mid sign-in, waiting for approval, signed in without a folder, and so on.
    public func load() async {
        await run {
            let setup = try await client.getSetup(Datasynx_Agent_V1_GetSetupRequest())
            if !setup.server.isEmpty { server = setup.server }
            accountEmail = setup.accountEmail
            folder = setup.folder.isEmpty ? setup.defaultFolder : setup.folder
            if setup.keepAccountPendingUnixSeconds > 0 {
                askToKeep(setup.keepAccountPendingUnixSeconds)
            } else if setup.mfaPending {
                step = .mfa
            } else if setup.approvalPending {
                showApprovalWait(setup.approvalPhrase)
            } else if !setup.signedIn {
                step = .welcome
            } else if setup.folder.isEmpty {
                step = .folder
            } else if setup.selectionPending {
                try await showSelection()
            } else {
                finish()
            }
        }
    }

    public func showSignIn() { error = ""; step = .signIn }
    public func showSignUp() { error = ""; step = .signUp }

    public func back() {
        error = ""
        password = ""; passwordAgain = ""; code = ""
        step = .welcome
    }

    private var trimmedServer: String { server.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var trimmedEmail: String { email.trimmingCharacters(in: .whitespacesAndNewlines) }
    private var trimmedDevice: String { deviceName.trimmingCharacters(in: .whitespacesAndNewlines) }

    public func signIn() async {
        guard !trimmedEmail.isEmpty, !password.isEmpty else {
            error = "Enter your email address and password."
            return
        }
        await run {
            var request = Datasynx_Agent_V1_SignInRequest()
            request.server = trimmedServer
            request.email = trimmedEmail
            request.password = password
            request.deviceName = trimmedDevice
            let response = try await client.signIn(request)
            password = ""
            if response.mfaRequired {
                code = ""
                step = .mfa
                return
            }
            if response.deletionScheduledUnixSeconds > 0 {
                askToKeep(response.deletionScheduledUnixSeconds)
                return
            }
            try await signedIn(response.accountEmail)
        }
    }

    public func completeSignIn() async {
        let entered = code.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !entered.isEmpty else {
            error = useBackupCode ? "Enter one of your backup codes." : "Enter the 6-digit code from your authenticator app."
            return
        }
        let ok = await run {
            var request = Datasynx_Agent_V1_CompleteSignInRequest()
            if useBackupCode { request.backupCode = entered } else { request.totpCode = entered }
            let response = try await client.completeSignIn(request)
            code = ""
            if response.deletionScheduledUnixSeconds > 0 {
                askToKeep(response.deletionScheduledUnixSeconds)
                return
            }
            try await signedIn(response.accountEmail)
        }
        if !ok, step == .mfa {
            // A wrong code ends the attempt: start again from the password.
            code = ""
            step = .signIn
        }
    }

    private func askToKeep(_ unixSeconds: Int64) {
        deletionDate = Date(timeIntervalSince1970: TimeInterval(unixSeconds))
        step = .keepAccount
    }

    /// Keeps the account (F-3.9): the deletion is cancelled, its shares and links work again, and signing in finishes.
    public func keepAccount() async {
        await run {
            var request = Datasynx_Agent_V1_KeepAccountRequest()
            request.keep = true
            let response = try await client.keepAccount(request)
            accountDeletedOn = nil
            try await signedIn(response.accountEmail)
        }
    }

    /// Leaves the account to be deleted: not signed in.
    public func leaveAccount() async {
        await run {
            var request = Datasynx_Agent_V1_KeepAccountRequest()
            request.keep = false
            _ = try await client.keepAccount(request)
            step = .leftToDelete
        }
    }

    public func useAnotherDevice() async {
        guard !trimmedEmail.isEmpty else {
            error = "Enter your email address."
            return
        }
        await run {
            var request = Datasynx_Agent_V1_RequestApprovalRequest()
            request.server = trimmedServer
            request.email = trimmedEmail
            request.deviceName = trimmedDevice
            let response = try await client.requestApproval(request)
            password = ""
            showApprovalWait(response.phrase)
        }
    }

    /// The approval wait's words, one per box.
    public var approvalWords: [String] { approvalPhrase.split(separator: " ").map(String.init) }

    private func showApprovalWait(_ phrase: String) {
        approvalPhrase = phrase
        step = .waitingApproval
        approvalTask?.cancel()
        approvalTask = Task { await self.waitForApproval() }
    }

    /// The approval wait, for tests to await.
    var approvalWait: Task<Void, Never>? { approvalTask }

    private func waitForApproval() async {
        while !Task.isCancelled {
            try? await Task.sleep(for: approvalPollInterval)
            if Task.isCancelled || step != .waitingApproval { return }
            let setup: Datasynx_Agent_V1_Setup
            do {
                setup = try await client.getSetup(Datasynx_Agent_V1_GetSetupRequest())
            } catch {
                continue // the agent restarting: try again
            }
            if Task.isCancelled || step != .waitingApproval { return }
            if setup.signedIn {
                approvalPhrase = ""
                await run { try await signedIn(setup.accountEmail) }
                return
            }
            if !setup.approvalPending {
                approvalPhrase = ""
                error = setup.approvalError.isEmpty ? "The request ended. Ask again." : setup.approvalError
                step = .signIn
                return
            }
        }
    }

    public func cancelApproval() async {
        approvalTask?.cancel()
        approvalTask = nil
        await run { _ = try await client.cancelApproval(Datasynx_Agent_V1_CancelApprovalRequest()) }
        approvalPhrase = ""
        step = .signIn
    }

    private func signedIn(_ email: String) async throws {
        accountEmail = email
        let setup = try await client.getSetup(Datasynx_Agent_V1_GetSetupRequest())
        folder = setup.folder.isEmpty ? setup.defaultFolder : setup.folder
        step = .folder
    }

    public func signUp() async {
        guard !trimmedEmail.isEmpty, !password.isEmpty else {
            error = "Enter your email address and a password."
            return
        }
        guard password == passwordAgain else {
            error = "The passwords don't match."
            return
        }
        await run {
            var request = Datasynx_Agent_V1_SignUpRequest()
            request.server = trimmedServer
            request.email = trimmedEmail
            request.password = password
            let response = try await client.signUp(request)
            passwordAgain = ""
            recoveryWords = response.recoveryKey.split(separator: " ").map(String.init)
            recoveryKeySaved = false
            step = .recoveryKey
        }
    }

    public func recoveryKeyWritten() {
        guard recoveryKeySaved else {
            error = "Write the recovery key down (or print it), then tick the box."
            return
        }
        error = ""
        wordChecks = positions(3, recoveryWords.count)
        wordAnswers = [:]
        step = .confirmRecoveryKey
    }

    public func showRecoveryKeyAgain() {
        error = ""
        step = .recoveryKey
    }

    public func confirmRecoveryKey() async {
        await run {
            var request = Datasynx_Agent_V1_ConfirmRecoveryKeyRequest()
            request.words = wordChecks.map { position in
                var word = Datasynx_Agent_V1_RecoveryWord()
                word.position = UInt32(position)
                word.word = (wordAnswers[position] ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
                return word
            }
            guard try await client.confirmRecoveryKey(request).confirmed else {
                error = "Those words don't match your recovery key. Check them, or look at the key again."
                return
            }
            recoveryWords = []
            wordChecks = []
            wordAnswers = [:]
            step = .verifyEmail
        }
    }

    /// The token from a pasted verification link: what follows '#' (or the whole text).
    public nonisolated static func token(of text: String) -> String {
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let hash = t.lastIndex(of: "#") else { return t }
        return String(t[t.index(after: hash)...]).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    public func verifyEmail() async {
        let token = Self.token(of: verificationLink)
        guard !token.isEmpty else {
            error = "Paste the link from the email we sent you."
            return
        }
        await run {
            var request = Datasynx_Agent_V1_VerifyEmailRequest()
            request.server = trimmedServer
            request.token = token
            _ = try await client.verifyEmail(request)
            verificationLink = ""
            guard !password.isEmpty else {
                step = .signIn
                return
            }
            var signIn = Datasynx_Agent_V1_SignInRequest()
            signIn.server = trimmedServer
            signIn.email = trimmedEmail
            signIn.password = password
            signIn.deviceName = trimmedDevice
            let response = try await client.signIn(signIn)
            password = ""
            if response.mfaRequired {
                step = .mfa
                return
            }
            try await signedIn(response.accountEmail)
        }
    }

    public func useFolder() async {
        await run {
            var request = Datasynx_Agent_V1_ChooseFolderRequest()
            request.path = folder.trimmingCharacters(in: .whitespacesAndNewlines)
            let chosen = try await client.chooseFolder(request)
            folder = chosen.path
            switch chosen.existingItems {
            case 0: folderNote = ""
            case 1: folderNote = "This folder already has 1 item. It will be uploaded and merged with your account."
            default: folderNote = "This folder already has \(chosen.existingItems) items. They will be uploaded and merged with your account."
            }
            try await showSelection()
        }
    }

    private func showSelection() async throws {
        step = .selection
        remoteFolders = try await listFolders(parent: Data()).map { RemoteFolderNode($0, client: client, owner: self) }
        // One level ahead, so the tree knows which folders open.
        for node in remoteFolders { await node.loadChildren() }
    }

    /// Lists folders, waiting (up to 30 s) while the session starts after the folder is chosen.
    func listFolders(parent: Data) async throws -> [Datasynx_Agent_V1_RemoteFolder] {
        var request = Datasynx_Agent_V1_ListRemoteFoldersRequest()
        request.parentID = parent
        for attempt in 0... {
            do {
                return try await client.listRemoteFolders(request).folders
            } catch let rpc as RPCError where rpc.code == .failedPrecondition && attempt < 60 {
                try await Task.sleep(for: notReadyRetry)
            }
        }
        return []
    }

    public func startSync() async {
        if await run({ _ = try await client.startSync(Datasynx_Agent_V1_StartSyncRequest()) }) {
            finish()
        }
    }

    private func finish() {
        step = .finished
        onFinished?()
    }
}
