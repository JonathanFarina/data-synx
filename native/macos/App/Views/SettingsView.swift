import DataSynxKit
import SwiftUI

/// Settings (⌘,): General, Account, Devices, Sync, Network. Changes apply as they're made (D-66).
struct SettingsView: View {
    let app: AppModel

    var body: some View {
        Group {
            if let settings = app.settings {
                SettingsTabs(model: settings)
            } else {
                ContentUnavailableView("Set up DataSynx first", systemImage: "gearshape",
                                       description: Text("Settings are available once you've signed in and chosen your folder."))
                    .frame(width: 520, height: 300)
            }
        }
    }
}

private struct SettingsTabs: View {
    @Bindable var model: SettingsModel

    var body: some View {
        TabView(selection: $model.tab) {
            Tab("General", systemImage: "gearshape", value: SettingsModel.Tab.general) { GeneralTab(model: model) }
            Tab("Account", systemImage: "person.crop.circle", value: SettingsModel.Tab.account) { AccountTab(model: model) }
            Tab("Devices", systemImage: "laptopcomputer", value: SettingsModel.Tab.devices) { DevicesTab(model: model) }
            Tab("Sync", systemImage: "folder", value: SettingsModel.Tab.sync) { SyncTab(model: model) }
            Tab("Network", systemImage: "network", value: SettingsModel.Tab.network) { NetworkTab(model: model) }
        }
        .frame(width: 620)
        .frame(minHeight: 420)
        .task { await model.load() }
        .safeAreaInset(edge: .bottom) {
            MessageBar(error: model.error, done: model.done) { model.error = ""; model.done = "" }
                .padding(.bottom, 8)
        }
    }
}

@MainActor
private func toggle(_ title: String, _ value: Bool, _ set: @escaping @MainActor (Bool) async -> Void) -> some View {
    Toggle(title, isOn: Binding(get: { value }, set: { new in Task { await set(new) } }))
}

private struct GeneralTab: View {
    let model: SettingsModel

    var body: some View {
        Form {
            Section {
                toggle("Open DataSynx when I log in", model.startAtLogin, model.setStartAtLogin)
                toggle("Pause syncing on battery power", model.pauseOnBattery, model.setPauseOnBattery)
                    .disabled(!model.batterySupported && !model.pauseOnBattery)
                VStack(alignment: .leading, spacing: 4) {
                    toggle("Pause syncing on a metered connection", model.pauseOnMetered, model.setPauseOnMetered)
                    if !model.meteredSupported {
                        Note("This Mac can't tell when its connection is metered yet.")
                    }
                }
                LabeledContent("Finder badges and menu") {
                    Button("Extensions Settings…") {
                        if let url = URL(string: "x-apple.systempreferences:com.apple.ExtensionsPreferences") { NSWorkspace.shared.open(url) }
                    }
                }
            }
            UpdatesSection(updates: Updates.shared)
            Section {
                toggle("Send crash reports and usage counts", model.shareDiagnostics, model.setShareDiagnostics)
            } footer: {
                Note("Off unless you turn it on. Only the app's version, your system's version, how many files synced, and where in DataSynx's code a crash happened. Never file names, folder names, contents or your account.")
            }
        }
        .formStyle(.grouped)
    }
}

/// Settings › General › Updates (F-8.13; the layout Jon approved).
private struct UpdatesSection: View {
    let updates: Updates

    var body: some View {
        Section("Updates") {
            if updates.available {
                Toggle("Check for updates automatically", isOn: Binding(get: { updates.automaticallyChecks }, set: { updates.setAutomaticallyChecks($0) }))
                Toggle("Download and install automatically", isOn: Binding(get: { updates.automaticallyDownloads }, set: { updates.setAutomaticallyDownloads($0) }))
                    .disabled(!updates.automaticallyChecks)
                LabeledContent("Last checked") {
                    HStack {
                        Text(updates.lastCheck.map { $0.formatted(.relative(presentation: .named)) } ?? "Never")
                            .foregroundStyle(.secondary)
                        Button("Check for Updates…") { updates.check() }
                            .disabled(!updates.canCheck)
                    }
                }
            } else {
                Note("This copy of DataSynx was built without an update feed, so it doesn't look for updates. Releases do.")
            }
        }
    }
}

private struct AccountTab: View {
    let model: SettingsModel
    @State private var confirmingSignOut = false
    @State private var deleting = false

    var body: some View {
        Form {
            Section {
                LabeledContent("Email", value: model.accountEmail)
                LabeledContent("Server", value: model.server)
                LabeledContent("Password and recovery key") { Text("In the main window, under Security.").foregroundStyle(.secondary) }
            }
            Section {
                LabeledContent {
                    Button("Sign Out…", role: .destructive) { confirmingSignOut = true }
                } label: {
                    Text("Sign out of this Mac")
                    Text("Your files stay in your DataSynx folder. They stop syncing until you sign in again.")
                }
            }
            Section {
                LabeledContent {
                    Button("Delete Account…", role: .destructive) {
                        deleting = true
                        Task { await model.prepareDeletion() }
                    }
                } label: {
                    Text("Delete your DataSynx account")
                    Text("Deletes your files from your account and ends your shares and links, after 7 days in which you can change your mind. Files on your computers stay.")
                }
            }
        }
        .formStyle(.grouped)
        .confirmationDialog("Sign out of DataSynx on this Mac?", isPresented: $confirmingSignOut) {
            Button("Sign Out", role: .destructive) { Task { await model.signOut() } }
        }
        .sheet(isPresented: $deleting) { DeleteAccountSheet(model: model, isPresented: $deleting) }
    }
}

/// Deleting the account (F-3.9), as approved: what happens, a box to tick, then the password (and code).
private struct DeleteAccountSheet: View {
    @Bindable var model: SettingsModel
    @Binding var isPresented: Bool
    @State private var understood = false
    @State private var confirming = false

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            if let preview = model.deletionPreview {
                if confirming { confirm(preview) } else { explain(preview) }
            } else if !model.error.isEmpty {
                Text(model.error).foregroundStyle(.red)
                HStack { Spacer(); Button("Close") { isPresented = false }.keyboardShortcut(.cancelAction) }
            } else {
                ProgressView().frame(maxWidth: .infinity)
            }
        }
        .padding(22)
        .frame(width: 500)
    }

    private func explain(_ p: DeletionPreview) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Delete your DataSynx account?").font(.title3.weight(.bold))
            VStack(alignment: .leading, spacing: 4) {
                Text("On \(Format.longDay(p.deletesOn)), 7 days from now:").fontWeight(.semibold)
                bullet(Text("Your files, with their versions and trash, are deleted from your account. ") + Text("They can't be recovered.").bold())
                bullet(Text(sharesAndLinks(p)))
                bullet(Text("Folders other people share with you stay theirs."))
            }
            VStack(alignment: .leading, spacing: 4) {
                Text("Straight away:").fontWeight(.semibold)
                bullet(Text("DataSynx signs out on \(p.devices == 1 ? "this Mac" : "all \(p.devices) of your devices")."))
                bullet(Text("Your shares and links are paused. Sign in before \(Format.longDay(p.deletesOn)) and choose Keep My Account to put everything back."))
            }
            Text("The files on this Mac and your other computers stay where they are.").foregroundStyle(.secondary)
            Toggle(isOn: $understood) {
                Text("I understand my files in DataSynx can't be recovered after \(Format.longDay(p.deletesOn)).")
            }
            .toggleStyle(.checkbox)
            .padding(10)
            .background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 8))
            HStack {
                Spacer()
                Button("Cancel") { isPresented = false }.keyboardShortcut(.cancelAction)
                Button("Continue…") { model.error = ""; confirming = true }
                    .keyboardShortcut(.defaultAction)
                    .disabled(!understood)
            }
        }
    }

    private func confirm(_ p: DeletionPreview) -> some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Confirm it's you").font(.title3.weight(.bold))
            Text(p.twoStep
                 ? "Deleting your account needs your password and a code from your authenticator app (or a backup code)."
                 : "Deleting your account needs your password.")
                .foregroundStyle(.secondary)
            Form {
                SecureField("Password", text: $model.deletionPassword).textContentType(.password)
                if p.twoStep {
                    TextField("Two-step code", text: $model.deletionCode, prompt: Text("123456"))
                }
            }
            if !model.error.isEmpty { Text(model.error).foregroundStyle(.red) }
            HStack {
                Button("Back") { confirming = false }
                Spacer()
                Button("Cancel") { isPresented = false }.keyboardShortcut(.cancelAction)
                Button("Delete Account", role: .destructive) {
                    Task {
                        if await model.deleteAccount() { isPresented = false }
                    }
                }
                .keyboardShortcut(.defaultAction)
                .disabled(model.busy || model.deletionPassword.isEmpty)
            }
        }
    }

    private func sharesAndLinks(_ p: DeletionPreview) -> String {
        switch (p.shares, p.links) {
        case (0, 0): return "Nothing you share is affected: you don't share anything."
        case (_, 0): return "The \(Format.count(p.shares, "share", "shares")) you've made end."
        case (0, _): return "Your \(Format.count(p.links, "link", "links")) stop working."
        default: return "The \(Format.count(p.shares, "share", "shares")) you've made end, and your \(Format.count(p.links, "link", "links")) stop working."
        }
    }

    private func bullet(_ text: Text) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 6) {
            Text("•").accessibilityHidden(true)
            text.fixedSize(horizontal: false, vertical: true)
        }
    }
}

private struct DevicesTab: View {
    let model: SettingsModel
    @State private var renaming: DeviceRow?
    @State private var newName = ""
    @State private var revoking: DeviceRow?

    var body: some View {
        Form {
            Section {
                ForEach(model.devices) { device in
                    LabeledContent {
                        HStack {
                            Button("Rename…") { newName = device.name; renaming = device }
                            if !device.current {
                                Button("Revoke…", role: .destructive) { revoking = device }
                            }
                        }
                    } label: {
                        Text(device.name)
                        Text(device.seen)
                    }
                }
            } footer: {
                Note("Revoking a device stops it syncing at once; it needs approving again to come back. Device names are encrypted: the server can't read them.")
            }
        }
        .formStyle(.grouped)
        .alert("Rename \(renaming?.name ?? "")", isPresented: Binding(get: { renaming != nil }, set: { if !$0 { renaming = nil } }), presenting: renaming) { device in
            TextField("Name", text: $newName)
            Button("Rename") { Task { await model.rename(device, to: newName) } }
            Button("Cancel", role: .cancel) {}
        }
        .confirmationDialog("Revoke \(revoking?.name ?? "")?", isPresented: Binding(get: { revoking != nil }, set: { if !$0 { revoking = nil } }), presenting: revoking) { device in
            Button("Revoke", role: .destructive) { Task { await model.revoke(device) } }
        } message: { _ in
            Text("It stops syncing at once.")
        }
    }
}

private struct SyncTab: View {
    @Bindable var model: SettingsModel
    @FocusState private var editingPatterns: Bool

    var body: some View {
        Form {
            Section {
                LabeledContent("DataSynx folder") {
                    HStack {
                        Text(model.folder).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                        Button("Move…") {
                            let parent = URL(filePath: model.folder).deletingLastPathComponent().path(percentEncoded: false)
                            if let picked = Panels.chooseFolder(startingIn: parent, prompt: "Move Here") {
                                Task { await model.moveFolder(into: picked) }
                            }
                        }
                    }
                }
            }
            Section {
                ForEach(model.remoteFolders) { FolderTreeRow(node: $0) }
            } header: {
                Text("Folders on this Mac")
            } footer: {
                Note("Unticked folders stay in your account but aren't kept on this Mac.")
            }
            Section {
                TextEditor(text: $model.ignorePatterns)
                    .font(.system(.body, design: .monospaced))
                    .frame(height: 70)
                    .focused($editingPatterns)
                    .onChange(of: editingPatterns) { _, editing in
                        if !editing { Task { await model.commitIgnorePatterns() } }
                    }
                    .accessibilityLabel("Never sync these names")
            } header: {
                Text("Never sync these names")
            } footer: {
                Note("One per line, like *.log or node_modules. .DS_Store and other system files are always skipped.")
            }
        }
        .formStyle(.grouped)
    }
}

private struct NetworkTab: View {
    @Bindable var model: SettingsModel
    @State private var upload = ""
    @State private var download = ""

    var body: some View {
        Form {
            Section("Speed") {
                limitRow("Upload", value: model.uploadLimit, text: $upload, set: model.setUploadLimit)
                limitRow("Download", value: model.downloadLimit, text: $download, set: model.setDownloadLimit)
            }
            Section {
                Picker("Proxy", selection: Binding(get: { model.proxy }, set: { mode in Task { await model.setProxy(mode) } })) {
                    Text("Use the system's settings").tag(SettingsModel.Proxy.system)
                    Text("No proxy").tag(SettingsModel.Proxy.none)
                    Text("This proxy:").tag(SettingsModel.Proxy.manual)
                }
                .pickerStyle(.radioGroup)
                if model.proxy == .manual {
                    TextField("Proxy address", text: $model.proxyURL, prompt: Text("http://proxy.example.com:8080"))
                        .onSubmit { Task { await model.commitProxyURL() } }
                }
            } footer: {
                Note("Changes apply as soon as you make them.")
            }
        }
        .formStyle(.grouped)
        .onAppear {
            upload = model.uploadLimit.map { $0.formatted() } ?? ""
            download = model.downloadLimit.map { $0.formatted() } ?? ""
        }
    }

    private func limitRow(_ title: String, value: Double?, text: Binding<String>, set: @escaping @MainActor (Double?) async -> Void) -> some View {
        LabeledContent(title) {
            HStack {
                Picker(title, selection: Binding(get: { value != nil }, set: { limited in
                    Task { await set(limited ? (Double(text.wrappedValue) ?? 10) : nil) }
                    if limited && text.wrappedValue.isEmpty { text.wrappedValue = "10" }
                })) {
                    Text("No limit").tag(false)
                    Text("Limit to").tag(true)
                }
                .labelsHidden()
                .fixedSize()
                if value != nil {
                    TextField("MB/s", text: text)
                        .frame(width: 64)
                        .multilineTextAlignment(.trailing)
                        .labelsHidden()
                        .onSubmit { Task { await set(Double(text.wrappedValue.replacingOccurrences(of: ",", with: "."))) } }
                    Text("MB/s").foregroundStyle(.secondary)
                }
            }
        }
    }
}
