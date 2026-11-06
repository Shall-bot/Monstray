# ⚡ PokéTray: Project Documentation & System Reference

**Version:** `1.1.0` (glass-dark redesign)
**Target Framework:** `.NET 10 LTS (net10.0-windows10.0.19041.0, Windows 10 2004 or later)`
**Architecture:** Pure WPF + native Win32 interop (no WinForms)
**Author / Maintainer:** Sal
**Status:** 28/28 automated verification tests passing
**UI language:** English

---

## 1. Visual Gallery

| Visual | Preview |
|:---|:---|
| **Tray (live render)**<br>Glass-dark shelf with five items; a Cut item and the hover ✕ are visible | ![PokéTray tray](./img/poketray_tray.png) |
| **macOS-style genie**<br>Frames of the open animation, from the pet to the full tray | ![Genie frames](./img/poketray_genie_frames.png) |
| **Design reference**<br>Original glass-dark concept mockup | ![Glass mockup](./img/poketray_glass_mockup.jpg) |
| **Shiny Mega Gengar sprite sheet**<br>All 88 frames (#00–#87) | ![Gengar sprite sheet](./img/gengar_front_frames.png) |

---

## 2. Summary

**PokéTray** is a lightweight Windows desktop companion with a temporary file shelf. Gengar walks along the
taskbar; click him to open a translucent glass tray where you can park files, images, links and text
while you work. You can then drag them out to wherever they need to go.

It is written in C# on .NET 10 with hardware-accelerated WPF and direct Win32 interop, with no Electron
and no WinForms.

```
+-----------------------------------------------------------------------------------+
|  PetWindow (Gengar)        click / right-click / drop / Quick-Catch (drag + C)    |
|        │  genie open / close (reversible)                                         |
|        ▼                                                                          |
|  DrawerWindow (glass tray) cards · list · marquee · undo · drop target · drag-out |
|        │                                                                          |
|        ▼                                                                          |
|  Core: BasketStore · TrayPersistence · IngestService · DragOutService ·           |
|        QuickCatchGestureService · SessionManager                                  |
+-----------------------------------------------------------------------------------+
```

---

## 3. User Guide

### 3.1. Opening and closing the tray
| Action | Result |
|:---|:---|
| Click Gengar | Opens the tray with a macOS-style genie effect out of the pet |
| Click Gengar again, the PokéBall (top-right of the tray), press `Esc`, or click anywhere outside | Closes the tray (genie back into the pet) |
| Click Gengar while the animation is still running | The animation reverses immediately, with no waiting |

| **`Alt+Q`** (anywhere) | Opens the tray right under the mouse pointer (above it near the bottom of the screen). The genie still flies out of Gengar to that spot, and back into him on close. Press again to close |

The shortcut lives in `%LOCALAPPDATA%\PokeTray\settings.json` (`"openTrayHotkey": "Alt+Q"`). Change it to
any combination with at least one modifier, e.g. `"Ctrl+Shift+Space"`, and restart PokéTray. While PokéTray
runs, Windows sends that combination to PokéTray instead of the focused app (with Alt+Q, Office's
"Search / Tell me" box is the only common app feature this takes over).

While the tray is open, Gengar stands still (idle) and his item-count badge is hidden, because the
tray header shows the count.

### 3.2. Putting things in the tray
* **Drop on Gengar or on the open tray.** The tray glows blue while a file is over it.
* **Hold `Shift`** while dropping to store a **Cut** reference. The original file is moved only when you
  drag it out of the tray.
* **Quick-Catch:** while dragging something anywhere (Explorer, Chrome, Figma…), press **`C`** to catch it
  without moving the mouse to Gengar. Press **`X`** instead to catch it as a Cut.
* Supported: Explorer files, virtual files (Figma, 7-Zip, WinRAR, Outlook), raw images, browser links
  (saved as `.url`), and text snippets (saved as `.txt`).

### 3.3. Working with items
| Action | How |
|:---|:---|
| Select | Click a card. Use `Ctrl`/`Shift`+click for several, drag on empty space for a marquee, or `Ctrl+A` for all |
| Clear the selection | "Deselect" in the header chip, or `Esc` |
| Remove one item | Hover the card, then click the round **✕** |
| Remove the selection | `Delete` / `Backspace`, or the trash button |
| Clear the tray | Trash button with nothing selected (pinned items are kept) |
| Pin / unpin | Hover a card and click the round pin at its top-left corner, or press `P` on the selection |
| Sort | The ⇅ button: Recently added, Name, Size or Type. Pinned items always stay first; the choice is remembered |
| Undo a clear | "Undo" in the toast (5 s), or `Ctrl+Z` |
| Drag out | Drag a card, or hold and drag the **↗** button to take everything (or the selection) |
| Grid / List | Segmented control at the left of the toolbar |
| Scroll | Mouse wheel scrolls the shelf sideways; a thin scrollbar appears on hover |
| Details | Hover a card to see a tooltip with size, mode and path |
| Open | Double-click a card, or press `Enter` on the selection |
| Item menu | Right-click a card: **Open**, **Show in folder** (selects the original file in Explorer), **Copy path**, **Pin / Unpin**, **Remove from tray**. Pin and Remove apply to the whole selection |

Cut items have a dashed orange outline, a scissors mark, and an orange "Cut · size" label.
Pinned items show a blue pin at the card's top-left corner at all times.

Files from Explorer are kept **by reference** (no copy). The tray watches their folders: rename a file
and its card follows the new name; delete it or move it to another folder and the card dims to
"File not found" right away; put it back and the card returns to normal. Items whose file is still
missing are dropped the next time PokéTray starts.

### 3.4. Gengar's menu (right-click)
* **Open tray / Close tray**, with the item count.
* **Pause pet / Resume pet**: pause or resume walking.
* **Pet position…**: opens a popover next to Gengar with a **Pet height** slider (taskbar ↔ top of the
  screen, arrow keys work too) and **Back to the taskbar**.
* **Start with Windows**: auto-start switch.
* **Quit**: the tray contents are kept.

The notification-area icon has the same dark menu, plus **Clear tray**.

### 3.3a. Quick Look and Convert (`Space`)

Select a card and press **`Space`** (or right-click → **Quick Look**). A large preview zooms out of the card:
images, text and code, ZIP contents, folders, and the Windows thumbnail for everything else (PDF, Office, video).
**`←` `→`** browse the tray, **`Enter`** opens, **`Space`** / **`Esc`** close.

**Convert ▾** opens a bubble with one accordion section per kind of result. Everything runs on this PC, offline:

| From | To | Done by |
|---|---|---|
| PNG, JPG, WebP, BMP, TIFF, GIF, ICO | PNG, JPG, WebP, BMP, TIFF, GIF, PDF | PokéTray itself (Windows codecs, SkiaSharp for WebP) |
| PDF | DOCX, RTF | Microsoft Word (2013 or later) when it is the registered Office app: PDF Reflow keeps layout, tables and pictures. PokéTray switches off Word's "Word will now convert your PDF" message for that one open and restores it right after |
| PDF | DOCX, TXT | PokéTray itself (PdfPig + OpenXML) when Word is not available (e.g. WPS registered instead): text and headings only. Scanned PDFs are read with Windows' OCR |
| Any picture | 50 %, max 1920 px, max 1280 px, Compress (JPG / WebP) | PokéTray itself; saved as `photo (1920px).jpg` etc., never enlarged |
| Any picture | Copy text, Save .txt | Windows' built-in OCR (`Windows.Media.Ocr`), offline; needs a Windows language with OCR |
| Any file or folder | ZIP | PokéTray itself |
| ZIP | Extract here | into a new folder next to it (never into an existing one) |
| DOC, DOCX, RTF, ODT, TXT, MD, HTML | PDF, DOCX, RTF, ODT, TXT, HTML | the Office app registered for automation (Word or WPS Writer), invisible |
| XLS, XLSX, CSV, ODS | PDF, XLSX, CSV, ODS | Excel (or WPS Spreadsheets), invisible |
| PPT, PPTX, ODP | PDF, PPTX, ODP | PowerPoint (or WPS Presentation), invisible |

The result is saved next to the original (never over it: `photo (1).webp` when the name is taken) and added to the
tray. With several cards selected, the bubble offers **This file | All N selected**: the choice is applied to every
selected file that supports it (others are skipped and counted), ZIP makes one archive of all of them, and Copy text
copies all the text. Office conversions need an Office app; without one those chips are greyed out. PokéTray never closes an Office
window you have open. Windows routes "Word.Application" to whichever suite registered last: with WPS installed,
WPS does the work.

### 3.4a. Timer tab (Pomodoro, countdown, stopwatch)

The tray header has a **Files | Timer** switch; **`Tab`** flips between them while the tray is open (the tray reopens on the tab you used last). The Timer tab has three modes:

| Mode | What it does |
|---|---|
| **Pomodoro** | Focus (15 / 25 / 50 min), 5 min short break, 15 min long break after the 4th round. Phases roll over by themselves; **Skip** jumps to the next phase |
| **Timer** | Countdown with presets (1 / 5 / 10 / 30 min) and `-` / `+` for one minute |
| **Stopwatch** | Counts up |

Focus is blue, breaks are green (short) and purple (long), the stopwatch is cyan. `Space` starts or pauses on this tab.
A green dot on the **Timer** tab shows that something is running.

Timers keep going while the tray is closed. Gengar's count badge then becomes one glass pill above him: the **time
left** (with a small ring) on the left and the **number of files** in the tray on the right (no files: time only;
over 99: `99+`). When the timer stops, the pill goes back to the plain count badge. When a phase or countdown ends, a
small "Focus complete" message appears with the Windows notification sound (set `"timerSound": false` in
`settings.json` to silence it). Dragging files over the tray switches back to the Files tab.

### 3.5. Only one PokéTray at a time
Launching PokéTray again (Start menu, shortcut, double-clicking the exe) does not start a second copy:
the running Gengar simply opens his tray.

### 3.6. The tray survives restarts
Items stay in the tray across quitting, updating, Windows restarts and crashes. A file is only discarded
when you remove it from the tray. See §4.6 for how this works.

---

## 4. Technical Specification

### 4.1. Desktop companion (Gengar)
* 88-frame sprite: Walk 37 frames (`#42–#78`), Idle 42 frames (`#00–#41`); deterministic Walk 1× → Idle 2×.
* Edge detection with direction flipping, gravity back to the taskbar after a manual drag.
* Hand cursor on hover; size-all cursor while dragging the pet.
* Count badge: dark glass pill (`#B8222227`, 1px `#47FFFFFF` border, soft shadow). The digits are drawn
  as geometry centred on their ink bounds. One digit makes a 20×20 circle, more digits a pill, and the
  maximum shown is `99+`. The badge pops when the count grows and is hidden while the tray is open.

### 4.2. Glass tray (`Drawer/DrawerWindow.cs`, `Drawer/DrawerStyles.xaml`)
* **Geometry:** 600 × 232 tray, 20 px corner radius. The window adds a transparent 24 px margin for the
  shadow and extends down to the pet for the genie funnel. Clicks pass through those transparent areas.
* **Glass:** fill `#F0222227` (94 %), 1 px `#24FFFFFF` hairline. The shadow (30 px blur, 50 %) is drawn only
  outside the tray, so the glass stays translucent.
* **Positioning:** centred above the pet, or below it when there is no room, clamped to the work area of
  the monitor the pet is on.
* **Cards (98 × 126):** filled thumbnails for images and video, shell icons otherwise. Colour-coded type badge,
  width-based middle truncation that keeps the extension, hover lift, and a round ✕ that is hit-testable only
  while visible. The ✕ is drawn as a path so it is exactly centred.
* **Animations:** cards enter with a scale/slide and leave with a shrink plus gap collapse. The empty state
  shows a dashed drop zone with a `C` key hint. Tooltips close on mouse-leave.
* **List view:** vertical 38 px rows showing name, badge and size.
* **Toolbar:** Segoe Fluent icons (falling back to Segoe MDL2 Assets), hover/press states, dark tooltips.

### 4.3. Genie animation
After genie.js by Hakan Bilgin:
* On open/close the tray is rendered to a bitmap at the window DPI and cut into thin slices
  (2 device px, snapped to the pixel grid, no overlap).
* Each slice is a `Rectangle` with an `ImageBrush` whose `Viewbox` selects exactly its band, so every pixel
  is drawn once.
* The slices form a sine-shaped funnel from the tray's far edge to the pet (54 px mouth).
* One progress value `t` drives everything per frame (`CompositionTarget.Rendering`), integrated from real
  frame time:
  * **flow** (`t` 0–0.74): the content slides out of the pet through the funnel.
  * **fan** (`t` 0.36–1): the funnel relaxes, rolling from the far edge towards the pet.
  * **shadow** fades in over the last stretch.
* Open takes 640 ms and close 540 ms. Close is the same pose played backwards, so the pet side pinches
  first. Because `t` is integrated, the animation can reverse mid-way without a jump.
* The live tray and the last genie frame are pixel-identical (verified at 125 % DPI). Reduced-motion
  settings fall back to a fade.

### 4.4. Universal drop ingest (5 priorities, `Drop/IngestService.cs`)
1. `CF_HDROP` Explorer files: Copy or Cut via `Preferred DropEffect`. Cut from Temp/cache folders is
   downgraded to Copy.
2. `FileGroupDescriptorW` + `FileContents` virtual files (Figma, WinRAR, 7-Zip, Outlook).
3. Image streams (`PNG`, `DIB`, `BitmapSource`), saved as lossless PNG.
4. Browser URLs, saved as `.url` Internet Shortcuts.
5. Plain text, saved as UTF-8 `.txt`.

### 4.5. Quick-Catch
Low-level `WH_KEYBOARD_LL` + `WH_MOUSE_LL` hooks: while the left button is held, `C` catches the dragged items
and `X` catches them as a Cut (like Ctrl+X). The key is swallowed during the drag so the source app does not react to it. It falls back from the active OLE payload to `IShellWindows` selection and the
clipboard.

### 4.6. Sessions and persistence (`SessionManager.cs`, `Basket/TrayPersistence.cs`)
* Copied files live in `%LOCALAPPDATA%\PokeTray\session\<yyyyMMdd_HHmmss>_<pid>\`.
* Every store change is written atomically to `%LOCALAPPDATA%\PokeTray\tray.json`.
* **Start-up:**
  1. Items are restored *before* stale session folders are cleaned. Copy files are moved into the new
     session, and Cut references are kept if the original still exists.
  2. Only after that are leftover folders deleted, except folders owned by another PokéTray instance that
     is still running (PID + start time check).
* **Exit:** files still in the tray are kept; only orphans (removed or cleared items) are deleted.
* Test runs (`--full-test`) never read or write `tray.json`.

### 4.7. Menus and popover (`Ui/MenuTheme.xaml`, `Ui/MenuTheme.cs`, `Ui/PositionPopover.cs`)
* Dark glass `ContextMenu` with rounded rows, Fluent icons, an accent-blue highlight, trailing text, and a
  toggle switch for checkable items.
* Position popover: glass panel beside the pet, with a custom slider (blue fill, white thumb) and a ghost
  button.

---

## 5. Repository Layout

```
PokéTray\                              # Git repository root
├── README.md                          # Short overview + quick start
├── PokeTray.slnx                      # Solution
├── .gitignore                         # bin/, obj/, .vs/, publish/ are never committed
├── docs\
│   ├── DOCUMENTATION.md               # This document
│   └── img\                           # Screenshots & mockups used by the docs
├── tools\
│   └── figma-bridge\                  # Figma plugin that streams frames into PokéTray
└── src\
    └── PokeTray\                      # C# WPF project (.NET 10)
        ├── PokeTray.csproj
        ├── App.xaml / App.xaml.cs     # Entry point, CLI switches (--full-test, --generate-icon), test suite
        ├── SessionManager.cs          # Session folders, crash recovery, live-instance protection
        ├── Assets\                    # Gengar sprites (88 frames), PokéBall icon
        ├── Basket\                    # BasketItem, BasketStore (observable, undo restore), TrayPersistence
        ├── Drawer\                    # DrawerWindow (tray + genie), DrawerStyles.xaml, DragOutService, ThumbnailProvider
        ├── Drop\                      # IngestService, FileContentsReader
        ├── Interop\                   # Win32 P/Invoke, Quick-Catch hooks, tray icon, auto-start
        ├── Pet\                       # PetWindow (Gengar, badge, menu), PixelSpriteGenerator
        └── Ui\                        # MenuTheme (dark menus), PositionPopover
```

---

## 6. Verification Test Matrix (28/28 PASS)

Run with `dotnet run --project src\PokeTray -- --full-test`. The report is written next to the executable
(`full_test_report.txt`).

| ID | Scenario | Verified assertions |
|:---|:---|:---|
| **T01** | Crash recovery & session cleanup | Stale session folders removed; live instances' folders untouched |
| **T02** | Figma bridge ingest | Multi-item virtual bundle, SHA-256 byte-exact for SVG & PNG |
| **T03** | Virtual file stream header | `FileGroupDescriptorW` binary layout (1,188 bytes) |
| **T04** | Explorer drop & deduplication | Duplicate drop rejected |
| **T05** | Copy item removal | ✕ removes the card; source file intact |
| **T06** | Shift+Drop (Cut) | Cut reference stored without moving the original |
| **T07** | Cut cancellation | ✕ on a Cut item leaves the original untouched |
| **T08** | Cut execution | Item auto-removed once the original is moved on drag-out |
| **T09** | Temp/cache Cut protection | Cut from Temp/cache downgraded to Copy |
| **T10** | Format priorities 3–5 | PNG stream, `.url`, `.txt` ingested |
| **T11** | Thumbnails | Decoded bitmaps & shell icons |
| **T12** | Pet + tray lifecycle | Open/close cycle without crash (memory reported) |
| **T13** | Quick-Catch unit | `Drag + C` (catch) and `Drag + X` (catch as Cut) |
| **T14** | Quick-Catch E2E | Simulated drag + `C` captures via clipboard fallback |
| **T15** | Auto-start & assets | Run key, PokéBall icon, 88 Gengar frames |
| **T16** | Pet animation & position | Walk 1× → Idle 2×, pause toggle, Y offset |
| **T17** | Universal Quick-Catch formats | Explorer, Chrome data-URI image, Figma SVG; OLE interceptor |
| **T18** | Marquee selection | Marquee hit-testing selects the intersecting cards |
| **T20** | Protected sessions | Cleanup never deletes folders referenced by `tray.json`; legacy copies of real files become references |
| **T21** | Pin & sort | Pinned first for every sort mode, "Clear tray" keeps pinned items, pin + time added survive a restart |
| **T22** | Show in folder | Explorer selects the file; falls back to its folder when the file is gone |
| **T23** | Single instance | A second launch is detected and wakes the running instance |
| **T24** | Live watch of originals | Rename is followed, delete marks the card missing, restoring the file clears it |
| **T27** | Quick Look convert | PNG → JPG / WebP / BMP / TIFF / GIF / PDF (magic bytes, PDF page size), WebP round trip keeps transparency, JPG gets a white background, no overwrite, options per file type, PDF → Word refuses scans, re-joins hyphenated lines, all-caps titles become headings |
| **T28** | Quick Look tools | 50 % / max-edge resize (no enlarging), compress, ZIP of a file + a folder, extract into a unique folder, batch with skips, OCR of a picture and of a scanned PDF |
| **T26** | Timers | Pomodoro phases and long break after 4 rounds, one big step crossing several phases, pause, countdown, stopwatch, `mm:ss` formatting |
| **T25** | Tray shortcut | `Alt+Q` / `Ctrl+Shift+Space` parse, plain keys rejected; tray placed below the pointer, above it near the screen bottom, clamped to the work area |
| **T19** | Tray persistence | Manifest round-trip, file migration from the old session, Cut restore, order kept, orphan cleanup |

> Running the suite while the published app is open is safe for your tray files: test runs skip the
> single-instance lock and never write `tray.json`. T14 may flake in that case, because both processes
> install a keyboard hook. Close the app for a guaranteed clean run.

---

## 7. Performance Notes

Measured on this development PC (Intel UHD + RTX 4060 laptop, 125 % scaling), private memory:

| Situation | GPU rendering (before) | Software rendering (default now) |
|:---|---:|---:|
| Pet only, idle | 73 MB | **47 MB** |
| Tray open | 152 MB | **74 MB** |
| After opening / closing the tray 5 times | 184 MB, growing | **71 MB**, stable |
| Pet idle CPU (per 5 s) | 422 ms | **234 ms** |
| Genie open + close, CPU per cycle | 1.26 s | 1.2 s |
| Genie frame time, average | 9.4 ms | 9.6 ms |

* **Why software rendering:** with hardware rendering, WPF loads the graphics driver into the process (Intel's D3D
  driver and shader compiler alone map ~140 MB) and its caches keep growing. All PokéTray windows are small, so the
  CPU renders them at the same frame rate. `"gpuRendering": true` in `settings.json` switches back.
* **Genie drawn on the CPU:** the tray snapshot is resampled into one `WriteableBitmap`, one device-pixel row at a
  time (16.16 fixed-point bilinear, two colour channels per multiply), only the area that changed is redrawn. This
  replaced ~120 brush-filled slice rectangles and makes the curve smoother (1 px rows instead of 2 px). The last frame
  is pixel-identical to the live tray (max difference 1/255), so the hand-over has no jump.
* **Shadow cached:** the tray's blurred shadow is rasterised once (`BitmapCache`) instead of re-blurred every frame.
* Heavy libraries (SkiaSharp, PdfPig, OpenXML, Windows OCR) load only when Quick Look / Convert first needs them.

---|:---|
| RAM footprint (working set, idle) | ~30 MB |
| Genie animation | Per-frame driver on the render thread; one bitmap draw per pixel |
| Binary size (framework-dependent) | ~5 MB |
| WinForms dependencies | 0 |

---

## 8. Build & Run

### Prerequisites
* Windows 10 (build 19041+) or Windows 11
* .NET 10 SDK (`dotnet --version`)

### Commands
```powershell
# From the repository root
dotnet build src\PokeTray -c Release

# Automated verification suite
dotnet run --project src\PokeTray -c Release -- --full-test

# Publish a standalone build OUTSIDE the repo (the running app and Windows auto-start use this exe)
dotnet publish src\PokeTray -c Release -r win-x64 --self-contained false -o ..\publish

# Launch
..\publish\PokeTray.exe
```

> Publishing over a running copy requires quitting PokéTray first. The tray contents are restored on the
> next start.
