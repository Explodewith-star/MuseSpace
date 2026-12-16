"""Artificial identifiers and ratings only. No benchmark input or generated text."""
import copy
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from p1m4_offline import blind, evaluate


def boundary():
    manifest = {"candidate_sha": "a" * 40, "blind_seed": "b" * 64, "drafts": []}
    for group in "ABCD":
        for n in range(1, 4):
            manifest["drafts"].append({"slot": group + str(n), "attempt": 1, "kind": "first",
                                       "content_sha256": f"{len(manifest['drafts']) + 1:064x}"})
    packets = sorted(blind(manifest), key=lambda item: item["content_sha256"])
    reviews = [dict(packet, state="reviewed", evidence_sha256=f"{i + 100:064x}",
                    continuable=i < 10, baseline=i < 11, full_rewrite=i == 11,
                    key_false_clear=False, severe_false_clear=False)
               for i, packet in enumerate(packets)]
    return manifest, reviews


class FirstDraftTests(unittest.TestCase):
    def setUp(self):
        self.batch, self.reviews = boundary()

    def test_exact_boundary_and_four_equal_groups(self):
        result = evaluate(self.batch, self.reviews)
        self.assertTrue(result["thresholds_met"])
        self.assertEqual(result["denominator"], 12)
        self.assertEqual(result["counts"], dict(continuable=10, baseline=11, full_rewrite=1,
                                                key_false_clear=0, severe_false_clear=0,
                                                reviewed=12, unresolved=0, undelivered=0))
        self.assertEqual([x["slot"][0] for x in result["items"]], list("AAABBBCCCDDD"))

    def test_independent_vetoes_and_trace(self):
        for i, key, rule in [(9, "continuable", "continuable>=10"), (10, "baseline", "baseline>=11"),
                             (10, "full_rewrite", "full_rewrite<=1"),
                             (0, "key_false_clear", "key_false_clear=0"),
                             (1, "severe_false_clear", "severe_false_clear=0")]:
            with self.subTest(key=key):
                rows = copy.deepcopy(self.reviews)
                rows[i][key] = not rows[i][key]
                result = evaluate(self.batch, rows)
                self.assertFalse(result["thresholds_met"])
                self.assertEqual(result["failed_rules"], [rule])
                self.assertEqual(result["items"][i]["ratings"][key], rows[i][key])

    def test_missing_duplicate_unbalanced_invalid_attempt(self):
        for op in (lambda d: d.pop(), lambda d: d.append(d[0]), lambda d: d[0].update(slot="B4"),
                   lambda d: d[0].update(content_sha256=d[1]["content_sha256"]),
                   lambda d: d[0].update(slot="E1"), lambda d: d[0].update(attempt=True),
                   lambda d: d[0].update(kind="retry"), lambda d: d[0].update(kind="revision"),
                   lambda d: d[0].update(attempt=2, kind="retry")):
            batch = copy.deepcopy(self.batch)
            op(batch["drafts"])
            with self.assertRaises(ValueError):
                blind(batch)
            with self.assertRaises(ValueError):
                evaluate(batch, self.reviews)

    def test_undelivered_is_failure_even_if_retried(self):
        row = self.batch["drafts"][0]
        self.batch["drafts"].append(dict(row, attempt=2, kind="retry"))
        row["content_sha256"] = None
        self.assertEqual(len(blind(self.batch)), 11)
        result = evaluate(self.batch, self.reviews[1:])
        self.assertEqual((result["denominator"], result["counts"]["undelivered"]), (12, 1))
        self.assertEqual((result["counts"]["continuable"], result["counts"]["baseline"]), (9, 10))
        self.assertEqual(result["items"][0]["state"], "undelivered")
        self.assertFalse(result["thresholds_met"])
        with self.assertRaises(ValueError):
            evaluate(self.batch, self.reviews)

    def test_later_drafts_cannot_replace_a_failure(self):
        self.reviews[-1]["key_false_clear"] = True
        before = evaluate(self.batch, self.reviews)
        for n, kind in enumerate(("revision", "retry"), start=2):
            self.batch["drafts"].insert(0, dict(self.batch["drafts"][-1], attempt=n,
                                                kind=kind, content_sha256=f"{900 + n:064x}"))
        later = evaluate(self.batch, self.reviews)
        self.assertEqual([x["attempt"] for x in later.pop("excluded_later")], [2, 3])
        before.pop("excluded_later")
        self.assertEqual(before, later)
        self.assertFalse(later["thresholds_met"])

    def test_changed_content_or_candidate_invalidates_prior_reviews(self):
        for change, stale in [("hash", 1), ("sha", 12)]:
            batch = copy.deepcopy(self.batch)
            if change == "hash":
                batch["drafts"][0]["content_sha256"] = "f" * 64
            else:
                batch["candidate_sha"] = "c" * 40
            result = evaluate(batch, self.reviews)
            self.assertEqual(result["counts"]["unresolved"], stale)
            self.assertEqual(result["items"][0]["state"], "stale_review")
            self.assertFalse(result["thresholds_met"])

    def test_unresolved_never_counts_even_with_positive_flags(self):
        for edit in ({"state": "pending"}, {"state": "unreviewed"}, {"state": "insufficient_evidence"},
                     {"evidence_sha256": ""}, {"continuable": 1}, {"key_false_clear": None}):
            rows = copy.deepcopy(self.reviews)
            rows[0].update(edit)
            result = evaluate(self.batch, rows)
            self.assertEqual(result["counts"]["continuable"], 9)
            self.assertEqual(result["counts"]["baseline"], 10)
            self.assertEqual(result["counts"]["unresolved"], 1)
            self.assertFalse(result["thresholds_met"])
        missing = evaluate(self.batch, self.reviews[:-1])
        self.assertEqual(missing["failed_rules"], ["unresolved=0"])
        self.assertEqual(missing["items"][-1]["state"], "unreviewed")

    def test_duplicate_and_unknown_reviews_rejected(self):
        for extra in (self.reviews[0], dict(self.reviews[0], blind_id="e" * 64),
                      dict(self.reviews[0], attempt=2)):
            with self.assertRaises(ValueError):
                evaluate(self.batch, [extra, *self.reviews])

    def test_blind_projection_and_repeatability(self):
        packets = blind(self.batch)
        self.assertEqual(len({p["blind_id"] for p in packets}), 12)
        for p in packets:
            self.assertEqual(set(p), {"blind_id", "binding", "content_sha256"})
            for field in p.values():
                self.assertRegex(field, "^[0-9a-f]{64}$")
        result = evaluate(self.batch, self.reviews)
        self.batch["drafts"].reverse()
        self.reviews.reverse()
        self.assertEqual(blind(self.batch), packets)
        self.assertEqual(evaluate(self.batch, self.reviews), result)
        for key in ("answer", "generation_method", "prior_score"):
            batch = copy.deepcopy(self.batch)
            batch["drafts"][0][key] = 1
            with self.assertRaises(ValueError):
                blind(batch)

    def test_real_cli_and_duplicate_json_key(self):
        with tempfile.TemporaryDirectory() as tmp:
            batch, reviews = Path(tmp) / "batch.json", Path(tmp) / "reviews.json"
            batch.write_text(json.dumps(self.batch), encoding="utf-8")
            reviews.write_text(json.dumps(self.reviews), encoding="utf-8")

            def run(*args):
                return subprocess.run([sys.executable, "-B", Path(__file__).with_name("p1m4_offline.py"),
                                       *args], capture_output=True, text=True, timeout=10)

            packet = run("blind", batch)
            self.assertEqual(packet.returncode, 0, packet.stderr)
            self.assertEqual(json.loads(packet.stdout), blind(self.batch))
            result = run("score", batch, reviews)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(result.stdout, run("score", batch, reviews).stdout)
            self.reviews[0]["severe_false_clear"] = True
            reviews.write_text(json.dumps(self.reviews), encoding="utf-8")
            failure = run("score", batch, reviews)
            self.assertEqual(failure.returncode, 1)
            self.assertEqual(json.loads(failure.stdout)["failed_rules"], ["severe_false_clear=0"])
            batch.write_text('{"drafts":[],"drafts":[]}', encoding="utf-8")
            invalid = run("blind", batch)
            self.assertEqual(invalid.returncode, 2)
            self.assertEqual(invalid.stdout, "")
            self.assertIn("duplicate_json_key", invalid.stderr)


if __name__ == "__main__":
    unittest.main()
