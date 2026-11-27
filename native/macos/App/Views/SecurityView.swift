import DataSynxKit
import SwiftUI

/// Security: Password & Recovery, New Devices, Contacts (D-66).
struct SecurityView: View {
    @Bindable var model: SecurityModel
    @State private var changingPassword = false
    @State private var replacingKey = false

    var body: some View {
        Page(error: model.error, done: model.done, busy: model.busy, onDismiss: { model.error = ""; model.done = "" }) {
            switch model.tab {
            case .account: account
            case .devices: devices
            case .contacts: contacts
            }
        }
        .navigationTitle("Security")
        .toolbar {
            ToolbarItem(placement: .principal) {
                Picker("Show", selection: $model.tab) {
                    Text("Password & Recovery").tag(SecurityModel.Tab.account)
                    Text(model.approvals.isEmpty ? "New Devices" : "New Devices (\(model.approvals.count))").tag(SecurityModel.Tab.devices)
                    Text("Contacts").tag(SecurityModel.Tab.contacts)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
            }
            ToolbarItem(placement: .primaryAction) {
                if model.tab == .devices {
                    Button("Check Again", systemImage: "arrow.clockwise") { Task { await model.refreshApprovals() } }
                }
            }
        }
        .sheet(isPresented: $changingPassword) { ChangePasswordSheet(model: model) }
        .sheet(isPresented: $replacingKey) { RecoveryKeySheet(model: model) }
    }

    private var account: some View {
        Form {
            Section {
                LabeledContent {
                    Button("Change Password…") { model.error = ""; changingPassword = true }
                } label: {
                    Text("Password")
                    Text("Changing it signs out your other devices. Your files keep the same keys.")
                }
                LabeledContent {
                    Button("Make New Recovery Key…") { model.error = ""; replacingKey = true }
                } label: {
                    Text("Recovery key")
                    Text("The only way back in if you forget your password.")
                }
                LabeledContent("Two-step verification") { Text(model.mfa).foregroundStyle(.secondary) }
            } header: {
                Text(model.accountEmail)
            }
            Section("Recent security events") {
                if model.events.isEmpty {
                    Text("Nothing yet.").foregroundStyle(.secondary)
                }
                ForEach(model.events) { event in
                    LabeledContent(event.description) { Text(event.detail).foregroundStyle(.secondary) }
                }
            }
        }
        .formStyle(.grouped)
        .frame(maxWidth: 760)
        .frame(maxWidth: .infinity)
    }

    @ViewBuilder
    private var devices: some View {
        if model.approvals.isEmpty {
            ContentUnavailableView("No devices waiting", systemImage: "laptopcomputer.and.iphone",
                                   description: Text("A new device that signs in with “Use another device” appears here, for you to approve."))
        } else {
            ScrollView {
                VStack(spacing: 16) {
                    ForEach(model.approvals) { approval in
                        VStack(alignment: .leading, spacing: 12) {
                            Text("A new device is asking to join your account").font(.title3.weight(.semibold))
                            Text("\(approval.detail). Approve it only if it shows exactly these words. Otherwise, refuse.")
                                .foregroundStyle(.secondary)
                            WordGrid(words: approval.words, columns: 3)
                            HStack {
                                Spacer()
                                Button("Refuse", role: .destructive) { Task { await model.decide(approval, approve: false) } }
                                Button("They Match: Approve") { Task { await model.decide(approval, approve: true) } }
                                    .buttonStyle(.borderedProminent)
                            }
                        }
                        .padding(20)
                        .background(.background.secondary, in: RoundedRectangle(cornerRadius: 12))
                        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(.separator))
                    }
                }
                .padding(24)
                .frame(maxWidth: 760)
                .frame(maxWidth: .infinity)
            }
        }
    }

    @ViewBuilder
    private var contacts: some View {
        if model.contacts.isEmpty {
            ContentUnavailableView("Nobody yet", systemImage: "person.2",
                                   description: Text("People you share with appear here, with a safety number to compare."))
        } else {
            VStack(spacing: 0) {
                Table(model.contacts) {
                    TableColumn("Person", value: \.email)
                    TableColumn("Safety number") { Text($0.safetyNumber).font(.system(.body, design: .monospaced)).textSelection(.enabled) }
                    TableColumn("") { contact in
                        if contact.verified {
                            Label("Compared", systemImage: "checkmark.seal.fill").foregroundStyle(.green)
                        } else {
                            Button("They Match") { Task { await model.markVerified(contact) } }
                        }
                    }
                    .width(130)
                }
                Note("Compare safety numbers in person or on a call, to be sure nobody is in between.").padding(10)
            }
        }
    }
}

struct ChangePasswordSheet: View {
    @Bindable var model: SecurityModel
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("Change Password").font(.title3.weight(.semibold))
            Form {
                SecureField("Current password", text: $model.currentPassword)
                SecureField("New password", text: $model.newPassword, prompt: Text("At least 10 characters"))
                SecureField("New password again", text: $model.newPasswordAgain)
            }
            .formStyle(.columns)
            Note("Your other devices are signed out. Your files stay encrypted with the same keys; only how the keys are locked changes.")
            if !model.error.isEmpty { Text(model.error).foregroundStyle(.red).font(.callout) }
            HStack {
                Spacer()
                Button("Cancel", role: .cancel) { model.currentPassword = ""; model.newPassword = ""; model.newPasswordAgain = ""; dismiss() }
                    .keyboardShortcut(.cancelAction)
                Button("Change Password") { Task { if await model.changePassword() { dismiss() } } }
                    .keyboardShortcut(.defaultAction)
                    .disabled(model.busy)
            }
        }
        .padding(22)
        .frame(width: 440)
    }
}

struct RecoveryKeySheet: View {
    @Bindable var model: SecurityModel
    @State private var written = false
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            if model.newRecoveryKey.isEmpty {
                Text("Make a New Recovery Key").font(.title3.weight(.semibold))
                Note("The old key stops working. Enter your password to continue.")
                SecureField("Current password", text: $model.currentPassword)
                if !model.error.isEmpty { Text(model.error).foregroundStyle(.red).font(.callout) }
                HStack {
                    Spacer()
                    Button("Cancel", role: .cancel) { model.currentPassword = ""; dismiss() }.keyboardShortcut(.cancelAction)
                    Button("Make New Key") { Task { await model.replaceRecoveryKey() } }
                        .keyboardShortcut(.defaultAction)
                        .disabled(model.busy || model.currentPassword.isEmpty)
                }
            } else {
                Text("Your New Recovery Key").font(.title3.weight(.semibold))
                Note("It's the only way back in if you forget your password. Write it down and keep it somewhere safe. It won't be shown again.")
                WordGrid(words: model.newRecoveryWords, columns: 4, numbered: true)
                Toggle("I've written it down", isOn: $written)
                HStack {
                    Spacer()
                    Button("Done") { model.recoveryKeyWritten(); dismiss() }
                        .keyboardShortcut(.defaultAction)
                        .disabled(!written)
                }
            }
        }
        .padding(22)
        .frame(width: 560)
        .interactiveDismissDisabled(!model.newRecoveryKey.isEmpty)
    }
}
