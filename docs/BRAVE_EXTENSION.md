# Move a Brave tab to a Focus view

Right-click a Brave tab → **Move to Focus view…** opens the extension's popup, which lists the views and **New
view** (Decision 21). The extension moves the tab into a Brave window of its own, and Focus takes that window.

| Part | State |
|---|---|
| Protocol (`src/Focus/Browser/BrowserProtocol.cs`) | Built. Nothing calls it yet. |
| Rules: choosing the window, and the order of a join and its clean-up (`TabMoves.cs`, `MoveJoin.cs`) | Built (#193), pure. Only the window code uses them. |
| Window code: listing the windows and joining one (`ViewManager.TabMoves.cs`) | Built (#189). Nothing can call it yet: there is no pipe or relay. |
| 1b. Relay, pipe, registration code | After that: design and security requirements in `BRAVE_EXTENSION_NEXT.md` (#190, which merges after #189). Off until the user turns it on. |
| 2. Extension, and a setup button in Settings | After 1b, same file. |

## Protocol (version 1)

Each message is a 32-bit length (little-endian on Windows) and that many bytes of UTF-8 JSON, on the relay's stdio
and on the pipe alike. Requests are at most 4 KiB and replies 64 KiB. One flat object, with no other, missing or
repeated properties. `id` is a number above 0 that the reply repeats.

| Request | Reply |
|---|---|
| `{"v":1,"id":1,"op":"views"}` | `{"v":1,"id":1,"ok":true,"views":[{"id":"<32 hex>","name":"Work","colour":"#…"}]}`: at most 50 views, names cut to 100 characters, `colour` may be missing |
| `{"v":1,"id":2,"op":"begin","view":"<view id>"}`, or `"new"` | `{"v":1,"id":2,"ok":true,"move":"<32 lowercase hex>"}`. The move must be completed within 10 s |
| `{"v":1,"id":3,"op":"complete","move":"…"}` | `{"v":1,"id":3,"ok":true}` once the window is in the view, within about 3 s |
| `{"v":1,"id":4,"op":"cancel","move":"…"}` | `{"v":1,"id":4,"ok":true}` |

A failure is `{"v":1,"id":3,"ok":false,"error":"…"}`. A malformed message gets no reply: the connection closes.
The reply to `complete` is the result, so there is no separate report message.

| Error | Meaning |
|---|---|
| `version` | Another protocol version: update the extension or Focus |
| `quitting`, `showing-all` | Focus is quitting, or Show all windows is on |
| `busy` | Another move or window launch is running, or a move failed in the last 2 s |
| `view-gone`, `view-closed` | The view was deleted, or its window isn't open |
| `browser-refused` | Not Brave, a different process by now, or one Focus can't take windows from (administrator, ignored, Hands off) |
| `unknown-move` | The id is unknown, expired, used, or from another connection |
| `cancelled` | The move was cancelled, or its connection closed, during the search |
| `not-found`, `ambiguous` | No new window, or more than one seen. Nothing was taken |
| `window-refused` | Focus can't take the window: already in a view, in front, cloaked (e.g. on another desktop), minimized, being dragged |
| `join-failed` | Adding it failed. Focus doesn't hold it, and no tab is left |
| `unknown` | Something failed while adding it, and Focus may hold it or have a tab for it |

A lost connection, or a crash or restart on either side, can also leave the result unknown. The tab is then in
Brave or in Focus. If `windows.create` fails, it may still have left an empty or hidden Brave window.

## Which window Focus takes

- `begin` lists every top-level window of the browser process that started the relay. The pipe finds that process;
  a message never names it. Its pid, name (`brave.exe`) and start time are checked at `begin`, on every look and right
  before the join. No free window is needed: all of Brave's may be in views. Profiles share the process; a Brave with
  its own user-data folder has another.
- Those checks open the process, to read its start time and integrity level. Before they do, its name must be
  `brave.exe`, read at most 250 ms ago and not on the Hands off list. A missing name is refused. **A small race
  remains:** if Brave exits and a listed game gets its pid after that name was read, Focus could still open the
  game's process (limited query rights). Joining a window opens its process again, as any join does.
- `complete` looks for `Chrome_WidgetWin_1` windows of that process that weren't listed, hidden, untitled and cloaked
  ones too. Owned windows and overlays don't count, except held windows, which always do (their view's window owns
  them). It takes one only if it's the only new one seen during the search, was ready on every look for 300 ms and
  passes `JoinRefusal`. A second one seen at any point ends the move, even if one has closed. Never the foreground
  window. There is no size or position hint: its units may be DIPs.
- **This is a best guess, not proof and not a security boundary.** Focus can't see which window holds the tab. If
  the tab's window closes before the first look and the browser opened another, that one could be taken.
- **During a move** (and for 2 s after a failed one), Decision 7, sort rules, restore and late joins leave alone any
  window that process makes. A greyed Brave tab's click or **Start** and New web tab say to try again, and `begin`
  is `busy` while New web tab or any **Start** waits for a window.
- **After it,** if restore was watching for late windows at `begin`, it scans once more. After a failed move, the
  scan is skipped if that Brave process can't be verified or its windows can't be listed. Hands off and its start
  time are checked before any of its windows are read. A failed move's possible
  windows never join by themselves until they're destroyed, but a greyed tab's click or Start can take them. Those
  are the windows its search saw, or every new one if it saw none. **One exception:** if Brave can't be verified
  or its windows can't be listed, only those the search saw are kept, so a restore scan that was already scheduled can still take a failed
  move's window that the search never saw. Focus remembers each with its process, and
  clears the list when a cancelled logoff reinstalls the hooks. Decision 7 and sort rules never take a window made
  during a move. Dragging any of them into a view always works.

## How it joins

- **Focus never comes forward,** switches views or changes the shown tab, even if the view is on screen. The window
  joins hidden, as a new tab of its own, and clicking that tab shows it. It never takes a greyed tab's place. If the
  view was empty, its hint goes but nothing is selected; switching to the view later shows its first tab.
- Minimised, parked and popped-out views work the same way. A popped-out view closed to the tray still has its
  window, so the move is accepted and the window joins hidden. Only a popped-out view with no window yet in this run
  is refused (`view-closed`). Restoring a minimised view's window doesn't show the hidden tab.
- A window that is in front, or owns the one in front, is refused: Windows may activate a hidden window's owner,
  which would bring Focus forward. So the extension must open it behind (`focused: false`), **which hasn't been
  tried in Brave**. Windows could still change the front window between that check and the hide.
  This check follows the owners of the window in front up to ten times a second during a search. If that window is
  a Hands off app's, it reads only its handle and pid. `NoteForeground` still follows the owners on each change of
  the front window, Hands off apps' included, as before; that clean-up is queued.
- The toast shows only on a view window that is open, and may be behind other apps. It offers Undo for 20 s. When
  Focus isn't in front, or has no visible window, a tray hint says it too, **without Undo**. The tab's grey ✕ always
  gives the window back.
- It has joined only once its tab is in a view and the window is live, hidden and owned by the view's window. A
  window that has closed, or whose owner has changed, doesn't count. After an error, Focus hides it if its tab is in
  the view. If that fails, or there's no tab, Focus gives the window back, by its guard record if need be. It
  removes a tab only once it no longer holds the window. If it can't give it back, it keeps any tab, and the result
  is `unknown`.
- A new view is made only once Focus holds the window. After a failure, only a view made by that join is dropped
  (`DropUnusedView`), and only if it has no tabs. Outlook may keep its category for a while, as for any deleted view.
- A move ends on success, failure, cancel, disconnect or timeout. Quitting or a deleted view stops it at the next step.

## What the browsers do

From Chromium 159.0.8154.34 source, the version Brave's master uses. The owner's Brave is 158, and nothing has been
tried in it.

**Confirmed in that source:**
- Non-Chrome-branded builds read `SOFTWARE\Chromium\NativeMessagingHosts\<name>` before `SOFTWARE\Google\Chrome\…`,
  in HKCU (32-bit view, then 64-bit) and then HKLM
  ([source](https://chromium.googlesource.com/chromium/src/+/refs/tags/159.0.8154.34/chrome/browser/extensions/api/messaging/launch_context_win.cc)).
- `chrome.windows.create({tabId})` detaches the tab and inserts the same one in the new window, with no navigation
  ([windows_api.cc](https://chromium.googlesource.com/chromium/src/+/refs/tags/159.0.8154.34/chrome/browser/extensions/api/tabs/windows_api.cc),
  [tab_list_bridge.cc](https://chromium.googlesource.com/chromium/src/+/refs/tags/159.0.8154.34/chrome/browser/ui/tabs/tab_list_bridge.cc)).
  There is no special check for a window's only tab: it still gets a new window, and the old one normally closes.
  Private tabs must match the new window's `incognito`.

**Inferred, so test it:**
- Brave reads both registry keys and ignores `BraveSoftware\…`. Its
  [patches](https://github.com/brave/brave-core/tree/master/patches) and
  [overrides](https://github.com/brave/brave-core/tree/master/chromium_src) don't change that file, and its
  [build patch](https://github.com/brave/brave-core/blob/master/patches/build-BUILD.gn.patch) keeps Chromium's
  branding. Its final build settings weren't checked. Chrome doesn't read the Chromium key; other Chromium builds may.
- Pages keep their state (a half-filled form), and pinned or grouped tabs lose their pin or group. Saved groups
  weren't traced.

**The tab menu** (the `tab` context, Chromium 150 or later) has open problems. These reports come from the
**security review's** full copy of the
[announcement thread](https://groups.google.com/a/chromium.org/g/chromium-extensions/c/RReE8dtY4Ok). They aren't
independently confirmed:
- The first post only looks forward to submenu support.
- A later message says the crash with two or more items (issue 514442561) was fixed in Canary 150.0.7849.0. It also
  says two flat items don't appear, and a parent item appears without its children.
- A separate M150 reply says "will be included", which doesn't prove it shipped.

So the extension uses **one fixed item with no submenu**. Whether it appears and its popup opens in Brave, with
horizontal and vertical tabs, is the first thing PR 2 tests.
[`action.openPopup()`](https://developer.chrome.com/docs/extensions/reference/api/action) needs Chrome 127; the page
doesn't say whether it needs a user gesture.

## Threat model

**Other programs running as the same user aren't kept out.** They can already read the pipe's name, copy or replace
the relay, change the HKCU entry and move windows themselves. At worst, this link gives them view names, or puts one
new Brave window in a view. It can't name a window, start anything or open a URL, and never asks anything of the
admin helper. A web page can't reach it: the manifest allows only our extension's origin. An unpacked extension with
the same public `key` gets the same id, so the origin doesn't prove who wrote it.

**View names go to the extension, so to Brave. They may be private.** The setup button must say so.

Focus doesn't accept titles, URLs or page content. Brave does put `pageUrl` in the menu click's data, so the extension
must never read, keep or send it. Focus logs only each request's name, result and the first 8 digits of the move id,
never a title. A new view that gets dropped logs its default name ("View 4"). Other Focus log lines may include a
held window's title, as for any window.
