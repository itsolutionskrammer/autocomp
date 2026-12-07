// AutoComp Weboberfläche: Anmeldung über /api/login, danach alles über denselben SignalR-Hub wie die Apps.
"use strict";

const State = { Waiting: 0, Running: 1, Done: 2, Skipped: 3, Failed: 4, Canceled: 5 };
const StateText = ["Wartet", "Läuft", "Fertig", "Übersprungen", "Fehler", "Abgebrochen"];
const StateBadge = ["", "run", "ok", "", "err", "warn"];
const LevelText = ["Detail", "Info", "Warnung", "Fehler"];
const LevelBadge = ["", "run", "warn", "err"];
const TOKEN = "autocomp.token", NAME = "autocomp.user";

const app = {
    hub: null, me: null, server: null, jobs: new Map(), paused: false, settings: null,
    page: "", connected: false, metrics: null, stats: null, statsRange: "30", log: [], logLevel: 1, logSearch: "",
    queueFilter: "all", metricsTimer: 0, renderTimer: 0,
};

// ---------- Hilfen ----------

const $ = (sel, root = document) => root.querySelector(sel);
const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const fileName = p => String(p ?? "").split(/[\\/]/).filter(Boolean).pop() ?? p;
const folderOf = p => { const s = String(p ?? ""); const i = Math.max(s.lastIndexOf("/"), s.lastIndexOf("\\")); return i > 0 ? s.slice(0, i) : s; };
const parentOf = p => { const s = String(p ?? "").replace(/[\\/]+$/, ""); const i = Math.max(s.lastIndexOf("/"), s.lastIndexOf("\\")); return i < 0 ? "" : i === 0 ? "/" : s.slice(0, i + (/^[A-Za-z]:$/.test(s.slice(0, i)) ? 1 : 0)); };
const nf = new Intl.NumberFormat("de-DE", { maximumFractionDigits: 1 });
const nf0 = new Intl.NumberFormat("de-DE", { maximumFractionDigits: 0 });
function size(b) {
    const a = Math.abs(b);
    if (a >= 2 ** 40) return nf.format(b / 2 ** 40) + " TB";
    if (a >= 2 ** 30) return nf.format(b / 2 ** 30) + " GB";
    return nf0.format(b / 2 ** 20) + " MB";
}
const rate = b => b >= 1e6 ? nf.format(b / 1e6) + " MB/s" : nf0.format(b / 1e3) + " kB/s";
function duration(s) {
    s = Math.round(s); const h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60);
    return h ? `${h} h ${String(m).padStart(2, "0")} min` : m ? `${m} min ${String(s % 60).padStart(2, "0")} s` : `${s} s`;
}
const pad = n => String(n).padStart(2, "0");
/** Der Server vergleicht Ortszeit als Text – also Ortszeit ohne Zeitzone schicken. */
const localIso = d => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
const daysAgo = n => { const d = new Date(); d.setDate(d.getDate() - n); return d; };
const time = t => new Date(t).toLocaleTimeString("de-DE", { hour: "2-digit", minute: "2-digit", second: "2-digit" });
const dateTime = t => new Date(t).toLocaleString("de-DE", { day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit" });
const errText = e => String(e?.message ?? e).replace(/^.*HubException: /, "").replace(/^An unexpected error occurred invoking '\w+' on the server\.?/, "Serverfehler.");

function toast(text, isError = false) {
    const el = document.createElement("div");
    el.className = "toast" + (isError ? " err" : "");
    el.textContent = text;
    $("#toasts").append(el);
    setTimeout(() => el.remove(), 4500);
}

async function call(method, ...args) {
    try { return await app.hub.invoke(method, ...args); }
    catch (e) { toast(errText(e), true); throw e; }
}

// ---------- Symbole (Lucide-Stil, inline) ----------

const icon = d => `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">${d}</svg>`;
const I = {
    home: icon('<path d="M3 10.5 12 3l9 7.5V20a1 1 0 0 1-1 1h-5v-6H9v6H4a1 1 0 0 1-1-1z"/>'),
    queue: icon('<path d="M8 6h13M8 12h13M8 18h13M3 6h.01M3 12h.01M3 18h.01"/>'),
    stats: icon('<path d="M3 3v18h18"/><path d="M7 16V9M12 16V5M17 16v-4"/>'),
    load: icon('<path d="M22 12h-4l-3 9L9 3l-3 9H2"/>'),
    log: icon('<path d="M14 3H6a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V9z"/><path d="M14 3v6h6M8 13h8M8 17h5"/>'),
    pause: icon('<rect x="6" y="4" width="4" height="16" rx="1"/><rect x="14" y="4" width="4" height="16" rx="1"/>'),
    play: icon('<path d="M6 4l14 8-14 8z"/>'),
    scan: icon('<path d="M21 12a9 9 0 1 1-3-6.7L21 8"/><path d="M21 3v5h-5"/>'),
    plus: icon('<path d="M12 5v14M5 12h14"/>'),
    broom: icon('<path d="M3 6h18M8 6V4h8v2M6 6l1 14h10l1-14"/>'),
    x: icon('<path d="M18 6 6 18M6 6l12 12"/>'),
    logout: icon('<path d="M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4M16 17l5-5-5-5M21 12H9"/>'),
    folder: icon('<path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>'),
    file: icon('<path d="M14 3H6a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V9z"/><path d="M14 3v6h6"/>'),
    up: icon('<path d="M12 19V5M5 12l7-7 7 7"/>'),
    alert: icon('<path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0zM12 9v4M12 17h.01"/>'),
};

const Pages = [
    { id: "", title: "Übersicht", icon: I.home, render: renderHome },
    { id: "queue", title: "Warteschlange", icon: I.queue, render: renderQueue },
    { id: "stats", title: "Statistik", icon: I.stats, render: renderStats },
    { id: "load", title: "Auslastung", icon: I.load, render: renderLoad },
    { id: "log", title: "Protokoll", icon: I.log, render: renderLog },
];

// ---------- Anmeldung ----------

function showLogin(error = "") {
    stopHub();
    document.title = "AutoComp – Anmelden";
    $("#root").innerHTML = `
        <div class="login"><form class="login-card" id="loginForm">
            <div class="brand"><img src="icon.png" alt=""><div><b>AutoComp</b><span>automatische Videokomprimierung</span></div></div>
            <h1>Anmelden</h1>
            <label for="name">Benutzername</label>
            <input type="text" id="name" autocomplete="username" required value="${esc(localStorage.getItem(NAME) ?? "")}">
            <label for="password">Passwort</label>
            <input type="password" id="password" autocomplete="current-password" required>
            <button class="btn primary" type="submit">Anmelden</button>
            <div class="error" id="loginError">${esc(error)}</div>
        </form></div>`;
    ($("#name").value ? $("#password") : $("#name")).focus();
    $("#loginForm").onsubmit = async e => {
        e.preventDefault();
        const btn = $("#loginForm button"); btn.disabled = true;
        try {
            const r = await fetch("api/login", { method: "POST", headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ name: $("#name").value.trim(), password: $("#password").value }) });
            const body = await r.json().catch(() => ({}));
            if (!r.ok || !body.token) throw new Error(body.error ?? "Anmeldung fehlgeschlagen.");
            localStorage.setItem(TOKEN, body.token);
            localStorage.setItem(NAME, $("#name").value.trim());
            await start();
        } catch (err) {
            $("#loginError").textContent = err.message === "Failed to fetch" ? "Server nicht erreichbar." : err.message;
            btn.disabled = false;
        }
    };
}

async function logout() {
    try { await app.hub?.invoke("Logout"); } catch { /* egal: Token wird ohnehin verworfen */ }
    localStorage.removeItem(TOKEN);
    showLogin();
}

// ---------- Verbindung ----------

function stopHub() {
    clearInterval(app.metricsTimer);
    const h = app.hub; app.hub = null;
    h?.stop();
}

async function start() {
    stopHub();
    const hub = new signalR.HubConnectionBuilder()
        .withUrl("hub", { accessTokenFactory: () => localStorage.getItem(TOKEN) ?? "" })
        .withAutomaticReconnect({ nextRetryDelayInMilliseconds: c => is401(c.retryReason) ? null : Math.min(1000 * (c.previousRetryCount + 1), 5000) }) // endlos, außer Anmeldung abgelaufen
        .configureLogging(signalR.LogLevel.None)
        .build();
    app.hub = hub;
    hub.on("JobChanged", j => { app.jobs.set(j.id, j); scheduleRender(); });
    hub.on("JobRemoved", id => { app.jobs.delete(id); scheduleRender(); });
    hub.on("PausedChanged", p => { app.paused = p; scheduleRender(); });
    hub.on("SettingsChanged", json => { app.settings = JSON.parse(json); });
    hub.on("StatsChanged", () => { app.stats = null; if (app.page === "" || app.page === "stats") loadStats(); });
    hub.on("LogWritten", e => {
        app.log.unshift(e);
        if (app.log.length > 5000) app.log.length = 5000;
        if (app.page === "log") scheduleRender();
    });
    hub.on("ServerUpdating", v => toast(`Server wird auf ${v} aktualisiert – die Seite verbindet sich danach neu.`));
    hub.onreconnecting(() => { app.connected = false; renderShell(); });
    hub.onreconnected(async () => { await loadState(); });
    hub.onclose(() => { if (app.hub === hub) { app.connected = false; renderShell(); setTimeout(() => app.hub === hub && start(), 5000); } });
    try {
        await hub.start();
        await loadState();
    } catch (e) {
        if (app.hub !== hub) return;
        if (is401(e)) { localStorage.removeItem(TOKEN); showLogin("Anmeldung abgelaufen – bitte neu anmelden."); return; }
        app.connected = false;
        renderShell();
        setTimeout(() => app.hub === hub && start(), 5000);
    }
}

const is401 = e => e?.statusCode === 401 || /401|Unauthorized/.test(String(e));

async function loadState() {
    const s = await app.hub.invoke("GetState");
    app.me = s.me; app.server = s.server; app.paused = s.paused;
    app.settings = JSON.parse(s.settings);
    app.jobs = new Map(s.jobs.map(j => [j.id, j]));
    app.connected = true;
    app.log = await app.hub.invoke("GetLog", localIso(daysAgo(2))).catch(() => []);
    app.stats = null;
    route(); // lädt Statistik/Auslastung der offenen Seite
}

// ---------- Gerüst ----------

function route() {
    const id = location.hash.replace(/^#\/?/, "");
    app.page = Pages.some(p => p.id === id) ? id : "";
    clearInterval(app.metricsTimer);
    if (app.connected && (app.page === "" || app.page === "load")) {
        loadMetrics();
        app.metricsTimer = setInterval(loadMetrics, 5000);
    }
    if (app.connected && (app.page === "" || app.page === "stats") && !app.stats) loadStats();
    renderShell();
}

function renderShell() {
    if (!localStorage.getItem(TOKEN)) return;
    let shell = $(".shell");
    if (!shell) {
        $("#root").innerHTML = `
            <div class="shell">
                <aside class="side">
                    <div class="brand"><img src="icon.png" alt=""><div><b>AutoComp</b><span id="serverName"></span></div></div>
                    <nav class="nav">${Pages.map(p => `<a href="#/${p.id}" data-page="${p.id}">${p.icon}<span>${p.title}</span></a>`).join("")}</nav>
                    <div class="me"><div class="small muted">Angemeldet als</div><b id="meName"></b>
                        <button class="btn" id="logoutBtn">${I.logout} Abmelden</button></div>
                </aside>
                <main class="main" id="main"></main>
            </div>`;
        $("#logoutBtn").onclick = logout;
        shell = $(".shell");
    }
    for (const a of shell.querySelectorAll(".nav a")) a.classList.toggle("active", a.dataset.page === app.page);
    $("#serverName").textContent = app.server ? `${app.server.machine} · v${app.server.version}` : "";
    $("#meName").textContent = app.me ? `${app.me.name} (${app.me.role})` : "";
    const page = Pages.find(p => p.id === app.page);
    document.title = `AutoComp – ${page.title}`;
    const main = $("#main");
    const banner = app.connected ? "" : `<div class="banner">${I.alert}<span>Keine Verbindung zum Server – verbinde neu …</span></div>`;
    const scroll = window.scrollY;
    const focus = document.activeElement?.id, sel = [document.activeElement?.selectionStart, document.activeElement?.selectionEnd];
    main.innerHTML = banner + (app.server ? page.render() : `<div class="empty">Verbinde …</div>`);
    page.bind?.(main);
    if (focus && document.getElementById(focus)) { const el = document.getElementById(focus); el.focus(); try { el.setSelectionRange(...sel); } catch { } }
    window.scrollTo(0, scroll);
}

/** Viele Job-Änderungen pro Sekunde → höchstens alle 250 ms neu zeichnen. */
function scheduleRender() {
    if (app.renderTimer) return;
    app.renderTimer = setTimeout(() => { app.renderTimer = 0; if (!$("#browser")) renderShell(); }, 250);
}

const head = (title, actions = "") => `<div class="head"><h1>${title}</h1><div class="actions">${actions}</div></div>`;

// ---------- Übersicht ----------

function jobsOf(...states) { return [...app.jobs.values()].filter(j => states.includes(j.state)); }

function ring(pct) {
    const r = 30, c = 2 * Math.PI * r;
    return `<svg class="ring" viewBox="0 0 72 72"><circle cx="36" cy="36" r="${r}" fill="none" stroke="var(--bg-2)" stroke-width="7"/>
        <circle cx="36" cy="36" r="${r}" fill="none" stroke="url(#rg)" stroke-width="7" stroke-linecap="round"
            stroke-dasharray="${c * pct / 100} ${c}" transform="rotate(-90 36 36)"/>
        <defs><linearGradient id="rg"><stop offset="0" stop-color="var(--accent)"/><stop offset="1" stop-color="var(--accent-2)"/></linearGradient></defs>
        <text x="36" y="41" text-anchor="middle" font-size="15" font-weight="700" fill="currentColor">${nf0.format(pct)}%</text></svg>`;
}

function renderHome() {
    const running = jobsOf(State.Running);
    const waiting = jobsOf(State.Waiting);
    const failed = jobsOf(State.Failed);
    const t = app.stats?.totals;
    const last = app.metrics?.samples?.at(-1);
    const statusPill = app.paused ? `<span class="pill"><span class="dot warn"></span>Pausiert</span>`
        : running.length ? `<span class="pill"><span class="dot ok"></span>Komprimiert</span>` : `<span class="pill"><span class="dot"></span>Bereit</span>`;
    const current = running.length ? running.map(j => `
        <div class="card current">${ring(j.progress)}
            <div class="grow"><div class="small muted">Wird gerade komprimiert</div>
                <div class="file ellipsis" title="${esc(j.input)}">${esc(fileName(j.input))}</div>
                <div class="small muted ellipsis">${esc(j.status)}${j.detail ? " · " + esc(j.detail) : ""}</div></div></div>`).join("")
        : `<div class="card current"><div class="grow"><div class="file">${app.paused ? "Warteschlange pausiert" : "Gerade nichts zu tun"}</div>
            <div class="small muted">${app.paused ? "Neue Dateien werden eingereiht, aber erst nach dem Fortsetzen komprimiert." : `Überwacht ${app.settings?.Folders?.length ?? 0} Ordner – neue Videos werden automatisch komprimiert.`}</div></div>
            <button class="btn primary" data-act="${app.paused ? "resume" : "add"}">${app.paused ? I.play + " Fortsetzen" : I.plus + " Dateien hinzufügen"}</button></div>`;
    const recent = (app.stats?.recent ?? []).slice(0, 8);
    return head("Übersicht", statusPill) + `<div class="split"><div class="col">` + current + `
        <div class="grid g4">
            ${kpi("Warteschlange", waiting.length, waiting.length === 1 ? "Datei wartet" : "Dateien warten")}
            ${kpi("Gespart (30 Tage)", t ? size(t.saved) : "–", t ? `${t.done} Dateien · ${t.before ? nf0.format(100 - 100 * t.after / t.before) : 0} % kleiner` : "")}
            ${kpi("Prozessor", last ? nf0.format(last.cpu) + " %" : "–", last?.temp != null ? `${nf0.format(last.temp)} °C` : app.metrics?.note ? "nur Linux-Server" : "")}
            ${kpi("Fehler", failed.length, failed.length ? `<a href="#/queue" data-filter="err">ansehen</a>` : "alles in Ordnung")}
        </div>
        <div class="grid g2">
            <div class="card"><div class="card-head"><h2>Prozessor – letzte Stunde</h2></div>${chart(app.metrics?.samples?.map(s => s.cpu) ?? [], 100, "small")}</div>
            <div class="card"><div class="card-head"><h2>Netzwerk – letzte Stunde</h2><div class="legend"><span><i></i>empfangen</span><span><i class="out"></i>gesendet</span></div></div>
                ${netChart("small")}</div>
        </div></div>
        <div class="col aside"><div class="card"><div class="card-head"><h2>Zuletzt fertig</h2><a class="small" style="margin-left:auto" href="#/stats">Statistik →</a></div>
            ${recent.length ? `<div class="list">${recent.map(recentRow).join("")}</div>` : `<div class="empty">Noch nichts komprimiert.</div>`}</div></div></div>`;
}

const kpi = (label, value, sub) => `<div class="card kpi"><div class="label">${label}</div><div class="value mono">${esc(value)}</div><div class="sub">${sub}</div></div>`;

function recentRow(r) {
    const badge = r.state === "Fertig" ? "ok" : r.state === "Fehler" ? "err" : "warn";
    const ratio = r.outSize != null && r.inSize ? ` → ${size(r.outSize)} (${nf0.format(100 * r.outSize / r.inSize)} %)` : "";
    return `<div class="row"><span class="badge ${badge}">${esc(r.state)}</span>
        <div class="grow"><div class="title ellipsis" title="${esc(r.file)}">${esc(fileName(r.file))}</div>
            <div class="small muted ellipsis">${size(r.inSize)}${ratio}${r.seconds ? " · " + duration(r.seconds) : ""}${r.status && r.state !== "Fertig" ? " · " + esc(r.status) : ""}</div></div>
        <div class="small muted hide-sm">${dateTime(r.finished)}</div></div>`;
}

// ---------- Warteschlange ----------

function renderQueue() {
    const all = [...app.jobs.values()];
    const order = { [State.Running]: 0, [State.Waiting]: 1 };
    const filters = {
        all: ["Alle", () => true],
        active: ["Aktiv", j => j.state <= State.Running],
        done: ["Fertig", j => j.state === State.Done || j.state === State.Skipped],
        err: ["Fehler", j => j.state === State.Failed || j.state === State.Canceled],
    };
    const list = all.filter(filters[app.queueFilter][1]).sort((a, b) => (order[a.state] ?? 2) - (order[b.state] ?? 2));
    const actions = `
        <button class="btn" data-act="${app.paused ? "resume" : "pause"}">${app.paused ? I.play + " Fortsetzen" : I.pause + " Pausieren"}</button>
        <button class="btn" data-act="scan">${I.scan} Ordner scannen</button>
        <button class="btn" data-act="clear">${I.broom} Fertige entfernen</button>
        <button class="btn primary" data-act="add">${I.plus} Hinzufügen</button>`;
    return head("Warteschlange", actions) + `
        <div class="filters chips">${Object.entries(filters).map(([k, [t, f]]) =>
            `<button class="chip ${app.queueFilter === k ? "active" : ""}" data-filter="${k}">${t} <span class="muted">${all.filter(f).length}</span></button>`).join("")}</div>
        <div class="card">${list.length ? `<div class="list multi">${list.map(jobRow).join("")}</div>`
            : `<div class="empty">${all.length ? "Nichts in dieser Ansicht." : "Die Warteschlange ist leer."}</div>`}</div>`;
}

function jobRow(j) {
    const cancel = j.state <= State.Running ? `<button class="btn icon danger" title="Abbrechen" data-cancel="${esc(j.id)}">${I.x}</button>` : "";
    const progress = j.state === State.Running ? `<div class="bar"><i style="width:${j.progress}%"></i></div>` : "";
    return `<div class="row"><span class="badge ${StateBadge[j.state]}">${StateText[j.state]}</span>
        <div class="grow"><div class="title ellipsis" title="${esc(j.input)}">${esc(fileName(j.input))}</div>
            <div class="small muted ellipsis">${esc(folderOf(j.input))}</div>
            <div class="small ellipsis">${esc(j.status)}${j.detail ? ` <span class="muted">· ${esc(j.detail)}</span>` : ""}</div>${progress}</div>
        <div class="small muted hide-sm">${esc(j.user ?? "")}</div>${cancel}</div>`;
}

function bindQueueActions(main) {
    main.querySelectorAll("[data-act]").forEach(b => b.onclick = () => ({
        pause: () => call("SetPaused", true), resume: () => call("SetPaused", false),
        scan: () => call("Scan").then(() => toast("Überwachte Ordner werden gescannt …")),
        clear: () => call("ClearFinished"), add: () => openBrowser(),
    })[b.dataset.act]());
    main.querySelectorAll("[data-filter]").forEach(b => b.onclick = e => { e.preventDefault(); app.queueFilter = b.dataset.filter; location.hash = "#/queue"; renderShell(); });
    main.querySelectorAll("[data-cancel]").forEach(b => b.onclick = () => call("Cancel", b.dataset.cancel));
}
Pages[0].bind = Pages[1].bind = bindQueueActions;

// ---------- Dateiauswahl auf dem Server ----------

async function openBrowser() {
    const chosen = new Set();
    const overlay = document.createElement("div");
    overlay.className = "overlay"; overlay.id = "browser";
    overlay.innerHTML = `<div class="dialog" role="dialog" aria-modal="true" aria-label="Dateien hinzufügen">
        <header><h2>Dateien oder Ordner hinzufügen</h2><div class="small muted">Ordner werden mit allen Videos darin eingereiht.</div>
            <div class="path"><button class="btn icon" id="bUp" title="Nach oben">${I.up}</button><input type="text" id="bPath" spellcheck="false"></div></header>
        <div class="entries" id="bList"></div>
        <footer><span class="small muted grow" id="bCount"></span><button class="btn" id="bCancel">Abbrechen</button>
            <button class="btn primary" id="bAdd" disabled>Hinzufügen</button></footer></div>`;
    document.body.append(overlay);
    const close = () => { overlay.remove(); renderShell(); };
    let current = "";
    const count = () => { $("#bCount").textContent = chosen.size ? `${chosen.size} ausgewählt` : ""; $("#bAdd").disabled = !chosen.size; };
    async function show(path) {
        let entries;
        try { entries = await app.hub.invoke("ListDir", path); }
        catch (e) { toast(errText(e), true); return; }
        current = path;
        $("#bPath").value = path;
        $("#bList").innerHTML = entries.length ? entries.map((e, i) => `
            <label class="entry ${e.isDir ? "dir" : ""}" data-i="${i}">
                <input type="checkbox" ${chosen.has(e.path) ? "checked" : ""}>${e.isDir ? I.folder : I.file}
                <span class="grow ellipsis">${esc(e.name)}</span><span class="small muted">${e.isDir ? "" : size(e.size)}</span></label>`).join("")
            : `<div class="empty">Keine Videos oder Ordner hier.</div>`;
        $("#bList").querySelectorAll(".entry").forEach(el => {
            const e = entries[+el.dataset.i];
            el.querySelector("input").onchange = ev => { ev.target.checked ? chosen.add(e.path) : chosen.delete(e.path); count(); };
            if (e.isDir) el.querySelector("span").onclick = ev => { ev.preventDefault(); show(e.path); };
        });
    }
    $("#bUp").onclick = () => current && show(parentOf(current));
    $("#bPath").onkeydown = e => { if (e.key === "Enter") show($("#bPath").value.trim()); };
    $("#bCancel").onclick = close;
    overlay.onclick = e => { if (e.target === overlay) close(); };
    overlay.onkeydown = e => { if (e.key === "Escape") close(); };
    $("#bAdd").onclick = async () => {
        await call("Add", [...chosen]);
        toast(`${chosen.size} ${chosen.size === 1 ? "Eintrag" : "Einträge"} eingereiht.`);
        close();
    };
    const folders = app.settings?.Folders ?? [];
    await show(folders.length ? folders[0].Path : "");
    $("#bPath").focus();
}

// ---------- Statistik ----------

const Ranges = { "7": "7 Tage", "30": "30 Tage", "365": "12 Monate", "all": "Gesamt" };

async function loadStats() {
    const since = app.page === "stats" && app.statsRange === "all" ? new Date(2000, 0, 1) : daysAgo(app.page === "stats" ? +app.statsRange : 30);
    const range = app.page === "stats" ? app.statsRange : "30";
    try {
        app.stats = await app.hub.invoke("GetStats", localIso(since));
        app.stats.range = range;
    } catch { app.stats = null; }
    if (app.page === "" || app.page === "stats") scheduleRender();
}

function renderStats() {
    const chips = `<div class="chips">${Object.entries(Ranges).map(([k, t]) => `<button class="chip ${app.statsRange === k ? "active" : ""}" data-range="${k}">${t}</button>`).join("")}</div>`;
    const s = app.stats;
    if (!s || s.range !== app.statsRange) return head("Statistik", chips) + `<div class="empty">Lade …</div>`;
    const t = s.totals;
    const months = [...s.byMonth].reverse().slice(-12);
    const maxSaved = Math.max(1, ...months.map(m => m.before - m.after));
    const monthName = k => new Date(k + "-01T00:00:00").toLocaleDateString("de-DE", { month: "short", year: "2-digit" });
    return head("Statistik", chips) + `
        <div class="grid g4">
            ${kpi("Gespart", size(t.saved), t.before ? `${nf0.format(100 - 100 * t.after / t.before)} % kleiner` : "")}
            ${kpi("Komprimiert", t.done, `${size(t.before)} → ${size(t.after)}`)}
            ${kpi("Rechenzeit", t.seconds ? duration(t.seconds) : "–", t.done ? `Ø ${duration(t.seconds / Math.max(1, t.done + t.discarded))} pro Datei` : "")}
            ${kpi("Verworfen / Fehler", `${t.discarded} / ${t.failed}`, `${t.canceled} abgebrochen`)}
        </div>
        <div class="split"><div class="col"><div class="grid g2">
            <div class="card"><h2>Gespart pro Monat</h2>${months.length ? `<div class="months">${months.map(m => `
                <div class="m" title="${esc(m.name)}: ${size(m.before - m.after)} gespart, ${m.files} Dateien"><i style="height:${Math.max(1, 100 * (m.before - m.after) / maxSaved)}%"></i><span>${monthName(m.name)}</span></div>`).join("")}</div>` : `<div class="empty">Keine Daten.</div>`}</div>
            <div class="card"><h2>Nach Profil</h2>${s.byProfile.length ? `<div class="table-wrap"><table>
                <tr><th>Profil</th><th class="num">Dateien</th><th class="num">Gespart</th><th class="num">Größe danach</th></tr>
                ${s.byProfile.map(p => `<tr><td>${esc(p.name)}</td><td class="num">${p.files}</td><td class="num">${size(p.before - p.after)}</td><td class="num">${p.before ? nf0.format(100 * p.after / p.before) + " %" : "–"}</td></tr>`).join("")}
                </table></div>` : `<div class="empty">Keine Daten.</div>`}</div>
        </div></div>
        <div class="col aside"><div class="card"><h2>Verlauf</h2>${s.recent.length ? `<div class="list">${s.recent.slice(0, 100).map(recentRow).join("")}</div>` : `<div class="empty">Keine Daten.</div>`}</div></div></div>`;
}
Pages[2].bind = main => main.querySelectorAll("[data-range]").forEach(b => b.onclick = () => { app.statsRange = b.dataset.range; renderShell(); loadStats(); });

// ---------- Auslastung ----------

async function loadMetrics() {
    try { app.metrics = await app.hub.invoke("GetMetrics"); }
    catch { if (!app.connected) return; app.metrics = { samples: [], disks: [], note: "Die Auslastung zeigt erst ein aktualisierter Server (ab 2.5)." }; }
    if ((app.page === "" || app.page === "load") && !$("#browser")) renderShell();
}

const KEEP = 720;
let chartId = 0;
/** Neueste Werte rechts, eine Stunde = volle Breite (wie in den Apps). */
function chart(values, max, cls = "", series2 = null) {
    const id = "g" + chartId++;
    const pts = v => v.map((x, i) => `${KEEP - v.length + i},${100 - Math.min(100, 100 * x / max)}`).join(" ");
    const area = values.length > 1 ? `<path class="area" fill="url(#${id})" d="M${KEEP - values.length},100 L${pts(values).replaceAll(" ", " L")} L${KEEP - 1},100 Z"/>` : "";
    return `<svg class="chart ${cls}" viewBox="0 0 ${KEEP - 1} 100" preserveAspectRatio="none" aria-hidden="true">
        <defs><linearGradient id="${id}" x1="0" x2="0" y1="0" y2="1"><stop offset="0" stop-color="var(--accent-2)" stop-opacity=".35"/><stop offset="1" stop-color="var(--accent-2)" stop-opacity="0"/></linearGradient></defs>
        <line class="base" x1="0" x2="${KEEP}" y1="100" y2="100"/>${area}
        ${values.length > 1 ? `<polyline class="line" points="${pts(values)}"/>` : ""}
        ${series2?.length > 1 ? `<polyline class="line out" points="${pts(series2)}"/>` : ""}</svg>`;
}
function netMax(s) { return Math.max(1e6, ...s.map(x => Math.max(x.netIn, x.netOut))) * 1.2; }
function netChart(cls = "") {
    const s = app.metrics?.samples ?? [];
    return chart(s.map(x => x.netIn), netMax(s), cls, s.map(x => x.netOut));
}

function renderLoad() {
    const m = app.metrics;
    if (!m) return head("Auslastung") + `<div class="empty">Lade …</div>`;
    if (m.note) return head("Auslastung") + `<div class="card empty">${esc(m.note)}</div>`;
    const s = m.samples, last = s.at(-1);
    const hasTemp = s.some(x => x.temp != null);
    const card = (title, now, sub, body) => `<div class="card"><div class="card-head"><h2>${title}</h2><span class="now mono">${now}</span></div><div class="small muted">${sub}</div>${body}</div>`;
    return head("Auslastung", `<span class="small muted">${esc(app.server.machine)} · letzte Stunde, alle 5 s · ${m.cores} Kerne${s.length < 2 ? " · sammelt erste Werte …" : ""}</span>`) + `
        <div class="grid g2 charts">
            ${card("Prozessor", last ? nf0.format(last.cpu) + " %" : "–", "0 – 100 %", chart(s.map(x => x.cpu), 100))}
            ${card("Arbeitsspeicher", last ? nf0.format(last.memory) + " %" : "–", last ? `${size(m.memoryTotal * last.memory / 100)} von ${size(m.memoryTotal)} belegt` : "", chart(s.map(x => x.memory), 100))}
            ${card("Netzwerk", last ? `↓ ${rate(last.netIn)} ↑ ${rate(last.netOut)}` : "–",
                `<span class="legend"><span><i></i>empfangen</span><span><i class="out"></i>gesendet</span><span>bis ${rate(netMax(s))}</span></span>`, netChart())}
            ${hasTemp ? card("Temperatur (CPU)", last?.temp != null ? nf0.format(last.temp) + " °C" : "–", "0 – 100 °C", chart(s.map(x => x.temp ?? 0), 100)) : ""}
        </div>
        <div class="card"><h2>Speicherplatz</h2>${m.disks.length ? `<div class="list">${m.disks.map(d => {
            const used = d.total ? 100 * (d.total - d.free) / d.total : 0;
            return `<div class="row"><div class="grow"><div style="display:flex;gap:12px"><span class="title grow ellipsis">${esc(d.path)}</span>
                <span class="small muted">${size(d.free)} frei von ${size(d.total)}</span></div>
                <div class="bar big"><i style="width:${used}%;${used > 90 ? "background:var(--err)" : ""}"></i></div></div></div>`;
        }).join("")}</div>` : `<div class="empty">Keine Ordner eingerichtet.</div>`}</div>`;
}

// ---------- Protokoll ----------

function renderLog() {
    const q = app.logSearch.toLowerCase();
    const rows = app.log.filter(e => e.level >= app.logLevel && (!q || `${e.message} ${e.file ?? ""} ${e.area} ${e.user ?? ""}`.toLowerCase().includes(q)));
    const levels = [[0, "Alles"], [1, "Info"], [2, "Warnungen"], [3, "Fehler"]];
    return head("Protokoll", `<span class="small muted">letzte 2 Tage</span>`) + `
        <div class="filters"><input type="search" id="logSearch" placeholder="Suchen (Datei, Meldung, Benutzer) …" value="${esc(app.logSearch)}">
            <div class="chips">${levels.map(([l, t]) => `<button class="chip ${app.logLevel === l ? "active" : ""}" data-level="${l}">${t}</button>`).join("")}</div></div>
        <div class="card log">${rows.length ? `<div class="list">${rows.slice(0, 400).map(e => `
            <div class="row"><span class="time">${dateTime(e.time).replace(",", "")}:${pad(new Date(e.time).getSeconds())}</span>
                <span class="badge ${LevelBadge[e.level]}">${LevelText[e.level]}</span>
                <div class="grow"><div>${esc(e.message)}</div>
                    <div class="area">${esc(e.area)}${e.user ? " · " + esc(e.user) : ""}${e.file ? ` · <span title="${esc(e.file)}">${esc(fileName(e.file))}</span>` : ""}</div></div></div>`).join("")}</div>
            ${rows.length > 400 ? `<div class="empty small">${rows.length - 400} ältere Einträge – Suche eingrenzen.</div>` : ""}`
            : `<div class="empty">Keine Einträge.</div>`}</div>`;
}
Pages[4].bind = main => {
    main.querySelectorAll("[data-level]").forEach(b => b.onclick = () => { app.logLevel = +b.dataset.level; renderShell(); });
    $("#logSearch").oninput = e => { app.logSearch = e.target.value; scheduleRender(); };
};

// ---------- Start ----------

window.addEventListener("hashchange", route);
if (localStorage.getItem(TOKEN)) { route(); start(); } else showLogin();
