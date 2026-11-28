import DataSynxKit
import SwiftUI

/// The menu-bar panel (D-66): status, what's moving, what needs the user, recent files, and the main actions.
struct MenuBarView: View {
    let app: AppModel
    @Environment(\.openWindow) private var openWindow
    @Environment(\.openSettings) private var openSettings
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if app.phase == .ready, let status = app.status {
                ready(status)
            } else {
                notReady
            }
        }
        .frame(width: 340)
    }

    @ViewBuilder
    private func ready(_ status: StatusModel) -> some View {
        HStack(spacing: 12) {
            StatusMark(kind: status.kind, size: 34)
            VStack(alignment: .leading, spacing: 2) {
                Text(status.headline).font(.headline)
                Text(status.detail).font(.caption).foregroundStyle(.secondary).lineLimit(2)
            }
        }
        .padding(14)

        if !app.attentionSummary.isEmpty {
            Button {
                show(app.badge(.problems) > 0 ? .problems : app.sharing?.invitations.isEmpty == false ? .sharing : .security)
            } label: {
                HStack {
                    Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                    Text(app.attentionSummary).font(.callout.weight(.semibold))
                    Spacer()
                    Image(systemName: "chevron.right").foregroundStyle(.secondary)
                }
                .padding(10)
                .background(.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 8))
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .padding(.horizontal, 10)
            .padding(.bottom, 10)
        }

        Divider()
        VStack(alignment: .leading, spacing: 2) {
            Text("Recent").font(.caption.weight(.semibold)).foregroundStyle(.secondary).padding(.horizontal, 14).padding(.top, 8)
            if status.activity.isEmpty {
                Text("Nothing has synced yet.").font(.callout).foregroundStyle(.secondary).padding(14)
            }
            ForEach(status.activity.prefix(4)) { row in
                Button {
                    app.desktop.reveal(path: row.fullPath)
                } label: {
                    HStack {
                        Image(systemName: "doc").foregroundStyle(.secondary)
                        Text(row.name).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text("\(row.verb) · \(row.when)").font(.caption).foregroundStyle(.secondary).lineLimit(1)
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 5)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.bottom, 6)

        Divider()
        HStack(spacing: 8) {
            Button { app.openFolder() } label: { Label("Open Folder", systemImage: "folder").frame(maxWidth: .infinity) }
            Button { Task { await status.togglePause() } } label: {
                Label(status.isPaused ? "Resume" : "Pause", systemImage: status.isPaused ? "play.fill" : "pause.fill").frame(maxWidth: .infinity)
            }
        }
        .controlSize(.large)
        .padding([.horizontal, .top], 12)

        footer
    }

    private var notReady: some View {
        VStack(alignment: .leading, spacing: 10) {
            switch app.phase {
            case .starting:
                Label("Starting DataSynx…", systemImage: "hourglass")
            case let .unavailable(message):
                Label("DataSynx isn't running", systemImage: "exclamationmark.triangle").font(.headline)
                Text(message).font(.caption).foregroundStyle(.secondary)
            default:
                Label("DataSynx isn't set up yet", systemImage: "icloud").font(.headline)
                Text("Sign in or create an account to start syncing.").font(.callout).foregroundStyle(.secondary)
            }
        }
        .padding(14)
        .safeAreaInset(edge: .bottom) { footer }
    }

    private var footer: some View {
        HStack(spacing: 8) {
            Button {
                openMain()
            } label: {
                Text(app.phase == .onboarding ? "Set Up DataSynx" : "Open DataSynx").frame(maxWidth: .infinity)
            }
            .buttonStyle(.borderedProminent)
            .keyboardShortcut(.defaultAction)
            Menu {
                Button("Settings…") { dismiss(); openSettings(); NSApp.activate() }
                    .keyboardShortcut(",")
                    .disabled(app.phase != .ready)
                if Updates.shared.available {
                    Button("Check for Updates…") { dismiss(); Updates.shared.check(); NSApp.activate() }
                        .disabled(!Updates.shared.canCheck)
                }
                Divider()
                Button("Quit DataSynx") { NSApp.terminate(nil) }
                    .keyboardShortcut("q")
            } label: {
                Image(systemName: "gearshape")
            }
            .menuStyle(.borderlessButton)
            .menuIndicator(.hidden)
            .fixedSize()
            .accessibilityLabel("More")
        }
        .controlSize(.large)
        .padding(12)
    }

    private func openMain() {
        dismiss()
        openWindow(id: MainWindow.id)
        NSApp.activate()
    }

    private func show(_ section: DataSynxKit.Section) {
        Task { await app.show(section) }
        openMain()
    }
}
