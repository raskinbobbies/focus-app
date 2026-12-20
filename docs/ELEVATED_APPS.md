# Admin (elevated) apps in Focus

> **Status: Shipped.** `FocusHelper.exe` (`src/FocusHelper`) is built and shipped alongside `Focus.exe`, and can be installed from **Settings → Apps & windows → Admin apps**. The sections below preserve the original 2026-11-26/27 design spike and UIPI verification notes for reference.

**Short answer: possible.** Focus can't move, hide, own or crop an admin window itself; Windows blocks every write.
A small native elevated helper, installed once in Program Files, can do those writes for Focus. Once the helper has made Focus's window the owner,
Windows does the following itself, with no helper call: keeping the admin window above Focus, hiding it when Focus
minimizes, and showing it again when Focus is restored. Focus can still read the window and hear its events, so drag
detection keeps working.

## How the spike tested it

There was no way to start a high-integrity process without a UAC prompt (this account is a split-token admin running
at Medium), and the brief forbids prompting the owner. So the spike tested the same UIPI check one level down. A
throwaway harness (`scratch/ilspike`, not committed) started a **Low**-integrity probe. Lowering a token needs no
prompt (`CreateProcessAsUser` with a duplicated token labelled `S-1-16-4096`). The probe then acted on a **Medium**
test window. Windows applies UIPI (User Interface Privilege Isolation) the same way at every level: a lower level may
not write to a higher level's windows. So Low acting on Medium stands in for Focus (Medium) acting on ExitLag (High).
For comparison, the same probe also ran at Medium against the same window (the "same level" column). The spike never
touched the owner's windows, and every test window and process was closed.

**This is not exactly the real boundary.** The Low probe ran with a lowered copy of the user's own token. A real
admin process runs with the linked admin token instead. That token has its own logon session and the Administrators
group enabled. So the spike only covers the UIPI checks, which compare integrity levels. Anything that depends on
access lists (ACLs) is **untested**: Focus connecting to a pipe the helper made, the helper opening Focus's process,
`OpenProcess` on the admin app's process.

**Since verified on a real High window** (2026-11-27, "High re-run" below): the findings table, the ownership table,
and the ACL-dependent steps. **Still unverified:** `SetForegroundWindow` across the boundary (the re-run's foreground
part didn't run), the scheduled task and uiAccess. The re-run tested these, from the Medium side:

- `ShowOwnedPopups(host, FALSE/TRUE)` from Focus. If it hides and shows owned admin windows, switching views may not
  need the helper.
- `DestroyWindow` on the host window, the normal close of a popped-out view. Expected: the admin window stays alive
  and its owner resets to 0.
- `SetForegroundWindow` on the admin window.
- The ACL-dependent steps above: pipe connect, `OpenProcess` both ways, and the helper's `SYNCHRONIZE` handle on Focus.

## High re-run (build step 0)

**The harness.** `<spike-dir>\elevated\` holds a throwaway harness, kept outside the repo and every worktree
so it survives worktree removal: `src\` (C#, .NET 9, WinForms windows plus P/Invoke, no Focus code), a built
`bin\ElevSpike.exe`, `run.cmd` and `README.txt`. One exe, four roles:

| Role | Level | Stands in for |
|---|---|---|
| `host` | Medium | Focus. Owns windows H and H2, starts the helper with verb `runas` (the one UAC prompt), runs every check, writes `results.txt`. |
| `helper` | High, the real linked admin token | FocusHelper. Pipe server, the op list, `WH_MOUSE_LL` and WinEvent hooks, death-watch on a Medium process. Writes one file, the held record (step 5). |
| `adminapp` | High (child of the helper, so no second prompt) | ExitLag. Window A (normal) and P (popup style). |
| `bystander` | Medium | Another ordinary app (window B), for the foreground-lock cases. |

The owner double-clicks `run.cmd`, clicks **Yes** once, and waits about 15 s while the test windows appear and close.
Every check prints call × expected × actual with the return value and `GetLastError`, and each process's integrity
level, elevation type, logon session and Administrators group are logged to prove the boundary. Every process has a
watchdog and watches its parent, and the run ends by checking that no admin process is left. The harness acts only
on its own windows; every foreground change is between its own windows, and the foreground tests stop if the
foreground is anything else.

It checks, at the real boundary: the three pipe variants (default security, DACL without label, DACL with the Medium
label); the helper's client pid, image and key checks; Medium `OpenProcess` on the admin processes (`QUERY_LIMITED`
for `Native.IsElevated`, `SYNCHRONIZE`, `TERMINATE`, `VM_READ`) and whether Medium can **read the helper's command
line**, where the design puts the key; the whole findings table below, Medium on a High window; the helper's op list
on another High process's window (Adopt with a Medium owner, Place, Show, the title-bar probe, Crop); the owner side
(raise, minimize, restore, `ShowOwnedPopups`); `DestroyWindow` on the owner; the helper's death-watch; and the
foreground cases:

| Case | Who calls `SetForegroundWindow(A)` | Situation |
|---|---|---|
| F1 | Focus (Medium) | Focus is the foreground |
| F2 | Focus | another app (B) is the foreground and got the last input |
| F3 | helper (High) | B is the foreground, no input for 1.5 s: the unverified claim |
| F3b | helper | right after a click on B that the helper's hook saw |
| F4 | helper | right after a click on Focus that the helper's hook saw (the `Activate` gate) |
| F5 | helper | after Focus called `AllowSetForegroundWindow(helper pid)` |

It also records what `WH_MOUSE_LL` reports for a click injected by a Medium process (`LLMHF_INJECTED`,
`LLMHF_LOWER_IL_INJECTED`).

A Medium-only self-test (`bin\ElevSpike.exe selftest`, helper not elevated, no prompt) ran here: every section
completes in about 12 s and no process is left. Its results are same-level results and say nothing about the
boundary. One thing it showed that matters for F2: the process that calls `SendInput` gets the foreground right, so in
F2 the bystander injects its own click.

### High re-run results (owner run, 2026-11-27)

The owner ran `run.cmd` once and clicked Yes: 59 MATCH, 6 MISMATCH, 4 INFO, 6.8 s after the prompt, and no admin
process was left. The boundary was real:

- The host ran at Medium with a Limited token and Administrators deny-only.
- The helper and the admin app ran at High with a Full token and Administrators enabled, in a **different logon
  session** from the host. So this was the linked admin token, not a lowered copy.

The exe and dll hashes at the top of `results.txt` match the ones listed in the harness's `README.txt`, which are the
hashes of the build that was security-reviewed.

**Confirmed as predicted:**

- **Medium → High window:** every read works and every write is blocked with error 5. The window really doesn't
  change, and `PostMessage` delivers nothing. This is exactly the Low → Medium result (findings table below).
- **`Native.IsElevated`'s calls work across the boundary:** `OpenProcess(QUERY_LIMITED_INFORMATION)` plus reading
  the token, which reports High, Full. `OpenProcess(VM_READ|QUERY_INFORMATION)` is refused (error 5).
- **The design's pipe works.** DACL user + SYSTEM with a Medium label: Focus connects. In the helper,
  `GetNamedPipeClientProcessId` returns the host's pid, and the client's image path can be read.
- **The helper can do the whole op list on another High process's window,** with a Medium window as the owner:
  - Adopt (`GWLP_HWNDPARENT`, read back from both sides)
  - Place, including `SWP_ASYNCWINDOWPOS`
  - Show (hide and show)
  - the title-bar probe (`WM_NCHITTEST` finds `HTCAPTION`)
  - Crop and Uncrop (Medium can read the region)
  - `PostMessage`

  WinEvents arrive in both directions: Focus hears the admin window's events, and the helper hears Focus's.
- **Owner side:** raising the Medium owner keeps both owned admin windows (normal and popup) above it. Minimizing it
  hides them, and restoring it shows them again.
- **`DestroyWindow` on the owner** (a popped-out view closing): the admin window stays alive and visible, and its
  owner resets to 0.
- **Death-watch:** the helper got a `SYNCHRONIZE` handle on Focus (the host) and saw it alive; the host wasn't closed
  during the run. On the bystander, a Medium process that was closed during the run, the same kind of handle was
  signalled at once.
- **`WH_MOUSE_LL` in the helper** sees a click that a Medium process injected with `LLMHF_INJECTED` **and**
  `LLMHF_LOWER_IL_INJECTED` set. So the helper can tell clicks injected by Focus, or by anything else at Medium,
  from real ones.

**Different from what the doc said:**

| Claim | Result | Effect |
|---|---|---|
| "A Medium process can't read a High process's command line" | **False.** `NtQueryInformationProcess(ProcessCommandLineInformation)` with the `QUERY_LIMITED` handle read the helper's command line, **key included**. | The command-line key proves nothing: any program running as the user can read it. The client check is pid + the exact start time Focus passes + the creating-parent check, with the image path as a sanity check only; the key is dropped (step 1). |
| "A pipe made by a High process defaults to High" (so the Medium label is needed) | **False.** A pipe with the user + SYSTEM DACL and **no** label opened from Medium. What blocks Focus on a default pipe is its DACL: SYSTEM and Administrators get full access, Everyone only read. | The design's pipe is unchanged: explicit DACL plus explicit Medium label. Only the reason changes: the DACL is what matters. |
| Medium can't terminate an admin process (not claimed, predicted) | **False.** Medium got a `PROCESS_TERMINATE` handle (`OpenProcess`) on both the helper and the admin app. `TerminateProcess` wasn't called, but with that handle it is expected to work. `SYNCHRONIZE` works too. | Any program running as the user can very likely kill the helper. That is a denial of service, not an escalation, and it is the existing "helper crashes" path, so step 5 must treat it as an ordinary event, not a rare one. Focus can also watch the helper process directly. |

**New (no prediction):** in the run, `ShowOwnedPopups(host, FALSE)` from the **Medium** owner hid both owned admin
windows (normal and popup style), and `ShowOwnedPopups(host, TRUE)` brought them back. UIPI doesn't block it: the owner
side does it inside Windows. The rest is documented behaviour, not tested: it acts on **every** window the host owns,
and `TRUE` shows only windows that `FALSE` hid. So it fits hiding and showing a whole host window (a popped-out view going away and coming back). Switching between
tabs inside one host still needs the helper's `Show` for each window. Attach, layout, crop and give-back still need
the helper.

**Not run: the foreground cases (F1–F5).** The first synthetic click on Focus's test window didn't make it the
foreground. The window in front stayed one the harness didn't make, so the harness stopped the foreground tests by
design and touched nothing else. The helper's hook did see that click (see above). The cause is unknown: one
candidate is that the owner had another window in front, possibly an elevated one, which UIPI would shield from the
click's activation. So **`SetForegroundWindow` across the boundary is still unverified**, both from Medium and from
the helper. Re-running it isn't worth another prompt: `Activate` stays dropped (below), and step 3 logs Focus's own
`SetForegroundWindow` result on admin tabs, which answers F1 in real use.

The foreground lock timeout on this PC is set to the maximum (2147483647 ms), so the "lock has expired" rule never
lets a background process take the foreground here.

## Findings: lower level acting on a higher-level window

Columns: same level and Low → Medium from the 2026-11-26 spike; **Medium → High** from the 2026-11-27 High re-run.

| Call | Same level | Lower → higher | Medium → High | Notes |
|---|---|---|---|---|
| `GetWindowRect`, `GetWindowPlacement`, `IsWindowVisible`, `IsHungAppWindow`, `GetWindowThreadProcessId` | works | **works** | **works** (`GetWindowPlacement` not re-run) | Reads are not blocked. |
| `GetWindowLongPtr` (owner, style) | works | **works** | **works** | |
| `DwmGetWindowAttribute(EXTENDED_FRAME_BOUNDS)` | works | **works** | **works** | |
| `GetWindowRgnBox` | works | **works** | **works** | |
| `OpenProcess(QUERY_LIMITED_INFORMATION)` and reading the token's level | works | **works** | **works** | So `Native.IsElevated` works. |
| Out-of-context WinEvent hook (`SetWinEventHook`, flags 0) | events arrive | **events arrive** | **events arrive** | Location and show/hide events from the higher window arrived. Drag detection (`MOVESIZESTART/END`) and Decision 7's `OBJECT_CREATE` keep working. |
| `SetWindowLongPtr(GWLP_HWNDPARENT)` (set the owner) | works | **blocked**, error 5 | **blocked**, error 5 | |
| `SetWindowPos`: move or resize | works | **blocked**, error 5 | **blocked**, error 5 | |
| `SetWindowPos`: z-order (`HWND_TOP`, after a window) | works | **blocked**, error 5 | **blocked**, error 5 | |
| `SetWindowPos(SWP_HIDEWINDOW)` | works | **blocked**, error 5 | **blocked**, error 5 | |
| `ShowWindow`, `ShowWindowAsync` (hide, show) | works | **blocked**, error 5 | **blocked**, error 5 | |
| `SetWindowPlacement` (Focus's give-back) | works | **blocked**, error 5 | **blocked**, error 5 | |
| `SetWindowRgn` (title-bar crop) | works | **blocked**, error 5 | **blocked**, error 5 | |
| `SendMessageTimeout(WM_NCHITTEST)` (title-bar finder) | works | **blocked**, error 5 | **blocked**, error 5 | So Decision 12's rule that elevated apps keep their title bar stays, unless the helper finds the title bar. |
| `PostMessage` | works | **blocked**, error 5 | **blocked**, error 5 | The target received nothing. |
| `SetForegroundWindow` | not run | not run | not run | The re-run's foreground part stopped itself (see the results above). Microsoft's UIPI list doesn't include it, and the normal foreground-lock rules apply. **Unverified.** `Activate` stays dropped. |
| `ShowOwnedPopups(owner, FALSE/TRUE)` on the lower level's own window | | | **hides / shows** the owned High windows | Every owned window at once; see the results above. |
| `RegisterHotKey` hotkeys while the High window has the keyboard | | | not run | Hotkeys are matched before UIPI applies, so `WM_HOTKEY` should still arrive; Focus logs every Alt+` press to show it. |
| `GetAsyncKeyState`, `WH_KEYBOARD_LL` while the High window has the keyboard | | | not run | Documented: a lower level reads every key as up and its hook sees none of them (anti-keylogging). So Alt+` over an admin tab (owner bug, build 27l) can't tell a held Alt from a tap: it opens the switcher, which takes the foreground (the hotkey grants it) and reads Alt from there. Never getting the foreground: it switches as a tap after 1 s. |
| `OpenProcess(PROCESS_TERMINATE)` on the admin process | | | **handle granted** | `TerminateProcess` not called; any program running as the user can very likely kill the helper. |
| Reading the admin process's command line | | | **works** | No secret may go on the helper's command line. |

### Ownership set from the higher side (question 2)

The higher-level process set its own window's owner to the lower-level window: `SetWindowLongPtr(GWLP_HWNDPARENT)`
succeeded and read back correctly. **Windows allows a higher-level window to be owned by a lower-level one.** After
that, with every action taken by the lower (owner) side on its own window:

| Owner side did | Owned higher-level window |
|---|---|
| Raised the owner (`SetWindowPos HWND_TOP`) | stayed above the owner ✔ |
| Minimized the owner | hidden ✔ |
| Restored the owner | shown again, still above the owner ✔ |
| Hid the owner (`SW_HIDE`) | stayed visible. Owned windows only follow minimize; same-level windows behave the same way. |
| Tried to move or hide the owned window itself | **still blocked**, error 5. Owning a window gives no write rights. |
| Owner's process killed, with the owned window hidden | owner reset to 0; the window stayed **hidden** and alive. This is the crash case `RestoreOrphans` handles. A Medium Focus couldn't show such a window again. |

So the helper is needed for the whole time a window is attached, not only at attach: Focus moves windows on every
layout, hides them when a view stops showing, and gives them back. Following Focus's z-order and minimize is free.

## Routes

### Recommended: an on-demand elevated helper, one UAC prompt per session (route b)

**Processes: a separate, small, native helper exe installed in Program Files.** The helper must not be `Focus.exe`,
and it must not run from the build folder. Otherwise any program running as the user can take over the elevated
process the next time the user clicks a familiar UAC **Yes**:

- The single-file publish (`IncludeNativeLibrariesForSelfExtract=true`) unpacks native DLLs (WPF's natives,
  `WebView2Loader`, `vcruntime`) into `%TEMP%\.net\Focus\<hash>`. That folder is user-writable and reused if present.
- `DOTNET_STARTUP_HOOKS` and `DOTNET_BUNDLE_EXTRACT_BASE_DIR` can be set by the user (`HKCU\Environment`), and an
  elevated .NET process honours them.
- `<build-dir>\...` is user-writable, and Windows searches the app's folder first for DLLs, so a planted
  `version.dll` there would load into the admin process.

So the helper is `FocusHelper.exe`, built with **NativeAOT** (or plain C/C++):

- No runtime to unpack, no startup hooks, no WPF and no WebView2.
- Its first call is `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)`. That only covers DLLs it loads later.
  Static imports are loaded before any of its code runs, from the exe's own folder first. NativeAOT usually pulls in
  more than the four Win32 DLLs (`bcrypt`, `ole32` and others). Step 1 lists the real imports (`dumpbin /imports`)
  and keeps them to System32 DLLs. Even so, the exe is safe to run elevated **only from an admin-only folder**: never
  elevated from the build folder, not even for install. It still imports some that aren't KnownDLLs (`bcrypt.dll`,
  the CRT's `api-ms-win-crt-*`), so (FocusHelper-8 on) Focus counts the install folder as Unsafe, and starts nothing
  from it, if it holds anything but `FocusHelper.exe`, the `held` folder and the install chain's staging names.
- It reads nothing from the user's environment or the registry.
- **The held record (step 5)** is its one file: `C:\Program Files\Focus\held\held-<SID>-<session>.txt` (Focus's
  user SID and the session id, FocusHelper-7 on: one per signed-in user and session, so two users' helpers never
  overwrite each other's; a helper with no record yet takes the entries of its own session's processes from FocusHelper-6's
  shared `held.txt`, with the same checks, rewrites it with the other sessions' entries, and deletes it once none are left), every window a helper holds as `HWND pid process-start`, so the next helper can tell a window an earlier one held from one its app hid on
  purpose (`ShowOrphan`). It is written when `Adopt` or `Reclaim` commits and when a window is given back or gone, on
  a thread of its own (no op or hook waits on the disk), as a fresh temp file (owned by Administrators) renamed over
  the old one. An exit writes it once more without the windows given back, but keeps any still held, any whose
  give-back is still running (a hung app) and any an earlier helper left that wasn't shown, so ignoring the offer
  once never loses an orphan. A killed helper or a Focus crash leaves it as it was. A record that exists but
  can't be opened or read (an earlier helper still renaming it in, a scanner) is tried again for about a second;
  after that nothing is written until the writer has read it (before its first write, retried like a write), and
  its entries then join the record, so no write drops entries it never saw. One helper per record at a time
  (FocusHelper-8): each holds `held-<SID>-<session>.lock` open, shared with nobody, for its whole life, and its temp
  file carries its pid. A helper started while an earlier one is still giving back and saving (a restart doesn't
  wait for it) counts the record as unread until it gets the lock, so the earlier one's last save always lands first. No op, hook or timer
  waits on these writes: the lists are handed over under a short lock, and the disk work runs outside it. Each load drops the entries
  whose HWND, pid and process start no longer match. The `held` folder gets a protected
  Administrators + SYSTEM-only DACL at every start and must be owned by one of them and not be a link; the helper
  holds it open without delete sharing, so it can't be swapped while it runs. The file must be owned by them too,
  have one link, be at most 4 KB and parse exactly (a header, at most 64 lines), or it counts as empty. Medium can't
  write it, so it can't forge an entry. (The SetProp tag considered instead couldn't be tested here: its UIPI
  behaviour needs an elevated window.)
- It is **installed once** into `C:\Program Files\Focus\` (one UAC prompt, see "Install, update and uninstall"
  below). Program Files is admin-write only, so **after install** no program running as the user can replace it or
  plant DLLs beside it.
- After install, Focus starts it with `ShellExecute` verb `runas` the first time a session needs it. That shows **one
  UAC prompt per session**, naming `FocusHelper` (publisher unknown, because builds aren't signed).
- It runs until Focus exits.
- It runs one message-pumping thread, because the WinEvent hook needs one. Its one window is its own drop strip,
  shown only while the user drags an admin window it may adopt (step 1c, "Security rules" below).

**Install, update and uninstall.** The copy into Program Files is the weak moment. Until it is installed, the helper
sits in `<build-dir>\...`, which any program running as the user can change. With unsigned builds, **no UAC prompt
can prove which bits the user is approving.** So the install is designed to run none of the build folder's code at
High, and to catch a mismatch afterwards:

- **The copier is `C:\Windows\System32\cmd.exe /D /V:OFF /C`** with built-ins and System32 tools only, started
  directly with verb `runas` and a full path. (Until FocusHelper-5 it was `robocopy`; see "Install checked on the
  elevated side" below for why it changed.)
  - It is a Microsoft-signed System32 exe, so its DLLs come from System32. `/D` skips the user's
    `HKCU\...\Command Processor\AutoRun`; `/V:OFF` keeps delayed expansion off.
  - It is not PowerShell, which would run the user's profile.
  - It is not `FocusHelper.exe --install` running from the build folder.
  - The UAC prompt then shows **"Windows Command Processor, Microsoft Windows" (verified publisher)**, which looks
    different from the per-session "FocusHelper, publisher unknown" prompt.
- **Install checked on the elevated side (FocusHelper-5).** Focus hashes the build's copy at Medium, but the elevated
  copier resolves the path in its own view: a per-session `DefineDosDevice` remap, or code injected into Focus, can
  make the two read different bytes. So the chain copies to `FocusHelper.exe.new` inside the admin-only folder,
  hashes that copy with `certutil -hashfile ... SHA256` into a file there, and `findstr /X /I` compares it with the
  pinned hash (passed as a hex argument). Only on a match does `move /Y` put it in place; otherwise both staging files
  are deleted and the chain exits 3 ("didn't match this build ... deleted again"). `copy` takes every stream of the
  file and certutil hashes only the main one, so (FocusHelper-7 on) `dir /R` lists the staged copy's streams into a
  file there and `findstr /L /C::$DATA` looks for any other: found, the copy is deleted and the chain exits 5. Focus
  refuses a build copy with a stream before the prompt anyway; for `Zone.Identifier` (a zip extracted by Explorer) it
  says the file is blocked and to tick **Unblock** in its Properties; any other stream (antivirus or sync tags) it
  names, with the `Remove-Item -Stream` line that removes it. No pipe: cmd starts a pipe's sides
  through `%COMSPEC%`, which the user's environment sets. Focus passes the source path the held handle resolves to
  (`GetFinalPathNameByHandle`), not the build folder's name.
- **The helper binary is built and pinned on its own.** NativeAOT builds aren't byte-reproducible, so a helper
  rebuilt with every Focus build would change its hash every time. Focus would then either refuse the installed helper
  or offer an update (a Windows Command Processor prompt since FocusHelper-5; Robocopy before) on every build, training the owner to click Yes at the weak moment.
  - `FocusHelper.exe` is a versioned artifact, for example `tools/helper/FocusHelper-<version>.exe` with its
    SHA-256 next to it. It is rebuilt only when the helper's source changes.
  - Every Focus build copies that same file next to `Focus.exe`, and embeds the pinned hash.
  - **As built (step 2):** the artifact is `tools/helper/FocusHelper-<v>.exe` with `FocusHelper-<v>.exe.sha256`
    beside it, and `FocusHelperVersion` in `Focus.csproj` names it. The build hashes the file, fails if it isn't the
    hash in the `.sha256` file, and embeds it as assembly metadata (`FocusHelperSha256`). The copy sits outside the
    single-file bundle (`ExcludeFromSingleFile`). A helper source change means: publish it, replace both files under
    a new version, and delete the old ones.
  - **Nobody can review a binary diff, and there is no CI.** So `tools/helper/verify.ps1` publishes
    `src/FocusHelper` (Release) into a temp folder and checks that its SHA-256, the committed exe's and the
    `.sha256` pin all agree, with 0 warnings. It prints PASS or FAIL and exits 1 on a mismatch. **Every PR that
    touches `src/FocusHelper` or `tools/helper` runs it and pastes its output in the PR body**, and a helper source
    change raises the artifact version. The orchestrator runs it again before merging.
- **Every time Focus starts the helper,** and right after a copy, Focus (Medium, read-only) hashes the installed file
  and compares it with the pinned hash. On a mismatch, Focus never starts it and says "The admin helper doesn't match
  this build. Update it in Settings." (FocusHelper-9 on; "Remove it." before). A drop then offers **Update**, and the
  offer to show hidden admin windows offers **Update helper**: both run Install, which overwrites the old copy.
- **Uninstall** is `C:\Windows\System32\cmd.exe /D /V:OFF /C rmdir /S /Q "C:\Program Files\Focus"` (`/V:OFF`: delayed
  expansion stays off even if the user's registry turns it on). `/D` skips AutoRun,
  `rmdir` is built into cmd, and there are no other commands. Route c adds
  `C:\Windows\System32\schtasks.exe /Delete`.
- **How step 2 does each of these, where the plan above was silent (the safer option each time):**
  (Written for step 2. Since FocusHelper-5, robocopy is replaced by `copy` + `certutil` + `findstr` in one elevated
  cmd chain that checks the hash before the rename; see "Install checked on the elevated side". The rules below
  still apply to that chain.)
  - *Paths:* Program Files comes from its known folder, never `%ProgramFiles%`; System32 from `GetSystemDirectory`.
    Both, and the build folder for robocopy, must be absolute local paths of plain characters (letters, digits,
    space, `\ : ( ) . - _`), so nothing in them can read as cmd or robocopy syntax. Paths are quoted.
  - *No time-of-check gap:* the installed exe is opened read-only with only read sharing (no write, no delete, so no
    replace or rename), and its folder is held without delete sharing (no rename). Focus hashes through that handle
    and keeps both open until `ShellExecuteEx` returns, when Windows has created the process from the file. The
    build folder's copy is held the same way from its hash check until robocopy exits, and its path gets the same
    link and junction check (and the plain-path rule, so no UNC path).
  - *Alternate data streams:* a stream such as `FocusHelper.exe:x` can be written while the main stream is held, and
    robocopy `/COPY:D` copies streams (it has no option to skip them). So a build copy with any stream besides
    `::$DATA` isn't installed, and an installed exe with one counts as a mismatch (never started; Update or Remove).
  - *Admin-only, checked each start:* with the handles held, `GetFinalPathNameByHandle` must give the same path
    (no link or junction), and Focus tries each write right on the folder (add file, add folder, delete child,
    delete, change permissions, take ownership) and on the file (write, append, delete, change permissions, take
    ownership) on its own. Only "access denied" counts as no. Otherwise the helper isn't started ("Unsafe"), and
    settings offers no Remove, because an elevated `rmdir` of a folder this user can change could be steered elsewhere.
    With no `FocusHelper.exe` (FocusHelper-8 on), the folder, or Program Files if it doesn't exist yet, gets the same
    link and write checks (Unsafe, not "not installed"), and Install holds it, renames and deletes shut out, until the
    elevated chain ends.
  - *The prompt runs what Focus asked for:* `ShellExecuteEx` verb `runas` uses HKLM's `exefile` class key
    (`SEE_MASK_CLASSKEY`), not the merged HKCR, where a per-user `HKCU\Software\Classes\exefile\shell\runas` would
    decide what the prompt runs. The working folder is System32, the window hidden.
  - *Environment:* an elevated start gets the user's environment (`HKCU\Environment`). cmd's built-ins (`copy`,
    `move`, `del`, `rmdir`), certutil, findstr and the NativeAOT helper load nothing because of it: no .NET host, no `DOTNET_*`, no AutoRun (`/D`).
  - *The copy (FocusHelper-5 on):* `mkdir`, then `copy /B /Y` to `FocusHelper.exe.new` (the file takes the folder's
    permissions), certutil and findstr against the pin, `move /Y` into place (see "Install checked on the elevated
    side"). Exit 0 installed, 2 copy failed, 3 hash mismatch, 4 couldn't replace (the old helper still running),
    5 the copy had another stream (FocusHelper-7 on).
    Each failure deletes the staging files. Then the installed file must check out (admin-only and the pinned hash).
    Before FocusHelper-5: `robocopy ... /COPY:D /IS /IT /R:0 /W:0 /NP /NJH /NJS`, checked only from Medium.
  - *Declined prompts* change nothing: Install, Remove and the helper start each fail with a toast or a settings line.
  - *The pipe client* opens the pipe with read/write data and attributes only, at identification level (whatever
    serves it can't act as Focus), and goes on only if `GetNamedPipeServerProcessId` is the helper Focus just started.
    A squatter's pipe, or one another client took first, is refused, and the helper process is stopped. Then `Hello`
    must answer 2.
  - *Logs:* each helper log line becomes one `debug.log` line of at most 512 characters (control, format such as
    bidi or zero-width, and line or paragraph separator characters become spaces), and when the pipe
    closes Focus logs the helper's exit code by name (`Program.Exit`: which client check failed).
- **Updates are rare and only on purpose.** Focus offers an update only when its pinned hash differs from the
  installed file. That happens only when the helper's source, and so its version, changed, not on every Focus build.
  The helper is just the op list below.

**What this can't fix without code signing:** a program that is already on the PC when the user clicks Install,
Update or Remove can swap `FocusHelper.exe` in the build folder between the click and the copy. The hash check then
catches it, unless that program also rewrote `Focus.exe`, which it can: same user, same folder. So **every
install/update prompt is a moment where a swapped file can get admin**, and "can't be swapped" holds only after
install. The only full fix is signing the helper (later, with a certificate) and checking the signature before the
copy. Until then: approve an install or update only right after you built or copied that build yourself.

**The everyday prompt can be copied.** The helper is unsigned, so its prompt says "publisher unknown", and any
program running as the user can show the same-looking prompt for its own `%TEMP%\FocusHelper.exe` just as the user
drops an admin window. So the toast before the start, and settings, say: "Windows will ask: check that it says
C:\Program Files\Focus\FocusHelper.exe (Show more details)." Focus also starts the helper only after the user clicks
**Start** in that toast. That is a hint, not a fix: the real fixes are signing the helper (the prompt then names a
verified publisher) or route c (no per-session prompt at all).

**When Focus needs it.** When the user drops a window whose process `Native.IsElevated` reports, and Focus isn't
elevated itself. Also at start, if `attached-windows.json` holds an elevated window that is still hidden (see crash
paths below).

**IPC.** A named pipe with a random name that Focus chooses (128 bits). The helper is the server:

- `FILE_FLAG_FIRST_PIPE_INSTANCE`, one instance, one connection ever: a second client gets `ERROR_PIPE_BUSY` and never
  reaches the helper. A client that fails the checks below makes the helper release everything and exit.
- DACL: Focus's user's SID only (plus SYSTEM), and an explicit mandatory label **Medium**. Since FocusHelper-7 the
  SID comes from Focus's own token (the helper opens Focus with `PROCESS_QUERY_LIMITED_INFORMATION` anyway), so an
  over-the-shoulder elevation with another admin's credentials still lets Focus's user in, and only that user; the
  helper's own user only if Focus's token can't be read. The High re-run showed
  the DACL is what matters: a pipe with the default DACL refuses Focus, while one with this DACL and no label lets it
  in. The label stays explicit anyway.
- Focus passes its own pid and its own **process start time** on the helper's command line. Both are public (any
  Medium process can read that command line), but a process can't fake its start time.
- Before any op, the client must pass all of these, or the helper releases everything and exits:
  - Its pid (`GetNamedPipeClientProcessId`) is the pid on the command line.
  - Its start time (`GetProcessTimes`) equals the start time on the command line **exactly**. This catches Focus
    dying while the UAC prompt is open and another process getting its pid before the helper starts.
  - It is the helper's creating process: the parent pid Windows records for the helper
    (`ProcessBasicInformation`) is that pid, and the parent's start time matches too. With `runas`, Windows records
    the process that asked for the prompt as the parent. **Unverified;** step 1 checks it, and if it doesn't hold,
    this check is dropped and the pid + start time pair stays. Until that is settled, a helper that exits 22
    (`NotParent`) after an approved prompt stops the starts for the rest of the session: the next drops say "Admin
    helper couldn't start (parent check), see debug.log" instead of showing a prompt that can't work.
  - Its image file name is `Focus.exe`. The full path is captured once, from that parent process when the helper
    starts, and logged. Focus runs from a user-writable folder (`<build-dir>\...`, see "Processes"), so a
    program running as the user could have replaced that exe. This is a sanity check, nothing more.

  **No key.** The High re-run showed that any Medium process can read the helper's command line, so a key passed
  there is public.
- **What it costs to drop the key.** Route b's client check is now about as strong as route c's ("Don't ask again"
  below). Both rest on pid, start time and file name. Route b only adds that the client is the process that asked for
  this helper's prompt. The pipe name is on the command line too, so it is public. Any program running as the user
  can connect first, and the helper then exits on the failed check. That is a denial of service, not an escalation.
- **What these checks are for:** they stop *other* programs running as the user from using the helper. **Code
  injected into Focus defeats all of them,** and any program running as the user can inject into Focus, because it
  has the same user and level. The op list and the rules below are the real boundary.
- Messages are small fixed binary records: op, HWND, arguments. They are fire-and-forget for layout calls and
  request/reply for the rest. Only `StripSetup` carries more: colours, up to 16 labels of at most 32 characters and
  (FocusHelper-6 on) the Hands off list, up to 64 exe names of at most 63 characters. A pipe round trip is well under a millisecond, so live resizing is fine.

**What the helper does: a fixed list, nothing else.**

| Op | Win32 |
|---|---|
| `StripSetup(edge, monitor, colours, targets)` | what the helper's own drop strip shows: the edge Focus's settings name, the monitor (a point on it, or the cursor's at drag start), theme colours (opaque: Focus lays the translucent ones on the surface colour, as GDI has no alpha), and per target a colour and a label. Labels are display text only: plain text (no control, format or private-use characters, no unpaired surrogates), drawn with `DT_NOPREFIX`. No targets: no strip, so no drop counts. Then the Hands off list (Decision 18, FocusHelper-6): exe file names or `*` patterns, plain text with no `\`, `/` or `:`; it replaces the helper's list before the strip it comes with can follow a drag (a setup with no targets leaves it as it was). For a listed app the helper follows no drag (no strip, no `Dropped`), refuses `Adopt`, and refuses every op on a window it holds except `Release`/`ReleaseHidden`; the check reads the exe name from a Toolhelp32 snapshot and opens no process. `Reclaim` and `ShowOrphan` (crash give-backs) still work for a listed app, as in Focus; Focus gives a listed app's reclaimed window straight back (FocusHelper-7 on: an app listed while no helper ran). Until a setup with targets has brought a list (even an empty one), the helper refuses every op on a held window but `Release`/`ReleaseHidden` (FocusHelper-7). FocusHelper-8: until then it opens no app's process at all. Its drag hook isn't in yet, `Adopt`, `Reclaim` and `ShowOrphan` are refused, and the held record is pruned by HWND and pid only (no start time); Focus sends the list before any `Reclaim`. After the list, the one process open a listed app gets is the start-time read (`PROCESS_QUERY_LIMITED_INFORMATION`) when `Reclaim` or `ShowOrphan` takes its window; FocusHelper-9 on, the give-backs that follow (`Release`, `ReleaseHidden`, `ReleaseAll`, Stop) trust that read and check HWND and pid only, which open nothing (the same for a window adopted before its app was listed: its start time from `Adopt` stands); `Reclaim` and `ShowOrphan` skip the console and integrity checks for it. If any of Focus's entries can't be sent (more than 64, over 63 characters, a path, not plain text), Focus sends `*` alone, which matches every app, and tells the user which entry to fix. The list only ever makes the helper do less. |
| `Adopt(hwnd, host)` | record pid, start time, owner and placement (as `AttachedWindow.Capture` does); set the owner to Focus's host |
| `Rehost(hwnd, host)` | change the owner (Move to view, pop out and back in) |
| `Place(hwnd, x, y, w, h, flags)` | `SetWindowPos`, with only `NOZORDER`, `NOACTIVATE`, `NOSIZE`, `NOMOVE`, `SHOWWINDOW`, `HIDEWINDOW` and `ASYNCWINDOWPOS` allowed |
| `Show(hwnd, cmd)` | `ShowWindowAsync`, with only `SW_HIDE`, `SW_SHOWNA`, `SW_SHOWNOACTIVATE`, `SW_RESTORE` allowed |
| `Activate(hwnd)` | **Dropped.** The High re-run couldn't settle whether an elevated `SetForegroundWindow` gets past the foreground lock (**still unverified**). If it does, a hijacked Focus could switch to an adopted admin window while the user types, and the keystrokes would land there. Focus calls `SetForegroundWindow` itself when an admin tab is clicked and logs the result. Step 3 has an owner test for it. If it fails there, the owner decides whether to add `Activate` to the helper, allowed only within ~300 ms of a mouse click the helper itself saw:<br>- seen through its own `WH_MOUSE_LL` hook, on its pumping thread (polling `GetAsyncKeyState` misses clicks)<br>- on a Focus tab rectangle the helper read itself<br>- **with `LLMHF_INJECTED` clear.** The re-run showed that a click injected from Medium arrives flagged `LLMHF_LOWER_IL_INJECTED`, so a hijacked Focus can't fake one. |
| `Crop(hwnd, top)`, `Uncrop(hwnd)` | `SetWindowRgn` cutting off only the top `top` pixels. The helper measures the title-bar height itself (`TitleBarBottom`) and refuses any other value. Arbitrary rectangles are not allowed: cropping to one button and placing it under a Medium overlay would make clickjacking easy. |
| `TitleBarBottom(hwnd)` | the `WM_NCHITTEST` probe from `TitleBars.cs`, run in the helper; it returns a number, never a raw message |
| `Release(hwnd)`, `ReleaseHidden(hwnd)` | Focus's give-back: crop off, original owner (if it still exists and belongs to the same app), saved placement |
| `ReleaseAll()` | the same for every adopted window |
| `Reclaim(hwnd, normal rect, show)` | step 5, for **Restart helper**: re-adopt, without a drag, a window whose owner *now* is a top-level window of the Focus process this helper serves (the helper reads the owner itself, `HostOk`). A restarted helper holds nothing, and a window the killed one adopted stays owned by Focus, which can't give it back (UIPI). The give-back placement is Focus's record from the first adoption: rect within ±32767, size 1..32767, show normal/minimized/maximized. The original owner isn't known any more, so it goes back unowned, as it was when dropped (`Adopt` takes only unowned windows). `CanCrop` false: nobody can tell whose a region on it is. The same filter as a drop otherwise, bar visibility, title and owner. |
| `ShowOrphan(hwnd)` | step 5, for the next start's offer: `ShowWindowAsync(SW_SHOWNA)` on a **hidden, unowned** window that an earlier helper held (an entry in the held record with the same HWND, pid and process start, removed once shown) and that passes the drop filter bar visibility (so not a console, shell, dialog, Focus, tool window or System-level window). Only in **orphan mode** (the start argument `orphans`, which Focus passes only from its "Start helper" offer for hidden windows), in the first 60 s after the helper started, at most 32 per helper. Focus died with the window hidden: Windows hides owned windows while their owner is minimized, and when the owner's process dies it sets the owner to 0 and leaves the window hidden. No owner, placement or region change. |

**Security rules the helper enforces.**

- It acts only on adopted windows, and a window is adopted only if the helper saw the user drop it on **the helper's
  own strip** (step 1c):
  - **A real move.** Any process can raise `MOVESIZESTART`/`MOVESIZEEND` for any window with `NotifyWinEvent`, and
    Windows then reports the *window's own* thread as the event's thread (the 1c smoke test showed it), so the event
    proves nothing. A start counts only if a mouse button is physically down and the window's thread is in its
    move/size loop for that window (`GetGUIThreadInfo`: `GUI_INMOVESIZE`, `hwndMoveSize`). The loop is a move, not a
    resize, once the window's position changes while its size doesn't (a resize changes the size whenever the
    position changes). A size change after that cancels the drag. An end during the loop is forged: it neither
    counts nor ends the drag.
  - **The helper's strip.** It shows once the move is seen: a High-integrity, topmost, no-activate, disabled,
    click-through window drawn with GDI at the edge Focus names, with the targets Focus describes (`StripSetup`).
    Medium programs can't move, hide, resize or repaint a High window (UIPI). It hides at the end of the drag, on
    Esc, when the window goes, when Focus sends a changed setup (the same one again changes nothing), and after
    60 s. Another START for the window already followed, while its loop runs, is ignored, so a flood of forged ones
    can't restart the drag. It re-asserts topmost while shown,
    because a Medium program can still show its own topmost window over it.
  - **Followed, never waited on.** A 30 ms timer follows the drag. Every hook event also runs a tick when one is
    due, because `WM_TIMER` comes last in the queue and a flood of forged events would starve it. Nothing sleeps
    on the pump thread.
  - **The drop.** The helper reads `GetCursorPos` itself at the first end or tick that finds the loop over, with an
    end in the last 100 ms. The drop counts only if all of these hold:
    - The point is inside one of the target rectangles the helper laid out itself.
    - That target was hot on the last tick of the loop, where hot means the cursor was on it and the window kept its
      size and its grab offset (cursor minus the window's top-left), within 6 px, since the tick before.
    - The window kept its size and that last tick's offset, within 6 px, at the end.

    A tick makes the target under the cursor hot only if the window kept its size and the offset is within 6 px
    (each axis, DPI-scaled) of the last tick's **and** within 64 px of an anchor: the offset on the last tick the
    window itself moved, re-taken on every such tick (FocusHelper-4). The offset read at the start isn't used: the
    start event reaches the helper late, so an app that redraws slowly while it is moved (ExitLag, a Qt Quick app)
    can lag the cursor at that moment, and a window that stops at the screen edge has a new offset once the cursor
    rests. Either would keep every target dark with the start's offset, the likely reason ExitLag never dropped in
    build 27k. A lagging window that catches up re-anchors on its catch-up tick, so it turns hot on the next one.
    The anchor is there because the last-tick check alone never breaks for a cursor that creeps under 6 px a tick
    while the window stays put; a run of steady ticks wouldn't break it either. The helper writes each drag to Focus's debug.log: the strip
    shown (with both offsets), the target the cursor is on and whether it is hot, and the drop or why there wasn't one.

    The helper sends Focus `Dropped(hwnd, target)`; `Adopt` must follow within 5 s. No Focus window is part of the
    check: Focus no longer registers strip HWNDs. So the old gap is **closed**: a near-invisible per-pixel-layered
    Focus strip under the cursor, whose alpha `GetLayeredWindowAttributes` can't read, made any admin drag anywhere
    count.

  **What this guarantees, and what it doesn't.** A drop counts only for an admin window the user really moved,
  with the window resting on one of the helper's targets as the move ended. `SetCursorPos` from a Medium program is
  probably not blocked by UIPI, so a hijacked Focus can still move the cursor:
  - **After the user lets go**, a cursor moved more than 6 px since the last tick breaks the offset check, so it
    doesn't count. **During the drag without the window following**, a jump of more than 6 px breaks the check for
    that tick (30 ms), and any move, jump or slow creep, breaks it for as long as the cursor is more than 64 px (each
    axis) from where it was when the window last moved. Within 64 px, a cursor that rests on a target while the user
    still holds the button makes it hot, and it counts once they let go there. So a moved cursor can make a drop
    count only on a target within 64 px of the window's grab point, not anywhere on the strip.
  - **During the drag, while the button is still down**, the move loop moves the window with the cursor. So a
    hijacked Focus could pull a window the user is dragging onto a target, and it would count if the user let go
    there. The user would see their window jump onto the strip.

  The labels come from Focus, so a hijacked Focus can label the targets as it likes. Because the strip shows only
  during an admin drag and takes no clicks, a fake "prompt" drawn from same-coloured targets gains a hijacked Focus
  nothing: it could draw the same thing itself.
- **Every op re-checks the window.** Before any op on an adopted HWND, the helper checks that the window still has the
  pid and process start time recorded at `Adopt`. On a mismatch it drops the record and refuses the op. The one
  exception (FocusHelper-9): for a Hands off app only the give-backs run, and they check HWND and pid alone, trusting
  the start time read when the window was taken (`Reclaim` or `Adopt`), so its process isn't opened again. Its own hook
  also drops the record on `EVENT_OBJECT_DESTROY` for that HWND. So when an adopted window closes and Windows reuses
  its HWND number for a new admin window, that new window can't be placed or cropped.
- **New windows (Decision 7)** never join without a drag. The helper as built (step 1) adopts only a window it saw
  dropped on its own strip, with no exception for a held app's new windows, and step 4 kept it that way. So a new
  main window of an admin app held through the helper gets a toast on its view instead, "drag it by its title bar
  onto *view* on the strip to add it", and the drop adopts it as any other. Focus offers it only if it passes the
  main-window filter Focus uses for medium apps (`ViewManager.NewWindows.cs`: unowned, app window, no
  `NOACTIVATE`/`TOPMOST`, at least 120×80), is not a dialog (`#32770`) and has a minimize box. The
  "+ Window" picker can't prove the user's intent either, so it lists admin windows greyed out: "drag it by its
  title bar onto the strip to add it".
- It only accepts visible, unowned, top-level app windows (`IsAppWindow`). It never touches a window of its own,
  Focus's, the shell's (`ShellClasses`), or System-level windows such as UAC's secure desktop. That desktop is out of
  reach in any case.
- The owner it sets must be a window of the Focus process it serves.
- It never passes raw messages, input, styles or arbitrary regions through, never starts processes, and never reads
  or writes any file. It has no log of its own. It sends log lines to Focus over the pipe, and Focus writes them to its
  own Medium log. An elevated write to a user path could be redirected through a junction or link onto a system file.
- It refuses elevated console windows (`ConsoleWindowClass`, `CASCADIA_HOSTING_WINDOW_CLASS` for Windows Terminal,
  and the `conhost`/`OpenConsole` hosts). An admin shell is the one window where wrong focus turns into wrong
  keystrokes, so admin shells stay out of Focus.
- **What is still exposed:** any program running as the user can get code into Focus. While the helper runs, that
  code could ask it to move, hide, show, re-own or crop (top only) the *adopted* admin windows. With `Activate`
  dropped and only top-strip crops allowed, it can't easily trick the user into clicking or typing into one. It still
  can **place** an adopted window under a see-through Medium overlay. That is a weaker form of clickjacking that UIPI
  never prevented (any program can already put an overlay over an admin window the user moved there). It can't touch
  other admin windows, send them input or messages, or run code elevated.
  - **`Reclaim` (step 5)** adds no window to that set: it takes only a window a Focus window owns *now*. Only an
    elevated process can set that owner on an admin window (Medium's `SetWindowLongPtr` is refused, findings
    above), so it is a window an earlier helper adopted from a real drop and never gave back, or one whose own app
    made a Focus window its owner. The placement it records is no more than `Place` already allows on a held window.
    It refuses a window whose give-back still runs (a hung app; FocusHelper-7): `Reclaim` then `Release` again
    would start one more give-back thread each time.
  - **`ShowOrphan` (step 5)** is the one op on a window that isn't adopted. It shows only a window in the held
    record (an earlier helper held it from a real drop, and Medium can't write the record), and only in orphan mode,
    which Focus asks for only from its offer to show windows the last session left hidden. So a hidden admin window
    no helper ever held (a password manager closed to the tray, a hidden `GDI+ Window`) is never shown, and a helper
    started for a drop shows nothing. **What is left:** during an orphan-mode start the user approved, a hijacked
    Focus (or malware that starts the helper from its own `Focus.exe`, since the client check reads only the file
    name) can show the recorded orphans, without activating or moving them, and read their place with
    `GetWindowRect`. It can then screen-capture them or line an overlay up over them. They are windows the user put
    in Focus, and they would have been shown anyway once the offer was accepted. The minute and the count bound it.
  This is the security trade-off the owner accepts with the prompt.

**Lifetime and crash paths.**

- *Focus quits normally:* `ReleaseAll` over the pipe before the host windows close, then the helper exits.
- *Logoff or shutdown:* Focus sends `ReleaseAll` while handling `WM_QUERYENDSESSION`, before it agrees to end, the
  same point where medium windows are released.
- *Focus's own crash handlers* (`WindowGuard.EmergencyReleaseAll`, `ReleaseRemaining`) must route elevated records to
  the helper. Done directly, those calls would fail with error 5. If the pipe is gone, they skip the record, and the
  helper's own watch below covers it.
- *Focus crashes or is killed:* the helper holds a `SYNCHRONIZE` handle to Focus and watches the pipe. When either
  ends, it runs `ReleaseAll` itself. So admin windows come back **straight away**, which is faster than the
  medium-window path (`RestoreOrphans` on the next start).
- *Focus hangs but doesn't die:* the helper checks `IsHungAppWindow` on Focus's host windows every few seconds. If
  Focus stays hung for 10 s, the helper releases the admin windows, so a hung Focus doesn't keep them hidden. Focus
  re-adopts them when it recovers only if the user drags them in again.
- *The helper crashes or is killed:* any program running as the user can kill it (`PROCESS_TERMINATE` from Medium
  works, High re-run), so this is not rare. Focus sees the pipe break; the kernel closes the helper's end when it
  dies, so the read loop ends at once (6 ms in the step 5 smoke test). Focus doesn't also wait on the helper's process
  handle: it would add nothing to the pipe. Adopted windows stay owned by Focus, so they still follow z-order
  and minimize, but they can't be moved or given back (they were never hidden, step 3). Their tabs show dimmed,
  with "Admin helper stopped" in the tooltip, and the toast, a click on such a tab, a grey ✕ and Close view all offer
  **Restart helper** (another prompt). The restarted helper re-adopts them with `Reclaim`. Focus then makes
  the tab's view window the owner, unless the tab was given back or has left the view, or the window fails `MoveCheck`:
  the owner is then left as it is, and the tab stays if it's still there. Next, each pop-out kept
  alive (hidden) for one is finished once it owns none. A window `Reclaim` refuses (or doesn't answer in time) keeps
  its dimmed tab, and a click on it sends `Reclaim` again.
- *Quit without a helper:* windows still owned by Focus stay where they are when their hosts close (Windows sets
  their owner to 0). One hidden only because its host is minimized would stay hidden, so that host is restored
  first, which shows it again. Each is logged; there is no toast, as Focus is gone.
- *The helper crashed, then Focus was killed:* on the next start, `RestoreOrphans` finds the record, now marked
  `ViaHelper: true`, and checks whether the window still exists and is hidden and unowned. If so, a toast offers
  **Start helper**, which starts it in orphan mode (prompt) and shows each one the held record lists with
  `ShowOrphan`. Any other start (a drop, Restart helper) shows none. Only a window that needs help
  triggers a prompt. Shown ones are only logged: nothing is lost, and Focus can't move them back itself.
  Each such window is kept in `hidden-admin-windows.json` until `ShowOrphan` says Ok or the window is shown (by its
  app or the user, checked every 5 s) or gone: a dismissed offer, a declined prompt, or any other reply (Dead,
  Refused: too late, more than 32) keeps it, and every later start offers once again. The tray's **Show hidden admin
  windows…** and Settings' ADMIN APPS button offer it on request. A helper already running (started for a drop, or
  in orphan mode past its minute) is stopped and started again in orphan mode, after a click on an offer that names
  the admin tabs this gives back (any other tab means a new offer first). Focus only watches the window while it
  runs, so between runs its app may have shown it and hidden it again on purpose: the offer says "may still be
  hidden", and a record is dropped after 7 days or 5 starts offered without an accept, or once the window is owned.
  A file that can't be read (IO, not a parse error) is never written over that run until a later save can read it.
- *The user declines the UAC prompt:* the drop is refused, with a toast: "ExitLag runs as administrator. Focus needs
  your permission to hold it." The window snaps back. Focus asks again only on the next drop of an admin window.

**What the user sees.**

- *The very first time they drag an admin window onto the strip:* Focus says "ExitLag runs as administrator. To hold
  it, Focus installs a small helper in Program Files." with **Install**. Clicking it shows a UAC prompt for
  **Windows Command Processor (Microsoft Windows)**, which copies `FocusHelper.exe` from the build folder (see "Install, update and
  uninstall").
- *The first such drag in each session:* a toast with **Start** and what to check in the prompt, then a UAC prompt for
  "FocusHelper". They click **Yes**, and "Helper started. Drop it again to add it." The next drop joins the view
  (step 3).
- *For the rest of the session:* no more prompts.

**Remove admin helper** in settings uninstalls it (one prompt). Admin windows keep their title bar at first (Decision
12); later the helper's `TitleBarBottom` and `Crop` can hide it the same way.

### Optional, after b: "Don't ask again" with a scheduled task (route c)

At install (the same one UAC prompt), also register a task that runs the installed `FocusHelper.exe` "with highest
privileges", started on demand. Focus then starts the task with no prompt.

- This is safe only because the helper is native and lives in Program Files. A task inherits the user's
  environment, so a .NET helper would run `DOTNET_STARTUP_HOOKS` with no prompt at all, even from Program Files.
  The native helper reads no environment variables and loads DLLs only from System32.
- The task can't receive per-launch arguments. So the helper has a fixed pipe name, and it can't tie the client to
  the process that started it, because the Task Scheduler starts it. It checks the client by image name only, which
  **proves nothing**: any exe can be named `Focus.exe`. Route b is barely stronger since the key was dropped (see
  "IPC"): it only adds that the client is the process that asked for the prompt. In both routes, any program running
  as the user can effectively talk to the helper. It is still limited to the op list, the re-checks, and windows the
  user dragged.
  - Any program running as the user could start the helper. It would still be limited to the op list and to windows
    the user dragged.
  - Any program running as the user could also **squat** the fixed name, creating the pipe first so the helper can't.
    The helper uses `FILE_FLAG_FIRST_PIPE_INSTANCE` and exits if the name is taken, and Focus then says "Admin helper
    couldn't start". That is a denial of service, not an escalation.
- Removing the helper also deletes the task.

Worth doing only if a prompt each session annoys the owner in practice.

### Not recommended

- **a. Run Focus as administrator.** Everything becomes elevated, for every user, to fix one app:
  - Drag-and-drop from Explorer and Outlook (Medium) into Focus is blocked by UIPI. That breaks plan item 4's OLE
    drag from Outlook's list.
  - Outlook COM breaks. `GetActiveObject` can't see a Medium Outlook's entry in the Running Object Table from a High
    process, so the email panel would need Outlook elevated too.
  - Web tabs run WebView2 as admin: a browser engine with admin rights loading the web. It also needs a separate
    WebView2 user data folder from any Medium copy, and sign-in with the Windows work account is unverified there.
  - Apps Focus launches would inherit elevation.
  - A UAC prompt on every start, and start-with-Windows needs a scheduled task anyway.
  - Medium windows still work, because a higher level may write to lower ones. The single-instance handoff already
    copes with an elevated copy holding the mutex, but it can only show "Focus is already running", not bring the
    running copy forward.
- **d. `uiAccess="true"` (in the manifest).** This is the switch Windows provides for accessibility tools to drive
  admin windows. It needs no prompt at run time. It needs a code-signing certificate that the PC trusts, and the exe
  installed in Program Files or System32 (the default policy only allows secure locations). There is no buying route:
  a self-signed certificate added to the machine's Trusted Root store (AutoHotkey's installer does this). That
  weakens the machine's trust store unless the private key is destroyed after signing, and then every update needs a
  new certificate. It also needs an installer, which Focus doesn't have (it is a portable single exe). Practical only
  if Focus later gets a signed installer. Then a uiAccess helper could replace c, with no prompt at all. **Unverified**
  (no certificate here).
- **e1. Start the admin app without admin** (`__COMPAT_LAYER=RunAsInvoker`). It works only for apps that don't really
  need admin. ExitLag does need admin for its network driver, so it is not a general answer. Owner-side tip at most.
- **e2. `ChangeWindowMessageFilterEx`.** It lets messages through UIPI, but only the target app can call it, and it
  covers messages only, not `SetWindowPos` or the owner. It doesn't help.

## Build steps (each one PR, under 600 lines)

0. **High re-run (owner action).** **Done 2026-11-27** ("High re-run" above). Outcomes:
   - Hide/show of single windows goes through the helper. `ShowOwnedPopups` from Focus can hide or show a whole host.
   - `Activate` stays dropped.
   - The key is gone from the client check.
   - The helper being killable is handled as an ordinary crash.
1. **Helper exe (~500 lines).** **Done** (`src/FocusHelper`, PR for `feat/helper-exe`). A new `src/FocusHelper` NativeAOT project: no WPF, no runtime extraction, and
   `SetDefaultDllDirectories` first. It covers the pipe server and its security rules, the op list and refusals
   (console windows, crop limits, adoption by drag with the helper's own strip and cursor reads), lifetime (watching
   Focus, hung host, `ReleaseAll`), and the publish step that puts `FocusHelper.exe` next to `Focus.exe`. Because it
   is a separate exe, `App.OnStartup`'s mutex and show-event are never touched: no entry point inside Focus has to
   come before them. From the review of the step-0 harness, which is a test tool and does none of this:
   - **Enforce the client before any op.** The harness's pipe server only *reports* the client pid and key. The
     helper checks, as soon as the client connects, its pid, its exact start time (passed by Focus), that it is the
     helper's creating process, and its file name ("IPC" above). It
     refuses every op, and exits, unless they all pass, and until then it accepts no HWND at all. **No
     command-line key:** Medium can read the helper's command line (High re-run).
   - **The binary stays NativeAOT, single exe, in Program Files, with the pinned hash.** The harness is
     framework-dependent and runs elevated from a user-writable folder. Only its exe and dll were hashed, not its
     `runtimeconfig.json`/`deps.json`, and `DOTNET_*` variables from `HKCU\Environment` apply to it. A NativeAOT exe
     has no runtime config, no deps file and no startup hooks, and Program Files plus the hash check covers the rest.
     So the helper must never become a framework-dependent .NET exe, and no file next to it may affect how it loads.
   - **Check and act at the same moment.** The harness checks which window is under the point *before* it moves
     the cursor. The helper's adoption check takes its own `GetCursorPos` at `MOVESIZEEND` against its own strip's
     target rectangles, and doesn't reuse an earlier reading.
   - **Step 1c (done):** the helper draws its own drop strip for admin drags, and Focus's strip windows no longer
     count. Move/size events count only with a real move loop (`GUI_INMOVESIZE`), and a destroy event only once the
     HWND is really gone.
   - **Building it:** publish from `src/FocusHelper` with `dotnet publish -c Release`. The NativeAOT link needs
     `vswhere` on `PATH`: add `C:\Program Files (x86)\Microsoft Visual Studio\Installer`. The smoke-test build
     (`dotnet build -c Debug -p:HelperTest=true`) adds test ops and skips the button and elevation checks. The
     project refuses to build it in Release or publish it, so it can never be the pinned exe.
2. **Install and start (~250 lines).** **Done** (PR for `feat/helper-install`; "How step 2 does each of these" above). Install with elevated `robocopy` and remove with `cmd /D`, using full System32
   paths (one prompt each). It also covers the pinned helper artifact and its hash embedded in Focus, the hash check on every start,
   starting with `runas`, and the install offer and declined-prompt toasts. The helper sends its log lines over the
   pipe.
3. **Focus client and routing (~400 lines).** A `WindowOps` seam used by `WindowTab` (owner, hide), `ViewWindow`
   (layout) and `WindowGuard` (give-back, crop, `EmergencyReleaseAll`, `ReleaseRemaining`). Elevated windows go to
   the helper and the rest stay local. It also covers:
   - `ReleaseAll` on `WM_QUERYENDSESSION`
   - sending `StripSetup` (edge, monitor, colours, view labels) when views or settings change; hiding Focus's own
     strip for a drag the helper reports with `StripShown`; mapping `Dropped(hwnd, target)` to a view
   - the "+ Window" greyed rows
   - hiding and showing a whole host with `ShowOwnedPopups` where that is simpler than one `Show` per window. Tab
     switches still use the helper's `Show`.
   - on an admin tab click, Focus's own `SetForegroundWindow` (no helper `Activate`), with its result logged.
   - **Owner test** (an owner-actions item, because only the owner may test focus changes on that PC): attach an
     admin app, click away to another app, click its tab in Focus, then check `debug.log` for the logged
     `SetForegroundWindow` result. If it failed, the owner decides whether to add a helper `Activate` that rejects
     injected input (see the op list).
4. **New windows (~150 lines).** **Done** (#99). Decision 7 for adopted processes:
   `CanJoin` no longer drops an admin window that only the helper can hold. Because the helper refuses `Adopt`
   without a drop on its strip (a security rule, not weakened), the new window is offered with a hint (a toast on
   the view and a tray balloon, since the new window often covers the view's toast) and the "+ Window" picker's
   greyed row, and one drag brings it in. The hint shows at most once per app per 10 s, on purpose: a second window
   from the same app in that time gets no hint of its own (a burst of windows would stack them), only the greyed row. This replaces build plan
   item 2i's "drop strip guard for admin windows" with "admin windows work".
5. **Crash paths (~250 lines).** **Done** (PR for `feat/helper-crash`; the `Reclaim` and `ShowOrphan` ops, "Lifetime and crash paths" above; artifact FocusHelper-2). `Elevated` in `AttachedWindow` and the json, the `RestoreOrphans` offer, the
   helper-crash tab state with **Restart helper**, and Quit without a helper. The helper being killed by another
   program is an ordinary event here (High re-run), not a rare crash. Focus may also hold a `SYNCHRONIZE` handle on
   the helper, as well as watching the pipe.
6. *(Optional, owner decision)* **Don't ask again (~200 lines).** Register and remove the scheduled task, and use the
   fixed pipe name with the squatting check.
7. *(Later)* Title-bar hiding for admin windows through `TitleBarBottom` and the top-only `Crop`.

## Owner questions

1. **Install the helper once into Program Files (one UAC prompt)?** The alternative would be to run it straight from
   the build folder. But then a UAC **Yes** would run an unsigned exe from a folder that any program on this PC can
   change, and that program would get admin rights without you noticing. Once installed, it can't be swapped. But
   **every install, update and remove prompt is itself a moment where a program already on your PC could swap the file
   and get admin.** Without code signing that can't be closed fully. So: click Install or Update only right after you
   put that build there yourself. Those prompts say **Windows Command Processor (Microsoft Windows)**; the everyday prompt
   says **FocusHelper**. Updates are rare. **A Command Processor prompt you didn't start yourself is suspect.** Malware can show the
   same verified Microsoft prompt with its own source folder, and the command line shows only under "Show more
   details". Click No.
   (Recommended: yes. Without this the route isn't safe.)
2. **A UAC prompt the first time you drag an admin window onto the strip in each Focus session: OK?** The prompt names
   FocusHelper. Saying No just refuses that window. (Recommended: yes.)
3. **The trade-off you accept with that Yes:** a program already running as you (malware, say) could, while the
   helper runs, move, hide, show or re-own the admin windows you dragged into Focus. It could also place one under a
   see-through window of its own so a click lands somewhere you didn't mean. With the safeguards above (no
   switching focus to admin windows, crops limited to the title bar, admin terminals excluded, and every op
   re-checking the window), it couldn't type into them, touch other admin windows, or run anything as admin.
   One more case: a new window from an admin app already in Focus doesn't join on its own (Decision 7). Focus
   tells you about it, and you drag it in like the first one, so no admin window, dialog or not, is held without
   your drop. OK?
4. **"Don't ask again" (route c), now or later or never?** It adds a scheduled task at install, so there is no prompt
   per session. Any program running as you could then start the helper (still limited as in 3), or block it from
   starting. (Recommended: later, only if the per-session prompt bothers you.)
5. **Admin windows only by dragging, not from "+ Window", and never admin terminals?** Dragging is the strongest check
   available that you chose the window. It isn't proof, but "+ Window" would give no check at all. (Recommended: yes.)
