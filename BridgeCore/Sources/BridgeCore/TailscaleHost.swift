import Foundation

/// Whether a target address is one Tailscale handed out. The link carries no
/// crypto of its own (Tailscale is what encrypts and authenticates it), so an
/// address that is *not* Tailscale's means every keystroke, passwords included,
/// crosses the network in the clear. The apps say so next to the field.
///
/// Pure string inspection, no name resolution: the answer has to be there as
/// the user types. Mirrors the agent's `PeerAccess.IsTailscaleAddress`.
public enum TailscaleHost {
    /// True for addresses that are, or could plausibly be, Tailscale's:
    ///
    /// - IPv4 in the CGNAT block 100.64.0.0/10,
    /// - IPv6 in fd7a:115c:a1e0::/48,
    /// - a `*.ts.net` MagicDNS name,
    /// - a single-label name such as `office-pc`. MagicDNS answers those, and
    ///   on iOS and macOS nothing else usually does (mDNS names end in
    ///   `.local`), so warning about them would mostly nag Tailscale users.
    ///
    /// Empty input is "nothing to warn about" too, so it is also true there.
    public static func isLikelyTailscale(_ rawHost: String) -> Bool {
        var host = rawHost.trimmingCharacters(in: .whitespaces).lowercased()
        if host.hasPrefix("["), host.hasSuffix("]") { host = String(host.dropFirst().dropLast()) }
        if host.hasSuffix(".") { host = String(host.dropLast()) }
        guard !host.isEmpty else { return true }

        if host.contains(":") {
            // IPv6. The /48 is exactly the first three groups, none of which
            // has a leading zero to elide, so a textual prefix check is exact.
            return host.hasPrefix("fd7a:115c:a1e0:")
        }
        if let octets = ipv4Octets(host) {
            return octets[0] == 100 && (64...127).contains(octets[1])
        }
        if host.hasSuffix(".ts.net") { return true }
        return !host.contains(".")
    }

    private static func ipv4Octets(_ host: String) -> [Int]? {
        let parts = host.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 4 else { return nil }
        let octets = parts.compactMap { part -> Int? in
            guard (1...3).contains(part.count), part.allSatisfy(\.isASCII),
                  let value = Int(part), (0...255).contains(value) else { return nil }
            return value
        }
        return octets.count == 4 ? octets : nil
    }
}
