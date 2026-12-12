import unittest
from unittest.mock import patch

import release_status as status


class ReleaseStatusTests(unittest.TestCase):
    def setUp(self):
        self.head = "a" * 40
        self.old = "b" * 40
        self.run = dict(event="push", head_branch="main", head_sha=self.head,
                        status="completed", conclusion="success", id=1)
        self.runs = {"workflow_runs": [self.run]}
        self.ref = {"object": {"sha": self.head}}

    def compare(self, running, *, registry=False, remote=None, after=None):
        with patch.object(status, "github", side_effect=[self.ref, self.runs, after or self.ref]), \
             patch.object(status, "live_revision", side_effect=running), \
             patch.object(status, "registry_revision", side_effect=remote) as inspect:
            result = status.inspect_release(registry)
            if not registry or result["status"] == "no_matching_success":
                inspect.assert_not_called()
            return result["status"]

    def test_current_and_different_revisions(self):
        for a, b, expected in [(self.head, self.head, "current"),
                               (self.old, self.old, "different_revision"),
                               (self.head, self.old, "mixed_revisions")]:
            with self.subTest(expected=expected):
                self.assertEqual(self.compare([a, b]), expected)

    def test_missing_run(self):
        self.runs["workflow_runs"] = []
        self.assertEqual(self.compare([self.head] * 2), "no_matching_success")

    def test_untrusted_or_incomplete_run(self):
        for field, value in [("event", "workflow_dispatch"), ("head_branch", "other"),
                             ("head_sha", self.old), ("status", "in_progress"),
                             ("conclusion", "failure"), ("conclusion", None)]:
            with self.subTest(field=field, value=value):
                self.runs["workflow_runs"] = [{**self.run, field: value}]
                self.assertEqual(self.compare([self.head] * 2, registry=True), "no_matching_success")

    def test_registry_checks_both_services(self):
        self.assertEqual(self.compare([self.head] * 2, registry=True, remote=[self.head, self.old]),
                         "registry_mismatch")
        self.assertEqual(self.compare([self.head] * 2, registry=True, remote=[self.head] * 2),
                         "current")

    def test_main_advanced_during_check(self):
        self.assertEqual(self.compare([self.head] * 2, after={"object": {"sha": self.old}}),
                         "main_changed")

    def test_stopped_or_unlabelled_containers(self):
        for result in ["running ", "running <no value>", "exited " + self.head, "running main"]:
            with self.subTest(result=result), patch.object(status, "command", return_value=result):
                with self.assertRaises(ValueError):
                    status.live_revision("api")

    def test_invalid_head(self):
        with patch.object(status, "github", return_value={"object": {"sha": "latest"}}):
            with self.assertRaises(ValueError):
                status.inspect_release()
