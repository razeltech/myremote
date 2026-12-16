"use strict";
const $ = (s, root = document) => root.querySelector(s);
const $$ = (s, root = document) => [...root.querySelectorAll(s)];

/* ───────── Theme: MyRemote DarkTheme.xaml (default) / LightTheme.xaml + matching screenshots ───────── */
const themeToggle = $("[data-theme-toggle]");
const themeMeta = $('meta[name="theme-color"]');

function applyTheme(theme) {
  document.documentElement.setAttribute("data-theme", theme);
  if (themeToggle) themeToggle.textContent = theme === "dark" ? "Light" : "Dark";
  if (themeMeta) themeMeta.setAttribute("content", theme === "dark" ? "#0F1115" : "#F4F6F9");
  for (const img of $$("[data-src-dark][data-src-light]")) {
    const targetSrc = theme === "light" ? img.dataset.srcLight : img.dataset.srcDark;
    if (targetSrc && img.getAttribute("src") !== targetSrc) {
      img.setAttribute("src", targetSrc);
    }
  }
  try { localStorage.setItem("myremote-theme", theme); } catch { /* no storage */ }
}

let savedTheme = "dark";
try {
  const t = localStorage.getItem("myremote-theme");
  if (t === "light" || t === "dark") savedTheme = t;
} catch { /* no storage */ }
applyTheme(savedTheme);

if (themeToggle) {
  themeToggle.addEventListener("click", () => {
    const next = document.documentElement.getAttribute("data-theme") === "dark" ? "light" : "dark";
    applyTheme(next);
  });
}

/* ───────── Versions: live from GitHub Releases, with clean static fallback ───────── */
const REPO = "razeltech/myremote";
const CACHE = "myremote-releases", CACHE_MINUTES = 10;
const FALLBACK_RELEASES = [
  {
    version: "1.1.2",
    preview: false,
    date: "2026-12-16T16:10:00Z",
    notes: "https://github.com/razeltech/myremote/releases/tag/v1.1.2",
    file: "https://github.com/razeltech/myremote/releases/download/v1.1.2/MyRemote-1.1.2.exe",
    assetName: "MyRemote-1.1.2.exe",
    size: 82536671,
    sha256: "61670291ea37c6291dab819f7d73ae89920cc972201cc049ed121287659b0060"
  },
  {
    version: "1.1.1",
    preview: false,
    date: "2026-12-16T15:50:19Z",
    notes: "https://github.com/razeltech/myremote/releases/tag/v1.1.1",
    file: "https://github.com/razeltech/myremote/releases/download/v1.1.1/MyRemote.exe",
    assetName: "MyRemote.exe",
    size: 82532252,
    sha256: "c80a105164b0879590ce6de90efdae05932b2570794049c77f15f11e8e1191b4"
  },
  {
    version: "1.1.0",
    preview: false,
    date: "2026-12-16T05:56:52Z",
    notes: "https://github.com/razeltech/myremote/releases/tag/v1.1.0",
    file: "https://github.com/razeltech/myremote/releases/download/v1.1.0/MyRemote.exe",
    assetName: "MyRemote.exe",
    size: 82523504,
    sha256: "4f180b63f9f5a47f37ca98a1892e746364fd358977f064204e9ffbd27d806f63"
  },
  {
    version: "1.0.0",
    preview: false,
    date: "2026-11-30T11:42:45Z",
    notes: "https://github.com/razeltech/myremote/releases/tag/v1.0.0",
    file: "https://github.com/razeltech/myremote/releases/download/v1.0.0/MyRemote.exe",
    assetName: "MyRemote.exe",
    size: 82339314,
    sha256: "8f7b1662a5d9539725536aae7ac138c60f72b26e96f820dda66dc84f726c2fef"
  }
];

async function loadReleases() {
  let cached = null;
  try { cached = JSON.parse(localStorage.getItem(CACHE)); } catch { /* no storage */ }
  if (cached && Date.now() - cached.at < CACHE_MINUTES * 60000 && cached.list?.length) return cached.list;
  try {
    const answer = await fetch(`https://api.github.com/repos/${REPO}/releases?per_page=50`, {
      headers: { Accept: "application/vnd.github+json" }
    });
    if (!answer.ok) throw new Error(answer.status);
    const list = (await answer.json()).filter(r => !r.draft).map(r => {
      const exe = r.assets.find(a => /\.exe$/i.test(a.name));
      return {
        version: r.tag_name.replace(/^v/i, ""),
        preview: r.prerelease,
        date: r.published_at,
        notes: r.html_url,
        file: exe?.browser_download_url,
        assetName: exe?.name,
        size: exe?.size,
        sha256: exe?.digest?.replace("sha256:", "")
      };
    }).filter(r => r.file?.startsWith(`https://github.com/${REPO}/releases/download/`) && r.notes.startsWith(`https://github.com/${REPO}/`));
    list.sort((a, b) => compareVersions(b.version, a.version));
    if (list.length > 0) {
      try { localStorage.setItem(CACHE, JSON.stringify({ at: Date.now(), list })); } catch { /* no storage */ }
      return list;
    }
    return FALLBACK_RELEASES;
  } catch {
    return cached?.list?.length ? cached.list : FALLBACK_RELEASES;
  }
}

function compareVersions(a, b) {
  const x = a.split(/[.-]/), y = b.split(/[.-]/);
  for (let i = 0; i < 3; i++) {
    const d = (parseInt(x[i]) || 0) - (parseInt(y[i]) || 0);
    if (d) return d;
  }
  return 0;
}

const day = iso => new Date(iso).toLocaleDateString("en-GB", { day: "numeric", month: "long", year: "numeric" });
const megabytes = bytes => `${Math.round(bytes / 1e6)} MB`;

function element(tag, text, props = {}) {
  const e = Object.assign(document.createElement(tag), props);
  if (text) e.textContent = text;
  return e;
}

function showReleases(list) {
  const latest = list.find(r => !r.preview) || list[0];
  for (const tag of $$("[data-since]")) {
    const since = tag.dataset.since;
    tag.textContent = latest && compareVersions(latest.version, since) < 0
      ? `Coming in version ${since}.`
      : `Since version ${since}.`;
  }
  if (!latest) return;

  for (const a of $$("[data-latest-link]")) a.href = latest.file;
  for (const s of $$("[data-latest-version]")) s.textContent = latest.version;
  const exeName = latest.assetName || `MyRemote-${latest.version}.exe`;
  const bigBtn = $("[data-latest-btn]");
  if (bigBtn) bigBtn.textContent = `Download ${exeName}`;
  const sumCmd = $("[data-sum-cmd]");
  if (sumCmd) sumCmd.textContent = `Get-FileHash .\\${exeName}`;
  $("[data-latest-line]").textContent = `Version ${latest.version}, ${day(latest.date)}`;
  $("[data-latest-big]").textContent = `Version ${latest.version}`;
  $("[data-latest-meta]").textContent = `Latest version, from ${day(latest.date)}. One file, ${megabytes(latest.size)}, for Windows 10 and 11 (64-bit). Nothing to install.`;
  if (latest.sha256) {
    $("[data-sum-value]").textContent = latest.sha256.toUpperCase();
    $("[data-sum]").hidden = false;
  }

  $("[data-releases]").replaceChildren(...list.map(r => {
    const row = element("li");
    const name = element("b", r.version);
    if (r === latest) name.append(element("span", "Latest"));
    else name.append(element("span", r.preview ? "Preview" : "Archive", { className: "old" }));
    const meta = element("p", `${day(r.date)}, ${megabytes(r.size)}. `, { className: "meta" });
    meta.append(element("a", "What’s new", { href: r.notes, ariaLabel: `What’s new in ${r.version}` }));
    row.append(name, element("a", "Download", { href: r.file, ariaLabel: `Download version ${r.version}` }), meta);
    return row;
  }));
}

showReleases(FALLBACK_RELEASES);
loadReleases().then(showReleases);
$("[data-notwin]").hidden = /Windows/i.test(navigator.userAgent);

/* ───────── The story: scroll position → one scene and a progress inside it (0…1) ───────── */
const SCENES = 7;
const ID = "482-910-334";
const story = $(".story"), scene = $(".scene"), stage = $(".stage"), caps = $$(".cap");
const rail = $(".cable .rail"), live = $(".cable .live"), parcel = $(".parcel");
const calm = matchMedia("(prefers-reduced-motion: reduce)"), tallEnough = matchMedia("(min-height: 560px)");

$(".mirror").append($(".theirs .desk").cloneNode(true));
const desks = $$(".desk"), pointers = $$(".pointer");

let still = 3;
let current = -1, declined = false, frame = 0;

const span = (t, from, to) => Math.min(1, Math.max(0, (t - from) / (to - from)));
const ease = t => t * t * (3 - 2 * t);
const flag = (name, on) => scene.toggleAttribute(`data-${name}`, on);

function place(e) {
  const r = { left: 0, top: 0, width: e.offsetWidth, height: e.offsetHeight };
  for (let o = e; o && o !== stage; o = o.offsetParent) { r.left += o.offsetLeft; r.top += o.offsetTop; }
  r.bottom = r.top + r.height;
  return r;
}

function layoutCable() {
  const box = { left: 0, top: 0, height: stage.offsetHeight };
  const a = place($(".theirs .screen")), b = place($(".yours .screen"));
  const x = r => r.left - box.left + r.width / 2;
  let d;
  if (b.top > a.bottom - 10) {
    const y1 = place($(".theirs figcaption")).bottom, y2 = b.top;
    d = `M${x(a)} ${y1} L${x(b)} ${y2}`;
    const text = Math.max(...caps.slice(1).map(c => c.offsetHeight));
    const room = stage.offsetHeight + $(".captions").offsetHeight - text - 8;
    stage.style.setProperty("--zoom", Math.max(1, Math.min(stage.offsetWidth / a.width, room / stage.offsetHeight)));
  } else {
    const y = a.bottom - box.top + 38, low = y + Math.min(72, Math.max(34, box.height - y));
    d = `M${x(a)} ${y} C${x(a)} ${low} ${x(a) + (x(b) - x(a)) * .25} ${low} ${(x(a) + x(b)) / 2} ${low} S${x(b)} ${low} ${x(b)} ${y}`;
  }
  rail.setAttribute("d", d);
  live.setAttribute("d", d);
}

function setCable(dash) { live.style.strokeDasharray = dash; }

function movePointer(t) {
  for (const p of pointers) {
    const desk = p.parentElement, button = $(".fake", desk);
    const to = {
      x: button.offsetLeft + button.parentElement.offsetLeft + button.offsetWidth * .6,
      y: button.offsetTop + button.parentElement.offsetTop + button.offsetHeight * .5
    };
    const from = { x: desk.clientWidth * .44, y: desk.clientHeight * .84 };
    p.style.transform = `translate(${from.x + (to.x - from.x) * t}px, ${from.y + (to.y - from.y) * t}px)`;
  }
}

function draw(n, t) {
  if (n !== current) {
    current = n;
    declined = false;
    scene.dataset.scene = n;
    if (n !== 3) {
      flag("nocontrol", false);
      $("[data-perm=control]").setAttribute("aria-pressed", true);
    }
    caps.forEach((c, i) => c.classList.toggle("on", i === n));
  }
  if (calm.matches) t = n === 5 ? .4 : 1;

  flag("declined", n === 2 && declined);
  let link = n >= 2 && n <= 5 ? "on" : null, dash = "100 0";
  let typed = "", label = "Enter the other PC’s Device ID", note = "\u00a0";
  let panel = "Connected", view = "Client’s PC", landed = n > 4, fixed = n > 4;
  parcel.style.opacity = 0;

  if (n === 1) {
    typed = ID.slice(0, Math.round(span(t, .1, .8) * ID.length));
  } else if (n === 2) {
    typed = ID;
    label = declined ? "Client’s PC did not accept" : "Waiting for client’s PC to accept…";
    note = declined ? "Nothing was shared. Scroll on to ask again." : "They see your request now.";
    dash = `${ease(span(t, 0, .35)) * 100} 100`;
    if (declined) link = null;
  } else if (n === 3) {
    movePointer(0);
  } else if (n === 4) {
    const way = ease(span(t, .05, .42));
    landed = way >= 1;
    if (way > 0 && way < 1) {
      const length = live.getTotalLength(), at = live.getPointAtLength(length * (1 - way));
      parcel.style.opacity = 1;
      parcel.style.transform = `translate(${at.x}px, ${at.y}px) translate(-50%, -50%)`;
    }
    movePointer(ease(span(t, .45, .75)));
    fixed = t > .8;
  } else if (n === 5) {
    movePointer(1);
    const lost = t > .12 && t < .7;
    if (lost) {
      link = "off";
      dash = "40 20 40 0";
      const left = Math.round(120 - span(t, .12, .7) * 45);
      panel = `Connection lost. You can continue for ${Math.floor(left / 60)}:${String(left % 60).padStart(2, "0")}`;
    } else if (t >= .7) {
      panel = "Connected again";
      view = "Client’s PC, connected again";
    }
  } else if (n === 6) {
    label = "Session ended";
    typed = "";
    note = "Client ended the session.";
  }

  if (link) scene.dataset.link = link; else delete scene.dataset.link;
  setCable(dash);
  flag("landed", landed);
  desks.forEach(d => d.classList.toggle("fixed", fixed));
  $("[data-typed]").textContent = typed || (n === 6 ? "Until next time" : "");
  $("[data-typed]").style.fontSize = n === 6 ? "6.5cqw" : "";
  $("[data-connect-label]").textContent = label;
  $("[data-connect-note]").textContent = note;
  $("[data-panel-state]").textContent = panel;
  $("[data-view-state]").textContent = view;
}

function position() {
  const room = story.offsetHeight - innerHeight;
  const p = Math.min(.99999, Math.max(0, (scrollY - story.offsetTop) / room)) * SCENES;
  return [Math.floor(p), p % 1];
}

function update() {
  frame = 0;
  if (!document.documentElement.classList.contains("js")) return draw(still, 1);
  draw(...position());
  const bar = $(".bar"), edge = bar.offsetHeight;
  bar.classList.toggle("solid", story.getBoundingClientRect().bottom < edge);
  bar.classList.toggle("away", $(".get").getBoundingClientRect().top < edge);
}

function schedule() { frame ||= requestAnimationFrame(update); }

function goTo(n, t = .15) {
  if (!document.documentElement.classList.contains("js")) { still = n; return schedule(); }
  scrollTo({ top: story.offsetTop + (story.offsetHeight - innerHeight) * (n + t) / SCENES });
}

function start() {
  const on = tallEnough.matches;
  document.documentElement.classList.toggle("js", on);
  removeEventListener("scroll", schedule);
  if (on) {
    addEventListener("scroll", schedule, { passive: true });
    layoutCable();
    current = -1;
    update();
  } else {
    layoutCable();
    current = -1;
    draw(still, 1);
  }
}

stage.addEventListener("click", e => {
  const button = e.target.closest("button");
  if (!button) return;
  if (button.dataset.do === "accept") goTo(3, .3);
  if (button.dataset.do === "end") goTo(6, .3);
  if (button.dataset.do === "decline") { declined = true; schedule(); }
  if (button.dataset.perm) {
    const on = button.getAttribute("aria-pressed") !== "true";
    button.setAttribute("aria-pressed", on);
    if (button.dataset.perm === "control") flag("nocontrol", !on);
  }
});

caps.forEach((c, i) => c.addEventListener("focusin", () => {
  if (i !== current && document.documentElement.classList.contains("js")) goTo(i);
}));
tallEnough.addEventListener("change", start);
calm.addEventListener("change", schedule);
new ResizeObserver(() => { layoutCable(); schedule(); }).observe(stage);
document.fonts?.ready.then(() => { layoutCable(); schedule(); });
start();
