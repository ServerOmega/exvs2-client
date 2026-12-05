"use strict";
// [2026-11-22] Event mode inline in Settings > Event mode (operator only). The old /event URL redirects here.
const EV_DAYS = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
window.exvs2EventSettings = async () => {
  if (!$("#evsave") || $("#evsave").dataset.bound) return;
  $("#evsave").dataset.bound = "1";
  if (!status.operatorAccess) return banner("Operator only.", "warn");
  let st = await api("/api/op/event");
  const opts = sel => st.rules.map(r => el("option", { value: r.name, text: r.title, selected: r.name === sel }));
  const draw = () => {
    $("#evtoday").textContent = st.enabled ? `Open today: ${st.today}, ${st.opensAt} to ${st.closesAt}.` : "Off: cabs don't show EVENT mode.";
    $("#evon").checked = st.enabled; $("#evmode").value = st.mode; $("#evtimer").value = st.timerSeconds;
    $("#evfixed").replaceChildren(...opts(st.fixedRule));
    $("#evfixedwrap").hidden = st.mode !== "fixed"; $("#evweek").hidden = st.mode === "fixed";
    $("#evrows").replaceChildren(...EV_DAYS.map(d => el("tr", {}, el("td", { text: d }),
      el("td", {}, el("select", { "data-day": d }, ...opts(st.week.find(w => w.day === d)?.rule))))));
  };
  $("#evmode").addEventListener("change", () => { st.mode = $("#evmode").value; $("#evfixedwrap").hidden = st.mode !== "fixed"; $("#evweek").hidden = st.mode === "fixed"; });
  $("#evsave").addEventListener("click", e => busy(e.target, async () => {
    const week = {}; document.querySelectorAll("#evrows select").forEach(s => week[s.dataset.day] = s.value);
    st = await api("/api/op/event", { enabled: $("#evon").checked, mode: $("#evmode").value, fixedRule: $("#evfixed").value, timerSeconds: Number($("#evtimer").value), week });
    draw(); banner("Saved. Cabs use it the next time they start.");
  }));
  draw();
};

