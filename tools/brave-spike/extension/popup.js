"use strict";
const loaded = Date.now();
const menu = /^\?mode=menu&choice=([0-9a-f-]{36})$/.exec(location.search);
const mode = menu ? "menu" : location.search === "?mode=info" ? "info" : "unknown";
const id = menu?.[1];
const part = name => document.getElementById(name);
const button = part("check");
const show = (name, text) => { part(name).textContent = text; };
const TRY_AGAIN = "Nothing was moved. Right-click the tab and try again.";
const NOT_HERE = "Nothing can be moved from this popup.";
const ICON = "Wait 10 s, then check that the icon has no !. A ! is a FAILURE.";
const QUICK = "Wait 20 s, then check the icon. A ! is a FAILURE unless it meets every condition in step 6 "
  + "(two quick clicks).";
const NO_PORT = "The port closed. The run DOESN'T COUNT. Click the toolbar icon.";
const UNEXPECTED = "FAILURE. The worker sent something unexpected. Stop and report.";
const KEPT = "FAILURE. The worker restarted but kept a choice. Stop and report.";
const CHECKS = [["id", "One-time id right"], ["extension", "Our extension id right"], ["noTab", "No sender.tab"],
  ["address", "Exact address right"]];

const told = []; // Every failure and note this popup gets. Nothing is ever removed.
// [fixed text, replaceable text]. Any failure hides the replaceable text, so PASS and TRY_AGAIN go only there.
let head = ["", ""], line = null;
let port, portOpen = false, timer;
let stage = "load"; // Then ready. Then either asking, or sent, checked, waiting (for 5 s) and done.
let over = false; // The first end is final. After it, only a reset result that's still due can add a failure.
let due = false; // Check was sent, and its reset result hasn't come.

function draw() {
  const failed = told.length > 0;
  show("head", failed ? [head[0], ...told].filter(Boolean).join("\n") : head.join(" ").trim());
  if (line) show("reset", `Reset: ${line[0]} ${failed ? "FAILURE. See above." : line[1]}`.trim());
}

// Always called before showing anything else from the same message, so a PASS is never drawn first.
function fail(...reasons) {
  for (const reason of reasons) if (reason && !told.includes(reason)) told.push(reason);
  if (told.length) draw();
}

function setHead(fixed, replaceable = "") {
  head = [fixed, replaceable];
  draw();
}

function setLine(fixed, replaceable = "") {
  line = [fixed, replaceable];
  draw();
}

function end(fixed, replaceable) {
  if (over) return;
  over = true;
  clearTimeout(timer);
  button.disabled = true;
  if (line) line[1] = "DOESN'T COUNT.";
  setHead(fixed, replaceable);
}

// The message listener turns this error, and any other, into a failure.
function expect(good) {
  if (!good) throw new Error("Unexpected");
}

function takeNote(note) {
  expect(note === "" || note.trim());
  fail(...note.split("\n"));
}

const restartRow = restarted => `Worker started after the popup loaded: ${restarted ? "YES" : "no"}`;
const alsoRestarted = restarted => (restarted ? "The worker restarted too." : "");

function validate({ ok, checks, restarted }) {
  const values = CHECKS.map(([key]) => checks[key]);
  expect([ok, restarted, ...values].every(value => typeof value === "boolean") && ok === values.every(Boolean));
}

function showRows({ checks, restarted }, ...more) {
  const rows = CHECKS.map(([key, name]) => `${name}: ${checks[key] ? "yes" : "NO"}`);
  show("rows", [...rows, restartRow(restarted), ...more].join("\n"));
}

// Ends and returns true if the sender or its address is wrong. The toolbar's address has no choice to check.
function badSender({ checks, restarted }) {
  if (checks.extension && checks.noTab && (checks.address || mode === "info")) return false;
  fail("FAILURE. The sender or address is wrong. Stop and report. Nothing was moved.", alsoRestarted(restarted));
  end("");
  return true;
}

// All of it is replaceable, so if there's a note, only the note shows.
function endWithoutChoice(restarted, result) {
  end("", `${restarted ? "THE WORKER RESTARTED." : "The worker didn't restart."} ${NOT_HERE} ${TRY_AGAIN}\n${result}`);
}

function showLoaded(message) {
  takeNote(message.note);
  expect(stage === "load");
  validate(message);
  const { ok, checks, restarted } = message;
  if (mode === "info") {
    expect(!checks.id && !checks.address);
    if (!badSender(message)) end("NO TAB IS OFFERED.", `From the toolbar icon: PASS. From the tab menu: FAILURE. ${ICON}`);
  } else if (!ok) {
    showRows(message);
    if (badSender(message)) return;
    endWithoutChoice(restarted, restarted ? `From the toolbar icon: PASS. Otherwise: DOESN'T COUNT. ${ICON}`
      : "After two quick clicks, or from the toolbar icon: PASS. In the restart test: DOESN'T COUNT. Otherwise: FAILURE. "
        + QUICK);
  } else if (restarted) {
    fail(KEPT);
    end("");
  } else {
    stage = "ready";
    button.hidden = false;
    setHead("", "Click Check. In the restart test, wait 45 s first.");
  }
}

function showChecked(message) {
  takeNote(message.note);
  expect(stage === "sent");
  validate(message);
  const { ok, restarted, tab, position } = message;
  due = ok; // Only a successful Check is followed by a reset result.
  showRows(message);
  if (badSender(message)) return;
  if (!ok) {
    fail("FAILURE. The worker refused Check. Stop and report.", alsoRestarted(restarted));
    return end("");
  }
  stage = "checked"; // A failed result still needs the reset result, within the 15 s limit.
  if (restarted) fail(KEPT);
  if (tab === "read") {
    expect(Number.isSafeInteger(position) && position > 0);
    showRows(message, `Tab position: ${position}`);
    return setHead(`TAB ${position}.`, "Compare this with the tab you last right-clicked, counting the first tab as 1. "
      + "PASS if it's that tab. Any other tab is a FAILURE.");
  }
  expect(tab === "other window" || tab === "unread");
  fail(tab === "unread" ? "FAILURE. THE TAB COULDN'T BE READ. Stop and report."
    : "FAILURE. The tab isn't in the window it was clicked in. Stop and report.");
  setHead("");
}

function showReset({ state, note }) {
  const expected = over || stage === "checked"; // After the end, receive lets in only one that's due.
  due = false;
  if (state !== "skipped") takeNote(note); // A skipped reset must never show a newer click's note.
  expect(expected);
  if (state === "skipped") {
    showLost("replaced"); // This changes nothing if the run is already over.
    setLine(`skipped for a newer choice. DOESN'T COUNT. ${QUICK}`);
    return expect(note === "");
  }
  clearTimeout(timer);
  if (state === "failed") {
    stage = "done";
    if (!note) fail("FAILURE. The reset failed. Stop and report.");
    return setLine("failed.");
  }
  expect(state === "finished");
  if (over) return setLine("finished after this run ended.", "DOESN'T COUNT.");
  stage = told.length ? "done" : "waiting";
  setLine("finished.", "Wait 5 s.");
  if (stage === "done") return;
  timer = setTimeout(() => {
    stage = "done";
    setLine("finished, and the port stayed open for 5 s.",
      "Is the random number still the same? If so: PASS. If not: FAILURE.");
  }, 5000);
}

// Either reason can come with a failure that only the badge shows.
function showLost(reason) {
  expect(stage !== "asking" && (reason === "replaced" || reason === "cleared"));
  if (reason === "replaced") end(`This choice was replaced. ${NOT_HERE} ${QUICK}`, TRY_AGAIN);
  else end(`This choice was cleared. ${ICON}`, `The run DOESN'T COUNT. ${TRY_AGAIN}`);
}

function showRestart({ restarted, note }) {
  takeNote(note);
  expect(stage === "asking" && typeof restarted === "boolean");
  show("rows", restartRow(restarted));
  endWithoutChoice(restarted, restarted ? `In the restart test: PASS. Otherwise: DOESN'T COUNT. ${ICON}`
    : "In the restart test: DOESN'T COUNT. Otherwise: FAILURE.");
}

function receive(message) {
  const type = message?.type;
  if (over && !(due && type === "reset")) return;
  if (type === "loaded") return showLoaded(message);
  if (type === "checked") return showChecked(message);
  if (type === "reset") return showReset(message);
  if (type === "lost") return showLost(message.reason);
  expect(type === "restart");
  showRestart(message);
}

function closed() {
  portOpen = false;
  const canAsk = !over && stage === "ready"; // Check stays on, so it can ask whether the worker restarted.
  show("port", `Port: closed. ${canAsk ? "Check can now only ask whether the worker restarted." : "Nothing here will update."}`);
  if (stage === "load") end("The port closed.", mode === "menu" ? TRY_AGAIN : "The run DOESN'T COUNT.");
  if (stage === "sent") end("The port closed before Check's reply. The run DOESN'T COUNT.", TRY_AGAIN);
  if (stage === "asking") end("The port closed before its reply. The run DOESN'T COUNT.", TRY_AGAIN);
  if (over || (stage !== "checked" && stage !== "waiting")) return;
  fail("FAILURE. The port closed before the 5 s wait ended. Stop and report.");
  end("");
}

// Opens the first port, or the only other one, and sends its first message. The first port's events are ignored once
// the other one is open.
function connect(type) {
  try {
    const mine = port = chrome.runtime.connect();
    portOpen = true;
    show("port", stage === "asking" ? "Port: closed. A new one is open, only to ask whether the worker restarted."
      : "Port: open");
    mine.onMessage.addListener(message => {
      if (mine !== port) return;
      try { receive(message); } catch {
        fail(UNEXPECTED);
        end("");
      }
    });
    mine.onDisconnect.addListener(() => { if (mine === port) closed(); });
  } catch { return end(NO_PORT); }
  post(type);
}

function post(type) {
  try { port.postMessage({ type, mode, id, loaded }); } catch { end(NO_PORT); }
}

button.onclick = () => {
  if (over || stage !== "ready") return;
  button.disabled = true;
  if (portOpen) {
    stage = "sent";
    due = true;
    timer = setTimeout(() => end("No reset result came within 15 s of Check. The run DOESN'T COUNT.", TRY_AGAIN), 15000);
    setLine("no result yet.", "Wait up to 15 s.");
    setHead("Checking. If this lasts over 15 s, the run DOESN'T COUNT. Press Esc.");
    return post("check");
  }
  stage = "asking"; // The choice is lost, and the worker ignores everything after this port's question.
  timer = setTimeout(() => end("No answer came within 10 s. The run DOESN'T COUNT.", TRY_AGAIN), 10000);
  setHead("Asking whether the worker restarted. If this lasts over 10 s, the run DOESN'T COUNT. Press Esc.");
  connect("restart");
};

show("number", String(100000 + Math.floor(Math.random() * 900000)));
connect("load");
