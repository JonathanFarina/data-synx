import DataSynxKit
import SwiftUI

/// The main window: onboarding until syncing has started, then the sidebar and its sections (D-66).
struct MainWindow: View {
    static let id = "main"
    @Bindable var app: AppModel

    var body: some View {
        switch app.phase {
        case .starting:
            ProgressView("Starting DataSynx…")
                .frame(minWidth: 520, minHeight: 360)
        case let .unavailable(message):
            ContentUnavailableView {
                Label("DataSynx isn't running", systemImage: "exclamationmark.triangle")
            } description: {
                Text(message)
            } actions: {
                Button("Try Again") { Task { await app.start() } }.keyboardShortcut(.defaultAction)
            }
            .frame(minWidth: 520, minHeight: 360)
        case .onboarding:
            if let onboarding = app.onboarding {
                OnboardingView(model: onboarding)
            }
        case .ready:
            SectionsView(app: app)
        }
    }
}

struct SectionsView: View {
    @Bindable var app: AppModel

    private var selection: Binding<DataSynxKit.Section?> {
        Binding(get: { app.section }, set: { value in
            if let value { Task { await app.show(value) } }
        })
    }

    var body: some View {
        NavigationSplitView {
            List(selection: selection) {
                ForEach(DataSynxKit.Section.allCases) { section in
                    Label(section.title, systemImage: section.symbol)
                        .badge(app.badge(section))
                        .tag(section)
                }
            }
            .navigationSplitViewColumnWidth(min: 200, ideal: 220, max: 280)
            .safeAreaInset(edge: .bottom) { account }
        } detail: {
            detail
                .frame(minWidth: 620, minHeight: 480)
        }
        .task { await app.show(app.section) }
    }

    @ViewBuilder
    private var detail: some View {
        switch app.section {
        case .overview:
            if let status = app.status { OverviewView(app: app, status: status) }
        case .sharing:
            if let sharing = app.sharing { SharingView(model: sharing, desktop: app.desktop) }
        case .problems:
            if let problems = app.problems { ProblemsView(model: problems, desktop: app.desktop) }
        case .history:
            if let history = app.history { HistoryView(model: history, desktop: app.desktop, recent: app.status?.activity ?? []) }
        case .security:
            if let security = app.security { SecurityView(model: security) }
        }
    }

    private var account: some View {
        HStack(spacing: 10) {
            let email = app.status?.status.accountEmail ?? ""
            Text(String(email.prefix(1)).uppercased())
                .font(.callout.weight(.semibold))
                .foregroundStyle(.white)
                .frame(width: 28, height: 28)
                .background(Color.accentColor, in: Circle())
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 1) {
                Text(email).font(.callout.weight(.semibold)).lineLimit(1).truncationMode(.middle)
                Text(app.status?.headline ?? "").font(.caption).foregroundStyle(.secondary).lineLimit(1)
            }
            Spacer(minLength: 0)
            SettingsLink {
                Image(systemName: "gearshape")
            }
            .buttonStyle(.borderless)
            .help("Settings")
            .accessibilityLabel("Settings")
        }
        .padding(12)
    }
}

/// Overview: the status card, what's moving, notices, and recent activity.
struct OverviewView: View {
    let app: AppModel
    let status: StatusModel

    var body: some View {
        Page(error: status.error, done: "", onDismiss: { status.error = "" }) {
            ScrollView {
                VStack(alignment: .leading, spacing: 22) {
                    card
                    if status.status.state == .syncing {
                        transfers
                    }
                    if !status.notices.isEmpty {
                        GroupBox("Notices") {
                            VStack(alignment: .leading, spacing: 8) {
                                ForEach(status.notices, id: \.self) { Label($0, systemImage: "info.circle").frame(maxWidth: .infinity, alignment: .leading) }
                            }
                            .padding(6)
                        }
                    }
                    activity
                }
                .padding(24)
                .frame(maxWidth: 820)
                .frame(maxWidth: .infinity)
            }
        }
        .navigationTitle("Overview")
    }

    private var card: some View {
        HStack(spacing: 18) {
            StatusMark(kind: status.kind, size: 54)
            VStack(alignment: .leading, spacing: 4) {
                Text(status.headline).font(.title2.weight(.semibold))
                Text(status.detail).foregroundStyle(.secondary).textSelection(.enabled)
            }
            Spacer()
            Button("Open in Finder", systemImage: "folder") { app.openFolder() }
            Button(status.isPaused ? "Resume Syncing" : "Pause Syncing", systemImage: status.isPaused ? "play.fill" : "pause.fill") {
                Task { await status.togglePause() }
            }
            .disabled(status.busy)
        }
        .controlSize(.large)
        .padding(20)
        .background(.background.secondary, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(.separator))
    }

    private var transfers: some View {
        GroupBox("Transfers") {
            HStack(spacing: 28) {
                stat("To sync", Format.count(Int(status.status.filesPending), "file", "files"))
                stat("Size", status.status.bytesPending > 0 ? Format.size(status.status.bytesPending) : "—")
                stat("Uploading", status.status.uploadBytesPerSecond > 0 ? "\(Format.size(status.status.uploadBytesPerSecond))/s" : "—")
                stat("Downloading", status.status.downloadBytesPerSecond > 0 ? "\(Format.size(status.status.downloadBytesPerSecond))/s" : "—")
                Spacer()
            }
            .padding(8)
        }
    }

    private func stat(_ title: String, _ value: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(title).font(.caption).foregroundStyle(.secondary)
            Text(value).font(.title3.monospacedDigit())
        }
    }

    private var activity: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Recent activity").font(.headline)
            if status.activity.isEmpty {
                Text("Nothing has synced yet.").foregroundStyle(.secondary).padding(.vertical, 8)
            } else {
                VStack(spacing: 0) {
                    ForEach(status.activity) { row in
                        HStack(spacing: 12) {
                            Image(systemName: "doc").foregroundStyle(.secondary).frame(width: 18)
                            VStack(alignment: .leading, spacing: 1) {
                                Text(row.name).fontWeight(.medium).lineLimit(1).truncationMode(.middle)
                                if !row.folder.isEmpty { Text(row.folder).font(.caption).foregroundStyle(.secondary).lineLimit(1) }
                            }
                            Spacer()
                            Text(row.verb).foregroundStyle(.secondary)
                            Text(row.when).foregroundStyle(.secondary).frame(width: 110, alignment: .trailing)
                        }
                        .padding(.horizontal, 14)
                        .padding(.vertical, 9)
                        .contentShape(Rectangle())
                        .contextMenu { Button("Show in Finder") { app.desktop.reveal(path: row.fullPath) } }
                        .onTapGesture(count: 2) { app.desktop.reveal(path: row.fullPath) }
                        if row.id != status.activity.last?.id { Divider().padding(.leading, 44) }
                    }
                }
                .background(.background.secondary, in: RoundedRectangle(cornerRadius: 10))
                .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(.separator))
            }
        }
    }
}
