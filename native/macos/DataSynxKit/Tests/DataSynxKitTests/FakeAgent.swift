// The fake agent the model tests run against (F-8.18): the real generated service, served over a real Unix socket,
// with a handler per call. A call without a handler fails with UNIMPLEMENTED, so a test only sets up what it expects.
// Generated once from agent.proto's service (one method per rpc), then kept by hand.
import DataSynxAgentAPI
import Foundation
import GRPCCore
import SwiftProtobuf

final class FakeAgent: Datasynx_Agent_V1_AgentService.SimpleServiceProtocol, @unchecked Sendable {
    private let lock = NSLock()
    private var handlers: [String: @Sendable (any SwiftProtobuf.Message) async throws -> any SwiftProtobuf.Message] = [:]
    private var recorded: [(name: String, request: any SwiftProtobuf.Message)] = []
    private var statusContinuations: [AsyncStream<Datasynx_Agent_V1_AgentStatus>.Continuation] = []
    private var lastStatus: Datasynx_Agent_V1_AgentStatus?

    /// Answers `name` (the rpc's name, as in the .proto) with `handler`.
    func on<Request: SwiftProtobuf.Message, Response: SwiftProtobuf.Message>(_ name: String, _ handler: @escaping @Sendable (Request) async throws -> Response) {
        lock.withLock { handlers[name] = { try await handler($0 as! Request) } }
    }

    /// The requests `name` received, oldest first.
    func requests<Request: SwiftProtobuf.Message>(_ name: String, as: Request.Type = Request.self) -> [Request] {
        lock.withLock { recorded.filter { $0.name == name }.compactMap { $0.request as? Request } }
    }

    /// The names of the calls received, oldest first.
    var calls: [String] { lock.withLock { recorded.map(\.name) } }

    /// Sends `status` to every WatchStatus stream open now, and to those opened later (as their first message).
    func publish(_ status: Datasynx_Agent_V1_AgentStatus) {
        let continuations = lock.withLock { lastStatus = status; return statusContinuations }
        for c in continuations { c.yield(status) }
    }

    /// Ends every open WatchStatus stream (as an agent that stops does).
    func endStatusStreams() {
        let continuations = lock.withLock { let c = statusContinuations; statusContinuations = []; return c }
        for c in continuations { c.finish() }
    }

    private func handle<Response: SwiftProtobuf.Message>(_ name: String, _ request: some SwiftProtobuf.Message) async throws -> Response {
        let handler = lock.withLock { recorded.append((name, request)); return handlers[name] }
        guard let handler else { throw RPCError(code: .unimplemented, message: "The fake agent has no \(name)") }
        return try await handler(request) as! Response
    }

    func watchStatus(request: Datasynx_Agent_V1_WatchStatusRequest, response: RPCWriter<Datasynx_Agent_V1_AgentStatus>, context: ServerContext) async throws {
        let (stream, continuation) = AsyncStream<Datasynx_Agent_V1_AgentStatus>.makeStream()
        let first = lock.withLock { recorded.append(("WatchStatus", request)); statusContinuations.append(continuation); return lastStatus }
        if let first { continuation.yield(first) }
        for await status in stream {
            try await response.write(status)
        }
    }

    func getStatus(request: Datasynx_Agent_V1_GetStatusRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_AgentStatus {
        try await handle("GetStatus", request)
    }

    func pause(request: Datasynx_Agent_V1_PauseRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_PauseResponse {
        try await handle("Pause", request)
    }

    func resume(request: Datasynx_Agent_V1_ResumeRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ResumeResponse {
        try await handle("Resume", request)
    }

    func listConflicts(request: Datasynx_Agent_V1_ListConflictsRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListConflictsResponse {
        try await handle("ListConflicts", request)
    }

    func dismissConflict(request: Datasynx_Agent_V1_DismissConflictRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_DismissConflictResponse {
        try await handle("DismissConflict", request)
    }

    func listUnsyncable(request: Datasynx_Agent_V1_ListUnsyncableRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListUnsyncableResponse {
        try await handle("ListUnsyncable", request)
    }

    func getSelectiveSync(request: Datasynx_Agent_V1_GetSelectiveSyncRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_GetSelectiveSyncResponse {
        try await handle("GetSelectiveSync", request)
    }

    func setExcluded(request: Datasynx_Agent_V1_SetExcludedRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_SetExcludedResponse {
        try await handle("SetExcluded", request)
    }

    func listLocalTrash(request: Datasynx_Agent_V1_ListLocalTrashRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListLocalTrashResponse {
        try await handle("ListLocalTrash", request)
    }

    func restoreLocalTrash(request: Datasynx_Agent_V1_RestoreLocalTrashRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RestoreLocalTrashResponse {
        try await handle("RestoreLocalTrash", request)
    }

    func confirmMassDelete(request: Datasynx_Agent_V1_ConfirmMassDeleteRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ConfirmMassDeleteResponse {
        try await handle("ConfirmMassDelete", request)
    }

    func setBandwidthLimits(request: Datasynx_Agent_V1_SetBandwidthLimitsRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_SetBandwidthLimitsResponse {
        try await handle("SetBandwidthLimits", request)
    }

    func listShares(request: Datasynx_Agent_V1_ListSharesRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListSharesResponse {
        try await handle("ListShares", request)
    }

    func acceptShare(request: Datasynx_Agent_V1_AcceptShareRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_AcceptShareResponse {
        try await handle("AcceptShare", request)
    }

    func declineShare(request: Datasynx_Agent_V1_DeclineShareRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_DeclineShareResponse {
        try await handle("DeclineShare", request)
    }

    func trustNewKeys(request: Datasynx_Agent_V1_TrustNewKeysRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_TrustNewKeysResponse {
        try await handle("TrustNewKeys", request)
    }

    func shareFolder(request: Datasynx_Agent_V1_ShareFolderRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ShareFolderResponse {
        try await handle("ShareFolder", request)
    }

    func listOwnedShares(request: Datasynx_Agent_V1_ListOwnedSharesRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListOwnedSharesResponse {
        try await handle("ListOwnedShares", request)
    }

    func revokeShare(request: Datasynx_Agent_V1_RevokeShareRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RevokeShareResponse {
        try await handle("RevokeShare", request)
    }

    func registerApp(request: Datasynx_Agent_V1_RegisterAppRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RegisterAppResponse {
        try await handle("RegisterApp", request)
    }

    func createLink(request: Datasynx_Agent_V1_CreateLinkRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_CreateLinkResponse {
        try await handle("CreateLink", request)
    }

    func listLinks(request: Datasynx_Agent_V1_ListLinksRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListLinksResponse {
        try await handle("ListLinks", request)
    }

    func updateLink(request: Datasynx_Agent_V1_UpdateLinkRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_UpdateLinkResponse {
        try await handle("UpdateLink", request)
    }

    func revokeLink(request: Datasynx_Agent_V1_RevokeLinkRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RevokeLinkResponse {
        try await handle("RevokeLink", request)
    }

    func getLinkAccessLog(request: Datasynx_Agent_V1_GetLinkAccessLogRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_GetLinkAccessLogResponse {
        try await handle("GetLinkAccessLog", request)
    }

    func getSetup(request: Datasynx_Agent_V1_GetSetupRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_Setup {
        try await handle("GetSetup", request)
    }

    func shutdown(request: Datasynx_Agent_V1_ShutdownRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ShutdownResponse {
        try await handle("Shutdown", request)
    }

    func signUp(request: Datasynx_Agent_V1_SignUpRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_SignUpResponse {
        try await handle("SignUp", request)
    }

    func confirmRecoveryKey(request: Datasynx_Agent_V1_ConfirmRecoveryKeyRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ConfirmRecoveryKeyResponse {
        try await handle("ConfirmRecoveryKey", request)
    }

    func verifyEmail(request: Datasynx_Agent_V1_VerifyEmailRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_VerifyEmailResponse {
        try await handle("VerifyEmail", request)
    }

    func signIn(request: Datasynx_Agent_V1_SignInRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_SignInResponse {
        try await handle("SignIn", request)
    }

    func completeSignIn(request: Datasynx_Agent_V1_CompleteSignInRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_SignInResponse {
        try await handle("CompleteSignIn", request)
    }

    func keepAccount(request: Datasynx_Agent_V1_KeepAccountRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_SignInResponse {
        try await handle("KeepAccount", request)
    }

    func chooseFolder(request: Datasynx_Agent_V1_ChooseFolderRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ChooseFolderResponse {
        try await handle("ChooseFolder", request)
    }

    func listRemoteFolders(request: Datasynx_Agent_V1_ListRemoteFoldersRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListRemoteFoldersResponse {
        try await handle("ListRemoteFolders", request)
    }

    func startSync(request: Datasynx_Agent_V1_StartSyncRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_StartSyncResponse {
        try await handle("StartSync", request)
    }

    func signOut(request: Datasynx_Agent_V1_SignOutRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_SignOutResponse {
        try await handle("SignOut", request)
    }

    func listActivity(request: Datasynx_Agent_V1_ListActivityRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListActivityResponse {
        try await handle("ListActivity", request)
    }

    func getPreferences(request: Datasynx_Agent_V1_GetPreferencesRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_Preferences {
        try await handle("GetPreferences", request)
    }

    func setPreferences(request: Datasynx_Agent_V1_Preferences, context: ServerContext) async throws -> Datasynx_Agent_V1_Preferences {
        try await handle("SetPreferences", request)
    }

    func moveFolder(request: Datasynx_Agent_V1_MoveFolderRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_MoveFolderResponse {
        try await handle("MoveFolder", request)
    }

    func listAccountDevices(request: Datasynx_Agent_V1_ListAccountDevicesRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListAccountDevicesResponse {
        try await handle("ListAccountDevices", request)
    }

    func renameAccountDevice(request: Datasynx_Agent_V1_RenameAccountDeviceRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RenameAccountDeviceResponse {
        try await handle("RenameAccountDevice", request)
    }

    func revokeAccountDevice(request: Datasynx_Agent_V1_RevokeAccountDeviceRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RevokeAccountDeviceResponse {
        try await handle("RevokeAccountDevice", request)
    }

    func listVersions(request: Datasynx_Agent_V1_ListVersionsRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListVersionsResponse {
        try await handle("ListVersions", request)
    }

    func restoreVersion(request: Datasynx_Agent_V1_RestoreVersionRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RestoreVersionResponse {
        try await handle("RestoreVersion", request)
    }

    func listServerTrash(request: Datasynx_Agent_V1_ListServerTrashRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListServerTrashResponse {
        try await handle("ListServerTrash", request)
    }

    func restoreFromServerTrash(request: Datasynx_Agent_V1_RestoreFromServerTrashRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RestoreFromServerTrashResponse {
        try await handle("RestoreFromServerTrash", request)
    }

    func purgeFromServerTrash(request: Datasynx_Agent_V1_PurgeFromServerTrashRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_PurgeFromServerTrashResponse {
        try await handle("PurgeFromServerTrash", request)
    }

    func getSecurity(request: Datasynx_Agent_V1_GetSecurityRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_SecurityOverview {
        try await handle("GetSecurity", request)
    }

    func changePassword(request: Datasynx_Agent_V1_ChangePasswordRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ChangePasswordResponse {
        try await handle("ChangePassword", request)
    }

    func replaceRecoveryKey(request: Datasynx_Agent_V1_ReplaceRecoveryKeyRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ReplaceRecoveryKeyResponse {
        try await handle("ReplaceRecoveryKey", request)
    }

    func deleteAccount(request: Datasynx_Agent_V1_DeleteAccountRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_DeleteAccountResponse {
        try await handle("DeleteAccount", request)
    }

    func listDeviceApprovals(request: Datasynx_Agent_V1_ListDeviceApprovalsRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListDeviceApprovalsResponse {
        try await handle("ListDeviceApprovals", request)
    }

    func approveDevice(request: Datasynx_Agent_V1_ApproveDeviceRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ApproveDeviceResponse {
        try await handle("ApproveDevice", request)
    }

    func denyDevice(request: Datasynx_Agent_V1_DenyDeviceRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_DenyDeviceResponse {
        try await handle("DenyDevice", request)
    }

    func listContacts(request: Datasynx_Agent_V1_ListContactsRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_ListContactsResponse {
        try await handle("ListContacts", request)
    }

    func markContactVerified(request: Datasynx_Agent_V1_MarkContactVerifiedRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_MarkContactVerifiedResponse {
        try await handle("MarkContactVerified", request)
    }

    func requestApproval(request: Datasynx_Agent_V1_RequestApprovalRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_RequestApprovalResponse {
        try await handle("RequestApproval", request)
    }

    func cancelApproval(request: Datasynx_Agent_V1_CancelApprovalRequest, context: ServerContext) async throws -> Datasynx_Agent_V1_CancelApprovalResponse {
        try await handle("CancelApproval", request)
    }

}
