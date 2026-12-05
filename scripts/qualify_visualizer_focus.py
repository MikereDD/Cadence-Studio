"""Fail-closed classification of a continuous visualizer foreground trace."""


import argparse
import json
import re
from pathlib import Path


def classify(trace):
    """A clean final sample never erases an intervening activation or user input.

    This classifies observer evidence; it does not establish that the observer ran
    correctly. The live collector must attest completed hooks and verified artifact
    identity. Legacy spot samples must not be supplied as a continuous trace.
    """
    def inconclusive(reason):
        return {"verdict": "INCONCLUSIVE", "reason": reason}

    try:
        observer, identity = trace["observer"], trace["identity"]
        if (observer["hookInstalled"] is not True or observer["complete"] is not True
                or observer["overflow"] is not False or observer["errors"] != []):
            return inconclusive("The continuous observer did not complete without errors.")
        def positive_int(value):
            return type(value) is int and value > 0

        def input_tick(value):
            return type(value) is int and 0 <= value < (1 << 32)

        if (identity["verified"] is not True or not positive_int(identity["pid"])
                or not positive_int(identity["birthFiletime"])):
            return inconclusive("Disposable process identity was not verified.")
        for field in ("sourceSha256", "exeSha256"):
            if not re.fullmatch(r"[0-9a-fA-F]{64}", identity[field]):
                return inconclusive("Missing source/executable provenance.")
        start, end, events = trace["start"], trace["end"], trace["events"]
        if not isinstance(events, list):
            return inconclusive("Malformed event stream.")
        windows = trace["visualizerWindows"]
        if (trace["actionIssued"] is not True or trace["showObserved"] is not True
                or not isinstance(windows, list) or not windows
                or not all(positive_int(hwnd) for hwnd in windows)):
            return inconclusive("No verified action and resulting visualizer show.")
        for state in (start, end):
            if (not positive_int(state["hwnd"]) or not positive_int(state["pid"])
                    or not input_tick(state["lastInputTick"])):
                return inconclusive("Foreground desktop or input identity was unavailable.")
        for event in events:
            if not isinstance(event, dict) or event.get("kind") not in ("foreground", "input", "show"):
                return inconclusive("Unrecognized event shape.")
            if event["kind"] in ("foreground", "show") and (
                    not positive_int(event.get("hwnd")) or not positive_int(event.get("pid"))):
                return inconclusive("Malformed window event identity.")
            if (event["kind"] == "input" or "lastInputTick" in event) and not input_tick(event.get("lastInputTick")):
                return inconclusive("Malformed input event identity.")
        if start["pid"] == identity["pid"]:
            return inconclusive("Cadence already had focus; this is not an external-focus test.")
        initial_input = start["lastInputTick"]
        if end["lastInputTick"] != initial_input or any(
                event.get("lastInputTick", initial_input) != initial_input for event in events):
            return inconclusive("Concurrent user input confounded the attempt.")
        expected = (start["hwnd"], start["pid"])
        foreground = [event for event in events if event["kind"] == "foreground"] + [end]
        if any((event["hwnd"], event["pid"]) != expected for event in foreground):
            return {"verdict": "FAIL", "reason": "The original external window did not retain foreground throughout."}
        return {"verdict": "PASS", "reason": "Original external focus retained throughout the completed observation."}
    except (KeyError, TypeError, ValueError, AttributeError):
        return inconclusive("Malformed or incomplete trace.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trace", type=Path, help="JSON from a continuous, guarded Windows foreground observer")
    args = parser.parse_args()
    try:
        result = classify(json.loads(args.trace.read_text(encoding="utf-8-sig")))
    except (OSError, ValueError) as error:
        result = {"verdict": "INCONCLUSIVE", "reason": f"Cannot read trace: {type(error).__name__}"}
    print(json.dumps(result))
    return {"PASS": 0, "FAIL": 1, "INCONCLUSIVE": 2}[result["verdict"]]


if __name__ == "__main__":
    raise SystemExit(main())
