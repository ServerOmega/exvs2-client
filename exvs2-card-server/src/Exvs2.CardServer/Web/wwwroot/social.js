"use strict";
// [2026-11-20] Friends and Teams page (/friends): friends, requests, blocked and tag teams. Owner only
// (the server refuses the operator). Old My card links (#friends / #teams / ?tab=) redirect here.
// [2026-11-24] Facelift: VS Mobile-style cards, favorite suit / class / stats, no Material tables or pink Join.
(() => {
  window.exvs2OpenTeams = () => { location.href = "/friends#teams"; };
  const page = document.body?.dataset.page;
  const tabHint = () => {
    const q = (new URLSearchParams(location.search).get("tab") || "").toLowerCase();
    const h = (location.hash || "").replace(/^#/, "").toLowerCase();
    return h || q;
  };
  if (page === "card") {
    const x = tabHint();
    if (x === "teams" || x === "friends" || x === "requests" || x === "blocked")
      location.replace("/friends" + (x === "friends" ? "" : "#" + x));
    return;
  }
  if (page !== "friends") return;
  const mine = $("#friends-root");
  if (!mine) return;
  const copy = async (text, what) => { try { await navigator.clipboard.writeText(text); banner(what + " copied."); } catch { banner("Couldn't copy here; select it and copy by hand.", "warn"); } };
  const friendCounts = (n) => {
    if (typeof CustomEvent !== "function" || typeof document.dispatchEvent !== "function") return;
    document.dispatchEvent(new CustomEvent("exvs2:friend-counts", { detail: { incoming: Number(n) || 0 } }));
  };

  const O = window.exvs2Oe;
  const fsec = el("section", { class: "oe oe-friends", id: "friends", hidden: true });
  let ftab = "friends", fpage = 1, fq = "", fsort = "added", fdir = "desc", reqView = "requests", editTeam = null;
  const selected = new Set();
  let loadVersion = 0, readOnly = true;
  const fdate = t => t ? new Date(t).toLocaleDateString([], { year: "numeric", month: "short", day: "numeric" }) : "—";
  const act = (op, ids, extra, version = loadVersion) => busy(null, async () => {
    if (readOnly || version !== loadVersion) return;
    const r = await api("/api/card/friends/act", Object.assign({ op, pilotIds: ids }, extra || {}));
    const bad = r.results.filter(x => !x.ok);
    banner(bad.length ? bad.map(x => `#${x.friendId}: ${x.message}`).join(" ") : "Done.", bad.length ? "warn" : undefined);
    selected.clear(); await loadFriends(); });
  const ask = async (title, msg) => O ? O.dialog(title, el("p", { text: msg })) : confirm(msg);
  // [2026-11-23] A friend / request / blocked name opens the profile by pilot ID (and the profile key when the Client
  // knows it), so a duplicate name or a friend on another Client still opens the right player. "Pilot N" is only the
  // fallback text, never sent as a name to look up.
  const friendName = (x) => {
    const fallback = "Pilot " + x.pilotId, real = x.name && x.name !== fallback ? x.name : "";
    return el("span", { class: "ft-name", text: real || fallback, "data-ppilot": x.pilotId ? String(x.pilotId) : null, "data-pkey": x.profileKey || null,
      "data-pname": real || null, "data-plabel": real || fallback });
  };
  const rowActs = (x, kind) => {
    const version = loadVersion;
    const b = (t, cls, f) => el("button", { type: "button", class: "oe-text" + (cls ? " " + cls : ""), text: t, onclick: f });
    const k = kind === "incoming" || kind === "outgoing" || kind === "blocked" || kind === "friends" ? kind : ftab;
    if (k === "friends") return [b("Remove", "", async () => { if (await ask("Remove friend", `Remove ${x.name || ("Pilot " + x.pilotId)} from your friends?`)) act("remove", [x.pilotId], { deleteTagTeams: false }, version); }),
      b("Block", "bad", async () => { if (await ask("Block player", `Block ${x.name || ("Pilot " + x.pilotId)}? They can't send you requests and are kept out of your partner-recruit matches.`)) act("block", [x.pilotId], { deleteTagTeams: false }, version); })];
    if (k === "incoming") return [b("Accept", "", () => act("accept", [x.pilotId], undefined, version)), b("Decline", "", () => act("decline", [x.pilotId], undefined, version)), b("Block", "bad", () => act("block", [x.pilotId], { deleteTagTeams: false }, version))];
    if (k === "outgoing") return [b("Cancel", "", () => act("remove", [x.pilotId], { deleteTagTeams: false }, version))];
    if (k === "blocked") return [b("Unblock", "", () => act("unblock", [x.pilotId], undefined, version))];
    return [];
  };
  const sorters = { added: x => x.added || "", name: x => (x.name || "").toLowerCase(), lastPlayed: x => x.lastPlayed || "" };
  const fetchTab = async tab => {
    const query = fq, page = fpage;
    try { return await api(`/api/card/friends?tab=${tab}&page=${page}` + (query ? "&q=" + encodeURIComponent(query) : "")); }
    catch (err) { err.requestedTab = tab; err.requestedQuery = query; err.requestedPage = page; throw err; }
  };
  let teamsCount = null;

  const initials = (name, id) => {
    const n = (name || "").trim();
    if (!n || /^Pilot \d+$/.test(n)) return (String(id || "?").slice(-2) || "?").toUpperCase();
    const parts = n.split(/\s+/).filter(Boolean);
    return ((parts[0][0] || "") + (parts[1] ? parts[1][0] : "")).toUpperCase();
  };
  const pubOf = x => x && (x.partnerPublic || x);
  const face = (x, pub) => {
    const p = pub || x || {};
    const id = Number(p.favMsId || 0) || 0;
    const box = el("div", { class: "ft-face" });
    const title = p.favName || (id ? ("MS #" + id) : "Favorite suit unknown");
    if (id && window.exvs2GamePic) {
      box.append(window.exvs2GamePic("suit", id, title));
    } else if (id && window.exvs2SuitPics) {
      box.append(window.exvs2SuitPics(id, p.favName || "", { compact: true, showName: false, title }));
    } else {
      box.append(el("div", { class: "ft-avatar", text: initials(x.name || p.name, x.pilotId || x.partnerId), title: "Favorite suit unknown" }));
    }
    return box;
  };
  const classChip = (pub, compact) => {
    const p = pub || {};
    if (!p.classId) return compact ? null : el("span", { class: "ft-chip class", text: "—" });
    const label = (window.exvs2ClassName ? window.exvs2ClassName(p.classId) : String(p.classId)) + (p.grade >= 1 && p.grade <= 10 ? " " + p.grade : "");
    return el("span", { class: "ft-chip class", text: label, translate: "no" });
  };
  const levelChip = (pub, compact) => {
    const p = pub || {};
    if (!p.level) return null;
    const wrap = el("span", { class: "ft-chip level" }, "Lv. ", el("span", { translate: "no", text: String(p.level) }));
    if (!compact) {
      const img = el("img", { class: "ft-level-pic", src: "/api/img/player_level/0/" + p.level + ".webp", alt: "Lv. " + p.level, loading: "lazy" });
      img.addEventListener("error", () => img.remove());
      wrap.prepend(img);
    }
    return wrap;
  };
  const badgePic = pub => {
    const id = pub && pub.badgeId;
    if (!id) return null;
    const img = el("img", { class: "ft-badge", src: "/api/img/badges/" + id + ".webp", alt: "", loading: "lazy" });
    img.addEventListener("error", () => img.remove());
    return img;
  };
  const idRow = (id, label) => el("div", { class: "ft-id" },
    el("span", { class: "ft-id-k", text: "Friend ID" }), el("code", { text: String(id), translate: "no" }),
    el("button", { type: "button", class: "oe-text", text: "Copy", "aria-label": "Copy " + (label || "Friend ID"), onclick: () => copy(String(id), "Friend ID") }));

  const deliveryChip = d => {
    const t = { queued: ["Waiting to send", "Their server isn't reachable right now. It will be sent automatically."],
      sent: null,
      confirming: ["Confirming", "Waiting for their server to confirm."],
      failed: ["Not delivered", "Their server didn't take it. Try again later."] }[d];
    return t ? el("span", { class: "ft-chip delivery " + d, title: t[1], text: t[0] }) : null;
  };
  const moveHome = btn => busy(btn, async () => {
    if (!window.confirm("Move your friends list to this server? Your friends stay friends.")) return;
    const r = await api("/api/card/friends/home", {});
    banner(r.message || "Done.", r.ok ? undefined : "warn");
    await loadFriends();
  });
  // [2026-12-23] When this player's friends home is unreachable, keep the existing move so they can bring the list here.
  const homeUnreachableLine = "Your friends server didn't answer. You can move your friends list to this server.";
  const homeUnreachableSaved = "Your friends server didn't answer. This is a saved copy and may be out of date. You can move your friends list to this server.";
  const moveHomeBtn = () => el("button", { type: "button", class: "oe-text", text: "Move my friends list to this server", onclick: e => moveHome(e.currentTarget) });
  const showHomeUnreachable = version => {
    if (version !== loadVersion) return;
    selected.clear();
    hideSignInPanel();
    const msg = $("#friendsmsg");
    if (msg) msg.hidden = true;
    if (!O || !O.put) {
      fsec.hidden = true;
      if (msg) { msg.hidden = false; msg.textContent = homeUnreachableLine; }
      else banner(homeUnreachableLine, "warn");
      return;
    }
    O.put(fsec,
      el("p", { class: "banner warn", role: "status", text: homeUnreachableLine }),
      el("p", { class: "oe-note ft-home" }, moveHomeBtn()));
    fsec.hidden = false;
  };

  const personCard = (x, kind, cached = false) => {
    const pub = x;
    const box = el("article", { class: "ft-card" + (selected.has(x.pilotId) ? " sel" : "") });
    const check = el("input", { type: "checkbox", class: "ft-check", "aria-label": "Select " + (x.name || ("Pilot " + x.pilotId)), checked: selected.has(x.pilotId),
      onchange: e => { e.target.checked ? selected.add(x.pilotId) : selected.delete(x.pilotId); loadFriends(); } });
    const sinceLbl = kind === "friends" ? "Friends since" : kind === "blocked" ? "Blocked on" : "Sent";
    const since = fdate(x.added), last = kind === "blocked" ? null : fdate(x.lastPlayed);
    const dateTitle = sinceLbl + " " + since + (last ? " · Last played " + last : "");
    const who = el("div", { class: "ft-who" },
      friendName(x),
      x.title ? el("span", { class: "ft-title", text: x.title }) : null,
      el("span", { class: "ft-id" }, el("span", { class: "ft-id-k", text: "Friend ID" }), el("code", { text: String(x.pilotId), translate: "no" }),
        el("button", { type: "button", class: "oe-text", text: "Copy", "aria-label": "Copy " + (x.name || "Friend ID"), onclick: () => copy(String(x.pilotId), "Friend ID") })));
    const meta = el("div", { class: "ft-meta", title: dateTitle },
      classChip(pub, true), levelChip(pub, true), badgePic(pub),
      kind === "friends" ? (x.hasTagTeam ? el("span", { class: "ft-chip team", text: "Tag team" }) : null) : null,
      kind === "requests" ? el("span", { class: "ft-chip", text: x.kind === "incoming" ? "Incoming" : "Outgoing" }) : null,
      // [2026-12-14] cross-server friends: their server, online status (mutual friends only) and delivery progress
      x.presence === "online" || x.presence === "offline" ? el("span", { class: "ft-chip presence " + x.presence, text: x.presence === "online" ? "Online" : "Offline" }) : null,
      x.home ? el("span", { class: "ft-chip home", title: "Their friends server", text: x.home }) : null,
      deliveryChip(x.delivery));
    const body = el("div", { class: "ft-body" }, who, meta);
    const acts = cached ? null : el("div", { class: "ft-acts" }, ...rowActs(x, x.kind || kind));
    box.title = dateTitle;
    box.append(...(cached ? [] : [check]), face(x, pub), body, ...(acts ? [acts] : []));
    return box;
  };

  const signInPanel = (title, detail, err) => {
    fsec.hidden = true;
    const bannerMsg = $("#friendsmsg"); if (bannerMsg) bannerMsg.hidden = true;
    let gate = $("#friends-signin");
    if (!gate) { gate = el("section", { class: "oe oe-friends", id: "friends-signin" }); mine.prepend(gate); }
    gate.hidden = false;
    const body = [
      el("div", { class: "oe-vscap", text: "Friends and Teams" }),
      el("h2", { text: title }),
      el("p", { class: "muted", text: detail }),
      el("p", { class: "mine-links" }, el("a", { href: "/card", class: "big", text: "Sign in on My card" })),
    ];
    if (err && err !== title && err !== detail) body.splice(3, 0, el("p", { class: "banner warn", text: err }));
    if (O && O.put) O.put(gate, ...body);
    else gate.replaceChildren(...body);
  };
  const hideSignInPanel = () => { const gate = $("#friends-signin"); if (gate) gate.hidden = true; };
  const cachedView = async (err, version) => {
    if (version !== loadVersion) return true;
    const receivedAt = Date.now();
    const d = err.payload;
    const homeGone = err.code === "friends-home-unreachable";
    if (((err.status !== 502 && err.status !== 504) && !(homeGone && err.status === 503)) || d?.ok !== false || d.stale !== true || d.readOnly !== true
      || (err.code !== "friends-authority-unavailable" && err.code !== "friends-authority-timeout" && !homeGone)
      || !d.me?.friendId || !d.cachedPage || !Array.isArray(d.cachedPage.items)
      || d.cachedFor?.pilotId !== d.me.friendId || d.cachedFor.tab !== err.requestedTab
      || d.cachedPage.tab !== err.requestedTab || d.cachedFor.q !== err.requestedQuery
      || d.cachedFor.page !== err.requestedPage || d.cachedFor.pageSize !== 25
      || d.cachedFor.sort !== "" || d.cachedFor.dir !== ""
      || !Number.isInteger(d.cacheAgeSeconds) || !Number.isInteger(d.cacheMaxAgeSeconds)
      || d.cacheAgeSeconds < 0 || d.cacheAgeSeconds > d.cacheMaxAgeSeconds || d.cacheMaxAgeSeconds < 1 || d.cacheMaxAgeSeconds > 300
      || typeof d.cachedAtUtc !== "string" || !Number.isFinite(Date.parse(d.cachedAtUtc))) return false;
    let owner;
    try { owner = await api("/api/card/me"); } catch { return false; }
    if (version !== loadVersion) return true;
    if (owner?.pilotId !== d.me.friendId || d.cacheAgeSeconds + (Date.now() - receivedAt) / 1000 > d.cacheMaxAgeSeconds) return false;
    readOnly = true; selected.clear();
    hideSignInPanel();
    const msg = $("#friendsmsg");
    if (msg) {
      if (homeGone) msg.hidden = true;
      else { msg.hidden = false; msg.textContent = err.message; }
    }
    const p = d.cachedPage;
    O.put(fsec,
      el("h2", { text: "Saved friends: view only" }),
      el("p", { class: "banner warn", role: "status", text: homeGone ? homeUnreachableSaved
        : "We can't reach the friends service right now. This is a saved copy and may be out of date. You can't change friends until it's back." }),
      el("p", { text: "Saved at: " + new Date(d.cachedAtUtc).toLocaleString() }),
      el("p", { text: "Saved list: " + ({ friends: "Friends", incoming: "Incoming", outgoing: "Outgoing", requests: "Requests", blocked: "Blocked" }[p.tab] || p.tab) }),
      el("p", { text: `Page ${p.page} of ${p.totalPages}` }),
      el("p", {}, el("span", { text: "Friend ID" }), ": ", el("code", { text: String(d.me.friendId), translate: "no" })),
      homeGone ? el("p", { class: "oe-note ft-home" }, moveHomeBtn()) : null,
      el("button", { type: "button", text: "Refresh", onclick: () => loadFriends() }),
      el("div", { class: "ft-list" }, ...(p.items.length
        ? p.items.map(x => personCard(x, p.tab, true))
        : [el("p", { text: "No friends or requests in this saved page." })])));
    fsec.hidden = false;
    return true;
  };
  const loadFriends = async () => {
    const version = ++loadVersion;
    readOnly = true; fsec.hidden = true;
    let d;
    const msg = $("#friendsmsg");
    try { d = await fetchTab(ftab === "requests" ? "incoming" : ftab === "teams" ? "friends" : ftab); }
    catch (err) {
      if (await cachedView(err, version)) return;
      selected.clear();
      fsec.hidden = true;
      const needSignIn = err.code === "signed_out" || err.code === "owner_only" || (!err.code && (err.status === 401 || err.status === 403));
      if (needSignIn) {
        friendCounts(0);
        signInPanel("Sign in to see Friends and Teams", "Only the card's owner can see or change friends, teams, requests and blocked players. The operator can't open someone else's list.", "");
        return;
      }
      if (version !== loadVersion) return;
      if (err.code === "friends-home-unreachable") { showHomeUnreachable(version); return; }
      hideSignInPanel();
      if (msg) { msg.hidden = false; msg.textContent = err.message || String(err); }
      else banner(err.message || String(err), "warn");
      return;
    }
    if (msg) msg.hidden = true;
    hideSignInPanel();
    if (!d.enabled) { friendCounts(0); fsec.hidden = true; if (msg) { msg.hidden = false; msg.textContent = "The operator turned friends off on this Client (Settings)."; } return; }
    fsec.hidden = false;
    if (!O || !O.put) { fsec.hidden = true; signInPanel("Couldn't draw Friends and Teams", "Refresh this page. If it happens again, the card editor script failed to load.", ""); return; }
    try {
    await window.exvs2LoadSuitNames?.();
    if (version !== loadVersion) return;
    const c = d.page?.counts || {};
    friendCounts(c.incoming);
    if (teamsCount == null) { try { const t = await api("/api/card/teams"); teamsCount = (t.teams || []).length; } catch { teamsCount = 0; } }
    if (version !== loadVersion) return;
    const note = !d.configured ? "This Client has no matchmaker set, so friends can't be added here." : d.down ? (d.rejected ? (d.rejectedMessage || "This matchmaker rejected your key. Pick the server again on the Servers page or re-save its key.") : "The matchmaker's friend list didn't answer. Try again in a moment.") : "";
    const tabs = [["friends", `Friends (${c.friends ?? 0})`], ["teams", `Teams (${teamsCount})`], ["requests", `Requests (${(c.incoming ?? 0) + (c.outgoing ?? 0)})`], ["blocked", `Blocked (${c.blocked ?? 0})`]];
    const body = el("div", { class: "oe-body" });
    O.put(fsec,
      el("div", { class: "ft-me" },
        el("div", {}, el("div", { class: "ft-me-label", text: "Your information" }), el("div", { text: d.me.name || "Your card" })),
        el("div", { class: "ft-me-id" }, el("span", { text: "Your Friend ID" }), el("code", { text: String(d.me.friendId), translate: "no" }),
          O.iconBtn("copy", "Copy your Friend ID", () => copy(String(d.me.friendId), "Friend ID"), true))),
      el("p", { class: "ft-intro", text: d.capabilities?.autoCreateTagTeam === false
        ? "Friend requests you send from the results screen (hold Start → Friend Request) show up here. When both players ask, or one accepts here, you become friends. Manage online tag teams separately in Teams. Players you block cannot send you requests and are kept out of your partner-recruit matches."
        : "Friend requests you send from the results screen (hold Start → Friend Request) show up here. When both players ask, or one accepts here, you become friends and an online tag team is made for you. Players you block cannot send you requests and are kept out of your partner-recruit matches." }),
      d.capabilities?.sharedAuthority === true ? el("p", { class: "oe-note", text: "Shared friends are enabled. Tag teams remain on each server." }) : null,
      d.capabilities?.crossServer === true ? el("p", { class: "oe-note ft-home" },
        el("span", { text: "Friends work across servers. " }),
        moveHomeBtn()) : null,
      note ? el("div", { class: "banner warn oe-incab", text: note }) : null,
      d.me.inCab ? el("div", { class: "banner warn oe-incab", text: "Your card is in a cab. New friends and teams reach the game the next time you put your card in." }) : null,
      el("div", { class: "tabs ft-tabs", role: "tablist" }, ...tabs.map(([k, t]) => el("button", { type: "button", role: "tab", class: "tab" + (k === ftab ? " on" : ""), "aria-selected": String(k === ftab), text: t,
        onclick: () => { ftab = k; fpage = 1; selected.clear(); editTeam = null; rememberTab(k); loadFriends(); } }))),
      body);
    if (ftab === "teams") { await drawTeams(body); return; }
    // [2026-11-24] Kind must be assigned last: the matchmaker also sends kind, and Object.assign({ kind: ftab }, x)
    // used to let a non-friends value (or an empty one) fall through to Unblock on the Friends tab.
    const tabKind = ftab === "requests" ? "incoming" : ftab;
    let items = (d.page?.items || []).map(x => Object.assign({}, x, { kind: tabKind }));
    if (ftab === "requests") {
      const out = reqView === "incoming" ? [] : ((await fetchTab("outgoing")).page?.items || []).map(x => Object.assign({}, x, { kind: "outgoing" }));
      if (version !== loadVersion) return;
      if (reqView === "outgoing") items = []; items = items.concat(out);
    }
    const key = sorters[fsort] || sorters.added;
    items.sort((a, b) => (key(a) < key(b) ? -1 : key(a) > key(b) ? 1 : 0) * (fdir === "asc" ? 1 : -1));
    const search = el("input", { type: "search", value: fq, placeholder: "Name or Friend ID", "aria-label": "Search" });
    let deb; search.addEventListener("input", () => { clearTimeout(deb); deb = setTimeout(() => { fq = search.value.trim(); fpage = 1; loadFriends(); }, 350); });
    const sort = el("select", { "aria-label": "Sort by", onchange: () => { fsort = sort.value; loadFriends(); } },
      ...[["added", "Date added"], ["name", "Name"]].concat(ftab === "blocked" ? [] : [["lastPlayed", "Last played"]]).map(([v, t]) => el("option", { value: v, text: t, selected: v === fsort })));
    const controls = el("div", { class: "ft-toolbar oe-fctl" },
      el("label", { class: "oe-field oe-grow" }, el("span", { class: "oe-legend", text: "Search" }), el("div", { class: "oe-search" }, O.svg(O.ICON.search), search)),
      el("label", { class: "oe-field" }, el("span", { class: "oe-legend", text: "Sort by" }), sort),
      el("button", { type: "button", class: "oe-icon small", title: fdir === "asc" ? "Ascending" : "Descending", "aria-label": fdir === "asc" ? "Ascending" : "Descending", text: fdir === "asc" ? "↑" : "↓", onclick: () => { fdir = fdir === "asc" ? "desc" : "asc"; loadFriends(); } }));
    const emptyText = { friends: "No friends yet. Send a request from the results screen after playing as partners, or add a Friend ID below.", requests: "No requests.", blocked: "Nobody is blocked." }[ftab];
    const emptyTitle = { friends: "No friends yet", requests: "No requests.", blocked: "Nobody is blocked." }[ftab];
    const cards = items.length ? items.map(x => personCard(x, ftab)) : [el("div", { class: "ft-empty" }, el("strong", { text: emptyTitle }), el("span", { text: emptyText }))];
    const pick = items.filter(x => selected.has(x.pilotId));
    const bulk = pick.length ? el("div", { class: "ft-bulk oe-bulk", role: "region", "aria-label": "Selected players" }, el("span", { text: `${pick.length} selected` }),
      ...(ftab === "friends" ? [["Remove", "remove", "warnb"], ["Block", "block", "bad"]] : ftab === "requests" ? (pick.some(x => x.kind === "incoming") ? [["Accept", "accept", "okb"]] : []).concat([["Decline", "decline", "warnb"], ["Block", "block", "bad"]]) : [["Unblock", "unblock", ""]])
        .map(([t, op, cls]) => el("button", { type: "button", class: "oe-btn " + cls, text: t, onclick: async () => { if (op !== "accept" && op !== "unblock" && !(await ask(t, `${t} ${pick.length} player(s)?`))) return;
          if (readOnly || version !== loadVersion) return;
          act(op, pick.map(x => x.pilotId), op === "remove" || op === "block" ? { deleteTagTeams: false } : {}); } })),
      el("button", { type: "button", class: "oe-text", text: "Clear selection", onclick: () => { selected.clear(); loadFriends(); } })) : null;
    const tp = d.page?.totalPages || 1;
    const all = el("input", { type: "checkbox", "aria-label": "Select all on this page", checked: items.length > 0 && items.every(x => selected.has(x.pilotId)),
      onchange: () => { items.forEach(x => all.checked ? selected.add(x.pilotId) : selected.delete(x.pilotId)); loadFriends(); } });
    O.put(body,
      ftab === "requests" ? el("div", { class: "ft-dir oe-btngroup", role: "group", "aria-label": "Show" }, ...[["requests", "All"], ["incoming", "Incoming"], ["outgoing", "Outgoing"]].map(([k, t]) =>
        el("button", { type: "button", class: k === reqView ? "on" : "", text: t, onclick: () => { reqView = k; loadFriends(); } }))) : null,
      items.length ? el("div", { class: "ft-toolbar" }, all, el("span", { class: "muted", text: "Select all on this page" })) : null,
      controls, bulk,
      el("div", { class: "ft-list" }, ...cards),
      tp > 1 ? el("div", { class: "oe-pager" }, `Page ${fpage} of ${tp}`, el("button", { type: "button", text: "‹", "aria-label": "Previous page", disabled: fpage <= 1, onclick: () => { fpage--; loadFriends(); } }),
        el("button", { type: "button", text: "›", "aria-label": "Next page", disabled: fpage >= tp, onclick: () => { fpage++; loadFriends(); } })) : null);
    window.exvs2DecorateNames?.(body);
    if (ftab === "friends") {
      const fid = el("input", { inputmode: "numeric", autocomplete: "off", placeholder: "Friend ID", "aria-label": "Friend ID" });
      body.after(el("section", { class: "ft-send oe-panel oe-sendreq" }, el("h3", { text: "Send a friend request" }),
        el("p", { class: "oe-note", text: d.capabilities?.sharedAuthority === true
          ? "Ask your friend for the Friend ID shown on their Friends page. It works across servers configured to use the same shared friends service."
          : "Ask your friend for the Friend ID shown at the top of their Friends page. It works across card servers that share a matchmaker." }),
        el("form", { class: "oe-row", onsubmit: e => { e.preventDefault(); busy(e.submitter, async () => { if (readOnly || version !== loadVersion) return; const r = await api("/api/card/friends/request", { friendId: fid.value }); banner(r.message, r.ok ? undefined : "warn"); if (r.ok) fid.value = ""; await loadFriends(); }); } },
          fid, el("button", { class: "oe-btn", text: "Send request" }))));
    }
    readOnly = false;
    } catch (err) {
      if (await cachedView(err, version)) return;
      selected.clear();
      fsec.hidden = true;
      if (err.code === "friends-home-unreachable") { showHomeUnreachable(version); return; }
      const m = $("#friendsmsg");
      if (m) { m.hidden = false; m.textContent = err.message || String(err); }
      else banner(err.message || String(err), "warn");
    }
  };

  // ---- Teams tab and Edit team
  const drawTeams = async body => {
    let t; try { t = await api("/api/card/teams"); } catch (err) { O.put(body, el("p", { class: "oe-note", text: err.message })); return; }
    if (t.enabled === false) { O.put(body, el("p", { class: "oe-note", text: "The operator turned teams off on this Client." })); return; }
    teamsCount = (t.teams || []).length;
    const C = await O.catalogs();
    let looks = {}; try { looks = await api("/api/card/teams/looks"); } catch { }
    const invOf = new Map((t.invites || []).filter(i => i.joined).map(i => [i.teamId, i]));
    const mastery = (await O.cat("team/Mastery.json")) || [];
    const lvl = pts => { let m = mastery[0] || { Level: "1", MinimumPoint: 0, ToNextLevel: 20, BackgroundColor: "#08f" }; for (const x of mastery) if ((pts || 0) >= x.MinimumPoint) m = x; return m; };
    if (editTeam != null) { const team = (t.teams || []).find(x => x.id === editTeam); if (team) { drawTeamEdit(body, team, invOf.get(team.id), looks[team.id] || {}, lvl, t.source, t); return; } editTeam = null; }
    const open = (t.invites || []).find(i => i.mine && !i.joined);
    const code = O.text("Your partner code (the other person enters this under Join)", open ? open.code : "", { readonly: true });
    const join = O.text("Partner's code", "");
    const list = t.teams || [];
    const teamCard = x => {
      const m = lvl(x.points);
      const lv = el("span", { class: "ft-lv oe-lv", text: "Lv " + m.Level }); lv.style.background = m.BackgroundColor || "#08f";
      const pub = x.partnerPublic || {};
      const mePub = t.mePublic || {};
      const faces = el("div", { class: "ft-faces" },
        face({ name: t.meName || "You", favMsId: mePub.favMsId, favName: mePub.favName }, mePub),
        x.partnerId ? face({ name: x.partnerName, partnerId: x.partnerId, favMsId: pub.favMsId, favName: pub.favName }, pub) : null);
      const partner = el("div", { class: "ft-partner" },
        faces,
        x.partnerId ? el("div", { class: "ft-body" },
          el("span", { class: "ft-name", text: x.partnerName || "", "data-ppilot": x.partnerId ? String(x.partnerId) : null,
            "data-pname": x.partnerName || null, "data-plabel": x.partnerName || ("Pilot " + x.partnerId) }),
          idRow(x.partnerId, x.partnerName),
          el("div", { class: "ft-meta" }, classChip(pub), levelChip(pub), badgePic(pub)))
          : el("p", { class: "muted", text: "No partner on this team yet." }));
      return el("article", { class: "ft-team" },
        el("div", { class: "ft-team-top" }, el("div", { class: "ft-team-name", text: x.name || "Untitled team" }), lv),
        partner,
        el("div", { class: "ft-team-foot" },
          el("span", { class: "pill " + (invOf.has(x.id) ? "ok" : ""), text: invOf.has(x.id) ? "Online tag" : x.imported ? "From the old server" : "Local" }),
          el("span", { class: "muted", text: invOf.has(x.id) ? (t.source === "matchmaker" ? "Via matchmaker" : "This Client") : "This card" }),
          el("button", { type: "button", class: "oe-btn outline", text: "Edit team", onclick: () => { editTeam = x.id; loadFriends(); } })));
    };
    O.put(body,
      el("p", { class: "ft-intro", text: "Your online tag teams. Select a team to rename it, change its look, or delete it." }),
      t.inCab ? el("div", { class: "banner warn oe-incab", text: "Your card is in a cab. New friends and teams reach the game the next time you put your card in." }) : null,
      el("div", { class: "oe-inner" }, el("div", { class: "oe-ititle", text: "Partner on another card server" }),
        el("p", { class: "oe-note", text: "One partner taps Create a code and sends that code to the other. The other partner types it under Partner's code and taps Join. Then open this tab again so the team appears on both sides. Both servers must point at the same matchmaker." }),
        el("div", { class: "ft-codes" },
          el("div", { class: "ft-code" }, el("h3", { text: "Create a code" }), el("div", { class: "oe-box" }, code.node, el("button", { type: "button", class: "oe-btn", text: "Create a code", onclick: e => busy(e.target, async () => { const r = await api("/api/card/teams/invite", {}); code.input.value = r.code || ""; await copy(r.code, "Partner code"); }) }))),
          el("div", { class: "ft-code" }, el("h3", { text: "Join with a code" }), el("div", { class: "oe-box" }, join.node, el("button", { type: "button", class: "oe-btn", text: "Join", onclick: e => busy(e.target, async () => { await api("/api/card/teams/join", { code: join.get().trim() }); banner("Joined. The team reaches the cab on your next card insert."); teamsCount = null; await loadFriends(); }) }))))),
      list.length ? el("div", { class: "ft-teams" }, ...list.map(teamCard))
        : el("div", { class: "ft-empty" }, el("strong", { text: "No teams yet" }), el("span", { text: "Create a code and send it to your partner, or join with theirs, to start a tag team." })),
      el("div", { class: "oe-note", text: `${list.length} teams` }));
  };
  const drawTeamEdit = (body, team, inv, look, lvl, source, list) => {
    const w = Object.assign({ bgm: 0, nameColor: 0, background: 0, effect: 0, emblem: 0 }, look);
    const m = lvl(team.points); const lvBox = el("div", { class: "oe-lvbox", text: "Lv: " + m.Level }); lvBox.style.background = m.BackgroundColor || "#08f";
    const into = Math.max(0, (team.points || 0) - (m.MinimumPoint || 0)), need = m.ToNextLevel || 20;
    const bar = el("div", { class: "oe-bar team", role: "progressbar", "aria-valuemin": 0, "aria-valuemax": need, "aria-valuenow": Math.min(into, need) }, el("i")); bar.firstChild.style.width = Math.min(100, 100 * into / need) + "%";
    const name = O.text("Team Name", team.name || inv?.name || "", { maxlength: 12 });
    const counter = el("div", { class: "oe-help oe-right", text: `${name.input.value.length} / 12` }); name.input.addEventListener("input", () => counter.textContent = `${name.input.value.length} / 12`);
    const online = O.sw("Online Team", !!inv); online.node.querySelector("input").disabled = true;
    const boxes = {};
    const kinds = { bgm: ["Team BGM", "Bgms.json", null], nameColor: ["Team Name Font Color", "team/NameFontColors.json", "team/name_colors"], background: ["Team Background", "team/Backgrounds.json", "team/backgrounds"],
      effect: ["Team Effect", "team/Effects.json", "team/effects"], emblem: ["Team Emblem", "team/Emblems.json", "team/emblems"] };
    const draw = async k => {
      const [label, file, prefix] = kinds[k]; const rows = (await O.cat(file)) || [];
      const r = rows.find(x => O.idOf(x) === w[k]); const nm = r ? r.Value : (w[k] ? "#" + w[k] : (k === "bgm" ? "-" : "None"));
      O.put(boxes[k], O.picBox(label, prefix && w[k] ? `${prefix}/${w[k]}.webp` : null, nm, async () => {
        const id = await O.pickOne({ title: "Change " + label, current: w[k], noun: "item", rows: (k === "bgm" ? [{ Id: 0, Value: "-" }] : []).concat(rows), search: O.textSearch, size: 10,
          columns: [O.idCol, O.nameCol].concat(k === "bgm" ? [{ h: "Series", cell: x => x.Series || "" }] : [{ h: "Clues", cell: x => x.Clues || "" }, O.previewCol(prefix)]) });
        if (id != null) { w[k] = id; draw(k); } }, 260));
      if (!prefix || !w[k]) boxes[k].querySelector(".oe-tile")?.remove();
    };
    for (const k of Object.keys(kinds)) { boxes[k] = el("div"); draw(k); }
    const saveTeam = e => busy(e.target, async () => {
      const n = name.get().trim();
      if (inv && n && n !== (team.name || "")) await api("/api/card/teams/rename", { code: inv.code, name: n });
      await api("/api/card/teams/look", { teamId: team.id, look: w });
      banner("Team saved." + (inv ? " Both cards get the new name on their next insert." : "")); await loadFriends(); });
    const pub = team.partnerPublic || {};
    O.put(body,
      el("div", { class: "ft-edit" },
        el("div", { class: "oe-head" }, el("h2", { text: "Edit team" }),
          el("button", { type: "button", class: "oe-btn outline", text: "← Back to teams", onclick: () => { editTeam = null; loadFriends(); } }),
          el("button", { type: "button", class: "oe-btn", text: "Save", onclick: saveTeam })),
        el("div", { class: "oe-note", text: inv ? (source === "matchmaker" ? "Shared through the matchmaker" : "On this Client") : team.imported ? "Kept from the old card server" : "On this card" }),
        el("section", { class: "oe-panel" }, el("div", { text: `[${team.id}] ${team.name || ""}${team.partnerName ? " (" + team.partnerName + ")" : ""}` }),
          team.partnerId ? el("div", { class: "ft-partner" },
            el("div", { class: "ft-faces" },
              face({ name: (list && list.meName) || "You", favMsId: ((list && list.mePublic) || {}).favMsId, favName: ((list && list.mePublic) || {}).favName }, (list && list.mePublic) || {}),
              face({ name: team.partnerName, partnerId: team.partnerId, favMsId: pub.favMsId, favName: pub.favName }, pub)),
            el("div", {}, el("span", { class: "ft-name", text: team.partnerName || ("Pilot " + team.partnerId), "data-ppilot": String(team.partnerId),
              "data-pname": team.partnerName || null, "data-plabel": team.partnerName || ("Pilot " + team.partnerId) }),
              el("div", { class: "ft-meta" }, classChip(pub), levelChip(pub)))) : null,
          el("div", { class: "oe-level team" }, lvBox, el("div", {}, bar, el("div", { class: "oe-name" }, el("b", { text: `EXP: ${into} / ${need}` })))),
          name.node, counter, online.node,
          inv ? null : el("p", { class: "oe-note", text: "Renaming needs the team's invitation (teams kept from the old server keep their name)." }),
          boxes.bgm, el("div", { class: "oe-grid2" }, boxes.nameColor, boxes.background, boxes.effect, boxes.emblem),
          el("p", { class: "oe-note", text: "The game has no fields for team BGM, color, background, effect or emblem; they are kept on this Client with the team." }),
          inv ? el("button", { type: "button", class: "oe-btn danger wide", text: "Remove team", onclick: async e => { if (!(await ask("Remove team", "Disband this team for both of you?"))) return;
            busy(e.target, async () => { await api("/api/card/teams/delete", { code: inv.code }); editTeam = null; teamsCount = null; banner("Team removed."); await loadFriends(); }); } }) : null)));
  };
  // [2026-11-19] Sidebar Friends / Teams deep-link to these tabs via #friends / #teams (or ?tab=).
  const tabFromLocation = () => {
    const q = (new URLSearchParams(location.search).get("tab") || "").toLowerCase();
    const h = (location.hash || "").replace(/^#/, "").toLowerCase();
    const x = h || q;
    if (x === "teams") return "teams";
    if (x === "friends" || x === "requests" || x === "blocked") return x === "friends" ? "friends" : x;
    return null;
  };
  const rememberTab = tab => {
    const want = tab === "friends" ? "" : "#" + tab;
    if (location.hash === want || (tab === "friends" && !location.hash)) return;
    history.replaceState(null, "", location.pathname + want);
    if (typeof window.exvs2RenderNav === "function") window.exvs2RenderNav();
  };
  const applyLocationTab = () => {
    const x = tabFromLocation();
    if (!x) return false;
    ftab = x === "teams" ? "teams" : (x === "requests" || x === "blocked" ? x : "friends");
    if (x !== "teams") editTeam = null;
    return true;
  };
  window.exvs2OpenTeams = () => {
    if (document.body?.dataset.page !== "friends") { location.href = "/friends#teams"; return; }
    ftab = "teams"; editTeam = null; rememberTab("teams"); loadFriends().then(() => fsec.scrollIntoView({ block: "nearest" }));
  };
  mine.append(fsec);
  if (!applyLocationTab()) ftab = "friends";
  const refresh = () => { teamsCount = null; loadFriends(); };
  window.addEventListener("hashchange", () => {
    const x = tabFromLocation() || "friends";
    const next = x === "teams" ? "teams" : (x === "requests" || x === "blocked" ? x : "friends");
    if (typeof window.exvs2RenderNav === "function") window.exvs2RenderNav();
    if (next === ftab) return;
    ftab = next; fpage = 1; selected.clear(); editTeam = null;
    loadFriends();
  });
  refresh();
  window.exvs2Social = { refresh };
})();
