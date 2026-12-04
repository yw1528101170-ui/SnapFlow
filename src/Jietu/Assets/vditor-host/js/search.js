import { isComposing, post } from "./bridge.js";
import { getEditorEditableHost } from "./editor.js";

const searchState = {
  caseSensitive: false,
  wholeWord: false,
  regex: false,
  truncated: false,
  matches: [],
  matchMeta: [],
  activeIndex: -1,
};

let deps = {
  isEditing: () => false,
  isReadOnly: () => false,
  enterEdit: async () => false,
  onEdited: () => {},
};

export function configureSearch(nextDeps) {
  deps = { ...deps, ...nextDeps };
}

function findBar() {
  return document.getElementById("sfFind");
}

function searchRoot() {
  if (deps.isEditing()) {
    return getEditorEditableHost();
  }
  return document.getElementById("sfReader");
}

function supportsHighlights() {
  return typeof CSS !== "undefined" && CSS && CSS.highlights && typeof Highlight === "function";
}

function clearHighlights() {
  if (supportsHighlights()) {
    CSS.highlights.delete("sf-search");
    CSS.highlights.delete("sf-search-active");
  }
}

function collectTextNodes(root) {
  if (!root || typeof document.createTreeWalker !== "function") {
    return [];
  }
  const filterFlag = typeof NodeFilter !== "undefined" ? NodeFilter.SHOW_TEXT : 4;
  const walker = document.createTreeWalker(root, filterFlag);
  const nodes = [];
  let current = walker.nextNode();
  while (current) {
    const parent = current.parentElement;
    if (!parent || (!parent.closest(".sf-code-bar") && !parent.closest('[class*="vditor-ir__marker"]'))) {
      if ((current.textContent || "").length > 0) {
        nodes.push(current);
      }
    }
    current = walker.nextNode();
  }
  return nodes;
}

function buildMatcher(query) {
  if (!query) {
    return { ok: true, regex: null };
  }
  const flags = searchState.caseSensitive ? "g" : "gi";
  try {
    let pattern = searchState.regex ? query : escapeRegExp(query);
    if (searchState.wholeWord) {
      pattern = `\\b(?:${pattern})\\b`;
    }
    const re = new RegExp(pattern, flags);
    return { ok: true, regex: re };
  } catch {
    return { ok: false, regex: null };
  }
}

function escapeRegExp(text) {
  return text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

function blockContainerFor(textNode, root) {
  const el = textNode.parentElement;
  if (!el || typeof el.closest !== "function") {
    return root;
  }
  return el.closest("p, li, h1, h2, h3, h4, h5, h6, blockquote, td, th, pre, div") || root;
}

function locateNodeOffset(segments, globalOffset) {
  let lo = 0;
  let hi = segments.length - 1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    const seg = segments[mid];
    if (globalOffset <= seg.end) {
      if (mid === 0 || globalOffset > segments[mid - 1].end) {
        return { node: seg.node, offset: Math.max(0, globalOffset - seg.start) };
      }
      hi = mid - 1;
    } else {
      lo = mid + 1;
    }
  }
  const last = segments[segments.length - 1];
  return { node: last.node, offset: last.end - last.start };
}

function computeMatches(query, shouldPaint = true) {
  searchState.matches = [];
  searchState.matchMeta = [];
  searchState.activeIndex = -1;
  searchState.truncated = false;

  if (!query) {
    clearHighlights();
    return { ok: true, count: 0 };
  }

  const built = buildMatcher(query);
  if (!built.ok) {
    clearHighlights();
    return { ok: false, count: 0 };
  }

  const root = searchRoot();
  if (!root) {
    clearHighlights();
    return { ok: true, count: 0 };
  }

  const nodes = collectTextNodes(root);
  const ranges = [];
  const MAX_MATCHES = 1000;

  if (nodes.length > 0 && typeof document.createRange === "function") {
    // 按块级容器分组：先只求一次每个节点的所属容器，再按组匹配
    const containers = new Array(nodes.length);
    for (let i = 0; i < nodes.length; i++) {
      containers[i] = blockContainerFor(nodes[i], root);
    }
    let groupStart = 0;
    while (groupStart < nodes.length && !searchState.truncated) {
      const container = containers[groupStart];
      let groupEnd = groupStart + 1;
      while (groupEnd < nodes.length && containers[groupEnd] === container) {
        groupEnd++;
      }

      if (groupEnd - groupStart === 1) {
        const textNode = nodes[groupStart];
        const text = textNode.textContent || "";
        built.regex.lastIndex = 0;
        let m;
        while ((m = built.regex.exec(text)) !== null) {
          if (m[0].length === 0) {
            built.regex.lastIndex++;
            continue;
          }
          if (ranges.length >= MAX_MATCHES) {
            searchState.truncated = true;
            break;
          }
          const range = document.createRange();
          range.setStart(textNode, m.index);
          range.setEnd(textNode, m.index + m[0].length);
          ranges.push(range);
        }
      } else {
        const segments = [];
        let combined = "";
        for (let i = groupStart; i < groupEnd; i++) {
          const textNode = nodes[i];
          const text = textNode.textContent || "";
          const start = combined.length;
          combined += text;
          segments.push({ node: textNode, start, end: combined.length });
        }
        built.regex.lastIndex = 0;
        let m;
        while ((m = built.regex.exec(combined)) !== null) {
          if (m[0].length === 0) {
            built.regex.lastIndex++;
            continue;
          }
          if (ranges.length >= MAX_MATCHES) {
            searchState.truncated = true;
            break;
          }
          const startPos = locateNodeOffset(segments, m.index);
          const endPos = locateNodeOffset(segments, m.index + m[0].length);
          const range = document.createRange();
          range.setStart(startPos.node, startPos.offset);
          range.setEnd(endPos.node, endPos.offset);
          ranges.push(range);
          searchState.matchMeta.push({ match: Array.from(m), index: m.index, groups: m.groups, input: combined });
        }
      }

      groupStart = groupEnd;
    }
  } else {
    // 无头 DOM 桩兜底：按可见文本统计命中数
    const text = root.innerText || root.textContent || "";
    built.regex.lastIndex = 0;
    let m;
    while ((m = built.regex.exec(text)) !== null) {
      if (m[0].length === 0) {
        built.regex.lastIndex++;
        continue;
      }
      if (ranges.length >= MAX_MATCHES) {
        searchState.truncated = true;
        break;
      }
      ranges.push({ text: m[0], index: m.index });
      searchState.matchMeta.push({ match: Array.from(m), index: m.index, groups: m.groups, input: text });
    }
  }

  searchState.matches = ranges;
  if (ranges.length > 0) {
    searchState.activeIndex = 0;
  }
  if (shouldPaint) {
    paintHighlights();
  }
  return { ok: true, count: ranges.length, truncated: searchState.truncated };
}

function paintHighlights() {
  if (!supportsHighlights()) {
    return;
  }
  clearHighlights();
  const { matches, activeIndex } = searchState;
  if (!matches.length) {
    return;
  }
  const rest = [];
  let active = null;
  for (let i = 0; i < matches.length; i++) {
    if (typeof Range !== "undefined" && !(matches[i] instanceof Range)) {
      continue;
    }
    if (i === activeIndex) {
      active = matches[i];
    } else {
      rest.push(matches[i]);
    }
  }
  if (rest.length) {
    const h = new Highlight(...rest);
    h.priority = 0;
    CSS.highlights.set("sf-search", h);
  }
  if (active) {
    const hActive = new Highlight(active);
    hActive.priority = 1;
    CSS.highlights.set("sf-search-active", hActive);
  }
}

function updateCounterLabel(status) {
  const label = document.getElementById("sfFindCount");
  const input = document.getElementById("sfFindInput");
  if (!label || !input) {
    return;
  }
  if (!input.value.trim()) {
    label.textContent = "—";
    return;
  }
  if (status && !status.ok) {
    label.textContent = "正则无效";
    return;
  }
  const total = searchState.matches.length;
  if (!total) {
    label.textContent = "无结果";
    return;
  }
  const idx = searchState.activeIndex >= 0 ? searchState.activeIndex + 1 : 1;
  label.textContent = `${idx} / ${total}${searchState.truncated ? "+" : ""}`;
}

let searchRefreshTimer = null;

export function scheduleSearchRefresh() {
  const bar = findBar();
  if (!bar || !bar.classList.contains("sf-open")) {
    return;
  }
  const root = searchRoot();
  const textLen = root ? (root.textContent || root.innerText || "").length : 0;
  if (textLen <= 8000) {
    refreshSearch();
    return;
  }
  if (searchRefreshTimer) {
    clearTimeout(searchRefreshTimer);
  }
  searchRefreshTimer = setTimeout(() => {
    searchRefreshTimer = null;
    refreshSearch();
  }, 80);
}

export function refreshSearch() {
  if (searchRefreshTimer) {
    clearTimeout(searchRefreshTimer);
    searchRefreshTimer = null;
  }
  const bar = findBar();
  if (!bar || !bar.classList.contains("sf-open")) {
    return;
  }
  const input = document.getElementById("sfFindInput");
  const query = input ? input.value : "";
  const status = computeMatches(query.trim());
  updateCounterLabel(status);
}

export function openFind(expandReplace = false) {
  const bar = findBar();
  const input = document.getElementById("sfFindInput");
  if (!bar || !input) {
    return;
  }

  const allowReplace = Boolean(expandReplace) && !deps.isReadOnly();
  bar.classList.add("sf-open");
  bar.classList.toggle("sf-replace", allowReplace);
  updateReplaceAvailability();

  const sel = window.getSelection ? window.getSelection() : null;
  const picked = sel ? String(sel.toString()).trim() : "";
  if (picked.length > 0 && picked.length <= 60 && picked.indexOf("\n") < 0) {
    input.value = picked;
  }

  refreshSearch();
  input.focus();
  if (input.select) {
    input.select();
  }
}

export function toggleReplaceRow() {
  if (deps.isReadOnly()) {
    return;
  }
  const bar = findBar();
  if (!bar) {
    return;
  }
  if (!bar.classList.contains("sf-open")) {
    bar.classList.add("sf-open");
  }
  const expand = !bar.classList.contains("sf-replace");
  bar.classList.toggle("sf-replace", expand);
  const target = document.getElementById(expand ? "sfReplaceInput" : "sfFindInput");
  if (target) {
    target.focus();
    if (expand && target.select) {
      target.select();
    }
  }
  refreshSearch();
}

export function closeFind() {
  const bar = findBar();
  if (bar) {
    bar.classList.remove("sf-open");
  }
  clearHighlights();
}

export function updateReplaceAvailability() {
  const ro = deps.isReadOnly();
  const swap = document.getElementById("sfFindSwap");
  if (swap) {
    swap.disabled = ro;
    swap.title = ro ? "只读大文档不支持替换" : "展开替换行（Ctrl+H）";
  }
  if (ro) {
    const bar = findBar();
    if (bar) {
      bar.classList.remove("sf-replace");
    }
  }
}

function revealMatch(index) {
  const match = searchState.matches[index];
  if (!match) {
    return;
  }
  if (typeof match.startContainer === "object" && match.startContainer) {
    const el =
      match.startContainer.nodeType === 3
        ? match.startContainer.parentElement
        : match.startContainer;
    if (el && typeof el.scrollIntoView === "function") {
      el.scrollIntoView({ behavior: "smooth", block: "center" });
    }
  } else if (typeof window.find === "function") {
    const input = document.getElementById("sfFindInput");
    if (input && input.value.trim()) {
      try {
        window.find(input.value.trim(), searchState.caseSensitive, false, true, false, searchState.wholeWord, false);
      } catch {
        // 忽略无头桩异常
      }
    }
  }
}

export function findStep(back = false) {
  const input = document.getElementById("sfFindInput");
  const query = input ? input.value.trim() : "";
  if (!query) {
    return;
  }
  if (!searchState.matches.length) {
    refreshSearch();
  }
  const total = searchState.matches.length;
  if (!total) {
    return;
  }
  if (searchState.activeIndex < 0) {
    searchState.activeIndex = 0;
  } else {
    searchState.activeIndex = back
      ? (searchState.activeIndex - 1 + total) % total
      : (searchState.activeIndex + 1) % total;
  }
  paintHighlights();
  updateCounterLabel({ ok: true });
  revealMatch(searchState.activeIndex);
}

async function ensureEditableForReplace() {
  if (deps.isReadOnly()) {
    return false;
  }
  if (!deps.isEditing()) {
    return await deps.enterEdit();
  }
  return true;
}

function focusSearchHost() {
  const host = searchRoot();
  if (host && typeof host.focus === "function") {
    try {
      host.focus({ preventScroll: true });
    } catch {
      // 忽略
    }
  }
}

function replaceRangeWithText(range, replacement, skipFocus = false) {
  if (!skipFocus) {
    focusSearchHost();
  }
  try {
    if (range && typeof range.startContainer === "object" && window.getSelection) {
      const sel = window.getSelection();
      sel.removeAllRanges();
      sel.addRange(range);
    }
    return document.execCommand("insertText", false, replacement) === true;
  } catch (err) {
    post("error", "替换失败：" + err);
    return false;
  }
}

function expandReplacementTemplate(meta, template) {
  const m = meta.match;
  const input = meta.input;
  return template.replace(/\$([$&`']|<([^>]+)>|(\d{1,2}))/g, (tok, full, named, digits) => {
    if (full === "$") return "$";
    if (full === "&") return m[0];
    if (full === "`") return input.slice(0, meta.index);
    if (full === "'") return input.slice(meta.index + m[0].length);
    if (named !== undefined) {
      return meta.groups && Object.prototype.hasOwnProperty.call(meta.groups, named)
        ? (meta.groups[named] ?? "")
        : tok;
    }
    const idx = Number(digits);
    if (idx >= 1 && idx < m.length) {
      return m[idx] ?? "";
    }
    if (digits.length === 2) {
      const idx1 = Number(digits[0]);
      if (idx1 >= 1 && idx1 < m.length) {
        return (m[idx1] ?? "") + digits[1];
      }
    }
    return tok;
  });
}

function buildReplacementFormatter(query, template) {
  if (!searchState.regex) {
    return () => template;
  }
  return (_range, index) => {
    const meta = searchState.matchMeta[index];
    if (meta) {
      return expandReplacementTemplate(meta, template);
    }
    try {
      const flags = searchState.caseSensitive ? "" : "i";
      let pattern = query;
      if (searchState.wholeWord) {
        pattern = `\\b(?:${pattern})\\b`;
      }
      const re = new RegExp(pattern, flags);
      return _range && typeof _range.toString === "function" ? _range.toString().replace(re, template) : template;
    } catch {
      return template;
    }
  };
}

function formatReplacement(query, template, range, index) {
  return buildReplacementFormatter(query, template)(range, index);
}

export async function replaceOne() {
  const fi = document.getElementById("sfFindInput");
  const ri = document.getElementById("sfReplaceInput");
  if (!fi || !ri || !fi.value.trim()) {
    return;
  }
  if (!(await ensureEditableForReplace())) {
    return;
  }

  // 在 refreshSearch 重置 activeIndex 之前记住当前选中的命中序号，避免总是从第 1 个替换。
  const desiredIdx = searchState.activeIndex;
  refreshSearch();
  const matches = searchState.matches;
  if (!matches.length) {
    return;
  }
  const query = fi.value.trim();
  const idx = desiredIdx >= 0 && desiredIdx < matches.length ? desiredIdx : 0;
  const target = matches[idx];

  if (typeof target.startContainer === "object") {
    const nextText = formatReplacement(query, ri.value, target, idx);
    if (replaceRangeWithText(target, nextText)) {
      deps.onEdited(false);
    }
  } else if (typeof window.find === "function") {
    const nextText = formatReplacement(query, ri.value, target, idx);
    const found = window.find(query, searchState.caseSensitive, false, true, false, false, false) === true;
    if (found && replaceRangeWithText(null, nextText)) {
      deps.onEdited(false);
    }
  }

  refreshSearch();
  if (searchState.matches.length > 0) {
    searchState.activeIndex = Math.min(idx, searchState.matches.length - 1);
    paintHighlights();
    updateCounterLabel({ ok: true, count: searchState.matches.length, truncated: searchState.truncated });
  }
}

export async function replaceAll() {
  const fi = document.getElementById("sfFindInput");
  const ri = document.getElementById("sfReplaceInput");
  if (!fi || !ri || !fi.value.trim()) {
    return;
  }
  if (!(await ensureEditableForReplace())) {
    return;
  }

  const query = fi.value.trim();
  const status = computeMatches(query, false);
  if (!status.ok || !searchState.matches.length) {
    updateCounterLabel(status);
    return;
  }

  const total = searchState.matches.length;
  const formatMatch = buildReplacementFormatter(query, ri.value);
  focusSearchHost();
  // 从后往前替换，避免前面的 Range 偏移失效；若编辑器重排节点导致 Range 脱离文档则安全跳过。
  if (typeof searchState.matches[0].startContainer === "object") {
    for (let i = total - 1; i >= 0; i--) {
      const target = searchState.matches[i];
      if (target.startContainer && target.startContainer.isConnected === false) {
        continue;
      }
      const nextText = formatMatch(target, i);
      replaceRangeWithText(target, nextText, true);
    }
  } else if (typeof window.find === "function") {
    for (let i = 0; i < total; i++) {
      const nextText = formatMatch(searchState.matches[i], i);
      if (!window.find(query, searchState.caseSensitive, false, true, false, false, false)) {
        break;
      }
      if (!replaceRangeWithText(null, nextText, true)) {
        break;
      }
    }
  }

  deps.onEdited(true);
  refreshSearch();
}

function toggleOption(key, btnId) {
  searchState[key] = !searchState[key];
  const btn = document.getElementById(btnId);
  if (btn) {
    btn.classList.toggle("is-active", searchState[key]);
    btn.setAttribute("aria-pressed", searchState[key] ? "true" : "false");
  }
  refreshSearch();
}

export function initSearchEvents() {
  const input = document.getElementById("sfFindInput");
  if (input) {
    input.addEventListener("input", scheduleSearchRefresh);
    input.addEventListener("keydown", (e) => {
      if (isComposing(e)) {
        return;
      }
      if (e.key === "Enter") {
        e.preventDefault();
        findStep(e.shiftKey);
      } else if (e.key === "Escape") {
        e.preventDefault();
        closeFind();
      } else if (e.key === "Tab") {
        e.preventDefault();
        const ri = document.getElementById("sfReplaceInput");
        if (ri) {
          ri.focus();
          if (ri.select) {
            ri.select();
          }
        }
      }
    });
  }

  const repInput = document.getElementById("sfReplaceInput");
  if (repInput) {
    repInput.addEventListener("keydown", (e) => {
      if (isComposing(e)) {
        return;
      }
      if (e.key === "Enter") {
        e.preventDefault();
        void replaceOne();
      } else if (e.key === "Escape") {
        e.preventDefault();
        closeFind();
      } else if (e.key === "Tab") {
        e.preventDefault();
        if (input) {
          input.focus();
          if (input.select) {
            input.select();
          }
        }
      }
    });
  }

  const bind = (id, fn) => {
    const el = document.getElementById(id);
    if (el) {
      el.addEventListener("click", fn);
    }
  };

  bind("sfOptCase", () => toggleOption("caseSensitive", "sfOptCase"));
  bind("sfOptWord", () => toggleOption("wholeWord", "sfOptWord"));
  bind("sfOptRegex", () => toggleOption("regex", "sfOptRegex"));
  bind("sfFindPrev", () => findStep(true));
  bind("sfFindNext", () => findStep(false));
  bind("sfFindSwap", toggleReplaceRow);
  bind("sfFindClose", closeFind);
  bind("sfReplaceOne", () => void replaceOne());
  bind("sfReplaceAll", () => void replaceAll());
}
