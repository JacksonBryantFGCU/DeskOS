// Loops (built into DeskOS): reads loops.json from the loops repo clone and ranks it
// the same way loops.py does (due within 7 days, then touched in the last 3 days,
// then the oldest), so the widget, the digest and LOOPS.md agree on "top 3".

const DAY = 86400000;

function t(ctx, key, fallback, a, b, c, d) {
  if (ctx && typeof ctx.t === "function") {
    const res = a === undefined ? ctx.t(key) : ctx.t(key, a, b, c, d);
    if (res && res !== key) return String(res);
  }
  let text = fallback || "";
  [a, b, c, d].forEach(function (value, index) {
    if (value !== undefined) text = text.split("{" + index + "}").join(String(value));
  });
  return text;
}

function parseLoops(raw) {
  if (raw == null) return null;
  // DeskOS parses JSON command output itself, so the state usually holds an
  // object already; plain text only arrives straight from onSourceData.
  if (typeof raw === "object") return Array.isArray(raw.loops) ? raw : null;
  const text = String(raw).replace(/^﻿/, "").trim();
  if (!text) return null;
  try {
    const data = JSON.parse(text);
    return data && Array.isArray(data.loops) ? data : null;
  } catch (e) {
    return null;
  }
}

function dayNumber(iso) {
  if (!iso) return null;
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(iso));
  return m ? Math.round(Date.UTC(+m[1], +m[2] - 1, +m[3]) / DAY) : null;
}

function todayNumber() {
  const d = new Date();
  return Math.round(Date.UTC(d.getFullYear(), d.getMonth(), d.getDate()) / DAY);
}

function isoFromDayNumber(n) {
  return new Date(n * DAY).toISOString().slice(0, 10);
}

function rank(loops, today) {
  const active = loops.filter(l => l.status === "now" && !(dayNumber(l.snoozed_until) > today));
  const touched = l => today - (dayNumber(l.last_touched) ?? today);
  const dueSoon = l => { const d = dayNumber(l.due); return d != null && d - today <= 7; };
  // Ties: sooner due date first, then by id, matching loops.py.
  const tie = (a, b) => (a.due || "9999-12-31").localeCompare(b.due || "9999-12-31") || String(a.id).localeCompare(String(b.id));
  const first = active.filter(dueSoon).sort((a, b) => dayNumber(a.due) - dayNumber(b.due) || tie(a, b));
  const second = active.filter(l => !first.includes(l) && touched(l) <= 3).sort((a, b) => touched(a) - touched(b) || tie(a, b));
  const rest = active.filter(l => !first.includes(l) && !second.includes(l)).sort((a, b) => touched(b) - touched(a) || tie(a, b));
  return first.concat(second, rest);
}

function dueInfo(ctx, loop, today) {
  const d = dayNumber(loop.due);
  if (d == null) return { state: "", text: "" };
  const left = d - today;
  if (left < 0) return { state: "overdue", text: left === -1 ? t(ctx, "overdueOne", "1 day overdue") : t(ctx, "overdueFmt", "{0} days overdue", -left) };
  if (left === 0) return { state: "soon", text: t(ctx, "dueToday", "due today") };
  if (left <= 7) return { state: "soon", text: left === 1 ? t(ctx, "dueTomorrow", "due tomorrow") : t(ctx, "dueInFmt", "due in {0} days", left) };
  return { state: "", text: "" };
}

function toRow(ctx, loop, index, today) {
  const due = dueInfo(ctx, loop, today);
  const age = today - (dayNumber(loop.last_touched) ?? today);
  const resume = loop.resume || {};
  const opens = Array.isArray(resume.open) ? resume.open.slice() : [];
  if (loop.project_path && !opens.includes(loop.project_path)) opens.unshift(loop.project_path);
  if (!opens.length && Array.isArray(loop.source)) opens.push(...loop.source);
  return {
    id: String(loop.id || ""),
    title: String(loop.title || ""),
    area: String(loop.area || ""),
    status: String(loop.status || ""),
    nextText: t(ctx, "nextFmt", "Next: {0}", String(loop.next_step || "")),
    rankText: loop.status === "now" && index < 3 ? "#" + (index + 1) : "",
    dueState: due.state,
    dueText: due.text,
    isStale: loop.status === "now" && age >= 7 ? "true" : "false",
    staleText: t(ctx, "staleFmt", "{0} days untouched", age),
    snoozeTo: isoFromDayNumber(today + 7),
    opens: opens.join("\n"),
    note: String(resume.note || "")
  };
}

function build(ctx) {
  const data = parseLoops(ctx.state.scanRaw);
  const today = todayNumber();
  const showParked = ctx.settings.showParked === true || ctx.settings.showParked === "true";
  if (!data) {
    ctx.computed.rows = [];
    ctx.computed.summary = "";
    ctx.computed.capsuleSummary = t(ctx, "noLoopsYet", "No loops yet");
    ctx.computed.dueBadge = "";
    ctx.computed.emptyTitle = ctx.state.scanRaw ? t(ctx, "cantRead", "Couldn't read loops.json") : t(ctx, "loading", "Loading loops");
    ctx.computed.emptySubtitle = t(ctx, "checkFolder", "Check the loops folder in widget settings");
    return;
  }
  const ranked = rank(data.loops, today);
  const rows = ranked.map((l, i) => toRow(ctx, l, i, today));
  if (showParked) {
    data.loops.filter(l => l.status === "parked").forEach(l => rows.push(toRow(ctx, l, 99, today)));
  }
  const dueCount = rows.filter(r => r.status === "now" && r.dueState !== "").length;
  const staleCount = rows.filter(r => r.isStale === "true").length;
  const parkedCount = data.loops.filter(l => l.status === "parked").length;
  ctx.computed.rows = rows;
  ctx.computed.summary = t(ctx, "summaryFmt", "{0} active · {1} due soon · {2} stale · {3} parked", ranked.length, dueCount, staleCount, parkedCount);
  ctx.computed.capsuleSummary = ranked.length ? t(ctx, "nextFmt", "Next: {0}", ranked[0].title) : t(ctx, "nothingActive", "Nothing active");
  ctx.computed.dueBadge = dueCount ? String(dueCount) : "";
  ctx.computed.emptyTitle = t(ctx, "nothingActive", "Nothing active");
  ctx.computed.emptySubtitle = parkedCount ? t(ctx, "parkedWaitingFmt", "{0} parked loops are waiting", parkedCount) : t(ctx, "addHint", "Add one with the + button");
}

function editorUri(ctx, path) {
  const scheme = String(ctx.settings.editor || "vscode-insiders").replace(/[^a-z-]/gi, "") || "vscode";
  return scheme + "://file/" + path.replace(/\\/g, "/");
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

// Click on a loop: reopen everything in its resume note.
export function resume(ctx) {
  const item = ctx.event?.item;
  if (!item) return;
  const opens = String(item.opens || "").split("\n").filter(Boolean);
  for (const target of opens.slice(0, 5)) {
    if (/^https?:\/\//i.test(target)) {
      ctx.dispatch({ type: "url.open", url: target });
    } else if (/^[a-z]:\\|^\\\\|^~|^%/i.test(target)) {
      ctx.dispatch({ type: "launcher.open", url: editorUri(ctx, target) });
    }
  }
  ctx.state.lastResult = item.note ? t(ctx, "whereStoppedFmt", "Where you stopped: {0}", item.note) : t(ctx, "openedFmt", "Opened {0} item(s) for {1}", opens.length, item.title);
}

export function onLoopCommandDone(ctx, res) {
  const data = (res && res.data) || {};
  const lines = String(data.stdout || data.stderr || (res && res.error) || "").trim().split(/\r?\n/).filter(Boolean);
  ctx.state.lastResult = lines.length ? lines[lines.length - 1] : (res && res.ok ? t(ctx, "saved", "Saved") : t(ctx, "wentWrong", "Something went wrong"));
  ctx.dispatch({ type: "source.refresh", targetId: "scan" });
}
