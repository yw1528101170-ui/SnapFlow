/**
 * 轻量 YAML Front Matter 提取与展示（仅用于阅读面美化，不改写原始 Markdown 文本）。
 */
export function splitFrontMatter(markdown) {
  if (typeof markdown !== "string" || !markdown.startsWith("---")) {
    return { entries: [], body: markdown || "" };
  }

  const match = markdown.match(/^---\r?\n([\s\S]*?)\r?\n---(?:\r?\n|$)/);
  if (!match) {
    return { entries: [], body: markdown };
  }

  const rawYaml = match[1];
  const entries = parseSimpleYaml(rawYaml);
  if (!entries || entries.length === 0) {
    return { entries: [], body: markdown };
  }

  return {
    entries,
    body: markdown.slice(match[0].length),
  };
}

function parseSimpleYaml(raw) {
  const lines = raw.split(/\r?\n/);
  const entries = [];
  let currentListKey = null;
  let currentList = null;

  const flushList = () => {
    if (currentListKey && currentList) {
      entries.push({ key: currentListKey, value: currentList });
    }
    currentListKey = null;
    currentList = null;
  };

  for (const line of lines) {
    if (!line.trim() || line.trim().startsWith("#")) {
      continue;
    }

    const listMatch = line.match(/^\s*-\s+(.*)$/);
    if (listMatch && currentListKey) {
      currentList.push(stripQuotes(listMatch[1].trim()));
      continue;
    }

    const kvMatch = line.match(/^([A-Za-z0-9_.\-\u4e00-\u9fa5]+)\s*:\s*(.*)$/);
    if (!kvMatch) {
      // 出现非 YAML 键值/注释/列表的普通文本行，视为文档正文分隔线而非 Front Matter。
      return null;
    }

    flushList();
    const key = kvMatch[1].trim();
    const valRaw = kvMatch[2].trim();

    if (!valRaw) {
      currentListKey = key;
      currentList = [];
      continue;
    }

    if (valRaw.startsWith("[") && valRaw.endsWith("]")) {
      const items = valRaw
        .slice(1, -1)
        .split(",")
        .map((s) => stripQuotes(s.trim()))
        .filter(Boolean);
      entries.push({ key, value: items });
    } else {
      entries.push({ key, value: stripQuotes(valRaw) });
    }
  }

  flushList();
  return entries;
}

function stripQuotes(text) {
  if (
    (text.startsWith("\"") && text.endsWith("\"")) ||
    (text.startsWith("'") && text.endsWith("'"))
  ) {
    return text.slice(1, -1);
  }
  return text;
}

export function renderFrontMatter(hostEl, entries) {
  if (!hostEl) {
    return;
  }
  hostEl.textContent = "";
  if (!entries || entries.length === 0) {
    hostEl.hidden = true;
    return;
  }

  const details = document.createElement("details");
  details.className = "sf-fm-details";

  const summary = document.createElement("summary");
  summary.className = "sf-fm-summary";

  const chevron = document.createElement("span");
  chevron.className = "sf-fm-chevron";
  chevron.textContent = "▸";
  summary.appendChild(chevron);

  const titleEntry = entries.find((e) => e.key.toLowerCase() === "title");
  const titleSpan = document.createElement("span");
  titleSpan.className = "sf-fm-title";
  titleSpan.textContent = titleEntry && !Array.isArray(titleEntry.value)
    ? titleEntry.value
    : "文档属性";
  summary.appendChild(titleSpan);

  const dateEntry = entries.find((e) => /^(date|updated|created)$/i.test(e.key));
  const metaSpan = document.createElement("span");
  metaSpan.className = "sf-fm-meta";
  metaSpan.textContent = dateEntry && !Array.isArray(dateEntry.value)
    ? `${dateEntry.value} · ${entries.length} 项`
    : `${entries.length} 项`;
  summary.appendChild(metaSpan);

  const tagsEntry = entries.find((e) => /^(tags?|categories)$/i.test(e.key));
  if (tagsEntry) {
    const tags = Array.isArray(tagsEntry.value)
      ? tagsEntry.value
      : String(tagsEntry.value).split(/[,，]/).map((s) => s.trim()).filter(Boolean);
    if (tags.length > 0) {
      const tagsWrap = document.createElement("span");
      tagsWrap.className = "sf-fm-tags";
      for (const tag of tags.slice(0, 6)) {
        const chip = document.createElement("span");
        chip.className = "sf-fm-tag";
        chip.textContent = tag;
        tagsWrap.appendChild(chip);
      }
      summary.appendChild(tagsWrap);
    }
  }

  const grid = document.createElement("div");
  grid.className = "sf-fm-grid";
  for (const item of entries) {
    const k = document.createElement("div");
    k.className = "sf-fm-key";
    k.textContent = item.key;

    const v = document.createElement("div");
    v.className = "sf-fm-val";
    v.textContent = Array.isArray(item.value) ? item.value.join("、") : String(item.value);

    grid.appendChild(k);
    grid.appendChild(v);
  }

  details.appendChild(summary);
  details.appendChild(grid);
  hostEl.appendChild(details);
  hostEl.hidden = false;
}
