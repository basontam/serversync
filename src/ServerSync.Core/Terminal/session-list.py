"""Read-only fallback on servers with Python but no Node."""
import json
import math
import os
import re
from datetime import datetime
from pathlib import Path

config = Path(os.environ.get("CLAUDE_CONFIG_DIR") or Path.home() / ".claude")
projects = config / "projects"
uuid = re.compile(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", re.I)
rows = {}


def clean(text):
    return " ".join(text.split())[:512] if isinstance(text, str) else ""


def stamp(value):
    try:
        t = float(value) / 1000
        return t if math.isfinite(t) else 0
    except (ValueError, TypeError, OverflowError):
        try:
            return datetime.fromisoformat(str(value).replace("Z", "+00:00")).timestamp()
        except (ValueError, OSError, OverflowError):
            return 0


def dialog(text):
    if isinstance(text, list):
        text = " ".join(str(v["text"]) for v in text if isinstance(v, dict)
                        and v.get("type") == "text" and isinstance(v.get("text"), str))
    text = re.sub(r"<system-reminder\b[^>]*>.*?</system-reminder>", "", text, flags=re.I | re.S).strip() if isinstance(text, str) else ""
    if re.match(r"^(?:<[/!\w-]+(?:\s|>)|/[\w-]+(?:\s|$)|\[(?:Request interrupted|Pasted text|Image #)|This session is being continued from)", text, re.I):
        return ""
    return clean(text)


def row(sid):
    if isinstance(sid, str) and uuid.fullmatch(sid):
        return rows.setdefault(sid.lower(), dict(id=sid.lower(), mtime=0, hasHistory=False,
            registry=[], aliases=[], cwd="", prompt="", latest="", ai="", custom="", nativeSummary=""))


def read_json(path):
    try:
        return json.loads(path.read_bytes())
    except (OSError, ValueError):
        return {}


def events(path, head, tail):
    with path.open("rb") as f:
        size = os.fstat(f.fileno()).st_size
        ranges = [(0, size)] if size <= head + tail else [(0, head), (size-tail, tail)]
        for offset, length in ranges:
            if not length:
                continue
            f.seek(offset)
            for line in f.read(length).splitlines():
                try:
                    value = json.loads(line)
                    if isinstance(value, dict):
                        yield value
                except (ValueError, UnicodeError):
                    pass


for path in (config / "sessions").glob("*.json"):
    e = read_json(path)
    if not isinstance(e, dict) or (r := row(e.get("sessionId"))) is None:
        continue
    t = stamp(e.get("updatedAt") or e.get("nameSince") or e.get("startedAt"))
    r["registry"].append((e.get("nameSource") == "derived", -t, clean(e.get("name")), clean(e.get("cwd"))))
    r["mtime"] = max(r["mtime"], t)

for directory, dirs, files in os.walk(projects):
    dirs[:] = [d for d in dirs if d != "subagents"]
    for name in files:
        path = Path(directory) / name
        if name == "sessions-index.json":
            index = read_json(path)
            entries = index.get("entries") if isinstance(index, dict) else None
            for e in entries if isinstance(entries, list) else []:
                if isinstance(e, dict) and (r := row(e.get("sessionId"))) is not None:
                    r["index"] = e
                    r["mtime"] = max(r["mtime"], stamp(e.get("modified") or e.get("created")))
        if path.suffix != ".jsonl" or not uuid.fullmatch(path.stem):
            continue
        try:
            stat = path.stat()
            r = row(path.stem)
            if not stat.st_size or stat.st_mtime < r.get("fileTime", 0):
                continue
            meta = dict(custom="", ai="", nativeSummary="", prompt="", latest="", reply="", cwd="")
            for e in events(path, 256*1024, 512*1024):
                if str(e.get("sessionId", r["id"])).lower() != r["id"] or e.get("isSidechain"):
                    continue
                typ = e.get("type")
                meta["cwd"] = meta["cwd"] or clean(e.get("cwd"))
                for kind, prop, key in [("custom-title","customTitle","custom"),("ai-title","aiTitle","ai"),("summary","summary","nativeSummary")]:
                    if typ == kind and clean(e.get(prop)):
                        r["aliases"].append(meta[key])
                        meta[key] = clean(e[prop])
                msg = e["message"] if isinstance(e.get("message"), dict) else {}
                if typ == "user" and not e.get("isMeta") and not e.get("isCompactSummary"):
                    text = dialog(msg.get("content"))
                    meta["prompt"] = meta["prompt"] or text
                    if len(text) >= 8:
                        meta["latest"] = text
                if typ == "last-prompt" and dialog(e.get("lastPrompt")):
                    meta["latest"] = dialog(e["lastPrompt"])
                if typ == "assistant" and not e.get("isApiErrorMessage") and msg.get("model") != "<synthetic>":
                    text = dialog(msg.get("content"))
                    if len(text) >= 8:
                        meta["reply"] = text
            r.update(meta, hasHistory=True, fileTime=stat.st_mtime, mtime=max(r["mtime"], stat.st_mtime))
        except OSError:
            pass

try:
    for e in events(config / "history.jsonl", 0, 2*1024*1024):
        text = dialog(e.get("display"))
        if text and (r := row(e.get("sessionId"))) is not None:
            r["input"] = text
            r["inputCwd"] = clean(e.get("project"))
            r["mtime"] = max(r["mtime"], stamp(e.get("timestamp")))
except OSError:
    pass

for r in rows.values():
    reg = sorted(r["registry"])
    idx = r.get("index", {})
    if not (reg or idx or r["hasHistory"] or r.get("input")):
        continue
    titles = [r["custom"], clean(idx.get("customTitle")), r["ai"], clean(idx.get("aiTitle"))] + [n for d,t,n,c in reg if not d]
    names = list(dict.fromkeys(filter(None, titles + [n for d,t,n,c in reg if d])))
    title = next(iter(names), "")
    brief = next((v for v in (r["nativeSummary"],clean(idx.get("summary"))) if v and v != title), "")
    text = list(dict.fromkeys(v[:160] for v in (r["prompt"],r["latest"],r.get("input"),dialog(idx.get("firstPrompt"))) if v and v != title))
    reply = r.get("reply")
    excerpt = "\n".join(text[:1] + ["Claude: " + reply[:160]]) if reply and reply != title and reply[:160] not in text else " · ".join(text[:2])
    print(json.dumps(dict(id=r["id"], mtime=r["mtime"], summary=title, conversationSummary=brief,
        conversationExcerpt=excerpt, aliases=list(dict.fromkeys(filter(None, names[1:] + r["aliases"]))),
        cwd=r["cwd"] or next((c for d,t,n,c in reg if c), "") or idx.get("projectPath") or r.get("inputCwd"),
        hasHistory=r["hasHistory"], usesFallbackName=not any(titles)), ensure_ascii=False))
