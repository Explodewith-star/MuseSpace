import json
import unittest
from pathlib import Path
from dataclasses import replace

from draft_continuity import Window, audit, evaluate, select_windows


class ContinuityTests(unittest.TestCase):
    def setUp(self):
        self.text = "书箱放在车头。\n\n风刮起来。\n她看了看表。\n书箱还在车尾。"
        self.window = Window("书箱", 1, 4)
        self.events = [
            dict(p=1, quote="书箱放在车头", op="put", place="车头"),
            dict(p=4, quote="书箱还在车尾", op="at", place="车尾"),
        ]

    def result(self, text=None, events=None, fingerprint=None):
        return audit(text or self.text, self.window, fingerprint or self.window.digest(self.text),
                     {"events": self.events if events is None else events})

    def test_isolated_pairs_without_a_live_provider(self):
        pairs = Path(__file__).with_name("fixtures") / "draft_continuity.json"
        examples = json.loads(pairs.read_text("utf8"))
        self.assertEqual(8, len(examples))
        for doc in examples:
            with self.subTest(expected=doc["expected"], points=doc["points"]):
                window, = evaluate(doc)["windows"]
                self.assertEqual(doc["expected"], window["status"])
                self.assertEqual([(1, 4)] if doc["expected"] == "review" else [], window["pairs"])
                self.assertNotIn("user", window)
                revised = dict(doc, body=doc["body"] + "\n故事继续。")
                self.assertEqual("unverified", evaluate(revised)["windows"][0]["status"])

    def test_static_change_is_a_hint_only(self):
        self.assertEqual(("review", [(1, 4)]), self.result())

    def test_explicit_move_and_consistent_location(self):
        for op, quote, place in [("put", "他把书箱放在车尾", "车尾"),
                                 ("at", "书箱仍在车头", "车头")]:
            body = self.text.replace("书箱还在车尾", quote)
            events = [self.events[0], dict(p=4, quote=quote, op=op, place=place)]
            self.assertEqual(("no_signal", []), self.result(body, events, self.window.digest(body)))

    def test_hand_and_place(self):
        for op, quote, status in [("held", "他还提着书箱", "review"), ("take", "他提起书箱", "no_signal")]:
            body = self.text.replace("书箱还在车尾", quote)
            events = [self.events[0], dict(p=4, quote=quote, op=op, place="")]
            self.assertEqual(status, self.result(body, events, self.window.digest(body))[0])

    def test_incomplete_or_untrusted_observations(self):
        for row in [None, {}, dict(self.events[1], p=True), dict(self.events[1], p=5),
                    dict(self.events[1], op="believe"), dict(self.events[1], place="车头"),
                    dict(self.events[1], quote="不在原稿里")]:
            self.assertEqual(("unverified", []), self.result(events=[self.events[0], row]))
        for seq in [[], self.events[:1], self.events[::-1], self.events * 2]:
            self.assertEqual(("unverified", []), self.result(events=seq))
        self.assertEqual("unverified", self.result(text=self.text+"\n后记")[0])
        self.assertEqual("unverified", self.result(fingerprint=replace(self.window, item="箱").digest(self.text))[0])

    def test_overlapping_or_ambiguous_quotes(self):
        body = self.text.replace("书箱放在车头", "书箱放在车头。书箱放在车头")
        self.assertEqual("unverified", self.result(body, fingerprint=self.window.digest(body))[0])
        self.assertEqual("unverified", self.result(events=[self.events[0], self.events[0], self.events[1]])[0])

    def test_same_paragraph_contact_needs_context(self):
        body = self.text.replace("车头。", "车头。他还扶着书箱。")
        events = [self.events[0], dict(p=1, quote="他还扶着书箱", op="held", place=""), self.events[1]]
        self.assertEqual("unverified", self.result(body, events, self.window.digest(body))[0])

    def test_location_and_hand_are_not_inferred_from_other(self):
        reply = [dict(row, op="other", place="") for row in self.events]
        self.assertEqual("unverified", self.result(events=reply)[0])

    def test_literals_are_not_actions(self):
        for prefix in ["【章末逐字】", " 【逐字】"]:
            self.assertEqual([], select_windows([prefix + "第一次没搬进书箱，第二次搬进了书箱"], self.text))

    def test_extract_only_a_repeated_object_in_a_retry(self):
        point = "小陈第一次没能搬进书箱，第二次搬进了书箱"
        self.assertEqual([self.window], select_windows([point], self.text))
        for points in [[], ["小陈搬进书箱"], [point.replace("了书箱", "了书桌")]]:
            self.assertEqual([], select_windows(points, self.text))
        self.assertEqual([], select_windows([point], self.text.replace("风", "雨"*1100)))
        self.assertEqual(3, len(select_windows([point], (self.text+"\n")*9)))


if __name__ == "__main__":
    unittest.main()
