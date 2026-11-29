# Architecture

One resident WPF process, one project, no external packages. Short-lived activation
clients hand off Windows capture requests. Two flows share the same front half;
each component owns one stage.

```
                 ┌─► SnipManager ────► SnipOverlay ─► FloatingThumb ─► EditorWindow
                 │    (screenshot)      (pick region/    (pinned         (annotate)
KeyboardHook ────┤                       window/screen)   thumb)
 (capture +      │
 record controls)│
                 └─► RecordingManager ► SnipOverlay ─► ScreenRecorder ─► FloatingThumb ─► TrimWindow
                      (recording)       (frozen pick)   (capture+encode    (video thumb)   (filmstrip trim)
                                                         + RecordingHud)
```

## Components (`src/`)

Windows default capture links enter the same manager queues through
`CaptureActivation`; a closed app is started through the verified supervisor.

| File | Responsibility |
|---|---|
| `KeyboardHook.cs` | `WH_KEYBOARD_LL` hook **on its own dedicated thread with its own message pump** — Windows delivers the callback on the installing thread, so this must never be the UI thread (see decisions). Sees the configured combos (snip + record) before the OS hotkey, swallows them, sends a dummy key so the Start menu doesn't open on Win-up. Rejects keys that match neither hotkey before reading modifier state. Also exposes `CaptureInterceptor` so the settings window can record a new hotkey — including Win-combos; that callback now runs on the hook thread. |
| `ScreenCapture.cs` | Selectors: `BlitShared` blits the whole virtual screen (all monitors) into the session's one `CreateFileMapping` section through a `CreateDIBSection` bitmap; `PresentShared` shows that memory through one UI-thread `InteropBitmap`, invalidated per capture, so the pixels are never copied and no new desktop-sized WPF bitmap (and its forced full GC) is created per snip. `Invalidate()` only reaches the render thread while a visual holds the bitmap, so hidden selectors keep it as their source; a closing selector retires it (`RetireShared`) and the next capture builds a new one. The section is replaced only when the desktop size changes; a `ConditionalWeakTable` keeps a replaced section alive while its bitmap lives. `CopyRegion` gives each selection an owned frozen copy. `CaptureVirtualScreen` is the standalone frozen capture for the self-test and benchmarks. |
| `CaptureWorker.cs`, `HotkeyDispatch.cs` | Dedicated workers with bounded queues. The screenshot blit and startup warmup run on an STA worker (`CaptureWorker<T>`); `CaptureWorker.CaptureAsync` then presents the shared bitmap on the UI thread. Subscribers leave the native keyboard callback through a separate handoff worker. Neither worker needs the shared thread pool to dequeue work. |
| `Responsiveness.cs` | Startup normalizes CPU class, memory priority and I/O priority (the keep-alive task launches at Below Normal, memory priority 2 and Low I/O). Reference-counted process-priority boost for the length of a capture, with its own expiry so an overlay left open on an unattended desk cannot pin the process at High. |
| `Residency.cs` | After warm-up, a hard minimum working set (WS + 48 MB, 128 to 320 MB) so Windows does not trim the warm path of an idle tray app. Logged in `session.log`. `EmptyWorkingSet` callers still bypass it. |
| `Warmup.cs` | Runs the whole capture → overlay → crop → encode → render path once at startup, at idle, showing nothing and writing nothing, so the first hotkey press is not the one that pays for it. It also creates the shared capture surface, so its one-time collection happens here, and builds one editor so its XAML and framework assemblies are loaded. |
| `RuntimeHealth.cs` | Watches the framework files the process runs from. Windows empties the old runtime folder on each monthly .NET update while the app still runs from it; the app then restarts itself (`--restarted` waits for the mutex) as soon as nothing is open. `Preload` loads the lazily requested automation assemblies. [Why](RELIABILITY-2026-11-21.md). |
| `ClipboardImage.cs` | The only way an image reaches the clipboard: one CF_DIB (bottom-up, opaque alpha) built on a worker for anything over a megapixel, placed through a message-only owner window. Replaces WPF `Clipboard.SetImage`, which blocked the UI thread and allocated ~13x the image per copy. |
| `MemoryTrim.cs` | Compacting collection a few seconds after the last capture window closes (and after start-up), never during a capture, editor session or recording. Logs `memory-trim` to `session.log`. |
| `UiWatchdog.cs` | Heartbeat on the UI thread, watcher on its own thread. Logs `ui-stall` (with the stage from `UiWatchdog.Enter`) for stalls of 1.5 s or more, including while one is still going on, and `process-stall` when the whole process stood still. |
| `SnippingTool.cs` | Manages `PrintScreenKeyForSnippingTool`: 1 when WinSnipper is the selected Windows capture default for on-demand launch; 0 for the earlier resident hook-only mode. Persists ownership/original state before writes and preserves outside changes on restoration. |
| `CaptureActivation.cs` | Bounded screenshot/recording/probe intents over a message-only HWND. Verifies executable/user SID, admits one UIPI message, suppresses duplicate retries and transfers foreground permission. Cold startup validates the existing owner task before running it. |
| `WindowsCaptureIntegration.cs`, `CaptureDefaultWatcher.cs` | Per-user capability/ProgID registration and URI validation; Windows owns the protected default choice. Read-only registry notifications update PrintScreen policy after owner selection. [Integration](WINDOWS-CAPTURE-DEFAULT.md). |
| `PerformanceTrace.cs` | Input-to-first-render stages for capture overlays and editors. Carries the keyboard event timestamp through dispatch, records capture/construction/render times, and writes to the bounded session log on a worker. See [performance evidence](PERFORMANCE.md). |
| `SnipManager.cs` | One snip end-to-end: hide thumbs → capture → overlay → crop → save + clipboard → spawn thumbnail. |
| `SnipOverlay.xaml` | Fullscreen selection UI with three pick modes: drag a **region**, click a **window** (`EnumWindows` + DWM frame bounds, cloaked windows filtered), click a **screen**. Screenshots and recordings use cached opaque selectors over frozen pixels. Each cached selector is one window per monitor: the overlay on the cursor's monitor (mode bar, keyboard, modal loop) plus a `SelectorPane` on every other monitor that draws its part and forwards the mouse. Never let a hardware-rendered selector window span monitors: WPF leaked one desktop-sized GPU buffer per show of such a window (25 MB per snip on 3 × 1080p, 1.4 GB after two days; `test-hotkey.ps1` checks it). Pointer updates coalesce to one compositor frame. The recording begins live after selection. Physical-pixel coordinates remain independent of display scaling. The old transparent constructor is retained but is not the recording entry path. |
| `FloatingThumb.xaml` | Pinned thumbnail, bottom-right **of the monitor the capture came from**. Click = open editor (and self-dismiss), drag = `DoDragDrop` FileDrop, auto-fades after the configured timeout, hover pauses. Position is applied with `SetWindowPos` in physical pixels via `Monitors`, and stacking compares physical tops — `Window.Left/Top` converts DIPs using the *source* monitor's DPI and lands wrong across mixed-scaling displays. |
| `Monitors.cs` | Per-monitor work areas and DPI scale (`MonitorFromPoint` / `GetMonitorInfo` / `GetDpiForMonitor`). Exists because WPF only exposes `SystemParameters.WorkArea`, which is the primary monitor. |
| `EditorWindow.xaml` | Frameless annotation editor. The `Surface` grid is kept at 1 DIP == 1 px, so a 96-DPI `RenderTargetBitmap` of it (`Composite()`) is a pixel-exact output. Every tool adds an element to the `Ink` canvas and the shared undo stack; crop and pixelate bake from the live composite. Anything that must *not* reach the export (image hairline, crop pill) lives outside `Surface`; crop/redact outlines inside it are divided by the zoom so they keep a constant on-screen weight. One toolbar row: colours and stroke sizes sit inline when the bar is wide enough and fold behind a colour chip + flyout when it isn't, which is what lets a small snip open in a small window. |
| `Theme.xaml` | Shared look for the editor and trim windows, merged in `App.xaml`: palette, button/tool/caption/checkbox/scrollbar/tooltip styles, and the icon set — stroke geometries on a 24-unit grid drawn by the `Icon` style, so icons never depend on which symbol fonts a Windows install has. Caption glyphs are the one exception (Segoe Fluent Icons / MDL2, the system's own). |
| `DarkWindow.cs` | Frameless-window plumbing for those two windows: dark DWM frame + rounded corners, min/max/close commands, and the maximized inset — `WindowChrome` maximizes to the work area *plus* the invisible resize frame, so without it the edges and caption buttons sit off screen. |
| `SettingsWindow.xaml` | Hotkey recorder (both hotkeys) + preferences. |
| `Settings.cs` | JSON persistence (`%APPDATA%\WinSnipper\settings.json`), `Settings.Current` + `Changed` event. |
| `CaptureHistory.cs` | Reads PNG/MP4 metadata from the current save folder and its Recordings subfolder. Sorts by modification time; frozen, OnLoad image reads release the file before editing or cleanup. |
| `HistoryWindow.xaml` | Capture history from the tray. Virtualized file list, name/date search, type filters, screenshot/video preview and existing editor/trim handoff. Folder scanning and decoding run on workers; a watcher debounces refreshes and a revision guards stale previews. |
| `TrayIcon.cs` | WinForms `NotifyIcon`, menu, runtime-drawn fallback glyph. |
| `StartupManager.cs` | HKCU `Run` key toggle. |
| `Util.cs` | PNG save, clipboard retry wrappers (image / file / text). |
| `AutoCleanup.cs` | Opt-in: recycles `Snip *.png` / `Recording *.mp4` older than N days (save dir + `Recordings\`), via `SHFileOperation` `FOF_ALLOWUNDO` — Recycle Bin, never a hard delete. |
| `RecordingHud.xaml`, `RecordingHudLayout.cs` | Recording controls with labels, elapsed/paused state and safety shortcuts. Placement and drag clamping use one real monitor's work area, never the combined desktop rectangle. Prefer outside the recording; fullscreen puts controls inside. WGC excludes the HUD. Compatibility backends clear embedded affinity so controls may be recorded rather than becoming a black box. Border strips stay outside. |
| `TrimWindow.xaml` | Filmstrip trim editor: draggable in/out handles, playhead, time bubble, selection-bounded playback. Drags never seek per pixel — visuals are instant, the `MediaElement` preview follows on a ~90 ms throttle. Filmstrip tiles are sized to the clip's aspect (from `MediaElement.NaturalVideoWidth/Height`) and tiled to fill the timeline, rebuilt on a debounced resize. Handles sit *inside* the kept range (QuickTime-style) and a grab keeps its offset, so a handle never jumps to the cursor. Errors show inline, not in a dialog. |

## Recording pipeline (`src/Recording/`)

| File | Responsibility |
|---|---|
| `RecordingManager.cs` | One recording end-to-end: live overlay → even-sized region → `ScreenRecorder` + HUD → stop → clipboard file + video thumbnail. The hotkey toggles start/stop. 3 h runaway guard. |
| `ScreenRecorder.cs` | Capture thread + MF sink writer. Emits strict **constant frame rate** — the H.264 encoder MFT re-stamps timestamps at the declared fps, so the sample *count* is the timeline; late frames are filled with duplicates of the newest capture (encode to ~nothing). Forces a keyframe every second (`AVEncVideoForceKeyFrame`) because some hardware encoders accept `AVEncMPVGOPSize` and ignore it; falls back to the software encoder if hardware refuses. `timeBeginPeriod(1)` while recording (default 15.6 ms sleep quantum caps GDI loops near 20 fps). Diagnostics per session → `%APPDATA%\WinSnipper\recorder.log`. |
| `FrameSurface.cs` | The recorder's working frame: a top-down DIB section with its own device context. GDI draws the screen (compatibility backend) and the cursor straight into it and the encoder copy reads the same memory. `CursorState` says whether the pointer changed, so an unchanged screen reuses the previous buffer. |
| `WgcCapture.cs` | Drains the frame pool to the newest frame on every tick (one per tick handed the encoder a picture two frames old). Windows.Graphics.Capture backend (`WINRT` flavor only). The only API that captures hardware-overlay (MPO) planes — where browsers put playing video; BitBlt **and** Desktop Duplication render those black on modern Win11 drivers. Monitor item via `IGraphicsCaptureItemInterop`, free-threaded frame pool polled from the capture thread, cursor drawn manually. |
| `DesktopDuplication.cs` | DXGI Desktop Duplication backend + the shared `IRegionCapture` interface. Hand-rolled D3D11/DXGI vtables — placeholder methods are named `ReservedN`, **never** `_VtblGap*` (the runtime parses that prefix as a multi-slot gap directive and the vtable shifts). |
| `MediaFoundation.cs` | Minimal MF COM interop: sink writer, source reader, samples/buffers, `ICodecAPI`. Vtable order is load-bearing. All GUIDs verified against the Windows SDK headers — several online snippets circulate wrong ones. |
| `VideoTrimmer.cs` | Frame-accurate trim: source reader decodes to RGB32, sink writer re-encodes `[start, end]`. Re-encoding (not compressed-copy) keeps cuts exact regardless of GOP. Frames go through `VideoFrames.PackSample` first — passing the decoder's own buffer to the encoder sheared every frame whenever the width was not a multiple of 16. Re-encodes at 1.6× the source bitrate to limit generation loss. |
| `VideoFrames.cs` | The one place that turns a decoded RGB32 sample into packed top-down BGRA. Handles the coded-frame pitch trap: decoders may hand back the macroblock-aligned frame (e.g. 1136×640 for 1124×628) as a 1-D buffer while the type claims display stride — real pitch is derived from buffer length / coded height when `IMF2DBuffer` is absent. Copying at the wrong pitch produces diagonal smears. |
| `VideoThumbnails.cs` | Filmstrip frames via source reader, through `VideoFrames`. Decodes forward past the seek's keyframe to the requested timestamp, or neighbouring cells show the same picture. |

Capture ladder at runtime: **WGC → Desktop Duplication → GDI**, chosen per
recording, falling down a rung on any failure (spanning regions, rotated
displays, RDP, device loss mid-recording).

## Process lifecycle and supervision

Reliability rules added October 3, 2026: PNG writes stage/flush a unique
temporary file beside the destination before committing it. Thumbnail file
actions await save success and keep timed-out jobs observable. Editors keep
dirty annotations open on failure and guard their asynchronous save/close
work. Clipboard retries yield on the owning UI thread and stop when their
request or clipboard sequence is superseded. Recording errors suppress success
thumbnails; concurrent stops await one completion. [Checks and limits](RELIABILITY.md).

WinSnipper has no main window, so a dead process looks exactly like a working
one until you press the hotkey. Three pieces make that state visible and
self-correcting.

| Piece | Where | What it does |
|---|---|---|
| Single-instance mutex | `App.OnStartup` | `WinSnipper_SingleInstance`. Only the instance that *claims* it may release it; a losing launch disposes the handle and exits before touching anything else. |
| `--watchdog` | `App.OnStartup` | Entry point for the keep-alive task. Exits immediately if `user-quit.flag` exists; otherwise falls through to the mutex, which turns the launch into a no-op or a relaunch. |
| `WinSnipper Keep-Alive` | Scheduled task, installed by `tools\winsnipper.ps1` | Runs the exe with `--watchdog` at logon and every 2 minutes. `MultipleInstances=IgnoreNew` + `ExecutionTimeLimit=0` means Task Scheduler counts the running exe as the task, so the ticks are free while the app is alive. |

The exit-reason ladder, most to least graceful, all recorded in
`%APPDATA%\WinSnipper\session.log`:

| Reason | Marker written? | Watchdog relaunches? |
|---|---|---|
| Tray *Exit* (`QuitFromTray`) | yes | no — deliberate quit stays quit |
| `winsnipper.ps1 stop` | yes | no |
| `SessionEnding` (logoff/shutdown) | **no** | n/a — nobody is logged on to run it |
| Unhandled background exception | no | yes |
| Killed, or a hard crash (`AccessViolation` out of COM interop, which no managed handler can catch) | no | yes, within 2 min |

Only a run that claimed the mutex writes a `startup` line, and only a clean
shutdown writes the matching `exit`. **A `startup` with no `exit` after it was
killed or crashed hard** — that asymmetry is the whole diagnostic.

`SessionEnding` deliberately does *not* write the quit marker. It looks
symmetric with the other deliberate exits and is wrong: the marker would
survive the reboot and suppress the next logon's start.

## Decisions worth knowing

- **2026-09-21 hotkey hardening:** application hotkey subscribers run on workers;
  the callback only matches, suppresses and queues. A native 15-second timer
  on the hook thread replaces the hook even if WPF is blocked. Replacement is
  installed before the old hook is removed. Key repeats and matching releases
  are swallowed; one pending UI request per operation prevents a backlog.
- **2026-10-13 screenshot window reuse:** retain one hidden screenshot HWND,
  with no screenshot reference while idle. (Superseded 2026-10-29: with the
  shared capture surface, the hidden selector keeps it attached; see
  `ScreenCapture.cs` above.) Selection still uses `ShowDialog`;
  acceptance and cancellation call `Hide`, keeping the HWND for the next snip.
  A separate accepted flag replaces `DialogResult` for this reusable window.
  Refresh monitor bounds, mode and hover caches for every capture. `IsOpen`
  covers a visible selector or a reservation while background capture runs,
  never an idle hidden HWND. Recording selectors adopt this same lifecycle as
  of 2026-10-24; see [recording controls](RECORDING-CONTROLS.md).
  Async requests retain their pending flag and priority scope through completion.
  Capture failure restores thumbnails, releases the reservation and reports the
  error. Timing handlers detach after every show, so the cached window cannot
  retain old traces. Evidence and limits: [heavy-load work](PERFORMANCE-2026-10-13.md).

- **Hotkey override**: `RegisterHotKey` cannot claim Win+Shift+S (the shell owns
  it). A low-level hook fires first and can swallow it. The override exists
  only while the app runs.
- **The keyboard hook must never live on the UI thread.** Windows delivers
  LL hook callbacks on the thread that installed the hook. Behind a busy WPF
  UI thread the callback can exceed `LowLevelHooksTimeout`; Windows passes
  the key onward and can silently remove the hook. Keep application subscribers
  off that thread too. The dedicated pump and worker dispatch reduce exposure;
  the native recovery timer covers silent removal. System-wide stalls can
  still delay managed callbacks, so this is not an absolute timing guarantee.
- **PrintScreen has both hook and Windows association routes.** The binding is
  enabled when the selected Windows default is WinSnipper, allowing cold launch;
  it is disabled for resident-only interception when another handler is default.
  Preserve the original and last-applied values. Never forge UserChoice/hash.
  Alt+PrintScreen and unrelated Windows capture APIs are left alone.
- **Selector pixels are never copied; only the selection is.** The desktop is
  blitted into a shared section that WPF maps and reads in place. The obvious
  alternative — blit into a GDI bitmap, hand the pixels to `BitmapSource.Create`
  — copies the entire desktop into a fresh LOH array on every snip (~24 MB at
  5760 × 1080). Since 2026-10-29 the section and its WPF bitmap are reused for
  the session as well: each new desktop-sized WPF bitmap made WPF force a full
  GC, which on a trimmed process paged the whole heap back in at the hotkey.
  [Evidence](PERFORMANCE-2026-10-29.md).
- **2026-10-29 cold path:** the installed copy lives on the SSD
  (`%LOCALAPPDATA%\Programs\WinSnipper`) with `dist` as a directory junction,
  because `B:` is a saturated hard drive and an idle app reloads evicted code
  from its exe. Activation compares kernel image paths on both sides
  (`QueryFullProcessImageName`), which resolve the junction alike. The snip
  path copies to the clipboard before any disk access; the save worker settles
  name clashes; the editor opens from memory and its writes wait for a pending
  first save.
- **DPI**: the process is Per-Monitor-V2 (`app.manifest`). Capture and
  selection run in physical pixels; WPF surfaces are mapped 1 DIP = 1 px and
  scaled visually, so output never depends on display scaling.
- **No dialogs**: closing the editor saves silently and refreshes the
  clipboard. This is a product decision, not an oversight.
- **WinRT & the TFM**: `net8.0-windows10.0.22621.0` (`-p:EnableWinRT=true`)
  pulls the Windows SDK projection (~24 MB in the single-file exe) for
  `Windows.Graphics.Capture`; 22621 specifically for `IsBorderRequired`.
  `SupportedOSPlatformVersion` stays 10.0.19041 — newer APIs are try/caught.
  The lite flavor stays on plain `net8.0-windows` and records via Desktop
  Duplication instead of WGC. OCR was removed on 2026-11-30; the WinRT flavor
  still publishes as `WinSnipper-OCR.exe` because the elevated task, Run value
  and capture registration name that file.
- **WinRT + STA**: never block on WinRT async from the UI thread
  (`.GetResult()` deadlocks). Await it.
- **Recording controls must stay reachable.** Work-area placement and drag
  clamping keep them on a real monitor, including fullscreen, mixed-DPI and
  disjoint monitor layouts. Ctrl+Shift+F10 pauses/resumes and Ctrl+Shift+F12 stops
  while recording; an independent bounded worker delivers these outside the
  hook callback. The tray adds pause/resume, stop/save and control recovery.
  Only WGC excludes an embedded HUD. Before GDI fallback, the recorder synchronously
  clears native HUD affinity directly on its worker to avoid protected black pixels
  and posts UI status separately. A native-affinity gate and the recorder's current
  mode prevent stale UI updates from re-protecting the embedded bar.
  Compatibility mode can include the controls and reports that tradeoff. Border
  strips always remain outside the recording. See [recording controls](RECORDING-CONTROLS.md).
- **Video timing**: the MP4 timeline comes from sample count × frame
  duration, not from the timestamps you write — the encoder MFT re-stamps
  them. CFR with duplicate-fill is the only reliable way to keep wall-clock
  time.
- **Supervision lives outside the process, not inside it.** An in-app watchdog
  cannot restart an app that took an `AccessViolationException` — the process
  is already gone. The relauncher has to be something the OS owns, hence the
  scheduled task; the app's only job is to honour the quit marker so the task
  doesn't fight a deliberate exit.
- **Verify interop GUIDs against the SDK headers** (`%ProgramFiles(x86)%\
  Windows Kits\10\Include\...\um\*.h`) — wrong GUIDs fail as `E_INVALIDARG`
  / `E_NOTIMPL` at runtime with no other clue.
