# Focus

**Keep every window, web page, and email for one task together — and everything else out of your way.**

Focus is a Windows desktop workspace app that groups the apps, web tabs, and Outlook emails for one project into a single **focus view**, presented as tabs inside one window. Switch views and Focus hides the other tasks' windows and pauses their web tabs; close a tab or quit Focus and every app returns to your desktop untouched.

<p>
  <img src="docs/screenshots/workspace-split-light.png" alt="Focus in light mode showing the Q3 Budget view with a spreadsheet and a document in side-by-side split panes, plus the Outlook email panel on the right" width="760">
</p>

## Why Focus?

Most work doesn't live in one app. A single project usually means a spreadsheet, a Word doc, two or three browser pages, and an email thread — times four different projects open at once. By mid-morning your taskbar is packed, Alt+Tab turns into guesswork, and switching tasks means hunting down five windows every time.

Focus keeps each task in its own tidy workspace without replacing the apps you already use:

- **One view per task instead of a wall of windows.** Group native Windows apps, web pages, and Outlook emails under a named, colour-coded view. Only the task in front of you stays on screen.
- **No lock-in and no lost windows.** Closing a window tab returns the app to your desktop without closing it. Quitting Focus returns every window, and after a crash the next launch recovers anything Focus had hidden.
- **Built for real work and personal PCs.** Everything stays local on your computer, background web tabs are suspended to save memory, and a strict **Hands off** list keeps Focus away from games and full-screen apps.

---

## A day with Focus

### 1. Group a project into one view — and split panes when you need them
Put the apps and web pages for a project into one view, then split the view side by side or top to bottom whenever you want to compare a spreadsheet against a document or keep reference notes open beside your work. Each pane keeps its own tab strip, and Focus follows light or dark mode automatically.

<p>
  <img src="docs/screenshots/workspace-light.png" alt="Focus in light mode showing the Website Redesign view with app tabs, web tabs, an address bar, and the Task bar leading with a prominent countdown timer badge alongside the running task and Done, Snooze and Note buttons" width="760">
</p>

### 2. Pull windows in with a drag
Drag any open window by its title bar and a **drop strip** appears at the edge of your screen. Drop the window onto an existing view — or onto **+ New view** — to pull it straight into Focus. Press **`Ctrl+T`** to open a new web tab right inside the current view, or use **`Ctrl+W`** to return a window tab to your desktop.

### 3. Switch tasks in a second
Jump between projects without touching the taskbar:

- Press **`Ctrl+Alt+Space`** to open the **Quick switcher** and search every view and tab across Focus. You can change this shortcut to `Ctrl+Alt+K`, or turn it off, in **Settings**.
- Press **`Alt+Q`** for the **All Views overview**: see every view's layout at a glance, jump straight into any pane, or close a view right there with its **`×`**.
- Hold **`` Alt+` ``** (or **`` Alt+Shift+` ``**) to cycle through recently used views, or press **`Ctrl+Alt+1…9`** to jump straight to a view.
- Use the optional **floating view switcher** pill at the edge of any app to switch views, pick tabs, or search with a click.

<p>
  <img src="docs/screenshots/quick-switcher-light.png" alt="Floating view switcher pill with a Task timer chip above the Quick switcher in light mode, listing active views, a parked view, and their number keys" width="540">
</p>

### 4. Keep task emails beside your work, and park finished views
Open the **Email panel** on the right side of any view to see emails for that project via local Classic Outlook. Clicking any message opens it as a **movable, resizable floating popup** tied to that view — never taking over your whole workspace — with **1-click hide and expose** from the Email panel (or right-click **Pop back in** if you ever want an email full-pane). When you are done with a project for now, **park the view** to move it out of your active list without losing its web tabs or split layout — and bring it back whenever you pick the project up again.

### 5. Stay out of the way when you game or present
Focus never touches full-screen apps or anything on your **Hands off** list (such as games and anti-cheat software). Apps on the Hands off list are treated as if they don't exist — Focus never inspects their process, watches them, or draws over them.

<p>
  <img src="docs/screenshots/settings-handsoff-light.png" alt="Focus Settings with its left-hand page list, showing the Hands off page and a list of excluded game and full-screen apps" width="660">
</p>

---

## Works with Task

Focus works standalone, and also pairs with its companion app [Task](https://github.com/raskinbobbies/task-app) (local-first inbox triage and focus timer for Windows). Turn on **Connect with Task** in **Settings → General** (off by default), and the two apps talk over a local, current-user-only connection that never leaves your PC. Then:

- **Launch a task in Focus** from Task and Focus opens or creates that task's view, with its email opened as a floating popup inside the view.
- **The Task bar** leads with a prominent countdown timer badge (paired with a floating timer chip on the switcher) alongside **Done**, **Snooze**, **Keep going** when time is up, and **Note** — all without leaving Focus.
- **Right-click any tab or email** and choose **Make this a task**.
- **Light and dark mode** stay in sync automatically, and **Suggest name** names a view using Task's local AI.

See the [Focus + Task guide](https://github.com/raskinbobbies/task-app/blob/main/docs/FOCUS-AND-TASK.md) for the full workflow and setup.

---

## Your data stays on your PC

Focus is built so you can use it with real work documents and email without sending anything to a server:

- **100% local.** Your views, layouts, and settings live in `%LOCALAPPDATA%\Focus` on your PC. There are no accounts, no cloud sync, no analytics, and no telemetry.
- **Outlook is read-only by default.** Focus reads email lists through local Classic Outlook on your machine. Outlook category tagging starts turned **off** every time Focus launches and stays off unless you explicitly turn it on in **Settings → Email & Outlook**.
- **Your apps stay yours.** Focus never modifies your files and never closes an app when you remove its tab or quit Focus.

---

## What you need

- **Windows 10 or Windows 11 (64-bit)** (Windows-only desktop app).
- **Classic Outlook for Windows** (optional — only needed if you use the Email panel; "New Outlook" does not expose the local Outlook interface).
- **Light or dark mode** (matches Windows or set manually) and a quiet **system tray** icon with optional start at sign-in.

## Availability

Focus is a personal open-source project. Pre-built, portable preview downloads (`Focus-win-x64.zip`) are available on [GitHub Releases](https://github.com/raskinbobbies/focus-app/releases): extract the zip and run `Focus.exe` — no .NET or admin rights needed. These are unsigned personal builds, so Windows SmartScreen may ask you to choose **More info → Run anyway**. Or build `Focus.exe` yourself from source (see below).

---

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
