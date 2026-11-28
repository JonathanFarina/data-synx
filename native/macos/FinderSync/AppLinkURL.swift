// Shared by the Finder Sync and Share extensions (F-8.9, F-8.21).
import Foundation

/// The datasynx: link for an action on `path` (F-8.7 handles it in the app).
func appLink(_ action: String, path: String) -> URL? {
    var parts = URLComponents()
    parts.scheme = "datasynx"
    parts.host = action
    parts.queryItems = [URLQueryItem(name: "path", value: path)]
    return parts.url
}
