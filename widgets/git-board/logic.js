// DeskOS Git board: turns the PowerShell `git status --porcelain=v2 --branch` scan into rows.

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

function build(ctx) {
  const repos = parseScan(ctx.state.scanRaw);
  const onlyAttention = ctx.settings.onlyAttention === true || ctx.settings.onlyAttention === "true";
  let dirty = 0, toPush = 0, toPull = 0;
  const rows = [];
  for (const r of repos) {
    const changes = Number(r.c) || 0;
    const ahead = Number(r.a) || 0;
    const behind = Number(r.bh) || 0;
    const needs = changes > 0 || ahead > 0 || behind > 0;
    if (changes > 0) dirty++;
    if (ahead > 0) toPush++;
    if (behind > 0) toPull++;
    if (onlyAttention && !needs) continue;
    const path = String(r.p || "");
    const branch = String(r.b || "");
    rows.push({
      id: path,
      title: String(r.n || ""),
      path: path,
      branchText: branch ? "⎇ " + (branch === "(detached)" ? "detached" : branch) : "",
      changes: changes,
      changesText: changes === 1 ? "● 1 change" : "● " + changes + " changes",
      ahead: ahead,
      behind: behind,
      isClean: needs ? "false" : "true",
      hasUpstream: r.up ? "true" : "false",
      rank: (changes > 0 ? 4 : 0) + (behind > 0 ? 2 : 0) + (ahead > 0 ? 1 : 0),
      uri: "vscode-insiders://file/" + path.replace(/\\/g, "/")
    });
  }
  rows.sort((x, y) => y.rank - x.rank);
  const attention = repos.filter(r => (Number(r.c) || 0) + (Number(r.a) || 0) + (Number(r.bh) || 0) > 0).length;
  ctx.computed.rows = rows;
  ctx.computed.summary = repos.length
    ? repos.length + " repos · " + dirty + " with changes · " + toPush + " to push · " + toPull + " to pull"
    : "";
  ctx.computed.capsuleSummary = attention ? attention + " repos need attention" : (repos.length ? "All repos clean" : "No repos");
  ctx.computed.attentionBadge = attention ? String(attention) : "";
  ctx.computed.emptyTitle = repos.length ? "Everything is clean" : "No git repos found";
  ctx.computed.emptySubtitle = repos.length ? "Nothing to commit, push or pull" : "Check the repo folder in widget settings";
}

export function onInit(ctx) {
  build(ctx);
}

export function onSourceData(ctx, sourceId, rawText) {
  if (sourceId === "scan") ctx.state.scanRaw = rawText;
  build(ctx);
}

export function onSettingsChange(ctx) {
  build(ctx);
}

export function onGitDone(ctx, res) {
  const data = (res && res.data) || {};
  const out = String(data.stderr || data.stdout || res.error || "").trim().split(/\r?\n/).filter(Boolean);
  const verb = res && res.id === "pull" ? "Pull" : "Fetch";
  ctx.state.lastResult = (res && res.ok ? verb + " done" : verb + " failed") + (out.length ? ": " + out[out.length - 1] : "");
  ctx.dispatch({ type: "source.refresh", targetId: "scan" });
}
