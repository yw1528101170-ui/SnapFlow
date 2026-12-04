import {
  hideBoot,
  hideTip,
  initBridgeListener,
  isComposing,
  onHostMessage,
  post,
  showTip,
} from "./bridge.js";
import {
  applyReaderPrefs,
  applyReaderTheme,
  extractCleanReaderHtml,
  getReaderScroller,
  getScrollRatio,
  renderReader,
  scrollReaderToAnchor,
  setScrollRatio,
} from "./reader.js";
import {
  cancelPendingChange,
  ensureEditorMounted,
  flushChange,
  focusEditorSurface,
  getEditorEditableHost,
  getEditorScroller,
  getEditorValue,
  insertEditorMarkdown,
  isEditorMounted,
  refreshFocus,
  setEditorTheme,
  setEditorValue,
  setFocusMode,
} from "./editor.js";
import {
  applyOutlineVisibility,
  buildOutline,
  initOutlineEvents,
  scheduleOutline,
  syncActiveHeading,
} from "./outline.js";
import {
  closeFind,
  configureSearch,
  initSearchEvents,
  openFind,
  refreshSearch,
  scheduleSearchRefresh,
  updateReplaceAvailability,
} from "./search.js";
import { initLightboxEvents, isLightboxOpen, openLightboxForImage } from "./lightbox.js";

const state = {
  theme: "light",
  readingMode: true,
  readOnlyDocument: false,
  markdownText: "",
  outlineOpen: false,
  focusMode: false,
  fontSize: 16,
  measure: "standard",
  docSeq: 0,
};

function updateEmptyHint(text) {
  const hint = document.getElementById("emptyHint");
  if (!hint) {
    return;
  }
  const value = typeof text === "string" ? text : state.markdownText;
  const empty = value.trim().length === 0;
  hint.style.opacity = empty ? "1" : "0";
  hint.style.visibility = empty ? "visible" : "hidden";
}

function activeScroller() {
  return state.readingMode ? getReaderScroller() : getEditorScroller();
}

function updateProgress() {
  const bar = document.getElementById("sfProgress");
  const el = activeScroller();
  if (!bar || !el) {
    return;
  }
  const max = (el.scrollHeight || 0) - (el.clientHeight || 0);
  if (!Number.isFinite(max) || max < 80) {
    bar.style.opacity = "0";
    return;
  }
  const ratio = Math.min(1, Math.max(0, el.scrollTop / max));
  bar.style.width = (ratio * 100).toFixed(2) + "%";
  bar.style.opacity = state.readingMode && ratio > 0.004 && ratio < 0.999 ? "1" : "0";
}

function hookScroller(el) {
  if (!el || el.__sfScrollHooked) {
    return;
  }
  el.__sfScrollHooked = true;
  let ticking = false;
  el.addEventListener(
    "scroll",
    () => {
      if (ticking) {
        return;
      }
      ticking = true;
      requestAnimationFrame(() => {
        ticking = false;
        syncActiveHeading(false);
        updateProgress();
      });
    },
    { passive: true }
  );
}

function setTheme(theme) {
  const dark = theme === "dark";
  state.theme = dark ? "dark" : "light";
  document.documentElement.setAttribute("data-theme", state.theme);
  document.body.setAttribute("data-theme", state.theme);
  applyReaderTheme(state.theme);
  setEditorTheme(state.theme);
}

function showBanner({ text, showReload = false, showDismiss = false }) {
  const banner = document.getElementById("sfBanner");
  const textEl = document.getElementById("sfBannerText");
  const reloadBtn = document.getElementById("sfBannerReload");
  const dismissBtn = document.getElementById("sfBannerDismiss");
  if (!banner || !textEl) {
    return;
  }
  if (!text) {
    banner.hidden = true;
    return;
  }
  textEl.textContent = text;
  if (reloadBtn) {
    reloadBtn.hidden = !showReload;
  }
  if (dismissBtn) {
    dismissBtn.hidden = !showDismiss;
  }
  banner.hidden = false;
}

function hideBanner() {
  const banner = document.getElementById("sfBanner");
  if (banner) {
    banner.hidden = true;
  }
}

function toggleOutline(force) {
  state.outlineOpen = typeof force === "boolean" ? force : !state.outlineOpen;
  document.body.classList.toggle("sf-outline-open", state.outlineOpen);
  if (state.outlineOpen) {
    buildOutline();
  }
}

async function enterEdit() {
  if (state.readOnlyDocument) {
    showTip("文档超过只读阈值，已锁定为只读浏览模式。", 3600);
    post("uiState", "edit:off");
    return false;
  }
  if (!state.readingMode) {
    return true;
  }

  const seq = state.docSeq;
  const ratio = getScrollRatio(getReaderScroller());
  const readerScroll = getReaderScroller();
  const editorHost = document.getElementById("sfEditorHost");

  state.readingMode = false;
  document.body.classList.add("sf-editing");
  if (readerScroll) {
    readerScroll.hidden = true;
  }
  if (editorHost) {
    editorHost.hidden = false;
  }

  try {
    await ensureEditorMounted({
      theme: state.theme,
      initialValue: state.markdownText,
      onInput: (value) => {
        state.markdownText = value;
        updateEmptyHint(value);
        scheduleOutline();
        scheduleSearchRefresh();
        updateProgress();
      },
      onModeSwitch: () => {
        if (!state.readingMode) {
          hookScroller(getEditorScroller());
          updateProgress();
        }
      },
    });
  } catch (err) {
    if (seq === state.docSeq) {
      state.readingMode = true;
      document.body.classList.remove("sf-editing");
      if (readerScroll) {
        readerScroll.hidden = false;
      }
      if (editorHost) {
        editorHost.hidden = true;
      }
      post("uiState", "edit:off");
    }
    post("error", String(err && err.message ? err.message : err));
    return false;
  }

  if (seq !== state.docSeq || state.readingMode) {
    if (isEditorMounted() && getEditorValue() !== state.markdownText) {
      setEditorValue(state.markdownText);
    }
    return false;
  }

  const edScroll = getEditorScroller();
  hookScroller(edScroll);
  setScrollRatio(edScroll, ratio);
  focusEditorSurface();
  if (state.outlineOpen) {
    setTimeout(buildOutline, 30);
  }
  updateProgress();
  refreshSearch();
  post("uiState", "edit:on");
  return true;
}

async function exitEdit({ rerender = true } = {}) {
  if (state.readingMode) {
    return;
  }

  let ratio = 0;
  if (isEditorMounted()) {
    flushChange(false);
    const val = getEditorValue();
    if (typeof val === "string") {
      state.markdownText = val;
    }
    ratio = getScrollRatio(getEditorScroller());
  }

  state.readingMode = true;
  document.body.classList.remove("sf-editing");

  const readerScroll = getReaderScroller();
  const editorHost = document.getElementById("sfEditorHost");
  if (editorHost) {
    editorHost.hidden = true;
  }
  if (readerScroll) {
    readerScroll.hidden = false;
  }

  if (rerender) {
    const seq = state.docSeq;
    await renderReader(state.markdownText, {
      theme: state.theme,
      onRendered: () => {
        if (seq !== state.docSeq) {
          return;
        }
        setScrollRatio(readerScroll, ratio);
        if (state.outlineOpen) {
          buildOutline();
        }
        refreshSearch();
        updateProgress();
      },
    });
    if (seq !== state.docSeq) {
      return;
    }
  }

  updateEmptyHint(state.markdownText);
  updateProgress();
  post("uiState", "edit:off");
}

async function loadDocument(text, { readOnly = false, preserveScroll = false, autoEdit = true } = {}) {
  const seq = ++state.docSeq;
  const prevRatio = preserveScroll ? getScrollRatio(getReaderScroller()) : 0;

  cancelPendingChange();
  state.markdownText = typeof text === "string" ? text : "";
  state.readOnlyDocument = Boolean(readOnly);
  updateReplaceAvailability();

  clearBootEditOffTimer();
  if (readOnly) {
    showBanner({
      text: "超大文档已开启纯净只读模式（为保持流畅已禁用编辑）。",
      showDismiss: true,
    });
  } else {
    hideBanner();
  }

  // 无论已挂载还是异步挂载中都同步更新编辑器值，防止挂载完成时落回旧文档。
  setEditorValue(state.markdownText);

  if (!readOnly && autoEdit && state.markdownText.trim().length === 0) {
    await enterEdit();
    if (seq !== state.docSeq) {
      return;
    }
    updateEmptyHint(state.markdownText);
    return;
  }

  if (!state.readingMode) {
    await exitEdit({ rerender: false });
    if (seq !== state.docSeq) {
      return;
    }
  }

  const readerScroll = getReaderScroller();
  await renderReader(state.markdownText, {
    theme: state.theme,
    onRendered: () => {
      if (seq !== state.docSeq) {
        return;
      }
      if (preserveScroll) {
        setScrollRatio(readerScroll, prevRatio);
      } else if (readerScroll) {
        readerScroll.scrollTop = 0;
      }
      buildOutline();
      refreshSearch();
      updateProgress();
    },
  });
  if (seq !== state.docSeq) {
    return;
  }

  updateEmptyHint(state.markdownText);
  updateProgress();
}

function adjustFontSize(delta, reset = false) {
  state.fontSize = reset ? 16 : Math.min(24, Math.max(12, state.fontSize + delta));
  applyReaderPrefs({ fontSize: state.fontSize });
  showTip(`字号 ${state.fontSize}px`, 1400);
  post("uiState", "fontSize:" + state.fontSize);
}

function initHostListeners() {
  onHostMessage("setMarkdown", (payload) => {
    void loadDocument(typeof payload === "string" ? payload : "", { readOnly: false, preserveScroll: false });
  });

  onHostMessage("loadDocument", (payload) => {
    let parsed = null;
    if (typeof payload === "string") {
      try {
        parsed = JSON.parse(payload);
      } catch {
        parsed = { text: payload };
      }
    } else if (payload && typeof payload === "object") {
      parsed = payload;
    }
    if (!parsed) {
      return;
    }
    void loadDocument(parsed.text || "", {
      readOnly: Boolean(parsed.readOnly),
      preserveScroll: Boolean(parsed.preserveScroll),
      autoEdit: parsed.autoEdit !== false,
    });
  });

  onHostMessage("insertMarkdown", async (payload) => {
    if (!payload) {
      return;
    }
    if (await enterEdit()) {
      insertEditorMarkdown(payload);
      state.markdownText = getEditorValue() ?? state.markdownText;
      updateEmptyHint(state.markdownText);
    }
  });

  onHostMessage("getText", () => {
    if (!state.readingMode && isEditorMounted()) {
      flushChange(false);
      const val = getEditorValue();
      if (typeof val === "string") {
        state.markdownText = val;
      }
    }
    post("text", state.markdownText);
  });

  onHostMessage("getHtml", () => {
    if (!state.readingMode && isEditorMounted()) {
      const host = getEditorEditableHost();
      if (!host) {
        post("html", "");
        return;
      }
      const clone = host.cloneNode(true);
      if (clone.removeAttribute) {
        clone.removeAttribute("contenteditable");
      }
      const markers = clone.querySelectorAll
        ? clone.querySelectorAll('[class*="vditor-ir__marker"], [class*="vditor-wysiwyg__marker"]')
        : [];
      for (let i = 0; i < markers.length; i++) {
        if (markers[i].parentNode) {
          markers[i].parentNode.removeChild(markers[i]);
        }
      }
      if (clone.querySelectorAll) {
        const editableEls = clone.querySelectorAll("[contenteditable]");
        for (let i = 0; i < editableEls.length; i++) {
          editableEls[i].removeAttribute("contenteditable");
        }
      }
      post("html", clone.innerHTML || host.innerHTML || "");
      return;
    }
    post("html", extractCleanReaderHtml());
  });

  onHostMessage("setTheme", (payload) => {
    setTheme(payload === "dark" ? "dark" : "light");
  });

  onHostMessage("openFind", (payload) => {
    openFind(payload === "replace");
  });

  onHostMessage("setOutline", (payload) => {
    toggleOutline(payload !== "off");
  });

  onHostMessage("setFocus", (payload) => {
    state.focusMode = payload !== "off";
    setFocusMode(state.focusMode);
  });

  onHostMessage("setEditing", (payload) => {
    if (payload === "on") {
      void enterEdit();
    } else {
      void exitEdit();
    }
  });

  onHostMessage("setReadOnly", (payload) => {
    state.readOnlyDocument = payload === "on";
    updateReplaceAvailability();
    if (state.readOnlyDocument && !state.readingMode) {
      void exitEdit();
    }
  });

  onHostMessage("setReaderPrefs", (payload) => {
    let prefs = null;
    if (typeof payload === "string" && payload.startsWith("{")) {
      try {
        prefs = JSON.parse(payload);
      } catch {
        prefs = null;
      }
    } else if (payload && typeof payload === "object") {
      prefs = payload;
    }
    if (!prefs) {
      return;
    }
    if (typeof prefs.fontSize === "number") {
      state.fontSize = prefs.fontSize;
    }
    if (prefs.measure === "wide" || prefs.measure === "standard") {
      state.measure = prefs.measure;
    }
    applyReaderPrefs({ fontSize: state.fontSize, measure: state.measure });
  });

  onHostMessage("externalChanged", (payload) => {
    if (payload === "clear") {
      hideBanner();
      return;
    }
    showBanner({
      text: "磁盘上的文件已被其他程序修改。",
      showReload: true,
      showDismiss: true,
    });
  });

  onHostMessage("ping", () => {
    post("pong", state.markdownText);
  });
}

function initDocumentEvents() {
  document.addEventListener("selectionchange", refreshFocus);

  document.addEventListener(
    "keydown",
    (e) => {
      if (isComposing(e)) {
        return;
      }
      const key = (e.key || "").toLowerCase();
      if (e.key === "F5" || ((e.ctrlKey || e.metaKey) && !e.altKey && (key === "r" || key === "p"))) {
        e.preventDefault();
        return;
      }

      if (isLightboxOpen()) {
        return;
      }

      const targetId = e.target && e.target.id ? e.target.id : "";
      const inFind = targetId === "sfFindInput" || targetId === "sfReplaceInput";
      const inOutlineFilter = targetId === "sfOutlineFilter";

      if ((e.ctrlKey || e.metaKey) && !e.altKey && key === "s") {
        e.preventDefault();
        if (!state.readingMode) {
          flushChange(false);
        }
        post("save", "");
        return;
      }

      if ((e.ctrlKey || e.metaKey) && !e.altKey && key === "f") {
        e.preventDefault();
        openFind(false);
        return;
      }

      if ((e.ctrlKey || e.metaKey) && !e.altKey && key === "h") {
        e.preventDefault();
        openFind(true);
        return;
      }

      if ((e.ctrlKey || e.metaKey) && !e.altKey && key === "e") {
        e.preventDefault();
        if (state.readingMode) {
          void enterEdit();
        } else {
          void exitEdit();
        }
        return;
      }

      if ((e.ctrlKey || e.metaKey) && !e.altKey && (key === "=" || key === "+")) {
        e.preventDefault();
        adjustFontSize(1);
        return;
      }

      if ((e.ctrlKey || e.metaKey) && !e.altKey && key === "-") {
        e.preventDefault();
        adjustFontSize(-1);
        return;
      }

      if ((e.ctrlKey || e.metaKey) && !e.altKey && key === "0") {
        e.preventDefault();
        adjustFontSize(0, true);
        return;
      }

      if (e.key === "Escape") {
        if (isLightboxOpen()) {
          return;
        }
        if (inFind) {
          e.preventDefault();
          closeFind();
          return;
        }
        if (inOutlineFilter && e.target.value) {
          e.preventDefault();
          e.target.value = "";
          applyOutlineVisibility();
          return;
        }
        if (!state.readingMode) {
          e.preventDefault();
          void exitEdit();
          return;
        }
        return;
      }

      if (e.key === "F8") {
        e.preventDefault();
        state.focusMode = !state.focusMode;
        setFocusMode(state.focusMode);
        post("uiState", "focus:" + (state.focusMode ? "on" : "off"));
      } else if (e.key === "F9") {
        e.preventDefault();
        toggleOutline();
        post("uiState", "outline:" + (state.outlineOpen ? "on" : "off"));
      }
    },
    true
  );

  // 链接悬停提示与点击拦截
  document.addEventListener(
    "mouseover",
    (e) => {
      const anchor = e.target && e.target.closest ? e.target.closest(".vditor-reset a[href]") : null;
      if (!anchor) {
        return;
      }
      const href = anchor.getAttribute("href") || "";
      if (href) {
        showTip(href, 0);
      }
    },
    true
  );

  document.addEventListener(
    "mouseout",
    (e) => {
      const anchor = e.target && e.target.closest ? e.target.closest(".vditor-reset a[href]") : null;
      if (anchor) {
        hideTip();
      }
    },
    true
  );

  document.addEventListener(
    "error",
    (e) => {
      const img = e.target;
      if (!img || img.tagName !== "IMG" || !img.closest || !img.closest(".vditor-reset")) {
        return;
      }
      const src = img.getAttribute("src") || "";
      img.classList.add("sf-img-fail");
      if (/^file:/i.test(src)) {
        showTip("这张图用了 file:// 绝对路径，请改为相对笔记目录的路径。", 6000);
      } else if (/^https?:/i.test(src)) {
        showTip("远程图片加载失败（可能断网或链接失效）：" + src, 6000);
      } else {
        showTip("图片找不到：" + src + "（相对路径按笔记所在文件夹解析）", 6000);
      }
    },
    true
  );

  document.addEventListener(
    "click",
    (e) => {
      const anchor = e.target && e.target.closest ? e.target.closest(".vditor-reset a[href]") : null;
      if (anchor) {
        const href = anchor.getAttribute("href") || "";
        if (href.startsWith("#")) {
          e.preventDefault();
          e.stopPropagation();
          scrollReaderToAnchor(href);
          return;
        }
        e.preventDefault();
        e.stopPropagation();
        post("openLink", href);
        return;
      }

      if (!state.readingMode) {
        return;
      }

      const img = e.target && e.target.tagName === "IMG" ? e.target : null;
      if (img && img.closest && img.closest("#sfReader") && !img.classList.contains("sf-img-fail")) {
        e.preventDefault();
        e.stopPropagation();
        openLightboxForImage(img);
      }
    },
    true
  );

  const doneBtn = document.getElementById("sfDone");
  if (doneBtn) {
    doneBtn.addEventListener("click", () => {
      if (doneBtn.blur) {
        doneBtn.blur();
      }
      void exitEdit();
    });
  }

  const reloadBtn = document.getElementById("sfBannerReload");
  if (reloadBtn) {
    reloadBtn.addEventListener("click", () => {
      hideBanner();
      post("reloadExternal", "");
    });
  }

  const dismissBtn = document.getElementById("sfBannerDismiss");
  if (dismissBtn) {
    dismissBtn.addEventListener("click", hideBanner);
  }

  window.addEventListener("blur", () => {
    if (!state.readingMode) {
      flushChange(false);
    }
  });
  window.addEventListener("resize", updateProgress);
  window.addEventListener("error", (e) => {
    post("error", (e && e.message) || "页面脚本异常");
  });
}

function boot() {
  initBridgeListener();
  configureSearch({
    isEditing: () => !state.readingMode,
    isReadOnly: () => state.readOnlyDocument,
    enterEdit,
    onEdited: (forceFlush) => {
      if (isEditorMounted()) {
        const val = getEditorValue();
        if (typeof val === "string") {
          state.markdownText = val;
        }
        if (forceFlush) {
          flushChange(true);
        } else {
          post("change", state.markdownText);
        }
      }
    },
  });
  initOutlineEvents();
  initSearchEvents();
  initLightboxEvents();
  initHostListeners();
  initDocumentEvents();

  hookScroller(getReaderScroller());
  updateEmptyHint("");
  buildOutline();
  hideBoot();
  post("ready", "");
  bootEditOffTimer = setTimeout(() => {
    bootEditOffTimer = null;
    if (state.readingMode) {
      post("uiState", "edit:off");
    }
  }, 100);
}

let bootEditOffTimer = null;
function clearBootEditOffTimer() {
  if (bootEditOffTimer) {
    clearTimeout(bootEditOffTimer);
    bootEditOffTimer = null;
  }
}

boot();
