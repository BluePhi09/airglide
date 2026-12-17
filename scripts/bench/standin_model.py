#!/usr/bin/env python3
"""The model stand-in of model_stub.py, answering each benchmark request with its prepared ideal reply.

  standin_model.py --current <run>/current.json --replies ideal-replies.json [model_stub.py options]

The benchmark runner writes current.json before each request ({"id", "said", "pass", "variant"}), so calls are
named after the request that made them, also when the app sends only part of the words, as it does for the rest
of "open Safari and open a new tab". Recording, image handling, key checks and reply formats are model_stub.py's.

Replies file: {"replies": {"<id>": {"chat": [reply, ...], "tools": [reply, ...]}}}, one reply per call in order;
after the last one a chat request gets {"action": "done"}. A reply may name a listed control by its label,
{"action": "click", "control_label": "Save"}: a click gets the control's number in the list sent with that call,
any other action the control's center as x and y.
"""
import argparse
import json
import re
import signal
import sys
import threading
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import model_stub as base  # noqa: E402

CONTROL = re.compile(r'^(\d+) (\S+) "((?:[^"\\]|\\.)*)" \(([-\d.]+),([-\d.]+)\)')


def listed_controls(prompt):
    found = []
    for line in prompt.splitlines():
        match = CONTROL.match(line.strip())
        if match:
            label = re.sub(r"\\(.)", r"\1", match.group(3))
            found.append((int(match.group(1)), label, float(match.group(4)), float(match.group(5))))
    return found


def prompt_of(body):
    return "\n".join(text for text in base.strings_in(body) if not base.image_in(text))


def resolve(reply, prompt):
    label = reply.pop("control_label", None)
    if label is None:
        return reply
    controls = listed_controls(prompt)
    exact = [c for c in controls if c[1].strip().lower() == label.lower()]
    loose = [c for c in controls if label.lower() in c[1].lower()]
    chosen = (exact or loose or [None])[0]
    if chosen is None:
        return {"action": "done", "message": "The control %s is not in the list." % label}
    if reply.get("action") == "click":
        reply["control"] = chosen[0]
    else:
        reply["x"], reply["y"] = chosen[2], chosen[3]
    return reply


class IdealStub(base.Stub):
    def __init__(self, current, ideal, **kwargs):
        super().__init__(**kwargs)
        self.current = Path(current)
        self.ideal = ideal
        self.seen = threading.local()

    def item(self):
        try:
            return json.loads(self.current.read_text())
        except (OSError, ValueError):
            return {}

    def choose(self, text, rid, provider):
        call = self.calls.get(rid, 1)
        prepared = self.ideal.get(rid, {}).get(provider, [])
        if call <= len(prepared):
            reply = resolve(dict(prepared[call - 1]), getattr(self.seen, "prompt", ""))
            return {"content": json.dumps(reply)}, "ideal %d" % call
        if prepared and provider == "chat":
            return {"content": json.dumps({"action": "done", "message": "Done."})}, "ideal done"
        return super().choose(text, rid, provider)


class Handler(base.Handler):
    def read_body(self):
        raw = super().read_body()
        try:
            self.server.stub.seen.prompt = prompt_of(json.loads(raw.decode("utf-8")))
        except (UnicodeDecodeError, ValueError):
            self.server.stub.seen.prompt = ""
        return raw


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--current", required=True)
    parser.add_argument("--replies", required=True)
    parser.add_argument("--port", type=int, default=8765)
    parser.add_argument("--record")
    parser.add_argument("--captured-commit")
    parser.add_argument("--captured-os")
    parser.add_argument("--captured-display")
    args = parser.parse_args()

    def log(line):
        print(line, file=sys.stderr, flush=True)

    with open(args.replies) as handle:
        ideal = json.load(handle).get("replies", {})
    stub = IdealStub(args.current, ideal, record=args.record, requests=None, replies={},
                     captured={"app_commit": args.captured_commit, "os": args.captured_os,
                               "display": args.captured_display}, log=log)
    # Calls are named after the request the runner is running.
    base.request_id = lambda text, table: stub.item().get("id") or base.slug(text)
    server = base.Server(("127.0.0.1", args.port), Handler)
    server.stub = stub
    stop = threading.Event()
    signal.signal(signal.SIGTERM, lambda signum, frame: stop.set())
    signal.signal(signal.SIGINT, lambda signum, frame: stop.set())
    threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.2}, daemon=True).start()
    log("stand-in: listening on 127.0.0.1:%d with ideal replies%s"
        % (args.port, ", recording to %s" % args.record if args.record else ""))
    while not stop.wait(0.5):
        pass
    server.shutdown()
    server.server_close()
    log("stand-in: stopped after %d calls" % stub.total)
    return 0


if __name__ == "__main__":
    sys.exit(main())
