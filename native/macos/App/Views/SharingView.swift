import DataSynxKit
import SwiftUI

/// Sharing: Shared with Me (invitations first), Shared by Me, and Links (D-66).
struct SharingView: View {
    @Bindable var model: SharingModel
    let desktop: any Desktop
    @State private var acceptNames: [Data: String] = [:]
    @State private var revoking: OwnedShareRow?
    @State private var leaving: ReceivedShareRow?
    @State private var trusting: ReceivedShareRow?
    @State private var accessLogFor: LinkRow?

    var body: some View {
        Page(error: model.error, done: model.done, busy: model.busy, onDismiss: { model.error = ""; model.done = "" }) {
            switch model.tab {
            case .withMe: withMe
            case .byMe: byMe
            case .links: links
            }
        }
        .navigationTitle("Sharing")
        .toolbar {
            ToolbarItem(placement: .principal) {
                Picker("Show", selection: $model.tab) {
                    Text("Shared with Me").tag(SharingModel.Tab.withMe)
                    Text("Shared by Me").tag(SharingModel.Tab.byMe)
                    Text("Links").tag(SharingModel.Tab.links)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
            }
            ToolbarItem(placement: .primaryAction) {
                switch model.tab {
                case .byMe: Button("Share Folder…", systemImage: "person.badge.plus") { model.prepareShare() }
                case .links: Button("New Link…", systemImage: "link.badge.plus") { model.prepareLink() }
                case .withMe: EmptyView()
                }
            }
        }
        .sheet(isPresented: $model.shareSheetShown) { ShareSheet(model: model) }
        .sheet(isPresented: $model.linkSheetShown) { LinkSheet(model: model, desktop: desktop) }
        .sheet(item: $accessLogFor) { link in AccessLogSheet(model: model, link: link) }
        .confirmationDialog("Stop sharing with \(revoking?.recipient ?? "")?", isPresented: Binding(get: { revoking != nil }, set: { if !$0 { revoking = nil } }), presenting: revoking) { share in
            Button("Stop Sharing", role: .destructive) { Task { await model.revoke(share) } }
        } message: { _ in
            Text("They stop getting changes at once. If they could edit, the folder gets a new key, so links to it need making again.")
        }
        .confirmationDialog("Leave this share?", isPresented: Binding(get: { leaving != nil }, set: { if !$0 { leaving = nil } }), presenting: leaving) { share in
            Button("Leave", role: .destructive) { Task { await model.decline(share, leaving: true) } }
        } message: { _ in
            Text("Its folder is removed from this Mac. The owner's copy is untouched.")
        }
        .alert("Compare safety numbers", isPresented: Binding(get: { trusting != nil }, set: { if !$0 { trusting = nil } }), presenting: trusting) { share in
            Button("They Match: Trust the New Keys") { Task { await model.trustNewKeys(share) } }
            Button("Cancel", role: .cancel) {}
        } message: { share in
            Text("\(share.granter)'s keys changed since this Mac last saw them. Compare this number with theirs, in person or on a call, before trusting the new keys:\n\n\(share.safetyNumber)")
        }
    }

    // MARK: Shared with Me

    private var withMe: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                if !model.invitations.isEmpty {
                    Text("Invitations").font(.headline)
                    ForEach(model.invitations) { invitation in
                        invitationCard(invitation)
                    }
                }
                Text("Shared with me").font(.headline)
                if model.sharedWithMe.isEmpty {
                    Text("Nothing is shared with you yet.").foregroundStyle(.secondary)
                } else {
                    VStack(spacing: 0) {
                        ForEach(model.sharedWithMe) { share in
                            receivedRow(share)
                            if share.id != model.sharedWithMe.last?.id { Divider() }
                        }
                    }
                    .background(.background.secondary, in: RoundedRectangle(cornerRadius: 10))
                    .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
                }
            }
            .padding(24)
        }
    }

    private func invitationCard(_ invitation: ReceivedShareRow) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .top, spacing: 12) {
                Text(String(invitation.granter.prefix(1)).uppercased())
                    .font(.headline).foregroundStyle(.white)
                    .frame(width: 36, height: 36).background(.purple, in: Circle())
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 3) {
                    Text(invitation.title).fontWeight(.semibold)
                    Text([invitation.access, invitation.detail].filter { !$0.isEmpty }.joined(separator: " · "))
                        .font(.callout).foregroundStyle(.secondary)
                }
                Spacer()
            }
            if invitation.keysChanged {
                Label("Their keys changed since this Mac last saw them. Compare safety numbers before accepting: \(invitation.safetyNumber)", systemImage: "exclamationmark.shield")
                    .foregroundStyle(.orange).font(.callout)
            } else if !invitation.safetyNumber.isEmpty {
                Text("Safety number (compare it with theirs): \(invitation.safetyNumber)").font(.callout.monospaced()).foregroundStyle(.secondary).textSelection(.enabled)
            }
            HStack {
                TextField("Name in Shared with Me (optional)", text: Binding(get: { acceptNames[invitation.id] ?? "" }, set: { acceptNames[invitation.id] = $0 }))
                    .frame(maxWidth: 280)
                Spacer()
                if invitation.keysChanged {
                    Button("Compare Keys…") { trusting = invitation }
                }
                Button("Decline") { Task { await model.decline(invitation, leaving: false) } }
                Button("Accept") { Task { await model.accept(invitation, name: acceptNames[invitation.id] ?? "") } }
                    .buttonStyle(.borderedProminent)
                    .disabled(invitation.keysChanged)
            }
        }
        .padding(16)
        .background(.background.secondary, in: RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
    }

    private func receivedRow(_ share: ReceivedShareRow) -> some View {
        HStack(alignment: share.leaving.isEmpty ? .center : .top, spacing: 12) {
            Image(systemName: "folder.fill").foregroundStyle(.blue.opacity(0.7))
            VStack(alignment: .leading, spacing: 6) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(share.mountPath.isEmpty ? share.title : share.mountPath).fontWeight(.medium)
                    Text([share.owner, share.access, share.detail].filter { !$0.isEmpty }.joined(separator: " · ")).font(.caption).foregroundStyle(.secondary)
                }
                if !share.leaving.isEmpty {
                    // The owner is deleting their account (F-3.9): paused here, ending on the date.
                    Label(share.leaving, systemImage: "clock")
                        .font(.callout)
                        .foregroundStyle(Color(red: 0.36, green: 0.2, blue: 0))
                        .padding(.horizontal, 10).padding(.vertical, 8)
                        .background(Color(red: 1, green: 0.96, blue: 0.9), in: RoundedRectangle(cornerRadius: 8))
                        .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(Color(red: 0.95, green: 0.83, blue: 0.65)))
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            Spacer()
            Text(share.status).foregroundStyle(share.keysChanged ? .orange : .secondary)
            if share.keysChanged {
                Button("Compare Keys…") { trusting = share }
            } else if let path = model.fullPath(of: share) {
                Button("Open") { desktop.open(path: path) }
            }
            Button("Leave…") { leaving = share }
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
    }

    // MARK: Shared by Me

    private var byMe: some View {
        Group {
            if model.sharedByMe.isEmpty {
                ContentUnavailableView {
                    Label("You haven't shared anything", systemImage: "person.2")
                } description: {
                    Text("Share a folder with someone: it's encrypted to their keys on this Mac.")
                } actions: {
                    Button("Share Folder…") { model.prepareShare() }
                }
            } else {
                Table(model.sharedByMe) {
                    TableColumn("Folder") { Label($0.path, systemImage: "folder.fill").labelStyle(.titleAndIcon) }
                    TableColumn("With", value: \.recipient)
                    TableColumn("Access", value: \.access).width(80)
                    TableColumn("Details", value: \.detail)
                    TableColumn("") { share in
                        Button("Stop Sharing…") { revoking = share }
                    }
                    .width(120)
                }
            }
        }
    }

    // MARK: Links

    private var links: some View {
        VStack(spacing: 0) {
            if model.links.isEmpty {
                ContentUnavailableView {
                    Label("No links", systemImage: "link")
                } description: {
                    Text("A link opens a file or folder in any browser. The key is in the link itself, so the server can't open what it points to.")
                } actions: {
                    Button("New Link…") { model.prepareLink() }
                }
            } else {
                Table(model.links) {
                    TableColumn("Item") { link in
                        VStack(alignment: .leading, spacing: 2) {
                            Label(link.name, systemImage: link.folder ? "folder" : "doc")
                            if !link.problem.isEmpty { Text(link.problem).font(.caption).foregroundStyle(.orange) }
                        }
                    }
                    TableColumn("Expires", value: \.expires).width(100)
                    TableColumn("Protection", value: \.protection).width(150)
                    TableColumn("Opened", value: \.opened).width(80)
                    TableColumn("") { link in
                        HStack {
                            Button("Copy Link") { desktop.copy(link.url); model.done = "Link copied." }
                                .disabled(link.url.isEmpty)
                            Menu {
                                Button("Who Opened It…") { accessLogFor = link }
                                Button(link.downloadOnly ? "Allow Previews" : "Make Download-Only") {
                                    Task { await model.setDownloadOnly(link, !link.downloadOnly) }
                                }
                                Divider()
                                Button("Revoke", role: .destructive) { Task { await model.revoke(link) } }
                            } label: {
                                Image(systemName: "ellipsis.circle")
                            }
                            .menuStyle(.borderlessButton)
                            .menuIndicator(.hidden)
                            .fixedSize()
                            .accessibilityLabel("More")
                        }
                    }
                    .width(150)
                }
                Note("Links made on another device are listed without their address: only that device has the key.")
                    .padding(10)
            }
        }
    }
}

struct ShareSheet: View {
    @Bindable var model: SharingModel

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("Share a Folder").font(.title3.weight(.semibold))
            Form {
                LabeledContent("Folder") {
                    HStack {
                        TextField("Folder", text: $model.sharePath, prompt: Text("Projects/Plans")).labelsHidden()
                        Button("Choose…") {
                            if let picked = Panels.chooseFolder(startingIn: model.syncRoot) { model.picked(picked, forLink: false) }
                        }
                    }
                }
                TextField("Their email address", text: $model.shareEmail, prompt: Text("name@example.com"))
                Picker("They can", selection: $model.shareCanEdit) {
                    Text("View").tag(false)
                    Text("Edit").tag(true)
                }
                .pickerStyle(.segmented)
                Toggle("Let them share it with others", isOn: $model.shareCanReshare)
                Picker("Expires", selection: $model.shareExpiry) {
                    ForEach(Expiry.allCases) { Text($0.label).tag($0) }
                }
            }
            .formStyle(.columns)
            Label("The folder's key is sealed to their keys on this Mac. If they don't have an account yet, they get an email invitation.", systemImage: "lock")
                .font(.callout).foregroundStyle(.secondary)
            if !model.error.isEmpty { Text(model.error).foregroundStyle(.red).font(.callout) }
            HStack {
                Spacer()
                Button("Cancel", role: .cancel) { model.shareSheetShown = false }.keyboardShortcut(.cancelAction)
                Button("Share") { Task { await model.share() } }
                    .keyboardShortcut(.defaultAction)
                    .disabled(model.busy)
            }
        }
        .padding(22)
        .frame(width: 480)
    }
}

struct LinkSheet: View {
    @Bindable var model: SharingModel
    let desktop: any Desktop

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            Text("New Link").font(.title3.weight(.semibold))
            if model.newLinkURL.isEmpty {
                Form {
                    LabeledContent("File or folder") {
                        HStack {
                            TextField("File or folder", text: $model.linkPath, prompt: Text("Docs/report.pdf")).labelsHidden()
                            Button("Choose…") {
                                if let picked = Panels.chooseItem(startingIn: model.syncRoot) { model.picked(picked, forLink: true) }
                            }
                        }
                    }
                    Picker("Expires", selection: $model.linkExpiry) {
                        ForEach(Expiry.allCases) { Text($0.label).tag($0) }
                    }
                    SecureField("Password", text: $model.linkPassword, prompt: Text("Optional, at least 8 characters"))
                    Toggle("Download only (no preview in the browser)", isOn: $model.linkDownloadOnly)
                }
                .formStyle(.columns)
                Label("The key is in the link itself. The server can't open what it points to; anyone with the link (and its password) can.", systemImage: "lock")
                    .font(.callout).foregroundStyle(.secondary)
                if !model.error.isEmpty { Text(model.error).foregroundStyle(.red).font(.callout) }
                HStack {
                    Spacer()
                    Button("Cancel", role: .cancel) { model.linkSheetShown = false }.keyboardShortcut(.cancelAction)
                    Button("Create Link") { Task { await model.createLink() } }
                        .keyboardShortcut(.defaultAction)
                        .disabled(model.busy)
                }
            } else {
                Text(model.done).foregroundStyle(.secondary)
                HStack {
                    TextField("Link", text: .constant(model.newLinkURL))
                        .font(.system(.body, design: .monospaced))
                        .textSelection(.enabled)
                        .labelsHidden()
                    Button("Copy") { desktop.copy(model.newLinkURL) }
                        .buttonStyle(.borderedProminent)
                }
                HStack {
                    Spacer()
                    Button("Done") { model.linkSheetShown = false }.keyboardShortcut(.defaultAction)
                }
            }
        }
        .padding(22)
        .frame(width: 500)
    }
}

struct AccessLogSheet: View {
    let model: SharingModel
    let link: LinkRow
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text("Who opened \(link.name)").font(.title3.weight(.semibold))
            Note("Networks are shown, never full addresses.")
            List(model.accessLog[link.id] ?? [], id: \.self) { Text($0) }
                .frame(minHeight: 180)
            HStack {
                Spacer()
                Button("Done") { dismiss() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(22)
        .frame(width: 460)
        .task { await model.loadAccessLog(link) }
    }
}
