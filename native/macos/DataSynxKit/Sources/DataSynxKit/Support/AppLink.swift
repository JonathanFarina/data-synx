import Foundation

/// A link the app opens (F-8.7): `datasynx://shares`, `datasynx://share?path=…`, `datasynx://link?path=…`,
/// `datasynx://history?path=…` (from the Finder extension, D-64), or a public link (`https://…/l/<uuid>#<secret>`),
/// which opens in the browser. Anything else is ignored. The same rules as the Avalonia app's `AppLink`.
public enum AppLink: Equatable, Sendable {
    case shares
    case share(path: String)
    case link(path: String)
    case history(path: String)
    case publicLink(url: String)

    public static let scheme = "datasynx"

    public static func parse(_ text: String?) -> AppLink? {
        guard let text = text?.trimmingCharacters(in: .whitespacesAndNewlines), !text.isEmpty,
              let components = URLComponents(string: text), let scheme = components.scheme?.lowercased() else { return nil }
        if scheme == "https" || scheme == "http" {
            let segments = components.path.split(separator: "/", omittingEmptySubsequences: true)
            guard segments.count == 2, segments[0] == "l", UUID(uuidString: String(segments[1])) != nil,
                  let fragment = components.fragment, !fragment.isEmpty, components.host != nil else { return nil }
            return .publicLink(url: text)
        }
        guard scheme == AppLink.scheme else { return nil }
        // datasynx://share?path=… (host form) or datasynx:share?path=… (path form).
        let action = ((components.host?.isEmpty == false ? components.host : components.path) ?? "")
            .trimmingCharacters(in: CharacterSet(charactersIn: "/")).lowercased()
        let path = components.queryItems?.first(where: { $0.name == "path" })?.value ?? ""
        switch action {
        case "shares": return .shares
        case "share" where !path.isEmpty: return .share(path: path)
        case "link" where !path.isEmpty: return .link(path: path)
        case "history" where !path.isEmpty: return .history(path: path)
        default: return nil
        }
    }
}
