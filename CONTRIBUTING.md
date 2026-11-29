# Contributing

Thanks for the interest! WinSnipper is intentionally small — a single .NET 8
WPF project with no external packages. Please keep it that way: prefer in-box
APIs over NuGet dependencies, and simplicity over configurability.

## Build & run

```powershell
dotnet build -c Release                      # lite flavor (net8.0-windows)
dotnet build -c Release /p:EnableWinRT=true  # WinRT flavor, WinSnipper-OCR.exe (net8.0-windows10.0.22621.0)
.\bin\Release\net8.0-windows\WinSnipper.exe
```

Single-file publish (what releases ship):

```powershell
pwsh -File tools\winsnipper.ps1 build -Flavor both
```

Use this script for `dist` builds: it suppresses the keep-alive watchdog while
replacing the executables and restarts the app if it was running. Direct
publishing to `dist` can fail when the watchdog relaunches a locked executable.

Smoke test (screenshot + a 2 s screen recording + a trim round-trip;
exit code 0 = pass):

```powershell
.\WinSnipper.exe --selftest
# writes _selftest.png/.mp4/_selftest_trim.mp4 to the snips folder;
# on failure also _selftest_error.txt. Recording diagnostics land in
# %APPDATA%\WinSnipper\recorder.log.
```

Debug helpers: `--trim <file.mp4>` opens the trim editor directly;
`--thumbdump <file.mp4>` dumps filmstrip frames as PNGs next to the file.

For capture performance changes, run:

```powershell
pwsh -NoProfile -File tools\measure-capture.ps1
```

For shortcut dispatch and overlay lifecycle changes, also run
`pwsh -NoProfile -File tools\test-hotkey.ps1`. It checks worker dispatch,
repeat/release suppression, asynchronous request coalescing, boost expiry,
capture failure cleanup and prepared-overlay pixel equivalence. It also opens
a small nonactivated modal window far offscreen to verify accept/cancel/accept
on the same HWND, keeping the capture surface attached while idle and detaching
per-show timing handlers. Windows far off screen are never rendered, so the
check that every show displays the current capture (not a stale GPU copy)
draws the real selector in small windows that DWM cloaks and reads them back
with `PrintWindow`. It installs no hooks, sends no input, shows nothing on the
desktop and never touches the clipboard. The real capture-worker check uses the
app's DPI manifest.

This compares current capture source with the pre-optimization baseline in a
temporary .NET 8 harness using the app's DPI manifest. It captures the desktop
in memory, opens no windows, sends no input and saves no screenshots. It checks
pixel ownership, dimensions, opacity, a crop/PNG round-trip and GDI handles.
The SDK may restore the harness's framework references. The temporary source
and build directory remains under the system temp folder for inspection.

The benchmark measures capture preparation only. For a reported opening delay,
include the relevant `performance` lines from `%APPDATA%\WinSnipper\session.log`
and whether it was the first opening after startup. Review any log before
sharing it, since lifecycle lines include the executable path.
See [performance evidence](docs/PERFORMANCE.md) for the recorded results.

For editor or trim-window UI changes, render every state to PNGs:

```powershell
pwsh -NoProfile -File tools\ui-shots.ps1           # -> artifacts\ui-shots\
pwsh -NoProfile -File tools\ui-shots.ps1 -Readme   # also refreshes docs\images\
pwsh -NoProfile -File tools\ui-shots.ps1 -HistoryOnly # focused history states and regressions
```

It builds the app into a temp folder, shows the windows far off-screen (never
activated, never in the taskbar), captures them with `RenderTargetBitmap` and
exits without closing them, so nothing appears on your desktop, no input is
sent and the clipboard is untouched. Content is a synthetic dashboard and a
synthetic screen recording (needs `ffmpeg` on PATH). It drives private members
by reflection, so a rename in `EditorWindow`/`TrimWindow` means a matching
edit in the script. Review the PNGs, not the XAML: an unreadable crop outline
and a theme that crashed startup were both invisible in code and obvious in
the renders.

## Code layout

For save, clipboard, thumbnail handoff or recording completion changes, run:

```powershell
pwsh -NoProfile -File tools\test-reliability.ps1
```

It injects failing writes, fake clipboard writers and a real recording
finalization fault. No clipboard writes, synthetic input or visible windows;
the small recording remains in a private temporary fixture. Error-state PNGs
and the passing case list are written to `artifacts/reliability`. See
[the verification record](docs/RELIABILITY.md).

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the component map.

## Ground rules

- One feature per PR, keep the diff tight.
- UI changes follow the existing design language: dark, frameless, rounded,
  one accent color, no dialogs that interrupt the flow. Use the styles and
  icons in `src/Theme.xaml`; a new icon is a stroke geometry on the 24-unit
  grid, not a symbol-font glyph.
- Anything that adds a confirmation prompt to the snip→annotate→paste loop
  will be rejected — frictionlessness is the product.
- New editor elements must go through the shared undo/redo stack and render
  correctly through `Composite()` (save/copy/crop all rely on it).
