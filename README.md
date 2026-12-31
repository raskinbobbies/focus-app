# Focus

Group the Windows apps, browser tabs, and Outlook emails for one project into a single tabbed window. Switch to another project and Focus hides the rest; close a tab or quit Focus and every app returns to your desktop untouched.

https://github.com/user-attachments/assets/a5feb60c-cb44-4bb9-8b58-15ea27d464a9

[Watch demo video (direct MP4)](https://raskinbobbies.github.io/ads/focus-standalone.mp4)

## Install

Requires 64-bit Windows 10 or Windows 11. Classic Outlook for Windows is optional and only needed for Outlook email tabs ("New Outlook" does not expose the local Outlook COM interface).

Install via PowerShell (no admin rights or .NET install required):

```powershell
irm https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/install-focus.ps1 | iex
```

Or download the portable `Focus-win-x64.zip` and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/raskinbobbies/focus-app/releases), verify the checksum if desired, extract it, and run `Focus.exe`. Because builds are unsigned personal releases, Windows SmartScreen may ask you to pick **More info → Run anyway**.

**After install:** drag any open window by its title bar into a view—or click any app or bookmark on the empty-view Launchpad to open it straight into the view.

## Views, Launchpad, and split panes

Drag any open window by its title bar to bring up a drop strip at the edge of the screen, then drop it onto a view or **+ New view**. Press `Ctrl+T` to open a web tab inside the same view; background web tabs suspend automatically to save memory. Press `Ctrl+W` to release a window tab back to your desktop without closing the app, and if Focus ever crashes, the next launch restores any hidden windows.

- **Empty-View Launchpad ("Mini Desktop"):** Blank views—and task views with only a floating email—show a Launchpad of your pinned/popular installed apps (Excel, Word, PowerPoint, Explorer, VS Code, Terminal, and more) alongside your default browser's Bookmarks Bar. Click any app or bookmark to open it straight into that view, or click the **Launchpad** button beside `+` in the top bar to open it at any time.
- **Split panes:** Right-click any tab to split a view side by side or top to bottom. Each pane keeps its own tab strip, and Focus follows Windows light or dark mode automatically. Right-click the view pill to **Close view** (returning its apps to your desktop) or **Close view and windows**; closing the last view leaves Focus in a compact empty window.

<p>
  <img src="docs/screenshots/workspace-light.png" alt="Focus in light mode showing the Website Redesign view with app tabs, web tabs, an inline Task timer and controls, a compact email tab on the right, and an address bar" width="760">
</p>

## Switching views

- **Inline compact view pills & hover peek:** Compact `[● Name]` view pills sit on the left of the top bar for 1-click switching, followed by a compact `▾` / `+N ▾` menu button for overflow views, **+ New view**, and **Settings…**. Hover any view pill to peek and 1-click any tab inside it, double-click the active pill to rename, middle-click to close a view, or drag a tab onto a pill to move it.
- **Back, recent tabs, and global pins:** Click **Back** beside the view pill (or use mouse Back/Forward buttons over Focus chrome) to jump straight back to your previous tab across views, and right-click **Back** for recent cross-view tabs. Right-click any tab to **Pin across all views** (up to 6 icon-only quick-jump pins beside the pill; clicking the active pin toggles right back).
- **Quick switcher & All Open Apps (`Ctrl+Alt+K` or Search button):** Browse **Views**, **All Apps**, and recent tabs with zero typing, or search by view name, tab title, or app/process name (including multi-word and space-insensitive queries; rebind to `Ctrl+Alt+Space` or turn off in **Settings**). The view dropdown and floating pill's Apps list also let you jump straight to tabs across all views.
- **All Views overview (`Alt+Q` or overview button):** Inspect layouts, click tab chips along the bottom of any view card to jump straight to a tab, type to filter by view name or tab title, or close a view with `×`.
- **Windows taskbar multi-view previews:** Hover Focus's taskbar icon to see live thumbnail previews of every docked view side by side, and click any card to switch straight to that view.
- ``Alt+` `` / ``Alt+Shift+` ``: cycle through recent views, or press `Ctrl+Alt+1…9` to jump by number.
- Scroll on the view pill in the top bar—or use the optional **floating view switcher** pill at the edge of any window—for quick switching.

<p>
  <img src="docs/screenshots/quick-switcher-light.png" alt="Floating view switcher pill with a Task timer chip above the Quick switcher listing active views, a parked view, and number shortcuts" width="540">
</p>

## Outlook emails and parked views

Project emails from local Classic Outlook appear as compact icon-only tabs on the right side of the top bar, with the full subject on hover. Click an email icon to toggle its movable, resizable floating popup tied to that view, or right-click and choose **Dock in view** to pin it full-pane.

When you pause a project, **park the view** to move it out of your active list while keeping its web tabs and split layout intact for later.

## Hands off

Focus ignores full-screen apps and anything on your **Hands off** list, including games and anti-cheat software. Excluded processes are never inspected, watched, or drawn over.

<p>
  <img src="docs/screenshots/settings-handsoff-light.png" alt="Focus Settings in light mode showing the 8-page left navigation with the Hands off page selected and excluded games listed" width="660">
</p>

## Works with Task

Focus runs on its own, and pairs with [Task](https://github.com/raskinbobbies/task-app) (local-first inbox triage and focus timer for Windows). Turn on **Connect with Task** in **Settings → General** (off by default—enabling it in either app links both) to connect them over a local, current-user-only pipe:

https://github.com/user-attachments/assets/6372b60c-0fd6-44a1-9aea-bdd71979c0af

- Launching a task from Task opens or creates its Focus view and ensures its email opens as a floating popup—even on already-linked views.
- The active countdown timer badge and a compact **Task ▾** actions dropdown (**Done**, **Snooze**, **Keep going** when time runs out, **Note**, and **Reply with files…** to attach open Office documents from the view) sit inline in the top bar.
- Right-click any tab or email and pick **Make this a task**.
- Light/dark mode stays in sync, and **Suggest name** uses Task's local AI to name a view.

Setup and workflow details: [Focus + Task guide](https://github.com/raskinbobbies/task-app/blob/main/docs/FOCUS-AND-TASK.md).

## Updates

Focus checks GitHub Releases for newer versions and shows an **Update** pill in the top bar when one is available. You can check manually or turn off automatic update checks in **Settings → Updates**.

## Local storage and privacy

Views, layouts, and settings stay in `%LOCALAPPDATA%\Focus` on your PC, with no accounts, cloud sync, or telemetry. Classic Outlook access is read-only by default: Outlook category tagging resets to **off** on every launch unless you enable it in **Settings → Email & Outlook**. Focus never edits your files.

**Network use:** Focus only contacts GitHub Releases to check for updates (which can be disabled in **Settings → Updates**). Built-in WebView2 web tabs browse the web directly like a normal browser; Focus collects zero telemetry.

## Uninstall

Close Focus, then delete `%LOCALAPPDATA%\Programs\Focus` and its Start Menu shortcut (`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Focus.lnk`). To also remove saved views and settings, delete `%LOCALAPPDATA%\Focus`.

<details>
<summary><strong>For developers: build from source and run tests</strong></summary>

### Build, test, and publish

Requires Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build src/Focus
dotnet test tests/Focus.Tests
dotnet publish src/Focus -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ../Focus-builds/<date>
```

The published `Focus.exe` runs without .NET or admin rights installed.

### Admin helper (`FocusHelper.exe`)

The build also puts the admin helper, `FocusHelper.exe`, next to `Focus.exe` (for apps that run as administrator; see [docs/ELEVATED_APPS.md](docs/ELEVATED_APPS.md)). It is the pinned file `tools/helper/FocusHelper-<v>.exe`, and the build fails unless it has the SHA-256 in the `.sha256` file beside it. Never run `FocusHelper.exe` as administrator from the build folder: Focus installs it into Program Files (Settings → Apps & windows → Admin apps) and starts it from there.

Rebuild the helper only when `src/FocusHelper` changes:

```powershell
cd src/FocusHelper
dotnet publish -c Release -o <folder outside the repo>
```

Then copy the exe to `tools/helper/FocusHelper-<v+1>.exe`, put the printed hash in `FocusHelper-<v+1>.exe.sha256`, raise `FocusHelperVersion` in `src/Focus/Focus.csproj`, and delete the old pair.

Run the publish from `src/FocusHelper`: the `global.json` there pins the .NET SDK for the helper only (Focus itself builds with any .NET 10 SDK). It is a NativeAOT exe, so it needs the Visual Studio C++ build tools, with `C:\Program Files (x86)\Microsoft Visual Studio\Installer` on `PATH` (for `vswhere`). The publish prints `FocusHelper.exe SHA-256: ...`; the same source gives the same hash, whatever the folder or commit, but only with the same toolchain: `src/FocusHelper/global.json` pins the .NET SDK and the project pins the runtime and ILCompiler, while the MSVC linker and Windows SDK come from whatever Visual Studio build tools are installed.

### App icon

The app icon `src/Focus/Assets/Focus.ico` is built from the SVGs beside it. After editing one, rebuild it with `python tools/make_ico.py` (needs Pillow) and commit the `.ico`.

</details>

## License

[MIT](LICENSE)
