# Forterm resize patch

Pinned MIT source from NuGet4.1.2 commit0851f5190296f315f0ca09e4ba1ffc3cc365227e, same assembly/API identity. Original file hashes and local diff in FORTERM-UPSTREAM.json/FORTERM.patch.

A newly attached PTY is immediately synchronized to the current grid. Async spawn rechecks layout after the await. Hidden/zero-area arrangements do not send transient one-cell geometry. Preserve requested resize policy even if template options arrive after emulator initialization. Existing monospace Nerd faces precede ordinary monospace in both property defaults and theme setter; no font installation. No client-side terminal input is generated for resize.

Model and PTY geometry are committed together after the current layout transaction, using final bounds. Intermediate arrange sizes do not trigger independent shell redraws; no backend-only debounce and no clear/input injection.

## alpha.16 startup readiness

Wait for OnInitialized before reading the emulator; coalesce concurrent explicit/Loaded launches. Workspace terminals opt out of automatic Loaded startup because their owner explicitly starts or attaches them. Cancel pending initialization on disposal, capture the launch cancellation token, and dispose a spawned process if ownership was lost during await. Genuine spawn exceptions remain visible; Release stderr records only exception type and stack, never argv/environment/message.

The alpha.15 control diff file was empty despite source changes. Alpha.16 regenerates the full diff against the exact upstream commit and verifies every previously recorded original hash. Older frozen records remain untouched.

## Studio 0.4.0-alpha.6 (review-highlight-v17)

Additions live in TerminalView.Forterm.cs, with forwarding members on TerminalControl. All hooks are null by default, which leaves upstream behaviour (and Forterm.Desktop) as it was.

- `PasteFilter`: every paste path of the view goes through it; the result is sent only to the process it was reviewed for. With a filter, paste MIME mode 5522 is not used.
- `CopyFilter`: adjusts selected text before it reaches the clipboard.
- `HighlightProvider`: colours text in the default foreground on the default background, normal screen only. Cells with colours of their own, inverse cells and reverse video are left alone.
- Scrollback search holds the terminal lock while it reads the buffer. `RefreshSearch`, `SearchMatchCount` and `SearchCurrentMatch` forward the XTerm.NET additions.
- `ReadCursorLine` and `OutputWritten`: the line the cursor is on, with the output position it belongs to, so a recording can start in the middle of a session without losing or repeating output.

## Studio 0.4.0-alpha.10 (paste-sender-v18)

- `PasteSender`: when set, a paste that `PasteFilter` let through is handed to the host instead of being written: the keys that delete a keyboard selection the paste replaces (or ""), the text, and whether the program asked for bracketed paste (the text is not wrapped yet). Studio uses it to send a long paste in pieces that can be stopped while the server does not read, and to close a bracket it opened. The view calls it while it holds its own input semaphore, so the paste stays in line with keys typed before and after it, on the caller's thread. Null by default: the view writes the paste itself, as before (and as Forterm.Desktop does).

## Studio 0.4.0-alpha.23 (ghost-text-v19)

- `GhostText` / `GhostBrush`: text the host suggests, drawn right after the cursor like the IME composition (same position, scale of the row, clip at the right edge), without a background and only on the normal screen, while no composition is shown and the cursor row is on screen. It is not in the buffer and nothing is sent. Null by default: nothing is drawn.
- `GhostDrawn`: whether the last frame drew `GhostText` (at least its first character); false again as soon as it changes. The host takes a suggestion only when it was drawn. Setting `GhostText` or `GhostBrush` invalidates at once (`InvalidateVisual`), not through the render throttle: it happens on the UI thread and seldom.
- `CursorCell()`: the cursor's cell in the view's coordinates, gutter included (the arithmetic of the IME rectangle), or null when it is scrolled off; the host places its own list of suggestions under it.
- `TerminalView.Render.cs` calls `RenderGhostText` after `RenderPreeditText`; the only change to that file. `FORTERM.patch` has a section for it now, and `FORTERM-UPSTREAM.json` lists it and the new patch's SHA-256 (the recorded one had not followed the alpha.10 patch).

## Studio 0.4.0-alpha.37 (steady-cursor-v20)

- `SteadyCursorOnMove`: a blinking cursor stays lit from the moment it is somewhere else (`CaretPosition`: column or absolute row), or a key other than a bare modifier or text is typed into the view, until it has stood still for a whole `CursorBlinkRate`; then it blinks as before. False by default: upstream's behaviour (and Forterm.Desktop's), where the cursor goes dark at every other tick wherever it is. A plain property like the other additions, forwarded by `TerminalControl` and set again on a new template; not a styled one, so `Themes/Generic.axaml` is unchanged.
- The cursor has a phase of its own (`_cursorDark`). `_cursorBlinkOn` is still flipped by every tick and goes on driving blinking text (SGR 5), which neither freezes nor changes its rhythm while the cursor moves.
- The timer is never restarted. A tick inside the period after the last move leaves the cursor lit, so the first dark half begins one to two periods after it, with a tick.
- Where the cursor is is looked at only on the UI thread: when a frame is drawn (`RenderCursor`, behind the render throttle) and when the timer ticks. The reader does nothing for it: no message, lock or timer per chunk of output.
- A cursor the program hides (DECTCEM) is not seen to move; shown again elsewhere, it is lit. Without the focus, or with `CursorBlink` off, it is always drawn, as before.
- Changed upstream lines: the test in `RenderCursor` (`TerminalView.Render.cs`), and one call each in `OnCursorBlinkTick`, the `CursorBlink` branch of `OnPropertyChanged`, `OnKeyDown` and `OnTextInput` (`TerminalView.cs`) and `OnGotFocus` (`TerminalView.Input.cs`).

## Studio 0.1.2 (keep-scrollback-v21)

- `KeepScrollbackOnClear`: forwards XTerm.NET's switch of that name (keep-scrollback-v17). False by default: `ClearScreen` wipes the page and the scrollback, as before (and as Forterm.Desktop does). A plain property like the other additions, forwarded by `TerminalControl` and set again on a new template; a value set before the emulator exists is carried over in `OnInitialized`.
- `ClearScreen` with it (`ClearPage`): `CSI H`, `CSI 2 J` into the emulator, nothing to the program. The screen goes into the scrollback, the view returns to the bottom and follows again, and `MaxScrollback` / `ViewportY` are raised at once, so the scroll bar is right without waiting for output. A keyboard selection is dropped (typing would replace text that is no longer to be seen); a mouse selection stays with its text.
- Changed upstream lines: the start of `ClearScreen` and one `if` in `OnInitialized` (`TerminalView.cs`).
