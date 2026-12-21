const radians = Math.PI / 180;
const wrapDegrees = (degrees) => ((degrees + 540) % 360) - 180;

// Rotate the pointing axis (+Y for the top edge, -Z for the back) using
// the browser's intrinsic Z-X-Y orientation convention.
export function pointingAngles(alpha, beta, gamma = 0, grip = "remote") {
  const azimuth = alpha * radians;
  const elevation = beta * radians;
  let x = -Math.sin(azimuth) * Math.cos(elevation);
  let y = Math.cos(azimuth) * Math.cos(elevation);
  let z = Math.sin(elevation);
  if (grip === "upright") {
    const roll = gamma * radians;
    x = -Math.cos(azimuth) * Math.sin(roll) - Math.sin(azimuth) * Math.sin(elevation) * Math.cos(roll);
    y = -Math.sin(azimuth) * Math.sin(roll) + Math.cos(azimuth) * Math.sin(elevation) * Math.cos(roll);
    z = -Math.cos(elevation) * Math.cos(roll);
  }
  const horizontal = Math.hypot(x, y);
  if (horizontal < 0.2)
    return null;
  return {
    yaw: Math.atan2(-x, y) / radians,
    pitch: Math.atan2(z, horizontal) / radians
  };
}

export function bindMotionPointer({ send, isConnected, isPadActive, onStop }) {
  const toggle = document.getElementById("motion-toggle");
  const status = document.getElementById("motion-status");
  const speed = document.getElementById("motion-speed");
  const invertX = document.getElementById("motion-invert-x");
  const invertY = document.getElementById("motion-invert-y");
  const triggers = [...document.querySelectorAll('[name="motion-trigger"]')];
  const grips = [...document.querySelectorAll('[name="motion-grip"]')];
  const trigger = () => triggers.find((option) => option.checked).value;
  const grip = () => grips.find((option) => option.checked).value;
  const settingsKey = "couch-motion-settings";
  try {
    const saved = JSON.parse(localStorage.getItem(settingsKey));
    if (Number.isFinite(saved?.speed))
      speed.value = saved.speed;
    invertX.checked = saved?.invertX === true;
    invertY.checked = saved?.invertY === true;
    for (const option of [...triggers, ...grips])
      if (option.value === (option.name === "motion-trigger" ? saved?.trigger : saved?.grip))
        option.checked = true;
  } catch { /* The controls still work without saved settings. */ }

  for (const control of [speed, invertX, invertY, ...triggers, ...grips]) {
    control.addEventListener("change", () => {
      try {
        localStorage.setItem(settingsKey, JSON.stringify({
          speed: Number(speed.value), invertX: invertX.checked, invertY: invertY.checked, trigger: trigger(), grip: grip()
        }));
      } catch { /* Leave the current values in use. */ }
    });
  }
  let allowed = false;
  let active = false;
  let generation = 0;
  let lastSample = 0;
  let pausedUntil = 0;
  let previous;
  let filteredX = 0;
  let filteredY = 0;
  let remainderX = 0;
  let remainderY = 0;
  let frame = 0;
  let watchdog;
  let holdPointer = null;
  let pendingPermission = false;

  function pause(milliseconds = 140) {
    pausedUntil = performance.now() + milliseconds;
    cancelAnimationFrame(frame);
    frame = filteredX = filteredY = remainderX = remainderY = 0;
    previous = undefined;
  }

  function showStatus(message) {
    status.textContent = message;
    status.hidden = !message;
  }

  function stop(message = "") {
    generation++;
    const wasActive = active;
    active = false;
    const pointer = holdPointer;
    holdPointer = null;
    if (pointer !== null && toggle.hasPointerCapture(pointer))
      toggle.releasePointerCapture(pointer);
    window.removeEventListener("deviceorientation", receiveOrientation);
    clearInterval(watchdog);
    pause(0);
    toggle.classList.remove("is-held");
    toggle.setAttribute("aria-pressed", "false");
    if (wasActive)
      onStop();
    showStatus(message);
  }

  function start() {
    active = true;
    lastSample = performance.now();
    pause(180);
    window.addEventListener("deviceorientation", receiveOrientation);
    toggle.classList.add("is-held");
    toggle.setAttribute("aria-pressed", "true");
    showStatus(grip() === "upright" ? "Ενεργό · κράτα το κινητό όρθιο με την οθόνη προς εσένα."
      : "Ενεργό · δείξε προς το monitor με το πάνω μέρος του κινητού.");
    watchdog = setInterval(() => {
      if (performance.now() - lastSample > 1800)
        stop("Δεν έφτασαν δεδομένα κίνησης. Έλεγξε τους αισθητήρες και τις άδειες του browser.");
    }, 350);
  }

  function flush() {
    frame = 0;
    if (!active || isPadActive())
      return;
    const x = Math.max(-180, Math.min(180, Math.round(remainderX)));
    const y = Math.max(-180, Math.min(180, Math.round(remainderY)));
    remainderX -= Math.round(remainderX);
    remainderY -= Math.round(remainderY);
    if ((x || y) && !send({ type: "move", x, y }))
      stop("Περιμένω σύνδεση με το PC.");
  }

  function removeJitter(rate) {
    return Math.sign(rate) * Math.max(0, Math.abs(rate) - 1.2);
  }

  function receiveOrientation(event) {
    if (!active || !Number.isFinite(event.alpha) || !Number.isFinite(event.beta))
      return;
    const time = performance.now();
    lastSample = time;
    if (time < pausedUntil || isPadActive())
      return;
    const angles = pointingAngles(event.alpha, event.beta, event.gamma ?? 0, grip());
    if (!angles) {
      pause(0);
      return;
    }

    const base = previous;
    previous = { ...angles, time };
    if (!base)
      return;
    const elapsed = (time - base.time) / 1000;
    const dx = -wrapDegrees(angles.yaw - base.yaw);
    const dy = base.pitch - angles.pitch;
    // Drop discontinuities from a resumed sensor stream or a changed heading reference.
    if (elapsed < 0.004 || elapsed > 0.12 || Math.hypot(dx, dy) > 24) {
      if (elapsed < 0.004)
        previous = base;
      else
        filteredX = filteredY = 0;
      return;
    }

    const blend = 1 - Math.exp(-elapsed / 0.028);
    filteredX += (removeJitter(dx / elapsed) - filteredX) * blend;
    filteredY += (removeJitter(dy / elapsed) - filteredY) * blend;
    const angularSpeed = Math.hypot(filteredX, filteredY);
    const gain = Math.min(1.65, 0.72 + angularSpeed / 105);
    const scale = Number(speed.value) * gain * elapsed;
    remainderX += filteredX * scale * (invertX.checked ? -1 : 1);
    remainderY += filteredY * scale * (invertY.checked ? -1 : 1);
    if (!frame)
      frame = requestAnimationFrame(flush);
  }

  function canStart() {
    if (!isConnected()) {
      showStatus("Περιμένω σύνδεση με το PC.");
      return false;
    }
    if (!window.isSecureContext || !window.DeviceOrientationEvent) {
      showStatus("Ο browser δεν διαθέτει δεδομένα κίνησης σε αυτή τη σύνδεση.");
      return false;
    }
    return true;
  }

  async function permit(startAfterwards) {
    if (pendingPermission || !canStart())
      return;
    const attempt = ++generation;
    pendingPermission = true;
    try {
      if (!allowed && typeof DeviceOrientationEvent.requestPermission === "function" &&
          await DeviceOrientationEvent.requestPermission() !== "granted") {
        showStatus("Ο browser δεν έδωσε πρόσβαση στην κίνηση.");
        return;
      }
      allowed = true;
      if (generation === attempt && !document.hidden && isConnected()) {
        if (startAfterwards && trigger() === "toggle")
          start();
        else
          showStatus("Κράτα πατημένο το κουμπί για να κινήσεις τον κέρσορα.");
      }
    } catch {
      showStatus("Η πρόσβαση στους αισθητήρες δεν ενεργοποιήθηκε.");
    } finally {
      pendingPermission = false;
    }
  }

  function syncTrigger() {
    const hold = trigger() === "hold";
    toggle.textContent = hold ? "Κράτα για κίνηση" : "Ποντίκι με κίνηση";
    toggle.dataset.hold = String(hold);
  }

  toggle.addEventListener("click", () => {
    if (trigger() === "hold") {
      if (!allowed)
        permit(false);
    } else if (active) {
      stop();
    } else if (allowed && canStart()) {
      start();
    } else if (!allowed) {
      permit(true);
    }
  });

  toggle.addEventListener("pointerdown", (event) => {
    if (trigger() !== "hold" || active || event.button !== 0 || !canStart())
      return;
    // Chrome on Android typically exposes orientation without an explicit permission prompt.
    // Start immediately on the first press in that case.
    if (!allowed && typeof DeviceOrientationEvent.requestPermission !== "function")
      allowed = true;
    if (!allowed)
      return;
    event.preventDefault();
    holdPointer = event.pointerId;
    toggle.setPointerCapture(holdPointer);
    start();
  });
  for (const event of ["pointerup", "pointercancel", "lostpointercapture"])
    toggle.addEventListener(event, (event) => { if (holdPointer === event.pointerId) stop(); });
  toggle.addEventListener("keydown", (event) => {
    if (trigger() === "hold" && allowed && (event.key === " " || event.key === "Enter")) {
      event.preventDefault();
      if (!active && !event.repeat && canStart())
        start();
    }
  });
  toggle.addEventListener("keyup", (event) => {
    if (trigger() === "hold" && active && holdPointer === null && (event.key === " " || event.key === "Enter"))
      stop();
  });
  for (const option of triggers)
    option.addEventListener("change", () => { stop(); syncTrigger(); });
  for (const option of grips)
    option.addEventListener("change", () => { if (active) stop(); });
  syncTrigger();
  window.addEventListener("blur", () => { if (active) stop(); });
  return { stop, pause };
}

