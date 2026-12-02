# CI/CD and distribution

## Workflows

- **`ci.yml`** — every push and PR: BridgeCore tests plus an unsigned macOS app
  build (one macOS job — jobs bill separately and macOS is 10×) and a Windows
  agent build on ubuntu (1× vs 2× on windows). No secrets.
  **No iOS build in CI on purpose**: `testflight.yml` compiles the same code against
  the real SDK on every push to main, so a simulator build was redundant billed
  minutes. Actions minutes are a real constraint here — don't add macOS jobs
  casually.
- **Continuous per-platform deploys**, path-filtered so each fires only when its
  own platform or a shared input (`BridgeCore/**`, `project-ios.yml`,
  `fastlane/**`; `project.yml` for the Mac only) changed. The macOS and Windows deploys also fire on Release publish and
  attach their asset to the Release.
  - **Two XcodeGen specs.** `project-ios.yml` is the iOS app alone plus
    everything shared (name, options, settings, BridgeCore, `MARKETING_VERSION`).
    `project.yml` includes it and adds Sparkle and the Mac app. TestFlight
    generates from `project-ios.yml`, so the iOS build never resolves Sparkle: on
    2026-11-08 a GitHub release-download outage failed every iOS archive at
    "Could not resolve package dependencies" for a package iOS doesn't link.
    Shared settings stay literally in `project-ios.yml`, because apple-ci greps
    `MARKETING_VERSION` out of the spec it is given and doesn't follow includes.
    Locally, plain `xcodegen generate` (`project.yml`) still gives both apps.
  - `testflight.yml` — push to main → TestFlight upload (internal testers via a
    group with automatic distribution). Runs on `macos-26`: App Store Connect's
    SDK floor applies to uploads only, so `ci.yml` stays on the stabler
    `macos-15`. `BridgeCore/Tests/**` doesn't trigger it, because tests never
    reach the app.
  - **`[skip testflight]` in the head commit's message skips the upload.** Put
    it on Mac-only (or Windows-only) commits that still touch `BridgeCore`. The
    shared settings live there, so a macOS setting changes a file iOS compiles,
    and no path filter can tell that apart from a change iOS actually needs.
    Without the marker, testers get an iOS build with nothing new in it. CI and
    the other deploys still run; `[skip ci]` would stop those too. The marker
    goes on the **last** commit of a push, and it skips the whole push, so
    don't use it on a push that also carries an iOS change.
  - **`[skip macos]` is the mirror image, for `deploy-macos.yml`.** Put it on
    iOS-only (or Windows-only) commits that still touch `BridgeCore` or
    `project-ios.yml`. It matters more than the TestFlight one: every build from main
    is published as a Sparkle update, so a needless build offers every installed
    Mac copy an update, and the relaunch ends a forwarding session. Same rules:
    last commit of the push, and never on a push that also carries a Mac change.
    A commit touching neither app (docs, CI) that still trips both path filters
    carries both markers.
  - `deploy-macos.yml` — push to main → Developer ID-signed, notarized zip as a
    run artifact (and a Release asset on release). Builds from main are also
    published as a **Sparkle update** on the rolling `macos-updates`
    prerelease: a versioned zip plus `appcast.xml`, signed with
    `SPARKLE_ED_PRIVATE_KEY` using `sign_update` from the pinned,
    checksum-verified Sparkle release. Details are in `docs/macos.md`. Bumping
    Sparkle means changing `project.yml` *and* `SPARKLE_VERSION`/`SPARKLE_SHA256`
    together.
  - `deploy-windows.yml` — push to main → agent zip as a run artifact (and a
    Release asset on release). Stamps the agent version via `-p:Version=`.
    Builds from main are also published as an **agent update** on the rolling
    `windows-updates` prerelease: `RemKeysAgent-win-x64-<build>.zip` plus a
    signed `update.json`, written by `scripts/make-windows-update.py`, which
    checks the signature against `windows-agent/update-signing-public.pem`
    before anything is uploaded. Older zips are pruned, so the one zip there
    is also the first-install download. Details are in `docs/windows-agent.md`.

## The iOS pipeline is shared

`testflight.yml` is a ~15-line caller of
[`jonathans859/apple-ci`](https://github.com/jonathans859/apple-ci), the shared
TestFlight pipeline used by every app on this Apple account. Archive, export,
upload, versioning and the one shared Apple Development certificate are defined
once there rather than in each repo. It uploads with `asc`, so the iOS path needs
no Ruby.

Build number = `<commit count>.0.<run attempt>`, which reaches the bundle only
because `project-ios.yml` maps `CFBundleVersion: $(CURRENT_PROJECT_VERSION)` into the
generated Info.plist. Without that mapping XcodeGen emits a literal `1.0`/`1` and
Xcode renumbers at export — which is what this app shipped for months (`1.0 (63)`
against a project saying 1.0.0). Re-running a build on the same commit fails the
upload as a duplicate build number; push a new commit instead.

## fastlane

One lane left: `mac mac_release` (`fastlane/Fastfile`). It stays because it is
genuinely one-off — the Mac app installs a CGEventTap, so it cannot be sandboxed,
cannot ship through TestFlight, and signs **manually with Developer ID
end-to-end**: the CI keychain has no Apple Development cert, so automatic signing
would find no identity for the archive step. No profile is needed without a
sandbox or restricted entitlements.

## Signing notes

Secrets are GitHub Actions secrets, shared across the repos on this Apple account;
their names appear in the workflow files. Nothing about where key material lives
belongs in this repo.

- **One App Store Connect API key (role Admin) serves the whole account**, for both
  TestFlight upload and macOS notarization.
- **One cached Apple Development certificate is shared by every repo**, imported
  into the CI keychain by the `ios_beta` lane so Xcode cloud signing reuses it. It
  cannot be per-repo: Apple returns 409 when minting a second Development
  certificate while one is current, and the certificate identifies the *team*, not
  an app. Without the cache, every ephemeral runner minted a new certificate until
  the account hit Apple's cap and archiving failed with "Choose a certificate to
  revoke".
- **A revoked certificate fails invisibly.** A revoked `.p12` still imports
  cleanly, still satisfies `find-identity`, and the build still goes green — while
  cloud signing quietly mints a fresh certificate every run. If certificates start
  piling up again, suspect this first, and check with
  `asc certificates list --certificate-type DEVELOPMENT` after a build rather than
  trusting a green tick.
- **Any `.p12` destined for CI must be exported in legacy format**
  (`openssl pkcs12 -export … -certpbe PBE-SHA1-3DES -keypbe PBE-SHA1-3DES
  -macalg sha1`): macOS `security import` rejects OpenSSL 3's default encoding with
  "MAC verification failed (wrong password?)" even when the password is right, and
  `import_certificate` doesn't fail the run on it — so the lanes assert the
  identity is present right after import.
- The Windows agent needs one secret, `WINDOWS_UPDATE_SIGNING_KEY` (a PEM
  ECDSA P-256 private key). **Changing or losing it strands every installed
  agent**, which would reject every later update until reinstalled by hand.

## Deviation from the original brief: macOS does not use TestFlight

The brief asked for TestFlight on both Apple platforms. **The macOS app installs a
`CGEventTap`, which requires it to run un-sandboxed, and macOS TestFlight / the Mac
App Store require App Sandbox.** The two are mutually exclusive, so the Mac app
ships as a **Developer ID-signed, notarized** build via GitHub Releases — the same
channel as the Windows agent. iOS is unaffected and still goes to TestFlight.
