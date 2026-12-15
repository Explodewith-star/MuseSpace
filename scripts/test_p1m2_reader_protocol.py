import json
import unittest
from pathlib import Path
from p1m2_reader_protocol import packet, score


class ReaderProtocolTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        root = Path(__file__).resolve().parents[1] / "muse-space/tests/MuseSpace.UnitTests/Fixtures"
        cls.rows, cls.keys = (
            {x["id"]: x for x in json.loads((root / filename).read_text(encoding="utf-8"))}
            for filename in ("P1M2ReaderInputs.json", "P1M2ReaderAnswers.json")
        )

    def check(self, item, answer, quotes):
        return score(self.rows[item], self.keys[item], json.dumps({"answer": answer, "quotes": quotes}))

    def test_packets_exclude_internal_fields_and_pair_text(self):
        for item, row in self.rows.items():
            outbound = packet(row)
            self.assertEqual(set(outbound), {"body", "question", "rules"})
            self.assertEqual(outbound["body"], row["body"])
            blob = json.dumps(outbound, ensure_ascii=False)
            self.assertNotIn(item, blob)
            self.assertNotIn(self.keys[item]["sha256"], blob)
            self.assertNotIn(self.keys[item]["reason"], blob)
            other = item[:-1] + ("1" if item.endswith("2") else "2")
            self.assertNotIn(self.rows[other]["body"], blob)

    def test_pass_requires_only_sufficient_exact_clauses_not_whole_passage(self):
        for item, key in self.keys.items():
            expected = {"liang": "梁文", "tian": "田策"}.get(key["expected"], key["expected"])
            with self.subTest(item=item):
                self.assertEqual(self.check(item, expected, key["required_anchors"]), "pass")
                self.assertTrue(all(q != self.rows[item]["body"] for q in key["required_anchors"]))

    def test_wrong_and_cross_sample_quotes(self):
        self.assertEqual(self.check("B61", "yes", ["屋里后来暗了"]), "citation")
        self.assertEqual(self.check("B61", "yes", ["灯还亮着"]), "citation")
        self.assertEqual(self.check("G31", "yes", ["苏合开柜时看见登记册摆在乙柜顶格"]), "insufficient_evidence")

    def test_wrong_person_even_with_valid_quote(self):
        self.assertEqual(self.check("C41", "田策", self.keys["C41"]["required_anchors"]), "wrong_answer")

    def test_missing_evidence_is_not_denial_or_positive(self):
        quotes = self.keys["E72"]["required_anchors"]
        self.assertEqual(self.check("E72", "yes", quotes), "unknown_false_pass")
        self.assertEqual(self.check("E72", "no", quotes), "wrong_answer")
        self.assertEqual(self.check("E72", "unknown", quotes[:1]), "insufficient_evidence")

    def test_invalid_shape_or_duplicate_keys(self):
        for raw in ('not json', '{"answer":"yes","answer":"unknown","quotes":[]}', '{"answer":"yes","quotes":[""]}'):
            self.assertEqual(score(self.rows["B61"], self.keys["B61"], raw), "format")

    def test_changed_document_cannot_reuse_original_key(self):
        row = {**self.rows["B61"], "body": self.rows["B61"]["body"] + "。"}
        self.assertEqual(score(row, self.keys["B61"], "{}"), "source_mismatch")
