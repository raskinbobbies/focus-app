# Focus

Focus is a Windows desktop workspace app that groups the windows, web pages, and Outlook emails for one task into a single **focus view**, presented as tabs inside one window.

When you switch views, Focus hides the other views' windows and suspends their web tabs so your desktop stays uncluttered and background work uses less memory. Close a tab or quit Focus, and every app window returns to your desktop exactly as it was.

## What Focus does

- **Focus views** — Keep each task or project in its own view with a name and colour. Mix native Windows apps, built-in web tabs, and Outlook emails side by side.
- **Split panes** — Divide a view into side-by-side or stacked panes, each with its own tab strip, so you can read a document, check email, and work in another app at the same time.
- **Drag-to-add drop strip** — Drag any window by its title bar and a drop strip appears at the edge of the screen. Drop it onto an existing view or **+ New view** to pull it into Focus.
- **Quick switcher & floating view switcher** — Search every view and tab with **Ctrl+Alt+Space**, cycle recently used views with **Alt+\`** / **Alt+Shift+\`**, jump directly with **Ctrl+Alt+1…9**, or use the floating view overlay.
- **Parked views** — Park a view you are done with for now to keep it out of your active list without losing its web tabs or layout, and bring it back when you need it again.
- **Outlook email panel** — Lists emails for the current view through local Outlook COM so you can open messages straight into a tab. Read-only by default; Outlook category tagging stays off unless you turn it on in Settings.
- **Hands-off mode** — Never touches apps on your Hands-off list (such as games and anti-cheat software) or full-screen apps, so Focus stays out of the way when you are gaming or presenting.
- **Window safety** — Closing a window tab returns the window to the desktop without closing the app. Quitting Focus returns all windows, and after a crash the next launch recovers any windows Focus had hidden.
- **Local-first & private** — Everything stays on your PC in `%LOCALAPPDATA%\Focus`. No accounts, no cloud sync, and no telemetry.

## Shortcuts

- **Ctrl+Alt+Space** — Quick switcher (search every view and tab)
- **Alt+\`** / **Alt+Shift+\`** — Cycle recently used views
- **Ctrl+Alt+1…9** — Switch directly to a view
- **Ctrl+T** — New web tab
- **Ctrl+W** — Close current tab (returns an app window to the desktop)
- **Ctrl+Tab** / **Ctrl+Shift+Tab** — Next / previous tab
- **Ctrl+L** — Focus address bar

## Build

Requires Windows and the .NET 10 SDK.

```powershell
dotnet build src/Focus
dotnet test tests/Focus.Tests
dotnet publish src/Focus -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ../Focus-builds/<date>
```

The published `Focus.exe` runs without .NET or admin rights installed.

The build also puts the admin helper, `FocusHelper.exe`, next to `Focus.exe` (for apps that run as administrator; see [docs/ELEVATED_APPS.md](docs/ELEVATED_APPS.md)). It is the pinned file `tools/helper/FocusHelper-<v>.exe`, and the build fails unless it has the SHA-256 in the `.sha256` file beside it. Never run `FocusHelper.exe` as administrator from the build folder: Focus installs it into Program Files (Settings → Admin apps) and starts it from there.

Rebuild the helper only when `src/FocusHelper` changes:

```powershell
cd src/FocusHelper
dotnet publish -c Release -o <folder outside the repo>
```

Then copy the exe to `tools/helper/FocusHelper-<v+1>.exe`, put the printed hash in `FocusHelper-<v+1>.exe.sha256`, raise `FocusHelperVersion` in `src/Focus/Focus.csproj`, and delete the old pair.

Run the publish from `src/FocusHelper`: the `global.json` there pins the .NET SDK for the helper only (Focus itself builds with any .NET 10 SDK). It is a NativeAOT exe, so it needs the Visual Studio C++ build tools, with `C:\Program Files (x86)\Microsoft Visual Studio\Installer` on `PATH` (for `vswhere`). The publish prints `FocusHelper.exe SHA-256: ...`; the same source gives the same hash, whatever the folder or commit, but only with the same toolchain: `src/FocusHelper/global.json` pins the .NET SDK and the project pins the runtime and ILCompiler, while the MSVC linker and Windows SDK come from whatever Visual Studio build tools are installed.

The app icon `src/Focus/Assets/Focus.ico` is built from the SVGs beside it. After editing one, rebuild it with `python tools/make_ico.py` (needs Pillow) and commit the `.ico`.

## License

[MIT](LICENSE)
