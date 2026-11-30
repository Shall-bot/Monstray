# Monstray

A lightweight Windows desktop companion (Shiny Mega Gengar) with a glass "shelf" tray for parking files
while you work. Drop files on the pet or the tray, then drag them out to wherever they need to go.

Built with C# / WPF on .NET 10, with no Electron and no WinForms. It uses about 30 MB of RAM.

![Monstray glass tray](docs/img/monstray_tray.png)

## Highlights

- **Genie tray:** opens and closes with a macOS-style genie effect that comes out of the pet. Clicking the pet in the middle of the animation reverses it.
- **Paste (`Ctrl+V`):** files (copy or cut), screenshots, images, links and text straight from the clipboard into the open tray.
- **Quick Look (`Space`) + Convert:** big preview of a tray item; convert images (PNG, JPG, WebP, BMP, TIFF, GIF, PDF) Office documents (to PDF and more) and PDF to Word / text; resize and compress pictures, copy text from images (OCR), ZIP and extract, one file or the whole selection, all offline.
- **Notes, checklists and sticky notes:** a Notes tab that keeps notes (with tick-off checklists) until you delete them; drag one out and it becomes an always-on-top sticky note you can type in. Text files can also be edited right in Quick Look (`E`, `Ctrl+S`).
- **Timer tab:** Pomodoro, countdown and stopwatch in the tray; while the tray is closed the time left and the file count share one pill above Gengar.
- **`Alt+Q` anywhere:** opens the tray right under the mouse pointer (configurable in `settings.json`).
- **Glass shelf:**
  - Thumbnails, colour-coded type badges, and a vertical list view.
  - Marquee selection.
  - Hover ✕ to remove a file, with Undo after clearing.
  - Pin items to keep them at the front and out of "Clear tray"; sort by recent, name, size or type.
  - Right-click a card to open it, show it in its folder, copy its path, pin or remove it.
- **Drop anywhere:**
  - Drop files on the pet or on the tray: Explorer files, Figma/7-Zip/Outlook virtual files, images, URLs and text.
  - **Quick-Catch:** while dragging, press `C` to catch the files, or `X` to catch them as a Cut.
- **Drag out:** drag one file, a selection, or everything into any app. Cut items move the original file.
- **Survives restarts:** tray contents are kept across quit, update, reboot and crashes.

See the [user guide](docs/DOCUMENTATION.md#3-user-guide) for every gesture and shortcut.

## Quick start

Requires Windows 10 (19041+) or Windows 11 and the .NET 10 SDK.

```powershell
dotnet build src\Monstray -c Release
dotnet run --project src\Monstray -c Release              # run the app
dotnet run --project src\Monstray -c Release -- --full-test # automated verification suite (18 tests)
```

Publish a standalone build outside the repo:

```powershell
dotnet publish src\Monstray -c Release -r win-x64 --self-contained false -o ..\publish
```

## Repository layout

| Path | What |
|---|---|
| `src/Monstray/` | The WPF application |
| `docs/` | Full documentation ([DOCUMENTATION.md](docs/DOCUMENTATION.md)) and images |
| `tools/figma-bridge/` | Figma plugin that streams frames into Monstray |
