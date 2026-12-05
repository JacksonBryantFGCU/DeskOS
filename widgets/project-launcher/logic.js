// DeskOS Project launcher: turns the PowerShell folder scan into list rows.

const KINDS = {
  node: { label: "Node", tone: "emerald" },
  python: { label: "Py", tone: "cyan" },
  dotnet: { label: ".NET", tone: "violet" },
  rust: { label: "Rust", tone: "warning" },
  "": { label: "Dir", tone: "muted" }
};

function parseScan(raw) {
  if (raw == null) return [];
  if (Array.isArray(raw)) return raw;
  const text = String(raw).trim();
  if (!text) return [];
  try {
    const value = JSON.parse(text);
    if (Array.isArray(value)) return value;
    return value && typeof value === "object" ? [value] : [];
  } catch (e) {
    return [];
  }
}

function ago(iso, nowIso) {
  const then = Date.parse(iso);
  const now = Date.parse(nowIso);
  if (!isFinite(then) || !isFinite(now)) return "";
  const minutes = Math.max(0, Math.round((now - then) / 60000));
  if (minutes < 60) return minutes <= 1 ? "just now" : minutes + " min ago";
  const hours = Math.round(minutes / 60);
  if (hours < 24) return hours + " h ago";
  const days = Math.round(hours / 24);
  if (days < 30) return days + " d ago";
  const months = Math.round(days / 30);
  return months < 12 ? months + " mo ago" : Math.round(months / 12) + " y ago";
}

function build(ctx) {
  const items = parseScan(ctx.state.scanRaw);
  const query = String(ctx.state.query || "").trim().toLowerCase();
  const rows = [];
  for (const it of items) {
    const name = String(it.n || "");
    const path = String(it.p || "");
    if (!name || !path) continue;
    if (query && name.toLowerCase().indexOf(query) < 0) continue;
    const kind = KINDS[it.k || ""] || KINDS[""];
    const parts = [];
    if (it.b) parts.push("⎇ " + it.b);
    const when = ago(it.t, ctx.nowIso);
    if (when) parts.push(when);
    rows.push({
      id: path,
      title: name,
      path: path,
      meta: parts.join("  ·  "),
      kindLabel: kind.label,
      kindTone: kind.tone,
      uri: "vscode-insiders://file/" + path.replace(/\\/g, "/")
    });
  }
  ctx.computed.rows = rows;
  ctx.computed.capsuleSummary = items.length + " projects";
  ctx.computed.status = items.length
    ? (query ? rows.length + " of " + items.length + " projects" : items.length + " projects · click to open in VS Code Insiders")
    : "";
  ctx.computed.emptyTitle = items.length ? "No match" : "No projects found";
  ctx.computed.emptySubtitle = items.length ? "Try another filter" : "Check the Projects folder in widget settings";
}

export function onInit(ctx) {
  build(ctx);
}

export function onSourceData(ctx, sourceId, rawText) {
  if (sourceId === "scan") {
    ctx.state.scanRaw = rawText;
  }
  build(ctx);
}

export function onSettingsChange(ctx) {
  build(ctx);
}

export function refreshView(ctx) {
  build(ctx);
}
