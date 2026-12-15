"use strict";
// Part 4 of 5 of the spike in docs/BRAVE_EXTENSION_NEXT.md. It can't move a tab. Everything stays in memory.
// Take single allowed fields from menu clicks, tabs and senders. Never keep, send or log the objects, and never read
// page data or the selected tab.
const started = Date.now();
const ITEM = "focus-spike";
const INFO = "popup.html?mode=info";
const menuAddress = id => `popup.html?mode=menu&choice=${id}`;
const isId = value => Number.isInteger(value) && value >= 0;

let choice = null; // The only usable choice.
let latest = null; // The newest click's choice. Never cleared, so an older click can't change a newer one's message.
let note = ""; // Why the badge is "!". Only a new click clears it.
let queue = Promise.resolve(); // setPopup and openPopup calls, one click or reset at a time. Its jobs never reject.

const enqueue = job => (queue = queue.then(job));
const send = (port, message) => { try { port.postMessage(message); } catch { /* The popup has closed. */ } };
async function badge(text) {
  try { await chrome.action.setBadgeText({ text }); } catch { /* The popup still shows the reason. */ }
}
function problem(text) {
  note = note ? `${note}\n${text}` : text; // Never hides an earlier failure.
  badge("!");
}
const TIMED_OUT = new Error("Timed out");
// A call that ends after its time limit can't change anything in the worker.
const timed = start => new Promise((resolve, reject) => {
  const timer = setTimeout(() => reject(TIMED_OUT), 5000);
  start().then(resolve, reject).finally(() => clearTimeout(timer));
});

// old is the choice that was cleared or is now in use, or null at worker start. Any other choice there is when the
// reset's turn comes is newer, so the reset is skipped.
// The note is copied with the state, so a later click can't change it before it's sent.
function reset(old) {
  return enqueue(async () => {
    if (choice && choice !== old) return { state: "skipped", note: "" };
    try { await timed(() => chrome.action.setPopup({ popup: INFO })); }
    catch {
      problem("FAILURE. Resetting the popup's address failed or took over 5 s. Stop and report.");
      return { state: "failed", note };
    }
    return { state: "finished", note };
  });
}

function forget(old) {
  if (choice !== old) return;
  choice = null;
  if (old.port) send(old.port, { type: "lost", reason: "cleared" });
  reset(old);
}

// Where the tab is now, with its position counting from 1. Only read if it's still in the window it was clicked in.
async function locate({ tabId, windowId }) {
  try {
    const { index, windowId: now } = await timed(() => chrome.tabs.get(tabId));
    if (!isId(index) || !isId(now)) return { tab: "unread" };
    return now === windowId ? { tab: "read", position: index + 1 } : { tab: "other window" };
  } catch { return { tab: "unread" }; }
}

chrome.runtime.onInstalled.addListener(async () => {
  const failed = () => problem("FAILURE. The menu item couldn't be added. Stop and report.");
  try {
    const type = chrome.contextMenus.ContextType.TAB;
    if (!type) return failed();
    await chrome.contextMenus.removeAll();
    chrome.contextMenus.create({ id: ITEM, title: "Focus spike", contexts: [type] }, () => {
      if (chrome.runtime.lastError) failed();
    });
  } catch { failed(); }
});

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId !== ITEM) return;
  const old = choice;
  const mine = { id: crypto.randomUUID(), tabId: tab?.id, windowId: tab?.windowId, port: null, claimed: false };
  choice = latest = mine;
  if (old?.port) send(old.port, { type: "lost", reason: "replaced" });
  note = "";
  badge("");
  const explain = text => {
    forget(mine);
    if (latest === mine) problem(text);
  };
  const fail = text => explain(`FAILURE. ${text} Nothing was moved. Stop and report.`);
  if (!isId(mine.tabId) || !isId(mine.windowId)) return fail("The menu click didn't give a tab and window.");
  enqueue(async () => {
    if (choice !== mine) return; // Replaced or forgotten. Checked again before openPopup.
    try { await timed(() => chrome.action.setPopup({ popup: menuAddress(mine.id) })); }
    catch { return fail("Setting the popup's address failed or took over 5 s."); }
    if (choice !== mine) return;
    try { await timed(() => chrome.action.openPopup({ windowId: mine.windowId })); }
    catch (error) {
      if (error === TIMED_OUT) return fail("Opening the popup took over 5 s.");
      explain("Opening the popup failed. Nothing was moved. FAILURE. Stop and report, unless this meets every condition "
        + "in step 6 (two quick clicks).");
    }
  });
});

chrome.runtime.onConnect.addListener(port => {
  const from = port.sender ?? {};
  const sender = { id: from.id, noTab: !from.tab, address: from.url };
  let usable = true; // False for good once this port closes or becomes restart-only. It's then ignored.
  let used = false; // True once this port sends load or check. It then can't become restart-only.

  port.onMessage.addListener(async message => {
    if (!usable) return;
    if (message.type === "restart") {
      if (used) return;
      usable = false;
      return send(port, { type: "restart", restarted: started > message.loaded, note });
    }
    const loading = message.type === "load";
    if (!loading && message.type !== "check") return;
    used = true;
    const checks = {
      // Only the first popup to load with this id can reserve it, and only its port can claim it, once.
      id: message.mode === "menu" && !!choice && message.id === choice.id && choice.port === (loading ? null : port)
        && !choice.claimed,
      extension: sender.id === chrome.runtime.id,
      noTab: sender.noTab,
      address: message.mode === "menu" && sender.address === chrome.runtime.getURL(menuAddress(message.id)),
    };
    const ok = checks.id && checks.extension && checks.noTab && checks.address;
    const report = { type: loading ? "loaded" : "checked", ok, checks, restarted: started > message.loaded };
    // Loading only reserves the choice, so closing the popup clears it.
    if (ok && loading) choice.port = port;
    if (!ok || loading) return send(port, { ...report, note });
    const mine = choice;
    mine.claimed = true; // There's no await between the checks and this.
    const place = await locate(mine);
    if (choice !== mine) return; // Replaced or cleared. Whatever did that also handles the address.
    send(port, { ...report, ...place, note });
    send(port, { type: "reset", ...await reset(mine) });
  });
  port.onDisconnect.addListener(() => {
    usable = false;
    // A port can only hold the choice whose id is in its address, so the id matches too. However late an older
    // popup's port closes, it never holds a newer choice. A restart-only port holds none.
    if (choice?.port === port) forget(choice);
  });
});

reset(null); // A worker start loses every choice, so the saved address may be old.
