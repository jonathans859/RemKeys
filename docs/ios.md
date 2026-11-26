# iOS app

Shared architecture and the accessibility rules: [`../CLAUDE.md`](../CLAUDE.md).

## Capture (`KeyboardCapture.swift`)

- A `UIViewRepresentable`-hosted `CaptureView` holds first responder and reads raw
  `pressesBegan/Ended/Cancelled`. Not `UIKeyCommand` as the *main* path — it gives
  no key-up and no individual modifiers.
- **Two capture sources, merged** (`GameControllerCapture.swift`). `pressesBegan`
  stays primary; `GCKeyboard`'s `keyChangedHandler` runs beside it because it reads
  the keyboard below the responder chain, so it still sees the Cmd chords UIKit
  never delivers. It is *not* the sole source — that handler has a history of
  silently never firing on real devices (SDL #6465).
  `CaptureView.report(_:pressed:from:)` merges them by counting **holders per HID
  usage** (BridgeCore's `KeyHolders`, unit-tested there): down on the first source
  to report it, up when the last lets go. So a key
  both see is forwarded once, and a dead `GCKeyboard` changes nothing. A release
  whose press was never forwarded (held while forwarding was off, e.g. the toggle
  shortcut's own modifiers) is dropped, not sent: a lone Alt up focuses the
  Windows menu bar. `GCKeyCode`
  raw values *are* HID usages, so both resolve through the same `HIDToVK` table.
- Two gates the HID source needs and the responder chain gave for free: it forwards
  only while the capture view is first responder (it is delivered app-wide, so
  otherwise it would forward what the user types into the app's own text fields),
  and the toggle shortcut is detected on it too, before `report`, or its key would
  type itself on the PC.
- **Toggle-shortcut detection runs on every path that can see the key**:
  `pressesBegan`, the HID source and the claimed-chord handler, because a Cmd chord
  shortcut reaches only the last two and the HID source may report a key before
  UIKit does. `shortcutPressHolders` turns the two sources' copies of one press
  into one toggle, and swallows every down and up of that press. **Caps Lock counts
  only while physically held**: `.alphaShift` is the *lock state*, so matching on
  it made every Caps Lock press (the NVDA key) flip whether the shortcut matched.
  The recorder follows the same rule.
- **No "priority override" exists, and none is needed.** The documented mechanism
  (WWDC21 10260) is already in place: presses reach the first responder's
  `pressesBegan` before the system acts, and the focus engine only handles presses
  passed up via `super`. Claimed keys never call super, so Tab and arrows are
  forwarded, not eaten. Don't re-add
  `wantsPriorityOverSystemBehavior(forPressesEvent:)` — UIKit has no such method;
  the only public one is a property on `UIKeyCommand`, which we deliberately don't
  use. System-reserved chords (Cmd-H, Cmd-Space) never reach any app: an iOS limit.
- **First-responder reclaim**: `CaptureView.requestReclaim()` posts a notification
  the active capture view answers by re-taking first responder. Called after the IP
  field or a sheet steals focus.
- **Foreground-only, by iOS design** — no background entitlement exists. The idle
  timer is held off while forwarding.
- **`.inactive` is not a reason to stop.** Only `.background` ends the session;
  Control Center, the app switcher and a call banner are all `.inactive` and none is
  the user leaving. `.inactive` instead **lets go of every held key**
  (`BridgeClient.releaseHeldKeys()` + `CaptureView.requestForgetHeldKeys()`):
  presses stop being delivered under a system overlay, so a key physically down
  right then may never report its release — and a key the capture view still
  believes held would block its own next press. An extra key-up on the PC is
  harmless; a stuck one is not. Returning to `.active` calls `requestReclaim()`.

### SDK 26 Cmd-chord theft

Since the iOS 26 SDK the system consumes Cmd chords (Cmd+B/I/U, Cmd+A/C/V/X/Z/F, …)
**before `pressesBegan`** — field-verified, with Windows-side injection exonerated
by a `RegisterHotKey` probe fed agent-identical scancode INPUTs.

**Two fixes already failed in the field — don't re-try either on its own**:
stripping the auto-built main menu via app-delegate `buildMenu(with:)`, and claiming
the chords back with priority `UIKeyCommand`s in `CaptureView.keyCommands`. Both are
kept as belts; the actual carrier is the **`GCKeyboard` source, which sits below the
layer doing the stealing**. What went with it:

- `keyCommands` is not gated on `forwardingEnabled`: UIKit collects key commands
  when the responder chain changes, not per keystroke, so a list that was empty when
  the view took first responder plausibly stayed empty all session. Safe because the
  app's text fields are never *below* the capture view in the chain.
- `AppDelegate` also removes the menu groups **upfront** via
  `UIMainMenuSystem.shared.setBuildConfiguration` in
  `didFinishLaunchingWithOptions`; `buildMenu(with:)` runs after the menu is built
  and its chords reserved, which is likeliest why it changed nothing.
- A claimed chord does not forward its synthetic `USCharVK` down+up while the HID
  source is live, or the key types twice.
- Diagnostics carry **HID capture / Last HID key / Command chords claimed**, so one
  field test says which layer a missing chord died at: "Last key seen" is UIKit,
  "Last HID key" is `GCKeyboard`, a chord in neither never reached the app.

### Screen curtain

Start-tab button, overlay in `RootTabView`: a full-screen black overlay, the battery
saver for long sessions (on OLED iPhones black pixels are off). Double-tap dismisses;
the idle timer is held while forwarding *or* curtained, and capture keeps working
underneath. Overlays (Control Center, notifications) are `.inactive` and keep it up;
`.background` (locking, home, switching apps) takes it down.

- **It never touches `UIScreen.brightness`.** It used to drop it to 0, and a lock
  with the curtain up left the **lock screen** dark until unlock (field reports
  2026-11-08). The on-device curtain log settled why, after three fixes that only
  moved the symptom:
  - Once locking starts, iOS ignores the app's writes: "set 0.84, reads 0.00" at
    `.inactive`, at `.background` and on the brief `.active` the lock passes
    through. The 0 stays as the phone's own brightness (Control Center showed 0).
  - After unlock the app's restore lands at once, but the lock screen in between
    shows the saved 0, and nothing the app does can change that: it isn't
    frontmost, and a press of the side button can't be seen coming.
  - `UIScreen.brightness` reports the last value *set*, not the panel, so "reads"
    lines from a write that was ignored can still look fine.

  So the brightness half was dropped (the user chose this). Only LCD models (SE, XR,
  11) lose some saving.
- **Offered with VoiceOver on too**: its own Screen Curtain is a different switch in
  a different place. The overlay is one labeled element with an accessibility
  action, and the `TabView` under it is `.accessibilityHidden(curtainActive)`.
- **`autoScreenCurtain`** (off by default) raises the curtain the first time a
  session reaches the PC **with a hardware keyboard connected** (`GCKeyboard.coalesced`;
  field-requested 2026-11-08 — without a keyboard you are about to use Virtual
  Input). A keyboard connecting later in the session raises it then
  (`GCKeyboardDidConnect`). **Once per session** (`curtainAutoRaised`, reset when
  forwarding stops) so a reconnect never re-blacks a screen the user just asked to
  see, and **only from the Start tab**, since connecting from Virtual Input means the
  user is about to touch the pad.

### Saved connections (`ConnectionStore`, `SavedConnection` in BridgeCore)

The Start tab's "Windows PC" section lists saved `host:port` pairs above the IP
and port fields, with **Add connection** below them saving whatever the fields
hold (no duplicates; disabled with no address). Tapping a row copies it into
`targetHost`/`targetPort`, which stay the only thing the client reads, and a
session in progress reconnects to the new target at once. The current one has a
checkmark *and* the Selected trait. Delete comes only from `onDelete`
(VoiceOver's own Delete action; swipe to delete for touch), with no extra
accessibility actions, so nothing is offered twice. No reordering, by request.

**Optional friendly name.** A Name field sits under Port. A named row shows (and
VoiceOver labels it with) the name, with the address as the second line and the
accessibility value. The label is the visible name, so Voice Control can say
"Tap Office PC". Renaming needs no extra UI: selecting a row fills the Name field,
and the button below reads **Rename connection** once the name differs from the
saved one (**Connection saved**, disabled, when nothing would change). Saving an
address that's already in the list renames it rather than adding a duplicate.
Typing a different address resets the Name field to that address's saved name, or
clears it, so a new PC doesn't inherit the old one's name.

**Synced between iPhone and iPad** through the same iCloud key-value store as the
pads, following the same rules (see "Sync" below): one key per connection
(`conn.<FNV-1a hash of host:port>`, because KVS keys cap at 64 bytes and a
hostname doesn't), additive push, deletes via `cloudKnownIDs`/`locallyDeleted`,
order by when each was added. The name is the one editable part, so each
record carries `modified` and the newer one wins (records written before names
existed decode with no name and `modified` = `added`). **The Mac keeps its own local list** (`docs/macos.md`), since the Mac
target can't carry the iCloud entitlement.

## Virtual Input tab (`VirtualInputView.swift`, `VirtualKeyPad.swift`)

On-screen key sender, VoiceOver-first. Rebuilt small after the full PC-keyboard
layout was field-rejected as "barely functional for a blind person", then (2026-11)
made **user-editable**: the user builds their own pads in Settings → Pads. The
concept still holds: **the pad carries the keys the iPhone's own keyboard doesn't
have, the iPhone's keyboard carries the letters, and nothing on the pad should be
smaller than a thumb.**

The diagnosis behind the small pad, so it isn't re-litigated: the problem was never
*which* keys were on the pad but zone size and addressability. In portrait a
twelve-key band gives 29 pt zones and a 60-key keyboard 23 pt, against Apple's
44 pt minimum — a zone narrower than a fingertip can only be found by sweeping and
listening. Three columns made every zone a corner, an edge middle or the centre.
That is now the **default** rather than a rule: the user may build a 2 × 2 or a
4 × 6, and the editor's limits (below) are what keep zones thumb-sized.

### Pads (`BridgeCore`: `Pad`, `PadKey`, `KeyCatalog`, `DefaultPads`, `PadStore`)

- **A pad is a rows × columns grid, 1–4 columns and 1–6 rows** (`Pad.columnRange`,
  `rowRange`) — the field-chosen conservative range: past 4 columns a portrait
  phone drops below 44 pt. Keys are `PlacedKey`s — a **rectangle**: row, column,
  `columnSpan`, `rowSpan` (field-requested 2026-11-08: span "in any direction", not
  only along a row). That is how the default Editing pad keeps a double-width Enter;
  a 1 × 3 tall key works the same way. The JSON keeps the width under its old name
  `span`, and a record without `rowSpan` reads as one row tall. A cell no key covers is a **gap**: drawn dimmed, **silent**
  under the finger (no speech, no tick — field choice), and lifting there sends
  nothing.
- **Every edit validates a candidate layout** (in bounds, no overlap) and keeps it
  only if valid, so no sequence of edits can corrupt a pad; decoding is tolerant
  (unknown colour → Default, an unreadable key drops only that key).
- **A key sends one Windows key, optionally with fixed modifiers** (a chord such as
  Ctrl+C, wrapped together with whatever modifiers are latched), under an optional
  **custom label that is both shown and spoken** — so the visible and accessibility
  labels never diverge. Colour comes from a **named palette** (`PadKeyColor`, mapped
  to system colours in `VirtualKeys.swift`) so every colour has a spoken name. The
  fill is the colour at **full strength** with black or white text by WCAG contrast
  (`restingText`); a 38% wash was field-rejected (2026-11-08) as too grey to tell the
  colours apart.
- **Modifiers are ordinary keys.** The fixed modifier block (and its
  `modifierBlockFraction`) went with editable pads, by decision: a bare modifier key
  toggles on lift (`PadKey.togglesModifier`), a modifier *with* fixed modifiers is a
  chord and sends. Whether a latched modifier survives swiping to another pad is
  **`virtualPadModifiersAcrossPads`**, on by default (the old behaviour, since the
  block never moved).
- **Defaults** (`DefaultPads`) are the old pages with the six modifiers as their
  bottom two rows: Navigation 3 × 5, Editing 3 × 5 (Menu + double-width Enter),
  Function keys 3 × 6, Extended function keys 3 × 6 **hidden** — seeded visible from
  the retired `virtualPadExtendedFKeys` on upgrade. Equal row heights now, so the
  modifiers sit a little differently on the 5- and 6-row pads; that is the accepted
  cost of making them ordinary keys. Defaults only come back via **Restore default
  pads**, never on an app update.
- **The Navigation layout still justifies the default shape**: Up on the top edge,
  Down on the bottom, Left and Right at the sides, Enter in the centre, Home/PgUp and
  End/PgDn in the corners. The position of the key *is* its meaning.
- **Paging**: the visible pads, in list order. Whatever gesture is assigned Next/
  Previous pad (default two-finger swipe left/right), or the **adjustable pad
  control** in the toolbar (one element, flick up/down). The pad reports the step
  (`onPageStep`) rather than owning the index, so the two can't disagree. No
  visible pads → a "No pads to show" message pointing at Settings.

### Pad gestures (`PadGestures.swift` in BridgeCore, `PadGesturesView.swift`)

Settings → Key pad → **Gestures** (field-requested 2026-11-13). Each multi-finger
gesture maps to Nothing / Next pad / Previous pad / Clear modifiers / **Send a key**
(any catalog key plus fixed modifiers, sent down the pad's own path: latched
modifiers wrap it, a bare modifier toggles, and the key name is announced since
nothing was spoken before it).

- Gestures: two- and three-finger swipes ×4 directions, two- and three-finger
  single/double/triple taps, and a **two-finger twist** left/right — the
  rotor motion, one step per 36°, repeating while the twist goes on and stepping
  back when it turns back. **No one-finger gestures**: one finger is how keys are
  found, and a flick is indistinguishable from a fast drag that ends on a key.
- Defaults = the old fixed set (two-finger swipe left/right pages, two-finger tap
  clears). Stored as one JSON map merged over the defaults, so a gesture added later
  arrives with its default; an unknown action kind decodes as Nothing.
- **Only assigned gestures get a recognizer**, and a tap requires only the
  *assigned* longer taps with the same fingers to fail — an unused double tap costs
  the single tap no wait. All recognizers: `cancelsTouchesInView = false` (the hold
  machine needs real touch ends) and `delaysTouchesEnded = false` (lift-to-send
  must not wait for a two-finger recognizer to give up).
- **Wait for more fingers** (`virtualPadMultiFingerGrace`, 0–300 ms, off by
  default) answers "with two fingers I hit a key before the swipe registers": the
  first finger stays silent for the window; a second finger inside it aborts
  everything, **including a first finger that already lifted** (its key is held in
  `pendingLiftKey` until the window ends). A tap that finishes inside the window is
  announced and acted on when it ends. Off by default because it delays every
  key's first announcement.
- **Unverified on device**: whether VoiceOver passes three-finger gestures (its own
  scroll / speak-screen / screen-curtain chords) and the two-finger twist (its
  rotor) through to an `.allowsDirectInteraction` element. Nothing documents it.
- **Letters are not on the default pads** — the iOS keyboard, with Braille Screen
  Input and dictation behind it, is already fast and already mastered. They *can* be
  put on a pad now; single-letter screen-reader navigation is still best as Caps Lock
  + the letter typed once + sticky text.

### Pad editor (`PadListView.swift`, `PadEditorView.swift`, `PadKeyEditor.swift`)

Settings → Key pad → **Pads** → list → editor. Built from the user's spec: the keys
are **normal buttons arranged as on the pad** (a small custom `Layout`,
`PadGridLayout`, because SwiftUI's `Grid` spans columns but not rows) — the opposite of the live pad's single element, because here every key
must be its own VoiceOver stop.

- **VoiceOver hears exactly one list of actions** (field-reported 2026-11-08: "Hide"
  three times, "Delete" twice). Swipe actions are exposed to VoiceOver by themselves,
  and a context menu or `Menu` beside named actions duplicated them. So while
  VoiceOver runs (`accessibilityVoiceOverEnabled`), list rows leave their swipe and
  context-menu builders empty, and editor cells are plain buttons (double tap = edit
  key / add key) instead of `Menu`s. Touch users keep the menus and swipes.
- **Every operation is reachable without a special gesture**: tapping a key opens
  its `Menu`; the same operations are VoiceOver custom actions on it; list rows also
  have context menus, swipe actions and edit-mode reorder. Impossible actions are
  **disabled in the menu and absent from the VoiceOver actions** (tried on a copy of
  the pad first) rather than offered and refused.
- **Resizing works from every edge**: Extend left/right/up/down and Shrink from
  left/right/top/bottom (a "Size" submenu; flat VoiceOver actions, only the ones that
  fit), announcing the new size and top-left cell. The key sheet has Width and
  Height steppers.
- **Moving has two ways, both announced**: Move up/down/left/right (swaps with the
  neighbours on that side, which must fit within this key's extent across the move —
  its rows for a sideways move, its columns for an up/down one; a bigger one refuses
  with "A bigger key is in the way"), and **Pick up → Place here**, during
  which every cell is a one-tap drop target. After a move VoiceOver focus is put back
  on the key that moved (`@AccessibilityFocusState`), not on whatever took its place.
- Colour cycles via "Next/Previous colour" actions (rotor actions can't hold a
  submenu); the menu has a full picker.
- **Shrinking the grid asks first** when it would delete keys (`Pad.keysLost`); keys
  that only cross the new right edge are narrowed, not deleted.
- **Deleting a pad and Restore default pads confirm**, because both reach every
  device through iCloud.

### Sync (`PadStore`)

UserDefaults is the source of truth for reads (key `virtualPads`), mirrored to the
**iCloud key-value store** — entitlement on the **iOS target only**, generated by
XcodeGen (from `project-ios.yml`) into `apps/iOS/RemKeys.generated.entitlements` (the Mac target must not
gain an App-ID capability; see the CI skill's "no devices" trap). The rules, all
covered by `PadStoreTests` with a two-device fake:

- One key per pad (`pad.<uuid>`) plus `padOrder`; **newer `modified` wins**, per pad
  and for the order, and a record is only written over an older one.
- **Never-edited records are never pushed** (`Pad.neverEdited`), and the defaults
  have **fixed UUIDs**, so a fresh install neither publishes its defaults over edited
  ones nor shows every default twice.
- Deletes without tombstones: `cloudKnownIDs` tells "deleted elsewhere" from
  "created here, not pushed yet"; an untouched default missing from a newer remote
  order was deleted elsewhere; `locallyDeleted` stops a late cloud copy resurrecting.
- Restore stamps the defaults *now*, so it beats older edits on other devices.
- **An empty cloud proves nothing.** A real delete always rewrites `padOrder`, so
  no order and no pads means signed out or a replaced account, and "known, missing
  now" is not taken as a delete. Connections have no order record, so their push
  writes a never-removed `connectionsInUse` marker for the same purpose.
- **An account change starts over**: `KeyBridgeApp` reads
  `NSUbiquitousKeyValueStoreChangeReasonKey`, and on `…AccountChange` both stores
  clear `cloudKnownIDs` and `locallyDeleted` and merge as a first sync (Apple
  replaces the store's contents then). Local records are kept and pushed into the
  new account. Not yet seen on a device: whether a switch made while the app was
  closed is still reported as an account change at the next launch.
- Merge at launch **and** on `didChangeExternallyNotification` (`KeyBridgeApp`).

### Touch and feedback

- **Direct-touch pad**: ONE accessibility element (never per-zone regions — that
  breaks explore-by-touch around it) with `.allowsDirectInteraction` +
  `[.silentOnTouch]`, giving **instant pass-through with no activation step**
  (`.requiresActivation` was field-rejected as an extra hop). Drag announces the key
  under the finger (interrupting + haptic tick), lift sends it, lift on a modifier
  toggles it, a gap is silent and sends nothing, an extra finger mid-drag aborts.
  Multi-finger gestures are configurable — see "Pad gestures" above.
- **Without VoiceOver, every key is its own accessibility element** (a button at
  its own frame, label = the visible name, the spoken form as a second Voice
  Control input label, On/Off value for modifiers). Switch Control, Voice Control
  and Full Keyboard Access can't use direct touch and could otherwise reach only
  the pad's centre. Activation is a short press, never a hold. iOS can't report
  Voice Control or Full Keyboard Access, so VoiceOver's own status is the switch.
  Not yet tried on a device.
- **Key labels follow Dynamic Type** (`UIFontMetrics`, `.body`), from the
  zone-sized default up to ~45% of the row height, still shrinking long names to fit.
- State is a **filled background** — half-strength tint = on, solid tint = down on
  the PC, both with a thicker border — not tinted text, which was too quiet to find
  at a glance. A key's palette colour is its *resting* fill at full strength, with
  contrast-picked black or white text; the live states override the fill and a
  coloured key keeps its colour as the border while on. Outlines use **`label` at 45% alpha, not `UIColor.separator`**
  (a hairline meant to divide rows of text, which left the keys looking borderless).
  A key that is *down* takes a solid `label` border, or the border vanishes into its
  own fill.
- **Haptics carry key state while dragging** (`virtualPadRichHaptics`, on by
  default): **one zone, one vibration**, and its *strength* is the state — selection
  tick = off, `.medium` = turned on, `.rigid` = down on the PC. Both alternatives
  were field-rejected: a second, delayed pulse (cancelled by the hold countdown, and
  two ticks 0.08 s apart merge into one buzz anyway), and the multi-pulse vocabulary
  itself, because pulses must be counted and told apart mid-drag while one harder
  pulse is read instantly. No row cue, deliberately. Generators are `prepare()`d in
  `touchesBegan` so a drag's first boundary isn't the sluggish one.
- **Press and hold is one stage** (`virtualPadHoldEnabled`, `virtualPadHoldDelay`,
  default 0.8 s from the touch): the key is **pressed down on the PC** until the
  finger lifts, so it repeats there — the repeat comes from the Windows agent
  (`KeyRepeater`). The earlier "latch any key on" stage went with the rebuild, since
  every modifier now has a permanent zone. A refused hold (offline) simply spends the
  press; no latch is left behind. Because the delay's meaning changed (from touch,
  not from the latch), it stores under a **new key**, `virtualPadHoldFromTouch`.
  `virtualPadHoldSpeech` makes the hold spoken as well as felt.
- **Caps Lock counts as a modifier**, not an ordinary key: on the PC it *is* one in
  the case that matters, since NVDA's desktop layout uses it as the screen-reader key
  and that only works if it wraps the key it modifies. The plain press that flips the
  lock is still reachable — hold until the key goes down, then lift.
- **The pad must live OUTSIDE any scroll container.** A scroll-view ancestor delays
  touch delivery and cancels moved touches, killing drag-to-hear/lift-to-send under
  direct touch — one build shipped it inside a Form section and the pad was dead.
- **Sizing:** the representable implements `sizeThatFits(_:uiView:context:)`
  returning the proposal; without it a `UIViewRepresentable` with an
  `intrinsicContentSize` is sized to that and **centred** inside
  `.frame(maxHeight: .infinity)` rather than filling it. Any **resize aborts the
  press** (`layoutSubviews` compares against the last laid-out size) — rotation moves
  every zone out from under a finger that is already down.

### Sending

- **Picks Windows keys directly** (`KeyCatalog`) — no `ModifierMapping`; AltGr is
  just `VK_RMENU`. Which keys toggle instead of sending is a property of the *key*
  (`PadKey.togglesModifier`). A pad key's wrap is latched ∪ its fixed modifiers, in
  `KeyCatalog.modifiers` order, never the key itself.
- Sending rides the same connection as forwarding. If forwarding is off, Send turns
  it on and asks the user to re-trigger — deliberately no queuing of the combo.
- Text: **no modifiers → `char` unicode lines** (layout-proof, umlauts work);
  **with modifiers → US-position VKs** via `USCharVK` (shortcut semantics,
  Shift-wrapped as needed, unmappable characters skipped and announced).
- **Sticky text** (`virtualInputKeepText`, off by default) keeps the field's contents
  after Send, for single-letter screen-reader navigation on the PC (`h` for headings)
  where retyping the letter was the whole cost. Modifiers still reset on Send either
  way. Its toggle lives **in the text row**, not in Settings — it is flipped several
  times per session.
- **Live typing** (`virtualInputLiveTyping`, off by default) makes the field a
  **direct line**: each character goes out as typed, each deletion sends a plain
  Backspace, Return sends Enter, and **Send and the keep-text pin are hidden**
  because neither has anything left to do. That is the mode for *typing at* the PC.
  Modifiers keep wrapping every character and deliberately **do not reset**, so Caps
  Lock + h + h + h walks headings. Mechanics: the change is diffed against a
  **`liveMirror`** of what the PC actually received, not `onChange`'s old value —
  that is what lets a programmatic edit be invisible (`setTextSilently` moves both),
  so Clear text empties the buffer without un-typing and Send's reset doesn't replay.
  The diff is a **common prefix**: exact for append and backspace-off-the-end,
  re-types the tail on a mid-string edit. Deletions are **never wrapped in
  modifiers** — deleting is an edit, not a shortcut. `autocorrectionDisabled` stops
  being cosmetic here: a correction rewrites a word behind the diff and goes out as a
  burst of backspaces and retypes. Failures warn once per outage (`liveWarned`).

### Tab layout

Pad filling everything from the title down, over a **single control row**: text
field, dismiss keyboard, keep text, Send. No Form on this tab.

That row must be a **bottom `safeAreaInset`** (messenger input-bar pattern), not a
`VStack` sibling — as a sibling the on-screen keyboard covered
Send/keep-text/dismiss; as an inset it rides up with the keyboard and the pad gives
up the height. **Sideways on a phone the row keeps Send alone**: focusing the field
there raises the keyboard, leaving ~70 pt for the pad, so removing the field is what
makes it *impossible* to raise.

The separate "Will send" readout was **removed** — a whole row for something only
VoiceOver read. What Send will deliver is now Send's accessibility hint
(`comboDescription`), and the pad tints its toggled modifiers. Don't reintroduce it.

### Removed, and not to be reintroduced without a new reason

The full PC keyboard layout and its per-layout key names (`pcKeyboardLayout`); the
bands arrangement and its aspect-ratio rule (`virtualPadLayout`); the fixed
three-column rule, the permanent modifier block and the F13–F24 toggle
(`virtualPadExtendedFKeys`) — not *removed* so much as made the user's choice, by
the 2026-11 editable pads; slider gestures
(`virtualPadSliderMode` — the fallback for zones too small to hit, which is the
problem the three-column grid solves); the two-stage hold's latch delay
(`virtualPadLatchDelay`); the pad-options menu; and the **orientation pin**
(`interfaceOrientationLock`, `OrientationLock.swift`), which existed *only* because
the keyboard layout needed a landscape frame that iOS rotation lock would never hand
a VoiceOver user. Two earlier lessons still stand: send-on-adjust fires every
intermediate value (don't reintroduce anywhere), and VoiceOver double-tap activation
latency is system-inherent, which is why the direct-touch pad exists.

## Visual design (`Theme.swift`)

Reworked after "it doesn't look like it fits together, stylish" and "we don't need
that much texting in the settings screen" — one root cause: stock SwiftUI with the
explanation for every control printed next to it.

- **One accent, everywhere.** `AccentColor` in both asset catalogs (indigo `#4B3FD6`,
  `#8B82FF` in dark mode), wired in via
  `ASSETCATALOG_COMPILER_GLOBAL_ACCENT_COLOR_NAME` in the XcodeGen specs. Everything tints
  from it with no code, including the pad's washes (`VirtualKeyPad` reads
  `UIView.tintColor`). Don't hardcode a colour; change the asset. The pad's key-down
  label picks black or white by WCAG contrast
  (`UIColor.highestContrastForeground`) for the same reason.
- **`SectionHeader(_:systemImage:)` is the only section header in the app** — SF
  Symbol, sentence case, semibold, full contrast; the grey uppercased system default
  is most of why the screens read as unstyled. Used on all three tabs *and* in every
  info sheet. It carries `.isHeader`, which is load-bearing — see the accessibility
  rules in `../CLAUDE.md` — plus `children: .ignore` so VoiceOver lands on the title,
  not the symbol's name.
- **`remKeysCard(active:)` + `cardRow()`** are the one card treatment. Exactly one
  thing uses it — the Start tab's hero — and that is the point: if everything is a
  card, nothing is.
- **Start is a hero card**: status LED (green live / amber connecting / grey idle),
  the state, the connection line, and **both** session buttons — Start/Stop, then the
  screen curtain at the same size beneath it — in one panel over a single "Windows
  PC" section. The curtain sits with Start because it is pressed just as often: it is
  how a long session begins.
- **The address field is labelled "IP address", not "Tailscale address"** (same on
  macOS). Nothing in the app requires Tailscale, and the old label read as a
  requirement.
- **A non-Tailscale address gets one caution line** under the field: the link has
  no crypto of its own, so keystrokes, passwords included, cross a plain network
  unencrypted. `TailscaleHost.isLikelyTailscale` decides (100.64/10,
  fd7a:115c:a1e0::/48, `*.ts.net`, and single-label names, which on Apple devices
  are almost always MagicDNS). `NSLocalNetworkUsageDescription` explains the
  system's local-network prompt.
- **Settings rows do not explain themselves.** Teaching text lives in two opt-in
  places: the info sheet, which describes the settings *as currently set*, and each
  control's VoiceOver hint, which costs a sighted user no screen space. Exactly one
  footer survives — "Shift and Control always map straight across", because four
  pickers give no hint that two modifiers are deliberately missing — plus its
  second line, "Switching a keyboard between Mac and Windows mode swaps Option and
  Command" (user-requested 2026-11-13: multi-OS boards swap the HID usages in
  firmware, so mappings set in one mode look swapped in the other). Don't reintroduce
  the others; that is the change, not an oversight.
- All titles are **`.navigationBarTitleDisplayMode(.inline)`** (three tabs plus
  `InfoSheet`): the default large title costs ~50 points and overlapped the
  non-scrollable pad once the keyboard squeezed the layout.
- **Every tab has a top-right info button** (`InfoSheet.swift`) explaining the screen
  *as currently configured*. The Start tab's sheet also hosts the tips and the live
  diagnostics; dismissing it calls `CaptureView.requestReclaim()`.
- **The app icon is generated** by `scripts/make-app-icon.py` (Pillow) into both
  catalogs. Re-run it after changing the accent. iOS needs one flattened 1024 RGB
  (no alpha — App Store Connect rejects it); macOS gets the
  rounded-square-on-transparent set at every size.
