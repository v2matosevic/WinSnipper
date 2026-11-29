# Changelog

## Unreleased: 0.9.5 candidate (2026-11-30)

- Stop the screenshot and recording selectors from filling graphics memory. A
  selection window spanning several monitors made WPF keep one desktop-sized
  GPU buffer every time it was shown and never free it: 25 MB per snip on three
  1080p monitors, 1.4 GB after two days of use (Task Manager's "GPU memory").
  The selector is now one window per monitor; 30 cloaked shows stay flat at
  150 MB where the old window reached 1,070 MB, and dragging costs the same
  2 to 3 ms per frame. `test-hotkey.ps1` checks the window layout, each
  monitor's pixels, a cross-monitor drag and GPU memory across repeated shows.
- Remove OCR (Copy text in the editor and thumbnail, the Settings language
  section). The WinRT flavor stays for Windows.Graphics.Capture, which records
  browser video, and keeps the file name `WinSnipper-OCR.exe` so the elevated
  keep-alive task, startup entry and Windows capture registration keep working.
  Build it with `-p:EnableWinRT=true` (`-p:EnableOcr=true` still works).

## Unreleased: 0.9.4 candidate (2026-11-21)

Fix what three weeks of real use on 0.9.3 showed: failures after a .NET
update, memory that only grew, copies that froze the window, and slow screen
copies after idle. [Evidence and verification](docs/RELIABILITY-2026-11-21.md).

- Survive .NET runtime updates. Windows replaces the shared runtime about once a
  month and empties the old folder while the app is still running from it; after
  that, tooltips threw for two weeks and the editor failed to open, then crashed.
  The app now notices the removal and restarts itself once nothing is open, and
  warm-up loads what the editor, tooltips and popups need ahead of time.
- Copy images to the clipboard as one CF_DIB prepared off the UI thread. WPF's
  `Clipboard.SetImage` blocked the window for 280 ms and allocated 308 MB for a
  full-desktop snip (measured); the new path blocks 0 ms and allocates nothing.
  A later copy is never overwritten by an earlier, larger one.
- Give memory back after use: a compacting collection a few seconds after the
  last capture window closes, and after start-up. Real processes had climbed
  from 350 MB to over 1 GB and stayed there.
- Lock the capture surface in physical memory. Paged out while idle, it made the
  screen copy wait 0.7 to 3.9 s; a locked range also survives working-set emptying.
- Record UI stalls of 1.5 s or more in `session.log`, with the stage, while they
  are still happening. Windows closed the app as "not responding" three times in
  one week and left no cause.
- Text recognition no longer PNG-encodes a scaled copy on the UI thread; the
  recognizer gets the pixels directly from a worker.
- Recording: each frame is the newest the compositor produced (it was two frames
  old), the capture thread is scheduled as capture work, the frame buffer is a
  DIB the cursor is drawn into directly, unchanged and repeated frames reuse one
  buffer, and `recorder.log` reports unique frames, late frames and per-frame
  cost. The save folder is no longer touched on the UI thread at start.
- Settings uses the dark check boxes, drop-downs and slider of the other windows.
- Warm-up builds the editor once, so the first editor open is as quick as the rest.
- `tools\ui-shots.ps1` works again (the editor constructor gained a parameter);
  new `tools\test-resilience.ps1`.

Includes the unreleased 0.9.3 candidate below. Public stable remains 0.9.1.

## Unreleased: 0.9.3 candidate (2026-10-29)

Fix the slow first screenshot after the app has been idle on a busy PC.
[Diagnosis and verification](docs/PERFORMANCE-2026-10-29.md).

- Reuse one capture surface for the session. Each new desktop-sized WPF bitmap
  forced a full garbage collection on every screenshot, which dragged the whole
  heap back from disk when Windows had trimmed the app. Selections are copied out.
- Fix the selector showing an old frame (a black monitor) instead of the
  current screen. The hidden selector released the reused bitmap, so WPF never
  heard about the next capture and showed its old GPU copy; saved snips were
  correct. Hidden selectors now keep it attached; a closed one retires it.
- Normalize memory and I/O priority at startup, not only the CPU class. The
  keep-alive task launched the app with memory priority 2 and Low I/O priority,
  so Windows reclaimed its memory first and queued its page-ins behind other
  disk traffic. Both are logged on the startup line.
- Keep the warm working set resident with a hard minimum, logged at startup.
- Copy to the clipboard before any disk access, settle file-name clashes on the
  save worker, and open the editor from memory while a slow disk finishes the save.
- Install to `%LOCALAPPDATA%\Programs\WinSnipper` on the SSD, with `dist` as a
  junction so the elevated task and Windows registration keep their paths.
  Activation compares kernel image paths on both sides of the IPC.
- Log working set and private memory with each timed operation.

Includes the unreleased 0.9.2 candidate below. Public stable remains 0.9.1.

## Unreleased: 0.9.2 candidate (2026-10-24)

- Add per-user Windows screen-capture registration, resident activation and
  supervised on-demand startup. Windows keeps default selection owner-controlled.
  [Integration and verification](docs/WINDOWS-CAPTURE-DEFAULT.md).
- Adapt PrintScreen routing to the chosen default, persist original state before
  mutation, migrate legacy ownership and save settings atomically.
- Add default-capture setup/status to a monitor-bounded settings panel.
- Keep fullscreen recording controls reachable, add pause/stop safety shortcuts
  and tray recovery, and coalesce cached selection drawing to display frames.
  [Recording checks](docs/RECORDING-CONTROLS.md).
- Preserve elevated supervision and Normal startup priority during approved updates.

The current public stable release remains 0.9.1. These changes are local.

## 0.9.1 — 2026-10-13

Reduce repeated screenshot-opening work and keep native capture waits off the UI thread.

- Reuse the screenshot selection window between snips. Clear its screenshot
  while hidden and refresh selection mode, window targets and screen bounds
  before every capture. Acceptance and cancellation preserve the window.
- Run screenshot capture and its startup warmup on a dedicated worker.
  Reserve selection while pixels are pending so screenshot and recording
  selectors cannot overlap; restore thumbnails and priority on failure.
- Give hotkey handoff a bounded dedicated worker, keeping subscribers outside
  the native keyboard callback and avoiding the general thread-pool queue.
- Track each reused window opening, capture queue/work/UI-resume stages,
  keyboard handoff, effective priority and GC pauses. Detach completed timing
  handlers and release the worker's last bitmap while idle.
- Expand offscreen regression checks for modal reuse, changed physical bounds,
  state reset, asynchronous failure cleanup and real frozen background pixels.
  These checks do not establish that every system-load stall is resolved.
  See [evidence and limits](docs/PERFORMANCE-2026-10-13.md).

## 0.9.0 — 2026-10-03

- Attach the current edited PNG, thumbnail or history screenshot to a selected ADE agent draft. The receiving app owns the bytes; retries use the same content and operation ID. Nothing is submitted automatically.
- The destination picker and encrypted saved-delivery list keep failed handoffs recoverable. This optional integration supports PNGs and requires a Hephaestus build advertising capture protocol v1; it is not available in the current public ADE 0.0.108 release. Screenshot capture, history, editing and recording work independently.

- Save PNGs through a flushed temporary file before committing the destination;
  failed saves preserve the previous capture. Reserve pending capture names.
- Keep failed captures visible with retry/Save as controls. Await file writes
  without freezing the UI; preserve and observe writes that exceed the timeout.
- Report clipboard failures and retry asynchronously. Cancel stale copies when
  another app or a newer capture changes the clipboard.
- Keep the editor open when save/copy fails, and update Save as paths only after
  success. Validate recording completion and share concurrent stop requests;
  a finalization error never produces a success thumbnail.
- Add 24 failure-path checks and exclude normal generated build folders from
  isolated builds. See [verification and limits](docs/RELIABILITY.md).

- Add capture history from the tray menu or a double-click on the tray icon.
  Browse screenshots and recordings, search names or dates, filter by type,
  preview captures, reopen the editor/trimmer, copy and reveal files.
- Refresh history when captures are saved, edited or removed; scan and decode
  previews on workers, with virtualized list rows and inline file errors.
- Add synthetic offscreen history renders and regression checks for filtering,
  preview handoff, file ownership, folder scope and live refresh.

## 0.8.1 — 2026-09-21

More reliable screenshot shortcuts and less work before the selection overlay opens.

- Move capture dispatch and priority management out of the Windows keyboard
  callback so application work cannot hold up its response.
- Recover the hook every 15 seconds independently of the UI, and directly on
  resume/unlock. Install the replacement before removing the previous hook.
- Suppress held-key repeats and matching releases; coalesce pending capture
  requests so repeated presses do not build a queue.
- Prepare one empty screenshot overlay while idle, then attach fresh pixels
  and monitor bounds on capture. It retains no screenshot or native window.
- Fix expired priority boosts interfering with later captures, and restore
  thumbnails/overlay state on failures. Capture errors are reported rather
  than silently ignored.
- Add headless regression coverage for dispatch, repeats, queueing, boost
  expiry and prepared-overlay rendering. Both editions pass their screenshot,
  recording and trim smoke tests. Full shortcut latency under heavy load still
  needs hands-on verification; see [evidence and limits](docs/PERFORMANCE.md).

## 0.8.0 — 2026-09-20

Nothing else should be able to answer the capture hotkey, and a busy machine
should not be the reason a screenshot takes seconds.

- **The hotkey hook moved off the UI thread.** Windows delivers a low-level
  keyboard callback on the thread that installed the hook, so WinSnipper's
  hook used to queue behind every window it was building and every garbage
  collection it was running. Past `LowLevelHooksTimeout` (300 ms by default)
  Windows stops waiting, hands the keystroke to the shell anyway — which is
  the Windows Snipping Tool opening on top of you — and unhooks after repeat
  offences. The hook now owns a dedicated high-priority thread that does
  nothing else, and rejects keys that are not ours before it looks at modifier
  state, which is most of the work it used to do on every keystroke in the
  system.
- **Replace the Windows Snipping Tool** (new setting, on by default).
  Win+Shift+S was already intercepted; Windows 11's other route into the same
  tool is bare PrintScreen, which is a setting rather than a hotkey. WinSnipper
  now captures on PrintScreen and turns that setting off, recording the
  previous value first — unticking the box, or `winsnipper.ps1 uninstall`,
  restores it exactly. Alt+PrintScreen is untouched.
- **Captures no longer copy the desktop twice.** The screen is blitted straight
  into a shared memory section that WPF reads in place. On the tested
  5760 × 1080 desktop, median capture preparation fell from 64.3 ms to 46.1 ms
  and the first capture of a run from 144.4 ms to 62.0 ms, and each snip stops
  allocating roughly 24 MB of large-object-heap garbage. See
  [performance results](docs/PERFORMANCE.md).
- **The capture path gets priority while it runs.** Pressing the hotkey lifts
  the process above whatever is making the machine feel slow, and drops it
  back as soon as the selection is done.
- **The first snip of a session starts warm.** The selection overlay, the
  crop/encode/render pipeline and the capture path are all exercised once at
  startup, at idle, with nothing shown on screen, and published builds are
  precompiled (ReadyToRun). Measured on the first real snip of an 0.8.0
  session: overlay construction 22.5 ms, against 317 ms for the first snip of
  an 0.7.0 session. The window's *first render* is not warmed by this and
  remains the largest single stage — see
  [performance results](docs/PERFORMANCE.md).
- **The PNG is written in the background.** The thumbnail appears as soon as
  the snip exists; anything that hands the file to someone else — dragging it
  out, the editor, Explorer — waits for the write first.
- **Dragging a selection is cheaper.** The dimmed area around the selection was
  a boolean geometry subtraction rebuilt from scratch on every mouse move
  across a 5760-pixel-wide overlay. It is now one reused even-odd geometry, in
  which only the selection rectangle moves: pixel-for-pixel identical output,
  4.4× less work and 5× less garbage per move.

## 0.7.0 — 2026-09-11

A redesigned editor and trim window, and a faster snip.

- **Redesigned screenshot editor.** One toolbar row with a consistent vector
  icon set (no more mixed symbol glyphs), the active tool in accent blue, and
  single-key tools: R rectangle, A arrow, O ellipse, P pen, T text, N step,
  B redact, C crop. Stroke size is four presets (`[` / `]` step through them).
  Colours and sizes sit inline on wide windows and fold behind a colour chip on
  narrow ones, so a small snip opens in a small window instead of a 1180 px
  one. The window is sized for the display's scaling, the snip gets a hairline
  edge so dark screenshots no longer vanish into the dark canvas, and the
  status bar has zoom controls (Ctrl+0 fit, Ctrl+1 actual pixels, Ctrl+wheel
  zooms at the cursor). "100%" now means pixel-for-pixel on any scaling.
- **Crop no longer shrinks with zoom.** On a big multi-monitor snip the Crop /
  Cancel pill and the selection outline used to scale down with the image
  until they were barely usable; they now stay a fixed size, the outline reads
  on light and dark snips, and the pill shows the crop size.
- **Redesigned trim window.** Play button beside the filmstrip, handles inside
  the kept range with no jump on grab, a time bubble above the strip while
  dragging, a "Keeping 0:02.4 – 0:08.7 · 6.3 s" readout, shortcut key hints,
  progress in the Save button, and trim errors shown inline instead of in a
  dialog.
- Both windows gained maximize, dark tooltips and scrollbars, and a maximized
  window now stays inside the screen instead of losing its edges.
- **Faster screenshot preparation**: opaque desktop pixels are copied straight
  into WPF, without an intermediate bitmap and alpha conversion. On the tested
  three-monitor desktop, median preparation time fell from 142.8 ms to
  101.1 ms (29%). This measures capture preparation, not total opening time.
- Opening diagnostics: the bounded `session.log` now records keyboard-event
  age, dispatcher delay, capture preparation, window construction and first
  render for screenshot/recording selection and thumbnail-to-editor opening.
  Timing writes run in the background and contain no captured image content.
- For contributors: `tools\measure-capture.ps1` is a reproducible capture
  benchmark (pixel ownership, opacity, PNG round-trips, GDI handles; see
  [performance results](docs/PERFORMANCE.md)), and `tools\ui-shots.ps1` renders
  every editor and trim state to PNGs from an isolated build without opening
  anything on screen, which is also how the README screenshots are made.

## 0.6.3 — 2026-08-27

- **A keep-alive task brings WinSnipper back if it dies.** It is a tray app with
  no window, and the Run key only fires at logon — so anything that killed it
  mid-session (a crash, a rebuild) left it gone until the next reboot, with no
  quick way back. A scheduled task now launches the exe with `--watchdog` every
  2 minutes: the single-instance mutex makes that a no-op while the app is
  alive, and replaces it when it is not. Tray *Exit* writes a marker
  `--watchdog` honours, so a deliberate quit still stays quit
- **`WinSnipper.cmd` / `tools\winsnipper.ps1` — one entry point from zero.**
  `setup` builds if needed, enables autostart, installs the keep-alive task,
  creates desktop and Start Menu shortcuts and starts the app; `status`,
  `start`, `stop`, `restart`, `build`, `logs` and `uninstall` cover the rest
- **`session.log` makes a disappearance diagnosable.** Every run that claims the
  mutex logs a startup line and, on a clean shutdown, a matching exit line with
  its reason (tray exit, session ending, unhandled exception, exit code). A
  startup with no exit after it was killed or crashed hard

## 0.6.2 — 2026-08-25

- **Thumbnails appear on the screen you snipped**, not the primary one. The
  card docks to the bottom-right of the monitor containing the capture, stacks
  only against thumbs on that same monitor, and gets the placement right when
  displays run different scaling
- **Trimmed video is no longer sheared.** The trimmer handed decoded frames to
  the encoder with the media type's advertised stride, but decoders pad rows
  for alignment — so every frame came out as a diagonal smear whenever the
  recorded width wasn't a multiple of 16 (measured: 1124×628 and 1366×768
  broken, 1280×720 and 1920×1080 fine). Frames are now re-packed to a known
  stride first, and trims re-encode at 1.6× the source bitrate so a cut clip
  still looks like the take it came from
- **Filmstrip shows the video.** Tiles are sized to the clip's aspect ratio
  and as many are laid down as the timeline is wide, instead of 14 cells
  centre-cropped to whatever shape they landed in. Preview frames also decode
  forward to the requested timestamp rather than stopping at the previous
  keyframe, so neighbouring cells differ. The strip rebuilds on window resize
- **Choose where recordings go** — "Save as…" on a video thumbnail (moves the
  MP4 and re-points the card), "Save as…" in the trim window, and an
  *Ask where to save each recording when it stops* option in Settings.
  Cancelling any of these keeps the file safely in `Recordings\`
- Launching a second instance no longer dies with an unhandled
  ApplicationException — the losing instance was releasing a mutex it never
  owned
- Trim window footer no longer overlaps its own buttons at narrow widths

## 0.6.1 — 2026-07-02

- **Recording over playing video no longer black** (OCR/full flavor) — capture
  now uses Windows.Graphics.Capture, the only API that sees hardware-overlay
  (MPO) video planes; browsers put playing video there and both GDI and DXGI
  Desktop Duplication record it black on modern Windows 11 drivers. Capture
  ladder: Windows.Graphics.Capture → Desktop Duplication → GDI (the lite
  flavor starts at Desktop Duplication)
- **Trim window rebuilt** — filmstrip timeline with draggable in/out handles
  and a playhead, QuickTime-style: dimmed outside the selection, drag the blue
  handles to trim, `[` / `]` set edges at the playhead, ←/→ step frames,
  Space plays the selection, playback stops at the trim end so you preview
  exactly what gets exported. Scrub visuals follow the mouse instantly; the
  video preview follows on a throttle
- Version is now visible: tray tooltip and the Settings footer show it
- `--trim` handles unquoted paths with spaces
- Recordings save to a `Recordings` subfolder of the save location; the tray
  menu gets "Open recordings folder", and a recording's thumbnail menu gets
  "Copy video (paste as file)". Auto-delete covers the subfolder too

## 0.6.0 — 2026-07-01

- **Screen recording** — Win+Shift+D (configurable) selects a region with the
  same overlay as snips and records it to H.264 MP4 via Media Foundation
  (hardware encoder when available, zero new dependencies, works in the lite
  build). Press the hotkey again or use the floating HUD (elapsed / pause /
  stop) to finish; the HUD and region border are excluded from capture so
  they never appear in the video. Cursor on/off and 15/30/60 fps in Settings
- **Trim editor** — click a recording's floating thumbnail (or `--trim
  <file>`) to open a player with Set start / Set end markers; saves a
  frame-accurate "(trimmed)" copy or replaces the original
- **Auto-delete** — opt-in Settings toggle recycles snips and recordings
  older than 7/14/30/60/90 days (Recycle Bin, never a hard delete; only
  files WinSnipper created are touched)
- Recordings land on the clipboard as a pasteable file, and the thumbnail
  drags out into any app just like snips
- `--selftest` now covers a record → trim round-trip;
  `%APPDATA%\WinSnipper\recorder.log` traces each recording session

## 0.5.1 — 2026-06-12

- Removed the redundant Copy button from the editor toolbar — Ctrl+C still
  copies, and Copy & Close remains the primary action

## 0.5.0 — 2026-06-12

- **Hook watchdog** — the keyboard hook re-arms every 5 minutes and on
  wake/unlock, fixing the classic "hotkey silently stops working" failure
  (Windows drops LL hooks after a slow callback)
- **Crash resilience** — unhandled exceptions are logged to
  `%APPDATA%\WinSnipper\crash.log`; UI-thread errors no longer kill the app
- **Update check** — once a day the app compares itself against the latest
  GitHub release and shows a tray balloon linking to it

## 0.4.0 — 2026-06-12

- **Two build flavors**: lite `WinSnipper.exe` (~0.25 MB, the full screenshot
  flow) and `WinSnipper-OCR.exe` (~25 MB, adds Copy Text). One codebase,
  `/p:EnableOcr=true` switches; the lite build hides all OCR UI
- Settings shows OCR engine status + one-click elevated install of the
  user-language OCR pack (OCR flavor only)
- Copy Text closes the editor (copy → save → close, like Copy & Close)
- Save / Save As are distinct icon buttons

## 0.3.0 — 2026-06-12

- **Redact/pixelate tool** — drag a region to hide API keys/secrets before sharing
- **Text annotations** — click to type, drop-shadowed for contrast
- **Numbered step badges** — click to drop ① ② ③, contrast-aware
- **OCR ("Copy Text")** — Windows OCR over the snip, in the editor and the
  thumbnail menu; prefers Croatian → profile languages → en-US; snips are
  upscaled before recognition for noticeably better accuracy
- Settings window: rebindable hotkey (recorded live through the hook),
  dismiss time, snips folder, clipboard toggle, start with Windows
- Pin option on thumbnails; tray shows the live hotkey

## 0.2.0 — 2026-06-11

- Frameless Mac-style editor (custom chrome, rounded corners, segmented tools)
- Compact editor window — full toolbar always visible
- Closing the editor saves silently and refreshes the clipboard (no dialogs)
- Thumbnail: click = edit (and instantly dismisses), drag = file drag-out,
  auto-dismiss with hover/interaction awareness, fade+slide entrance
- Embedded multi-size app icon; single-file `dist/` publish

## 0.1.0 — 2026-06-11

- Initial release: Win+Shift+S override via low-level keyboard hook,
  freeze-frame region selection, auto-save + clipboard, floating thumbnail,
  annotation editor (pen/rect/ellipse/arrow/crop, colors, undo/redo, zoom),
  tray icon with start-with-Windows toggle
