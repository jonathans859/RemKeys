import SwiftUI
import UIKit
import BridgeCore

/// On-screen key sender: build a key combination without a physical keyboard
/// and ship it to the PC. VoiceOver-first by design, and — since 2026-08-20 —
/// deliberately small.
///
/// **The concept in one sentence: the pad carries the keys the iPhone's own
/// keyboard doesn't have, the iPhone's keyboard carries the letters, and
/// nothing on the pad is smaller than a thumb.**
///
/// That is a retreat from the full 60-key PC keyboard layout, and the retreat
/// is the point. Letters on glass at 23 pt a key are not faster than the
/// system keyboard the user already types on at speed (with Braille Screen
/// Input or dictation behind it), and paying for them shrank every other key
/// on the screen. So letters go back to the text field — with sticky text, a
/// repeated single letter for screen-reader navigation costs one Send — and
/// the pad spends its whole area on the keys a phone keyboard cannot express.
///
/// - The **direct-touch key pad** (`VirtualKeyPad`) IS the key interface: one
///   accessibility element whose raw touches bypass VoiceOver's gesture
///   round-trip entirely. Drag to hear, lift to send, lift on a modifier to
///   toggle it, hold to press a key down on the PC until you lift.
/// - **Pads** are the user's own (`PadStore`, edited in Settings → Pads): any
///   grid up to 4 × 6, keys that span cells, gaps, colours, fixed chords. The
///   defaults are the old Navigation, Editing and Function-key pages with the
///   modifiers as their bottom rows. They change by two-finger swipe on the
///   pad or from the adjustable page control in the toolbar.
/// - Plain text is typed into a normal text field and sent through the
///   layout-independent unicode path, so it types verbatim on any PC layout;
///   when modifiers are held it switches to US-position keys, because
///   shortcuts match keys, not characters. The field normally clears after
///   Send; `virtualInputKeepText` pins it instead.
/// - **Live typing** (`virtualInputLiveTyping`) turns that field into a direct
///   line: each character goes out as it is typed, each deletion sends a
///   Backspace, Return sends Enter, and Send disappears because there is
///   nothing left for it to do. That is the mode for *typing at* the PC — a
///   filename, a search box — where pressing Send between letters was the
///   whole cost. Modifiers keep wrapping every character and do not reset, so
///   Caps Lock plus a letter repeats for as long as it is on.
/// - A two-finger double tap (magic tap) sends from anywhere on this tab, and
///   the top-right info button explains the screen as it is configured.
///
/// Layout rules that were paid for in the field and must survive edits: the
/// pad stays OUTSIDE any scroll container (a scroll ancestor cancels
/// direct-touch drags — build 25 shipped a dead pad inside a Form); the
/// control row is a bottom `safeAreaInset`, the messenger input-bar pattern,
/// so the on-screen keyboard pushes it up instead of burying Send; and every
/// title on iOS is inline, because a large title sits low and overlapped the
/// non-scrollable pad.
struct VirtualInputView: View {
    let bridge: BridgeClient
    let settings: AppSettings
    let padStore: PadStore

    /// Posted by the root magic-tap handler while this tab is frontmost.
    static let sendRequested = Notification.Name("KeyBridge.virtualInputSendRequested")

    /// The modifiers currently turned on. Only modifiers can be on — holding
    /// a key now presses it down on the PC rather than latching it — so this
    /// is a plain set of VKs and the send order comes from
    /// `KeyCatalog.modifiers`.
    @State private var latchedVKs: Set<UInt16> = []
    /// The key the pad is holding *down* on the PC right now, plus the keys
    /// pressed around it, so the release lets go of exactly what it pressed.
    @State private var heldKey: PadKey?
    @State private var holdWrap: [UInt16] = []
    @State private var pageIndex = 0
    @State private var text = ""
    /// What live typing has already put on the PC. Every change to `text` is
    /// diffed against this, so a programmatic edit can be made invisible to
    /// the PC simply by moving both together (`setTextSilently`).
    @State private var liveMirror = ""
    /// One warning per outage, not one per keystroke: typing a word into a
    /// disconnected field would otherwise say "not sent" five times.
    @State private var liveWarned = false
    @State private var showInfo = false
    @FocusState private var textFieldFocused: Bool
    /// Compact height is a phone held sideways: there the on-screen keyboard
    /// takes almost the whole screen, and what is left cannot hold a pad.
    @Environment(\.verticalSizeClass) private var verticalSizeClass

    private var pages: [Pad] { padStore.visiblePads }

    private var liveTypingOn: Bool { settings.virtualInputLiveTyping }

    private var currentPage: Pad? {
        let all = pages
        guard !all.isEmpty else { return nil }
        return all[min(max(pageIndex, 0), all.count - 1)]
    }

    var body: some View {
        NavigationStack {
            pad
                // Tighter than the standard margin on purpose: every point of
                // width widens the zones, and the pad is aimed at by feel.
                .padding(.horizontal, 8)
                .padding(.top, 4)
                // Messenger-style input bar: as a bottom safe-area inset the
                // row rides *up* with the on-screen keyboard instead of being
                // covered by it (a plain VStack let the keyboard bury Send,
                // keep text and dismiss — field-reported 2026-08-05). The pad
                // gives up the height and gets it back when the keyboard goes.
                .safeAreaInset(edge: .bottom, spacing: 8) {
                    controlRow
                        .padding(.horizontal)
                        .padding(.vertical, 8)
                        .background(.bar)
                }
                .navigationTitle("Virtual Input")
                // Inline, not the default large title: the large one sits low,
                // eats ~50 points the pad wants, and — since the pad is not
                // scrollable content — it had nothing to collapse into, so it
                // overlapped the pad once the on-screen keyboard squeezed the
                // layout (field-reported 2026-08-06).
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .topBarLeading) {
                        pageControl
                    }
                    ToolbarItem(placement: .topBarTrailing) {
                        InfoButton { showInfo = true }
                    }
                }
                .sheet(isPresented: $showInfo) { infoSheet }
        }
        .onReceive(NotificationCenter.default.publisher(for: Self.sendRequested)) { _ in
            send()
        }
        // Hiding or deleting the pad on screen (in Settings, or by a sync
        // from another device) would otherwise leave the index past the end.
        .onChange(of: pages.count) { _, count in
            pageIndex = min(pageIndex, max(count - 1, 0))
        }
        // `virtualPadModifiersAcrossPads` off: a modifier must not stay on
        // after the pad that showed it is gone from the screen.
        .onChange(of: currentPage?.id) { _, _ in
            if !settings.virtualPadModifiersAcrossPads { latchedVKs.removeAll() }
        }
        // Turning the phone sideways takes the text field away with the rest
        // of the typing controls; the focus state has to follow, or the field
        // comes back focused (and the keyboard with it) on the way back.
        .onChange(of: verticalSizeClass) { _, newValue in
            if newValue == .compact { textFieldFocused = false }
        }
    }

    // MARK: Page control

    /// Which keys the top of the pad shows. **One adjustable element**, not a
    /// row of buttons or a menu: flick up or down to move through the pages
    /// and VoiceOver speaks the new one, which is a single gesture against a
    /// menu's open-pick-dismiss. A tap does the same thing for a sighted user,
    /// and the pad's own two-finger swipe is the fast path once the pages are
    /// known.
    private var pageControl: some View {
        Text(currentPage?.displayTitle ?? "No pads")
            .font(.subheadline.weight(.medium))
            .lineLimit(1)
            .contentShape(Rectangle())
            .onTapGesture { stepPage(by: 1) }
            .accessibilityElement()
            .accessibilityLabel("Pad")
            .accessibilityValue(currentPage?.displayTitle ?? "No pads")
            // Voice Control matches what is *visible*, and that is the pad's
            // title, not "Pad". Title first: it is the name Voice Control shows.
            .accessibilityInputLabels([currentPage?.displayTitle ?? "No pads", "Pad"])
            .accessibilityHint("Chooses which pad of keys is shown. Pads and the pad's gestures are set up in Settings.")
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { stepPage(by: 1) }
            .accessibilityAdjustableAction { direction in
                switch direction {
                case .increment: stepPage(by: 1)
                case .decrement: stepPage(by: -1)
                @unknown default: break
                }
            }
    }

    /// Wraps, unlike the pad's own swipe: a flick that runs off the end of an
    /// adjustable element is a dead end, while the pad answers an edge with a
    /// harder vibration the finger can feel.
    ///
    /// It says nothing itself — this is an adjustable element, so VoiceOver
    /// reads the new value out of `accessibilityValue` on its own, and the pad
    /// only announces page changes that came from its own swipe.
    private func stepPage(by delta: Int) {
        let count = pages.count
        guard count > 0 else { return }
        pageIndex = (pageIndex + delta + count) % count
    }

    // MARK: Layout

    /// The one and only chrome row, under the pad: text field, dismiss
    /// keyboard, keep text, Send. Everything but the field is icon-sized so
    /// the field keeps usable width on a phone, and the row sits right above
    /// the on-screen keyboard when it comes up.
    ///
    /// **Sideways on a phone the typing controls are gone** (field-requested
    /// 2026-08-10). Focusing the field in that orientation raises the
    /// on-screen keyboard, which leaves a strip of screen; removing the field
    /// is what makes it impossible to raise, so the pad keeps its height. Text
    /// typed upright survives and Send still delivers it (its hint spells out
    /// what). The live-typing button stays even there, so the mode can be left
    /// without turning the phone back.
    ///
    /// With live typing on, **Send and the keep-text pin are hidden**: the
    /// text is already gone by the time you could press either, and the field
    /// gets their width.
    private var controlRow: some View {
        HStack(spacing: 8) {
            if verticalSizeClass != .compact {
                typingControls
            } else {
                liveTypingToggle
            }
            if !settings.virtualInputLiveTyping {
                sendButton
                    .frame(maxWidth: verticalSizeClass == .compact ? .infinity : nil)
            }
        }
    }

    @ViewBuilder
    private var typingControls: some View {
        Group {
            TextField(settings.virtualInputLiveTyping ? "Type to the PC" : "Text to type", text: $text)
                .textFieldStyle(.roundedBorder)
                .focused($textFieldFocused)
                .textInputAutocapitalization(.never)
                // Autocorrect would rewrite a word *behind* the diff and send
                // the correction as a burst of backspaces and retypes. It was
                // already off; with live typing on it is load-bearing.
                .autocorrectionDisabled()
                // The diff runs here rather than in the binding's setter: this
                // hands over both the old and the new value, which is exactly
                // what "what changed" needs.
                .onChange(of: text) { _, newValue in
                    liveSend(to: newValue)
                }
                .onSubmit {
                    guard settings.virtualInputLiveTyping else { return }
                    sendImmediate(PadKey(vk: VK.return))
                    // Return dismisses the keyboard by default, which would
                    // end the typing session after one line.
                    textFieldFocused = true
                }
                .accessibilityHint(liveTypingOn
                    ? "Every character you type goes to the PC as you type it. Deleting sends Backspace, Return sends Enter."
                    : (settings.virtualInputKeepText
                       ? "Typed on the PC as part of the combination. With no modifiers it is sent as literal text, including umlauts. It is kept after sending, so Send repeats it."
                       : "Typed on the PC as part of the combination. With no modifiers it is sent as literal text, including umlauts."))
                // Emptying the field otherwise means holding Backspace on the
                // on-screen keyboard, character by character — and with "keep
                // text" on, the field is *meant* to stay filled, so clearing it
                // is a routine step, not an edge case. Offered only when there
                // is something to clear, so it never pads the action list of an
                // empty field. Silent on purpose: the value change is on the
                // focused element, and an announcement alongside it clips.
                .accessibilityActions {
                    if !text.isEmpty {
                        // Silent even with live typing on: this empties the
                        // local buffer, it does not un-type what the PC has
                        // already received. Backspacing it away is what does
                        // that, and that is the user's call, not a side effect
                        // of tidying the field.
                        Button("Clear text") { setTextSilently("") }
                    }
                }

            Button {
                textFieldFocused = false
            } label: {
                Image(systemName: "keyboard.chevron.compact.down")
            }
            .buttonStyle(.bordered)
            .disabled(!textFieldFocused)
            .accessibilityLabel("Dismiss keyboard")
            .accessibilityHint("Closes the on-screen keyboard")

            liveTypingToggle

            // Meaningless while live typing is on — there is no send for the
            // text to survive.
            if !liveTypingOn {
                Toggle(isOn: Binding(
                    get: { settings.virtualInputKeepText },
                    set: { settings.virtualInputKeepText = $0 }
                )) {
                    Image(systemName: settings.virtualInputKeepText ? "pin.fill" : "pin")
                }
                .toggleStyle(.button)
                // The button style carries the state visually (tinted) and as
                // the "selected" trait; the explicit value guarantees VoiceOver
                // speaks it either way, since nothing else on screen shows it.
                .accessibilityLabel("Keep text after sending")
                .accessibilityValue(settings.virtualInputKeepText ? "On" : "Off")
                .accessibilityHint("On: Send leaves the text in the field, so pressing Send again repeats it. Off: the field is cleared after each send.")
            }
        }
    }

    /// The mode switch, in the text row rather than in Settings for the same
    /// reason the keep-text pin is: it is flipped several times a session,
    /// unlike the set-and-forget pad settings.
    private var liveTypingToggle: some View {
        Toggle(isOn: Binding(
            get: { settings.virtualInputLiveTyping },
            set: { on in
                settings.virtualInputLiveTyping = on
                // Whatever is already in the field belongs to the old mode:
                // turning live typing on must not flush it to the PC, and
                // turning it off must not leave the mirror stale.
                liveMirror = text
                liveWarned = false
            }
        )) {
            Image(systemName: settings.virtualInputLiveTyping ? "bolt.fill" : "bolt")
        }
        .toggleStyle(.button)
        .accessibilityLabel("Send as you type")
        .accessibilityValue(settings.virtualInputLiveTyping ? "On" : "Off")
        .accessibilityHint("On: every character you type in the field goes to the PC immediately, deleting sends Backspace, and Return sends Enter — there is no Send button. Off: type a whole string and press Send.")
    }

    private var sendButton: some View {
        Button {
            send()
        } label: {
            Text("Send")
                .fontWeight(.semibold)
                .lineLimit(1)
                .fixedSize()
        }
        .buttonStyle(.borderedProminent)
        .disabled(!hasSomethingToSend)
        // The combination is spoken as the hint, so focusing Send tells you
        // what it delivers without a readout row of its own. Recomputed on
        // every focus, so it never goes stale as modifiers are toggled.
        .accessibilityHint(hasSomethingToSend
            ? "Sends \(comboDescription) to the Windows PC"
            : "Nothing selected to send")
    }

    /// The pad drives the modifiers and tints the ones that are on; Send reads
    /// the same state for its hint. Pad sends always wrap in them.
    @ViewBuilder
    private var pad: some View {
        if pages.isEmpty {
            // Every pad hidden or deleted. Not a dead end: say where they are.
            VStack(spacing: 8) {
                Image(systemName: "square.grid.3x3")
                    .font(.largeTitle)
                    .foregroundStyle(.secondary)
                    .accessibilityHidden(true)
                Text("No pads to show")
                    .font(.headline)
                Text("Show or add a pad in Settings, under Pads.")
                    .font(.subheadline)
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
            }
            .accessibilityElement(children: .combine)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else {
            keyPad
        }
    }

    private var keyPad: some View {
        VirtualKeyPad(
            settings: settings,
            pads: pages,
            pageIndex: pageIndex,
            latchedKeys: latchedVKs,
            onPageStep: { delta in
                let target = pageIndex + delta
                if pages.indices.contains(target) { pageIndex = target }
            },
            onSetLatched: { vk, on in
                if on { latchedVKs.insert(vk) } else { latchedVKs.remove(vk) }
            },
            onClearLatched: { latchedVKs.removeAll() },
            onSend: { key in sendImmediate(key) },
            onHoldBegin: { key in beginHold(key) },
            onHoldEnd: { key in endHold(key) }
        )
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    // MARK: Info sheet

    /// Explains the tab as it currently behaves — the text follows the pages
    /// that exist and the hold and haptics settings, so it never describes
    /// something the pad isn't doing right now.
    /// "Two-finger swipe left for the next pad, two-finger swipe right for the
    /// previous one; …" — whatever is assigned, or nothing.
    private var pagingGestureText: String {
        let next = VirtualKeys.gestures(doing: .nextPad, in: settings)
        let previous = VirtualKeys.gestures(doing: .previousPad, in: settings)
        let parts = [next.map { "\($0) for the next pad" }, previous.map { "\($0) for the previous one" }]
            .compactMap { $0 }
        guard !parts.isEmpty else { return "" }
        let sentence = parts.joined(separator: ", ")
        return sentence.prefix(1).uppercased() + sentence.dropFirst()
            + "; a harder vibration means there is no pad that way. "
    }

    /// Every assigned pad gesture, plus the wait-for-more-fingers window when
    /// it is on. Set up in Settings → Key pad → Gestures.
    private var gestureSummary: String {
        let lines = PadGesture.allCases.compactMap { gesture -> String? in
            let assigned = settings.gestureAction(for: gesture)
            return assigned.kind == .nothing ? nil : "\(gesture.displayName): \(assigned.spokenDescription.lowercased())"
        }
        var text = lines.isEmpty
            ? "No gestures are assigned on the pad."
            : "Gestures on the pad — \(lines.joined(separator: "; "))."
        if settings.virtualPadMultiFingerGrace > 0 {
            text += " The pad waits \(PadGesturesView.graceDescription(settings.virtualPadMultiFingerGrace)) after a finger lands before it speaks or sends, so a second finger arriving late still makes a gesture."
        }
        return text + " Change them in Settings, under Gestures."
    }

    private var infoSheet: some View {
        InfoSheet(title: "Virtual Input") {
            Section {
                Text("Touches on the pad act immediately; VoiceOver gestures are bypassed. Drag to hear the key under your finger, with a tick at each boundary, and lift to send it at once. Empty spaces on a pad are dimmed and silent, and lifting on one sends nothing. Landing a second finger cancels the drag, so nothing is sent.")
                Text("Modifiers — Control, Shift, Alt, Windows, AltGr, Caps Lock — are keys like any other, wherever a pad puts them; the shipped pads have them as their bottom two rows. Lift on one to turn it on or off." + (VirtualKeys.gestures(doing: .clearModifiers, in: settings).map { " A \($0) anywhere on the pad turns them all off." } ?? ""))
                Text(gestureSummary)
            } header: {
                SectionHeader("Key pad", systemImage: "square.grid.3x3.fill")
            }
            Section {
                Text(pages.isEmpty
                     ? "No pad is shown right now."
                     : "One pad is shown at a time: \(pageList). \(pagingGestureText)The pad control at the top left changes it too — flick up or down on it with VoiceOver.")
                Text("Pads are yours to change in Settings, under Pads: add, remove, hide or reorder them, change their rows and columns, and choose what each key sends, its name and its colour. A key can also send a fixed combination, such as Control + C. Pads sync between your devices through iCloud.")
                Text(settings.virtualPadModifiersAcrossPads
                     ? "Modifiers you turn on stay on when you change pads."
                     : "Changing pads turns every modifier off.")
            } header: {
                SectionHeader("Pads", systemImage: "rectangle.stack.fill")
            }
            Section {
                Text("Letters, digits and punctuation are not on the pad. They go in the text field instead, typed with the iPhone's own keyboard — which is faster than any keyboard we could draw on glass, and which Braille Screen Input and dictation already work with.")
                if liveTypingOn {
                    Text("Send as you type is on, so the field is a direct line to the PC: every character arrives the moment you type it, deleting a character sends Backspace, and Return sends Enter. There is no Send button — nothing is waiting to be sent. Modifiers that are on wrap every character and stay on, so with Caps Lock on you can type h, h, h and move heading to heading.")
                    Text("Clear text empties the field only; it does not take back what the PC already received. Backspace on the keyboard is what does that.")
                } else {
                    Text("Turn on Send as you type — the lightning button in the text row — to make the field a direct line instead: characters go to the PC as you type them, without a Send press. That is the mode for typing into something on the PC; leave it off to build one string and fire it in one go.")
                }
                Text("Text without modifiers is typed on the PC exactly as written, including umlauts, regardless of the PC's keyboard layout. With modifiers turned on, each character becomes its US-position key instead — shortcuts match keys, not characters — and characters without a US key are skipped and announced.")
                Text("For screen-reader navigation on the PC — Caps Lock plus H for headings, say — turn Caps Lock on at the pad, type the letter once, and turn on Keep text after sending: every further heading is then a single Send.")
                Text("To empty the field in one step, focus it with VoiceOver and use its Clear text action — swipe up or down to find it, then double tap.")
            } header: {
                SectionHeader("Letters and text", systemImage: "textformat")
            }
            Section {
                Text("Modifiers you turn on stay on and wrap every key you send, until you press them again, clear them, or press Send. A key that sends a fixed combination adds its own modifiers to the ones that are on. To hear what is active, move to the Send button at the bottom: its hint spells out the whole combination it would deliver.")
                Text("Caps Lock counts as a modifier here because that is what it is on the PC when a screen reader is running — NVDA's desktop layout uses it as the screen-reader key. Turn it on, then send a key, and the PC gets Caps Lock plus that key. To flip the lock itself instead, hold the Caps Lock zone until it is pressed down, then lift.")
            } header: {
                SectionHeader("Modifiers", systemImage: "option")
            }
            if settings.virtualPadRichHaptics {
                Section {
                    Text("Moving onto a key always vibrates exactly once, and how hard it vibrates tells you the key's state: the usual light tick if it is off, a firmer knock if it is turned on, a hard knock if it is being held down on the PC. So you can feel what is already on while exploring, without waiting for it to be spoken.")
                    Text("This can be turned off under Key pad in Settings, leaving the same light tick for every key. The vibrations that mark holding a key down are separate and always on.")
                } header: {
                    SectionHeader("What the vibrations tell you", systemImage: "waveform")
                }
            }
            if settings.virtualPadHoldEnabled {
                Section {
                    Text("Press and keep holding any key on the pad. After \(VirtualKeys.secondsDescription(settings.virtualPadHoldDelay)) it is pressed down on the PC and stays down until you lift, with a firm vibration to mark the moment: that is how you get key repeat, such as holding Backspace to delete a run of text or Down to keep scrolling. On the pad the key gets a strong coloured background while it is down.")
                    Text("Holding works on modifiers too, which is how to send a plain Caps Lock press and flip the lock itself. The timing and the spoken cues can be changed in Settings; the vibrations stay either way.")
                } header: {
                    SectionHeader("Holding a key", systemImage: "hand.tap.fill")
                }
            }
            Section {
                if liveTypingOn {
                    Text("Send as you type is on, so there is no Send button for text. Keys sent from the pad still go straight out, wrapped in whatever modifiers are on, and a two-finger double tap with the field empty sends the modifiers by themselves.")
                } else if settings.virtualInputKeepText {
                    Text("Send — or a two-finger double tap anywhere on this tab — delivers the modifiers that are on plus the typed text. Keep text after sending is on, so the modifiers reset but the text stays in the field: pressing Send again repeats it. Clear the field yourself, or turn the button off, when you are done with that text.")
                } else {
                    Text("Send — or a two-finger double tap anywhere on this tab — delivers the modifiers that are on plus the typed text, then resets both. To repeat the same text, turn on Keep text after sending, the button just left of Send.")
                }
                Text("Sending needs forwarding: if it is off, Send turns it on and asks you to send again once connected. Keys sent straight from the pad are silent when they work; you only hear a message when something failed.")
            } header: {
                SectionHeader("Sending", systemImage: "paperplane.fill")
            }
        }
    }

    /// The page names, spoken as a list: "Navigation, Editing and Function
    /// keys".
    private var pageList: String {
        VirtualKeys.spokenList(pages.map(\.displayTitle))
    }

    // MARK: Combination state

    /// What gets pressed around whatever is sent, in the canonical order the
    /// modifier block shows them.
    private var wrapKeys: [CatalogKey] {
        KeyCatalog.modifiers.filter { latchedVKs.contains($0.vk) }
    }

    /// What goes down around one pad key: the modifiers that are on plus the
    /// key's own fixed ones, in canonical order, never the key itself.
    private func wrap(for key: PadKey) -> [UInt16] {
        KeyCatalog.orderedModifiers(latchedVKs.union(key.modifiers)).filter { $0 != key.vk }
    }

    private var hasSomethingToSend: Bool {
        !latchedVKs.isEmpty || !text.isEmpty
    }

    /// Human-readable spelling of exactly what Send will do, e.g.
    /// "Control + Shift + Escape" or "Control + “c”" or "“hello”".
    private var comboDescription: String {
        var parts = wrapKeys.map(\.spokenName)
        if !text.isEmpty { parts.append("“\(text)”") }
        return parts.isEmpty ? "Nothing selected" : parts.joined(separator: " + ")
    }

    // MARK: Sending

    /// Immediate path for the pad: exactly one key, wrapped in whatever is on.
    /// Success is fully silent (the pad adds its own haptic) and nothing
    /// resets; modifiers only clear via Send, pressing them again, or the
    /// pad's clear gesture. A failure doesn't flip forwarding on — it just
    /// says the key was not sent.
    private func sendImmediate(_ key: PadKey) {
        guard bridge.forwardingEnabled else {
            announce("\(key.spokenLabel) not sent. Forwarding is off.")
            return
        }
        guard bridge.status.isConnected else {
            announce("\(key.spokenLabel) not sent. \(bridge.status.announcement)")
            return
        }
        let wrap = wrap(for: key)
        for vk in wrap { bridge.sendKey(vk: vk, pressed: true) }
        tap(key.vk)
        for vk in wrap.reversed() { bridge.sendKey(vk: vk, pressed: false) }
    }

    /// The pad's hold: the key goes *down* on the PC and stays down until the
    /// finger lifts, so it repeats there (hold Backspace to eat a word). The
    /// repeat is generated by the Windows agent, at the PC's own delay and
    /// rate — Windows itself never repeats injected keys. The modifiers that
    /// are on are pressed around it exactly as they wrap a tap, the held key
    /// itself excluded, since a modifier can be on and then held. Returns
    /// false when nothing was sent, so the pad doesn't claim a key is down
    /// that never went out.
    private func beginHold(_ key: PadKey) -> Bool {
        guard bridge.forwardingEnabled else {
            announce("\(key.spokenLabel) not held down. Forwarding is off.")
            return false
        }
        guard bridge.status.isConnected else {
            announce("\(key.spokenLabel) not held down. \(bridge.status.announcement)")
            return false
        }
        let wrap = wrap(for: key)
        for vk in wrap { bridge.sendKey(vk: vk, pressed: true) }
        holdWrap = wrap
        heldKey = key
        bridge.sendKey(vk: key.vk, pressed: true)
        return true
    }

    /// Let go of a held key and the wrap that went down with it. Releasing in
    /// reverse is the same discipline the tap path uses, so the PC never sees
    /// a modifier outlive the key it was modifying.
    private func endHold(_ key: PadKey) {
        guard heldKey?.id == key.id else { return }
        bridge.sendKey(vk: key.vk, pressed: false)
        for vk in holdWrap.reversed() { bridge.sendKey(vk: vk, pressed: false) }
        heldKey = nil
        holdWrap = []
    }

    /// Type a run of characters on the PC, inside whatever modifier wrap is
    /// already pressed. Returns how many characters had no US-position key and
    /// were skipped — only possible while modifiers are on, since the plain
    /// path is unicode and can carry anything.
    ///
    /// Shared by Send and live typing so the two can never disagree about what
    /// a character means.
    private func typeCharacters<S: StringProtocol>(_ characters: S, wrapped: Bool) -> Int {
        guard wrapped else {
            // Layout-proof: the agent injects the codepoint itself, so umlauts
            // arrive whatever the PC's layout is.
            for scalar in characters.unicodeScalars { bridge.sendCharacter(scalar) }
            return 0
        }
        // Shortcut semantics: US-position keys, like physical capture.
        var skipped = 0
        for character in characters {
            guard let key = USCharVK.key(for: character) else {
                skipped += 1
                continue
            }
            let wrapInShift = key.shift && !latchedVKs.contains(VK.shift)
            if wrapInShift { bridge.sendKey(vk: VK.shift, pressed: true) }
            tap(key.vk)
            if wrapInShift { bridge.sendKey(vk: VK.shift, pressed: false) }
        }
        return skipped
    }

    /// Move the field without live typing noticing. Used for edits the PC must
    /// not see — clearing the buffer, and Send's own reset — by advancing the
    /// mirror in the same breath, so the diff comes out empty.
    private func setTextSilently(_ value: String) {
        text = value
        liveMirror = value
    }

    /// Live typing: send exactly what changed in the field, as worked out by
    /// BridgeCore's `LiveTypingDiff` (a common prefix: appends and backspaces
    /// off the end, and an edit in the middle re-types the tail — tested
    /// there). Deletions go as **plain Backspace, never wrapped**: deleting
    /// is an edit, not a shortcut, and Caps Lock plus Backspace is not what
    /// anybody meant.
    private func liveSend(to newValue: String) {
        guard liveTypingOn, liveMirror != newValue else { return }
        // Always advance the mirror, success or not: replaying a keystroke the
        // next time round would be worse than dropping it.
        defer { liveMirror = newValue }
        guard bridge.forwardingEnabled else {
            warnLiveOnce("Not typed on the PC. Forwarding is off.")
            return
        }
        guard bridge.status.isConnected else {
            warnLiveOnce("Not typed on the PC. \(bridge.status.announcement)")
            return
        }
        liveWarned = false

        let diff = LiveTypingDiff(from: liveMirror, to: newValue)
        let added = diff.typed

        for _ in 0..<diff.backspaces { tap(VK.back) }

        if !added.isEmpty {
            let wrap = wrapKeys.map(\.vk)
            for vk in wrap { bridge.sendKey(vk: vk, pressed: true) }
            let skipped = typeCharacters(added, wrapped: !wrap.isEmpty)
            for vk in wrap.reversed() { bridge.sendKey(vk: vk, pressed: false) }
            if skipped > 0 {
                announce("\(skipped) characters have no US key in a shortcut and were skipped")
            }
        }
    }

    private func warnLiveOnce(_ message: String) {
        guard !liveWarned else { return }
        liveWarned = true
        announce(message)
    }

    private func send() {
        if liveTypingOn, !text.isEmpty {
            announce("Live typing is on. The text is sent as you type it.")
            return
        }
        guard hasSomethingToSend else {
            announce("Nothing selected to send")
            return
        }
        guard bridge.forwardingEnabled else {
            // Sending rides the same connection as forwarding. Turn it on
            // (which connects) and let the user re-trigger once connected —
            // queuing the combo for later would fire it unexpectedly.
            bridge.forwardingEnabled = true
            announce("Connecting to the PC. Send again once connected.")
            return
        }
        guard bridge.status.isConnected else {
            announce("Cannot send. \(bridge.status.announcement)")
            return
        }

        let sentDescription = comboDescription
        let wrap = wrapKeys.map(\.vk)
        for vk in wrap { bridge.sendKey(vk: vk, pressed: true) }

        var skippedCharacters = 0
        if !text.isEmpty {
            skippedCharacters = typeCharacters(text, wrapped: !wrap.isEmpty)
        }

        for vk in wrap.reversed() { bridge.sendKey(vk: vk, pressed: false) }

        // Reset so the next combination starts clean: modifiers off, text
        // cleared — unless the text is pinned, in which case it stays put so
        // the same keystroke can be fired again with a single Send.
        latchedVKs.removeAll()
        if !settings.virtualInputKeepText { setTextSilently("") }

        var confirmation = "Sent \(sentDescription)"
        if skippedCharacters > 0 {
            confirmation += ". \(skippedCharacters) characters have no US key in a shortcut and were skipped"
        }
        announce(confirmation)
    }

    private func tap(_ vk: UInt16) {
        bridge.sendKey(vk: vk, pressed: true)
        bridge.sendKey(vk: vk, pressed: false)
    }

    /// Queued so it never clips speech VoiceOver is producing — see
    /// `postQueuedAnnouncement`.
    private func announce(_ message: String) {
        postQueuedAnnouncement(message)
    }
}
