const fs = require("fs");
const path = require("path");

const config = process.env.CLAUDE_CONFIG_DIR || path.join(process.env.HOME || "/home/node", ".claude");
const root = path.join(config, "projects");
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
const registry = new Map();
const indexed = new Map();
const files = [];

function clean(s) { return typeof s === "string" ? s.replace(/\s+/g, " ").trim().slice(0, 512) : ""; }
function optionalEntries(dir) {
  try { return fs.readdirSync(dir, {withFileTypes:true}); }
  catch (e) { if (e.code === "ENOENT") return []; throw e; }
}
const sessionsDir = path.join(config, "sessions");
for (const entry of optionalEntries(sessionsDir)) {
  if (!entry.isFile() || !entry.name.endsWith(".json")) continue;
  try {
    const file = path.join(sessionsDir, entry.name);
    const v = JSON.parse(fs.readFileSync(file, "utf8"));
    if (!uuid.test(v.sessionId)) continue;
    const id = v.sessionId.toLowerCase();
    const stamp = Number(v.updatedAt) || Number(v.nameSince) || Number(v.startedAt) || fs.statSync(file).mtimeMs;
    const records = registry.get(id) || [];
    records.push({ stamp, name: clean(v.name), derived: v.nameSource === "derived", cwd: clean(v.cwd) });
    registry.set(id, records);
  } catch (_) {}
}

function walk(directory) {
  let entries;
  try { entries = optionalEntries(directory); }
  catch (e) {
    if (directory !== root && ["EACCES", "EPERM"].includes(e.code)) return;
    throw e;
  }

  for (const entry of entries) {
    if (entry.name === "subagents") {
      continue;
    }
    const fullPath = path.join(directory, entry.name);
    if (entry.isDirectory()) {
      walk(fullPath);
    } else if (entry.isFile() && entry.name === "sessions-index.json") {
      try {
        const index = JSON.parse(fs.readFileSync(fullPath, "utf8"));
        for (const item of index.entries || []) {
          if (uuid.test(item?.sessionId)) indexed.set(item.sessionId.toLowerCase(), item);
        }
      } catch (_) {}
    } else if (entry.isFile() && entry.name.endsWith(".jsonl") && uuid.test(path.basename(entry.name, ".jsonl"))) {
      try {
        files.push({ path: fullPath, mtime: fs.statSync(fullPath).mtimeMs });
      } catch (_) {}
    }
  }
}

function userText(value) {
  const text = typeof value === "string" ? value : Array.isArray(value)
    ? value.filter(v => v?.type === "text" && typeof v.text === "string").map(v => v.text).join(" ") : "";
  const stripped = text.replace(/<system-reminder\b[^>]*>[\s\S]*?<\/system-reminder>/gi, "").trim();
  if (/^(?:<[/!\w-]+(?:\s|>)|\/[\w-]+(?:\s|$)|\[(?:Request interrupted|Pasted text|Image #)|This session is being continued from)/i.test(stripped)) return "";
  return clean(stripped);
}

function rememberPrompt(meta, value) {
  if (!value) return;
  meta.prompt ||= value;
  // A one-word acknowledgement should not displace a useful task description.
  if (value.length >= 8) meta.latest = value;
}

function sampleHistory() {
  const byID = new Map();
  let fd;
  try {
    fd = fs.openSync(path.join(config, "history.jsonl"), "r");
    const size = fs.fstatSync(fd).size, length = Math.min(size, 2 * 1024 * 1024);
    const buffer = Buffer.alloc(length);
    const n = fs.readSync(fd, buffer, 0, length, size - length);
    for (const line of buffer.subarray(0,n).toString("utf8").split("\n")) {
      let e;
      try { e = JSON.parse(line); } catch (_) { continue; }
      if (!e || !uuid.test(e.sessionId)) continue;
      const id = e.sessionId.toLowerCase();
      const meta = byID.get(id) || {};
      meta.stamp = Math.max(meta.stamp || 0, Number(e.timestamp) || 0);
      meta.cwd = clean(e.project) || meta.cwd;
      rememberPrompt(meta, userText(e.display));
      byID.set(id, meta);
    }
  } catch (_) {} finally { if (fd !== undefined) fs.closeSync(fd); }
  return byID;
}

walk(root);
files.sort((a, b) => b.mtime - a.mtime);

const emitted = new Set();
const inputHistory = sampleHistory();
function emit(id, meta, mtime, hasHistory) {
  const records = (registry.get(id) || []).sort((a,b) => b.stamp - a.stamp);
  const index = indexed.get(id) || {};
  // A registry name can be generated from cwd even when the transcript has a real title.
  const titled = [meta.custom, clean(index.customTitle), meta.ai, clean(index.aiTitle), ...records.filter(v => !v.derived).map(v => v.name)].filter(Boolean);
  const names = [...new Set([...titled, ...records.filter(v => v.derived).map(v => v.name)].filter(Boolean))];
  const inputs = inputHistory.get(id) || {};
  const cwd = meta.cwd || records.find(v => v.cwd)?.cwd || clean(index.projectPath) || inputs.cwd;
  const title = names[0] || "";
  const distinct = s => s && s.toLowerCase() !== title.toLowerCase();
  const conversationSummary = [meta.summary, clean(index.summary)].find(distinct) || "";
  const snippets = [meta.prompt, meta.lastPrompt, meta.latest, inputs.latest, inputs.prompt, userText(index.firstPrompt)].filter(distinct);
  const unique = [...new Set(snippets)];
  const shorten = s => s.length > 160 ? s.slice(0, 159) + "…" : s;
  const reply = distinct(meta.reply) && !unique.includes(meta.reply) ? shorten(meta.reply) : "";
  const conversationExcerpt = reply
    ? [unique.length ? shorten(unique[0]) : "", "Claude: " + reply].filter(Boolean).join("\n")
    : unique.slice(0, 2).map(shorten).join(" · ");
  process.stdout.write(JSON.stringify({id, mtime: Math.max(mtime, records[0]?.stamp || 0, inputs.stamp || 0) / 1000, usesFallbackName: !titled.length,
    summary: title, conversationSummary, conversationExcerpt, aliases: [...new Set([...names.slice(1), ...(meta.aliases || [])])], cwd, hasHistory}) + "\n");
  emitted.add(id);
}

for (const file of files) {
  const id = path.basename(file.path, ".jsonl").toLowerCase();
  if (emitted.has(id)) continue;
  let descriptor;
  try {
    descriptor = fs.openSync(file.path, "r");
    const size = fs.fstatSync(descriptor).size;
    if (!size) continue;
    const meta = {aliases: []};
    function sample(start, length) {
      const buffer = Buffer.alloc(length);
      const bytes = fs.readSync(descriptor, buffer, 0, length, start);
      for (const line of buffer.subarray(0, bytes).toString("utf8").split("\n")) {
        let e;
        try { e = JSON.parse(line); } catch (_) { continue; }
        if (!e || e.isSidechain || (e.sessionId && String(e.sessionId).toLowerCase() !== id)) continue;
        meta.cwd ||= clean(e.cwd);
        if (e.type === "user" && !e.isMeta && !e.isCompactSummary && !e.isSidechain)
          rememberPrompt(meta, userText(e.message?.content));
        if (e.type === "last-prompt") meta.lastPrompt = userText(e.lastPrompt) || meta.lastPrompt;
        if (e.type === "assistant" && !e.isSidechain && !e.isApiErrorMessage && e.message?.model !== "<synthetic>") {
          const reply = userText(e.message?.content);
          if (reply.length >= 8) meta.reply = reply;
        }
        const key = {"custom-title":"custom","ai-title":"ai","summary":"summary"}[e.type];
        const name = clean(e.customTitle || e.aiTitle || e.summary);
        if (["custom","ai","summary"].includes(key) && name) {
          if (meta[key]) meta.aliases.push(meta[key]);
          meta[key] = name;
        }
      }
    }
    const head = 256 * 1024, tail = 512 * 1024;
    if (size <= head + tail) sample(0, size);
    else { sample(0, head); sample(size - tail, tail); }
    emit(id, meta, file.mtime, true);
  } catch (_) {} finally { if (descriptor !== undefined) fs.closeSync(descriptor); }
}
for (const id of registry.keys()) if (!emitted.has(id)) emit(id, {}, 0, false);
for (const [id, input] of inputHistory) if (!emitted.has(id) && input.stamp > 0 && input.prompt) emit(id, {}, 0, false);
for (const [id, index] of indexed) if (!emitted.has(id)) emit(id, {}, Date.parse(index.modified || index.created) || 0, false);
