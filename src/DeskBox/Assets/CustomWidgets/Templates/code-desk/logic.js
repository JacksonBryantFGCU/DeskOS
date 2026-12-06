// Code: projects and git repos for a developer desktop (DeskOS).
// Both lists come from PowerShell scans of one folder; this script turns them into rows.

const KINDS = {
  node: { key: 'kindNode', fallback: 'Node', tone: 'emerald' },
  python: { key: 'kindPython', fallback: 'Python', tone: 'cyan' },
  dotnet: { key: 'kindDotnet', fallback: '.NET', tone: 'violet' },
  rust: { key: 'kindRust', fallback: 'Rust', tone: 'warning' },
  go: { key: 'kindGo', fallback: 'Go', tone: 'accent' },
  '': { key: 'kindFolder', fallback: 'Folder', tone: 'muted' }
};

function t(ctx, key, fallback, a, b, c, d) {
  if (ctx && typeof ctx.t === 'function') {
    const res = a === undefined ? ctx.t(key) : ctx.t(key, a, b, c, d);
    if (res && res !== key) return String(res);
  }
  let text = fallback || '';
  [a, b, c, d].forEach(function (value, index) {
    if (value !== undefined) text = text.split('{' + index + '}').join(String(value));
  });
  return text;
}

function parseScan(raw) {
  if (raw == null) return [];
  if (Array.isArray(raw)) return raw;
  const text = String(raw).trim();
  if (!text) return [];
  try {
    const value = JSON.parse(text);
    if (Array.isArray(value)) return value;
    return value && typeof value === 'object' ? [value] : [];
  } catch (e) {
    return [];
  }
}

function ago(ctx, iso) {
  const then = Date.parse(iso);
  const now = Date.parse(ctx.nowIso || '') || Date.now();
  if (!isFinite(then)) return '';
  const minutes = Math.max(0, Math.round((now - then) / 60000));
  if (minutes <= 1) return t(ctx, 'justNow', 'just now');
  if (minutes < 60) return t(ctx, 'minutesAgoFmt', '{0} min ago', minutes);
  const hours = Math.round(minutes / 60);
  if (hours < 24) return t(ctx, 'hoursAgoFmt', '{0} h ago', hours);
  const days = Math.round(hours / 24);
  if (days < 30) return t(ctx, 'daysAgoFmt', '{0} d ago', days);
  const months = Math.round(days / 30);
  return months < 12 ? t(ctx, 'monthsAgoFmt', '{0} mo ago', months) : t(ctx, 'yearsAgoFmt', '{0} y ago', Math.round(months / 12));
}

function vscodeUri(path) {
  return 'vscode-insiders://file/' + String(path).replace(/\\/g, '/');
}

function buildProjects(ctx) {
  const items = parseScan(ctx.state.projectsRaw);
  const query = String(ctx.state.query || '').trim().toLowerCase();
  const rows = [];
  for (const it of items) {
    const name = String(it.n || '');
    const path = String(it.p || '');
    if (!name || !path) continue;
    if (query && name.toLowerCase().indexOf(query) < 0) continue;
    const kind = KINDS[it.k || ''] || KINDS[''];
    const parts = [];
    if (it.b) parts.push('\u2387 ' + (it.b === 'detached' ? t(ctx, 'detachedText', 'detached') : it.b));
    const when = ago(ctx, it.t);
    if (when) parts.push(when);
    rows.push({
      id: path,
      title: name,
      path: path,
      meta: parts.join('  \u00b7  '),
      kindLabel: t(ctx, kind.key, kind.fallback),
      kindTone: kind.tone,
      uri: vscodeUri(path)
    });
  }

  ctx.computed.projectRows = rows;
  ctx.computed.projectCount = items.length;
  ctx.computed.projectsStatus = !items.length
    ? ''
    : query
      ? t(ctx, 'projectsFilteredFmt', '{0} of {1} projects', rows.length, items.length)
      : t(ctx, 'projectsCountFmt', '{0} projects', items.length);
  ctx.computed.projectsEmptyTitle = items.length ? t(ctx, 'noMatchTitle', 'No match') : t(ctx, 'noProjectsTitle', 'No projects found');
  ctx.computed.projectsEmptySubtitle = items.length ? t(ctx, 'noMatchSubtitle', 'Try another filter') : t(ctx, 'noProjectsSubtitle', '');
}

function buildRepos(ctx) {
  const repos = parseScan(ctx.state.reposRaw);
  const onlyAttention = ctx.settings.onlyAttention === true || ctx.settings.onlyAttention === 'true';
  let dirty = 0;
  let toPush = 0;
  let toPull = 0;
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
    const path = String(r.p || '');
    const branch = String(r.b || '');
    rows.push({
      id: path,
      title: String(r.n || ''),
      path: path,
      branchText: branch ? '\u2387 ' + (branch === '(detached)' ? t(ctx, 'detachedText', 'detached') : branch) : '',
      changes: changes,
      changesText: changes === 1 ? t(ctx, 'changesOneText', '1 change') : t(ctx, 'changesFmt', '{0} changes', changes),
      ahead: ahead,
      aheadText: t(ctx, 'aheadFmt', '{0} to push', ahead),
      behind: behind,
      behindText: t(ctx, 'behindFmt', '{0} to pull', behind),
      isClean: needs ? 'false' : 'true',
      hasUpstream: r.up ? 'true' : 'false',
      rank: (changes > 0 ? 4 : 0) + (behind > 0 ? 2 : 0) + (ahead > 0 ? 1 : 0),
      uri: vscodeUri(path)
    });
  }

  rows.sort(function (x, y) { return y.rank - x.rank; });
  const attention = repos.filter(function (r) { return (Number(r.c) || 0) + (Number(r.a) || 0) + (Number(r.bh) || 0) > 0; }).length;
  ctx.computed.repoRows = rows;
  ctx.computed.repoSummary = repos.length
    ? t(ctx, 'repoSummaryFmt', '{0} repos', repos.length, dirty, toPush, toPull)
    : '';
  ctx.computed.attentionBadge = attention ? String(attention) : '';
  ctx.computed.reposEmptyTitle = repos.length ? t(ctx, 'allCleanTitle', 'Everything is clean') : t(ctx, 'noReposTitle', 'No git repos found');
  ctx.computed.reposEmptySubtitle = repos.length ? t(ctx, 'allCleanSubtitle', '') : t(ctx, 'noReposSubtitle', '');
  ctx.computed.capsuleSummary = attention
    ? t(ctx, 'capsuleAttentionFmt', '{0} repos need attention', attention)
    : t(ctx, 'capsuleCleanFmt', '{0} projects', Number(ctx.computed.projectCount) || 0);
}

function build(ctx) {
  buildProjects(ctx);
  buildRepos(ctx);
}

export function onInit(ctx) {
  build(ctx);
}

export function onSourceData(ctx, sourceId, rawText) {
  if (sourceId === 'projectScan') ctx.state.projectsRaw = rawText;
  if (sourceId === 'repoScan') ctx.state.reposRaw = rawText;
  build(ctx);
}

export function onSettingsChange(ctx) {
  build(ctx);
}

export function refreshView(ctx) {
  build(ctx);
}

export function onGitDone(ctx, res) {
  const data = (res && res.data) || {};
  const out = String(data.stderr || data.stdout || (res && res.error) || '').trim().split(/\r?\n/).filter(Boolean);
  const pull = res && res.id === 'pull';
  const verdict = res && res.ok
    ? (pull ? t(ctx, 'pullDone', 'Pull finished') : t(ctx, 'fetchDone', 'Fetch finished'))
    : (pull ? t(ctx, 'pullFailed', 'Pull failed') : t(ctx, 'fetchFailed', 'Fetch failed'));
  ctx.state.lastResult = verdict + (out.length ? ': ' + out[out.length - 1] : '');
  ctx.dispatch({ type: 'source.refresh', targetId: 'repoScan' });
}
