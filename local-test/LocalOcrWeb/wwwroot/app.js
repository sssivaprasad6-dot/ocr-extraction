(() => {
  const state = {
    files: [],
    rawFiles: [],
    docId: null,
    fileName: null,
    sizeBytes: 0,
    mode: "fast",
    outputFormat: "json",
    pageCount: 0,
    pageKinds: [],
    pickerCleared: false,
    surveyPromise: null,
    engineInfo: null,
    planResponse: null,
    extractResponse: null,
    activePageIndex: 0,
    activeTab: "text",
    selectedLineIdx: null,
    zoomActual: false,
    timerId: null,
  };

  const el = (id) => document.getElementById(id);
  const dropZone = el("dropZone");
  const fileInput = el("fileInput");
  const fileCard = el("fileCard");
  const fileNameEl = el("fileName");
  const fileSizeEl = el("fileSize");
  const odcSizeNote = el("odcSizeNote");
  const langInput = el("langInput");
  const btnExtract = el("btnExtract");
  const btnPlan = el("btnPlan");
  const emptyState = el("emptyState");
  const loadingBanner = el("loadingBanner");
  const loadingTitle = el("loadingTitle");
  const loadingDetail = el("loadingDetail");
  const elapsedTimer = el("elapsedTimer");
  const planSection = el("planSection");
  const resultSection = el("resultSection");
  const previewPane = el("previewPane");
  const previewStage = el("previewStage");
  const previewImage = el("previewImage");
  const overlaySvg = el("overlaySvg");
  const noPreviewNote = el("noPreviewNote");
  const boxTooltip = el("boxTooltip");
  const pageSelect = el("pageSelect");
  const pageRangesInput = el("pageRangesInput");
  const pagePresets = el("pagePresets");
  const pagePickerGrid = el("pagePickerGrid");
  const pageSelectSummary = el("pageSelectSummary");

  async function init() {
    bindEvents();
    await loadEngineInfo();
  }

  function bindEvents() {
    dropZone.addEventListener("click", () => fileInput.click());
    dropZone.addEventListener("keydown", (e) => {
      if (e.key === "Enter" || e.key === " ") {
        e.preventDefault();
        fileInput.click();
      }
    });
    el("btnEmptyBrowse").addEventListener("click", () => fileInput.click());

    dropZone.addEventListener("dragover", (e) => {
      e.preventDefault();
      dropZone.classList.add("dragover");
    });
    dropZone.addEventListener("dragleave", () => dropZone.classList.remove("dragover"));
    dropZone.addEventListener("drop", (e) => {
      e.preventDefault();
      dropZone.classList.remove("dragover");
      if (e.dataTransfer?.files?.length) setSelectedFiles(e.dataTransfer.files);
    });

    fileInput.addEventListener("change", () => {
      if (fileInput.files?.length) setSelectedFiles(fileInput.files);
    });

    el("btnSample").addEventListener("click", runSampleDemo);
    el("btnEmptySample").addEventListener("click", runSampleDemo);

    el("langChips").addEventListener("click", (e) => {
      const chip = e.target.closest(".chip");
      if (!chip) return;
      const lang = chip.dataset.lang;
      if (lang === "auto") {
        langInput.value = "auto";
      } else {
        const current = parseHints(langInput.value).filter((x) => x !== "auto");
        const idx = current.indexOf(lang);
        if (idx >= 0) current.splice(idx, 1);
        else current.push(lang);
        langInput.value = current.length ? current.join(",") : "auto";
      }
      syncLangChips();
    });

    langInput.addEventListener("input", syncLangChips);

    pageRangesInput.addEventListener("input", () => {
      state.pickerCleared = false;
      syncPagePicker();
    });
    pagePresets.addEventListener("click", (e) => {
      const btn = e.target.closest("[data-preset]");
      if (!btn || state.pageCount < 1) return;
      const n = state.pageCount;
      const preset = btn.dataset.preset;
      state.pickerCleared = false;
      if (preset === "all") pageRangesInput.value = "";
      else if (preset === "clear") {
        state.pickerCleared = true;
        pageRangesInput.value = "";
      } else if (preset === "edges") {
        pageRangesInput.value = n <= 7 ? `1-${n}` : `1-4, ${n - 2}-${n}`;
      } else if (preset === "first5") {
        pageRangesInput.value = `1-${Math.min(5, n)}`;
      } else if (preset === "last5") {
        pageRangesInput.value = `${Math.max(1, n - 4)}-${n}`;
      }
      syncPagePicker();
    });

    pagePickerGrid.addEventListener("click", (e) => {
      const chip = e.target.closest(".page-chip");
      if (!chip || state.pageCount < 1) return;
      const pg = Number(chip.dataset.page);
      const selected = getSelectedPageSet();
      if (selected.has(pg)) selected.delete(pg);
      else selected.add(pg);
      if (selected.size === 0) {
        state.pickerCleared = true;
        pageRangesInput.value = "";
      } else if (selected.size === state.pageCount) {
        state.pickerCleared = false;
        pageRangesInput.value = "";
      } else {
        state.pickerCleared = false;
        pageRangesInput.value = formatPageRanges(selected);
      }
      syncPagePicker();
    });

    document.querySelectorAll("[data-mode]").forEach((btn) => {
      btn.addEventListener("click", () => {
        state.mode = btn.dataset.mode;
        document.querySelectorAll("[data-mode]").forEach((b) => b.classList.toggle("active", b === btn));
      });
    });

    document.querySelectorAll("[data-format]").forEach((btn) => {
      btn.addEventListener("click", () => {
        state.outputFormat = btn.dataset.format;
        document.querySelectorAll("[data-format]").forEach((b) => b.classList.toggle("active", b === btn));
      });
    });

    btnExtract.addEventListener("click", () => runExtract());
    btnPlan.addEventListener("click", runPlan);
    el("btnClosePlan").addEventListener("click", () => planSection.classList.add("hidden"));

    el("btnPrevPage").addEventListener("click", () => selectPage(state.activePageIndex - 1));
    el("btnNextPage").addEventListener("click", () => selectPage(state.activePageIndex + 1));
    pageSelect.addEventListener("change", () => selectPage(Number(pageSelect.value)));

    el("toggleLineBoxes").addEventListener("change", renderOverlay);
    el("toggleTableBoxes").addEventListener("change", renderOverlay);
    el("btnZoomToggle").addEventListener("click", () => {
      state.zoomActual = !state.zoomActual;
      previewStage.className = state.zoomActual ? "preview-stage actual" : "preview-stage fit";
      el("btnZoomToggle").textContent = state.zoomActual ? "Zoom: 100%" : "Zoom: Fit";
    });

    document.querySelectorAll(".tab").forEach((tab) => {
      tab.addEventListener("click", () => switchTab(tab.dataset.tab));
    });

    el("lineSearchInput").addEventListener("input", renderLinesList);
    el("btnCopyActive").addEventListener("click", copyActiveTab);
    el("btnDownloadTxt").addEventListener("click", downloadText);
    el("btnDownloadJson").addEventListener("click", downloadJson);

    el("btnEngineInfo").addEventListener("click", () => {
      renderEngineModal();
      el("engineModal").classList.remove("hidden");
    });
    el("btnCloseEngineModal").addEventListener("click", () => el("engineModal").classList.add("hidden"));
    el("engineModalBackdrop").addEventListener("click", () => el("engineModal").classList.add("hidden"));
  }

  function parseHints(raw) {
    return (raw || "")
      .split(/[,;\s|+]+/)
      .map((s) => s.trim().toLowerCase())
      .filter(Boolean);
  }

  function syncLangChips() {
    const tokens = new Set(parseHints(langInput.value));
    const isAuto = tokens.size === 0 || tokens.has("auto");
    document.querySelectorAll("#langChips .chip").forEach((chip) => {
      const l = chip.dataset.lang;
      chip.classList.toggle("active", l === "auto" ? isAuto : !isAuto && tokens.has(l));
    });
  }

  async function loadEngineInfo() {
    try {
      const res = await fetch("/api/info");
      const info = await res.json();
      state.engineInfo = info;
      const ok = info.detector?.available;
      const tess = info.tesseract?.loaded;
      const availableRecs = (info.recognizers || []).filter((r) => r.available).length;
      const totalRecs = (info.recognizers || []).length;
      el("engineStatusDot").className = `dot ${ok ? (tess ? "dot-green" : "dot-amber") : "dot-red"}`;
      el("engineStatusText").textContent = ok
        ? `Engine Ready (${availableRecs}/${totalRecs} models)`
        : "Models Missing";
    } catch {
      el("engineStatusDot").className = "dot dot-red";
      el("engineStatusText").textContent = "Engine Unreachable";
    }
  }

  function setSelectedFiles(fileList) {
    const picked = Array.from(fileList || []);
    if (!picked.length) return;
    state.files = picked;
    state.rawFiles = picked;
    state.docId = null;
    state.fileName = picked.length === 1 ? picked[0].name : `${picked.length} images (${picked[0].name}…)`;
    state.sizeBytes = picked.reduce((sum, f) => sum + f.size, 0);
    state.pageCount = 0;
    state.pageKinds = [];
    state.pickerCleared = false;
    pageRangesInput.value = "";
    renderPagePicker();
    updateFileCard();
    btnExtract.disabled = false;
    btnPlan.disabled = false;

    const lower = (picked[0].name || "").toLowerCase();
    if (picked.length > 1 || lower.endsWith(".pdf") || lower.endsWith(".tif") || lower.endsWith(".tiff")) {
      state.surveyPromise = surveySelectedFile();
    }
  }

  async function surveySelectedFile() {
    if (!state.files.length && !state.docId) return;
    pageSelectSummary.textContent = "Scanning page count…";
    try {
      const fd = new FormData();
      if (state.files.length) state.files.forEach((f) => fd.append("file", f));
      else if (state.docId) fd.append("docId", state.docId);
      const hints = langInput.value.trim();
      if (hints && hints.toLowerCase() !== "auto") fd.append("languageHints", hints);
      fd.append("mode", state.mode);

      const res = await fetch("/api/plan", { method: "POST", body: fd });
      if (!res.ok) return;
      const data = await res.json();
      if (data.docId) {
        state.docId = data.docId;
        state.files = [];
      }
      state.planResponse = data;
      state.pageCount = data.plan?.pageCount || 0;
      state.pageKinds = data.plan?.pageKinds || [];
      renderPagePicker();
    } catch {
      pageSelectSummary.textContent = "Leave blank for all pages, or enter ranges like 1-4, 28-30.";
    } finally {
      state.surveyPromise = null;
    }
  }

  function parsePageSet(raw, maxPages) {
    const text = (raw || "").trim();
    if (!text || text.toLowerCase() === "all") return null;
    const set = new Set();
    const tokens = text.split(/[,;\n\r]+/).map((s) => s.trim()).filter(Boolean);
    for (const rawTok of tokens) {
      const tok = rawTok.replaceAll("..", "-").replaceAll("–", "-").trim();
      const dash = tok.indexOf("-");
      if (dash < 0) {
        const p = Number(tok);
        if (Number.isInteger(p) && p >= 1 && (!maxPages || p <= maxPages)) set.add(p);
      } else {
        const a = Number(tok.slice(0, dash).trim());
        const b = Number(tok.slice(dash + 1).trim());
        if (Number.isInteger(a) && Number.isInteger(b) && a >= 1 && b >= a) {
          const end = maxPages ? Math.min(b, maxPages) : b;
          for (let p = a; p <= end; p++) set.add(p);
        }
      }
    }
    return set;
  }

  function getSelectedPageSet() {
    if (state.pickerCleared && !pageRangesInput.value.trim()) return new Set();
    const parsed = parsePageSet(pageRangesInput.value, state.pageCount);
    if (parsed === null) {
      const all = new Set();
      for (let p = 1; p <= state.pageCount; p++) all.add(p);
      return all;
    }
    return parsed;
  }

  function formatPageRanges(set) {
    const sorted = Array.from(set).sort((a, b) => a - b);
    if (!sorted.length) return "";
    const parts = [];
    let start = sorted[0], end = sorted[0];
    for (let i = 1; i < sorted.length; i++) {
      if (sorted[i] === end + 1) end = sorted[i];
      else {
        parts.push(start === end ? `${start}` : `${start}-${end}`);
        start = end = sorted[i];
      }
    }
    parts.push(start === end ? `${start}` : `${start}-${end}`);
    return parts.join(", ");
  }

  function renderPagePicker() {
    if (state.pageCount <= 1) {
      pagePresets.classList.add("hidden");
      pagePickerGrid.classList.add("hidden");
      pagePickerGrid.innerHTML = "";
      pageSelectSummary.innerHTML = state.pageCount === 1
        ? "1 page detected."
        : "Leave blank for all pages, or enter ranges like <code>1-4, 28-30</code>.";
      return;
    }

    pagePresets.classList.remove("hidden");
    const edgesBtn = pagePresets.querySelector('[data-preset="edges"]');
    if (edgesBtn) {
      edgesBtn.classList.toggle("hidden", state.pageCount <= 7);
      edgesBtn.textContent = state.pageCount > 7 ? `1-4 & ${state.pageCount - 2}-${state.pageCount}` : "First 4 + Last 3";
    }

    pagePickerGrid.classList.remove("hidden");
    pagePickerGrid.innerHTML = "";
    for (let p = 1; p <= state.pageCount; p++) {
      const kind = state.pageKinds[p - 1] || "ocr";
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = `page-chip ${kind === "text" ? "kind-text" : "kind-ocr"}`;
      btn.dataset.page = String(p);
      btn.title = `Page ${p} (${kind})`;
      btn.textContent = String(p);
      pagePickerGrid.appendChild(btn);
    }
    syncPagePicker();
  }

  function syncPagePicker() {
    if (state.pageCount <= 1) return;
    const raw = pageRangesInput.value.trim();
    const cleared = state.pickerCleared && !raw;
    const parsed = cleared ? new Set() : parsePageSet(raw, state.pageCount);
    const activeSet = parsed === null ? getSelectedPageSet() : parsed;

    pagePickerGrid.querySelectorAll(".page-chip").forEach((chip) => {
      const p = Number(chip.dataset.page);
      chip.classList.toggle("active", activeSet.has(p));
    });

    btnExtract.disabled = activeSet.size === 0;
    if (cleared) {
      pageSelectSummary.textContent = "0 pages selected — click page numbers or a preset.";
    } else if (parsed === null || activeSet.size === state.pageCount) {
      pageSelectSummary.textContent = `All ${state.pageCount} pages selected.`;
    } else if (activeSet.size === 0) {
      pageSelectSummary.textContent = `No valid pages selected (1–${state.pageCount}).`;
    } else {
      const skipped = state.pageCount - activeSet.size;
      pageSelectSummary.textContent = `${activeSet.size} of ${state.pageCount} pages selected (skips ${skipped} pages).`;
    }
  }

  function updateFileCard() {
    fileCard.classList.remove("hidden");
    fileNameEl.textContent = state.fileName;
    fileSizeEl.textContent = formatBytes(state.sizeBytes);
    const maxApprox = state.engineInfo?.limits?.maxInputBytesApprox || 3928392;
    if (state.sizeBytes > maxApprox) {
      odcSizeNote.textContent = `Exceeds ODC's ~${formatBytes(maxApprox)} single-call payload limit (runs fine locally).`;
      odcSizeNote.className = "file-note warn";
    } else {
      odcSizeNote.textContent = "Fits within ODC's single-call payload envelope.";
      odcSizeNote.className = "file-note";
    }
  }

  async function runSampleDemo() {
    try {
      startLoading("Generating sample receipt…", "Creating synthetic land registration receipt PNG.");
      const res = await fetch("/api/sample");
      if (!res.ok) throw new Error(await res.text());
      const data = await res.json();
      state.files = [];
      state.docId = data.docId;
      state.fileName = data.fileName;
      state.sizeBytes = data.sizeBytes;
      updateFileCard();
      state.pageCount = 1;
      state.pageKinds = ["ocr"];
      pageRangesInput.value = "";
      renderPagePicker();
      btnExtract.disabled = false;
      btnPlan.disabled = false;
      langInput.value = "en";
      syncLangChips();
      stopLoading();
      await runExtract();
    } catch (err) {
      stopLoading();
      alert("Sample demo failed: " + err.message);
    }
  }

  function buildFormData(overrideStart, overrideMax, overrideAll, overrideRanges) {
    const fd = new FormData();
    if (state.files.length) state.files.forEach((f) => fd.append("file", f));
    else if (state.docId) fd.append("docId", state.docId);

    const hints = langInput.value.trim();
    if (hints && hints.toLowerCase() !== "auto") fd.append("languageHints", hints);
    fd.append("mode", state.mode);
    fd.append("outputFormat", state.outputFormat);
    fd.append("includeLineDetails", el("lineDetailsCheckbox").checked ? "true" : "false");

    const rangesVal = overrideRanges !== undefined ? overrideRanges : pageRangesInput.value.trim();
    if (rangesVal) fd.append("pageRanges", rangesVal);
    if (overrideStart) fd.append("startPage", overrideStart);
    if (overrideMax) fd.append("maxPages", overrideMax);

    const runAll = overrideAll !== undefined ? overrideAll : el("runAllCheckbox").checked;
    fd.append("runAllPages", runAll ? "true" : "false");
    const budget = el("budgetInput").value.trim();
    if (budget) fd.append("budgetSeconds", budget);
    return fd;
  }

  async function runPlan() {
    if (state.surveyPromise) await state.surveyPromise;
    if (!state.files.length && !state.docId) return;
    startLoading("Planning document…", "Inspecting pages and text layers without running OCR.");
    try {
      let res = await fetch("/api/plan", { method: "POST", body: buildFormData() });
      let data = await res.json();
      if (!res.ok && state.docId && state.rawFiles.length && String(data.error || "").includes("valid docId")) {
        state.docId = null;
        state.files = state.rawFiles;
        res = await fetch("/api/plan", { method: "POST", body: buildFormData() });
        data = await res.json();
      }
      if (!res.ok) throw new Error(data.error || "Planning failed");
      if (data.docId) {
        state.docId = data.docId;
        state.files = [];
      }
      state.planResponse = data;
      state.pageCount = data.plan?.pageCount || state.pageCount;
      state.pageKinds = data.plan?.pageKinds || state.pageKinds;
      renderPagePicker();
      emptyState.classList.add("hidden");
      renderPlan(data);
    } catch (err) {
      alert("Plan error: " + err.message);
    } finally {
      stopLoading();
    }
  }

  async function runExtract(overrideStart = null, overrideMax = null, overrideAll = undefined, overrideRanges = undefined) {
    if (state.surveyPromise) await state.surveyPromise;
    if (!state.files.length && !state.docId) return;
    const rangesVal = overrideRanges !== undefined ? overrideRanges : pageRangesInput.value.trim();
    startLoading("Extracting document…", rangesVal
      ? `Running local OCR on selected pages (${rangesVal}).`
      : "Running local detection and recognition models on CPU.");
    try {
      let res = await fetch("/api/extract", {
        method: "POST",
        body: buildFormData(overrideStart, overrideMax, overrideAll, overrideRanges),
      });
      let data = await res.json();
      if (!res.ok && state.docId && state.rawFiles.length && String(data.error || "").includes("valid docId")) {
        state.docId = null;
        state.files = state.rawFiles;
        res = await fetch("/api/extract", {
          method: "POST",
          body: buildFormData(overrideStart, overrideMax, overrideAll, overrideRanges),
        });
        data = await res.json();
      }
      if (!res.ok) throw new Error(data.error || "Extraction failed");
      if (data.docId) {
        state.docId = data.docId;
        state.files = [];
      }
      state.extractResponse = data;
      state.activePageIndex = 0;
      state.selectedLineIdx = null;
      emptyState.classList.add("hidden");
      renderExtraction(data);
    } catch (err) {
      alert("Extraction error: " + err.message);
    } finally {
      stopLoading();
    }
  }

  function renderPlan(data) {
    const p = data.plan || {};
    planSection.classList.remove("hidden");
    el("planSubtitle").textContent = `${data.fileName} · planned in ${data.planningMs} ms`;

    const metrics = [
      ["Status", p.status || "-"],
      ["Total Pages", p.pageCount ?? 0],
      ["Text Pages", p.textPages ?? 0],
      ["OCR Pages", p.ocrPages ?? 0],
      ["Est. Total", `${p.estimatedTotalSeconds ?? 0}s`],
      ["Est. Parallel", `${p.estimatedParallelSeconds ?? 0}s`],
      ["Fits ODC Payload", p.fitsOdcPayload ? "Yes" : "No (Split needed)"],
    ];
    el("planMetrics").innerHTML = metrics
      .map(([k, v]) => `<div class="kpi-box"><div class="kpi-label">${esc(k)}</div><div class="kpi-value">${esc(v)}</div></div>`)
      .join("");

    const kinds = p.pageKinds || [];
    el("planPageKinds").innerHTML = kinds
      .map((kind, i) => {
        const cls = kind === "ocr" ? "kind-ocr" : kind === "text" ? "kind-text" : "kind-mixed";
        return `<span class="kind-pill ${cls}">P${i + 1}: ${esc(kind)}</span>`;
      })
      .join("");

    const calls = p.suggestedCalls || [];
    const wrap = el("planCallsWrap");
    wrap.innerHTML = "";
    calls.forEach((c, idx) => {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "btn btn-outline btn-sm";
      btn.textContent = `Run Call ${idx + 1}: Pages ${c.startPage}–${c.endPage} (~${c.estimatedSeconds}s)`;
      btn.addEventListener("click", () => runExtract(String(c.startPage), String(c.maxPages), false, ""));
      wrap.appendChild(btn);
    });
  }

  function renderExtraction(data) {
    const r = data.result || {};
    const isAgent = data.outputFormat === "agent";
    resultSection.classList.remove("hidden");

    const status = r.status || "failed";
    const statusCls = status === "success" ? "status-success" : status === "partial" ? "status-partial" : "status-failed";

    let kpis = [];
    const timeLabel = data.cached
      ? `${data.wallMs} ms (cached)`
      : `${(data.wallMs / 1000).toFixed(2)}s (${data.calls} call${data.calls > 1 ? "s" : ""})`;
    if (isAgent) {
      kpis = [
        ["Status", `<span class="status-badge ${statusCls}">${esc(status)}</span>`],
        ["Pages", `${r.startPage ?? 1}–${r.endPage ?? r.pageCount ?? 0} / ${r.pageCount ?? 0}`],
        ["Wall Time", timeLabel],
        ["ODC Calls", data.calls],
        ["Format", "Agent Compact Text"],
      ];
    } else {
      const proc = r.processing || {};
      const doc = r.document || {};
      const pages = r.pages || [];
      const confs = pages.map((p) => p.stats?.meanConfidence).filter((c) => typeof c === "number");
      const avgConf = confs.length ? `${Math.round((confs.reduce((a, b) => a + b, 0) / confs.length) * 100)}%` : "-";
      const recs = (proc.recognizersUsed || []).map((x) => x.split(":")[0]).join(", ") || doc.detectedFormat || "-";

      kpis = [
        ["Status", `<span class="status-badge ${statusCls}">${esc(status)}</span>`],
        ["Format", `${doc.detectedFormat || "-"} (${doc.formatDetectedBy || "-"})`],
        ["Pages", `${proc.pagesProcessed ?? 0} / ${doc.pageCount ?? pages.length}`],
        ["Mean Confidence", avgConf],
        ["Wall Time", timeLabel],
        ["Recognizers", recs],
      ];
    }

    el("kpiStrip").innerHTML = kpis
      .map(([k, v]) => `<div class="kpi-box"><div class="kpi-label">${esc(k)}</div><div class="kpi-value">${v}</div></div>`)
      .join("");

    renderIssues(r.errors || [], r.warnings || []);

    const pages = r.pages || [];
    const splitView = el("splitView");
    const fmt = r.document?.detectedFormat;
    const canPreview = !isAgent && pages.length > 0 && !["docx", "doc", "txt"].includes(fmt);

    if (!canPreview) {
      previewPane.classList.add("hidden");
      splitView.classList.add("single-col");
    } else {
      previewPane.classList.remove("hidden");
      splitView.classList.remove("single-col");
      populatePageSelector(pages);
    }

    if (isAgent) {
      el("textOutput").textContent = r.text || "(empty)";
      el("tabLinesCount").textContent = "0";
      el("tabTablesCount").textContent = "0";
      el("linesList").innerHTML = `<p class="muted">Line bounding boxes are omitted in Agent format. Switch to Structured JSON for line details.</p>`;
      el("tablesList").innerHTML = `<p class="muted">Tables are embedded as Markdown inside Agent text.</p>`;
    } else {
      selectPage(0);
    }

    el("jsonOutput").textContent = JSON.stringify(r, null, 2);
  }

  function renderIssues(errors, warnings) {
    const wrap = el("issuesBanner");
    const items = [];
    errors.forEach((e) => items.push({ kind: "error", data: e }));
    warnings.forEach((w) => items.push({ kind: "warn", data: w }));

    if (!items.length) {
      wrap.classList.add("hidden");
      wrap.innerHTML = "";
      return;
    }

    wrap.classList.remove("hidden");
    wrap.innerHTML = items
      .map(({ kind, data }) => {
        if (typeof data === "string") {
          return `<div class="issue-item issue-${kind}">${esc(data)}</div>`;
        }
        const pg = data.page ? ` (Page ${data.page})` : "";
        return `<div class="issue-item issue-${kind}"><strong>${esc(data.code)}${esc(pg)}:</strong> ${esc(data.message)}</div>`;
      })
      .join("");
  }

  function populatePageSelector(pages) {
    pageSelect.innerHTML = pages
      .map((p, i) => `<option value="${i}">Page ${p.pageNumber} [${p.source}]</option>`)
      .join("");
    pageSelect.value = String(state.activePageIndex);
    el("btnPrevPage").disabled = state.activePageIndex <= 0;
    el("btnNextPage").disabled = state.activePageIndex >= pages.length - 1;
  }

  function selectPage(index) {
    const pages = state.extractResponse?.result?.pages || [];
    if (!pages.length) return;
    const clamped = Math.max(0, Math.min(index, pages.length - 1));
    state.activePageIndex = clamped;
    state.selectedLineIdx = null;
    pageSelect.value = String(clamped);
    el("btnPrevPage").disabled = clamped <= 0;
    el("btnNextPage").disabled = clamped >= pages.length - 1;

    const page = pages[clamped];
    renderPageMeta(page);
    loadPagePreview(page);

    el("textOutput").textContent = page.text || "(no text extracted on this page)";
    el("tabLinesCount").textContent = String((page.lines || []).length);
    el("tabTablesCount").textContent = String((page.tables || []).length);
    renderLinesList();
    renderTablesList(page);
    renderOverlay();
  }

  function renderPageMeta(page) {
    const st = page.stats || {};
    const conf = typeof st.meanConfidence === "number" ? `${Math.round(st.meanConfidence * 100)}% conf` : "text layer";
    const scripts = Object.entries(st.scripts || {}).map(([k, v]) => `${k}: ${v}`).join(", ");
    const tags = [
      `Source: ${page.source}`,
      `Status: ${page.status}`,
      `${st.lineCount ?? 0} lines`,
      conf,
      `${st.durationMs ?? 0} ms`,
    ];
    if (page.rotationApplied) tags.push(`Rotated ${page.rotationApplied}°`);
    if (scripts) tags.push(scripts);

    el("pageMetaRow").innerHTML = tags.map((t) => `<span class="meta-tag">${esc(t)}</span>`).join("");
  }

  function loadPagePreview(page) {
    const fmt = state.extractResponse?.result?.document?.detectedFormat;
    if (!state.docId || ["docx", "doc", "txt"].includes(fmt)) {
      previewStage.classList.add("hidden");
      noPreviewNote.classList.remove("hidden");
      return;
    }

    previewStage.classList.remove("hidden");
    noPreviewNote.classList.add("hidden");
    const rot = page.rotationApplied || 0;
    previewStage.className = state.zoomActual ? "preview-stage actual" : "preview-stage fit";
    previewImage.onload = () => renderOverlay();
    previewImage.src = `/api/preview/${encodeURIComponent(state.docId)}/${page.pageNumber}?rotation=${rot}`;
  }

  function renderOverlay() {
    overlaySvg.innerHTML = "";
    const pages = state.extractResponse?.result?.pages || [];
    const page = pages[state.activePageIndex];
    if (!page) return;

    if (el("toggleTableBoxes").checked) {
      (page.tables || []).forEach((tbl) => {
        if (!tbl.bbox || tbl.bbox.length < 4) return;
        const [x0, y0, x1, y1] = tbl.bbox;
        const rect = document.createElementNS("http://www.w3.org/2000/svg", "rect");
        rect.setAttribute("x", x0);
        rect.setAttribute("y", y0);
        rect.setAttribute("width", Math.max(0.002, x1 - x0));
        rect.setAttribute("height", Math.max(0.002, y1 - y0));
        rect.setAttribute("class", "bbox-table");
        overlaySvg.appendChild(rect);
      });
    }

    if (el("toggleLineBoxes").checked) {
      (page.lines || []).forEach((line, idx) => {
        if (!line.bbox || line.bbox.length < 4) return;
        const [x0, y0, x1, y1] = line.bbox;
        const conf = typeof line.confidence === "number" ? line.confidence : 1;
        let cls = "bbox-line";
        if (conf < 0.6) cls += " conf-low";
        else if (conf < 0.85) cls += " conf-mid";
        if (state.selectedLineIdx === idx) cls += " selected";

        const rect = document.createElementNS("http://www.w3.org/2000/svg", "rect");
        rect.setAttribute("x", x0);
        rect.setAttribute("y", y0);
        rect.setAttribute("width", Math.max(0.002, x1 - x0));
        rect.setAttribute("height", Math.max(0.002, y1 - y0));
        rect.setAttribute("class", cls);

        rect.addEventListener("mousemove", (ev) => {
          boxTooltip.classList.remove("hidden");
          boxTooltip.style.left = `${ev.clientX + 12}px`;
          boxTooltip.style.top = `${ev.clientY + 12}px`;
          const pct = typeof line.confidence === "number" ? `${Math.round(line.confidence * 100)}%` : "text";
          boxTooltip.innerHTML = `<div><strong>${esc(line.text)}</strong></div><div style="opacity:0.8;font-size:11px">${esc(line.script || "Unknown")} · ${pct}</div>`;
        });
        rect.addEventListener("mouseleave", () => boxTooltip.classList.add("hidden"));
        rect.addEventListener("click", () => {
          state.selectedLineIdx = idx;
          renderOverlay();
          switchTab("lines");
          renderLinesList();
          const row = el("linesList").querySelector(`[data-line-idx="${idx}"]`);
          if (row) row.scrollIntoView({ block: "nearest" });
        });

        overlaySvg.appendChild(rect);
      });
    }
  }

  function renderLinesList() {
    const pages = state.extractResponse?.result?.pages || [];
    const page = pages[state.activePageIndex];
    const lines = page?.lines || [];
    const q = el("lineSearchInput").value.trim().toLowerCase();

    if (!lines.length) {
      el("linesSummary").textContent = "0 lines";
      el("linesList").innerHTML = `<p class="muted">No line details available for this page.</p>`;
      return;
    }

    const filtered = lines
      .map((l, idx) => ({ l, idx }))
      .filter(({ l }) => !q || (l.text || "").toLowerCase().includes(q) || (l.script || "").toLowerCase().includes(q));

    el("linesSummary").textContent = `${filtered.length} of ${lines.length} lines`;
    el("linesList").innerHTML = filtered
      .map(({ l, idx }) => {
        const conf = typeof l.confidence === "number" ? `${Math.round(l.confidence * 100)}%` : "text";
        const sel = state.selectedLineIdx === idx ? " selected" : "";
        return `
          <div class="line-row${sel}" data-line-idx="${idx}">
            <div class="line-row-top">
              <div class="line-badges">
                <span>#${idx + 1}</span>
                <span>${esc(l.script || "-")}</span>
                <span>${conf}</span>
              </div>
              ${l.tableIndex != null ? `<span class="meta-tag">Table ${l.tableIndex + 1}</span>` : ""}
            </div>
            <div class="line-text">${esc(l.text)}</div>
          </div>`;
      })
      .join("");

    el("linesList").querySelectorAll(".line-row").forEach((row) => {
      row.addEventListener("click", () => {
        state.selectedLineIdx = Number(row.dataset.lineIdx);
        renderOverlay();
        renderLinesList();
      });
    });
  }

  function renderTablesList(page) {
    const tables = page?.tables || [];
    const wrap = el("tablesList");
    if (!tables.length) {
      wrap.innerHTML = `<p class="muted">No tables detected on this page.</p>`;
      return;
    }

    wrap.innerHTML = "";
    tables.forEach((tbl, idx) => {
      const card = document.createElement("div");
      card.className = "table-card";

      const head = document.createElement("div");
      head.className = "table-card-head";
      head.innerHTML = `<span>Table ${idx + 1} (${tbl.rowCount}×${tbl.columnCount} · ${esc(tbl.detectionMethod)})</span>`;

      const copyBtn = document.createElement("button");
      copyBtn.type = "button";
      copyBtn.className = "btn btn-ghost btn-sm";
      copyBtn.textContent = "Copy CSV";
      copyBtn.addEventListener("click", () => {
        const csv = (tbl.cells || [])
          .map((row) => row.map((c) => `"${String(c ?? "").replaceAll('"', '""')}"`).join(","))
          .join("\n");
        navigator.clipboard.writeText(csv);
        copyBtn.textContent = "Copied!";
        setTimeout(() => (copyBtn.textContent = "Copy CSV"), 1200);
      });
      head.appendChild(copyBtn);

      const scroll = document.createElement("div");
      scroll.className = "table-scroll";
      const tableEl = document.createElement("table");
      tableEl.className = "data-table";
      tableEl.innerHTML = (tbl.cells || [])
        .map((row) => `<tr>${row.map((cell) => `<td>${esc(cell)}</td>`).join("")}</tr>`)
        .join("");

      scroll.appendChild(tableEl);
      card.appendChild(head);
      card.appendChild(scroll);
      wrap.appendChild(card);
    });
  }

  function switchTab(name) {
    state.activeTab = name;
    document.querySelectorAll(".tab").forEach((t) => t.classList.toggle("active", t.dataset.tab === name));
    el("tabText").classList.toggle("active", name === "text");
    el("tabLines").classList.toggle("active", name === "lines");
    el("tabTables").classList.toggle("active", name === "tables");
    el("tabJson").classList.toggle("active", name === "json");
  }

  function copyActiveTab() {
    const content = state.activeTab === "json" ? el("jsonOutput").textContent : el("textOutput").textContent;
    navigator.clipboard.writeText(content || "");
    const btn = el("btnCopyActive");
    btn.textContent = "Copied!";
    setTimeout(() => (btn.textContent = "Copy"), 1200);
  }

  function downloadText() {
    const r = state.extractResponse?.result;
    if (!r) return;
    let content = "";
    if (state.extractResponse.outputFormat === "agent") {
      content = r.text || "";
    } else {
      content = (r.pages || [])
        .map((p) => `===== Page ${p.pageNumber} [${p.source}, ${p.status}] =====\n${p.text || ""}`)
        .join("\n\n");
    }
    triggerDownload((state.fileName || "document") + ".txt", content, "text/plain;charset=utf-8");
  }

  function downloadJson() {
    const r = state.extractResponse?.result;
    if (!r) return;
    triggerDownload((state.fileName || "document") + ".json", JSON.stringify(r, null, 2), "application/json;charset=utf-8");
  }

  function triggerDownload(filename, content, mime) {
    const blob = new Blob([content], { type: mime });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = filename;
    a.click();
    URL.revokeObjectURL(url);
  }

  function renderEngineModal() {
    const info = state.engineInfo;
    if (!info) {
      el("engineModalBody").innerHTML = `<p class="muted">Engine info unavailable.</p>`;
      return;
    }

    const recs = (info.recognizers || [])
      .map((r) => `
        <tr>
          <td><strong>${esc(r.id)}</strong></td>
          <td>${esc(r.engine)}</td>
          <td>${esc(r.model)}</td>
          <td>${esc((r.languages || []).join(", ") || "-")}</td>
          <td><span class="status-badge ${r.available ? "status-success" : "status-failed"}">${r.available ? "Ready" : "Unavailable"}</span></td>
        </tr>`)
      .join("");

    el("engineModalBody").innerHTML = `
      <div class="kpi-grid">
        <div class="kpi-box"><div class="kpi-label">Runtime</div><div class="kpi-value">${esc(info.runtime)} (${esc(info.os)})</div></div>
        <div class="kpi-box"><div class="kpi-label">CPU / Threads</div><div class="kpi-value">${info.processorCount} cores / ${info.onnxThreads} threads</div></div>
        <div class="kpi-box"><div class="kpi-label">Detector</div><div class="kpi-value">${esc(info.detector?.id)} (${info.detector?.available ? "OK" : "Missing"})</div></div>
        <div class="kpi-box"><div class="kpi-label">Tesseract</div><div class="kpi-value">${info.tesseract?.loaded ? "Loaded" : "Unavailable"}</div></div>
      </div>
      <div class="muted">Models directory: <code>${esc(info.modelsDir)}</code></div>
      <div class="muted">Supported formats: ${esc((info.supportedFormats || []).join(", "))}</div>
      <div class="table-scroll">
        <table class="data-table">
          <tr><th>ID</th><th>Engine</th><th>Model</th><th>Codes</th><th>Status</th></tr>
          ${recs}
        </table>
      </div>`;
  }

  function startLoading(title, detail) {
    loadingTitle.textContent = title;
    loadingDetail.textContent = detail;
    loadingBanner.classList.remove("hidden");
    btnExtract.disabled = true;
    btnPlan.disabled = true;
    const t0 = performance.now();
    clearInterval(state.timerId);
    elapsedTimer.textContent = "0.0s";
    state.timerId = setInterval(() => {
      elapsedTimer.textContent = `${((performance.now() - t0) / 1000).toFixed(1)}s`;
    }, 100);
  }

  function stopLoading() {
    clearInterval(state.timerId);
    loadingBanner.classList.add("hidden");
    const hasDoc = Boolean(state.files.length || state.docId);
    btnExtract.disabled = !hasDoc;
    btnPlan.disabled = !hasDoc;
  }

  function formatBytes(n) {
    if (n < 1024) return `${n} B`;
    if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
    return `${(n / (1024 * 1024)).toFixed(2)} MB`;
  }

  function esc(val) {
    return String(val ?? "")
      .replaceAll("&", "&amp;")
      .replaceAll("<", "&lt;")
      .replaceAll(">", "&gt;")
      .replaceAll('"', "&quot;");
  }

  init();
})();
