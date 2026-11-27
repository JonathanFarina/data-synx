import DataSynxKit
import SwiftUI

/// Problems: Conflicts, Can't Sync, Waiting for You (D-66).
struct ProblemsView: View {
    @Bindable var model: ProblemsModel
    let desktop: any Desktop
    @State private var confirmingDelete = false

    var body: some View {
        Page(error: model.error, done: model.done, busy: model.busy, onDismiss: { model.error = ""; model.done = "" }) {
            switch model.tab {
            case .conflicts: conflicts
            case .cantSync: cantSync
            case .waiting: waiting
            }
        }
        .navigationTitle("Problems")
        .toolbar {
            ToolbarItem(placement: .principal) {
                Picker("Show", selection: $model.tab) {
                    Text(model.conflicts.isEmpty ? "Conflicts" : "Conflicts (\(model.conflicts.count))").tag(ProblemsModel.Tab.conflicts)
                    Text(model.unsyncable.isEmpty ? "Can't Sync" : "Can't Sync (\(model.unsyncable.count))").tag(ProblemsModel.Tab.cantSync)
                    Text(model.massDelete == nil ? "Waiting for You" : "Waiting for You (1)").tag(ProblemsModel.Tab.waiting)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
            }
            ToolbarItem(placement: .primaryAction) {
                Button("Refresh", systemImage: "arrow.clockwise") { Task { await model.load() } }
            }
        }
    }

    private var conflicts: some View {
        Group {
            if model.conflicts.isEmpty {
                ContentUnavailableView("No conflicts", systemImage: "checkmark.circle",
                                       description: Text("When a file changes in two places at once, DataSynx keeps both and lists them here."))
            } else {
                List {
                    Section {
                        ForEach(model.conflicts) { conflict in
                            HStack(alignment: .top, spacing: 12) {
                                Image(systemName: "doc.on.doc").foregroundStyle(.orange).frame(width: 20)
                                VStack(alignment: .leading, spacing: 3) {
                                    Text(conflict.path).fontWeight(.medium)
                                    Text(conflict.explanation).font(.callout).foregroundStyle(.secondary)
                                    Text(conflict.when).font(.caption).foregroundStyle(.tertiary)
                                }
                                Spacer()
                                Button("Show in Finder") { desktop.reveal(path: model.fullPath(conflict.copyPath)) }
                                Button("Dismiss") { Task { await model.dismiss(conflict) } }
                            }
                            .padding(.vertical, 4)
                        }
                    } footer: {
                        Note("Compare the two, keep what you want, then dismiss.")
                    }
                }
                .listStyle(.inset)
            }
        }
    }

    private var cantSync: some View {
        Group {
            if model.unsyncable.isEmpty {
                ContentUnavailableView("Everything here can sync", systemImage: "checkmark.circle")
            } else {
                List(model.unsyncable) { item in
                    HStack(alignment: .top, spacing: 12) {
                        Image(systemName: "nosign").foregroundStyle(.secondary).frame(width: 20)
                        VStack(alignment: .leading, spacing: 3) {
                            Text(item.path).fontWeight(.medium)
                            Text(item.explanation).font(.callout).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Show in Finder") { desktop.reveal(path: model.fullPath(item.path)) }
                    }
                    .padding(.vertical, 4)
                }
                .listStyle(.inset)
            }
        }
    }

    @ViewBuilder
    private var waiting: some View {
        if let held = model.massDelete {
            VStack(alignment: .leading, spacing: 14) {
                HStack(alignment: .top, spacing: 14) {
                    Image(systemName: "exclamationmark.triangle.fill").font(.largeTitle).foregroundStyle(.orange)
                    VStack(alignment: .leading, spacing: 6) {
                        Text("\(Format.count(Int(held.files), "file was", "files were")) deleted at once").font(.title3.weight(.semibold))
                        Text(model.massDeleteText).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                    }
                }
                HStack {
                    Spacer()
                    Button("Delete Them Everywhere…", role: .destructive) { confirmingDelete = true }
                    Button("Keep the Files") { Task { await model.decideMassDelete(proceed: false) } }
                        .buttonStyle(.borderedProminent)
                        .keyboardShortcut(.defaultAction)
                }
            }
            .padding(20)
            .background(.background.secondary, in: RoundedRectangle(cornerRadius: 12))
            .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(.separator))
            .padding(24)
            .frame(maxWidth: 760, maxHeight: .infinity, alignment: .top)
            .confirmationDialog("Delete \(held.files.formatted()) files from your account?", isPresented: $confirmingDelete) {
                Button("Delete Them Everywhere", role: .destructive) { Task { await model.decideMassDelete(proceed: true) } }
            } message: {
                Text("They go to your account's trash and are removed from every device. You can restore them from History & Trash for 30 days.")
            }
        } else {
            ContentUnavailableView("Nothing is waiting for you", systemImage: "checkmark.circle",
                                   description: Text("If many files are deleted at once, DataSynx pauses and asks here before deleting them everywhere."))
        }
    }
}

/// History & Trash: Version History, Deleted Files, Removed from This Mac (D-66).
struct HistoryView: View {
    @Bindable var model: HistoryModel
    let desktop: any Desktop
    /// Files that synced lately, offered as quick choices.
    var recent: [ActivityRow] = []
    @State private var purging: ServerTrashRow?

    var body: some View {
        Page(error: model.error, done: model.done, busy: model.busy, onDismiss: { model.error = ""; model.done = "" }) {
            switch model.tab {
            case .versions: versions
            case .deleted: deleted
            case .removed: removed
            }
        }
        .navigationTitle("History & Trash")
        .toolbar {
            ToolbarItem(placement: .principal) {
                Picker("Show", selection: $model.tab) {
                    Text("Version History").tag(HistoryModel.Tab.versions)
                    Text("Deleted Files").tag(HistoryModel.Tab.deleted)
                    Text("Removed from This Mac").tag(HistoryModel.Tab.removed)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
            }
            ToolbarItem(placement: .primaryAction) {
                if model.tab == .versions {
                    Button("Choose File…", systemImage: "doc.badge.clock") { chooseFile() }
                }
            }
        }
        .confirmationDialog("Delete \(purging?.path ?? "") for good?", isPresented: Binding(get: { purging != nil }, set: { if !$0 { purging = nil } }), presenting: purging) { entry in
            Button("Delete for Good", role: .destructive) { Task { await model.purge(entry) } }
        } message: { _ in
            Text("It can't be restored afterwards.")
        }
    }

    /// Recently uploaded or downloaded files (each once), newest first.
    private var recentFiles: [ActivityRow] {
        var seen = Set<String>()
        return recent.filter { ($0.verb == "Uploaded" || $0.verb == "Downloaded") && seen.insert($0.fullPath).inserted }.prefix(5).map { $0 }
    }

    private func chooseFile() {
        if let picked = Panels.chooseFile(startingIn: model.syncRoot, prompt: "Show History") {
            Task { await model.showHistory(of: picked) }
        }
    }

    @ViewBuilder
    private var versions: some View {
        if model.historyPath.isEmpty {
            ContentUnavailableView {
                Label("Choose a file", systemImage: "doc.badge.clock")
            } description: {
                Text("See a file's earlier versions and bring one back. In Finder, you can also Control-click a file and choose Version History.")
            } actions: {
                VStack(spacing: 12) {
                    Button("Choose File…") { chooseFile() }
                    let files = recentFiles
                    if !files.isEmpty {
                        Text("Or one that changed lately:").font(.callout).foregroundStyle(.secondary).padding(.top, 8)
                        ForEach(files) { row in
                            Button {
                                Task { await model.showHistory(of: row.fullPath) }
                            } label: {
                                Label(row.folder.isEmpty ? row.name : "\(row.folder)/\(row.name)", systemImage: "doc")
                            }
                            .buttonStyle(.link)
                        }
                    }
                }
            }
        } else {
            VStack(alignment: .leading, spacing: 0) {
                HStack {
                    Image(systemName: "doc").foregroundStyle(.secondary)
                    Text(model.historyPath).font(.headline)
                    Text("· \(Format.count(model.versions.count, "version", "versions"))").foregroundStyle(.secondary)
                    Spacer()
                }
                .padding([.horizontal, .top], 20)
                List(model.versions) { version in
                    HStack(spacing: 12) {
                        Circle().fill(version.current ? Color.accentColor : Color.secondary.opacity(0.4)).frame(width: 8, height: 8)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(version.when).fontWeight(.medium)
                            Text(version.detail).font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        if version.current {
                            Text("Current version").foregroundStyle(.secondary)
                        } else {
                            Button("Restore as Copy") { Task { await model.restore(version, asCopy: true) } }
                            Button("Restore") { Task { await model.restore(version, asCopy: false) } }
                        }
                    }
                    .padding(.vertical, 4)
                }
                .listStyle(.inset)
            }
        }
    }

    @ViewBuilder
    private var deleted: some View {
        if model.serverTrash.isEmpty {
            ContentUnavailableView("Your account's trash is empty", systemImage: "trash",
                                   description: Text("Files deleted on any device stay here for 30 days."))
        } else {
            VStack(spacing: 0) {
                Table(model.serverTrash) {
                    TableColumn("Name", value: \.path)
                    TableColumn("Details", value: \.detail)
                    TableColumn("") { entry in
                        HStack {
                            Button("Restore") { Task { await model.restore(entry) } }
                            Button("Delete Now…") { purging = entry }
                        }
                    }
                    .width(180)
                }
                Note("Deleted from your account on any device. Restorable for 30 days, then cleared.").padding(10)
            }
        }
    }

    @ViewBuilder
    private var removed: some View {
        if model.localTrash.isEmpty {
            ContentUnavailableView("Nothing was removed from this Mac", systemImage: "externaldrive",
                                   description: Text("Files deleted on another device are removed here too, and kept for 7 days in case you need them."))
        } else {
            List {
                Section {
                    ForEach(model.localTrash) { entry in
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(entry.path).fontWeight(.medium)
                                Text(entry.detail).font(.caption).foregroundStyle(.secondary)
                            }
                            Spacer()
                            Button("Put Back") { Task { await model.putBack(entry) } }
                        }
                        .padding(.vertical, 4)
                    }
                } footer: {
                    Note("Deleted on another device, so removed here too. DataSynx keeps its own copy on this Mac for 7 days.")
                }
            }
            .listStyle(.inset)
        }
    }
}
