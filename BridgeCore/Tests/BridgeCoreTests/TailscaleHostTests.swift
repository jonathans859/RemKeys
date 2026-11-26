import XCTest
@testable import BridgeCore

final class TailscaleHostTests: XCTestCase {
    func testCGNATBlockIsTailscale() {
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("100.64.0.1"))
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("100.101.102.103"))
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("100.127.255.255"))
        XCTAssertTrue(TailscaleHost.isLikelyTailscale(" 100.64.0.1 "))
    }

    func testOutsideCGNATBlockIsNot() {
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("100.63.255.255"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("100.128.0.1"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("192.168.1.20"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("10.0.0.5"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("8.8.8.8"))
    }

    func testTailscaleIPv6() {
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("fd7a:115c:a1e0::1"))
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("[FD7A:115C:A1E0:ab12::5]"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("fd7a:115c:a1e1::1"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("fe80::1"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("2001:db8::1"))
    }

    func testNames() {
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("office-pc.tail1234.ts.net"))
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("office-pc.tail1234.ts.net."))
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("office-pc"), "single label: MagicDNS short name")
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("office-pc.local"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("pc.example.com"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("ts.net.example.com"))
    }

    func testMalformedIPv4IsTreatedAsName() {
        // Not four valid octets, so it is a dotted name, which is not Tailscale's.
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("100.64.0"))
        XCTAssertFalse(TailscaleHost.isLikelyTailscale("100.64.0.256"))
    }

    func testEmptyNeedsNoWarning() {
        XCTAssertTrue(TailscaleHost.isLikelyTailscale(""))
        XCTAssertTrue(TailscaleHost.isLikelyTailscale("   "))
    }
}
