import DataSynxAgentAPI
@testable import DataSynxKit
import Foundation
import GRPCCore
import Testing

@Suite("Onboarding")
@MainActor
struct OnboardingTests {
    func model(_ h: Harness) -> OnboardingModel {
        let m = OnboardingModel(client: h.client, deviceName: "Test Mac", positions: { _, _ in [2, 5, 9] })
        m.approvalPollInterval = .milliseconds(20)
        m.notReadyRetry = .milliseconds(10)
        return m
    }

    @Test(arguments: [
        ("mfa", OnboardingModel.Step.mfa),
        ("approval", .waitingApproval),
        ("none", .welcome),
        ("noFolder", .folder),
        ("selection", .selection),
        ("done", .finished),
    ])
    func loadPicksUpWhereTheAgentIs(_ state: String, _ expected: OnboardingModel.Step) async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in
            setup { s in
                s.server = "https://sync.example.com"
                switch state {
                case "mfa": s.mfaPending = true
                case "approval": s.approvalPending = true; s.approvalPhrase = "harbor violet tundra"
                case "noFolder": s.signedIn = true
                case "selection": s.signedIn = true; s.folder = "/Users/test/Sync"; s.selectionPending = true
                case "done": s.signedIn = true; s.folder = "/Users/test/Sync"
                default: break
                }
            }
        }
        h.fake.on("ListRemoteFolders") { (_: Datasynx_Agent_V1_ListRemoteFoldersRequest) in Datasynx_Agent_V1_ListRemoteFoldersResponse() }
        let m = model(h)
        var finished = false
        m.onFinished = { finished = true }
        await m.load()
        #expect(m.step == expected)
        #expect(m.server == "https://sync.example.com")
        #expect(finished == (expected == .finished))
        if expected == .waitingApproval { #expect(m.approvalWords == ["harbor", "violet", "tundra"]) }
        if expected == .folder { #expect(m.folder == "/Users/test/DataSynx") }
        await m.cancelApprovalIfWaiting()
    }

    @Test func signInChecksTheFieldsFirst() async throws {
        let h = try await Harness()
        defer { h.stop() }
        let m = model(h)
        m.showSignIn()
        await m.signIn()
        #expect(m.error == "Enter your email address and password.")
        #expect(h.fake.calls.isEmpty)
    }

    @Test func signInThenFolder() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("SignIn") { (r: Datasynx_Agent_V1_SignInRequest) in
            #expect(r.server == "https://sync.example.com")
            #expect(r.email == "you@example.com")
            #expect(r.password == "correct horse")
            #expect(r.deviceName == "Test Mac")
            var s = Datasynx_Agent_V1_SignInResponse()
            s.signedIn = true
            s.accountEmail = "you@example.com"
            return s
        }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { $0.signedIn = true } }
        let m = model(h)
        m.server = " https://sync.example.com "
        m.email = "you@example.com "
        m.password = "correct horse"
        await m.signIn()
        #expect(m.step == .folder)
        #expect(m.password == "")
        #expect(m.folder == "/Users/test/DataSynx")
        #expect(m.accountEmail == "you@example.com")
    }

    @Test func aWrongTwoStepCodeStartsAgainFromThePassword() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("SignIn") { (_: Datasynx_Agent_V1_SignInRequest) in
            var s = Datasynx_Agent_V1_SignInResponse()
            s.mfaRequired = true
            return s
        }
        h.fake.on("CompleteSignIn") { (r: Datasynx_Agent_V1_CompleteSignInRequest) -> Datasynx_Agent_V1_SignInResponse in
            #expect(r.backupCode == "abcd-efgh")
            throw RPCError(code: .unauthenticated, message: "That code isn't right.")
        }
        let m = model(h)
        m.email = "you@example.com"
        m.password = "pw"
        await m.signIn()
        #expect(m.step == .mfa)
        await m.completeSignIn()
        #expect(m.error == "Enter the 6-digit code from your authenticator app.")
        m.useBackupCode = true
        m.code = "abcd-efgh"
        await m.completeSignIn()
        #expect(m.step == .signIn)
        #expect(m.error == "That code isn't right.")
        #expect(m.code == "")
    }

    @Test func aRightTwoStepCodeSignsIn() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("CompleteSignIn") { (r: Datasynx_Agent_V1_CompleteSignInRequest) in
            #expect(r.totpCode == "123456")
            var s = Datasynx_Agent_V1_SignInResponse()
            s.signedIn = true
            return s
        }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { $0.signedIn = true; $0.folder = "/Users/test/Kept" } }
        let m = model(h)
        m.step = .mfa
        m.code = " 123456 "
        await m.completeSignIn()
        #expect(m.step == .folder)
        #expect(m.folder == "/Users/test/Kept")
    }

    @Test func signUpRecoveryKeyAndEmail() async throws {
        let h = try await Harness()
        defer { h.stop() }
        let key = (1...24).map { "w\($0)" }.joined(separator: " ")
        h.fake.on("SignUp") { (r: Datasynx_Agent_V1_SignUpRequest) in
            #expect(r.password == "a long password")
            var s = Datasynx_Agent_V1_SignUpResponse()
            s.recoveryKey = key
            s.words = 24
            return s
        }
        let answers = TokenBox("wrong")
        h.fake.on("ConfirmRecoveryKey") { (r: Datasynx_Agent_V1_ConfirmRecoveryKeyRequest) in
            #expect(r.words.map(\.position) == [2, 5, 9])
            var s = Datasynx_Agent_V1_ConfirmRecoveryKeyResponse()
            s.confirmed = answers.value == "right" && r.words.map(\.word) == ["w2", "w5", "w9"]
            return s
        }
        h.fake.on("VerifyEmail") { (r: Datasynx_Agent_V1_VerifyEmailRequest) in
            #expect(r.token == "tok123")
            return Datasynx_Agent_V1_VerifyEmailResponse()
        }
        h.fake.on("SignIn") { (_: Datasynx_Agent_V1_SignInRequest) in
            var s = Datasynx_Agent_V1_SignInResponse()
            s.signedIn = true
            return s
        }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { $0.signedIn = true } }

        let m = model(h)
        m.showSignUp()
        m.email = "new@example.com"
        m.password = "a long password"
        m.passwordAgain = "different"
        await m.signUp()
        #expect(m.error == "The passwords don't match.")
        m.passwordAgain = "a long password"
        await m.signUp()
        #expect(m.step == .recoveryKey)
        #expect(m.recoveryWords.count == 24)
        #expect(m.recoveryKeyText == key)

        m.recoveryKeyWritten()
        #expect(m.error.contains("tick the box"))
        m.recoveryKeySaved = true
        m.recoveryKeyWritten()
        #expect(m.step == .confirmRecoveryKey)
        #expect(m.wordChecks == [2, 5, 9])
        m.wordAnswers = [2: "w2", 5: "w5", 9: "w9 "]
        await m.confirmRecoveryKey()
        #expect(m.error.contains("don't match"))
        #expect(m.step == .confirmRecoveryKey)
        answers.value = "right"
        await m.confirmRecoveryKey()
        #expect(m.step == .verifyEmail)
        #expect(m.recoveryWords.isEmpty)

        await m.verifyEmail()
        #expect(m.error == "Paste the link from the email we sent you.")
        m.verificationLink = "https://sync.example.com/verify-email#tok123"
        await m.verifyEmail()
        #expect(m.step == .folder)
        #expect(m.password == "")
    }

    @Test func theTokenIsWhatFollowsTheHash() {
        #expect(OnboardingModel.token(of: " https://x/verify-email#abc ") == "abc")
        #expect(OnboardingModel.token(of: "abc") == "abc")
        #expect(OnboardingModel.token(of: "") == "")
    }

    @Test func approvalFromAnotherDevice() async throws {
        let h = try await Harness()
        defer { h.stop() }
        let approved = TokenBox("no")
        h.fake.on("RequestApproval") { (r: Datasynx_Agent_V1_RequestApprovalRequest) in
            #expect(r.email == "you@example.com")
            var s = Datasynx_Agent_V1_RequestApprovalResponse()
            s.phrase = "harbor violet tundra copper seven maple"
            return s
        }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in
            setup { s in
                if approved.value == "yes" { s.signedIn = true; s.accountEmail = "you@example.com" } else { s.approvalPending = true }
            }
        }
        let m = model(h)
        m.email = "you@example.com"
        await m.useAnotherDevice()
        #expect(m.step == .waitingApproval)
        #expect(m.approvalWords.count == 6)
        approved.value = "yes"
        await m.approvalWait?.value
        #expect(m.step == .folder)
        #expect(m.accountEmail == "you@example.com")
    }

    @Test func aRefusedApprovalSaysWhy() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("RequestApproval") { (_: Datasynx_Agent_V1_RequestApprovalRequest) in Datasynx_Agent_V1_RequestApprovalResponse() }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { $0.approvalError = "The other device refused." } }
        let m = model(h)
        m.email = "you@example.com"
        await m.useAnotherDevice()
        await m.approvalWait?.value
        #expect(m.step == .signIn)
        #expect(m.error == "The other device refused.")
    }

    @Test func cancellingTheApprovalWait() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("RequestApproval") { (_: Datasynx_Agent_V1_RequestApprovalRequest) in Datasynx_Agent_V1_RequestApprovalResponse() }
        h.fake.on("GetSetup") { (_: Datasynx_Agent_V1_GetSetupRequest) in setup { $0.approvalPending = true } }
        h.fake.on("CancelApproval") { (_: Datasynx_Agent_V1_CancelApprovalRequest) in Datasynx_Agent_V1_CancelApprovalResponse() }
        let m = model(h)
        await m.useAnotherDevice()
        #expect(m.error == "Enter your email address.")
        m.email = "you@example.com"
        await m.useAnotherDevice()
        await m.cancelApproval()
        #expect(m.step == .signIn)
        #expect(h.fake.calls.contains("CancelApproval"))
    }

    @Test func folderThenSelectionThenStart() async throws {
        let h = try await Harness()
        defer { h.stop() }
        h.fake.on("ChooseFolder") { (r: Datasynx_Agent_V1_ChooseFolderRequest) in
            #expect(r.path == "/Users/test/DataSynx")
            var s = Datasynx_Agent_V1_ChooseFolderResponse()
            s.path = "/Users/test/DataSynx"
            s.existingItems = 3
            return s
        }
        let notReadyOnce = TokenBox("first")
        h.fake.on("ListRemoteFolders") { (r: Datasynx_Agent_V1_ListRemoteFoldersRequest) -> Datasynx_Agent_V1_ListRemoteFoldersResponse in
            if notReadyOnce.value == "first" {
                notReadyOnce.value = "then"
                throw RPCError(code: .failedPrecondition, message: "Starting.")
            }
            var s = Datasynx_Agent_V1_ListRemoteFoldersResponse()
            s.folders = r.parentID.isEmpty
                ? [remoteFolder("Docs", id: 1, hasFolders: true), remoteFolder("Photos", id: 2, excluded: true)]
                : [remoteFolder("Drafts", id: 3)]
            return s
        }
        let refuse = TokenBox("no")
        h.fake.on("SetExcluded") { (r: Datasynx_Agent_V1_SetExcludedRequest) -> Datasynx_Agent_V1_SetExcludedResponse in
            if refuse.value == "yes" { throw RPCError(code: .unavailable, message: "") }
            #expect(r.nodeID == Data([2]))
            #expect(r.excluded == false)
            return Datasynx_Agent_V1_SetExcludedResponse()
        }
        h.fake.on("StartSync") { (_: Datasynx_Agent_V1_StartSyncRequest) in Datasynx_Agent_V1_StartSyncResponse() }
        let m = model(h)
        var finished = false
        m.onFinished = { finished = true }
        m.folder = "/Users/test/DataSynx"
        await m.useFolder()
        #expect(m.step == .selection)
        #expect(m.folderNote.contains("already has 3 items"))
        #expect(m.remoteFolders.map(\.name) == ["Docs", "Photos"])
        #expect(m.remoteFolders[0].children?.map(\.name) == ["Drafts"]) // one level ahead
        #expect(m.remoteFolders[1].included == false)
        await m.remoteFolders[1].setIncluded(true)
        #expect(m.remoteFolders[1].included)
        refuse.value = "yes"
        await m.remoteFolders[0].setIncluded(false)
        #expect(m.remoteFolders[0].included) // put back
        #expect(m.error.contains("isn't answering"))
        await m.startSync()
        #expect(m.step == .finished)
        #expect(finished)
    }

    @Test func backClearsWhatWasTyped() async throws {
        let h = try await Harness()
        defer { h.stop() }
        let m = model(h)
        m.showSignUp()
        m.password = "x"; m.passwordAgain = "y"; m.code = "1"
        m.back()
        #expect(m.step == .welcome)
        #expect(m.password == "" && m.passwordAgain == "" && m.code == "")
    }

    @Test func randomPositionsAreSortedAndDistinct() {
        let p = OnboardingModel.randomPositions(3, 24)
        #expect(p.count == 3)
        #expect(p == p.sorted())
        #expect(Set(p).count == 3)
        #expect(p.allSatisfy { (1...24).contains($0) })
    }
}

extension OnboardingModel {
    func cancelApprovalIfWaiting() async {
        approvalWait?.cancel()
    }
}
