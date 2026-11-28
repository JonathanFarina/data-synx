import DataSynxAgentAPI
@testable import DataSynxKit
import Foundation
import GRPCCore
import Testing

/// Deleting the account from Settings, and signing in to an account that's waiting to be deleted (F-3.9).
@Suite("Account deletion")
@MainActor
struct AccountDeletionTests {
    nonisolated static let now = Date(timeIntervalSince1970: 1_800_000_000)

    func settingsAgent(_ h: Harness, mfa: Bool) {
        h.fake.on("GetSecurity") { (_: Datasynx_Agent_V1_GetSecurityRequest) in
            var s = Datasynx_Agent_V1_SecurityOverview()
            s.mfaEnabled = mfa
            return s
        }
        h.fake.on("ListOwnedShares") { (_: Datasynx_Agent_V1_ListOwnedSharesRequest) in
            func share(_ status: Datasynx_Agent_V1_OwnedShareStatus, byMe: Bool) -> Datasynx_Agent_V1_OwnedShare {
                var s = Datasynx_Agent_V1_OwnedShare()
                s.status = status
                s.byMe = byMe
                return s
            }
            var r = Datasynx_Agent_V1_ListOwnedSharesResponse()
            // Two of its own live shares count; an ended one and one a recipient shared onward don't.
            r.shares = [share(.active, byMe: true), share(.invited, byMe: true), share(.ended, byMe: true), share(.active, byMe: false)]
            return r
        }
        h.fake.on("ListLinks") { (_: Datasynx_Agent_V1_ListLinksRequest) in
            var live = Datasynx_Agent_V1_PublicLink()
            live.status = .active
            var gone = Datasynx_Agent_V1_PublicLink()
            gone.status = .revoked
            var r = Datasynx_Agent_V1_ListLinksResponse()
            r.links = [live, gone]
            return r
        }
        h.fake.on("ListAccountDevices") { (_: Datasynx_Agent_V1_ListAccountDevicesRequest) in
            var a = Datasynx_Agent_V1_AccountDevice()
            a.deviceID = Data([1]); a.name = "MacBook Pro"; a.current = true
            var b = Datasynx_Agent_V1_AccountDevice()
            b.deviceID = Data([2]); b.name = "Studio"
            var r = Datasynx_Agent_V1_ListAccountDevicesResponse()
            r.devices = [a, b]
            return r
        }
    }

    @Test func settingsShowsWhatDeletingDoesThenNeedsThePasswordAndCode() async throws {
        let h = try await Harness()
        defer { h.stop() }
        settingsAgent(h, mfa: true)
        let deletesAt = Int64(Self.now.timeIntervalSince1970) + 7 * 86_400
        h.fake.on("DeleteAccount") { (r: Datasynx_Agent_V1_DeleteAccountRequest) in
            guard r.currentPassword == "correct horse" else { throw RPCError(code: .permissionDenied, message: "Your password isn't right.") }
            #expect(r.code == "482913")
            var response = Datasynx_Agent_V1_DeleteAccountResponse()
            response.deletesUnixSeconds = deletesAt
            return response
        }
        let m = SettingsModel(client: h.client, appPath: nil, now: { Self.now })
        var deletedOn: Date?
        m.onAccountDeleted = { deletedOn = $0 }

        await m.prepareDeletion()
        #expect(m.deletionPreview == DeletionPreview(devices: 2, shares: 2, links: 1, twoStep: true, deletesOn: Self.now.addingTimeInterval(7 * 86_400)))

        // Both are needed; the agent's words come back for a wrong password.
        #expect(await m.deleteAccount() == false)
        #expect(m.error == "Enter your password.")
        m.deletionPassword = "correct horse"
        #expect(await m.deleteAccount() == false)
        #expect(m.error == "Enter a code from your authenticator app, or a backup code.")
        #expect(h.fake.requests("DeleteAccount", as: Datasynx_Agent_V1_DeleteAccountRequest.self).isEmpty)
        m.deletionPassword = "wrong"
        m.deletionCode = "482913"
        #expect(await m.deleteAccount() == false)
        #expect(m.error == "Your password isn't right.")
        #expect(m.deletionPassword.isEmpty) // never kept after a try
        #expect(deletedOn == nil)

        m.deletionPassword = "correct horse"
        m.deletionCode = " 482913 "
        #expect(await m.deleteAccount())
        #expect(deletedOn == Date(timeIntervalSince1970: TimeInterval(deletesAt)))
        #expect(m.deletionPreview == nil)
    }

    @Test func withoutTwoStepOnlyThePasswordIsNeeded() async throws {
        let h = try await Harness()
        defer { h.stop() }
        settingsAgent(h, mfa: false)
        h.fake.on("DeleteAccount") { (r: Datasynx_Agent_V1_DeleteAccountRequest) in
            #expect(r.code.isEmpty)
            return Datasynx_Agent_V1_DeleteAccountResponse()
        }
        let m = SettingsModel(client: h.client, appPath: nil, now: { Self.now })
        await m.prepareDeletion()
        #expect(m.deletionPreview?.twoStep == false)
        m.deletionPassword = "correct horse"
        #expect(await m.deleteAccount())
    }

    func onboarding(_ h: Harness) -> OnboardingModel {
        OnboardingModel(client: h.client, deviceName: "Test Mac", positions: { _, _ in [1, 2, 3] })
    }

    func signInWaiting(_ h: Harness, deletesAt: Int64, mfa: Bool = false) {
        h.fake.on("SignIn") { (_: Datasynx_Agent_V1_SignInRequest) in
            var r = Datasynx_Agent_V1_SignInResponse()
            if mfa { r.mfaRequired = true } else { r.deletionScheduledUnixSeconds = deletesAt }
            return r
        }
        h.fake.on("CompleteSignIn") { (_: Datasynx_Agent_V1_CompleteSignInRequest) in
            var r = Datasynx_Agent_V1_SignInResponse()
            r.deletionScheduledUnixSeconds = deletesAt
            return r
        }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup() }
    }

    @Test(arguments: [false, true])
    func signingInToAnAccountWaitingToBeDeletedAsksToKeepIt(_ mfa: Bool) async throws {
        let h = try await Harness()
        defer { h.stop() }
        let deletesAt: Int64 = 1_800_604_800
        signInWaiting(h, deletesAt: deletesAt, mfa: mfa)
        h.fake.on("KeepAccount") { (r: Datasynx_Agent_V1_KeepAccountRequest) in
            var response = Datasynx_Agent_V1_SignInResponse()
            response.signedIn = r.keep
            response.accountEmail = r.keep ? "you@example.com" : ""
            return response
        }
        let m = onboarding(h)
        m.showSignIn()
        m.email = "you@example.com"
        m.password = "correct horse"
        await m.signIn()
        if mfa {
            #expect(m.step == .mfa)
            m.code = "123456"
            await m.completeSignIn()
        }
        #expect(m.step == .keepAccount)
        #expect(m.deletionDate == Date(timeIntervalSince1970: TimeInterval(deletesAt)))

        await m.keepAccount()
        #expect(m.step == .folder)
        #expect(m.accountEmail == "you@example.com")
        #expect(h.fake.requests("KeepAccount", as: Datasynx_Agent_V1_KeepAccountRequest.self).map(\.keep) == [true])
    }

    @Test func continuingToDeleteLeavesItSignedOut() async throws {
        let h = try await Harness()
        defer { h.stop() }
        signInWaiting(h, deletesAt: 1_800_604_800)
        h.fake.on("KeepAccount") { (_: Datasynx_Agent_V1_KeepAccountRequest) in Datasynx_Agent_V1_SignInResponse() }
        let m = onboarding(h)
        m.showSignIn()
        m.email = "you@example.com"
        m.password = "correct horse"
        await m.signIn()
        await m.leaveAccount()
        #expect(m.step == .leftToDelete)
        #expect(h.fake.requests("KeepAccount", as: Datasynx_Agent_V1_KeepAccountRequest.self).map(\.keep) == [false])
        m.back()
        #expect(m.step == .welcome)
    }

    @Test func aSignInWaitingToKeepTheAccountIsPickedUpWhereItWas() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in
            setup { $0.keepAccountPendingUnixSeconds = 1_800_604_800 }
        }
        let m = onboarding(h)
        await m.load()
        #expect(m.step == .keepAccount)
        #expect(m.deletionDate == Date(timeIntervalSince1970: 1_800_604_800))
    }

    @Test func aSharedFolderWhoseOwnerIsLeavingSaysSoAndWhen() {
        var s = Datasynx_Agent_V1_ReceivedShare()
        s.ownerEmail = "kim@example.com"
        s.folder = true
        s.status = .active
        s.accountDeletionUnixSeconds = Int64(Date(timeIntervalSince1970: 1_800_604_800).timeIntervalSince1970)
        let row = SharingModel.row(s, now: Self.now)
        #expect(row.status == "Paused")
        #expect(row.leaving.hasPrefix("kim@example.com is deleting their account. This folder is paused, and on "))
        #expect(row.leaving.contains(Format.longDay(Date(timeIntervalSince1970: 1_800_604_800))))
        s.accountDeletionUnixSeconds = 0
        #expect(SharingModel.row(s, now: Self.now).leaving.isEmpty)
    }
}
