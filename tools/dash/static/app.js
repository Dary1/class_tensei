// class_tensei dashboard client: theme toggle, timeline filters, relative times, auto-reload on change.
(function () {
  "use strict";
  var store = {
    get: function (k) { try { return window.localStorage.getItem(k); } catch (e) { return null; } },
    set: function (k, v) { try { window.localStorage.setItem(k, v); } catch (e) { /* ignore */ } },
    sget: function (k) { try { return window.sessionStorage.getItem(k); } catch (e) { return null; } },
    sset: function (k, v) { try { window.sessionStorage.setItem(k, v); } catch (e) { /* ignore */ } }
  };

  // theme: auto -> dark -> light -> auto
  var root = document.documentElement;
  var theme = store.get("ct-theme");
  if (theme === "dark" || theme === "light") root.setAttribute("data-theme", theme);

  function relTime() {
    var now = Date.now();
    document.querySelectorAll("time.rel").forEach(function (t) {
      var d = Date.parse(t.getAttribute("datetime"));
      if (isNaN(d)) return;
      var s = Math.round((now - d) / 1000), txt;
      if (s < 45) txt = "たった今";
      else if (s < 3600) txt = Math.round(s / 60) + "分前";
      else if (s < 86400) txt = Math.floor(s / 3600) + "時間前";
      else if (s < 86400 * 7) txt = Math.floor(s / 86400) + "日前";
      else return;
      if (!t.dataset.abs) t.dataset.abs = t.textContent;
      t.textContent = txt + "（" + t.dataset.abs + "）";
    });
  }

  function applyFilters() {
    var kinds = {};
    document.querySelectorAll("input.kf").forEach(function (c) { kinds[c.value] = c.checked; });
    var sel = document.getElementById("reqf");
    var req = sel ? sel.value : "";
    document.querySelectorAll("ul.timeline li.ev").forEach(function (li) {
      var show = kinds[li.dataset.kind] !== false && (!req || li.dataset.req === req);
      li.classList.toggle("hidden", !show);
    });
    store.sset("ct-filters", JSON.stringify({ kinds: kinds, req: req }));
  }

  function restoreFilters() {
    var raw = store.sget("ct-filters");
    if (!raw) return;
    try {
      var f = JSON.parse(raw);
      document.querySelectorAll("input.kf").forEach(function (c) {
        if (f.kinds && f.kinds.hasOwnProperty(c.value)) c.checked = f.kinds[c.value];
      });
      var sel = document.getElementById("reqf");
      if (sel && f.req) sel.value = f.req;
    } catch (e) { /* ignore */ }
  }

  var version = null;
  function poll() {
    fetch("version.json?t=" + Date.now(), { cache: "no-store" })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (j) {
        if (!j || !j.v) return;
        if (version && j.v !== version) {
          store.sset("ct-scroll", String(window.scrollY));
          var open = [];
          document.querySelectorAll("details[open] summary .rid").forEach(function (s) { open.push(s.textContent); });
          store.sset("ct-open", JSON.stringify(open));
          window.location.reload();
        }
      })
      .catch(function () { /* offline: try again later */ });
  }

  document.addEventListener("DOMContentLoaded", function () {
    version = document.body.getAttribute("data-version");
    var btn = document.getElementById("themebtn");
    function label() {
      var t = root.getAttribute("data-theme");
      btn.textContent = t === "dark" ? "テーマ: ダーク" : t === "light" ? "テーマ: ライト" : "テーマ: 自動";
    }
    if (btn) {
      label();
      btn.addEventListener("click", function () {
        var t = root.getAttribute("data-theme");
        var next = !t ? "dark" : t === "dark" ? "light" : "";
        if (next) root.setAttribute("data-theme", next); else root.removeAttribute("data-theme");
        store.set("ct-theme", next);
        label();
      });
    }
    restoreFilters();
    applyFilters();
    document.querySelectorAll("input.kf").forEach(function (c) { c.addEventListener("change", applyFilters); });
    var sel = document.getElementById("reqf");
    if (sel) sel.addEventListener("change", applyFilters);

    try {
      var open = JSON.parse(store.sget("ct-open") || "[]");
      document.querySelectorAll("details.req").forEach(function (d) {
        var rid = d.querySelector("summary .rid");
        if (rid && open.indexOf(rid.textContent) >= 0) d.open = true;
      });
    } catch (e) { /* ignore */ }
    var y = store.sget("ct-scroll");
    if (y) { window.scrollTo(0, parseInt(y, 10) || 0); store.sset("ct-scroll", ""); }

    relTime();
    setInterval(relTime, 30000);
    setInterval(poll, 15000);
  });
})();
