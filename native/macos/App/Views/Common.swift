import DataSynxKit
import SwiftUI

extension DataSynxKit.Section {
    var symbol: String {
        switch self {
        case .overview: return "square.grid.2x2"
        case .sharing: return "person.2"
        case .problems: return "exclamationmark.triangle"
        case .history: return "clock.arrow.circlepath"
        case .security: return "lock.shield"
        }
    }
}

extension StatusModel.Kind {
    var symbol: String {
        switch self {
        case .ok: return "checkmark"
        case .busy: return "arrow.triangle.2.circlepath"
        case .paused: return "pause.fill"
        case .offline: return "wifi.slash"
        case .attention: return "exclamationmark"
        }
    }

    var tint: Color {
        switch self {
        case .ok: return .green
        case .busy: return .accentColor
        case .paused, .attention: return .orange
        case .offline: return .secondary
        }
    }
}

/// The round status mark used in the Overview and the menu bar.
struct StatusMark: View {
    let kind: StatusModel.Kind
    var size: CGFloat = 48

    var body: some View {
        ZStack {
            Circle().fill(kind.tint.opacity(0.15))
            Image(systemName: kind.symbol)
                .font(.system(size: size * 0.42, weight: .semibold))
                .foregroundStyle(kind.tint)
                .symbolEffect(.rotate, isActive: kind == .busy)
        }
        .frame(width: size, height: size)
        .accessibilityHidden(true)
    }
}

/// What the last action did, or why it failed: a bar above a section's content.
struct MessageBar: View {
    let error: String
    let done: String
    var onDismiss: () -> Void

    var body: some View {
        if !error.isEmpty || !done.isEmpty {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Image(systemName: error.isEmpty ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                    .foregroundStyle(error.isEmpty ? .green : .orange)
                Text(error.isEmpty ? done : error)
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
                Button("Dismiss", systemImage: "xmark", action: onDismiss)
                    .labelStyle(.iconOnly)
                    .buttonStyle(.borderless)
            }
            .padding(10)
            .background(.quaternary.opacity(0.6), in: RoundedRectangle(cornerRadius: 8))
            .padding([.horizontal, .top])
        }
    }
}

/// A section's page: the message bar, then the content, scrolling.
struct Page<Content: View>: View {
    let error: String
    let done: String
    var busy = false
    var onDismiss: () -> Void
    @ViewBuilder var content: Content

    var body: some View {
        VStack(spacing: 0) {
            MessageBar(error: error, done: done, onDismiss: onDismiss)
            content
        }
        .overlay(alignment: .topTrailing) {
            if busy {
                ProgressView().controlSize(.small).padding(10)
            }
        }
    }
}

/// A short explanation under a group of rows.
struct Note: View {
    let text: String
    init(_ text: String) { self.text = text }
    var body: some View {
        Text(text).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
    }
}

/// Words shown in boxes (recovery keys, device phrases), in a grid.
struct WordGrid: View {
    let words: [String]
    var columns = 3
    var numbered = false

    var body: some View {
        LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 8), count: columns), alignment: .leading, spacing: 8) {
            ForEach(Array(words.enumerated()), id: \.offset) { index, word in
                HStack(spacing: 6) {
                    if numbered {
                        Text("\(index + 1)").foregroundStyle(.secondary).frame(minWidth: 18, alignment: .trailing)
                    }
                    Text(word).textSelection(.enabled)
                }
                .font(.system(.body, design: .monospaced))
                .padding(.horizontal, 10)
                .padding(.vertical, 7)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 6))
            }
        }
        .accessibilityElement(children: .combine)
    }
}

/// A folder in the account, with a tick for whether it syncs to this Mac and its folders inside.
struct FolderTreeRow: View {
    @Bindable var node: RemoteFolderNode
    @State private var expanded = false

    var body: some View {
        if node.hasFolders {
            DisclosureGroup(isExpanded: $expanded) {
                ForEach(node.children ?? []) { FolderTreeRow(node: $0) }
            } label: {
                toggle
            }
            .onChange(of: expanded) { _, open in
                if open { Task { for child in node.children ?? [] { await child.loadChildren() } } }
            }
        } else {
            toggle
        }
    }

    private var toggle: some View {
        Toggle(isOn: Binding(get: { node.included }, set: { value in Task { await node.setIncluded(value) } })) {
            Label(node.name, systemImage: "folder")
        }
        .toggleStyle(.checkbox)
    }
}
