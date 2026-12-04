#if os(macOS)
import Darwin
import Foundation

enum MacStoragePaths {
    // Foundation's standardized/resolvingSymlinks URLs can abbreviate
    // /private/var back to /var. Keep POSIX's physical path so later link checks
    // do not mistake Apple's built-in /var alias for a link inside our store.
    static func root(_ url: URL) -> URL {
        var path = url.path
        var missing: [String] = []
        while true {
            if let resolved = realpath(path, nil) {
                defer { free(resolved) }
                var result = String(cString: resolved)
                for component in missing.reversed() { result = (result as NSString).appendingPathComponent(component) }
                return URL(fileURLWithPath: result)
            }
            guard errno == ENOENT || errno == ENOTDIR else { return url }
            let parent = (path as NSString).deletingLastPathComponent
            guard parent != path, !parent.isEmpty else { return url }
            missing.append((path as NSString).lastPathComponent)
            path = parent
        }
    }
}
#endif
