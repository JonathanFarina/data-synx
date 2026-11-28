import AppKit
import DataSynxKit
import SwiftUI

/// First run (D-66): welcome; sign in (two-step code, or approval from another device) or create an account (recovery
/// key, three words checked, email confirmed); then the folder and what syncs.
struct OnboardingView: View {
    @Bindable var model: OnboardingModel

    var body: some View {
        VStack(spacing: 0) {
            progress.padding(.top, 14)
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    step
                    if !model.error.isEmpty {
                        Label(model.error, systemImage: "exclamationmark.triangle.fill")
                            .foregroundStyle(.orange)
                            .textSelection(.enabled)
                    }
                }
                .frame(width: model.step == .recoveryKey ? 520 : 420, alignment: .leading)
                .padding(40)
                .frame(maxWidth: .infinity)
            }
            .disabled(model.busy)
        }
        .frame(minWidth: 640, minHeight: 560)
        .overlay(alignment: .topTrailing) {
            if model.busy { ProgressView().controlSize(.small).padding(14) }
        }
    }

    private var phase: Int {
        switch model.step {
        case .welcome: return 0
        case .signIn, .mfa, .keepAccount, .leftToDelete, .waitingApproval, .signUp: return 1
        case .recoveryKey, .confirmRecoveryKey, .verifyEmail: return 2
        case .folder, .selection: return 3
        case .finished: return 4
        }
    }

    private var progress: some View {
        HStack(spacing: 6) {
            ForEach(0..<5) { i in
                Capsule().fill(i <= phase ? Color.accentColor : Color.secondary.opacity(0.25)).frame(width: 22, height: 4)
            }
        }
        .accessibilityElement()
        .accessibilityLabel("Step \(phase + 1) of 5")
    }

    @ViewBuilder
    private var step: some View {
        switch model.step {
        case .welcome: welcome
        case .signIn: signIn
        case .mfa: mfa
        case .keepAccount: keepAccount
        case .leftToDelete: leftToDelete
        case .waitingApproval: approval
        case .signUp: signUp
        case .recoveryKey: recoveryKey
        case .confirmRecoveryKey: confirmKey
        case .verifyEmail: verifyEmail
        case .folder: folder
        case .selection: selection
        case .finished: finished
        }
    }

    private func title(_ text: String) -> some View {
        Text(text).font(.largeTitle.weight(.bold)).padding(.bottom, 2)
    }

    private var welcome: some View {
        VStack(spacing: 16) {
            Image(nsImage: NSApp.applicationIconImage).resizable().frame(width: 96, height: 96).accessibilityHidden(true)
            title("Welcome to DataSynx")
            Text("Your files are encrypted on this Mac before they go anywhere. Only your devices, and the people you share with, can read them.")
                .multilineTextAlignment(.center).foregroundStyle(.secondary)
            if let deletesOn = model.accountDeletedOn {
                // Just deleted from Settings (F-3.9): when, and how to change their mind.
                VStack(alignment: .leading, spacing: 6) {
                    Label("Your account will be deleted on \(Format.longDay(deletesOn))", systemImage: "calendar").fontWeight(.semibold)
                    Text("DataSynx has signed out on all your devices and emailed you the details. Changed your mind? Sign in before then and choose Keep My Account. Your files are still in your DataSynx folder on this Mac.")
                        .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
                .padding(12)
                .frame(maxWidth: 440, alignment: .leading)
                .background(.background.secondary, in: RoundedRectangle(cornerRadius: 10))
                .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
            }
            HStack {
                Button("Create Account") { model.showSignUp() }
                Button("Sign In") { model.showSignIn() }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
            .controlSize(.large)
            .padding(.top, 8)
        }
        .frame(maxWidth: .infinity)
    }

    private var signIn: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Sign in")
            Form {
                TextField("Server", text: $model.server, prompt: Text("https://datasynx.example.com"))
                TextField("Email", text: $model.email, prompt: Text("name@example.com")).textContentType(.username)
                SecureField("Password", text: $model.password).textContentType(.password)
                TextField("This Mac's name", text: $model.deviceName)
            }
            .formStyle(.columns)
            Note("Your Mac's name is shown in your list of devices. It's encrypted, so the server can't read it.")
            HStack {
                Button("Use Another Device Instead…") { Task { await model.useAnotherDevice() } }.buttonStyle(.link)
                Spacer()
                Button("Back") { model.back() }
                Button("Sign In") { Task { await model.signIn() } }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
            .padding(.top, 6)
        }
    }

    private var mfa: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Two-step verification")
            Text(model.useBackupCode ? "Enter one of your backup codes." : "Enter the 6-digit code from your authenticator app.").foregroundStyle(.secondary)
            TextField(model.useBackupCode ? "Backup code" : "Code", text: $model.code, prompt: Text(model.useBackupCode ? "xxxx-xxxx" : "000000"))
                .font(.system(size: 22, design: .monospaced))
                .multilineTextAlignment(.center)
                .textContentType(.oneTimeCode)
            HStack {
                Toggle("Use a backup code instead", isOn: $model.useBackupCode).toggleStyle(.checkbox)
                Spacer()
                Button("Back") { model.back() }
                Button("Verify") { Task { await model.completeSignIn() } }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
        }
    }

    /// Signing in to an account waiting to be deleted (F-3.9): keep it, or carry on deleting.
    private var keepAccount: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .top, spacing: 12) {
                Image(systemName: "clock").font(.system(size: 30)).foregroundStyle(.orange).accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 6) {
                    Text("This account is set to be deleted on \(model.deletionDate.map(Format.longDay) ?? "")").font(.title2.weight(.bold))
                        .fixedSize(horizontal: false, vertical: true)
                    if let date = model.deletionDate {
                        Text(daysLeft(date)).foregroundStyle(.secondary)
                    }
                }
            }
            VStack(alignment: .leading, spacing: 0) {
                (Text("Keep My Account").bold() + Text(" cancels the deletion. Your files stay, and your shares and links work again."))
                    .padding(12).frame(maxWidth: .infinity, alignment: .leading)
                Divider()
                (Text("Continue Deleting").bold() + Text(" signs you out again. On that day your files are deleted for good."))
                    .padding(12).frame(maxWidth: .infinity, alignment: .leading)
            }
            .background(.background.secondary, in: RoundedRectangle(cornerRadius: 10))
            .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
            HStack {
                Spacer()
                Button("Continue Deleting") { Task { await model.leaveAccount() } }
                Button("Keep My Account") { Task { await model.keepAccount() } }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
        }
    }

    private func daysLeft(_ date: Date) -> String {
        let days = max(0, Int(ceil(date.timeIntervalSinceNow / 86_400)))
        return days == 1 ? "1 day is left to change your mind." : "\(days) days are left to change your mind."
    }

    private var leftToDelete: some View {
        VStack(spacing: 12) {
            Text("Your account will be deleted on \(model.deletionDate.map(Format.longDay) ?? "")").font(.title2.weight(.bold)).multilineTextAlignment(.center)
            Text("You're signed out. Your files are still in your DataSynx folder on this Mac.").foregroundStyle(.secondary).multilineTextAlignment(.center)
            HStack {
                Button("Back") { model.back() }
                Button("Quit DataSynx") { NSApp.terminate(nil) }
            }
            .padding(.top, 6)
        }
        .frame(maxWidth: .infinity)
    }

    private var approval: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Approve from another device")
            Text("On a Mac that's already signed in, open DataSynx, then Security, then New Devices. Approve this Mac only if it shows these same words:")
                .foregroundStyle(.secondary)
            WordGrid(words: model.approvalWords, columns: 3)
            HStack(spacing: 8) {
                ProgressView().controlSize(.small)
                Text("Waiting for the other device…").foregroundStyle(.secondary)
                Spacer()
                Button("Cancel") { Task { await model.cancelApproval() } }
            }
        }
    }

    private var signUp: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Create your account")
            Form {
                TextField("Server", text: $model.server, prompt: Text("https://datasynx.example.com"))
                TextField("Email", text: $model.email, prompt: Text("name@example.com")).textContentType(.username)
                SecureField("Password", text: $model.password).textContentType(.newPassword)
                SecureField("Password again", text: $model.passwordAgain).textContentType(.newPassword)
            }
            .formStyle(.columns)
            Note("Your password never leaves this Mac, and nobody can reset it for you. If you forget it, only your recovery key gets you back in.")
            HStack {
                Spacer()
                Button("Back") { model.back() }
                Button("Create Account") { Task { await model.signUp() } }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
            .padding(.top, 6)
        }
    }

    private var recoveryKey: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Your recovery key")
            Text("Write these \(model.recoveryWords.count) words down, in order, and keep them somewhere safe. They're shown only now. If you forget your password, they're the only way back into your files. We can't help, because we never see them.")
                .foregroundStyle(.secondary)
            WordGrid(words: model.recoveryWords, columns: 4, numbered: true)
            Toggle("I've written down my recovery key", isOn: $model.recoveryKeySaved).toggleStyle(.checkbox)
            HStack {
                Button("Print…") { RecoveryKeyPrinter.print(model.recoveryWords) }
                Spacer()
                Button("Continue") { model.recoveryKeyWritten() }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
        }
    }

    private var confirmKey: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Check your recovery key")
            Text("To be sure it's written down correctly, type these words from it.").foregroundStyle(.secondary)
            Form {
                ForEach(model.wordChecks, id: \.self) { position in
                    TextField("Word \(position)", text: Binding(get: { model.wordAnswers[position] ?? "" }, set: { model.wordAnswers[position] = $0 }))
                        .autocorrectionDisabled()
                }
            }
            .formStyle(.columns)
            HStack {
                Button("Show the Key Again") { model.showRecoveryKeyAgain() }
                Spacer()
                Button("Check") { Task { await model.confirmRecoveryKey() } }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
        }
    }

    private var verifyEmail: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Confirm your email")
            Text("We sent a link to \(model.email). Paste it here, or open it in your browser and then sign in.").foregroundStyle(.secondary)
            TextField("Link from the email", text: $model.verificationLink, prompt: Text("https://…/verify-email#…"))
            HStack {
                Button("I Opened the Link: Sign In") { model.showSignIn() }
                Spacer()
                Button("Confirm") { Task { await model.verifyEmail() } }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
        }
    }

    private var folder: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Where should your files live?")
            HStack(spacing: 12) {
                Image(systemName: "folder.fill").font(.largeTitle).foregroundStyle(.blue.opacity(0.7))
                VStack(alignment: .leading) {
                    Text(URL(filePath: model.folder).lastPathComponent).fontWeight(.semibold)
                    Text(model.folder).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                }
                Spacer()
                Button("Change…") {
                    let parent = URL(filePath: model.folder).deletingLastPathComponent().path(percentEncoded: false)
                    if let picked = Panels.chooseFolder(startingIn: parent) { model.folder = picked }
                }
            }
            .padding(14)
            .background(.background.secondary, in: RoundedRectangle(cornerRadius: 10))
            .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
            Note("Its files are badged in Finder to show what's synced.")
            HStack {
                Spacer()
                Button("Continue") { Task { await model.useFolder() } }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
        }
    }

    private var selection: some View {
        VStack(alignment: .leading, spacing: 14) {
            title("Choose what to sync")
            Text("Unticked folders stay in your account but aren't downloaded to this Mac. You can change this later in Settings.")
                .foregroundStyle(.secondary)
            if !model.folderNote.isEmpty { Note(model.folderNote) }
            List {
                if model.remoteFolders.isEmpty {
                    Text("Your account has no folders yet.").foregroundStyle(.secondary)
                }
                ForEach(model.remoteFolders) { FolderTreeRow(node: $0) }
            }
            .frame(minHeight: 200)
            .clipShape(RoundedRectangle(cornerRadius: 8))
            HStack {
                Spacer()
                Button("Start Syncing") { Task { await model.startSync() } }.buttonStyle(.borderedProminent).keyboardShortcut(.defaultAction)
            }
        }
    }

    private var finished: some View {
        VStack(spacing: 14) {
            Image(systemName: "checkmark.circle.fill").font(.system(size: 56)).foregroundStyle(.green)
            title("You're all set")
            Text("DataSynx is syncing your folder. It lives in the menu bar: click its icon any time to see what's happening.")
                .multilineTextAlignment(.center).foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity)
    }
}

/// Prints the recovery key (onboarding's "Print…"): a plain page, straight to the print dialog, never to a file.
@MainActor
enum RecoveryKeyPrinter {
    static func print(_ words: [String]) {
        let lines = words.enumerated().map { "\($0.offset + 1). \($0.element)" }
        let text = "DataSynx recovery key\n\nKeep this somewhere safe. It's the only way back into your files if you forget your password.\n\n" + lines.joined(separator: "\n")
        let view = NSTextView(frame: NSRect(x: 0, y: 0, width: 468, height: 648))
        view.string = text
        view.font = .monospacedSystemFont(ofSize: 12, weight: .regular)
        let operation = NSPrintOperation(view: view)
        operation.showsPrintPanel = true
        operation.run()
    }
}
