# Forterm resize patch

Pinned MIT source from NuGet3.0.0 commit453ed957885f2e87c777e9b4f0b88a3582065eab. Same assembly/API version; original file hashes and local diff in FORTERM-UPSTREAM.json/FORTERM.patch.

ReflowOnResize is opt-in-compatible (upstream default true), copied in options. Forterm live PTYs select false: keep physical rows stable while shell/TUI handles resize. Cropped cell tails remain in backing storage and return on grow; clear-right/full-display erases those tails respecting protection, erase-left does not. Normal grid logical width remains current cols; alternate screen retains upstream semantics. No client-side terminal clear or key/command injection.

Saved cursor now uses absolute buffer rows consistently with trim/reflow accounting. Resize anchors follow the logical cell/line rather than moving the prompt start for every inserted/deleted row; preserve pending-wrap position where applicable.

## Studio 0.4.0-alpha.6 search (search-newest-v16)

Additive, in Search/BufferSearch.cs and Search/SearchTypes.cs. `SearchOptions.KeepLast` (off by default) keeps the last MaxHits matches instead of the first. `MatchCount`/`CurrentMatch` count matches, not runs, so one that wrapped counts once. `Refresh` repeats the search and stays on the current match by position. A search follows the buffer that is shown: it re-subscribes to `Trimmed` when the terminal switched screens, and rows of the other buffer report no hits. `Count`, `CurrentIndex` and the default behaviour are unchanged.

## Studio 0.1.2 (keep-scrollback-v17)

- `Terminal.KeepScrollbackOnClear` (also `TerminalOptions.KeepScrollbackOnClear`), false by default: upstream's behaviour, and Forterm.Desktop's. With it a clear empties the page, not the session.
- `CSI 2 J`, and `CSI J` after `CSI H`, first move the screen's rows into the scrollback, down to the last row that shows anything (`TerminalBuffer.PushScreenToScrollback`, `BufferLine.HasVisibleContent`); the unused rows below stay out of the history, so clearing again and again leaves no blank pages in it. They go through `ScrollUp` with the margins set aside, so recycling, `Trimmed` and `LineExitedViewport` are those of any line that scrolls off. The cursor and the one DECSC saved keep their place on the screen. Then the erase goes on as upstream wrote it.
- `CSI J` counts only while the cursor is where a `CSI H` put it (`_sentHome`; colours and modes in between are allowed). At the first row zsh sends `CR CSI J` each time it draws its prompt again (a clock in the prompt, a resize): each of those would have put another copy of the prompt into the history.
- `CSI 3 J` is not carried out. RIS (`ESC c`) moves the screen into the scrollback, then blanks only the screen; coming from the alternate screen it also raises `BufferChanged`, which upstream does not (the view would go on treating the shell as a full-screen program).
- Never on a buffer without history: the alternate screen, the status line, a scrollback of 0. Selective erases (`CSI ? J`) and screens with guarded cells (SPA) are erased in place.
- Resizing (`FitRowsBelowCursor`): with the history right above a cleared page, a taller window would pull back what was just cleared, and a smaller one, once the history is full, would push the prompt off the page. As in xterm.js, blank rows below the cursor are added or dropped first. With the cursor on the last row nothing changes.
