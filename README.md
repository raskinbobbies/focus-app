# Focus

Group the Windows apps, browser tabs, and Outlook emails for one project into a single tabbed window. Switch to another project and Focus hides the rest; close a tab or quit Focus and every app returns to your desktop untouched.

<p>
  <a href="https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/focus-standalone.mp4">
    <img src="docs/ads/focus-standalone-poster.png" alt="Watch the Focus 30-second demo: drag open windows into a view, add a web tab, split panes side by side, and switch between views" width="760">
  </a><br>
  <a href="https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/focus-standalone.mp4">▶ Watch 30s demo (MP4)</a>
</p>

## Views and split panes

Drag any open window by its title bar to bring up a drop strip at the edge of the screen, then drop it onto a view or **+ New view**. Press `Ctrl+T` to open a web tab inside the same view; background web tabs suspend automatically to save memory. Press `Ctrl+W` to release a window tab back to your desktop without closing the app, and if Focus ever crashes, the next launch restores any hidden windows.

Right-click any tab to split a view side by side or top to bottom. Each pane keeps its own tab strip, and Focus follows Windows light or dark mode automatically.

<p>
  <img src="docs/screenshots/workspace-light.png" alt="Focus in light mode showing the Website Redesign view with app tabs, web tabs, and an address bar" width="760">
</p>

## Switching views

- `Ctrl+Alt+Space`: open the **Quick switcher** to search across every view and tab (rebind to `Ctrl+Alt+K` or turn off in **Settings**).
- `Alt+Q`: open the **All Views overview** to inspect layouts, jump into a pane, or close a view with `×`.
- ``Alt+` `` / ``Alt+Shift+` ``: cycle through recent views, or press `Ctrl+Alt+1…9` to jump by number.
- Scroll on the view pill in the top bar—or use the optional **floating view switcher** pill at the edge of any window—for quick switching.

<p>
  <img src="docs/screenshots/quick-switcher-light.png" alt="Floating view switcher pill with a Task timer chip above the Quick switcher listing active views, a parked view, and number shortcuts" width="540">
</p>

## Outlook emails and parked views

Project emails from local Classic Outlook appear right alongside your app and web tabs. Clicking an email tab opens a movable, resizable floating popup tied to that view, with one-click hide and show from the tab (or right-click **Dock in view** to pin it full-pane).

When you pause a project, **park the view** to move it out of your active list while keeping its web tabs and split layout intact for later.

## Hands off

Focus ignores full-screen apps and anything on your **Hands off** list, including games and anti-cheat software. Excluded processes are never inspected, watched, or drawn over.

<p>
  <img src="docs/screenshots/settings-handsoff-light.png" alt="Focus Settings showing the Hands off page with excluded game and full-screen apps" width="660">
</p>

## Works with Task

Focus runs on its own, and pairs with [Task](https://github.com/raskinbobbies/task-app) (local-first inbox triage and focus timer for Windows). Turn on **Connect with Task** in **Settings → General** (off by default—enabling it in either app links both) to connect them over a local, current-user-only pipe:

<p>
  <a href="https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/task-focus-combined.mp4">
    <img src="docs/ads/task-focus-combined-poster.png" alt="Watch the Task and Focus 25-second combined workflow demo" width="760">
  </a><br>
  <a href="https://raw.githubusercontent.com/raskinbobbies/raskinbobbies.github.io/main/ads/task-focus-combined.mp4">▶ Watch 25s Task + Focus workflow (MP4)</a>
</p>

- Launching a task from Task opens or creates its Focus view with its email as a floating popup.
- The active countdown timer badge and **Done**, **Snooze**, **Keep going** (when time runs out), and **Note** buttons sit inline in the top bar.
- Right-click any tab or email and pick **Make this a task**.
- Light/dark mode stays in sync, and **Suggest name** uses Task's local AI to name a view.

Setup and workflow details: [Focus + Task guide](https://github.com/raskinbobbies/task-app/blob/main/docs/FOCUS-AND-TASK.md).

## Local storage and privacy

Views, layouts, and settings stay in `%LOCALAPPDATA%\Focus` on your PC, with no accounts, cloud sync, or telemetry. Classic Outlook access is read-only by default: Outlook category tagging resets to **off** on every launch unless you enable it in **Settings → Email & Outlook**. Focus never edits your files.

## Install

Requires 64-bit Windows 10 or Windows 11. Classic Outlook for Windows is optional and only needed for Outlook email tabs ("New Outlook" does not expose the local Outlook COM interface).

Install via PowerShell (no admin rights or .NET install required):

```powershell
irm https://raskinbobbies.github.io/install-focus.ps1 | iex
```

Or download the portable `Focus-win-x64.zip` from [GitHub Releases](https://github.com/raskinbobbies/focus-app/releases), extract it, and run `Focus.exe`. Because builds are unsigned personal releases, Windows SmartScreen may ask you to pick **More info → Run anyway**.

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
