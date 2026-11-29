"""Portable regression fixture for the probes embedded in the Windows client. No SSH."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from uuid import UUID

SCRIPTS = Path(__file__).resolve().parents[1] / "src/ServerSync.Core/Terminal"


class SessionDiscoveryTests(unittest.TestCase):
    def test_node_and_python_discover_and_describe_the_same_history(self):
        with tempfile.TemporaryDirectory() as tmp:
            config = Path(tmp)
            project = config / "projects" / "fixture"
            project.mkdir(parents=True)
            registry = config / "sessions"
            registry.mkdir()
            ids = [str(UUID(int=i)) for i in range(1, 108)]
            for sid in ids[:103]:
                (project / (sid + ".jsonl")).write_text(json.dumps({"type": "user", "sessionId": sid,
                    "message": {"content": "Investigate the invoices"}}) + "\n", encoding="utf-8")
            main = project / (ids[0] + ".jsonl")
            with main.open("a", encoding="utf-8") as f:
                for record in [
                    {"type": "assistant", "message": {"content": [{"type": "tool_use", "name": "not a summary"}]}},
                    {"type": "assistant", "message": {"content": [{"type": "text", "text": "Found two duplicate receipts"}]}},
                    {"type": "dummy", "padding": "x" * 900000},
                    {"type": "summary", "summary": "核对发票与重复收据"},
                    {"type": "custom-title", "customTitle": "财务核对"},
                ]:
                    f.write(json.dumps(record, ensure_ascii=False) + "\n")
                f.write('{"partially_written":')
            os.utime(main, (100, 100))  # older than the hundred most recent transcripts
            for n, name in [(0, "workspace-6d"), (103, "财务核对")]:
                (registry / (str(n) + ".json")).write_text(json.dumps({
                    "sessionId": ids[n], "name": name, "nameSource": "derived" if n == 0 else "user",
                    "updatedAt": 1700000000000}), encoding="utf-8")
            (project / "sessions-index.json").write_text(json.dumps({"entries": [
                {"sessionId": ids[104], "customTitle": "Archived index entry", "modified": "2025-10-01T01:02:03Z"}]}))
            (config / "history.jsonl").write_text(json.dumps({"sessionId": ids[105],
                "timestamp": 1700000000000, "display": "Reconcile last month"}) + "\n")
            (project / "subagents").mkdir()
            (project / "subagents" / (ids[106] + ".jsonl")).write_text('{"type":"assistant"}\n')
            for engine, file in [("node", "session-list.js"), ("python3", "session-list.py")]:
                with self.subTest(engine=engine):
                    result = subprocess.run([engine, str(SCRIPTS / file)], check=True, capture_output=True,
                        text=True, env={**os.environ, "CLAUDE_CONFIG_DIR": tmp, "HOME": tmp}, timeout=15)
                    entries = [json.loads(line) for line in result.stdout.splitlines()]
                    rows = {entry["id"]: entry for entry in entries}
                    self.assertEqual(len(entries), 106)
                    self.assertEqual(set(rows), set(ids[:106]))
                    row = rows[ids[0]]
                    self.assertEqual(row["summary"], "财务核对")
                    self.assertEqual(row["conversationSummary"], "核对发票与重复收据")
                    self.assertIn("workspace-6d", row["aliases"])
                    self.assertIn("Investigate the invoices", row["conversationExcerpt"])
                    self.assertIn("Found two duplicate receipts", row["conversationExcerpt"])
                    self.assertNotIn("not a summary", row["conversationExcerpt"])
                    self.assertTrue(row["hasHistory"])
                    for i in [103, 104, 105]:
                        self.assertFalse(rows[ids[i]]["hasHistory"])
                    self.assertEqual(rows[ids[103]]["summary"], row["summary"])
                    self.assertIn("Reconcile last month", rows[ids[105]]["conversationExcerpt"])


if __name__ == "__main__":
    unittest.main()
