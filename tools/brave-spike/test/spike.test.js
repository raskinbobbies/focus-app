"use strict";
const { test, afterEach } = require("node:test");
const assert = require("node:assert/strict");
const { readFileSync, readdirSync } = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");

const folder = path.join(__dirname, "../extension");
const read = name => readFileSync(path.join(folder, name), "utf8").replaceAll("\r\n", "\n");
const BASE = "chrome-extension://spike/";
const INFO = "popup.html?mode=info";
const stuck = () => new Promise(() => {});
const fails = () => Promise.reject(new Error("fake"));
const later = () => { let end; const promise = new Promise((ok, no) => { end = { ok, no }; }); return { promise, ...end }; };
const settle = async () => { for (let i = 0; i < 5; i++) await new Promise(setImmediate); };
const violations = []; // Kept as well as thrown, because the worker catches errors from some calls.
// Throws for every field that isn't listed, and for spreading, listing or JSON.
const only = (fields, allowed) => new Proxy(fields, {
  get(target, key) {
    if (allowed.includes(key) || key === "then") return target[key];
    violations.push(String(key));
    throw new Error(`Read ${String(key)}`);
  },
  ownKeys() { violations.push("every field"); throw new Error("Listed fields"); },
});
const api = fields => only(fields, Object.keys(fields)); // So chrome.windows or any other chrome.tabs call fails the test.
const PAGE = { pageUrl: "x", url: "x", pendingUrl: "x", title: "x", favIconUrl: "x", active: true, pinned: true, groupId: 1 };
afterEach(() => assert.deepEqual(violations.splice(0), []));

// A fake Brave. A tab's first digit is its window, and its second is its position there.
function brave() {
  const b = { now: 0, timers: [], calls: [], badge: "", fake: {}, uuid: 0, live: [], address: INFO };
  const globals = {
    Date: class extends Date { static now() { return b.now; } },
    setTimeout: (run, ms) => { const timer = { run, at: b.now + ms }; b.timers.push(timer); return timer; },
    clearTimeout: timer => { b.timers = b.timers.filter(t => t !== timer); },
    crypto: { randomUUID: () => `00000000-0000-4000-8000-${String(++b.uuid).padStart(12, "0")}` },
  };
  b.tab = (windowId, index) => only({ ...PAGE, windowId, index }, ["index", "windowId"]);
  const acts = {};
  const call = (name, act) => {
    const mine = b.worker;
    acts[name] = act;
    return (...args) => {
      if (b.worker !== mine) return stuck(); // A stopped worker can't call anything.
      b.calls.push([name, ...JSON.parse(JSON.stringify(args))]);
      if (name === "openPopup" && b.onePopup && b.live.some(link => link.open)) return fails();
      return b.fake[name] ? b.fake[name](...args) : Promise.resolve().then(() => act(...args));
    };
  };
  // The next call changes nothing, such as the address, until the test calls ok(). no() makes it fail instead.
  b.delay = name => {
    const held = later();
    b.fake[name] = (...args) => {
      delete b.fake[name];
      return held.promise.then(() => acts[name](...args));
    };
    return { ok: () => { held.ok(); return settle(); }, no: () => { held.no(); return settle(); } };
  };
  const event = (target, name) => ({ addListener: run => { target[name] = run; } });
  b.advance = async ms => {
    b.now += ms;
    for (const t of b.timers.filter(t => t.at <= b.now)) { globals.clearTimeout(t); t.run(); }
    await settle();
  };
  b.start = () => {
    b.worker = {};
    const create = (item, done) => { b.calls.push(["create item", { ...item, contexts: [...item.contexts] }]); done(); };
    b.tabType = { TAB: "tab" };
    b.runtime = { id: "spike", getURL: p => BASE + p, onInstalled: event(b.worker, "install"),
      onConnect: event(b.worker, "connect"), lastError: undefined };
    b.context = vm.createContext({ ...globals, chrome: api({
      runtime: api(b.runtime),
      contextMenus: api({ ContextType: b.tabType, onClicked: event(b.worker, "click"), removeAll: async () => {}, create }),
      action: api({
        setBadgeText: call("setBadgeText", ({ text }) => { b.badge = text; }),
        setPopup: call("setPopup", ({ popup }) => { b.address = popup; }),
        openPopup: call("openPopup", () => {}),
      }),
      tabs: api({ get: call("tabs.get", id => b.tab(Math.floor(id / 10), id % 10 - 1)) }),
    }) });
    vm.runInContext(read("worker.js"), b.context);
  };
  b.stop = () => { b.worker = null; for (const link of b.live.splice(0)) if (link.open) link.popupGone(); };
  // The choice in the worker's memory, such as "12 in 1, reserved". Only a claimed one isn't "reserved" or "waiting".
  b.saved = () => (b.worker ? vm.runInContext("choice ? choice.tabId + ' in ' + choice.windowId + "
    + "(choice.claimed ? ', claimed' : choice.port ? ', reserved' : ', waiting') : 'none'", b.context) : "none");
  // Makes this port hold the choice even if its load was refused, so each check can fail alone when it's claimed.
  b.force = link => { b.context.forced = link.port; vm.runInContext("choice.port = forced", b.context); };
  b.sets = () => b.calls.filter(([name]) => name === "setPopup").map(([, { popup }]) => popup.slice(-1));
  b.connect = sender => {
    if (!b.worker) { b.now += b.slow ?? 0; b.start(); }
    // A held link passes on its messages, and the close the worker sees, only when a test releases them.
    const popup = {}, worker = {}, link = { open: !b.broken, sent: [], held: b.hold ? [] : null };
    const side = (mine, other, extra) => ({
      postMessage: m => {
        if (!link.open) throw new Error("Closed");
        const copy = structuredClone(m);
        if (mine === popup) link.sent.push(copy.type);
        if (link.held) link.held.push(() => other.message(copy));
        else queueMicrotask(() => link.open && other.message(copy));
      },
      onMessage: event(mine, "message"), onDisconnect: event(mine, "gone"), ...extra,
    });
    link.port = api(side(worker, popup, { sender: only(sender, ["id", "tab", "url"]) }));
    link.toWorker = message => worker.message(message);
    b.worker.connect(link.port);
    link.toPopup = message => popup.message(message);
    link.popupGone = () => { link.open = false; popup.gone?.(); };
    link.workerGone = async () => {
      link.open = false;
      if (link.held) link.held.push(worker.gone); else worker.gone();
      await settle();
    };
    link.release = async reverse => {
      const { held } = link;
      link.held = null;
      for (const run of reverse ? held.reverse() : held) run();
      await settle();
    };
    b.live.push(link);
    return { port: side(popup, worker), link };
  };
  b.click = async (tabId, windowId = Math.floor(tabId / 10)) => {
    if (!b.worker) b.start();
    b.worker.click(only({ ...PAGE, menuItemId: "focus-spike" }, ["menuItemId"]),
      only({ ...PAGE, id: tabId, windowId }, ["id", "windowId"]));
    await settle();
  };
  // Opens a popup as Brave would, at the saved address unless one is given.
  b.popup = async (sender = {}, address = b.address, hold = false) => {
    const parts = {}, texts = {}, links = [], drawn = []; // drawn has every text the popup shows, even for a moment.
    let clicking = false;
    const ids = [...read("popup.html").matchAll(/ id="([a-z]+)"/g)].map(m => m[1]);
    const getElementById = id => !ids.includes(id) ? null : (parts[id] ??= Object.seal({ // Setting anything else throws.
      get textContent() { return texts[id] ?? ""; }, set textContent(text) { drawn.push(texts[id] = text); },
      hidden: id === "check", disabled: false, onclick: null,
    }));
    b.hold = hold;
    vm.runInNewContext(read("popup.js"), { ...globals, document: { getElementById },
      location: new URL(BASE + address),
      chrome: api({ runtime: api({ connect: (...args) => {
        if (b.noPort) throw new Error("fake");
        if (args.length) violations.push("connect had arguments");
        const { port, link } = b.connect({ id: "spike", url: BASE + address, ...sender });
        links.push(link);
        return { ...port, postMessage: m => {
          // It only claims or asks about a restart as the owner clicks Check, with the button already off.
          if (m.type !== "load" && !(clicking && parts.check.disabled && ["check", "restart"].includes(m.type))) {
            violations.push(`The popup sent ${m.type}`);
          }
          port.postMessage(m);
        } };
      } }) }) });
    b.hold = false;
    await settle();
    const text = name => parts[name]?.textContent ?? "";
    const check = async () => { clicking = true; parts.check.onclick(); clicking = false; await settle(); };
    return { links, text, drawn, check, offers: () => !parts.check.hidden && !parts.check.disabled,
      close: async () => { for (const link of links) if (link.open) await link.workerGone(); } };
  };
  b.start();
  return b;
}

const fresh = async () => { const b = brave(); await settle(); return b; };
const menu = n => `popup.html?mode=menu&choice=00000000-0000-4000-8000-${String(n).padStart(12, "0")}`;
const REJECTED = new RegExp(`^(NO TAB IS OFFERED\\.\n)?${"Opening the popup failed. Nothing was moved. FAILURE. Stop and "
  + "report, unless this meets every condition in step 6 \\(two quick clicks\\)."}(\nNothing.*)?$`);
const chosen = async () => { const b = brave(); await settle(); await b.click(12); return b; };

// A port with no popup page, so a test can send any message. say and told return what came back, such as
// "loaded true 1111" or "lost replaced", since the last time. full has the whole messages.
const join = (b, { mode = "menu", address = b.address, id = address.slice(-36), sender = {}, loaded = 0 } = {}) => {
  const full = [], { port, link } = b.connect({ id: "spike", url: BASE + address, ...sender });
  let seen = 0;
  port.onMessage.addListener(m => full.push(m));
  const told = () => full.slice(seen, seen = full.length).map(({ type, ok, checks: c, tab, position, reason, state, note }) =>
    [type, ok, c && [c.id, c.extension, c.noTab, c.address].map(Number).join(""), tab, position, reason, state, note]
      .filter(x => x !== undefined && x !== "").join(" "));
  return { link, full, told, message: type => ({ type, mode, id, loaded }), close: () => link.workerGone(),
    async say(...types) {
      for (const type of types) port.postMessage(this.message(type));
      await settle();
      return told();
    } };
};
const CHECKED = "checked true 1111 read 2";
const RESET = "FAILURE. Resetting the popup's address failed or took over 5 s. Stop and report.";
const BAD_CLICK = "FAILURE. The menu click didn't give a tab and window. Nothing was moved. Stop and report.";

const CLICK = "Click Check. In the restart test, wait 45 s first.";
const UNEXPECTED = "FAILURE. The worker sent something unexpected. Stop and report.";

const refused = (popup, words = /Nothing (can be|was) moved/) => {
  assert.equal(popup.offers(), false);
  assert.match(popup.text("head"), words);
  assert.deepEqual(popup.links.map(link => link.sent), [["load"]]); // It never asks again or reconnects.
};

// Checks the popup at the saved address, which the toolbar icon uses, and at INFO. Neither may say PASS.
const failed = async (b, words) => {
  for (const address of [b.address, INFO]) {
    const p = await b.popup({}, address);
    refused(p, words);
    assert.doesNotMatch(p.text("head"), /PASS/);
  }
};

test("the manifest has only the allowed keys, and the menu item is fixed", async () => {
  assert.deepEqual(JSON.parse(read("manifest.json")), {
    manifest_version: 3, name: "Focus spike", version: "0.1", minimum_chrome_version: "150", incognito: "not_allowed",
    description: "Temporary test for Focus. Use it only on throwaway tabs, then remove it.",
    permissions: ["contextMenus"], background: { service_worker: "worker.js" },
    action: { default_title: "Focus spike", default_popup: INFO },
    content_security_policy: { extension_pages: "default-src 'none'; script-src 'self'; style-src 'self'; "
      + "connect-src 'none'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'" },
  });
  const b = brave();
  await b.worker.install();
  assert.deepEqual(b.calls.filter(c => c[0] === "create item"), [["create item", { id: "focus-spike", title: "Focus spike", contexts: ["tab"] }]]);
  b.worker.click(only({ menuItemId: "other" }, ["menuItemId"]), only({}, []));
  assert.equal(b.saved(), "none");
});

test("the fakes catch forbidden reads, whole objects and other APIs", () => {
  for (const key of Object.keys(PAGE)) assert.throws(() => only({ ...PAGE }, ["id"])[key]);
  assert.throws(() => ({ ...only({ id: 1 }, ["id"]) }));
  assert.throws(() => api({ action: {} }).windows);
  assert.equal(violations.splice(0).length, Object.keys(PAGE).length + 2);
});

// Each file may have only its own of these, exactly once each, and the search skips them. So only one line can claim a
// choice, and one handler can send check. The worker's last two are comments, up to the end of a sentence or line.
const ALLOWED = {
  "worker.js": ["chrome.tabs.get(", 'message.type === "restart"', 'type: "restart"', 'message.type !== "check"',
    "claimed: false };", "&& !choice.claimed,", "mine.claimed = true;",
    "\nchrome.contextMenus.onClicked.addListener(", "It can't move a tab.",
    "// There's no await between the checks and this.\n"],
  "popup.js": ['const button = part("check");', "\nbutton.onclick = () => {\n", 'return post("check");',
    '\n  expect(type === "restart");\n', '  connect("restart");', "= chrome.runtime.connect();"],
  "popup.html": ['\n<button id="check" hidden>Check</button>\n'],
};

// Each pattern, then the mistakes it must catch.
const BANNED = [
  [/chrome\.(windows|tabs)|tabs\.query|windows\.create/, "chrome.windows", "chrome.tabs", "tabs.query", "windows.create"],
  [/Move this tab|"move"|startMove/, "Move this tab", 'send("move")', "startMove()", "startMoved()", "reMove this tab",
    "REMove this tab"],
  [/<button|onclick|"check"|"restart"|claimed/, "<button>", "x.onclick", '"check"', '"restart"', "claimed"],
  [/(?<!re)mov(?!ed\b)|["'`]moved["'`]/i, "Move this tab", 'send("move")', "send('move')", "send(`move`)", "startMove()",
    "Moving", 'send("moved")'],
  [/["'`](check|restart)["'`]|claimed/, ...["check", "restart"].flatMap(x => [`"${x}"`, `'${x}'`, `\`${x}\``]), "claimed"],
  [/<(button|input)|\bon[a-z]+\s*=|onclick|addEventListener|\.click\b|dispatchEvent/i, "<button>", "<BUTTON>", "<input>",
    "x.onclick", "x.onclicked", "x.ONCLICKED", 'x["onclick"]', "<p onload=x>", "x.onkeydown = f",
    "x.addEventListener(y)", "button.click()", "x.dispatchEvent(y)"],
  [/(inner|outer)(HTML|Text)|insertAdjacent|setHTML|srcdoc/, "x.innerHTML", "x.outerHTML", "x.insertAdjacentHTML(y)",
    "x.setHTMLUnsafe(y)", "x.srcdoc"],
  // The only chrome calls allowed. This also catches every other way to reach chrome.
  [new RegExp(String.raw`\bchrome\b(?!\.(action\.(setBadgeText|setPopup|openPopup)\(|contextMenus\.(ContextType\.TAB;|`
    + String.raw`(removeAll|create)\(|onClicked\.)|runtime\.(getURL\(|(id|lastError)\b|on(Installed|Connect)\.)))`),
  "chrome?.tabs", 'chrome["tabs"]', "const { tabs } = chrome;", "f(chrome)", "chrome.runtime?.id", "chrome.tabs.get(1)",
  'chrome.action["x"]', "chrome.runtime.connectNative(1)", "chrome.action.openPopups()", "chrome.storage",
    "chrome.runtime.connect()", "chrome.runtime.connect({ name })", "chrome.runtime.connect"],
  [/\bclients\b/, "clients.openWindow(x)", "await clients.matchAll()", "const { claim } = clients"],
  [/\bbrowser\b|\bglobalThis\b|\bself\b(?!')|\bwindow(\??\.\w|\??\.?\[)/, "browser.windows", "const { windows } = browser",
    "globalThis.x", "self.x", "window.x", "window?.x", 'window["x"]', 'window?.["x"]'],
  [/storage|\bcaches\b|cookie|indexedDB|console|fetch|XMLHttp|WebSocket|sendBeacon|EventSource|RTC[A-Z]|WebTransport/i,
    "localStorage", "sessionStorage", "caches", "document.cookie", "cookieStore", "indexedDB", "console", "fetch",
    "XMLHttpRequest", "WebSocket", "sendBeacon", "EventSource", "new RTCPeerConnection", "WebTransport"],
  [/BroadcastChannel|sendMessage|Native|External|\bimport(Scripts)?\b|Worker\(/, "BroadcastChannel", "sendMessage", "connectNative",
    "onConnectExternal", 'import("x")', 'import x from "x"', 'importScripts("x")', "new Worker(x)", "new SharedWorker(x)"],
  // location.search can only be read.
  [/\blocation\b(?!\.search(\)| ===))/, 'location = "x"', "location.href", "location.assign(x)", "location.replace(x)",
    'location["href"]', "const { href } = location", 'location.search = "x"', "location.search += 1"],
  [/\bopen\s*\(|\bnavigat(e|ion|or)\b|\.href\b|http-equiv|<(a|area|form|iframe|object|embed)\b/, "window.open(x)", "open (x)",
    "x.navigate(y)", "navigation.x", "navigator.x", "link.href", '<meta http-equiv="refresh">', "<a href=x>", "<area>", "<form>",
    "<iframe>", "<object>", "<embed>"],
  [/\bdocument\b(?!\.getElementById\()/, "document.location", "document.createElement(x)", 'document["x"]', "f(document)"],
];
// Only for scripts. A name before one space and a lowercase letter, as in "this popup", is skipped. This is a text
// check with gaps, such as `instanceof`.
const SCRIPT_BANNED = [
  [/\\[ux]/, '"\\u006dove"', '"\\x6dove"', "\\u{63}hrome"],
  [/\b(this|frames|top|parent|opener)\b(?! [a-z])/, 'this["chr"+"ome"]', "this?.x", "f(this)", "return this", "this .x",
    "this\nin", "const { x } = top", "frames[0]", "top.x", "parent.x", "opener.x", "[opener][0]"],
];
const bans = name => (name.endsWith(".js") ? [...BANNED, ...SCRIPT_BANNED] : BANNED);

const search = (name, text) => {
  const found = [];
  for (const words of ALLOWED[name] ?? []) {
    const parts = text.split(words);
    if (parts.length !== 2) found.push(words);
    text = parts.join("\n"); // A space could join the code around a comment into something allowed.
  }
  return [...found, ...bans(name).filter(([pattern]) => pattern.test(text))];
};

test("no file can move a tab, or send, save or log anything, and only one click and one line can claim one", () => {
  const files = ["manifest.json", "popup.css", "popup.html", "popup.js", "worker.js"];
  assert.deepEqual(readdirSync(folder).sort(), files);
  for (const [pattern, ...bad] of bans("x.js")) for (const text of bad) assert.match(text, pattern);
  for (const name of files) {
    const text = read(name);
    assert.deepEqual(search(name, text), []);
    for (const [, ...bad] of bans(name)) for (const words of bad) assert.notDeepEqual(search(name, `${text}\n${words}`), []);
    for (const [owner, all] of Object.entries(ALLOWED)) for (const words of all) {
      // A second one, or one in the wrong file. Only scripts can't end a comment with "this."
      if (name.endsWith(".js") || !words.endsWith("this.\n")) assert.notDeepEqual(search(name, `${text}\n${words}`), [], words);
      if (name === owner) assert.notDeepEqual(search(name, text.replace(words, () => " ")), [], words);
    }
    const changes = { "worker.js": [["tabs.get(", "tabs.move("], ["mine.claimed = true;", "mine.claimed = false;"],
      ["claimed: false }", "claimed: true }"], ["!choice.claimed", "choice.claimed"], ['=== "restart"', '!== "restart"'],
      ['!== "check"', '=== "check"'], ['type: "restart"', 'type: "check"'],
      // Without its comment, this mustn't turn into the allowed "location.search ===".
      ["// There's no await between the checks and this.\n",
        "location.search// There's no await between the checks and this.\n=== 1;\n"]],
    "popup.js": [["connect()", "connect({})"], ['post("check")', 'post("restart")'], ['connect("restart")', 'connect("check")'],
      ["button.onclick", 'part("head").onclick'], ['post("check")', "post('check')"],
      ...["window.", "window?."].map(x => ['expect(type', `expect(${x}type`])],
    "popup.html": [[" hidden>", ">"], ["<button", "<button autofocus"], ['"check" hidden', '"check" hidden onclick="x"'],
      [">Check<", ">Other<"]] };
    for (const [good, bad] of changes[name] ?? []) {
      assert.notDeepEqual(search(name, text.replace(good, () => bad)), [], bad);
    }
    for (const words of ["chrome.tabs.move(1)", "chrome.tabs.query({})", "chrome.tabs.getCurrent()", "chrome.tabs?.get(1)",
      "const { get } = chrome.tabs;", "mine.claimed = false;", "old.claimed = true;", 'send(port, { type: "check" });']) {
      assert.notDeepEqual(search(name, `${text}\n${words}`), [], `${words} in ${name}`);
    }
  }
});

test("popup.html and popup.css have exactly their reviewed contents", () => {
  assert.equal(read("popup.html"), [
    '<!doctype html>',
    '<html lang="en">',
    '<head><meta charset="utf-8"><title>Focus spike</title><link rel="stylesheet" href="popup.css"></head>',
    '<body>',
    '<h1>Focus spike: throwaway tabs only</h1>',
    '<p>Random number: <b id="number"></b></p>',
    `<p id="head" role="status">Waiting for the worker. If this lasts over 10 s, the run DOESN'T COUNT. Press Esc.</p>`,
    '<button id="check" hidden>Check</button>',
    '<p id="rows"></p>',
    '<p id="reset"></p>',
    '<p id="port"></p>',
    '<script src="popup.js"></script>',
    '</body>',
    '</html>',
  ].join("\n") + "\n");
  assert.equal(read("popup.css"), [
    'body { width: 380px; margin: 12px; font: 14px/1.4 "Segoe UI", sans-serif; }',
    'h1 { margin: 0; font-size: 16px; }',
    'p { margin: 8px 0; white-space: pre-line; }',
    '#head { font-weight: 600; }',
  ].join("\n") + "\n");
});

test("loading reserves the right-clicked tab, which never expires, and claims nothing", async () => {
  const b = brave();
  for (const [tabId, windowId] of [[12, 1], [23, 2]]) {
    await b.click(tabId);
    const { address } = b;
    assert.equal(b.saved(), `${tabId} in ${windowId}, waiting`);
    const p = await b.popup(), calls = b.calls.length;
    assert.deepEqual(b.calls.at(-1), ["openPopup", { windowId }]);
    assert.deepEqual(b.timers, []);
    await b.advance(3600000);
    assert.deepEqual([p.offers(), b.saved(), b.address, b.badge], [true, `${tabId} in ${windowId}, reserved`, address, ""]);
    assert.equal(b.calls.length, calls);
    assert.match(p.text("number"), /^\d{6}$/);
    assert.deepEqual([p.text("port"), p.text("rows")], ["Port: open", ""]);
    assert.deepEqual(p.links.map(link => link.sent), [["load"]]);
  }
  assert.ok(new Set(await Promise.all([1, 2, 3].map(async () => (await b.popup()).text("number")))).size > 1);
});

test("each popup check can fail alone, including addresses that are nearly right", async () => {
  const bad = [[{ id: "other" }, /extension id right: NO/], [{ tab: { id: 12 } }, /sender.tab: NO/]];
  const near = a => [`${a}#x`, `${a}&x=1`, `${a} `, a.replace("popup.html", "Popup.html"), a.replace("?", "/?"),
    a.replace("mode=menu&", ""), a.replace("menu", "info"), a.replace(/mode=menu&(.*)/, "$1&mode=menu")];
  const b = await chosen();
  for (const address of near(b.address)) bad.push([{ url: BASE + address }, /address right: NO/]);
  for (const [sender, row] of bad) {
    const p = await b.popup(sender);
    assert.match(p.text("rows"), row);
    assert.equal(p.text("rows").match(/NO/g).length, 1);
    refused(p, /^FAILURE\. The sender or address is wrong/);
  }
  const wrongId = await b.popup({}, b.address.replace(/.$/, "9"));
  assert.match(wrongId.text("rows"), /^One-time id right: NO\n.*id right: yes\n.*tab: yes\n.*right: yes\n.*loaded: no$/);
  refused(wrongId);
  for (const address of near(b.address)) refused(await b.popup({}, address), /^FAILURE/);
  assert.match((await b.popup({}, near(b.address)[1])).text("rows"), /^One-time id right: NO/); // The popup's own check.
  assert.equal(b.saved(), "12 in 1, waiting"); // None of these used or cleared the choice.
  const p = await b.popup();
  refused(await b.popup()); // Only the first popup to load can use it.
  assert.deepEqual([p.offers(), b.saved()], [true, "12 in 1, reserved"]);
});

test("used and old ids, and a popup that closed, offer nothing", async () => {
  const b = await chosen(), { address } = b, closed = await b.popup();
  refused(await b.popup({}, address));
  await closed.close(); // Before Check.
  assert.deepEqual([b.address, b.saved()], [INFO, "none"]);
  const info = await b.popup(), calls = b.calls.length;
  refused(info, /^NO TAB IS OFFERED/);
  refused(await b.popup({}, address));
  await info.close();
  assert.equal(b.calls.length, calls); // Only the port that holds a choice resets the address.

  await b.click(12);
  const old = b.address;
  await b.click(14);
  refused(await b.popup({}, old));
  refused(await b.popup({}, INFO), /^NO TAB IS OFFERED/);
  assert.equal(b.saved(), "14 in 1, waiting"); // Neither of those used or cleared the newest choice.
  assert.equal((await b.popup()).offers(), true);
});

test("closing a reserved popup clears its choice at once, even if openPopup is late or the reset fails", async () => {
  for (const end of ["late", "fails", "stuck"]) {
    const b = brave(), held = later();
    await settle();
    if (end === "late") b.fake.openPopup = () => held.promise;
    await b.click(12);
    const { address } = b, p = await b.popup();
    if (end !== "late") b.fake.setPopup = end === "fails" ? fails : stuck;
    await p.close();
    assert.equal(b.saved(), "none");
    refused(await b.popup({}, address), end === "fails" ? new RegExp(`^${RESET}$`) : undefined);
    held.ok();
    await settle();
    if (end === "stuck") await b.advance(5000);
    assert.deepEqual([b.address, b.badge], end === "late" ? [INFO, ""] : [address, "!"]);
    if (end === "late") refused(await b.popup(), /^NO TAB IS OFFERED\. From the toolbar icon: PASS/);
    else await failed(b, /FAILURE\. Resetting the popup's address failed or took over 5 s\. Stop and report/);
    b.fake = {};
    await b.click(14); // The queue still works.
    assert.equal((await b.popup()).offers(), true);
  }
});

test("clicks and resets are skipped if there's a newer choice when their turn comes", async () => {
  const b = brave(), held = later();
  await b.click(12); // This comes before the worker-start reset's turn.
  b.fake.openPopup = () => { delete b.fake.openPopup; return held.promise; };
  await b.click(13);
  await (await b.popup()).close(); // Its reset waits for openPopup, and so do the next two clicks.
  for (const tabId of [14, 15]) await b.click(tabId);
  held.ok();
  await settle();
  assert.deepEqual(b.sets(), ["1", "2", "4"]); // A reset would add "o", from "mode=info".
  assert.equal((await b.popup()).offers(), true);
});

test("of two popups with one id, the first load to arrive reserves it, and only that popup's close clears it", async () => {
  for (const closeWinner of [false, true]) {
    const b = await chosen(), { address } = b;
    const loser = await b.popup({}, address, true), winner = await b.popup({}, address, true);
    await winner.links[0].release(); // The second popup's load arrives first.
    await loser.links[0].release();
    assert.deepEqual([winner.offers(), loser.offers()], [true, false]);
    await (closeWinner ? winner : loser).close();
    refused(loser);
    refused(await b.popup({}, address));
    assert.deepEqual([b.address, b.saved()], closeWinner ? [INFO, "none"] : [address, "12 in 1, reserved"]);
  }
});

test("late events from an older popup, in either order, never clear, reserve or change a newer choice", async () => {
  for (const state of ["loading", "reserved"]) for (const newer of ["clicked", "reserved"]) {
    for (const reverse of [false, true]) {
      const b = await chosen(), old = await b.popup({}, b.address, state === "loading"), [link] = old.links;
      link.held ??= [];
      await b.click(14);
      await old.close();
      let p = newer === "clicked" ? null : await b.popup();
      const now = () => [b.calls.length, b.address, b.badge, b.saved()], before = now();
      assert.equal(before[3], `14 in 1, ${p ? "reserved" : "waiting"}`);
      await link.release(reverse);
      assert.deepEqual(now(), before);
      p ??= await b.popup();
      assert.deepEqual([p.offers(), b.saved()], [true, "14 in 1, reserved"]);
    }
  }
});

test("a load that arrives after its port's close reserves nothing, and replies in the wrong order offer nothing", async () => {
  for (const closeFirst of [false, true]) {
    const b = await chosen(), { address } = b, p = await b.popup({}, address, true);
    await p.close();
    await p.links[0].release(closeFirst);
    // A load that arrives before the close reserves the choice, and the close then clears it.
    assert.equal(b.saved(), closeFirst ? "12 in 1, waiting" : "none");
    assert.equal((await b.popup({}, address)).offers(), closeFirst);
  }
  const b = await chosen(), p = await b.popup({}, b.address, true), [link] = p.links;
  link.held.shift()(); // The worker replies, but the popup doesn't get it yet.
  assert.equal(b.saved(), "12 in 1, reserved");
  await b.click(14);
  await link.release(true); // "lost" arrives first.
  refused(p, /^This choice was replaced/);
  assert.equal(p.text("rows"), "");
});

test("a popup ignores everything after it ends, and shows a failure for an unexpected message", async () => {
  const b = await chosen(), { address } = b, checks = { id: true, extension: true, noTab: true, address: true };
  const replaced = await b.popup(), kept = await b.popup({}, INFO);
  await b.click(14);
  const waiting = await b.popup({}, address, true), icon = await b.popup({}, INFO, true);
  const types = ["restart", "checked", "reset", "move"];
  for (const type of types) {
    const p = await b.popup({}, address, true);
    p.links[0].toPopup({ type: "loaded", ok: true, checks, restarted: false, note: "" });
    assert.equal(p.offers(), true);
    p.links[0].toPopup({ type, ok: false, checks, position: 2, restarted: true, state: "failed" });
    assert.deepEqual([p.text("head"), p.offers()], [UNEXPECTED, false]);
  }
  for (const popup of [waiting, icon]) popup.links[0].popupGone();
  assert.deepEqual([icon.text("head"), icon.text("port")], ["The port closed. The run DOESN'T COUNT.", "Port: closed. Nothing here will update."]);
  b.broken = true;
  const broken = await b.popup();
  assert.match(broken.text("head"), /^The port closed\. The run DOESN'T COUNT/);
  for (const [popup, words] of [[replaced, /^This choice was replaced/], [kept, /^NO TAB IS OFFERED/],
    [waiting, /^The port closed\. Nothing was moved/]]) {
    for (const type of [...types, "lost", "loaded"]) popup.links[0].toPopup({ type, ok: true, checks, note: "" });
    popup.links[0].popupGone();
    refused(popup, words);
  }
});

test("the worker keeps its rules without relying on the popup", async () => {
  const b = await chosen(), menu = b.address, calls = b.calls.length;
  const others = ["checked", "move", undefined]; // The worker takes none of these messages.
  assert.deepEqual(await join(b, { mode: "info" }).say("load"), ["loaded false 0110"]);
  assert.equal(b.saved(), "12 in 1, waiting");
  const first = join(b);
  assert.deepEqual(await first.say(...others), []);
  assert.equal(b.saved(), "12 in 1, waiting");
  assert.deepEqual(await first.say("load", ...others, "load"), ["loaded true 1111", "loaded false 0111"]);
  assert.deepEqual(await join(b).say("load", ...others), ["loaded false 0111"]);
  assert.deepEqual([b.saved(), b.address, b.calls.length], ["12 in 1, reserved", menu, calls]);
  await b.click(14);
  assert.deepEqual(await first.say("load"), ["lost replaced", "loaded false 0111"]); // It can't reserve the newer choice.
  assert.equal(b.saved(), "14 in 1, waiting");
});

test("with two quick clicks, only the newest can be reserved, even with late or stuck calls", async () => {
  for (const [first, second] of [[12, 14], [14, 12], [12, 23]]) {
    for (const name of ["setPopup", "openPopup"]) for (const end of ["ok", "no", "stuck"]) {
      const b = brave(), held = later();
      await settle();
      b.fake[name] = args => {
        delete b.fake[name];
        if (name === "setPopup") b.address = args.popup;
        return held.promise;
      };
      await b.click(first);
      const oldPopup = await b.popup();
      assert.equal(oldPopup.offers(), true);
      await b.click(second);
      refused(oldPopup, /^This choice was replaced/);
      if (end === "stuck") await b.advance(5000); else { held[end](); await settle(); }
      const p = await b.popup();
      await oldPopup.close();
      if (end === "stuck") { held.no(); await settle(); }
      refused(oldPopup, /^This choice was replaced/);
      assert.deepEqual([p.offers(), b.saved()], [true, `${second} in ${Math.floor(second / 10)}, reserved`]);
      assert.equal(b.badge, "");
      assert.equal(b.calls.filter(c => c[0] === "openPopup").length, name === "setPopup" ? 1 : 2);
    }
  }
});

test("a bad menu click or menu item shows a badge and offers nothing", async () => {
  for (const break_ of [b => b.click(undefined, 1), b => b.click(-1, 1), b => b.click(12, -1),
    b => { b.tabType.TAB = undefined; return b.worker.install(); },
    b => { Object.defineProperty(b.tabType, "TAB", { get: () => { throw new Error("fake"); } }); return b.worker.install(); },
    b => { b.runtime.lastError = {}; return b.worker.install(); }]) {
    const b = brave();
    await break_(b);
    assert.deepEqual([b.badge, b.saved()], ["!", "none"]);
    assert.match((await b.popup()).text("head"), /^NO TAB IS OFFERED[^]*FAILURE/);
    assert.equal(b.calls.some(([name]) => name === "openPopup"), false);
    await b.click(12); // A new click clears the badge and its reason.
    assert.equal(b.badge, "");
    assert.doesNotMatch((await b.popup({}, INFO)).text("head"), /Stop and report/);
  }
});

test("a setPopup or openPopup failure or timeout clears its choice and shows a badge", async () => {
  for (const name of ["setPopup", "openPopup"]) for (const fake of [fails, stuck]) {
    const b = brave();
    await settle();
    b.fake[name] = fake;
    await b.click(12);
    const p = fake === stuck && name === "openPopup" && await b.popup();
    if (fake === stuck) await b.advance(5000);
    delete b.fake[name];
    assert.deepEqual([b.badge, b.saved()], ["!", "none"]);
    if (p) refused(p, /^This choice was cleared/);
    b.address = menu(1); // As a late call could leave it.
    await failed(b, name === "setPopup" ? /FAILURE\. Setting the popup's address failed or took over 5 s\. Nothing/
      : fake === fails ? REJECTED : /FAILURE\. Opening the popup took over 5 s\. Nothing was moved\. Stop and report\.(\n|$)/);
  }
});

test("a worker restart before or as the popup loads, or after it reserves, loses the choice", async () => {
  const b = await chosen(), p = await b.popup();
  let { address } = b;
  b.stop();
  assert.equal(p.text("port"), "Port: closed. Check can now only ask whether the worker restarted.");
  assert.deepEqual([p.text("head"), p.offers()], [CLICK, true]);
  refused(await b.popup({}, address)); // This popup's connection started the new worker, which reset the address.
  assert.deepEqual([b.address, b.saved()], [INFO, "none"]);

  await b.click(12);
  ({ address } = b);
  b.stop();
  refused(await b.popup({}, address), /^The worker didn't restart/); // It restarted before this popup loaded.
  b.stop();
  b.slow = 1;
  const slow = await b.popup({}, address); // It restarted after this popup loaded.
  refused(slow, /^THE WORKER RESTARTED\. Nothing can be moved/);
  assert.match(slow.text("rows"), /Worker started after the popup loaded: YES$/);
  b.stop();
  refused(await b.popup(), /^NO TAB IS OFFERED/);
});

test("openPopup failing after its popup reserved and closed shows a badge, but never over a newer click's message", async () => {
  const bad = /^(NO TAB IS OFFERED\.\n)?FAILURE\. The menu click didn't give a tab and window\.[^\n]*(\nNothing.*)?$/;
  for (const end of ["rejected", "timed out"]) for (const newer of [null, 14, -1]) {
    const b = await fresh(), open = b.delay("openPopup");
    await b.click(12);
    await (await b.popup()).close();
    if (newer) await b.click(newer, 1);
    assert.deepEqual([b.saved(), b.badge], [newer === 14 ? "14 in 1, waiting" : "none", newer === -1 ? "!" : ""]);
    if (end === "rejected") await open.no(); else await b.advance(5000);
    assert.equal(b.badge, newer === 14 ? "" : "!");
    if (newer === 14) {
      assert.equal((await b.popup()).offers(), true);
      assert.doesNotMatch((await b.popup({}, INFO)).text("head"), /Opening the popup/);
      continue;
    }
    b.address = menu(1); // As a late call could leave it.
    await failed(b, newer ? bad : end === "rejected" ? REJECTED : /FAILURE\. Opening the popup took over 5 s/);
  }
});

test("if Brave refuses the newest click's popup while an older one is open, neither can be used", async () => {
  const b = await fresh(), open = b.delay("openPopup");
  b.onePopup = true;
  await b.click(12);
  const p = await b.popup();
  await b.click(14);
  await open.ok();
  refused(p, /^This choice was replaced\. Nothing can be moved/);
  assert.equal(p.text("head"), `${REPLACED} ${TRY}`);
  assert.deepEqual([b.saved(), b.badge, b.address], ["none", "!", INFO]);
  await failed(b, REJECTED);
  assert.equal((await b.popup()).text("head"), `NO TAB IS OFFERED.\n${NOT_OPENED}`);
  for (const link of b.live) link.open = false;
  await b.click(15); // Nothing is open now, so Brave opens this one.
  assert.deepEqual([b.badge, (await b.popup()).offers()], ["", true]);
});

test("a refused load keeps its own result if openPopup is rejected later, but shows only the note if it's already rejected", async () => {
  for (const before of [true, false]) {
    const b = await chosen(), p = await b.popup({}, b.address, true), open = b.delay("openPopup");
    await b.click(14);
    if (before) await p.links[0].release();
    assert.deepEqual([p.text("head"), b.badge], [before ? REFUSED_LOAD : "", ""]);
    await open.no();
    if (!before) await p.links[0].release();
    refused(p);
    assert.equal(p.text("head"), before ? REFUSED_LOAD : NOT_OPENED);
    assert.deepEqual([b.saved(), b.badge, b.address], ["none", "!", INFO]);
    assert.equal((await b.popup()).text("head"), `NO TAB IS OFFERED.\n${NOT_OPENED}`);
  }
});

test("an old click or reset that succeeds after 5 s can change only the address, never a choice or message", async () => {
  for (const old of ["setPopup", "openPopup", "reset"]) for (const newer of ["none", "clicked", "reserved"]) {
    const b = await fresh();
    if (old === "reset") await b.click(12);
    const p = old === "reset" && await b.popup(), late = b.delay(old === "reset" ? "setPopup" : old);
    if (p) await p.close(); else await b.click(12);
    const { length } = b.calls, opened = old === "setPopup" ? 0 : 1;
    if (newer !== "none") await b.click(14); // Its calls wait behind the stuck one.
    assert.deepEqual(b.calls.slice(length).map(([name]) => name), newer === "none" ? [] : ["setBadgeText"]);
    await b.advance(5000);
    assert.equal(b.calls.filter(([name]) => name === "openPopup").length, opened + (newer === "none" ? 0 : 1));
    const { address } = b, next = newer === "reserved" && await b.popup(), now = () => [b.saved(), b.badge], before = now();
    assert.deepEqual(before, [newer === "none" ? "none" : `14 in 1, ${next ? "reserved" : "waiting"}`,
      newer === "none" || old === "reset" ? "!" : ""]);
    await late.ok();
    assert.equal(b.address, { setPopup: menu(1), openPopup: address, reset: INFO }[old]);
    if (newer === "none") await failed(b, /FAILURE/);
    else if (old !== "openPopup") {
      refused(await b.popup(), old === "reset" ? /^NO TAB IS OFFERED\.\nFAILURE/ : /^The worker didn't restart/);
    }
    assert.deepEqual(now(), before);
    if (newer !== "none") assert.equal((next || await b.popup({}, menu(2))).offers(), true); // Only the newest id works.
  }
});

test("a click during a worker-start reset waits for it, even if the reset fails, sticks or succeeds late", async () => {
  for (const end of ["ok", "no", "late"]) for (const reject of [false, true]) {
    const b = await fresh();
    b.stop();
    const start = b.delay("setPopup");
    b.start();
    await settle();
    await b.click(12);
    assert.deepEqual([b.saved(), b.address, b.sets()], ["12 in 1, waiting", INFO, ["o", "o"]]);
    if (reject) b.fake.openPopup = fails;
    if (end === "late") await b.advance(5000); else await start[end]();
    assert.equal(b.badge, reject || end !== "ok" ? "!" : "");
    if (reject) { // A rejection that may be allowed never hides the reset's failure.
      await failed(b, end === "ok" ? REJECTED : /FAILURE\. Resetting the popup's[^]*Opening the popup failed/);
      continue;
    }
    assert.deepEqual([b.saved(), b.address], ["12 in 1, waiting", menu(1)]);
    if (end === "late") {
      await start.ok();
      refused(await b.popup(), /^NO TAB IS OFFERED\.\nFAILURE/);
    }
    assert.equal((await b.popup({}, menu(1))).offers(), true);
  }
});

test("a worker restart during a click's calls, or between them, loses its choice, even if a call succeeds late", async () => {
  for (const at of ["setPopup", "between", "openPopup"]) for (const late of [false, true]) {
    const b = await fresh(), held = at !== "between" && b.delay(at);
    if (!held) b.fake.setPopup = ({ popup }) => { b.fake = {}; b.address = popup; b.stop(); return Promise.resolve(); };
    await b.click(12);
    const opened = at === "openPopup" && await b.popup();
    if (held) b.stop();
    if (opened) assert.deepEqual([opened.text("head"), opened.offers()], [CLICK, true]);
    if (held && !late) await held.ok();
    assert.equal(b.calls.filter(([name]) => name === "openPopup").length, at === "openPopup" ? 1 : 0);
    assert.equal(b.address, at === "setPopup" && late ? INFO : menu(1));
    refused(await b.popup({}, menu(1)), /^The worker didn't restart/); // This starts the new worker, which resets it.
    if (held && late) await held.ok();
    assert.deepEqual([b.saved(), b.badge, b.address], ["none", "", late && at === "setPopup" ? menu(1) : INFO]);
    refused(await b.popup(), /Nothing can be moved|^NO TAB IS OFFERED/);
    await b.click(14);
    assert.deepEqual([(await b.popup()).offers(), b.saved()], [true, "14 in 1, reserved"]);
  }
});

// Everything after the worker's start in which a test can see a change.
const seen = b => [b.calls.length, b.address, b.badge, b.saved()];
// A right-clicked tab 12 whose popup's port has reserved it. name's next call can be held, such as openPopup.
const reserved = async name => {
  const b = await fresh(), held = name && b.delay(name);
  await b.click(12);
  const p = join(b, { address: menu(1) });
  assert.deepEqual(await p.say("load"), ["loaded true 1111"]);
  return { b, p, held };
};

test("each claim check can fail alone, and a claim needs the port that reserved the choice", async () => {
  const checks = b => [
    ["1111", {}],
    ["0111", { id: menu(2).slice(-36), address: menu(2) }],
    ["0110", { id: menu(2).slice(-36) }],
    ["0110", { mode: "info" }],
    ["1011", { sender: { id: "other" } }],
    ["1101", { sender: { tab: {} } }],
    ...[`${BASE}${b.address}&`, `${BASE}${b.address}#`, BASE + INFO, BASE + menu(2), undefined]
      .map(url => ["1110", { sender: { url } }]),
  ];
  for (let i = 0; i < checks({}).length; i++) {
    const b = await chosen(), [bits, options] = checks(b)[i], p = join(b, { address: menu(1), ...options });
    b.force(p.link);
    const before = seen(b);
    if (bits === "1111") {
      assert.deepEqual(await p.say("check"), [CHECKED, "reset finished"]);
      continue;
    }
    assert.deepEqual(await p.say("check", "check"), [`checked false ${bits}`, `checked false ${bits}`]);
    assert.deepEqual(seen(b), before);
    assert.equal(b.saved(), "12 in 1, reserved");
  }
  // There's no claim without a reservation, or for another popup with the same id.
  const b = await chosen(), p = join(b), other = join(b);
  assert.deepEqual(await other.say("check"), ["checked false 0111"]);
  assert.equal(b.saved(), "12 in 1, waiting");
  assert.deepEqual(await p.say("load"), ["loaded true 1111"]);
  const before = seen(b);
  assert.deepEqual(await other.say("check", "load", "check"),
    ["checked false 0111", "loaded false 0111", "checked false 0111"]);
  assert.deepEqual(seen(b), before);
  assert.deepEqual(await p.say("check"), [CHECKED, "reset finished"]);
  const after = seen(b);
  assert.deepEqual(await other.say("check", "load"), ["checked false 0111", "loaded false 0111"]);
  await other.close();
  assert.deepEqual(seen(b), after);
  // An older choice's port can't claim a newer choice, even with the newer id or if its own was claimed.
  await b.click(14);
  const newer = join(b), forged = join(b, { address: menu(1), id: menu(2).slice(-36) });
  assert.deepEqual(await newer.say("load"), ["loaded true 1111"]);
  const now = seen(b);
  assert.deepEqual(await p.say("check", "load"), ["lost replaced", "checked false 0111", "loaded false 0111"]);
  assert.deepEqual(await forged.say("load", "check"), ["loaded false 0110", "checked false 0110"]);
  await p.close();
  assert.deepEqual(seen(b), now);
  assert.deepEqual(await newer.say("check"), ["checked true 1111 read 4", "reset finished"]);
  assert.deepEqual(b.calls.filter(([name]) => name === "tabs.get"), [["tabs.get", 12], ["tabs.get", 14]]);
});

test("a choice is claimed once, as its Check arrives, with one tabs.get call and exact replies", async () => {
  const { b, p } = await reserved(), { length } = b.calls, tab = b.delay("tabs.get");
  const held = b.fake["tabs.get"]; // A message that arrives during the call already finds the choice claimed.
  b.fake["tabs.get"] = id => { p.link.toWorker(p.message("check")); return held(id); };
  assert.deepEqual(await p.say("check", "check", "load"),
    ["checked false 0111", "checked false 0111", "loaded false 0111"]);
  assert.equal(b.saved(), "12 in 1, claimed");
  assert.deepEqual(b.calls.slice(length), [["tabs.get", 12]]);
  await tab.ok();
  assert.deepEqual(p.told(), [CHECKED, "reset finished"]);
  assert.deepEqual(await p.say("check", "load"), ["checked false 0111", "loaded false 0111"]);
  assert.deepEqual(await join(b, { address: menu(1) }).say("load", "check"), ["loaded false 0111", "checked false 0111"]);
  assert.deepEqual(b.calls.slice(length), [["tabs.get", 12], ["setPopup", { popup: INFO }]]);
  const checks = { id: true, extension: true, noTab: true, address: true };
  assert.deepEqual(p.full.slice(-4, -2), [
    { type: "checked", ok: true, checks, restarted: false, tab: "read", position: 2, note: "" },
    { type: "reset", state: "finished", note: "" },
  ]);
  const c = await chosen(), late = join(c, { loaded: -1 });
  await late.say("load", "check");
  assert.equal(late.full[1].restarted, true);
});

test("a tab in another window, or one that can't be read in 5 s, gives no position", async () => {
  const unread = ["unread"], throws = () => { throw new Error("fake"); };
  for (const [fake, [tab, ...position]] of [
    [b => b.tab(1, 0), ["read", 1]], [b => b.tab(2, 1), ["other window"]], [b => b.tab(0, 1), ["other window"]],
    [b => b.tab(1, -1), unread], [b => b.tab(1, undefined), unread], [b => b.tab(-1, 1), unread],
    [b => b.tab(undefined, 1), unread], [() => undefined, unread], [fails, unread], [throws, unread], [stuck, unread],
  ]) {
    const { b, p } = await reserved();
    b.fake["tabs.get"] = fake === throws || fake === fails || fake === stuck ? fake : async () => fake(b);
    const told = await p.say("check");
    if (fake === stuck) {
      await b.advance(4999);
      assert.deepEqual([told, p.told(), b.sets()], [[], [], ["o", "1"]]);
      await b.advance(1);
      told.push(...p.told());
    }
    assert.deepEqual(told, [["checked true 1111", tab, ...position].join(" "), "reset finished"]);
    const { type, ok, checks, restarted, note, ...place } = p.full[1];
    assert.deepEqual(place, position.length ? { tab, position: position[0] } : { tab });
    assert.deepEqual([b.calls.filter(([name]) => name === "tabs.get"), b.badge], [[["tabs.get", 12]], ""]);
  }
  const { b, p } = await reserved(), tab = b.delay("tabs.get"); // The call succeeds after its 5 s.
  await p.say("check");
  await b.advance(5000);
  assert.deepEqual(p.told(), ["checked true 1111 unread", "reset finished"]);
  const before = seen(b);
  await tab.ok();
  assert.deepEqual([p.told(), seen(b)], [[], before]);
});

test("if the choice or its port changes during the tab read, nothing more is sent about that choice", async () => {
  const changes = {
    newer: async ({ b }) => { await b.click(14); return ["14 in 1, waiting", "lost replaced"]; },
    "newer, then closed": async ({ b }) => {
      await b.click(14);
      await (await b.popup()).close();
      return ["none", "lost replaced"];
    },
    invalid: async ({ b }) => { await b.click(-1, 1); return ["none", "lost replaced"]; },
    closed: async ({ p }) => { await p.close(); return ["none"]; },
    rejected: async ({ held }) => { await held.no(); return ["none", "lost cleared"]; },
  };
  for (const [name, change] of Object.entries(changes)) for (const end of ["ok", "no", "late"]) {
    const all = await reserved(name === "rejected" && "openPopup"), { b, p } = all, tab = b.delay("tabs.get");
    assert.deepEqual(await p.say("check"), []);
    const [saved, ...told] = await change(all), before = seen(b);
    assert.deepEqual([b.saved(), p.told()], [saved, told], name);
    if (end === "late") { await b.advance(5000); await tab.ok(); } else await tab[end]();
    assert.deepEqual([p.told(), seen(b)], [[], before], name);
    assert.equal(b.address, saved === "none" ? INFO : menu(2));
  }
});

test("a port's close before, during or after a claim clears only its own current choice, and a late Check is ignored", async () => {
  for (const at of ["before", "during", "after"]) for (const newer of [false, "waiting", "reserved", "claimed"]) {
    const { b, p } = await reserved(), tab = b.delay("tabs.get"), { link } = p, gets = at === "before" ? 0 : 1;
    if (at !== "before") await p.say("check");
    if (at === "after") await tab.ok();
    else if (at === "before") b.fake = {};
    link.held = [];
    if (at === "before") await p.say("check"); // The worker sees this after the close.
    await p.close();
    if (newer) await b.click(14);
    const next = newer && newer !== "waiting" && join(b);
    if (next) await next.say("load", ...(newer === "claimed" ? ["check"] : []));
    if (newer) assert.equal(b.saved(), `14 in 1, ${newer}`);
    const before = seen(b), count = () => b.calls.filter(([name, id]) => name === "tabs.get" && id === 12).length;
    await link.release(true);
    if (newer) assert.deepEqual(seen(b), before);
    else assert.deepEqual([b.saved(), b.address, b.calls.at(-1)], ["none", INFO, ["setPopup", { popup: INFO }]]);
    const after = seen(b);
    for (const type of ["check", "load", "restart"]) link.toWorker(p.message(type));
    await tab.ok();
    assert.deepEqual([seen(b), count()], [after, gets]);
  }
  const { b, p } = await reserved(); // If the Check arrives first, the close clears a claimed choice.
  p.link.held = [];
  await p.say("check");
  await p.close();
  await p.link.release();
  assert.deepEqual([b.saved(), b.address, p.told()], ["none", INFO, []]);
});

test("a reset after a claim reports its own result, even if it fails, sticks or succeeds late", async () => {
  for (const end of ["ok", "no", "late"]) {
    const { b, p } = await reserved(), reset = b.delay("setPopup");
    assert.deepEqual(await p.say("check"), [CHECKED]);
    if (end === "late") await b.advance(5000); else await reset[end]();
    assert.deepEqual(p.told(), [end === "ok" ? "reset finished" : `reset failed ${RESET}`]);
    assert.deepEqual([b.saved(), b.badge], ["12 in 1, claimed", end === "ok" ? "" : "!"]);
    if (end === "late") await reset.ok();
    assert.deepEqual([p.told(), b.address], [[], end === "no" ? menu(1) : INFO]);
    await p.close(); // This resets it again.
    assert.deepEqual([b.saved(), b.address, b.sets()], ["none", INFO, ["o", "1", "o", "o"]]);
  }
});

test("a newer click before the reset after a claim skips it, unless that click failed", async () => {
  for (const [newer, result] of [[14, "skipped"], [-1, `finished ${BAD_CLICK}`], [-1, `failed ${BAD_CLICK}\n${RESET}`]]) {
    const { b, p, held } = await reserved("openPopup");
    assert.deepEqual(await p.say("check"), [CHECKED]);
    await b.click(newer, 1);
    assert.deepEqual(p.told(), ["lost replaced"]);
    const reset = result.startsWith("failed") && b.delay("setPopup");
    await held.ok();
    if (reset) await reset.no();
    assert.deepEqual(p.told(), [`reset ${result}`]);
    assert.deepEqual(b.sets(), newer === 14 ? ["o", "1", "2"] : ["o", "1", "o", "o"]);
    if (newer === 14) assert.equal((await b.popup()).offers(), true);
    else assert.deepEqual([b.saved(), b.badge], ["none", "!"]);
  }
});

// A choice that was clicked and reserved while the worker-start reset was still waiting.
const early = async () => {
  const b = await fresh();
  b.stop();
  const start = b.delay("setPopup");
  b.start();
  await settle();
  await b.click(12);
  const p = join(b, { address: menu(1) });
  assert.deepEqual(await p.say("load"), ["loaded true 1111"]);
  return { b, p, start };
};

test("a reply has the note as it's sent, and a reset's note is copied with its state", async () => {
  let { b, p, start } = await early();
  const tab = b.delay("tabs.get");
  await p.say("check");
  await start.no();
  assert.deepEqual(p.told(), []);
  await tab.ok();
  assert.deepEqual(p.told(), [`${CHECKED} ${RESET}`, `reset finished ${RESET}`]);

  ({ b, p, start } = await early()); // A skipped reset's note is empty, even if there's one for the newer choice.
  assert.deepEqual(await p.say("check"), [CHECKED]);
  await b.click(14);
  await start.no();
  assert.deepEqual([p.told(), b.badge, b.saved()], [["lost replaced", "reset skipped"], "!", "14 in 1, waiting"]);

  for (let wait = 0; wait < 20; wait++) { // A newer click at any point from the reset's failure can't empty its note.
    const { b, p } = await reserved();
    let click;
    b.fake.setPopup = () => {
      delete b.fake.setPopup;
      const failed = Promise.reject(new Error("fake"));
      (async () => { for (let i = 0; i < wait; i++) await null; click = b.click(14); })();
      return failed;
    };
    const told = await p.say("check");
    await click;
    assert.deepEqual(told.concat(p.told()).filter(text => text.startsWith("reset")), [`reset failed ${RESET}`]);
  }
});

test("openPopup timing out after a claim clears only its own choice, and never shows over a newer click", async () => {
  const slow = "FAILURE. Opening the popup took over 5 s. Nothing was moved. Stop and report.";
  for (const newer of [false, true]) {
    const { b, p, held } = await reserved("openPopup");
    assert.deepEqual(await p.say("check"), [CHECKED]);
    if (newer) await b.click(14);
    await b.advance(5000);
    assert.deepEqual(p.told(), newer ? ["lost replaced", "reset skipped"] : ["lost cleared", `reset finished ${slow}`]);
    assert.deepEqual([b.saved(), b.badge, b.address], newer ? ["14 in 1, waiting", "", menu(2)] : ["none", "!", INFO]);
    const before = seen(b);
    await held.ok();
    assert.deepEqual([p.told(), seen(b)], [[], before]);
    const note = newer ? "" : ` ${slow}`;
    assert.deepEqual(await p.say("check", "load"), [`checked false 0111${note}`, `loaded false 0111${note}`]);
    if (newer) assert.equal((await b.popup()).offers(), true);
  }
});

test("a restart-only port gets one reply, and can never reserve or claim, in any order", async () => {
  for (const options of [{}, { mode: "info" }, { loaded: -1 }]) {
    const b = await chosen(), p = join(b, options), before = seen(b);
    assert.deepEqual(await p.say("move", undefined, "restart", "restart", "load", "check", "restart", "move"), ["restart"]);
    assert.deepEqual(p.full, [{ type: "restart", restarted: options.loaded === -1, note: "" }]);
    b.force(p.link); // Even if it somehow held the choice, its messages would change nothing.
    assert.deepEqual(await p.say("check", "load"), []);
    vm.runInContext("choice.port = null", b.context);
    assert.deepEqual(seen(b), before);
    const other = join(b);
    assert.deepEqual(await other.say("load"), ["loaded true 1111"]);
    await p.close(); // This changes nothing.
    assert.equal(b.saved(), "12 in 1, reserved");
    assert.deepEqual(await other.say("check"), [CHECKED, "reset finished"]);
  }
  // The port is already restart-only as its reply is sent.
  const b = await chosen(), port = {}, got = [];
  const onMessage = { addListener: run => { port.message = run; } };
  b.worker.connect({ sender: { id: "spike", url: BASE + b.address }, onMessage, onDisconnect: { addListener() {} },
    postMessage: m => {
      got.push(m.type);
      if (got.length < 3) for (const type of ["restart", "load"]) port.message({ ...join(b).message(type) });
    } });
  port.message(join(b).message("restart"));
  await settle();
  assert.deepEqual([got, b.saved()], [["restart"], "12 in 1, waiting"]);
});

test("restart is ignored on a port that sent load or check, so it can't change or release its choice", async () => {
  const { b, p } = await reserved(), refusedLoad = join(b), refusedCheck = join(b), before = seen(b);
  assert.deepEqual(await p.say("restart"), []);
  assert.deepEqual(await refusedLoad.say("load", "restart"), ["loaded false 0111"]);
  assert.deepEqual(await refusedCheck.say("check", "restart"), ["checked false 0111"]);
  assert.deepEqual(seen(b), before);
  assert.deepEqual(await p.say("restart", "check", "restart"), [CHECKED, "reset finished"]);
  assert.equal(b.saved(), "12 in 1, claimed");
  assert.deepEqual(await p.say("restart"), []);
  await p.close();
  assert.equal(b.saved(), "none");
});

test("after a worker restart, a restart-only port can't bring back the old choice, and a failed reset still shows", async () => {
  for (const claim of [false, true]) {
    const { b, p } = await reserved();
    if (claim) await p.say("check");
    b.stop();
    const start = b.delay("setPopup");
    b.now = 1;
    const again = join(b, { address: menu(1) }); // This starts the new worker.
    assert.deepEqual(await again.say("restart", "load", "check"), ["restart"]);
    assert.deepEqual(again.full, [{ type: "restart", restarted: true, note: "" }]);
    assert.deepEqual([b.saved(), b.badge], ["none", ""]);
    await start.no(); // This is after the reply.
    assert.deepEqual([again.told(), b.saved(), b.badge], [[], "none", "!"]);
    assert.deepEqual(await join(b).say("restart"), [`restart ${RESET}`]);
    const before = seen(b), noId = join(b);
    for (const type of ["load", "check"]) noId.link.toWorker({ type, mode: "menu" });
    await settle();
    assert.deepEqual(noId.told(), [`loaded false 0110 ${RESET}`, `checked false 0110 ${RESET}`]);
    await again.close();
    assert.deepEqual(seen(b), before);
    assert.deepEqual(await join(b, { address: menu(1) }).say("check", "load"),
      [`checked false 0111 ${RESET}`, `loaded false 0111 ${RESET}`]);
  }
});

test("a lost message says replaced for any newer click, and cleared for every other way to lose a choice", async () => {
  const ways = {
    newer: ["replaced", null, ({ b }) => b.click(14)],
    invalid: ["replaced", null, ({ b }) => b.click(-1, 1)],
    "openPopup rejects": ["cleared", "openPopup", ({ held }) => held.no()],
    "openPopup sticks": ["cleared", "openPopup", ({ b }) => b.advance(5000)],
    "setPopup rejects": ["cleared", "setPopup", ({ held }) => held.no()],
    "setPopup sticks": ["cleared", "setPopup", ({ b }) => b.advance(5000)],
  };
  for (const [name, [reason, call, lose]] of Object.entries(ways)) for (const claim of [false, true]) {
    const all = await reserved(call), { b, p } = all;
    if (claim) await p.say("check");
    await lose(all);
    const lost = () => p.full.filter(({ type }) => type === "lost");
    assert.deepEqual(lost(), [{ type: "lost", reason }], name);
    await b.click(15);
    await p.close();
    assert.equal(lost().length, 1);
    assert.equal(b.saved(), "15 in 1, waiting");
  }
  for (const claim of [false, true]) { // A closing port can't be told, and a restart sends nothing.
    for (const stop of [false, true]) {
      const { b, p } = await reserved();
      if (claim) await p.say("check");
      p.told();
      if (stop) b.stop(); else await p.close();
      assert.deepEqual([b.saved(), p.told()], ["none", []]);
    }
  }
});

test("the popup works with this worker, and claims nothing without a click on Check", async () => {
  const b = await chosen(), p = await b.popup(), icon = await b.popup({}, INFO);
  assert.deepEqual([p.offers(), b.saved()], [true, "12 in 1, reserved"]);
  assert.match(icon.text("head"), /^NO TAB IS OFFERED\. From the toolbar icon: PASS/);
  await b.click(14);
  refused(p, /^This choice was replaced\. Nothing can be moved/);
  const next = await b.popup();
  assert.deepEqual([next.offers(), b.saved()], [true, "14 in 1, reserved"]);
  await next.close();
  assert.deepEqual([b.saved(), b.address], ["none", INFO]);
  for (const link of b.live) assert.deepEqual(link.sent, ["load"]);
  assert.equal(b.calls.filter(([name]) => name === "tabs.get").length, 0);
});

test("a popup claims only after a click on Check, and only once", async () => {
  const b = await chosen(), p = await b.popup(), icon = await b.popup({}, INFO), loser = await b.popup();
  const claims = () => b.calls.filter(([name]) => name === "tabs.get").length;
  await b.advance(60000);
  for (const popup of [icon, loser]) await popup.check(); // Its button is off, so this changes nothing.
  assert.deepEqual([p.offers(), icon.offers(), loser.offers(), b.saved(), claims()], [true, false, false, "12 in 1, reserved", 0]);
  await Promise.all([p.check(), p.check()]);
  await p.check();
  assert.deepEqual([p.offers(), b.saved(), claims()], [false, "12 in 1, claimed", 1]);
  assert.deepEqual(b.live.map(link => link.sent), [["load", "check"], ["load"], ["load"]]);
});

const ICON = "Wait 10 s, then check that the icon has no !. A ! is a FAILURE.";
const QUICK = "Wait 20 s, then check the icon. A ! is a FAILURE unless it meets every condition in step 6 (two quick clicks).";
const NOT_OPENED = "Opening the popup failed. Nothing was moved. FAILURE. Stop and report, unless this meets every "
  + "condition in step 6 (two quick clicks).";
const TRY = "Nothing was moved. Right-click the tab and try again.";
const NOT_HERE = "Nothing can be moved from this popup.";
const REFUSED_LOAD = `The worker didn't restart. ${NOT_HERE} ${TRY}\nAfter two quick clicks, or from the toolbar icon: `
  + `PASS. In the restart test: DOESN'T COUNT. Otherwise: FAILURE. ${QUICK}`;
const CHECKING = "Checking. If this lasts over 15 s, the run DOESN'T COUNT. Press Esc.";
const TAB = "TAB 2. Compare this with the tab you last right-clicked, counting the first tab as 1. PASS if it's that tab. "
  + "Any other tab is a FAILURE.";
const SAME = "Reset: finished, and the port stayed open for 5 s. Is the random number still the same? If so: PASS. If not: FAILURE.";
const WAIT = "Reset: no result yet. Wait up to 15 s.", NONE = "Reset: no result yet. DOESN'T COUNT.";
const SEE = "FAILURE. See above.", UNREAD = "FAILURE. THE TAB COULDN'T BE READ. Stop and report.";
const REPLACED = `This choice was replaced. ${NOT_HERE} ${QUICK}`, CLEARED = `This choice was cleared. ${ICON}`;
const LATE = "No reset result came within 15 s of Check. The run DOESN'T COUNT.";
const KEPT = "FAILURE. The worker restarted but kept a choice. Stop and report.";
const CLOSED = "FAILURE. The port closed before the 5 s wait ended. Stop and report.";
const EARLY = "The port closed before Check's reply. The run DOESN'T COUNT.";
const REFUSED = "FAILURE. The worker refused Check. Stop and report.";
const SENDER = "FAILURE. The sender or address is wrong. Stop and report. Nothing was moved.";

const loaded = { type: "loaded", ok: true, checks: { id: true, extension: true, noTab: true, address: true },
  restarted: false, note: "" };
const MESSAGES = { loaded, checked: { ...loaded, type: "checked", tab: "read", position: 2 },
  finished: { type: "reset", state: "finished", note: "" }, failed: { type: "reset", state: "failed", note: RESET },
  skipped: { type: "reset", state: "skipped", note: "" }, restart: { type: "restart", restarted: true, note: "" },
  replaced: { type: "lost", reason: "replaced" }, cleared: { type: "lost", reason: "cleared" } };
const but = (name, change) => ({ ...MESSAGES[name], ...change });
const without = (name, key, change) => but(name, { ok: false, checks: { ...loaded.checks, [key]: false }, ...change });
const RUN = ["loaded", "check", "checked", "finished", 5000];

// A popup whose worker says nothing, so it gets only the test's steps. A step is a name above, a whole message, a wait
// in ms, "check" for a click, or "close". play returns the head and the reset line.
const acted = async (steps, address) => {
  const b = await chosen(), p = await b.popup({}, address ?? b.address, true);
  b.hold = true;
  p.play = async (...more) => {
    for (const step of more) {
      if (typeof step === "number") await b.advance(step);
      else if (step === "check") await p.check();
      else if (step === "close") p.links.at(-1).popupGone();
      else p.links.at(-1).toPopup(MESSAGES[step] ?? step);
    }
    return [p.text("head"), p.text("reset")];
  };
  await p.play(...steps);
  return p;
};
const results = async (cases, address) => {
  for (const [steps, head, line = ""] of cases) {
    assert.deepEqual(await (await acted(steps, address)).play(), [head, line], JSON.stringify(steps));
  }
};

test("a slow full run shows each exact result when it's due, and a close after it changes only the port's text", async () => {
  const b = await fresh(), open = b.delay("openPopup");
  await b.click(12);
  const p = await b.popup(), tab = b.delay("tabs.get"), shown = () => [p.text("head"), p.text("reset")];
  assert.deepEqual(shown(), [CLICK, ""]);
  await p.check();
  await b.advance(4999);
  assert.deepEqual(shown(), [CHECKING, WAIT]);
  const reset = b.delay("setPopup");
  await tab.ok();
  assert.deepEqual(shown(), [TAB, WAIT]);
  await open.ok();
  await b.advance(4999);
  await reset.ok();
  await b.advance(4999);
  assert.deepEqual(shown(), [TAB, "Reset: finished. Wait 5 s."]);
  await b.advance(1);
  b.stop();
  await b.advance(60000);
  assert.deepEqual([...shown(), p.text("port")], [TAB, SAME, "Port: closed. Nothing here will update."]);
  assert.equal(p.text("rows"), "One-time id right: yes\nOur extension id right: yes\nNo sender.tab: yes\n"
    + "Exact address right: yes\nWorker started after the popup loaded: no\nTab position: 2");
});

test("each PASS condition can be missing or wrong alone, and then no PASS is ever drawn", async () => {
  const junk = [undefined, null, 0, {}, " ", "x"];
  const bad = { type: junk, ok: [...junk, false], restarted: [...junk, true], note: [...junk, "\n"], position: [...junk, -1, 1.5, "2"],
    tab: [...junk, "other window", "unread"], state: [...junk, "failed", "skipped"],
    checks: [...junk, ...Object.keys(loaded.checks).flatMap(key => [false, ...junk].map(x => ({ ...loaded.checks, [key]: x })))] };
  for (const name of ["loaded", "checked", "finished"]) for (const field of Object.keys(MESSAGES[name])) {
    for (const value of bad[field]) {
      const at = RUN.indexOf(name), p = await acted(RUN.slice(0, at));
      p.drawn.length = 0;
      const [head] = await p.play(but(name, { [field]: value }), ...RUN.slice(at + 1), 60000);
      assert.doesNotMatch(p.drawn.join("\n"), /PASS/, `${name} ${field} ${JSON.stringify(value)}`);
      if (value !== "skipped") assert.match(head, field === "note" && value === "x" ? /(^|\n)x$/ : /(^|\n)FAILURE/);
    }
  }
});

test("lost, a close or an unexpected message at any time leaves no PASS, and nothing later can bring one back", async () => {
  const lines = [0, 0, "no result yet", "no result yet", "finished", "finished, and the port stayed open for 5 s"];
  for (let at = 0; at <= RUN.length; at++) {
    const line = end => (lines[at] ? `Reset: ${lines[at]}. ${end}` : ""), late = "DOESN'T COUNT.";
    const unexpected = [null, { type: "move" }, but("replaced", { reason: "x" }), { get type() { throw new Error("fake"); } },
      ...["restart", ...RUN.slice(0, at).filter(x => MESSAGES[x])], ...(at < 2 ? ["checked", "finished"] : [])];
    const ends = [["replaced", `${REPLACED} ${TRY}`, late], ["cleared", `${CLEARED} The run DOESN'T COUNT. ${TRY}`, late],
      ...unexpected.map(message => [message, UNEXPECTED, SEE])];
    if (at !== 1 && at !== 5) {
      ends.push(["close", ...[[`The port closed. ${TRY}`, late], [], [`${EARLY} ${TRY}`, late], [CLOSED, SEE], [CLOSED, SEE]][at]]);
    }
    for (const [event, head, end] of ends) {
      const p = await acted(RUN.slice(0, at)), sent = p.links[0].sent.length, rows = p.text("rows");
      p.drawn.length = 0;
      assert.deepEqual(await p.play(event), [head, line(end)]);
      assert.deepEqual([p.offers(), p.text("rows")], [false, rows]);
      assert.equal((await p.play("replaced", "cleared", "check", "loaded", "checked", "restart", null, 60000, "close"))[0], head);
      await p.play(...RUN, "close", "check", 60000);
      assert.deepEqual([p.links.length, p.links[0].sent.length, p.text("rows"), p.text("port")],
        [1, sent, rows, "Port: closed. Nothing here will update."]);
      assert.doesNotMatch(p.drawn.join("\n"), /PASS/);
    }
  }
  const p = await acted([...RUN, "close"]);
  assert.deepEqual(await p.play(60000), [TAB, SAME]);
  assert.deepEqual(await p.play("replaced"), [`${REPLACED} ${TRY}`, `Reset: ${lines[5]}. DOESN'T COUNT.`]);
});

test("every failure and note stays, and only a reset that's due can add one after the end", async () => {
  const NOTE = "FAILURE. Note.", noted = name => but(name, { note: NOTE }), upTo = (n, ...more) => [...RUN.slice(0, n), ...more];
  const skipped = `Reset: skipped for a newer choice. DOESN'T COUNT. ${QUICK}`, failed = `Reset: failed. ${SEE}`;
  const after = `Reset: finished after this run ended.`, finished = `Reset: finished. ${SEE}`;
  assert.equal((await acted([noted("loaded")])).offers(), true);
  await results([
    [[noted("loaded")], NOTE],
    [[noted("loaded"), "check", 14999], `${CHECKING}\n${NOTE}`, `Reset: no result yet. ${SEE}`],
    [[noted("loaded"), "check", 15000], `${LATE}\n${NOTE}`, `Reset: no result yet. ${SEE}`],
    [[noted("loaded"), ...RUN.slice(1), "close"], `TAB 2.\n${NOTE}`, finished],
    [upTo(2, noted("checked"), "finished", 5000, "replaced"), `${REPLACED}\n${NOTE}`, finished],
    [upTo(3, noted("finished"), 5000), `TAB 2.\n${NOTE}`, finished],
    [upTo(3, "failed", 60000, "close"), `TAB 2.\n${RESET}`, failed],
    [upTo(2, noted("checked"), but("failed", { note: `${NOTE}\n${RESET}` }), "replaced"), `${REPLACED}\n${NOTE}\n${RESET}`, failed],
    [upTo(3, but("failed", { note: "" })), "TAB 2.\nFAILURE. The reset failed. Stop and report.", failed],
    [upTo(3, "skipped", 60000), `${REPLACED} ${TRY}`, skipped],
    [upTo(2, but("checked", { tab: "unread" }), "finished", 60000, "close"), UNREAD, finished],
    [upTo(2, but("checked", { tab: "unread" }), "close"), `${UNREAD}\n${CLOSED}`, `Reset: no result yet. ${SEE}`],
    [upTo(2, but("checked", { tab: "unread" }), 14999, "failed"), `${UNREAD}\n${RESET}`, failed],
    [upTo(2, but("checked", { tab: "unread" }), 15000), `${LATE}\n${UNREAD}`, `Reset: no result yet. ${SEE}`],
    [upTo(2, but("checked", { tab: "other window" })), "FAILURE. The tab isn't in the window it was clicked in. Stop and report.", `Reset: no result yet. ${SEE}`],
    [upTo(2, but("checked", { tab: "x" })), UNEXPECTED, `Reset: no result yet. ${SEE}`],
    [upTo(2, but("checked", { position: 0 }), "failed"), `${UNEXPECTED}\n${RESET}`, failed],
    [upTo(2, but("checked", { restarted: true })), `TAB 2.\n${KEPT}`, `Reset: no result yet. ${SEE}`],
    [[but("loaded", { restarted: true }), "check"], KEPT],
    [upTo(2, "failed", "failed"), `${RESET}\n${UNEXPECTED}`, `Reset: no result yet. ${SEE}`],
    [upTo(4, noted("finished")), `${NOTE}\n${UNEXPECTED}`, finished],
    // Only a reset that's due counts after the end, and only once.
    ...[["replaced", REPLACED, TRY], ["cleared", CLEARED, `The run DOESN'T COUNT. ${TRY}`], [15000, LATE, TRY]].flatMap(([end, head, rest]) => [
      [upTo(3, end, "failed", noted("failed")), `${head}\n${RESET}`, failed],
      [upTo(3, end, "finished", 60000, "failed", "close"), `${head} ${rest}`, `${after} DOESN'T COUNT.`],
      [upTo(3, end, noted("finished")), `${head}\n${NOTE}`, `${after} ${SEE}`],
      [upTo(3, end, "skipped", "failed"), `${head} ${rest}`, skipped],
      [upTo(3, end, noted("skipped")), `${head}\n${UNEXPECTED}`, `${skipped} ${SEE}`],
      [upTo(3, end, but("failed", { state: "x" })), `${head}\n${RESET}\n${UNEXPECTED}`, `Reset: no result yet. ${SEE}`],
      [upTo(4, "replaced", "failed"), `${REPLACED} ${TRY}`, "Reset: finished. DOESN'T COUNT."],
    ]),
    [upTo(2, 15000, noted("checked"), "failed"), `${LATE}\n${RESET}`, failed],
    [upTo(3, "close", "failed"), `${CLOSED}\n${RESET}`, failed],
    // The limits.
    [upTo(2, 14999), CHECKING, WAIT],
    [upTo(2, 15000, "checked"), `${LATE} ${TRY}`, NONE],
    [upTo(3, 14999), TAB, WAIT],
    [upTo(3, 15000), `${LATE} ${TRY}`, NONE],
    [upTo(2, 14998, "checked", 1, "finished", 4999), TAB, "Reset: finished. Wait 5 s."],
    [upTo(2, 14998, "checked", 1, "finished", 5000, 60000), TAB, SAME],
    [upTo(4, 4999, "close", 1), CLOSED, finished],
  ]);

  const { b, p: first } = await reserved(); // With the real worker, a newer click clears the note and badge.
  await first.close();
  await b.click(13);
  const p = await b.popup(), reset = b.delay("setPopup");
  await p.check();
  await reset.no();
  await b.click(14);
  assert.deepEqual([p.text("head"), p.text("reset"), b.badge], [`${REPLACED}\n${RESET}`, failed, ""]);
});

test("the restart-only port is opened once, after the first port closes, and only its reply can show a result", async () => {
  const asking = "Asking whether the worker restarted. If this lasts over 10 s, the run DOESN'T COUNT. Press Esc.";
  const pass = `THE WORKER RESTARTED. ${NOT_HERE} ${TRY}\nIn the restart test: PASS. Otherwise: DOESN'T COUNT. ${ICON}`;
  const ask = (...more) => ["loaded", "close", "check", ...more], late = `No answer came within 10 s. The run DOESN'T COUNT. ${TRY}`;
  await results([
    [ask(9999), asking], [ask(10000, "restart"), late], [ask(9999, "restart", 60000, "close", "cleared"), pass],
    [ask("close", "restart"), `The port closed before its reply. The run DOESN'T COUNT. ${TRY}`],
    [ask(but("restart", { restarted: false })),
      `The worker didn't restart. ${NOT_HERE} ${TRY}\nIn the restart test: DOESN'T COUNT. Otherwise: FAILURE.`],
    [ask(but("restart", { note: "x" })), "x"],
    ...[undefined, null, 1, "x"].map(restarted => [ask(but("restart", { restarted }), "restart"), UNEXPECTED]),
    ...[undefined, " "].map(note => [ask(but("restart", { note }), "restart"), UNEXPECTED]),
    ...["loaded", "checked", "finished", "replaced", but("restart", { type: "x" }), null].map(other => [ask(other, "restart"), UNEXPECTED]),
    [["loaded", "close", "replaced", "check"], `${REPLACED} ${TRY}`], // A late message, before the restart-only port.
  ]);
  const p = await acted(ask());
  for (const name of Object.keys(MESSAGES)) p.links[0].toPopup(MESSAGES[name]);
  p.links[0].popupGone();
  assert.deepEqual([p.text("head"), p.text("port"), p.text("rows")],
    [asking, "Port: closed. A new one is open, only to ask whether the worker restarted.", ""]);
  assert.deepEqual(await p.play("check", "restart", "check"), [pass, ""]);
  assert.deepEqual(p.links.map(link => link.sent), [["load"], ["restart"]]);
  assert.equal(p.text("rows"), "Worker started after the popup loaded: YES");

  const b = await chosen(), real = await b.popup(); // A worker-start reset that fails after the reply.
  b.stop();
  const start = b.delay("setPopup");
  b.slow = 1;
  await real.check();
  assert.deepEqual([real.text("head"), b.badge, b.saved()], [pass, "", "none"]);
  await start.no();
  assert.deepEqual([real.text("head"), b.badge], [pass, "!"]);

  const broken = await acted(["loaded"]); // The port has closed, but the popup doesn't know yet.
  broken.links[0].open = false;
  assert.deepEqual(await broken.play("check", "close", "check"), ["The port closed. The run DOESN'T COUNT. Click the toolbar icon.", NONE]);
  assert.equal(broken.links.length, 1);
  await b.click(14);
  const last = await b.popup();
  b.stop();
  b.noPort = true; // connect itself fails, for the restart-only port and then for a first one.
  await last.check();
  for (const popup of [last, await b.popup()]) {
    assert.deepEqual([popup.text("head"), popup.offers()], ["The port closed. The run DOESN'T COUNT. Click the toolbar icon.", false]);
  }
});

test("a refused load, a toolbar popup and a wrong sender show their exact results", async () => {
  const restarted = true, note = "x", also = "\nThe worker restarted too.";
  await results([
    [[without("loaded", "id")], REFUSED_LOAD],
    [[without("loaded", "id", { restarted }), "check"],
      `THE WORKER RESTARTED. ${NOT_HERE} ${TRY}\nFrom the toolbar icon: PASS. Otherwise: DOESN'T COUNT. ${ICON}`],
    ...[false, true].map(restarted => [[without("loaded", "id", { note, restarted })], note]),
    [["loaded", "check", without("checked", "id"), "failed"], REFUSED, `Reset: no result yet. ${SEE}`],
    [["loaded", "check", without("checked", "id", { restarted, note })], `x\n${REFUSED}${also}`, `Reset: no result yet. ${SEE}`],
    ...["extension", "noTab", "address"].flatMap(key => [[], ["loaded", "check"]].flatMap(first => {
      const name = first.length ? "checked" : "loaded", line = first.length ? `Reset: no result yet. ${SEE}` : "";
      return [[[...first, without(name, key), "check", "failed"], SENDER, line],
        [[...first, without(name, key, { restarted, note })], `x\n${SENDER}${also}`, line]];
    })),
  ]);
  const rows = (await acted(["loaded", "check", without("checked", "noTab")])).text("rows");
  assert.match(rows, /^One-time id right: yes\nOur extension id right: yes\nNo sender.tab: NO\nExact address right: yes\n/);
  const icon = change => [but("loaded", { ok: false, checks: { id: false, extension: true, noTab: true, address: false }, ...change }), "check"];
  const wrong = key => ({ checks: { id: false, extension: true, noTab: true, address: false, [key]: key === "id" || key === "address" } });
  await results([
    ...[false, true].map(restarted => [icon({ restarted }), `NO TAB IS OFFERED. From the toolbar icon: PASS. From the tab menu: FAILURE. ${ICON}`]),
    [icon({ note }), "NO TAB IS OFFERED.\nx"],
    [icon(wrong("extension")), SENDER], [icon({ ...wrong("noTab"), restarted, note }), `x\n${SENDER}${also}`],
    [icon(wrong("id")), UNEXPECTED], [icon(wrong("address")), UNEXPECTED], [["loaded"], UNEXPECTED],
    [["close", ...icon()], "The port closed. The run DOESN'T COUNT."],
  ], INFO);
});

test("a worker-start reset that fails before Check stays in both replies", async () => {
  const { b, p, start } = await early();
  await start.no();
  assert.deepEqual(await p.say("check"), [`${CHECKED} ${RESET}`, `reset finished ${RESET}`]);
  assert.equal(b.badge, "!");
});

test("a newer click while a claim's setPopup is running doesn't skip its reset, which has the current note", async () => {
  for (const note of ["", BAD_CLICK]) {
    const { b, p } = await reserved(), reset = b.delay("setPopup");
    assert.deepEqual(await p.say("check"), [CHECKED]);
    await b.click(note ? -1 : 14, 1);
    assert.deepEqual(p.told(), ["lost replaced"]);
    await reset.ok();
    assert.deepEqual(p.full.at(-1), { type: "reset", state: "finished", note });
  }
});
