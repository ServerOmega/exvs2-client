// [2026-12-16 partner store] Play together across homes: Route Battle with a friend on another LM, or Find a Partner.
(() => {
  const root = document.getElementById("partner-root");
  if (!root) return;
  root.innerHTML = '<section class="card"><h2>Play together (Route Battle)</h2>'
    + '<p class="muted">Team up with a friend who plays at another home. Both of you press Play together within 30 seconds, then pick Route Battle and choose your partner in the store.</p>'
    + '<p><label>Friend ID <input id="partner-id" inputmode="numeric" autocomplete="off" size="12"></label> '
    + '<button type="button" id="partner-go">Play together</button> '
    + '<button type="button" id="partner-find">Find a Partner</button> '
    + '<button type="button" id="partner-stop" hidden>Stop</button></p>'
    + '<p id="partner-status" class="muted" aria-live="polite"></p></section>';
  const id = document.getElementById("partner-id"), go = document.getElementById("partner-go"), find = document.getElementById("partner-find"),
    stop = document.getElementById("partner-stop"), status = document.getElementById("partner-status");
  let timer = 0;
  function show(v) {
    if (!v) return;
    status.textContent = v.message || "";
    const busy = v.state === "asking" || v.state === "joining", on = busy || v.state === "paired";
    go.disabled = find.disabled = busy;
    stop.hidden = !on;
    status.className = v.state === "error" ? "banner warn" : "muted";
    clearTimeout(timer);
    if (busy) timer = setTimeout(poll, 1000);
  }
  async function poll() { try { show(await api("/api/card/partner")); } catch (e) { } }
  async function start(partner) {
    try { show(await api("/api/card/partner/start", { partner })); } catch (e) { banner(e.message || String(e), "warn"); }
  }
  go.addEventListener("click", () => {
    const n = Number((id.value || "").trim());
    if (!Number.isInteger(n) || n <= 0) { banner("Type your friend's Friend ID (numbers only).", "warn"); return; }
    start(n);
  });
  find.addEventListener("click", () => start(0));
  stop.addEventListener("click", async () => { try { show(await api("/api/card/partner/stop", {})); } catch (e) { banner(e.message || String(e), "warn"); } });
  poll();
})();
