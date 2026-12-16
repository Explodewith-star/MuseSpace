"""Offline tests. No Codex process, paid requests or production database."""
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

import check
import progress
import quota


def usage(minutes, used):
    return {"windowDurationMins": minutes, "usedPercent": used, "resetsAt": 200}


class QuotaTests(unittest.TestCase):
    def test_lowest_window_and_boundaries(self):
        cases = {
            "normal": (100, 50.01),
            "watch": (50, 49.99, 30.01),
            "warning": (30, 29.99, 15.01),
            "low": (15, 14.99, 13, 5.01),
            "handover": (5, 4.99, 2, 1, 0),
        }
        for level, values in cases.items():
            for left in values:
                for first, second in [(300, 10080), (10080, 300)]:
                    with self.subTest(left=left, limiting_window=first):
                        result = quota.evaluate([usage(first, 100 - left), usage(second, 0)], 100)
                        self.assertEqual(result["level"], level)
                        self.assertFalse(result["partial"])

    def test_partial_cannot_mask_handover(self):
        for first, second in [(300, 10080), (10080, 300)]:
            for other in (None, usage(second, -1), dict(usage(second, 0), resetsAt=100)):
                for left, level in [(5, "handover"), (0, "handover"), (5.01, "low"),
                                    (30, "warning"), (31, "unknown")]:
                    with self.subTest(window=first, left=left, other=other):
                        result = quota.evaluate([usage(first, 100 - left), other], 100)
                        self.assertTrue(result["partial"])
                        self.assertEqual(result["level"], level)

    def test_missing_or_expired(self):
        for invalid in ([], [None, {}], [usage(300, 100), usage(10080, 99)],
                        [usage(10, 66), dict(usage(300, 99), resetsAt="300")]):
            result = quota.evaluate(invalid, 200)
            self.assertEqual(result["level"], "unknown")
            self.assertTrue(result["partial"])
        for used in (-1, 101, 10**400, True, None, "99", float("inf"), float("nan")):
            with self.subTest(used=used):
                result = quota.evaluate([usage(300, used), usage(10080, used)], 100)
                self.assertEqual(result["level"], "unknown")
                self.assertEqual(result["windows"], {})
        self.assertEqual(quota.read_limits("unavailable")["level"], "unknown")

    def test_monitor_intervals(self):
        for level, snapshot, query in [
                ("normal", 120, 300), ("watch", 60, 300), ("unknown", 30, 300),
                ("warning", 30, 120), ("low", 30, 120), ("handover", 30, 120)]:
            with self.subTest(level=level):
                self.assertEqual(progress.intervals(level), (snapshot, query))


class RecoveryTests(unittest.TestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.root = Path(d.name).resolve()
        self.git("init", "-q")
        self.git("config", "core.autocrlf", "false")
        self.write("scripts/current.py", "before")
        self.write("scripts/lost.py", "old")
        self.write(".gitignore", "ignored.py\n")
        self.git("add", ".")
        self.git("-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                 "-c", "commit.gpgsign=false", "commit", "-qm", "baseline")
        self.base = progress.storage(self.root)

    def write(self, name, text):
        p = self.root / name
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf8")

    def git(self, *args):
        return progress.git(*args, cwd=self.root)

    def test_migrated_and_legacy_snapshots(self):
        paths = (progress.TASK, progress.HANDOFF, check.RULES,
                 "muse-space/docs/04-重构计划/README.md",
                 "AI协作/09-任务检查点/当前任务状态.json", "AI协作/07-会话交接/最新交接记录.md")
        for name in paths:
            self.write(name, "version 1")
        self.assertFalse(progress.safe("muse-space/docs_old/README.md"))
        self.assertFalse(progress.safe("muse-space/docs/.env.cloud"))
        snap = progress.snapshot(self.root)
        with tempfile.TemporaryDirectory() as review, patch("progress.tempfile.mkdtemp", return_value=review):
            out = Path(progress.export_copy(self.base, snap["name"]))
            for name in paths:
                self.assertEqual((out / "work" / name).read_text(), "version 1")

    def test_interrupted_with_mixed_changes(self):
        self.write("scripts/current.py", "staged")
        self.git("add", "scripts/current.py")
        self.write("scripts/current.py", "unfinished")
        self.write("muse-space-web/src/临时.ts", "new")
        (self.root / "scripts/lost.py").unlink()
        initial = self.git("status", "--porcelain")
        first = progress.snapshot(self.root)
        self.assertEqual(first, progress.snapshot(self.root))
        self.write("scripts/current.py", "later")
        with tempfile.TemporaryDirectory() as review, patch("progress.tempfile.mkdtemp", return_value=review):
            out = Path(progress.export_copy(self.base, first["name"]))
            self.assertEqual((out / "index/scripts/current.py").read_text(), "staged")
            self.assertEqual((out / "work/scripts/current.py").read_text(), "unfinished")
            self.assertEqual((out / "work/muse-space-web/src/临时.ts").read_text(), "new")
            self.assertIn({"status": " D", "path": "scripts/lost.py"}, progress.read(out / "manifest.json")["files"])
        self.assertEqual((self.root / "scripts/current.py").read_text(), "later")
        self.assertEqual(initial, self.git("status", "--porcelain"))

    def test_sensitive_ignored_and_binary(self):
        for name in ("scripts/ignored.py", "scripts/.env", "scripts/credentials.py", "notes.md",
                     "muse-space/data/draft.md", "scripts/private.ts", "scripts/appsettings.ts"):
            self.write(name, "private material")
        self.write("scripts/normal.py", "api" + "_key = " + repr("example_value"))
        self.write("scripts/binary.ts", "abc\0def")
        self.write("scripts/big.ts", "x" * (progress.MAX_FILE + 1))
        info = progress.snapshot(self.root)
        self.assertEqual(info["copies"], 0)
        with ZipFile(self.base / info["name"]) as arc:
            self.assertEqual(arc.namelist(), ["manifest.json"])
            self.assertNotIn(b"ignored.py", arc.read("manifest.json"))

    def test_broken_checkpoint_does_not_replace_latest(self):
        first = progress.snapshot(self.root)
        with patch("progress.os.replace", side_effect=OSError()):
            with self.assertRaises(OSError):
                progress.snapshot(self.root, True)
        self.assertEqual(first, progress.read(self.base / "latest.json"))
        self.assertTrue((self.base / first["name"]).is_file())

    def test_no_link_or_zip_escape(self):
        for path in ("scripts/../../bad.py", "scripts/..\\bad.py", "scripts/C:bad.py", "/scripts/bad.py"):
            self.assertFalse(progress.safe(path))
        with self.assertRaises(ValueError):
            progress.export_copy(self.base, "../snapshot-123.zip")
        with ZipFile(self.base / "snapshot-1.zip", "w") as arc:
            arc.writestr("manifest.json", json.dumps({"files": [{"path": "../bad.py", "work": "1"}]}))
        with self.assertRaises(ValueError):
            progress.export_copy(self.base, "snapshot-1.zip")

    def test_rotation(self):
        for i in range(32):
            (self.base / f"snapshot-{10**18 + i}.zip").touch()
        recent = progress.snapshot(self.root)
        self.assertEqual(len(list(self.base.glob("snapshot-*.zip"))), 30)
        self.assertTrue((self.base / recent["name"]).is_file())

    def test_bad_digest(self):
        with ZipFile(self.base / "snapshot-2.zip", "w") as arc:
            arc.writestr("manifest.json", json.dumps({"files": [{"path": "scripts/b.py", "work": "wrong"}]}))
            arc.writestr("work/scripts/b.py", "new")
        with self.assertRaises(ValueError):
            progress.export_copy(self.base, "snapshot-2.zip")


class DocumentationTests(unittest.TestCase):
    def setUp(self):
        self.record = "muse-space/docs/06-开发记录/record.md"
        self.doc = "muse-space/docs/03-小说生成引擎/说明.md"
        self.src = "muse-space/src/MuseSpace.Infrastructure/Drafting/Flow.cs"
        self.state = dict(id="T1", goal="g", updated="2026-12-12", base="0"*40, branch="test",
                          verification="untested", stage="dev", next="test", record=self.record)
        self.files = dict.fromkeys(check.REQUIRED | {self.record, self.doc, self.src}, "new")
        self.files[check.RULES] = (progress.ROOT / check.RULES).read_text(encoding="utf8")
        self.files[check.HANDOFF] = "T1"
        self.changed = {check.TASK, check.HANDOFF, self.src}

    def issues(self, old=None):
        self.files[check.TASK] = json.dumps(self.state)
        return check.validate(set(self.files), self.changed, self.files.get, lambda p: (old or {}).get(p, ""))

    def test_omitted_update_or_unrelated_doc(self):
        self.changed.add(self.record)
        self.assertTrue(any("生成" in e for e in self.issues()))
        self.changed.add(self.doc)
        self.assertEqual(self.issues(), [])
        self.changed.remove(check.HANDOFF)
        self.assertTrue(any("交接" in e for e in self.issues()))

    def test_docs_alone_also_require_a_real_handoff_update(self):
        self.changed = {self.doc}
        self.assertTrue(any("交接" in e for e in self.issues()))
        self.changed.add(check.HANDOFF)
        self.assertTrue(any("交接" in e for e in self.issues({check.HANDOFF: "T1\n"})))
        self.assertEqual(self.issues(), [])
        del self.files[self.doc]
        self.changed.remove(check.HANDOFF)
        self.assertTrue(any("交接" in e for e in self.issues()))

    def test_status_only(self):
        self.changed = {check.TASK}
        self.assertTrue(any("交接" in e for e in self.issues()))
        self.changed.add(check.HANDOFF)
        self.assertEqual(self.issues(), [])

    def test_deleted_docs_and_missing_links(self):
        self.changed.add(self.doc)
        del self.files[self.doc]
        self.files[check.ENTRY] = "[test](absent.md)"
        self.assertTrue(any("链接" in e for e in self.issues()))
        self.assertTrue(any("生成" in e for e in self.issues()))

    def test_docs_links_outside_handoff(self):
        self.changed.add(self.doc)
        self.files[self.doc] = "[folder](../06-开发记录)"
        self.assertEqual(self.issues(), [])
        self.files[self.doc] = "[wrong](../06-开发记录/unknown.md)"
        self.assertTrue(any("链接" in e for e in self.issues()))

    def test_tools_resolve_from_checkout(self):
        self.assertEqual((progress.ROOT / check.RULES).resolve(),
                         Path(__file__).resolve().with_name("文档映射.json"))
        self.assertTrue((progress.ROOT / progress.TASK).is_file())
        self.assertTrue((progress.ROOT / progress.HANDOFF).is_file())

    def test_no_stale_exemption(self):
        self.state["exceptions"] = {"生成": {"kind": "内部重构", "reason": "仅移动私有函数且输出未变化"}}
        self.assertEqual(self.issues(), [])
        old = {check.TASK: json.dumps(self.state)}
        self.state["updated"] = "2026-12-13"
        self.assertTrue(any("生成" in e for e in self.issues(old)))


if __name__ == "__main__":
    unittest.main(verbosity=2)
