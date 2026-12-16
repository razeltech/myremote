(function () {
  "use strict";

  const REPO_API_URL = "https://api.github.com/repos/razeltech/myremote/releases/latest";
  const FALLBACK_RELEASE = {
    tag: "v1.1.0",
    name: "MyRemote 1.1.0 — Smoother, more reliable, both directions",
    publishedAt: "2026-12-16",
    htmlUrl: "https://github.com/razeltech/myremote/releases/tag/v1.1.0",
    assetName: "MyRemote.exe",
    assetUrl: "https://github.com/razeltech/myremote/releases/download/v1.1.0/MyRemote.exe",
    assetSizeBytes: 82523504,
    sha256: "4f180b63f9f5a47f37ca98a1892e746364fd358977f064204e9ffbd27d806f63"
  };

  const STAGES = [
    {
      label: "Step 01 · Connecting dialog",
      image: "assets/screenshots/dialog-connecting.png",
      alt: "MyRemote connecting dialog waiting for the remote user to accept.",
      caption: "Waiting for the remote PC to accept. The UI stays responsive and Cancel aborts the handshake cleanly."
    },
    {
      label: "Step 02 · Incoming consent prompt",
      image: "assets/screenshots/host-request.png",
      alt: "MyRemote host request dialog showing verified caller badge, security code, and permission tiles.",
      caption: "Verified caller badge, security code, 1.5 s Accept safety delay, and per-permission tiles before anything starts."
    },
    {
      label: "Step 03 · Docked session panel",
      image: "assets/screenshots/host-session.png",
      alt: "MyRemote docked host session panel with live timer, permission request banner, chat, and End session button.",
      caption: "Docked to the bottom-right corner with a live timer, Allow/Deny prompts for new permissions, chat, and instant End session."
    },
    {
      label: "Step 04 · Ready & recent cards",
      image: "assets/screenshots/main-home.png",
      alt: "MyRemote main window showing recent device cards, online status dot, and local discovery tab.",
      caption: "Recent device cards show online presence to known peers only; v1.1.0 recovers automatically from network switches and brief drops."
    }
  ];

  // ── Theme Toggle (DarkTheme.xaml / LightTheme.xaml) ──
  const root = document.documentElement;
  const themeBtn = document.getElementById("theme-toggle");
  const themeMeta = document.querySelector('meta[name="theme-color"]');

  function applyTheme(theme) {
    root.setAttribute("data-theme", theme);
    if (themeBtn) {
      themeBtn.textContent = theme === "dark" ? "Light theme" : "Dark theme";
    }
    if (themeMeta) {
      themeMeta.setAttribute("content", theme === "dark" ? "#0F1115" : "#F4F6F9");
    }
    try {
      localStorage.setItem("myremote-theme", theme);
    } catch (_) {
      // Ignore storage failures in restricted contexts.
    }
  }

  let initialTheme = "dark";
  try {
    const saved = localStorage.getItem("myremote-theme");
    if (saved === "light" || saved === "dark") {
      initialTheme = saved;
    }
  } catch (_) {
    // Ignore storage failures.
  }
  applyTheme(initialTheme);

  if (themeBtn) {
    themeBtn.addEventListener("click", function () {
      const current = root.getAttribute("data-theme") === "light" ? "light" : "dark";
      applyTheme(current === "dark" ? "light" : "dark");
    });
  }

  // ── Scroll progress bar & active top nav ──
  const progressBar = document.getElementById("scroll-progress");
  const navLinks = Array.from(document.querySelectorAll(".nav-links a"));
  const sections = navLinks
    .map(function (link) {
      const id = link.getAttribute("href");
      return id && id.startsWith("#") ? document.querySelector(id) : null;
    })
    .filter(Boolean);

  function updateScrollProgress() {
    if (!progressBar) return;
    const scrollTop = window.scrollY || document.documentElement.scrollTop;
    const maxScroll = document.documentElement.scrollHeight - window.innerHeight;
    const pct = maxScroll > 0 ? Math.min(100, Math.max(0, (scrollTop / maxScroll) * 100)) : 0;
    progressBar.style.width = pct.toFixed(1) + "%";
  }

  let scrollTicking = false;
  window.addEventListener(
    "scroll",
    function () {
      if (!scrollTicking) {
        scrollTicking = true;
        window.requestAnimationFrame(function () {
          updateScrollProgress();
          scrollTicking = false;
        });
      }
    },
    { passive: true }
  );
  updateScrollProgress();

  if ("IntersectionObserver" in window && sections.length > 0) {
    const navObserver = new IntersectionObserver(
      function (entries) {
        entries.forEach(function (entry) {
          if (!entry.isIntersecting) return;
          const id = "#" + entry.target.id;
          navLinks.forEach(function (a) {
            a.classList.toggle("is-active", a.getAttribute("href") === id);
          });
        });
      },
      { rootMargin: "-35% 0px -55% 0px" }
    );
    sections.forEach(function (sec) {
      navObserver.observe(sec);
    });
  }

  // ── Narrative tension items highlight ──
  const tensionItems = Array.from(document.querySelectorAll(".tension-item"));
  if ("IntersectionObserver" in window && tensionItems.length > 0) {
    const tensionObserver = new IntersectionObserver(
      function (entries) {
        entries.forEach(function (entry) {
          entry.target.classList.toggle("is-in-view", entry.isIntersecting);
        });
      },
      { rootMargin: "-20% 0px -25% 0px", threshold: 0.3 }
    );
    tensionItems.forEach(function (item) {
      tensionObserver.observe(item);
    });
  }

  // ── Scrollytelling Walkthrough Stage ──
  const stepButtons = Array.from(document.querySelectorAll(".story-step"));
  const jumpTabs = Array.from(document.querySelectorAll(".stage-tab"));
  const stageLabelText = document.getElementById("stage-label-text");
  const stageImage = document.getElementById("stage-image");
  const stageCaption = document.getElementById("stage-caption");
  let activeStep = 0;

  function setWalkthroughStep(index) {
    if (index < 0 || index >= STAGES.length) return;
    activeStep = index;
    const stage = STAGES[index];

    stepButtons.forEach(function (btn, idx) {
      const active = idx === index;
      btn.classList.toggle("is-active", active);
      btn.setAttribute("aria-selected", active ? "true" : "false");
    });

    jumpTabs.forEach(function (tab, idx) {
      tab.classList.toggle("is-active", idx === index);
    });

    if (stageLabelText) stageLabelText.textContent = stage.label;
    if (stageCaption) stageCaption.textContent = stage.caption;
    if (stageImage && stageImage.getAttribute("src") !== stage.image) {
      stageImage.setAttribute("src", stage.image);
      stageImage.setAttribute("alt", stage.alt);
    }
  }

  stepButtons.forEach(function (btn) {
    btn.addEventListener("click", function () {
      const idx = Number(btn.getAttribute("data-step"));
      setWalkthroughStep(idx);
    });
  });

  jumpTabs.forEach(function (tab) {
    tab.addEventListener("click", function () {
      const idx = Number(tab.getAttribute("data-step-jump"));
      setWalkthroughStep(idx);
      const targetBtn = stepButtons[idx];
      if (targetBtn) {
        targetBtn.scrollIntoView({ behavior: "smooth", block: "center" });
      }
    });
  });

  if ("IntersectionObserver" in window && stepButtons.length > 0) {
    const stepObserver = new IntersectionObserver(
      function (entries) {
        entries.forEach(function (entry) {
          if (entry.isIntersecting) {
            const idx = Number(entry.target.getAttribute("data-step"));
            if (!Number.isNaN(idx) && idx !== activeStep) {
              setWalkthroughStep(idx);
            }
          }
        });
      },
      { rootMargin: "-38% 0px -42% 0px", threshold: 0.15 }
    );
    stepButtons.forEach(function (btn) {
      stepObserver.observe(btn);
    });
  }

  // ── Copy PowerShell verification snippet ──
  const copyBtn = document.getElementById("copy-verify-btn");
  const verifyCmd = document.getElementById("verify-cmd");
  if (copyBtn && verifyCmd) {
    copyBtn.addEventListener("click", function () {
      const text = verifyCmd.textContent || "";
      if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(text).then(
          function () {
            copyBtn.textContent = "Copied";
            window.setTimeout(function () {
              copyBtn.textContent = "Copy";
            }, 1800);
          },
          function () {
            copyBtn.textContent = "Select & copy";
          }
        );
      }
    });
  }

  // ── Dynamic Latest Release Metadata from GitHub Releases API ──
  function formatMegabytes(bytes) {
    if (!bytes || typeof bytes !== "number") return "Portable EXE";
    return (bytes / (1024 * 1024)).toFixed(1) + " MB";
  }

  function formatBytesAndMb(bytes) {
    if (!bytes || typeof bytes !== "number") return "Unknown";
    return bytes.toLocaleString("en-US") + " bytes (" + formatMegabytes(bytes) + ")";
  }

  function extractSha256(body, assetDigest) {
    if (typeof assetDigest === "string" && assetDigest.startsWith("sha256:")) {
      return assetDigest.slice(7);
    }
    if (typeof body === "string") {
      const match = body.match(/\b[a-fA-F0-9]{64}\b/);
      if (match) return match[0].toLowerCase();
    }
    return null;
  }

  function extractHighlights(body) {
    if (typeof body !== "string") return [];
    const lines = body.split(/\r?\n/);
    const bullets = [];
    for (let i = 0; i < lines.length; i += 1) {
      const line = lines[i].trim();
      if (line.startsWith("- ")) {
        const cleaned = line
          .slice(2)
          .replace(/\*\*(.*?)\*\*/g, "$1")
          .replace(/`(.*?)`/g, "$1")
          .trim();
        if (cleaned.length > 0) {
          bullets.push(cleaned);
        }
      }
      if (bullets.length >= 4) break;
    }
    return bullets;
  }

  function renderRelease(rel, isLiveApi) {
    const downloadBtns = [
      document.getElementById("header-download-btn"),
      document.getElementById("hero-download-btn"),
      document.getElementById("footer-download-btn")
    ];
    downloadBtns.forEach(function (btn) {
      if (btn && rel.assetUrl) {
        btn.setAttribute("href", rel.assetUrl);
      }
    });

    const heroBtn = document.getElementById("hero-download-btn");
    if (heroBtn) {
      heroBtn.textContent = "Download " + rel.assetName + " (" + rel.tag + ")";
    }

    const footerBtn = document.getElementById("footer-download-btn");
    if (footerBtn) {
      footerBtn.textContent = "Download " + rel.assetName + " (" + rel.tag + ")";
    }

    const heroReleaseLink = document.getElementById("hero-release-link");
    const footerReleaseLink = document.getElementById("footer-release-link");
    if (heroReleaseLink) heroReleaseLink.setAttribute("href", rel.htmlUrl);
    if (footerReleaseLink) footerReleaseLink.setAttribute("href", rel.htmlUrl);

    const mapText = {
      "hero-version": rel.tag,
      "hero-size": formatMegabytes(rel.assetSizeBytes),
      "hero-date": rel.publishedAt,
      "release-title": rel.name || "MyRemote " + rel.tag,
      "rel-tag": rel.tag,
      "rel-date": rel.publishedAt,
      "rel-asset": rel.assetName,
      "rel-size": formatBytesAndMb(rel.assetSizeBytes),
      "rel-sha": rel.sha256 || "See release notes on GitHub",
      "api-status-text": isLiveApi ? "Synced with GitHub Releases" : "Latest Release"
    };

    Object.keys(mapText).forEach(function (id) {
      const el = document.getElementById(id);
      if (el) el.textContent = mapText[id];
    });

    if (Array.isArray(rel.highlights) && rel.highlights.length > 0) {
      const list = document.getElementById("release-highlights");
      if (list) {
        list.textContent = "";
        rel.highlights.forEach(function (itemText) {
          const li = document.createElement("li");
          li.textContent = itemText;
          list.appendChild(li);
        });
      }
    }
  }

  renderRelease(FALLBACK_RELEASE, false);

  if (typeof window.fetch === "function") {
    fetch(REPO_API_URL, {
      headers: { Accept: "application/vnd.github+json" }
    })
      .then(function (res) {
        if (!res.ok) throw new Error("GitHub API status " + res.status);
        return res.json();
      })
      .then(function (data) {
        if (!data || !data.tag_name) return;
        const assets = Array.isArray(data.assets) ? data.assets : [];
        const exeAsset =
          assets.find(function (a) {
            return typeof a.name === "string" && a.name.toLowerCase().endsWith(".exe");
          }) || assets[0];

        const published = typeof data.published_at === "string" ? data.published_at.slice(0, 10) : FALLBACK_RELEASE.publishedAt;
        const sha = extractSha256(data.body, exeAsset && exeAsset.digest);

        renderRelease(
          {
            tag: data.tag_name,
            name: data.name || "MyRemote " + data.tag_name,
            publishedAt: published,
            htmlUrl: data.html_url || FALLBACK_RELEASE.htmlUrl,
            assetName: exeAsset ? exeAsset.name : FALLBACK_RELEASE.assetName,
            assetUrl: exeAsset ? exeAsset.browser_download_url : data.html_url || FALLBACK_RELEASE.assetUrl,
            assetSizeBytes: exeAsset ? exeAsset.size : FALLBACK_RELEASE.assetSizeBytes,
            sha256: sha || FALLBACK_RELEASE.sha256,
            highlights: extractHighlights(data.body)
          },
          true
        );
      })
      .catch(function () {
        // Keep FALLBACK_RELEASE silently when offline or API rate-limited.
      });
  }
})();
