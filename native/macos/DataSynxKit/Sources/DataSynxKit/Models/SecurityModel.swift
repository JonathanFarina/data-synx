import DataSynxAgentAPI
import Foundation

public struct SecurityEventRow: Identifiable, Equatable, Sendable {
    public let id: Int
    public let description: String
    public let detail: String
}

public struct ApprovalRow: Identifiable, Equatable, Sendable {
    public let id: Data
    public let words: [String]
    public let detail: String
}

public struct ContactRow: Identifiable, Equatable, Sendable {
    public let id: Data
    public let email: String
    public let safetyNumber: String
    public var verified: Bool
}

/// Security (F-8.18, as F-8.6): Password & Recovery (with recent security events), New Devices, and Contacts.
@MainActor
@Observable
public final class SecurityModel: AgentCalling {
    public enum Tab: String, CaseIterable, Sendable { case account, devices, contacts }

    public var busy = false
    public var error = ""
    public var done = ""
    public var tab: Tab = .account
    public private(set) var accountEmail = ""
    public private(set) var mfa = ""
    public private(set) var events: [SecurityEventRow] = []
    public private(set) var approvals: [ApprovalRow] = []
    public private(set) var contacts: [ContactRow] = []

    // The Change Password sheet (and the password the recovery-key sheet asks for).
    public var currentPassword = ""
    public var newPassword = ""
    public var newPasswordAgain = ""
    public private(set) var newRecoveryKey = ""

    private let client: AgentClient
    private let now: @Sendable () -> Date

    public init(client: AgentClient, now: @escaping @Sendable () -> Date = Date.init) {
        self.client = client
        self.now = now
    }

    public var newRecoveryWords: [String] { newRecoveryKey.split(separator: " ").map(String.init) }

    public func load() async {
        await run {
            let overview = try await client.getSecurity(Datasynx_Agent_V1_GetSecurityRequest())
            accountEmail = overview.accountEmail
            mfa = overview.mfaEnabled
                ? "On · \(Format.count(Int(overview.backupCodesRemaining), "backup code", "backup codes")) left"
                : "Off. Turn it on from the web app for stronger protection."
            let at = now()
            events = overview.events.enumerated().map { i, e in
                SecurityEventRow(id: i, description: e.description_p,
                                 detail: [e.device, e.ipPrefix, Format.ago(unixSeconds: e.atUnixSeconds, now: at)].filter { !$0.isEmpty }.joined(separator: " · "))
            }
            try await loadApprovals()
            contacts = try await client.listContacts(Datasynx_Agent_V1_ListContactsRequest()).contacts.map {
                ContactRow(id: $0.accountID, email: $0.email, safetyNumber: $0.safetyNumber, verified: $0.verified)
            }
        }
    }

    private func loadApprovals() async throws {
        let at = now()
        approvals = try await client.listDeviceApprovals(Datasynx_Agent_V1_ListDeviceApprovalsRequest()).requests.map { r in
            ApprovalRow(id: r.requestID, words: r.phrase.split(separator: " ").map(String.init),
                        detail: "\(r.platform) · asked \(Format.ago(unixSeconds: r.createdUnixSeconds, now: at))")
        }
    }

    /// Checks for devices waiting (the New Devices tab's refresh, and the sidebar badge).
    public func refreshApprovals() async {
        await run { try await loadApprovals() }
    }

    public func changePassword() async -> Bool {
        done = ""
        guard newPassword == newPasswordAgain else {
            error = "The new passwords don't match."
            return false
        }
        var request = Datasynx_Agent_V1_ChangePasswordRequest()
        request.currentPassword = currentPassword
        request.newPassword = newPassword
        if await run({ _ = try await client.changePassword(request) }) {
            currentPassword = ""; newPassword = ""; newPasswordAgain = ""
            done = "Password changed. Your other devices were signed out: sign in there with the new password."
            return true
        }
        return false
    }

    public func replaceRecoveryKey() async {
        done = ""
        var request = Datasynx_Agent_V1_ReplaceRecoveryKeyRequest()
        request.currentPassword = currentPassword
        await run {
            newRecoveryKey = try await client.replaceRecoveryKey(request).recoveryKey
            currentPassword = ""
        }
    }

    public func recoveryKeyWritten() {
        newRecoveryKey = ""
        done = "Recovery key replaced. The old one no longer works."
    }

    public func decide(_ approval: ApprovalRow, approve: Bool) async {
        let ok = await run {
            if approve {
                var request = Datasynx_Agent_V1_ApproveDeviceRequest()
                request.requestID = approval.id
                _ = try await client.approveDevice(request)
            } else {
                var request = Datasynx_Agent_V1_DenyDeviceRequest()
                request.requestID = approval.id
                _ = try await client.denyDevice(request)
            }
        }
        if ok {
            approvals.removeAll { $0.id == approval.id }
            done = approve ? "Approved. The new device can now open your files." : "Refused."
        }
    }

    public func markVerified(_ contact: ContactRow) async {
        var request = Datasynx_Agent_V1_MarkContactVerifiedRequest()
        request.accountID = contact.id
        if await run({ _ = try await client.markContactVerified(request) }),
           let index = contacts.firstIndex(where: { $0.id == contact.id }) {
            contacts[index].verified = true
        }
    }
}
