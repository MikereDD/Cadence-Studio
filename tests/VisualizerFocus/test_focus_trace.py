"""Behavioral tests for the fail-closed visualizer focus trace classifier."""
import importlib.util
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("focus_qualification", ROOT / "scripts" / "qualify_visualizer_focus.py")
assert SPEC is not None and SPEC.loader is not None
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def clean_trace():
    return {
        "observer": {"hookInstalled": True, "complete": True, "errors": [], "overflow": False},
        "identity": {"verified": True, "pid": 200, "birthFiletime": 123456, "sourceSha256": "a" * 64, "exeSha256": "b" * 64},
        "start": {"hwnd": 100, "pid": 10, "lastInputTick": 9000},
        "end": {"hwnd": 100, "pid": 10, "lastInputTick": 9000},
        "actionIssued": True,
        "visualizerWindows": [300],
        "showObserved": True,
        "events": [],
    }


class FocusTraceTests(unittest.TestCase):
    def test_complete_external_focus_preservation_passes(self):
        self.assertEqual(MODULE.classify(clean_trace())["verdict"], "PASS")

    def test_transient_activation_fails_even_if_final_focus_returns(self):
        trace = clean_trace()
        trace["events"] = [{"kind": "foreground", "hwnd": 300, "pid": 200}, {"kind": "foreground", "hwnd": 100, "pid": 10}]
        self.assertEqual(MODULE.classify(trace)["verdict"], "FAIL")

    def test_main_window_activation_also_fails(self):
        trace = clean_trace()
        trace["events"] = [{"kind": "foreground", "hwnd": 400, "pid": 200}]
        self.assertEqual(MODULE.classify(trace)["verdict"], "FAIL")

    def test_other_application_activation_is_not_a_pass(self):
        trace = clean_trace()
        trace["end"] = {"hwnd": 500, "pid": 50, "lastInputTick": 9000}
        self.assertNotEqual(MODULE.classify(trace)["verdict"], "PASS")

    def test_user_input_makes_result_inconclusive(self):
        trace = clean_trace()
        trace["end"]["lastInputTick"] = 10000
        self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_input_anywhere_in_trace_is_detected_even_if_end_was_forged(self):
        trace = clean_trace()
        trace["events"] = [{"kind": "foreground", "hwnd": 300, "pid": 200, "lastInputTick": 10000}]
        self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_cadence_already_foreground_does_not_qualify_external_focus(self):
        trace = clean_trace(); trace["start"]["pid"] = 200
        self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_unavailable_desktop_is_inconclusive(self):
        trace = clean_trace(); trace["start"]["hwnd"] = 0
        self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_missing_or_failed_observer_cannot_pass(self):
        for field, value in [("hookInstalled", False), ("complete", False), ("overflow", True), ("errors", ["hook failed"])]:
            with self.subTest(field=field):
                trace = clean_trace(); trace["observer"][field] = value
                self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_unverified_identity_cannot_pass(self):
        trace = clean_trace(); trace["identity"]["verified"] = False
        self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_no_show_or_no_action_cannot_pass(self):
        for field in ["actionIssued", "showObserved"]:
            trace = clean_trace(); trace[field] = False
            self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_missing_artifact_hash_cannot_pass(self):
        trace = clean_trace(); del trace["identity"]["exeSha256"]
        self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_retained_adverse_amazon_observation_is_not_reclassified_as_pass(self):
        trace = clean_trace(); trace["end"]["hwnd"] = 300; trace["end"]["pid"] = 200
        self.assertEqual(MODULE.classify(trace)["verdict"], "FAIL")

    def test_three_clean_spot_samples_are_not_a_continuous_observation(self):
        trace = clean_trace(); trace["observer"]["hookInstalled"] = False
        self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_identifier_types_are_not_coerced(self):
        for field, value in [("hwnd", "100"), ("hwnd", True), ("pid", "10"), ("pid", True), ("lastInputTick", "9000")]:
            with self.subTest(field=field, value=value):
                trace = clean_trace(); trace["start"][field] = value
                self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_visualizer_window_entries_are_positive_integer_handles(self):
        for value in ["300", True, -1, 0, {"hwnd": 300}]:
            with self.subTest(value=value):
                trace = clean_trace(); trace["visualizerWindows"] = [value]
                self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_unknown_or_malformed_events_cannot_pass(self):
        for event in [{"kind": "unknown"}, {"kind": "foreground"}, {"kind": "foreground", "hwnd": "100", "pid": 10}, {"kind": "input", "lastInputTick": "9000"}]:
            with self.subTest(event=event):
                trace = clean_trace(); trace["events"] = [event]
                self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_process_birth_identity_is_required(self):
        for value in [None, 0, True, "123456"]:
            trace = clean_trace(); trace["identity"]["birthFiletime"] = value
            self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")

    def test_malformed_trace_fails_closed(self):
        for trace in [None, {}, {"observer": {}}, {"observer": "yes"}]:
            self.assertEqual(MODULE.classify(trace)["verdict"], "INCONCLUSIVE")


if __name__ == "__main__":
    unittest.main()
