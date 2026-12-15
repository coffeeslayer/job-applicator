// Job Applicator Autofill — Manifest V3 Background Service Worker
// Coordinates multi-frame autofill, job description caching, and local ResumeTailorBridge tailoring/upload.

const BRIDGE_BASE_URL = "http://127.0.0.1:17420";
const inFlightTailorTabs = new Set();

function extractHostAndJobKey(urlStr) {
  try {
    const u = new URL(urlStr);
    const host = u.hostname.toLowerCase();
    const m =
      u.pathname.match(/\/jobs\/(\d+)/i) ||
      u.pathname.match(/\/job\/[^/]+\/([^/?#]+)/i) ||
      u.search.match(/[?&](?:jobId|id|gh_jid)=([^&]+)/i);
    const jobId = m ? m[1] : "";
    return { host, jobId, hostJobKey: jobId ? `${host}::${jobId}` : "" };
  } catch {
    return { host: "", jobId: "", hostJobKey: "" };
  }
}

async function cacheJobContext(context) {
  if (!context || (!context.jobDescription && !context.jobTitle)) return;
  const { host, hostJobKey } = extractHostAndJobKey(context.jobUrl || "");
  const record = {
    platform: context.platform || "ATS",
    jobTitle: (context.jobTitle || "").trim(),
    company: (context.company || "").trim(),
    jobUrl: context.jobUrl || "",
    jobDescription: (context.jobDescription || "").trim().slice(0, 12000),
    capturedAt: Date.now()
  };

  const stored = await chrome.storage.local.get(["capturedJobs", "lastCapturedJob"]);
  const map = stored.capturedJobs && typeof stored.capturedJobs === "object" ? { ...stored.capturedJobs } : {};

  // Don't overwrite a rich JD on the same key with a JD-less title-only capture
  const mergeRecord = (existing, incoming) => {
    if (!existing) return incoming;
    return {
      platform: incoming.platform || existing.platform,
      jobTitle: incoming.jobTitle || existing.jobTitle,
      company: incoming.company || existing.company,
      jobUrl: incoming.jobDescription ? incoming.jobUrl : (existing.jobUrl || incoming.jobUrl),
      jobDescription: incoming.jobDescription.length >= (existing.jobDescription || "").length
        ? incoming.jobDescription
        : existing.jobDescription,
      capturedAt: Date.now()
    };
  };

  if (hostJobKey) map[hostJobKey] = mergeRecord(map[hostJobKey], record);
  if (host) map[host] = mergeRecord(map[host], record);

  // Prune map to 40 newest entries
  const keys = Object.keys(map);
  if (keys.length > 40) {
    keys.sort((a, b) => (map[b]?.capturedAt || 0) - (map[a]?.capturedAt || 0));
    for (const stale of keys.slice(40)) delete map[stale];
  }

  const last = record.jobDescription.length >= 150
    ? record
    : (stored.lastCapturedJob && (Date.now() - (stored.lastCapturedJob.capturedAt || 0)) < 45 * 60 * 1000
      ? mergeRecord(stored.lastCapturedJob, record)
      : record);

  await chrome.storage.local.set({ capturedJobs: map, lastCapturedJob: last });
}

async function resolveBestJobContext(tabId, liveContextHint = null) {
  // 1. Collect live job context from all frames in this tab
  let liveBest = liveContextHint || null;
  try {
    const results = await chrome.scripting.executeScript({
      target: { tabId, allFrames: true },
      func: () => (typeof window.__jaExtractJobContext === "function" ? window.__jaExtractJobContext() : null)
    });
    for (const r of results || []) {
      const c = r?.result;
      if (!c) continue;
      if (!liveBest ||
          (c.jobDescription || "").length > (liveBest.jobDescription || "").length ||
          (!liveBest.jobTitle && c.jobTitle)) {
        liveBest = {
          platform: c.platform || liveBest?.platform || "ATS",
          jobTitle: c.jobTitle || liveBest?.jobTitle || "",
          company: c.company || liveBest?.company || "",
          jobUrl: c.jobUrl || liveBest?.jobUrl || "",
          jobDescription: (c.jobDescription || "").length >= (liveBest?.jobDescription || "").length
            ? (c.jobDescription || "")
            : (liveBest?.jobDescription || "")
        };
      }
    }
  } catch {
    // Ignore script read errors
  }

  let tabUrl = liveBest?.jobUrl || "";
  try {
    const tab = await chrome.tabs.get(tabId);
    if (tab?.url) tabUrl = tab.url;
  } catch {
    // Ignore
  }

  const { host, hostJobKey } = extractHostAndJobKey(liveBest?.jobUrl || tabUrl);
  const stored = await chrome.storage.local.get(["capturedJobs", "lastCapturedJob"]);
  const map = stored.capturedJobs || {};

  let cached = (hostJobKey && map[hostJobKey]) || (host && map[host]) || null;
  if (!cached && stored.lastCapturedJob && (Date.now() - (stored.lastCapturedJob.capturedAt || 0)) < 45 * 60 * 1000) {
    cached = stored.lastCapturedJob;
  }

  // Merge live + cached (prefer longest JD, non-empty title/company)
  const merged = {
    platform: liveBest?.platform || cached?.platform || "ATS",
    jobTitle: liveBest?.jobTitle || cached?.jobTitle || "",
    company: liveBest?.company || cached?.company || "",
    jobUrl: cached?.jobUrl || liveBest?.jobUrl || tabUrl,
    jobDescription:
      (liveBest?.jobDescription || "").length >= (cached?.jobDescription || "").length
        ? (liveBest?.jobDescription || "")
        : (cached?.jobDescription || "")
  };

  return merged;
}

async function setTopHudStatus(tabId, text, title = "") {
  try {
    await chrome.scripting.executeScript({
      target: { tabId, allFrames: false },
      func: (t, ti) => {
        if (typeof window.__jaSetHudText === "function") {
          window.__jaSetHudText(t, ti);
        }
      },
      args: [text, title]
    });
  } catch {
    // Ignore
  }
}

async function checkBridgeHealth() {
  try {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 2500);
    const resp = await fetch(`${BRIDGE_BASE_URL}/health`, { signal: controller.signal });
    clearTimeout(timer);
    if (!resp.ok) return { ok: false, online: false, error: `HTTP ${resp.status}` };
    const data = await resp.json();
    return { ok: true, online: true, ...data };
  } catch {
    return {
      ok: false,
      online: false,
      error: "Resume Tailor Bridge is not running on 127.0.0.1:17420. Run ChromeExtension\\start-resume-bridge.cmd to enable automatic per-job tailoring & upload."
    };
  }
}

async function tailorAndUploadResumeInTab(tabId, options = {}) {
  const auto = Boolean(options.auto);
  const force = Boolean(options.force);

  if (inFlightTailorTabs.has(tabId)) {
    return { ok: false, busy: true, error: "Resume tailoring is already in progress for this tab." };
  }

  inFlightTailorTabs.add(tabId);
  try {
    // Verify at least one frame has a resume file input before hitting the LLM
    let hasFileInput = false;
    try {
      const checks = await chrome.scripting.executeScript({
        target: { tabId, allFrames: true },
        func: (forceAttach) => (typeof window.__jaHasPendingResumeInput === "function" ? window.__jaHasPendingResumeInput(forceAttach) : false),
        args: [force]
      });
      hasFileInput = (checks || []).some(c => c?.result === true);
    } catch (err) {
      return { ok: false, error: `Cannot inspect tab frames (${err?.message || err}).` };
    }

    if (!hasFileInput) {
      return { ok: false, noFileInput: true, error: "No resume file upload input found on this page." };
    }

    const jobCtx = await resolveBestJobContext(tabId, options.liveContext || null);
    await setTopHudStatus(
      tabId,
      "Tailoring resume...",
      `Tailoring resume for ${jobCtx.jobTitle || "this role"}${jobCtx.company ? ` at ${jobCtx.company}` : ""}...`
    );

    let bridgeData;
    try {
      const resp = await fetch(`${BRIDGE_BASE_URL}/tailor`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          platform: jobCtx.platform,
          jobTitle: jobCtx.jobTitle,
          company: jobCtx.company,
          jobUrl: jobCtx.jobUrl,
          jobDescription: jobCtx.jobDescription
        })
      });
      bridgeData = await resp.json();
      if (!resp.ok || !bridgeData?.ok || !bridgeData?.pdfBase64) {
        const msg = bridgeData?.error || `Bridge HTTP ${resp.status}`;
        await setTopHudStatus(tabId, "Tailor failed", msg);
        return { ok: false, error: msg };
      }
    } catch {
      const msg = "Resume bridge offline (run ChromeExtension\\start-resume-bridge.cmd)";
      await setTopHudStatus(tabId, auto ? "Start resume bridge" : "Bridge offline", msg);
      return { ok: false, bridgeOffline: true, error: msg };
    }

    // Fan out PDF attachment across all frames; stop as soon as one or more frames attach it
    const attachResults = await chrome.scripting.executeScript({
      target: { tabId, allFrames: true },
      func: async (payload) => {
        if (typeof window.__jaAttachResume !== "function") return { attached: false };
        return await window.__jaAttachResume(payload);
      },
      args: [{
        fileName: bridgeData.fileName || "Resume.pdf",
        pdfBase64: bridgeData.pdfBase64,
        force
      }]
    });

    const uploadedFrames = (attachResults || []).filter(r => r?.result?.attached);
    const uploadedCount = uploadedFrames.length;

    const statusLabel = uploadedCount > 0
      ? (bridgeData.tailored ? "Tailored resume ✓" : "Default resume ✓")
      : "No file input";
    const statusTitle = uploadedCount > 0
      ? `${bridgeData.fileName}${bridgeData.headline ? `\nHeadline: ${bridgeData.headline}` : ""}${bridgeData.provider ? `\nProvider: ${bridgeData.provider}` : ""}`
      : "Could not attach resume to a file input on this page.";

    await setTopHudStatus(tabId, statusLabel, statusTitle);

    try {
      await chrome.action.setBadgeText({ tabId, text: uploadedCount > 0 ? "PDF" : "!" });
      await chrome.action.setBadgeBackgroundColor({ tabId, color: uploadedCount > 0 ? "#16a34a" : "#d97706" });
      setTimeout(() => {
        chrome.action.setBadgeText({ tabId, text: "" }).catch(() => {});
      }, 6000);
    } catch {
      // Ignore
    }

    return {
      ok: uploadedCount > 0,
      uploaded: uploadedCount > 0,
      uploadedCount,
      fileName: bridgeData.fileName,
      tailored: Boolean(bridgeData.tailored),
      provider: bridgeData.provider || "",
      headline: bridgeData.headline || "",
      matchedKeywords: bridgeData.matchedKeywords || [],
      jobTitle: jobCtx.jobTitle,
      company: jobCtx.company,
      note: bridgeData.note || "",
      error: uploadedCount > 0 ? "" : "No resume file upload input accepted the PDF."
    };
  } finally {
    inFlightTailorTabs.delete(tabId);
  }
}

async function fillAllFramesInTab(tabId, options = {}) {
  const fillWorkHistory = Boolean(options.fillWorkHistory);

  // Execute in every frame (allFrames: true) inside the extension's isolated world where content.js registered window.__jaRunFill
  let executions = [];
  try {
    executions = await chrome.scripting.executeScript({
      target: { tabId, allFrames: true },
      func: async (runWorkHistory) => {
        if (typeof window.__jaRunFill !== "function") {
          return { ok: false, skipped: true };
        }
        return await window.__jaRunFill({ fillWorkHistory: runWorkHistory });
      },
      args: [fillWorkHistory]
    });
  } catch (err) {
    return {
      ok: false,
      error: `Cannot access this tab (${err?.message || err}). Make sure you are on an http(s) job application page.`
    };
  }

  let totalFilled = 0;
  const filledFields = [];
  const unansweredSet = new Set();
  const frameResults = [];
  const errors = [];

  for (const exec of executions || []) {
    const payload = exec?.result;
    if (!payload || payload.skipped) continue;
    if (!payload.ok) {
      if (payload.error) errors.push(payload.error);
      continue;
    }
    const r = payload.result || {};
    totalFilled += Number(r.filledCount || 0);
    if (Array.isArray(r.filledFields)) {
      for (const f of r.filledFields) filledFields.push(f);
    }
    if (Array.isArray(r.unansweredRequired)) {
      for (const u of r.unansweredRequired) {
        if (u) unansweredSet.add(u);
      }
    }
    frameResults.push({
      frameId: exec.frameId,
      frameUrl: r.frameUrl || "",
      filledCount: r.filledCount || 0
    });
  }

  // If autoUploadResume is enabled and a resume file input is still empty on this page, also tailor & upload it
  let resumeResult = null;
  const stored = await chrome.storage.local.get(["autoUploadResume"]);
  if (stored.autoUploadResume !== false) {
    const resAttempt = await tailorAndUploadResumeInTab(tabId, { auto: true, force: false });
    if (resAttempt?.uploaded) {
      resumeResult = resAttempt;
      totalFilled++;
      filledFields.unshift(`Resume (${resAttempt.tailored ? "Tailored" : "Default"}): ${resAttempt.fileName}`);
    } else if (resAttempt?.bridgeOffline) {
      resumeResult = resAttempt;
    }
  }

  const summary = {
    ok: true,
    filledCount: totalFilled,
    filledFields,
    unansweredRequired: [...unansweredSet],
    frameCount: frameResults.length,
    resumeResult,
    errors
  };

  // Update badge briefly so keyboard-shortcut users get immediate feedback
  try {
    const badgeText = summary.unansweredRequired.length > 0
      ? `${summary.filledCount}!`
      : String(summary.filledCount);
    await chrome.action.setBadgeText({ tabId, text: badgeText });
    await chrome.action.setBadgeBackgroundColor({
      tabId,
      color: summary.unansweredRequired.length > 0 ? "#d97706" : "#16a34a"
    });
    setTimeout(() => {
      chrome.action.setBadgeText({ tabId, text: "" }).catch(() => {});
    }, 6000);
  } catch {
    // Ignore badge errors on closed tabs
  }

  // Also sync status into the top-frame HUD pill if mounted
  try {
    await chrome.scripting.executeScript({
      target: { tabId, allFrames: false },
      func: (sum) => {
        if (typeof window.__jaUpdateHudStatus === "function") {
          window.__jaUpdateHudStatus(sum);
        }
      },
      args: [summary]
    });
  } catch {
    // Ignore if top frame doesn't have HUD
  }

  return summary;
}

// Keyboard shortcuts: Alt+Shift+F (fill form), Alt+Shift+N (mark applied & next queued job)
chrome.commands.onCommand.addListener(async (command) => {
  const [activeTab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (command === "fill-active-tab") {
    if (activeTab?.id != null) {
      await fillAllFramesInTab(activeTab.id, { fillWorkHistory: false });
    }
    return;
  }
  if (command === "next-queued-job") {
    await markTabJobAndOpenNext(activeTab?.id ?? null, "applied");
  }
});

// ---------------- Job Queue Coordinator (Bridge + Offline File Fallback) ----------------

async function getStoredQueueFilters() {
  const stored = await chrome.storage.local.get(["queuePlatformFilter", "queueListedSalaryOnly"]);
  return {
    platform: stored.queuePlatformFilter || "all",
    listedSalaryOnly: Boolean(stored.queueListedSalaryOnly)
  };
}

async function getActiveQueueTabsMap() {
  const stored = await chrome.storage.local.get(["activeQueueTabs"]);
  return stored.activeQueueTabs && typeof stored.activeQueueTabs === "object" ? { ...stored.activeQueueTabs } : {};
}

async function setActiveQueueTabJob(tabId, job) {
  if (tabId == null) return;
  const map = await getActiveQueueTabsMap();
  if (job) {
    map[String(tabId)] = {
      id: job.id,
      url: job.url,
      platform: job.platform,
      title: job.title,
      company: job.company,
      location: job.location,
      salaryText: job.salaryText,
      accountStatus: job.accountStatus,
      openedAt: Date.now()
    };
  } else {
    delete map[String(tabId)];
  }
  // Prune to 20 entries
  const keys = Object.keys(map);
  if (keys.length > 20) {
    keys.sort((a, b) => (map[b]?.openedAt || 0) - (map[a]?.openedAt || 0));
    for (const stale of keys.slice(20)) delete map[stale];
  }
  await chrome.storage.local.set({ activeQueueTabs: map, queueTabId: tabId });
}

chrome.tabs.onRemoved.addListener(async (tabId) => {
  const map = await getActiveQueueTabsMap();
  if (map[String(tabId)]) {
    delete map[String(tabId)];
    await chrome.storage.local.set({ activeQueueTabs: map });
  }
});

async function fetchQueueData(options = {}) {
  const filters = {
    ...(await getStoredQueueFilters()),
    ...options
  };
  const status = filters.status || "active";
  const platform = filters.platform || "all";
  const listedSalaryOnly = Boolean(filters.listedSalaryOnly);

  try {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 3500);
    const qs = new URLSearchParams({
      status,
      platform,
      listedSalaryOnly: listedSalaryOnly ? "true" : "false"
    });
    const resp = await fetch(`${BRIDGE_BASE_URL}/queue?${qs.toString()}`, { signal: controller.signal });
    clearTimeout(timer);
    if (resp.ok) {
      const data = await resp.json();
      if (data?.ok) {
        return { ...data, source: "bridge" };
      }
    }
  } catch {
    // Fall back to locally imported queue file if bridge is offline
  }

  const stored = await chrome.storage.local.get(["importedQueue", "importedQueueName"]);
  const localJobs = Array.isArray(stored.importedQueue) ? stored.importedQueue : [];
  const counts = { pending: 0, opened: 0, active: 0, applied: 0, skipped: 0, verified180kPending: 0 };
  for (const j of localJobs) {
    const st = (j.status || "pending").toLowerCase();
    if (st === "pending") {
      counts.pending++;
      counts.active++;
      if (j.salaryStatus === "verified_180k_plus") counts.verified180kPending++;
    } else if (st === "opened") {
      counts.opened++;
      counts.active++;
      if (j.salaryStatus === "verified_180k_plus") counts.verified180kPending++;
    } else if (st === "applied") {
      counts.applied++;
    } else if (st === "skipped") {
      counts.skipped++;
    }
  }

  const filtered = localJobs.filter(j => {
    const st = (j.status || "pending").toLowerCase();
    if (status === "active" && st !== "pending" && st !== "opened") return false;
    if (status !== "all" && status !== "active" && st !== status) return false;
    if (platform !== "all" && (j.platform || "").toLowerCase() !== platform.toLowerCase()) return false;
    if (listedSalaryOnly && j.salaryStatus !== "verified_180k_plus") return false;
    return true;
  });

  return {
    ok: true,
    source: localJobs.length > 0 ? "file" : "offline",
    queueFile: stored.importedQueueName || "",
    counts,
    scout: null,
    jobs: filtered
  };
}

function parseImportedQueueFile(fileName, text) {
  const trimmed = (text || "").trim();
  if (!trimmed) return [];

  if (trimmed.startsWith("{") || trimmed.startsWith("[")) {
    const parsed = JSON.parse(trimmed);
    const arr = Array.isArray(parsed) ? parsed : (Array.isArray(parsed?.jobs) ? parsed.jobs : []);
    return arr
      .filter(j => j && typeof j.url === "string" && /^https?:\/\//i.test(j.url))
      .map(j => ({
        id: j.id || j.url,
        url: j.url,
        platform: j.platform || detectPlatformFromUrlJs(j.url),
        title: j.title || "Queued Job",
        company: j.company || "",
        location: j.location || "Remote",
        salaryText: j.salaryText || "",
        salaryStatus: j.salaryStatus || "unlisted",
        status: j.status || "pending",
        accountStatus: j.accountStatus || (["Greenhouse", "Ashby", "Lever"].includes(j.platform) ? "no_account" : "new_employer"),
        jobDescription: j.jobDescription || ""
      }));
  }

  // Plain URL list (job-queue.txt)
  const items = [];
  let pendingComment = "";
  for (const rawLine of trimmed.split(/\r?\n/)) {
    const line = rawLine.trim();
    if (!line) continue;
    if (line.startsWith("#")) {
      pendingComment = line.replace(/^#+\s*/, "");
      continue;
    }
    if (/^https?:\/\//i.test(line)) {
      const platform = detectPlatformFromUrlJs(line);
      items.push({
        id: line.toLowerCase(),
        url: line,
        platform,
        title: pendingComment || line,
        company: "",
        location: "Remote",
        salaryText: "",
        salaryStatus: "unlisted",
        status: "pending",
        accountStatus: ["Greenhouse", "Ashby", "Lever"].includes(platform) ? "no_account" : "new_employer",
        jobDescription: ""
      });
      pendingComment = "";
    }
  }
  return items;
}

function detectPlatformFromUrlJs(url) {
  const u = (url || "").toLowerCase();
  if (u.includes("myworkdayjobs.com")) return "Workday";
  if (u.includes("icims.com")) return "Icims";
  if (u.includes("greenhouse.io")) return "Greenhouse";
  if (u.includes("ashbyhq.com")) return "Ashby";
  if (u.includes("lever.co")) return "Lever";
  return "Other";
}

async function updateQueuedJobStatus(idOrUrl, newStatus) {
  if (!idOrUrl || !newStatus) return { ok: false, error: "Missing job id or status." };

  try {
    const resp = await fetch(`${BRIDGE_BASE_URL}/queue/status`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ id: idOrUrl, url: idOrUrl, status: newStatus })
    });
    if (resp.ok) {
      const data = await resp.json();
      if (data?.ok) return data;
    }
  } catch {
    // Offline fallback below
  }

  const stored = await chrome.storage.local.get(["importedQueue"]);
  if (Array.isArray(stored.importedQueue)) {
    const updated = stored.importedQueue.map(j =>
      j.id === idOrUrl || j.url === idOrUrl ? { ...j, status: newStatus } : j
    );
    await chrome.storage.local.set({ importedQueue: updated });
    return { ok: true, source: "file" };
  }

  return { ok: false, error: "Bridge offline and no imported queue file loaded." };
}

async function claimNextQueuedJob(excludeId = null, overrideFilters = null) {
  const filters = {
    ...(await getStoredQueueFilters()),
    ...(overrideFilters || {})
  };

  try {
    const resp = await fetch(`${BRIDGE_BASE_URL}/queue/next`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        platform: filters.platform || "all",
        listedSalaryOnly: Boolean(filters.listedSalaryOnly),
        excludeId: excludeId || null
      })
    });
    if (resp.ok) {
      const data = await resp.json();
      if (data?.ok) {
        return { ok: true, job: data.job || null, counts: data.counts || null, source: "bridge" };
      }
    }
  } catch {
    // Offline fallback below
  }

  const stored = await chrome.storage.local.get(["importedQueue"]);
  const localJobs = Array.isArray(stored.importedQueue) ? [...stored.importedQueue] : [];
  const nextIdx = localJobs.findIndex(j => {
    const st = (j.status || "pending").toLowerCase();
    if (st !== "pending" && st !== "opened") return false;
    if (excludeId && (j.id === excludeId || j.url === excludeId)) return false;
    if (filters.platform && filters.platform !== "all" && (j.platform || "").toLowerCase() !== filters.platform.toLowerCase()) return false;
    if (filters.listedSalaryOnly && j.salaryStatus !== "verified_180k_plus") return false;
    return true;
  });
  if (nextIdx < 0) return { ok: true, job: null, source: "file" };

  localJobs[nextIdx] = { ...localJobs[nextIdx], status: "opened" };
  await chrome.storage.local.set({ importedQueue: localJobs });
  return { ok: true, job: localJobs[nextIdx], source: "file" };
}

async function openQueuedJobInTab(job, preferredTabId = null) {
  if (!job || !job.url) return { ok: false, error: "Invalid queued job." };

  // Pre-cache the scouted JD so resume tailoring is instant even before the page loads its full description
  if (job.jobDescription || job.title) {
    await cacheJobContext({
      platform: job.platform || "ATS",
      jobTitle: job.title || "",
      company: job.company || "",
      jobUrl: job.url,
      jobDescription: job.jobDescription || ""
    });
  }

  let targetTab = null;
  if (preferredTabId != null) {
    try {
      targetTab = await chrome.tabs.update(preferredTabId, { url: job.url, active: true });
    } catch {
      targetTab = null;
    }
  }

  if (!targetTab) {
    const stored = await chrome.storage.local.get(["queueTabId"]);
    if (stored.queueTabId != null) {
      try {
        const existing = await chrome.tabs.get(stored.queueTabId);
        if (existing?.id != null) {
          targetTab = await chrome.tabs.update(existing.id, { url: job.url, active: true });
          if (existing.windowId != null) {
            await chrome.windows.update(existing.windowId, { focused: true }).catch(() => {});
          }
        }
      } catch {
        targetTab = null;
      }
    }
  }

  if (!targetTab) {
    targetTab = await chrome.tabs.create({ url: job.url, active: true });
  }

  await setActiveQueueTabJob(targetTab.id, job);
  return { ok: true, tabId: targetTab.id, job };
}

async function markTabJobAndOpenNext(tabId, markStatus, overrideFilters = null) {
  const map = await getActiveQueueTabsMap();
  const currentJob = tabId != null ? map[String(tabId)] : null;
  let excludeId = null;

  if (currentJob) {
    excludeId = currentJob.id || currentJob.url;
    await updateQueuedJobStatus(excludeId, markStatus);
  }

  const nextRes = await claimNextQueuedJob(excludeId, overrideFilters);
  if (!nextRes?.ok) return nextRes;
  if (!nextRes.job) {
    if (tabId != null) {
      await setActiveQueueTabJob(tabId, null);
    }
    return { ok: true, nextJob: null, counts: nextRes.counts || null };
  }

  const openRes = await openQueuedJobInTab(nextRes.job, currentJob ? tabId : null);
  return { ok: true, nextJob: nextRes.job, tabId: openRes.tabId, counts: nextRes.counts || null };
}

async function triggerBridgeScoutRun(platforms = null) {
  try {
    const resp = await fetch(`${BRIDGE_BASE_URL}/scout/run`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ tbs: "qdr:d14", platforms })
    });
    if (!resp.ok) return { ok: false, error: `Bridge HTTP ${resp.status}` };
    return await resp.json();
  } catch {
    return { ok: false, error: "Bridge is offline. Run ChromeExtension\\start-resume-bridge.cmd first." };
  }
}

async function recordRegisteredAccountOnBridge(url) {
  if (!url) return;
  try {
    await fetch(`${BRIDGE_BASE_URL}/accounts`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ url })
    });
  } catch {
    // Ignore when bridge is offline
  }
}

function sanitizeLearnedQuestion(raw) {
  let q = String(raw || "")
    .replace(/\r?\n/g, " ")
    .replace(/\s+/g, " ")
    .replace(/[*✱]+/g, "")
    .replace(/\b(?:select\s+one(?:\s+required)?|please\s+select|required)\s*$/i, "")
    .trim();
  q = q.replace(/:\s*$/, "").trim();
  return q;
}

function shouldSaveManualAnswer(question, answer) {
  const q = sanitizeLearnedQuestion(question);
  const a = String(answer || "").replace(/\s+/g, " ").trim();
  if (!q || !a || q.length < 4 || q.length > 240 || a.length > 260) return false;
  if (/^(?:select|select one|please select|choose|none selected|loading)$/i.test(a)) return false;

  // Block sensitive, security, CAPTCHA, anti-bot, and transient work-history/date prompts
  const blockedQuestionRe = /\b(?:password|passcode|secret|pin\b|ssn|social\s+security|credit\s+card|bank\s+account|routing\s+number|verification\s+code|security\s+code|one[\s-]?time|otp\b|captcha|confirm\s+you(?:'re|\s+are)\s+(?:a\s+)?human|i\s+am\s+a\s+human|automated\s+applicant|bot\s+check|select\s+the\s+word|date\s+of\s+birth|birth\s*date|signature|today'?s\s+date|job\s+title|company\s+name|role\s+description)\b/i;
  if (blockedQuestionRe.test(q)) return false;
  if (/^(?:from|to|month|year|day|first\s+name|last\s+name|email|phone|address|city|state|zip|postal\s+code)$/i.test(q)) return false;
  if (/^\d{6,8}$/.test(a) && /code|verify|token/i.test(q)) return false;
  return true;
}

async function saveLearnedManualAnswer(question, answer, url = "", tabId = null) {
  const storedOpts = await chrome.storage.local.get(["autoLearnAnswers", "learnedAnswers"]);
  if (storedOpts.autoLearnAnswers === false) {
    return { ok: true, saved: false, disabled: true };
  }

  const cleanQ = sanitizeLearnedQuestion(question);
  const cleanA = String(answer || "").replace(/\s+/g, " ").trim();
  if (!shouldSaveManualAnswer(cleanQ, cleanA)) {
    return { ok: true, saved: false, filtered: true };
  }

  const map = storedOpts.learnedAnswers && typeof storedOpts.learnedAnswers === "object"
    ? { ...storedOpts.learnedAnswers }
    : {};

  const normKey = cleanQ.toLowerCase().replace(/[^a-z0-9]+/g, " ").trim();
  let existingKey = null;
  for (const k of Object.keys(map)) {
    if (k.toLowerCase().replace(/[^a-z0-9]+/g, " ").trim() === normKey) {
      existingKey = k;
      break;
    }
  }
  if (existingKey && map[existingKey] === cleanA) {
    return { ok: true, saved: false, unchanged: true };
  }
  if (existingKey && existingKey !== cleanQ) {
    delete map[existingKey];
  }
  map[cleanQ] = cleanA;
  await chrome.storage.local.set({ learnedAnswers: map });

  // Also sync permanently into personal.md via ResumeTailorBridge if online
  let syncedToPersonalMd = false;
  try {
    const resp = await fetch(`${BRIDGE_BASE_URL}/answers`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ question: cleanQ, answer: cleanA, url })
    });
    if (resp.ok) {
      const data = await resp.json();
      syncedToPersonalMd = Boolean(data?.saved);
    }
  } catch {
    // Offline — still saved in chrome.storage.local.learnedAnswers for immediate reuse
  }

  if (tabId != null) {
    const shortQ = cleanQ.length > 26 ? `${cleanQ.slice(0, 26)}…` : cleanQ;
    await setTopHudStatus(
      tabId,
      syncedToPersonalMd ? "Saved to personal.md ✓" : "Answer saved ✓",
      `Learned for future jobs:\n${cleanQ} => ${cleanA}${syncedToPersonalMd ? "\n(Synced to personal.md)" : "\n(Saved in Chrome; start bridge to sync to personal.md)"}`
    );
  }

  return {
    ok: true,
    saved: true,
    syncedToPersonalMd,
    question: cleanQ,
    answer: cleanA,
    totalLearned: Object.keys(map).length
  };
}

// Messages from popup.js or content.js
chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || typeof msg !== "object") return false;

  if (msg.type === "JA_CACHE_JOB_CONTEXT") {
    cacheJobContext(msg.context)
      .then(() => sendResponse({ ok: true }))
      .catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_CHECK_BRIDGE_HEALTH") {
    checkBridgeHealth()
      .then(res => sendResponse(res))
      .catch(err => sendResponse({ ok: false, online: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_GET_ACTIVE_JOB_CONTEXT") {
    (async () => {
      let tabId = msg.tabId ?? sender?.tab?.id;
      if (tabId == null) {
        const [activeTab] = await chrome.tabs.query({ active: true, currentWindow: true });
        tabId = activeTab?.id;
      }
      if (tabId == null) {
        sendResponse({ ok: false });
        return;
      }
      const ctx = await resolveBestJobContext(tabId);
      sendResponse({ ok: true, context: ctx });
    })();
    return true;
  }

  if (msg.type === "JA_TAILOR_AND_UPLOAD_RESUME") {
    (async () => {
      let tabId = msg.tabId ?? sender?.tab?.id;
      if (tabId == null) {
        const [activeTab] = await chrome.tabs.query({ active: true, currentWindow: true });
        tabId = activeTab?.id;
      }
      if (tabId == null) {
        sendResponse({ ok: false, error: "No active tab found." });
        return;
      }
      const res = await tailorAndUploadResumeInTab(tabId, {
        auto: Boolean(msg.auto),
        force: Boolean(msg.force),
        liveContext: msg.liveContext || null
      });
      sendResponse(res);
    })();
    return true;
  }

  if (msg.type === "JA_TRIGGER_FILL_ALL_FRAMES") {
    (async () => {
      let tabId = msg.tabId ?? sender?.tab?.id;
      if (tabId == null) {
        const [activeTab] = await chrome.tabs.query({ active: true, currentWindow: true });
        tabId = activeTab?.id;
      }
      if (tabId == null) {
        sendResponse({ ok: false, error: "No active tab found." });
        return;
      }
      const res = await fillAllFramesInTab(tabId, {
        fillWorkHistory: Boolean(msg.fillWorkHistory)
      });
      sendResponse(res);
    })();
    return true;
  }

  if (msg.type === "JA_GET_QUEUE") {
    fetchQueueData(msg.filters || {})
      .then(res => sendResponse(res))
      .catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_QUEUE_START_OR_NEXT") {
    markTabJobAndOpenNext(null, "opened", msg.filters || null)
      .then(res => sendResponse(res))
      .catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_QUEUE_OPEN_JOB") {
    (async () => {
      const job = msg.job;
      if (!job?.url) {
        sendResponse({ ok: false, error: "Missing job URL." });
        return;
      }
      await updateQueuedJobStatus(job.id || job.url, "opened").catch(() => {});
      // If bridge has full JD, fetch via /queue/next or use job payload
      const res = await openQueuedJobInTab(job, null);
      sendResponse(res);
    })().catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_QUEUE_SET_STATUS") {
    updateQueuedJobStatus(msg.id || msg.url, msg.status)
      .then(res => sendResponse(res))
      .catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_QUEUE_MARK_AND_NEXT") {
    (async () => {
      let tabId = msg.tabId ?? sender?.tab?.id;
      if (tabId == null) {
        const [activeTab] = await chrome.tabs.query({ active: true, currentWindow: true });
        tabId = activeTab?.id ?? null;
      }
      const res = await markTabJobAndOpenNext(tabId, msg.status || "applied", msg.filters || null);
      sendResponse(res);
    })().catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_GET_TAB_QUEUE_JOB") {
    (async () => {
      const tabId = msg.tabId ?? sender?.tab?.id;
      const map = await getActiveQueueTabsMap();
      const job = tabId != null ? (map[String(tabId)] || null) : null;
      sendResponse({ ok: true, job });
    })().catch(() => sendResponse({ ok: false, job: null }));
    return true;
  }

  if (msg.type === "JA_IMPORT_QUEUE_FILE") {
    (async () => {
      const items = parseImportedQueueFile(msg.fileName || "job-queue.json", msg.text || "");
      await chrome.storage.local.set({
        importedQueue: items,
        importedQueueName: msg.fileName || "job-queue.json"
      });
      sendResponse({ ok: true, count: items.length });
    })().catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_TRIGGER_SCOUT") {
    triggerBridgeScoutRun(msg.platforms || null)
      .then(res => sendResponse(res))
      .catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_LEARN_ANSWER") {
    saveLearnedManualAnswer(msg.question, msg.answer, msg.url || sender?.tab?.url || "", sender?.tab?.id ?? null)
      .then(res => sendResponse(res))
      .catch(err => sendResponse({ ok: false, error: String(err) }));
    return true;
  }

  if (msg.type === "JA_AUTH_AUTOFILL_NOTICE") {
    const tabId = sender?.tab?.id;
    if (tabId != null) {
      if (!msg.missingPassword && sender?.tab?.url) {
        recordRegisteredAccountOnBridge(sender.tab.url);
      }
      const text = msg.missingPassword
        ? "Auth: set password in popup"
        : `Credentials filled (${msg.filledCount}) ✓`;
      const title = msg.missingPassword
        ? "Open the Job Applicator Autofill popup and save your local Portal Password to auto-fill password fields."
        : "Auto-filled login / create-account fields on this portal.";

      setTopHudStatus(tabId, text, title);

      chrome.action.setBadgeText({ tabId, text: msg.missingPassword ? "PW" : "✓" }).catch(() => {});
      chrome.action.setBadgeBackgroundColor({
        tabId,
        color: msg.missingPassword ? "#d97706" : "#2563eb"
      }).catch(() => {});
      setTimeout(() => {
        chrome.action.setBadgeText({ tabId, text: "" }).catch(() => {});
      }, 5000);
    }
    sendResponse({ ok: true });
    return false;
  }

  return false;
});
