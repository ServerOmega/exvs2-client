"use strict";
// [2026-11-21 live ping] The Current room page: polls /api/room/current every 1 s in a live match, else every 3 s.
(() => {
  let last = "", gap = 3000;
  // [2026-11-22] Connection = bars + the wired / Wi-Fi icon only. No link-quality word (that was the
  // LM relay's hub-ping verdict, "Unknown" for everyone without a relay, and read as "wired/Wi-Fi unknown").
  const age = s => { s = Math.max(0, Math.round(s || 0)); return s < 60 ? `${s}s` : s < 3600 ? `${Math.floor(s / 60)}m ${s % 60}s` : `${Math.floor(s / 3600)}h ${Math.floor(s % 3600 / 60)}m`; };
  const delayLabel = n => window.exvs2DelayLabel(n);
  const modeWord = m => ({ class: "Ranked", ranked: "Ranked", free: "Casual", casual: "Casual", fes: "Fes", shuffle: "Shuffle", private: "Private", team: "Team" })[String(m || "").toLowerCase()] || (m || "Online");

  // [2026-11-22] Polls change ageSeconds / live ping / hook stats every 1–3 s. Those must update in place so
  // suit and pilot <img> nodes are not recreated (a missing no-pilot file would 404 and flicker the placeholder).
  function stableKey(r) {
    const c = JSON.parse(JSON.stringify(r));
    for (const room of c.rooms || []) {
      delete room.ageSeconds;
      delete room.peerLinks;
      for (const s of room.seats || []) {
        delete s.pingMs; delete s.pingMaxMs; delete s.pingSource; delete s.liveNet; delete s.preRttMs; delete s.serverRttMs;
      }
    }
    return JSON.stringify(c);
  }
  // Seats in the order the page draws them: grouped by team. The server sends them in the matchmaker's order, which
  // differs when the game set other teams (shuffle / mix match), so drawing and patching must both use this order.
  function seatsByTeam(seats) {
    const list = seats || [];
    const teams = [...new Set(list.map(s => s.team))].sort();
    return teams.flatMap(t => list.filter(s => s.team === t));
  }
  function roomMetaText(r, live) {
    return `${live ? "Room formed" : "Room from"} ${age(r.ageSeconds)} ago · cards here: ${(r.cards || []).join(", ") || "—"}`;
  }
  function swapCol(tr, col, td) {
    const old = tr.querySelector("[data-col='" + col + "']");
    if (old) old.replaceWith(td);
  }

  function seatRow(s, live) {
    const nameCell = el("td", {});
    if (s.cpu) nameCell.append(el("span", { class: "muted", text: "CPU" }));
    else {
      nameCell.append(el("span", { class: s.hidden ? "muted" : s.you ? "me-name" : "", text: s.hidden ? "Hidden player" : (s.name || "Player"), "data-profile": !s.hidden && s.name ? s.name : null, "data-pkey": !s.hidden && s.profileKey ? s.profileKey : null, "data-ppilot": !s.hidden && /^[1-9][0-9]{0,9}$/.test(String(s.pilotId || "")) ? String(s.pilotId) : null }));
      if (s.you) nameCell.append(" ", el("span", { class: "pill", text: "you" }));
      else if (s.here) nameCell.append(" ", el("span", { class: "pill", title: "A cab at this Client", text: "here" }));
      const rc = window.exvs2RegionChip(s.region); if (rc) nameCell.append(" ", rc);
      // [2026-12-09 relay indicator] this player's game data goes through the server relay right now (nothing is shown when direct or unknown)
      if (s.relayed) nameCell.append(" ", el("span", { class: "pill relay", title: "Connected through the server relay", text: "Relay" }));
      // [2026-12-11 room issues] a finished room keeps the last relay state its cab saw
      else if (s.relayedLast) nameCell.append(" ", el("span", { class: "pill relay", title: "Was connected through the server relay when the room ended", text: "Relay" }));
      // [2026-12-11 room issues] why this player had trouble (plain words from the Client; never an address or an id)
      if (s.issue && s.issue.pill) nameCell.append(" ", el("span", { class: "pill bad", "data-room-issue": s.issue.code || "", title: s.issue.tip || "", text: s.issue.pill }));
      // [2026-12-13 room disconnect v2] router advice: only ever on your own seat, and only when other players couldn't reach you
      if (s.portIssue && s.portIssue.pill) nameCell.append(" ", el("span", { class: "pill bad", "data-room-issue": s.portIssue.code || "", title: s.portIssue.tip || "", text: s.portIssue.pill }));
      // [2026-12-13 room ipv6 tag] this player had trouble and their PC has no IPv6 (what their own Client said; never an address)
      if (s.noIpv6) nameCell.append(" ", el("span", { class: "pill warn", "data-room-ipv6": "none", title: "This player's PC has no IPv6", text: "No IPv6" }));
      // [2026-12-20 VPN tag] this player's game traffic goes through a VPN (what their own Client said through the matchmaker)
      if (s.vpn) nameCell.append(" ", el("span", { class: "pill warn", "data-room-vpn": "1", title: "This player is using a VPN", text: "VPN" }));
      // [2026-12-16 load exit] quit or process end during loading. A plain disconnect stays the other label.
      if (s.loadExit && s.loadExit.pill) nameCell.append(" ", el("span", { class: "pill bad", "data-load-exit": s.loadExit.kind || "", title: s.loadExit.tip || "", text: s.loadExit.pill }));
      else if (s.dropped) nameCell.append(" ", el("span", { class: "pill bad", title: "Disconnected or failed to load, so the match ended early.", text: "Disconnected" }));
      if (s.loadRepeat && s.loadRepeat.pill) nameCell.append(" ", el("span", { class: "pill warn", "data-load-repeat": String(s.loadRepeat.count || ""), title: s.loadRepeat.tip || "", text: s.loadRepeat.pill }));
    }
    const conn = el("td", {}, s.cpu ? "—" : window.exvs2QIcon(s.bars, s.connection, s.serverRttMs));
    const suit = el("td", { class: "suitcell" });
    const pics = window.exvs2SuitPics;
    if (s.suitId || s.suitName) {
      if (pics) suit.append(pics(s.suitId, s.suitName, s.suitLive ? { title: "Picked suit, from the cab's pre-battle report" } : undefined));
      else suit.append(el("b", { text: window.exvs2SuitLabel ? window.exvs2SuitLabel(s) : s.suitName }));
      if (s.suitLive) suit.append(el("span", { class: "pill", title: "Sent by a cab here right after matching, before the battle", text: "picked" }));
    } else if (s.favMsId) {
      const favTitle = "Their favorite suit from their card. Chosen suit: after the match (the favorite is not their selection).";
      if (pics) suit.append(pics(s.favMsId, s.favName, { fav: true, title: favTitle }));
      else suit.append(el("span", { class: "muted", title: favTitle, text: "Fav: " + (window.exvs2SuitDisplay ? window.exvs2SuitDisplay(s.favMsId, s.favName) : (s.favName || "MS #" + s.favMsId)) }));
    } else suit.append(el("span", { class: "muted", text: live ? "After the match" : "Not reported" }));
    const n = s.net;
    const livePingBad = live && s.pingMs != null && s.pingMs >= 150;
    const bad = livePingBad || (s.worstMaxRtt ?? 0) >= 150 || (s.worstLossPercent ?? 0) > 0 || stallBad(n);
    const tr = el("tr", { class: (s.you ? "me " : "") + (bad ? "laggy " : "") + (s.dropped ? "dropped room-sync-alert" : "") + (!s.dropped && s.loadExit ? " dropped room-sync-alert" : "") + (s.firstDrop ? " first-drop" : ""), title: s.firstDrop ? (s.loadExit && s.loadExit.tip ? s.loadExit.tip : "Disconnected first") : null },
      nameCell,
      el("td", { text: s.cpu ? "—" : (s.server || (s.home === "self" ? "This server" : "—")) }),
      conn, suit,
      el("td", { text: s.classId ? `${window.exvs2ClassName(s.classId)}${s.grade ? " " + s.grade : ""}` : "—", translate: "no" }),   // like Players: "Extreme 2"
      delayCell(s, live),
      stallsCell(s, live),
      pingCell(s, live),
      gamePingCell(s, live),
      lossCell(s, live));
    tr.dataset.seat = String(s.team) + ":" + (s.name || "") + (s.you ? ":you" : s.here ? ":here" : "");
    return tr;
  }
  // [2026-12-13 lag waits] a row is "laggy" for stalls on the cab's real (unrescued) waits when its hook counted them (10 or more),
  // else on the game's own stall frames (60 or more). Rescued waits never count. Same rule as the post-match flag (MatchNet.StallsBad).
  const UNRESCUED_BAD = 10, STALL_FRAMES_BAD = 60;
  function stallBad(n) { return !n ? false : n.waitsUnrescued != null ? n.waitsUnrescued >= UNRESCUED_BAD : (n.stallFrames ?? 0) >= STALL_FRAMES_BAD; }
  function waitsNote(n) { return n && n.waitsUnrescued != null ? ` · ${n.waitsUnrescued} not rescued` : ""; }
  function waitsTitle(n) {
    return n && n.waitsUnrescued != null
      ? `The game counts ${n.stalls}× · ${n.stallFrames}f, but its hook got ${n.waitsRescued ?? 0} of those waits in time (rescued). ${n.waitsUnrescued} real waits for another player's input.`
      : "";
  }
  // [2026-12-06 room data] a player at another Client: their own Client shares these numbers (older Clients don't)
  const SHARED_TITLE = "Sent by this player's own Client.";
  function missingText(s, live) {
    if (s.here || s.you) return live ? "After the match" : "Not reported";
    return live ? "Not shared yet" : "Not shared";
  }
  function missingTitle(s) { return s.here || s.you ? "" : "Their Client sends this during and after the match. Older Clients don't."; }
  function delayCell(s, live) {
    const n = s.net;
    const ln = s.liveNet;
    if (live && ln?.delay != null) return el("td", { "data-col": "delay", text: `${ln.delay}f (live)`, title: ln.shared ? SHARED_TITLE + (ln.startDelay != null ? ` Start delay ${ln.startDelay}f.` : "") : "" });
    if (!n) return el("td", { "data-col": "delay", class: "muted", text: missingText(s, live), title: missingTitle(s) });
    return el("td", { "data-col": "delay", text: delayLabel(n), title: (n.delayLabel && n.delayLabel !== `${n.inputDelay}f` ? `Reported ${n.inputDelay}f at save, start delay ${n.startDelay}f` : `Start delay ${n.startDelay}f`) + (s.shared ? ". " + SHARED_TITLE : "") });
  }
  function stallsCell(s, live) {
    const n = s.net;
    const ln = s.liveNet;
    if (live && (ln?.stallFrames != null || ln?.stallEvents != null)) return el("td", { "data-col": "stalls", text: `${ln.stallEvents ?? 0}× · ${ln.stallFrames ?? 0}f (live)`, title: ln.shared ? SHARED_TITLE : "" });
    if (!n) return el("td", { "data-col": "stalls", class: "muted", text: missingText(s, live), title: missingTitle(s) });
    return el("td", { "data-col": "stalls", text: `${n.stalls}× · ${n.stallFrames}f${waitsNote(n)}`, title: [waitsTitle(n), s.shared ? SHARED_TITLE : ""].filter(Boolean).join(" ") });
  }
  function lossCell(s, live) {
    return el("td", { "data-col": "loss", text: live && s.liveNet?.lossPercent != null ? `${s.liveNet.lossPercent}% (live)` : s.worstLossPercent == null ? (live ? "After the match" : "Not reported") : `${Math.round(s.worstLossPercent * 100) / 100}%` });
  }

  // [2026-11-22] The game's own cab-to-cab ping: its pre-battle probe (CheckCommunication) while live, its worst in-battle
  // ping from the end report after the match. Separate from the live column, which may be the Client's link to the matchmaker.
  function gamePingCell(s, live) {
    const col = { "data-col": "gameping" };
    if (s.cpu) return el("td", { ...col, text: "—" });
    if (s.worstRtt != null) return el("td", { ...col, text: `${s.worstRtt} ms (max ${s.worstMaxRtt} ms)`, title: "Worst game ping in the battle, from the game's end report." });
    if (live && s.liveNet?.rttMs != null) return el("td", { ...col, text: `${s.liveNet.rttMs} ms (live)`, title: "Measured by the hook on the game's packets." });
    if (live && s.preRttMs != null) return el("td", { ...col, text: `${s.preRttMs} ms (pre-battle)`, title: "The game's own probe right after matching, as reported by a cab here. The in-battle worst follows after the match." });
    // [2026-12-13 ping limit] a finished room keeps the game's pre-battle ping (a match that never started has no end report)
    if (!live && s.preRttMs != null) return el("td", { ...col, class: s.issue && s.issue.code === "ping" ? "ping-bad" : "", text: `${s.preRttMs} ms (pre-battle)`, title: "The game's own ping check right before the match, as measured by a cab here." });
    return el("td", { ...col, class: "muted", text: live ? "After the match" : "Not reported" });
  }
  function pingCell(s, live) {
    const col = { "data-col": "liveping" };
    if (s.cpu) return el("td", { ...col, text: "—" });
    if (live) {
      // [2026-11-22] 0 ms "game" was an older Client's placeholder for a cab no hook measures: unknown, not 0
      if (s.pingMs == null || (s.pingMs === 0 && s.pingSource !== "server")) return el("td", { ...col, class: "ping-na", text: "—", title: "Not measured by a cab here yet." });
      const cls = s.pingMs < 80 ? "ping-ok" : s.pingMs < 150 ? "ping-mid" : "ping-bad";
      // [2026-12-06 room data] say plainly which path this is: cab to cab (the battle) or this player's link to their server
      const src = s.pingSource === "server"
        ? "This player's ping to their matchmaking server. No cab measured the cab-to-cab ping yet."
        : s.pingSource === "game"
          ? (s.pingMaxMs != null ? `Cab-to-cab ping on the game's packets (peak ${s.pingMaxMs} ms).` : "Cab-to-cab ping on the game's packets.")
          : "";
      return el("td", { ...col, class: cls, text: `${s.pingMs} ms · ${s.pingSource === "server" ? "to their server" : "cab to cab"}`, title: src });
    }
    return el("td", { ...col, class: "muted", text: "Live only", title: "The game's measured ping is in the Game ping column." });
  }
  function patchSeatRow(tr, s, live) {
    const n = s.net;
    const livePingBad = live && s.pingMs != null && s.pingMs >= 150;
    const bad = livePingBad || (s.worstMaxRtt ?? 0) >= 150 || (s.worstLossPercent ?? 0) > 0 || stallBad(n);
    tr.classList.toggle("me", !!s.you);
    tr.classList.toggle("laggy", !!bad);
    tr.classList.toggle("dropped", !!s.dropped || !!s.loadExit);
    tr.classList.toggle("first-drop", !!s.firstDrop);
    tr.classList.toggle("room-sync-alert", !!s.dropped || !!s.loadExit);
    if (s.firstDrop) tr.title = s.loadExit && s.loadExit.tip ? s.loadExit.tip : "Disconnected first";
    else if (tr.title === "Disconnected first" || (s.loadExit && tr.title === s.loadExit.tip)) tr.removeAttribute("title");
    const icon = tr.querySelector(".qicon");
    if (icon && !s.cpu && window.exvs2BarsText) {
      const text = window.exvs2BarsText(s.bars, s.connection, s.serverRttMs);
      icon.setAttribute("aria-label", text);
      icon.title = text;
      const tip = icon.querySelector(".qtip");
      if (tip) tip.textContent = text;
    }
    swapCol(tr, "delay", delayCell(s, live));
    swapCol(tr, "stalls", stallsCell(s, live));
    swapCol(tr, "liveping", pingCell(s, live));
    swapCol(tr, "gameping", gamePingCell(s, live));
    swapCol(tr, "loss", lossCell(s, live));
  }

  // [2026-11-22 netcode panel] live per-seat netcode numbers from this Client's hook 1.3 files (xinput-hook-live.json)
  const dash = "—";
  const tone = (v, ok, mid) => v == null ? "" : v < ok ? "ping-ok" : v < mid ? "ping-mid" : "ping-bad";
  const onoff = (v, word) => v == null ? null : el("span", { class: "pill " + (v ? "ok" : "off"), text: `${word} ${v ? "on" : "off"}` });
  function netRow(s) {
    const n = s.liveNet;
    const who = el("td", {}, el("span", { class: s.hidden ? "muted" : "", text: s.hidden ? "Hidden player" : (s.name || "Player"), "data-profile": !s.hidden && s.name ? s.name : null, "data-pkey": !s.hidden && s.profileKey ? s.profileKey : null, "data-ppilot": !s.hidden && /^[1-9][0-9]{0,9}$/.test(String(s.pilotId || "")) ? String(s.pilotId) : null }),
      n.local ? " " : null, n.local ? el("span", { class: "pill", title: "A cab at this Client: delay, stalls and frame time are its own", text: "here" }) : null);
    const delay = n.local && n.delay != null ? `${n.delay}f${n.startDelay != null ? ` (start ${n.startDelay}f)` : ""}` : dash;
    const stalls = n.local
      ? (n.stallFrames != null ? `${n.stallFrames}f · ${n.stallEvents}× (${n.stallsPerMin}/min)` : (n.stalls180 != null ? `${n.stalls180}f in last 3 s` : dash))
      : dash;
    const ping = n.rttMs == null ? el("td", { class: "ping-na", text: dash }) :
      el("td", { class: tone(n.rttMs, 80, 150), text: `${n.rttMs} ms`, title: n.maxRttMs != null ? `Peak ${n.maxRttMs} ms in the last 3 s` : "" });
    const jit = el("td", { class: tone(n.jitterMs, 15, 40), text: n.jitterMs == null ? dash : `${n.jitterMs} ms` });
    // packet loss needs the peer's ping counters; input loss alone is shown on its own (not "— · inputs …")
    const lossTxt = [n.lossPercent != null ? `${n.lossPercent}%` : null, n.inputLossPercent != null ? `inputs ${n.inputLossPercent}%` : null]
      .filter(x => x != null).join(" · ") || dash;
    const loss = el("td", { class: tone(Math.max(n.lossPercent ?? 0, n.inputLossPercent ?? 0), 0.3, 1.5), text: lossTxt,
      title: (n.rescued ? `${n.rescued} lost input packets arrived early as redundant copies. ` : "") + (n.resendMs != null ? `The game re-sent lost inputs after ${n.resendMs} ms on average.` : "") });
    const frame = n.local && n.frameMs != null ? `${n.frameMs} ms (worst ${n.frameMaxMs ?? dash})` : dash;
    const fps = el("td", { class: n.local && n.fps != null ? (n.fps >= 59 ? "ping-ok" : n.fps >= 55 ? "ping-mid" : "ping-bad") : "", text: n.local && n.fps != null ? `${n.fps}` : dash });
    const sw = el("td", { class: "netsw" });
    // [2026-11-22] Element.append() writes a null as the text "null" (the "nullnull" after the pills): drop empty parts first
    if (n.local && n.pacer != null) sw.append(...[onoff(n.pacer, "Pacer"), onoff(n.timeSync, "Sync"), onoff(n.smartDelay, "Smart"),
      n.agreedStart != null ? el("span", { class: "pill ok", title: "AgreedStartDelay", text: `Start ${n.agreedStart || "?"}` }) : null,
      n.redundancy ? el("span", { class: "pill ok", title: "InputRedundancy: extra copies of recent inputs", text: `Copies ×${n.redundancy}` }) : null]
      .filter(x => x != null).flatMap((x, i) => i ? [" ", x] : [x]));
    else sw.append(dash);
    const tr = el("tr", {}, who, el("td", { text: delay }), el("td", { text: stalls }), ping, jit, loss, el("td", { text: frame }), fps, sw);
    tr.dataset.seat = String(s.team) + ":" + (s.name || "") + (s.you ? ":you" : s.here ? ":here" : "");
    return tr;
  }
  function netPanel(r) {
    const seats = (r.seats || []).filter(s => s.liveNet);
    if (!seats.length) return null;
    const box = el("div", { class: "netpanel" });
    box.append(el("h3", { text: "Netcode (live)" }),
      el("div", { class: "scrollx" },
        el("table", { class: "tbl roomtbl nettbl" },
          el("thead", {}, el("tr", {}, ["Player", "Delay", "Stalls this match", "Ping", "Jitter", "Loss", "Frame time", "FPS", "Netcode"].map(h => el("th", { text: h, "data-i18n": h === "Loss" ? "extra.packet_loss" : null })))),
          el("tbody", {}, seats.map(netRow)))),
      el("p", { class: "hint", text: "From the cabs at this Client (hook 1.3). Delay, stalls, frame time and the netcode switches are shown for cabs here; ping, jitter (peak minus typical ping) and loss are what the cabs here measure to each player. \"inputs\" is how many of that player's input packets were lost on the first try. Updates about once a second." }));
    return box;
  }

  function peerLinkPanel(r) {
    if (r.state !== "live") return null;
    const links = Array.isArray(r.peerLinks) ? r.peerLinks : [];
    if (!links.length) return null;
    const hasLag = links.some(l => l.lagging);
    const box = el("div", { class: "peer-link-panel", "data-peer-link-panel": "" });
    const value = (v, suffix = "") => v == null ? "Not reported" : `${v}${suffix}`;
    const path = v => ({ direct: "Direct", ipv6: "IPv6", punched: "Hole-punched", relay: "Relay", pending: "Pending" })[v] || "Not reported";
    for (const link of links.filter(l => l.lagging))
      box.append(el("p", { class: "banner bad", role: "alert", "data-peer-link-warning": "",
        text: `Your link to ${link.player} is lagging (inputs late) — the match may abort` }),
      el("p", { class: "hint", text: link.observer, translate: "no" }));
    const details = el("details", hasLag ? { open: "" } : {},
      el("summary", { text: "Your links to players (live)" }),
      el("p", { class: "hint", text: "From each cab at this PC to each player. Late-input waits are not proof that the other player's PC is at fault. Updates about once a second." }),
      el("div", { class: "scrollx" }, el("table", { class: "tbl peer-link-table" },
        el("thead", {}, el("tr", {}, ["Observer", "Player", "RTT", "Jitter", "Loss", "Waiting on this player", "Unrescued / rescued", "Recent unrescued", "Late 1f / 2f / 3f+", "Wait mapping", "Path"].map(h => el("th", { text: h })))),
        el("tbody", {}, links.map(link => el("tr", { class: link.lagging ? "laggy" : "" },
          el("td", { text: link.observer, translate: "no" }), el("td", { text: link.player, translate: "no" }),
          el("td", { text: value(link.rttMs, " ms") }), el("td", { text: value(link.jitterMs, " ms") }),
          el("td", { text: value(link.lossPercent, "%") }), el("td", { text: value(link.waitedFrames, "f") }),
          el("td", { text: `${value(link.unrescuedFrames)} / ${value(link.rescuedFrames)}` }),
          el("td", { text: link.recentUnrescuedFrames == null ? "Not reported" : `${link.recentUnrescuedFrames}f / ${Math.round(link.recentSeconds * 10) / 10}s` }),
          el("td", { text: link.lateInputsAvailable ? [link.late1Frame, link.late2Frames, link.late3PlusFrames].map(v => value(v)).join(" / ") : link.diagnosticsAvailable ? "Not reported" : "Needs a newer hook" }),
          el("td", { text: link.waitMapping === "corr" ? "Correlated" : link.waitMapping === "exact" ? "Exact" : "Not reported" }),
          el("td", { text: path(link.path) })))))));
    if (links.some(link => !link.diagnosticsAvailable))
      details.append(el("p", { class: "hint", text: "Per-player late inputs: needs a newer hook. Total cab stalls cannot identify a late player." }));
    details.append(el("p", { class: "hint", text: "Wait counts are per-player battle totals, not added together. The warning needs at least 30 new unrescued wait frames over a measured 3–5 seconds; rescued waits alone do not trigger it. Correlated mappings are diagnostic estimates." }));
    details.append(el("p", { class: "hint", text: "With the newer hook, RTT is the recent 3-second average when available, otherwise the battle median. Jitter and loss are battle-to-date. Older hooks use their existing packet measurements." }));
    box.append(details);
    return box;
  }

  // [2026-12-17 room overhaul] Scoreboard: one panel per team (two teams face each other across a VS), one line per player
  // with the suit picture, the name, class and server, the connection bars and the ping in big numbers. The score and
  // WIN / LOSE show once the game saved the result (the game doesn't tell the Client the score during a battle).
  const NET_KEY = "exvs2.room.netStats";
  const netShown = () => { try { return localStorage.getItem(NET_KEY) !== "0"; } catch { return true; } };
  function seatKey(s) { return String(s.team) + ":" + (s.name || "") + (s.you ? ":you" : s.here ? ":here" : ""); }
  // the number the scoreboard shows: live cab-to-cab or server ping, else the game's own numbers
  function bigPing(s, live) {
    if (s.cpu) return null;
    if (live && s.pingMs != null && !(s.pingMs === 0 && s.pingSource !== "server")) return s.pingMs;
    if (live && s.liveNet && s.liveNet.rttMs != null) return s.liveNet.rttMs;
    if (s.worstRtt != null) return s.worstRtt;
    if (s.preRttMs != null) return s.preRttMs;
    return null;
  }
  function paintPing(node, s, live) {
    const v = bigPing(s, live);
    const text = v == null ? dash : v + " ms";
    if (node.textContent !== text) node.textContent = text;
    const cls = "rsb-ping " + (v == null ? "ping-na" : tone(v, 80, 150));
    if (node.className !== cls) node.className = cls;
    const tip = v == null ? (live ? "Not measured yet." : "Not reported.") : live && s.pingSource === "server" ? "This player's ping to their matchmaking server." : live ? "Ping between the cabs in this match." : "The game's ping for this match.";
    if (node.title !== tip) node.title = tip;
  }
  function scoreSeat(s, live) {
    const pics = window.exvs2SuitPics;
    const art = el("div", { class: "rsb-art" });
    const sid = s.suitId || s.favMsId;
    const sname = s.suitId ? s.suitName : s.favName;
    // showName false: the scoreboard's art box only shows the suit and pilot pictures, the player's name is beside them.
    if (!s.cpu && sid && pics) art.append(pics(sid, sname || "", s.suitId ? { showName: false } : { fav: true, showName: false, title: "Their favorite suit. The suit they picked shows after the match." }));
    else art.append(el("span", { class: "rsb-noart", "aria-hidden": "true" }));
    const name = el("div", { class: "rsb-name" });
    if (s.cpu) name.append(el("b", { class: "muted", text: "CPU" }));
    else {
      name.append(el("b", { class: s.hidden ? "muted" : s.you ? "me-name" : "", text: s.hidden ? "Hidden player" : (s.name || "Player"), "data-profile": !s.hidden && s.name ? s.name : null, "data-pkey": !s.hidden && s.profileKey ? s.profileKey : null }));
      if (s.you) name.append(" ", el("span", { class: "pill", text: "you" }));
      else if (s.here) name.append(" ", el("span", { class: "pill", title: "A cab at this Client", text: "here" }));
      const rc = window.exvs2RegionChip ? window.exvs2RegionChip(s.region) : null; if (rc) name.append(" ", rc);
      if (s.issue && s.issue.pill) name.append(" ", el("span", { class: "pill " + (s.issue.code === "local" || s.issue.code === "pair" ? "warn" : "bad"), "data-room-issue": s.issue.code || "", title: s.issue.tip || "", text: s.issue.pill }));
      if (s.loadExit && s.loadExit.pill) name.append(" ", el("span", { class: "pill bad", text: s.loadExit.pill }));
      else if (s.dropped) name.append(" ", el("span", { class: "pill bad", text: "Disconnected" }));
    }
    const cls = s.classId && window.exvs2ClassName ? window.exvs2ClassName(s.classId) + (s.grade ? " " + s.grade : "") : "";
    const sub = [cls, s.cpu ? "" : (s.server || (s.home === "self" ? "This server" : ""))].filter(Boolean).join(" · ");
    const who = el("div", { class: "rsb-who" }, name, sub ? el("div", { class: "rsb-sub muted", translate: "no", text: sub }) : null);
    const ping = el("div", { class: "rsb-ping" }); paintPing(ping, s, live);
    const right = el("div", { class: "rsb-net" }, s.cpu ? null : (window.exvs2QIcon ? window.exvs2QIcon(s.bars, s.connection, s.serverRttMs) : null), ping);
    const score = s.battle && s.battle.score != null ? el("div", { class: "rsb-score", title: "Score" }, el("span", { class: "muted", text: "Score" }), el("b", { text: String(s.battle.score) })) : null;
    const row = el("div", { class: "rsb-seat" + (s.you ? " me" : "") + (s.dropped ? " dropped" : "") + (s.issue ? " connection-issue" : ""), "data-room-issue": s.issue ? s.issue.code : null }, art, who, score, right);
    row.dataset.seat = seatKey(s);
    return row;
  }
  function scoreboard(ordered, teams, live) {
    const panels = teams.map(t => {
      const seats = ordered.filter(s => s.team === t);
      const mine = seats.some(s => s.you);
      const wins = seats.map(s => s.battle && s.battle.win).filter(w => w === true || w === false);
      const res = wins.length ? (wins[0] ? "win" : "lose") : "";
      const anyScore = seats.some(s => s.battle && s.battle.score != null);
      const total = seats.reduce((a, s) => a + (s.battle && s.battle.score != null ? s.battle.score : 0), 0);
      const head = el("div", { class: "rsb-head" }, el("h3", { text: "Team " + t }), mine ? el("span", { class: "pill", text: "your team" }) : null,
        res ? el("span", { class: "rsb-res " + res, text: res === "win" ? "WIN" : "LOSE" }) : null,
        anyScore ? el("span", { class: "rsb-total", title: "Team score" }, el("b", { text: String(total) })) : null);
      return el("div", { class: "rsb-team" + (mine ? " mine" : "") + (res ? " " + res : "") }, head, ...seats.map(s => scoreSeat(s, live)));
    });
    const two = panels.length === 2;
    const board = el("div", { class: "rsb" + (two ? " two" : "") }, ...(two ? [panels[0], el("div", { class: "rsb-vs", "aria-hidden": "true", text: "VS" }), panels[1]] : panels));
    const note = live && !ordered.some(s => s.battle && s.battle.score != null) ? el("p", { class: "hint rsb-note", text: "The score shows here when the match ends." }) : null;
    return el("div", { class: "rsb-wrap" }, board, note);
  }
  function netSection(body) {
    const on = netShown();
    body.hidden = !on;
    const box = el("input", { type: "checkbox", "data-room-nettoggle": "" });
    box.checked = on;
    box.addEventListener("change", () => {
      try { localStorage.setItem(NET_KEY, box.checked ? "1" : "0"); } catch { }
      for (const b of document.querySelectorAll("[data-room-netbody]")) b.hidden = !box.checked;
      for (const c of document.querySelectorAll("[data-room-nettoggle]")) c.checked = box.checked;
    });
    return el("div", { class: "room-net" },
      el("div", { class: "room-nethead" }, el("h3", { text: "Network stats" }), el("label", { class: "check room-netswitch" }, box, " Show network stats")),
      body);
  }
  function patchScoreboard(box, seats, live) {
    const rows = [...box.querySelectorAll(".rsb-seat")];
    for (const s of seats) {
      const row = rows.find(x => x.dataset.seat === seatKey(s));
      const ping = row && row.querySelector(".rsb-ping");
      if (ping) paintPing(ping, s, live);
    }
  }

  // [2026-12-10 room card clarity] a finished room with no saved battle result and no dropped player never started (the room
  // failed or a seat never showed up): say so instead of "Finished", which reads like a match that was played.
  let searchingNow = false;
  const neverStarted = r => r.state !== "live" && r.ended !== "drop" && !!r.neverStarted;
  // [2026-12-10 room outcome] the matchmaker's reason: a player never joined
  const noShowLine = r => r.endReason === "noshow" ? "Match didn't start: a player never joined." : "Match didn't start: no battle was played.";
  // A reason line standing on its own starts with a capital. The "Match didn't start" banner lower-cases a generic first sentence itself.
  const leadIn = s => { s = String(s || "").trim(); return s ? s.charAt(0).toUpperCase() + s.slice(1) : ""; };
  function roomBlock(r) {
    const live = r.state === "live";
    const box = el("section", { class: "card room " + (live ? "live" : "done") });
    const where = r.crossServer ? `Cross-server${r.hostServer ? " · hosted by " + r.hostServer : ""}` : (r.hostServer ? r.hostServer : "This server");
    // [2026-11-22 drops] a player dropped out: the post-match view at once, with who dropped
    const drop = !live && r.ended === "drop";
    const notStarted = neverStarted(r);
    const pill = live ? "In match" : drop ? "Match cancelled" : notStarted ? "Match didn't start" : "Finished";
    const earlier = !live && searchingNow;
    const head = el("h2", {});
    if (earlier) head.append(el("span", { class: "pill", "data-room-earlier": "", text: "Earlier room" }), " ");
    head.append(el("span", { class: "pill " + (live ? "ok" : drop || notStarted ? "bad" : ""), text: pill }), " ", `${modeWord(r.mode)} · ${where}`);
    box.append(head,
      el("p", { class: "muted", "data-room-meta": "", text: roomMetaText(r, live) }));
    const why = Array.isArray(r.issueLines) ? r.issueLines.filter(x => typeof x === "string" && x) : [];
    // [2026-12-11 room issues] say who and why when the Client knows; otherwise the general line
    // [2026-12-13 room disconnect v2] one sentence per affected seat (issueText); without it the lines are joined
    const whyText = typeof r.issueText === "string" && r.issueText ? r.issueText : (why.length ? why.join(" ") : "");
    const loadText = typeof r.loadExitText === "string" ? r.loadExitText : "";
    if (notStarted && !loadText) box.append(el("p", { class: "banner", "data-room-notstarted": "", text: whyText ? `Match didn't start: ${whyText}` : noShowLine(r) }));
    else if (live && whyText) box.append(el("p", { class: "banner bad", "data-room-trouble": "", text: `Trouble connecting: ${whyText}` }));
    // [2026-12-16] After the match, the same specific reason (no IPv6, a closed port, a failed connection check) is its own line.
    // "Match didn't start" and the live trouble line already include it.
    else if (!live && whyText) box.append(el("p", { class: "banner", "data-room-why": "", text: leadIn(whyText) }));
    if (r.failureDetails) box.append(el("p", { class: "hint", "data-room-failure-details": "", text: r.failureDetails }));
    // [2026-12-11 room issues] the player's own connection: enable IPv6, UPnP or a forwarded UDP port (only sent for your own seat's router problem)
    if (r.selfHint) box.append(el("p", { class: "hint", "data-room-selfhint": "", text: r.selfHint }));
    const peerPanel = peerLinkPanel(r);
    if (peerPanel) box.append(peerPanel);
    if (loadText) box.append(el("p", { class: "banner bad", "data-room-load-exit": "", text: drop || notStarted ? `Match cancelled. ${loadText}` : loadText }));
    else if (drop) {
      const first = (r.seats || []).find(s => s.firstDrop && !s.cpu);
      const firstName = first ? (first.hidden ? "Hidden player" : (first.name || "Player")) : null;
      box.append(el("p", { class: "banner bad", text: firstName ? `Match cancelled: ${firstName} disconnected.` : "Match cancelled: a player dropped out." }));
    }
    if (drop) {
      if (!r.summary) box.append(el("p", { class: "hint", text: "The game saved no result for this match. If one arrives, its numbers show up here." }));
    }
    // [2026-12-06 desync warning] one plain line while a cab here says its match fell out of sync
    if (live && r.desync) box.append(el("p", { class: "banner bad room-sync-alert", role: "alert", "data-room-desync": "", text: "Your game fell out of sync with the other players. Finish or leave this match." }));
    // [2026-12-04 EXV-144] plain one-line notes: teams before the result, suit names without an image folder
    if (live && r.teamsMayChange) box.append(el("p", { class: "hint", "data-room-teams-note": "", text: "Teams show as the matchmaker paired them. The game may set them differently; the result shows the real teams." }));
    if (r.suitNamesMissing) box.append(el("p", { class: "hint", "data-room-images-note": "", text: "Suit names need the game's image folder. Set it in Settings > Images." }));
    else if (r.picturesMissing) box.append(el("p", { class: "hint", "data-room-images-note": "", text: "Suit pictures need the game's image folder. Set it in Settings > Images." }));
    const ordered = seatsByTeam(r.seats);
    const teams = [...new Set(ordered.map(s => s.team))];
    // [2026-12-17 room overhaul] the teams side by side like the game's VS screen, big names and pings; the detailed
    // tables and the live netcode panel sit under "Network stats", which the player can hide (remembered in this browser)
    box.append(scoreboard(ordered, teams, live));
    const netBody = el("div", { class: "room-netbody", "data-room-netbody": "" });
    for (const t of teams) {
      const seats = ordered.filter(s => s.team === t);
      const mine = seats.some(s => s.you) ? " (your team)" : "";
      netBody.append(el("h3", { text: `Team ${t}${mine}` }),
        el("div", { class: "scrollx" },
          el("table", { class: "tbl roomtbl" },
            el("thead", {}, el("tr", {}, ["Player", "Server", "Connection", "Suit", "Class", "Delay", "Stalls", "Live ping", "Game ping", "Loss"].map(h => el("th", { text: h, "data-i18n": h === "Loss" ? "extra.packet_loss" : null })))),
            el("tbody", {}, seats.map(s => seatRow(s, live))))));
    }
    const np = live ? netPanel(r) : null;
    if (np) netBody.append(np);
    box.append(netSection(netBody));
    if (r.summary) {
      box.append(el("h3", { text: "Post-match summary" }), window.exvs2NetSummary(r.summary));
    }
    if (live) {
      box.append(el("p", { class: "hint", text: "Live ping refreshes about once a second. “cab to cab” is the battle path, measured by the hook. “to their server” is only that player's link to their matchmaking server, shown until a cab measures the battle path. Players at other Clients share their own delay and stalls when their Client is up to date." }));
    }
    return box;
  }

  async function draw() {
    let r;
    try { r = await api("/api/room/current"); }
    catch (e) {
      $("#roommsg").replaceChildren(el("p", { class: "banner warn", text: e.status === 401 ? "Sign in with your card on My card (or open this page on the Client PC) to see your room." : e.message }));
      $("#roomlist").replaceChildren(); last = ""; return;
    }
    const auto = $("#roomauto");
    if (document.activeElement !== auto) auto.checked = !!r.autoOpen;
    auto.disabled = !r.operatorView;
    $("#roomautohint").textContent = r.operatorView ? "On by default. Saved for this Client." : `The operator's setting (${r.autoOpen ? "on" : "off"}).`;
    const rooms = r.rooms || [];
    gap = rooms.some(x => x.state === "live") ? 1000 : 3000;
    const key = stableKey(r);
    if (key === last && patchVolatile(r)) return;
    last = key;
    const msg = [];
    // [2026-12-10 room card clarity] while a card here is searching again, the live state goes on top, and a finished room
    // below it is marked as an earlier room so it doesn't look like the current one. No queue count comes from the
    // matchmaker, so the line is "Searching" alone.
    const searching = !!(r.you && r.you.state === "searching");
    if (searching) {
      const q = r.you;
      const counted = Number.isInteger(q.humans) && Number.isInteger(q.needed) && q.needed >= 2 && q.humans >= 0;
      msg.push(el("p", { class: "banner", "data-room-searching": "", text: counted ? `Searching · ${Math.min(q.humans, q.needed)} of ${q.needed} players` : "Searching" }));
    }
    if (r.unsupported) msg.push(el("p", { class: "banner warn", text: "The matchmaking server is too old to share the room's players. Update it to see this page fill in." }));
    for (const label of (r.noKeyServers || [])) msg.push(el("p", { class: "banner warn", "data-room-nokey": "", text: `No key for ${label} yet, so its rooms can't show players. Open Servers to enter an invite.` }));
    $("#roommsg").replaceChildren(...msg);
    searchingNow = searching;
    const blocks = rooms.map(roomBlock);
    $("#roomlist").replaceChildren(...(rooms.length ? blocks : [el("section", { class: "card" }, el("p", { class: "muted", text: "None of the cabs here is in a room right now. This page fills in when a match is found." }))]));
  }

  function patchVolatile(r) {
    const rooms = r.rooms || [];
    const blocks = $$("#roomlist .room");
    if (blocks.length !== rooms.length) return false;
    for (let i = 0; i < rooms.length; i++) {
      const box = blocks[i], room = rooms[i], live = room.state === "live";
      const meta = box.querySelector("[data-room-meta]");
      if (!meta) return false;
      meta.textContent = roomMetaText(room, live);
      const peerPanel = box.querySelector("[data-peer-link-panel]");
      if (live) {
        const next = peerLinkPanel(room);
        if (peerPanel && next) {
          if (peerPanel.querySelector("details")?.open) next.querySelector("details")?.setAttribute("open", "");
          peerPanel.replaceWith(next);
        } else if (peerPanel || next) return false;
      } else if (peerPanel) return false;
      const seats = seatsByTeam(room.seats);
      const seatRows = [...box.querySelectorAll("table.roomtbl:not(.nettbl) tbody tr")];
      if (seatRows.length !== seats.length) return false;
      seats.forEach((s, j) => patchSeatRow(seatRows[j], s, live));
      patchScoreboard(box, seats, live);
      const panel = box.querySelector(".netpanel");
      const netSeats = seats.filter(s => s.liveNet);
      if (live && netSeats.length) {
        const next = netPanel(room);
        if (panel && next) panel.replaceWith(next);
        else return false;   // hook data just appeared: rebuild once so the panel has a place
      } else if (panel) return false;
    }
    return true;
  }

  window.exvs2RoomStableKey = stableKey;

  document.addEventListener("DOMContentLoaded", () => {
    $("#roomauto").addEventListener("change", e => busy(e.target, async () => {
      await api("/api/op/parity", { roomAutoOpen: e.target.checked });
      banner(e.target.checked ? "Current room will open when a match starts." : "Current room will stay closed when a match starts.");
    }));
    let timer = 0;
    // [2026-12-06 perf] This page only redraws the room. A tab in the background redraws every 15 s and redraws at once when
    // it comes back. (The focus request and the reload on a new game come from the Client's tab events, not from this loop.)
    let started = false;
    const tick = () => { timer = setTimeout(() => draw().then(() => tick()).catch(() => tick()), document.hidden ? Math.max(gap, 15000) : gap); };
    document.addEventListener("visibilitychange", () => { if (started && !document.hidden) { clearTimeout(timer); draw().then(() => tick()).catch(() => tick()); } });
    window.exvs2LoadSuitNames?.().finally(() => { draw().finally(() => { started = true; tick(); }); });
  });
})();
