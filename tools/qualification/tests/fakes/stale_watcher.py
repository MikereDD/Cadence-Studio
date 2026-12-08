"""Self-test watcher that writes a start event and a few heartbeats, then stops heart-beating (stale) but keeps
running and ignores the stop file until killed."""
import datetime
import json
import os
import sys
import time

sys.path.insert(0, os.environ["Q1_SELFTEST_REPO"])
from tools.qualification import winproc  # noqa: E402

out = sys.argv[sys.argv.index("--out") + 1]


def emit(**fields):
    fields["time"] = datetime.datetime.now().astimezone().isoformat()
    with open(out, "a", encoding="utf-8") as f:
        f.write(json.dumps(fields) + "\n")


emit(event="watch-start", watcher=winproc.identify(os.getpid()).as_dict(), readOnly=True)
for seq in range(1, 4):
    time.sleep(0.2)
    emit(event="heartbeat", seq=seq, errors=0)
time.sleep(600)
