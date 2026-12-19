import { bindMotionPointer } from "./motion.js";

const byId = (id) => document.getElementById(id);
const pairCode = byId("pair-code");
const fragment = location.hash.slice(1);
if (/^\d{8}$/.test(fragment)) {
  pairCode.value = fragment;
  history.replaceState(null, "", location.pathname + location.search);
}

let socket;
let heartbeat;
let reconnect;
let connectionReady = false;
let selectedTab = "remote";
let lastReply = 0;
const heldModifiers = new Set();
const runningRepeats = new Set();
const pad = byId("pad");
const fingers = new Map();
let gesture;
let frame = 0;
let deltaX = 0;
let deltaY = 0;
let dragging = false;
const motion = bindMotionPointer({
  send,
  isConnected: () => connectionReady,
  isPadActive: () => fingers.size > 0,
  onStop: () => setDragging(false)
});

function status(text, online = false) {
  byId("status").textContent = text;
  byId("status").classList.toggle("online", online);
}

function notice(text = "") {
  const element = byId("notice");
  element.textContent = text;
  element.hidden = !text;
}

function showPairing() {
  byId("pairing").hidden = false;
  byId("workspace").hidden = true;
  status("Αναμονή σύζευξης");
}

async function checkPairing() {
  try {
    const response = await fetch("/api/session");
    const session = await response.json();
    if (!session.paired) {
      showPairing();
      return;
    }
    byId("pairing").hidden = true;
    byId("workspace").hidden = false;
    connect();
  } catch {
    status("Εκτός σύνδεσης");
    scheduleReconnect();
  }
}

byId("pair-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  const button = event.currentTarget.querySelector("button");
  const error = byId("pair-error");
  error.textContent = "";
  button.disabled = true;
  try {
    const response = await fetch("/api/pair", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ code: pairCode.value })
    });
    if (response.ok) {
      pairCode.value = "";
      await checkPairing();
    } else {
      error.textContent = response.status === 401 ? "Ο κωδικός είναι λάθος." : "Ζήτησε νέο κωδικό από το PC.";
    }
  } catch {
    error.textContent = "Η επικοινωνία με το PC απέτυχε. Δοκίμασε ξανά.";
  } finally {
    button.disabled = false;
  }
});

function scheduleReconnect() {
  clearTimeout(reconnect);
  if (!document.hidden)
    reconnect = setTimeout(checkPairing, 1400);
}

function connect() {
  if (document.hidden || (socket && socket.readyState <= WebSocket.OPEN))
    return;
  status("Σύνδεση…");
  const next = new WebSocket("wss://" + location.host + "/control");
  socket = next;
  next.addEventListener("message", (event) => {
    if (next !== socket)
      return;
    if (event.data === "ready" || event.data === "pong")
      lastReply = Date.now();
    if (event.data === "ready") {
      connectionReady = true;
      status("Συνδεδεμένο", true);
      notice();
      loadMedia();
      loadMonitorTargets();
      clearInterval(heartbeat);
      heartbeat = setInterval(() => {
        if (Date.now() - lastReply > 5000) {
          next.close();
          return;
        }
        send({ type: "ping" });
      }, 1800);
    } else if (event.data === "input-error") {
      notice("Τα Windows δεν δέχτηκαν την εντολή στο ενεργό παράθυρο.");
    } else if (event.data === "display-missing") {
      notice("Η οθόνη αποσυνδέθηκε. Ενημερώνω τη διάταξη.");
      loadMonitorTargets();
    }
  });
  next.addEventListener("close", () => {
    if (next !== socket)
      return;
    connectionReady = false;
    clearInterval(heartbeat);
    resetControls();
    status("Εκτός σύνδεσης");
    scheduleReconnect();
  });
  next.addEventListener("error", () => next.close());
}

function send(command) {
  if (!connectionReady || socket?.readyState !== WebSocket.OPEN || socket.bufferedAmount > 8192)
    return false;
  socket.send(JSON.stringify(command));
  return true;
}

function runCommand(command) {
  if (!send(command))
    notice("Περιμένω σύνδεση με το PC.");
}

function resetControls() {
  dragging = false;
  motion.stop();
  cancelAnimationFrame(frame);
  frame = deltaX = deltaY = 0;
  fingers.clear();
  gesture = undefined;
  syncPad();
  for (const stop of runningRepeats)
    stop();
  heldModifiers.clear();
  document.querySelectorAll("[data-modifier]").forEach((button) => {
    button.classList.remove("is-held");
    button.setAttribute("aria-pressed", "false");
  });
}

function releaseControls() {
  if (!send({ type: "release" }) && connectionReady)
    socket?.close();
  resetControls();
}

function suspend() {
  clearTimeout(reconnect);
  releaseControls();
  socket?.close();
}

document.addEventListener("visibilitychange", () => {
  if (document.hidden)
    suspend();
  else
    checkPairing();
});
window.addEventListener("pagehide", suspend);
window.addEventListener("pageshow", (event) => { if (event.persisted) checkPairing(); });

document.querySelectorAll("[data-tab]").forEach((button) => {
  button.addEventListener("click", () => {
    const next = button.dataset.tab;
    if (selectedTab === next)
      return;
    releaseControls();
    notice();
    byId(selectedTab).hidden = true;
    byId(next).hidden = false;
    document.querySelector(`[data-tab="${selectedTab}"]`).setAttribute("aria-pressed", "false");
    button.setAttribute("aria-pressed", "true");
    selectedTab = next;
    if (next === "displays")
      loadDisplays();
    else if (next === "remote") {
      loadMedia();
      loadMonitorTargets();
    }
  });
});

function repeatButton(button, start, repeat, end) {
  let pointer = null;
  let delay;
  let interval;
  let activated = false;
  const stop = () => {
    clearTimeout(delay);
    clearInterval(interval);
    runningRepeats.delete(stop);
    if (activated)
      end?.();
    activated = false;
  };
  button.addEventListener("pointerdown", (event) => {
    if (pointer !== null || event.button !== 0)
      return;
    pointer = event.pointerId;
    button.setPointerCapture(pointer);
    activated = start();
    if (activated) {
      runningRepeats.add(stop);
      if (repeat) {
        delay = setTimeout(() => {
          repeat();
          interval = setInterval(repeat, 95);
        }, 330);
      }
    }
  });
  const finish = (event) => {
    if (pointer !== event.pointerId)
      return;
    pointer = null;
    stop();
  };
  button.addEventListener("pointerup", finish);
  button.addEventListener("pointercancel", finish);
  button.addEventListener("lostpointercapture", finish);
  button.addEventListener("click", (event) => {
    if (event.detail === 0 && start())
      end?.();
  });
}

let readingMedia = false;
let refreshMedia;

async function loadMedia() {
  if (readingMedia || !connectionReady || selectedTab !== "remote" || document.hidden)
    return;
  readingMedia = true;
  try {
    const response = await fetch("/api/media");
    if (!response.ok)
      return;
    const player = await response.json();
    const source = byId("media-source");
    if (source.textContent !== player.label)
      source.textContent = player.label;
    byId("media-scope").hidden = !player.background;
    const seek = player.navigation === "seek";
    updateMediaButton("back", seek ? "↶" : "⏮", seek ? "−10 δευτ." : "Προηγούμενο", player.back);
    updateMediaButton("forward", seek ? "↷" : "⏭", seek ? "+10 δευτ." : "Επόμενο", player.forward);
    updateMediaButton("playPause", player.playing === true ? "Ⅱ" : player.playing === false ? "▶" : "▶ Ⅱ",
      player.playing === true ? "Παύση" : player.playing === false ? "Αναπαραγωγή" : "Play / Pause", true);
    document.querySelector('[data-media="fullscreen"]').disabled = !player.fullscreen;
  } catch {
    // The working media controls continue to follow Windows if status is unavailable.
  } finally {
    readingMedia = false;
  }
}

function updateMediaButton(action, icon, label, enabled) {
  const button = document.querySelector(`[data-media="${action}"]`);
  button.querySelector("b").textContent = icon;
  button.querySelector("span").textContent = label;
  button.disabled = !enabled;
}

setInterval(loadMedia, 2400);

document.querySelectorAll("[data-media]").forEach((button) => {
  const action = button.dataset.media;
  const command = { type: "media", action };
  if ("repeat" in button.dataset) {
    repeatButton(button, () => {
      const sent = send(command);
      if (!sent) notice("Περιμένω σύνδεση με το PC.");
      return sent;
    }, () => send(command));
  } else {
    button.addEventListener("click", () => {
      runCommand(command);
      clearTimeout(refreshMedia);
      refreshMedia = setTimeout(loadMedia, 280);
    });
  }
});
document.querySelectorAll("[data-mouse]").forEach((button) => {
  button.addEventListener("pointerdown", () => motion.pause());
  button.addEventListener("click", () => runCommand({ type: button.dataset.mouse }));
});

function setDragging(next) {
  if (dragging === next)
    return;
  if (send({ type: next ? "dragStart" : "dragEnd" })) {
    dragging = next;
    syncPad();
  } else if (dragging) {
    dragging = false;
    syncPad();
    socket?.close();
  } else {
    notice("Περιμένω σύνδεση με το PC.");
  }
}

byId("drag").addEventListener("pointerdown", () => motion.pause());
byId("drag").addEventListener("click", () => setDragging(!dragging));

let readingTargets = false;
let monitorSignature = "";

async function loadMonitorTargets() {
  if (readingTargets || !connectionReady || selectedTab !== "remote" || document.hidden)
    return;
  readingTargets = true;
  try {
    const response = await fetch("/api/displays/layout");
    if (!response.ok)
      return;
    const monitors = await response.json();
    const signature = JSON.stringify(monitors);
    if (signature === monitorSignature)
      return;
    monitorSignature = signature;
    byId("monitor-jump").hidden = monitors.length < 2;
    const buttons = byId("monitor-buttons");
    buttons.replaceChildren();
    for (const display of monitors) {
      const button = document.createElement("button");
      button.type = "button";
      button.textContent = display.number;
      button.title = display.name;
      button.setAttribute("aria-label", `Οθόνη ${display.number}, ${display.name}`);
      button.addEventListener("click", () => {
        motion.pause(260);
        if (send({ type: "displayJump", displayId: display.id })) {
          dragging = false;
          syncPad();
        } else {
          notice("Περιμένω σύνδεση με το PC.");
        }
      });
      buttons.append(button);
    }
  } catch {
    // Keep the last layout when the network is temporarily unavailable.
  } finally {
    readingTargets = false;
  }
}

setInterval(loadMonitorTargets, 4500);

function syncPad() {
  pad.classList.toggle("active", fingers.size > 0 || dragging);
  byId("drag").classList.toggle("is-held", dragging);
  byId("drag").setAttribute("aria-pressed", String(dragging));
}

function flushMovement() {
  cancelAnimationFrame(frame);
  frame = 0;
  const x = Math.max(-240, Math.min(240, Math.round(deltaX)));
  const y = Math.max(-240, Math.min(240, Math.round(deltaY)));
  deltaX -= Math.round(deltaX);
  deltaY -= Math.round(deltaY);
  if (x || y)
    send({ type: "move", x, y });
}

pad.addEventListener("contextmenu", (event) => event.preventDefault());
pad.addEventListener("pointerdown", (event) => {
  if (event.button !== 0 || !connectionReady)
    return;
  event.preventDefault();
  motion.pause();
  pad.setPointerCapture(event.pointerId);
  fingers.set(event.pointerId, { x: event.clientX, y: event.clientY });
  if (fingers.size === 1)
    gesture = { start: performance.now(), distance: 0, multi: false, scroll: 0 };
  else if (gesture)
    gesture.multi = true;
  syncPad();
});

pad.addEventListener("pointermove", (event) => {
  const previous = fingers.get(event.pointerId);
  if (!previous || !gesture)
    return;
  const dx = event.clientX - previous.x;
  const dy = event.clientY - previous.y;
  fingers.set(event.pointerId, { x: event.clientX, y: event.clientY });
  gesture.distance += Math.hypot(dx, dy);
  if (fingers.size >= 2 && !dragging) {
    gesture.scroll += dy / fingers.size;
    const steps = Math.trunc(gesture.scroll / 19);
    if (steps) {
      const ticks = Math.max(-4, Math.min(4, steps));
      gesture.scroll -= steps * 19;
      send({ type: "scroll", amount: 120 * ticks });
    }
  } else if (fingers.size === 1 && (!gesture.multi || dragging)) {
    const speed = 1.05 + Math.min(Math.hypot(dx, dy) * 0.035, 1.1);
    deltaX += dx * speed;
    deltaY += dy * speed;
    if (!frame)
      frame = requestAnimationFrame(flushMovement);
  }
});

function finishTouch(event) {
  if (!fingers.delete(event.pointerId))
    return;
  if (event.type !== "pointerup" && gesture)
    gesture.multi = true;
  if (!fingers.size) {
    motion.pause();
    flushMovement();
    if (gesture && !gesture.multi && !dragging && gesture.distance < 7 && performance.now() - gesture.start < 330)
      send({ type: "click" });
    if (event.type === "pointercancel" && dragging)
      releaseControls();
    gesture = undefined;
    deltaX = deltaY = 0;
  }
  syncPad();
}
["pointerup", "pointercancel", "lostpointercapture"].forEach((type) => pad.addEventListener(type, finishTouch));

const keyRows = [
  [["Esc", 27], ...Array.from({ length: 12 }, (_, i) => [`F${i + 1}`, 112 + i])],
  [["`", 192], ...[..."1234567890"].map((char) => [char, char.charCodeAt(0)]), ["−", 189], ["=", 187]],
  [["Tab", 9], ...[..."QWERTYUIOP"].map((char) => [char, char.charCodeAt(0)]), ["[", 219], ["]", 221]],
  [["Caps", 20], ...[..."ASDFGHJKL"].map((char) => [char, char.charCodeAt(0)]), [";", 186], ["'", 222]],
  [["Shift", 160, true], ...[..."ZXCVBNM"].map((char) => [char, char.charCodeAt(0)]), [",", 188], [".", 190], ["/", 191]],
  [["Ctrl", 162, true], ["Win", 91, true], ["Alt", 164, true], ["Space", 32], ["AltGr", 165, true], ["Enter", 13], ["⌫", 8]],
  [["Ins", 45], ["Del", 46], ["Home", 36], ["End", 35], ["PgUp", 33], ["PgDn", 34]],
  [["←", 37], ["↑", 38], ["↓", 40], ["→", 39]]
];
const extraRows = [
  [["Num", 144], ["÷", 111], ["×", 106], ["−", 109]],
  [["7", 103], ["8", 104], ["9", 105], ["+", 107]],
  [["4", 100], ["5", 101], ["6", 102], ["1", 97], ["2", 98], ["3", 99], ["0", 96], [".", 110]],
  [["Print", 44], ["Scroll", 145], ["Pause", 19], ["Menu", 93], ["\\", 220], ["<>", 226]]
];
const keyNames = { 8: "Backspace", 37: "Αριστερά", 38: "Πάνω", 39: "Δεξιά", 40: "Κάτω" };

function renderKeys(container, rows) {
  for (const values of rows) {
    const row = document.createElement("div");
    row.className = "key-row";
    for (const [label, key, modifier] of values) {
      const button = document.createElement("button");
      button.type = "button";
      button.textContent = label;
      if (keyNames[key])
        button.setAttribute("aria-label", keyNames[key]);
      if (key === 32)
        button.classList.add("wide-key");
      if (modifier) {
        button.dataset.modifier = String(key);
        button.setAttribute("aria-pressed", "false");
        button.addEventListener("click", () => {
          const held = heldModifiers.has(key);
          if (!send({ type: held ? "keyUp" : "keyDown", key })) {
            releaseControls();
            notice("Περιμένω σύνδεση με το PC.");
            return;
          }
          if (held) heldModifiers.delete(key);
          else heldModifiers.add(key);
          button.classList.toggle("is-held", !held);
          button.setAttribute("aria-pressed", String(!held));
        });
      } else {
        const keyDown = () => send({ type: "keyDown", key });
        repeatButton(button, () => {
          const sent = keyDown();
          if (!sent) notice("Περιμένω σύνδεση με το PC.");
          return sent;
        }, keyDown, () => {
          if (!send({ type: "keyUp", key }) && connectionReady)
            socket?.close();
        });
      }
      row.append(button);
    }
    container.append(row);
  }
}

renderKeys(byId("key-grid"), keyRows);
renderKeys(byId("numpad"), extraRows);
byId("release").addEventListener("click", releaseControls);
byId("text-form").addEventListener("submit", (event) => {
  event.preventDefault();
  const entry = byId("text-input");
  if (!entry.value)
    return;
  releaseControls();
  if (send({ type: "text", text: entry.value })) {
    entry.value = "";
    entry.blur();
  } else {
    notice("Περιμένω σύνδεση με το PC.");
  }
});

let displaySignature = "";
let loadingDisplays = false;
let writingBrightness = false;

async function loadDisplays() {
  if (loadingDisplays || writingBrightness || selectedTab !== "displays" || document.hidden)
    return;
  loadingDisplays = true;
  try {
    const response = await fetch("/api/displays");
    if (response.status === 401) {
      checkPairing();
      return;
    }
    if (!response.ok)
      throw new Error("display read");
    const displays = await response.json();
    if (!writingBrightness && !byId("display-list").querySelector("input:active")) {
      const signature = JSON.stringify(displays);
      if (signature !== displaySignature) {
        displaySignature = signature;
        renderDisplays(displays);
      }
    }
  } catch {
    notice("Δεν ήταν δυνατή η ανάγνωση των οθονών.");
  } finally {
    loadingDisplays = false;
  }
}

function renderDisplays(displays) {
  const list = byId("display-list");
  list.replaceChildren();
  byId("reset-dimming").hidden = !displays.some((display) => display.dimming < 100);
  const adjustable = displays.filter((display) => display.brightness !== null);
  if (adjustable.length > 1) {
    const midpoint = Math.round(adjustable.reduce((sum, display) => sum + display.brightness, 0) / adjustable.length);
    const mixed = adjustable.some((display) => display.brightness !== midpoint);
    list.append(displayCard({ id: "all", name: "Όλες οι συμβατές οθόνες", brightness: midpoint }, mixed));
  }
  for (const display of displays)
    list.append(displayCard(display));
  if (!displays.length)
    list.textContent = "Δεν βρέθηκαν ενεργές οθόνες.";
}

function displayCard(display, mixed = false) {
  const card = document.createElement("article");
  card.className = "display-card";
  const header = document.createElement("div");
  header.className = "display-name";
  if (display.number) {
    const number = document.createElement("span");
    number.className = "display-number";
    number.textContent = String(display.number);
    header.append(number);
  }
  const title = document.createElement("strong");
  title.textContent = display.name;
  header.append(title);
  if (display.primary) {
    const primary = document.createElement("small");
    primary.textContent = "Κύρια";
    header.append(primary);
  }
  card.append(header);
  const software = display.brightness === null;
  if (software) {
    const message = document.createElement("p");
    message.textContent = "Σκίαση λογισμικού · 100% χωρίς σκίαση";
    card.append(message);
    card.append(brightnessSlider(display, display.dimming, true, false));
    return card;
  }
  card.append(brightnessSlider(display, display.brightness, false, mixed));
  return card;
}

function brightnessSlider(display, level, software, mixed) {
  const label = document.createElement("label");
  label.className = "brightness";
  const slider = document.createElement("input");
  slider.type = "range";
  slider.min = software ? "25" : "0";
  slider.max = "100";
  slider.value = String(level);
  slider.dataset.brightness = software ? "software" : "hardware";
  slider.setAttribute("aria-label", `${software ? "Σκίαση λογισμικού" : "Φωτεινότητα"}: ${display.name}`);
  const output = document.createElement("output");
  output.textContent = mixed ? "—" : `${slider.value}%`;
  slider.addEventListener("input", () => { output.textContent = `${slider.value}%`; });
  slider.addEventListener("change", () => setBrightness(display.id, Number(slider.value), software));
  label.append(slider, output);
  return label;
}

async function setBrightness(id, level, software) {
  if (writingBrightness)
    return;
  writingBrightness = true;
  const sliders = [...byId("display-list").querySelectorAll("input")];
  sliders.forEach((slider) => { slider.disabled = true; });
  try {
    const response = await fetch(software ? "/api/displays/dimming" : "/api/displays/brightness", {
      method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ id, level })
    });
    if (!response.ok)
      throw new Error("brightness write");
    if (software)
      notice();
    else {
      const result = await response.json();
      const expected = id === "all" ? sliders.filter((slider) => slider.dataset.brightness === "hardware").length - 1 : 1;
      notice(result.changed < expected ? "Ορισμένες οθόνες δεν δέχτηκαν τη ρύθμιση φωτεινότητας." : "");
    }
  } catch {
    notice("Η αλλαγή φωτεινότητας απέτυχε.");
  } finally {
    sliders.forEach((slider) => { slider.disabled = false; });
    displaySignature = "";
    writingBrightness = false;
    loadDisplays();
  }
}

byId("reset-dimming").addEventListener("click", async () => {
  if (writingBrightness)
    return;
  writingBrightness = true;
  try {
    const response = await fetch("/api/displays/dimming/reset", { method: "POST" });
    if (!response.ok)
      throw new Error("reset dimming");
    notice();
  } catch {
    notice("Η κατάργηση της σκίασης απέτυχε.");
  } finally {
    displaySignature = "";
    writingBrightness = false;
    loadDisplays();
  }
});

byId("identify").addEventListener("click", async () => {
  try {
    const response = await fetch("/api/displays/identify", { method: "POST" });
    if (!response.ok)
      throw new Error("identify");
  } catch {
    notice("Η αναγνώριση οθονών απέτυχε.");
  }
});

setInterval(loadDisplays, 4000);
checkPairing();
