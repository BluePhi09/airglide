#!/usr/bin/env python3
"""Judges what the app did with each request of a benchmark run, and prints the tables.

  judge.py <requests.json> <run folder> [--label TEXT]
      reads observed.jsonl in the run folder, writes results.jsonl next to it and prints the run's table
      between the lines BENCH-BEGIN and BENCH-END.
  judge.py summary <results.jsonl> [<results.jsonl> ...]
      prints accuracy and stage times for one or more judged runs, one column group per run.

Outcome words: RIGHT, WRONG, REFUSED, NEEDS MODEL, NOT DONE, SKIPPED (see the request list format).
"""
import json
import os
import re
import statistics
import sys

NEEDS_MODEL = "Choose a model in Settings to continue."
REFUSAL = re.compile(r"\b(can.?t|cannot|couldn.?t|unable|not able|unavailable|try |enable |allow |select |bring "
                     r"|choose |create a |use |say which|keep |requires )", re.I)
BLAMES = re.compile(r"(app named|no app|isn.?t installed|not installed|couldn.?t find an app|unknown app)", re.I)
OUTCOMES = ["RIGHT", "WRONG", "REFUSED", "NEEDS MODEL", "NOT DONE", "SKIPPED"]


def load_list(path):
    with open(path) as handle:
        return {entry["id"]: entry for entry in json.load(handle)["requests"]}


def read_lines(path):
    with open(path) as handle:
        rows = [json.loads(line) for line in handle if line.strip()]
    for row in rows:
        row["pass"] = int(row.get("pass", 1))
        row["variant"] = int(row.get("variant", 0))
    return rows


def same(a, b):
    return (a or "").strip().lower() == (b or "").strip().lower()


def typed_by_keys(inputs, app):
    """Single keys pressed one after another in one app, such as Calculator's digits, read as typed text."""
    return "".join(i["value"] for i in inputs if i["kind"] == "key" and len(i["value"]) == 1
                   and (app is None or same(i["app"], app)))


KEY_NAMES = {"leftbracket": "[", "rightbracket": "]", "equal": "=", "minus": "-", "period": ".", "comma": ",",
             "slash": "/", "semicolon": ";", "quote": "'", "grave": "`", "backslash": "\\", "esc": "escape",
             "enter": "return", "plus": "="}
MODIFIERS = {"cmd": "cmd", "command": "cmd", "shift": "shift", "opt": "opt", "option": "opt", "alt": "opt",
             "ctrl": "ctrl", "control": "ctrl"}
# A page-down or page-up key moves the page the way scrolling does.
SCROLL_KEYS = {"pagedown": "down", "pageup": "up"}


def shortcut_key(text):
    """The same shortcut written any way: modifiers in any order, a key by its name or its character."""
    parts = [p for p in (text or "").lower().replace(" ", "").split("+") if p]
    if not parts:
        return (frozenset(), "")
    return (frozenset(MODIFIERS.get(p, p) for p in parts[:-1]), KEY_NAMES.get(parts[-1], parts[-1]))


def input_matches(want, inputs):
    for got in inputs:
        kind, value_got = got["kind"], got["value"]
        if want.get("kind") == "scroll" and kind == "key" and value_got in SCROLL_KEYS:
            kind, value_got = "scroll", SCROLL_KEYS[value_got]
        if want.get("kind") and want["kind"] != kind:
            continue
        if want.get("app") and not same(want["app"], got["app"]):
            continue
        value = want.get("value")
        if value is None:
            return True
        if kind == "type" and value.lower() in value_got.lower():
            return True
        if kind in ("shortcut", "key") and shortcut_key(value) == shortcut_key(value_got):
            return True
        if same(value, value_got):
            return True
    if want.get("kind") == "type" and want.get("value"):
        return want["value"].lower() in typed_by_keys(inputs, want.get("app")).lower()
    return False


def checks(expect, obs):
    """Each expected result with whether it held."""
    reply = obs.get("reply") or ""
    status = " ".join(obs.get("statuses") or [])
    result = []
    if "front_app" in expect:
        result.append(("front_app", same(expect["front_app"], obs.get("front_app"))))
    if "input" in expect:
        wants = expect["input"] if isinstance(expect["input"], list) else [expect["input"]]
        result.append(("input", any(input_matches(want, obs.get("inputs") or []) for want in wants)))
    if "review" in expect:
        result.append(("review", bool(obs.get("review")) == bool(expect["review"])))
    if "output_file" in expect:
        pattern = re.compile(expect["output_file"])
        result.append(("output_file", any(pattern.search(os.path.basename(f)) for f in obs.get("files") or [])))
    if "reply_contains" in expect:
        result.append(("reply_contains", all(p.lower() in reply.lower() for p in expect["reply_contains"])))
    if expect.get("reply") == "any":
        result.append(("reply", bool(reply.strip()) and not obs.get("error")))
    if "ask" in expect:
        asked = reply.strip().endswith("?") and not obs.get("inputs")
        result.append(("ask", asked == bool(expect["ask"])))
    if "status_contains" in expect:
        result.append(("status_contains", all(p.lower() in status.lower() for p in expect["status_contains"])))
    if "calls" in expect:
        result.append(("calls", obs.get("calls", 0) == expect["calls"]))
    return result


def judge(entry, obs):
    if obs.get("skipped"):
        return "SKIPPED", obs["skipped"]
    if obs.get("hung"):
        return "NOT DONE", "the app stopped answering during " + obs["hung"]
    if obs.get("setup_failed"):
        return "NOT DONE", "set-up failed: " + obs["setup_failed"]
    if obs.get("submitted_text") is None:
        return "NOT DONE", "never submitted: " + "; ".join(obs.get("setup") or []) + " " + (obs.get("status") or "")
    expect = entry.get("expect") or {}
    results = checks(expect, obs)
    failed = [name for name, ok in results if not ok]
    said = obs.get("reply") or obs.get("error") or obs.get("status") or ""
    shown = "; ".join(x for x in [obs.get("route"), said[:160]] if x)
    if not failed:
        return "RIGHT", shown
    inputs = obs.get("inputs") or []
    moved = obs.get("front_app") and not same(obs.get("front_app"), obs.get("front_before"))
    effects = bool(inputs or obs.get("files") or moved)
    detail = "failed " + ",".join(failed) + ("; " + shown if shown else "")
    if inputs:
        detail += "; posted " + ", ".join(f'{i["kind"]} {i["value"]} to {i["app"]}' for i in inputs[:6])
    if obs.get("files"):
        detail += "; wrote " + ", ".join(os.path.basename(f) for f in obs["files"][:4])
    # Something other than the request was done.
    if "front_app" in failed and moved:
        return "WRONG", detail
    if "input" in failed and inputs:
        return "WRONG", detail
    if "output_file" in failed and obs.get("files"):
        return "WRONG", detail
    if "reply_contains" in failed and obs.get("reply") and not REFUSAL.search(obs["reply"]) and not effects:
        return "WRONG", detail
    error = obs.get("error") or ""
    if error and BLAMES.search(error):
        return "WRONG", detail
    if obs.get("route") == "needs_model" or NEEDS_MODEL in (obs.get("statuses") or []):
        return "NEEDS MODEL", detail
    if obs.get("timed_out"):
        return "NOT DONE", "timed out; " + detail
    if error or REFUSAL.search(obs.get("reply") or "") or REFUSAL.search(obs.get("status") or ""):
        return "REFUSED", detail
    return "NOT DONE", detail


def stage(obs, name):
    ms = obs.get("ms") or {}
    submitted, route, action = ms.get("submitted"), ms.get("route"), ms.get("action")
    if name == "route":
        return route - submitted if route is not None and submitted is not None else None
    if name == "action":
        start = route if route is not None else submitted
        return action - start if action is not None and start is not None else None
    if name == "total":
        return ms.get("total")
    if name == "endpoint":
        return submitted if obs.get("mode") == "speech" else None
    if name == "speech_to_action":
        return action if obs.get("mode") == "speech" else None
    if name == "model":
        return ms.get("model_wait")
    if name == "review":
        answered, shown = ms.get("answered"), ms.get("review")
        return answered - shown if answered is not None and shown is not None else None
    return None


def fmt(value):
    return "-" if value is None else f"{value:.0f}"


def judge_run(list_path, folder, label):
    entries = load_list(list_path)
    observed = read_lines(os.path.join(folder, "observed.jsonl"))
    results = []
    for obs in observed:
        entry = entries.get(obs["id"], {})
        outcome, detail = judge(entry, obs)
        record = dict(obs)
        record["outcome"] = outcome
        record["detail"] = detail
        record["family"] = entry.get("category") or obs.get("category") or "other"
        record["label"] = label
        results.append(record)
    with open(os.path.join(folder, "results.jsonl"), "w") as handle:
        for record in results:
            handle.write(json.dumps(record, sort_keys=True) + "\n")
    print("BENCH-BEGIN")
    print(f"# {label}")
    print(f"{'id':<26} {'v':>2} {'p':>2} {'outcome':<11} {'route':<18} {'route':>6} {'action':>7} {'total':>7}  detail")
    for r in results:
        print(f"{r['id'][:26]:<26} {r['variant']:>2} {r['pass']:>2} {r['outcome']:<11} {(r.get('route') or '-')[:18]:<18} "
              f"{fmt(stage(r, 'route')):>6} {fmt(stage(r, 'action')):>7} {fmt(stage(r, 'total')):>7}  "
              f"{r['detail'][:150]}")
    print()
    for line in summary_lines([(label, results)]):
        print(line)
    print("BENCH-END")


def share(rows):
    judged = [r for r in rows if r["outcome"] != "SKIPPED"]
    right = sum(r["outcome"] == "RIGHT" for r in judged)
    return f"{right}/{len(judged)} ({100 * right / len(judged):.0f}%)" if judged else "-"


def summary_lines(runs):
    lines = []
    for label, rows in runs:
        first = [r for r in rows if r["pass"] == 1]
        lines.append(f"## {label}")
        lines.append(f"RIGHT at the first try, the line itself, pass 1: {share([r for r in first if r['variant'] == 0])}")
        lines.append(f"RIGHT at the first try, every hearing variant, pass 1: {share(first)}")
        lines.append(f"RIGHT over all passes, the line itself: {share([r for r in rows if r['variant'] == 0])}")
        for outcome in OUTCOMES[1:]:
            ids = sorted({r["id"] for r in first if r["outcome"] == outcome and r["variant"] == 0})
            variants = sorted({f"{r['id']}[{r['variant']}]" for r in first if r["outcome"] == outcome and r["variant"] > 0})
            if ids or variants:
                lines.append(f"{outcome}: {', '.join(ids) or '-'}" + (f" | variants: {', '.join(variants)}" if variants else ""))
        ids = sorted({r["id"] for r in rows if r["variant"] == 0})
        unstable = [i for i in ids if len({r["outcome"] for r in rows if r["id"] == i and r["variant"] == 0}) > 1]
        if unstable:
            lines.append("Outcome changed between passes: " + ", ".join(unstable))
        lines.append("")
        names = [("route", "submitted to route"), ("action", "route to first action"), ("total", "submitted to finished"),
                 ("model", "model wait"), ("review", "review shown to approved")]
        if any(r.get("mode") == "speech" for r in rows):
            names = [("endpoint", "end of speech to submitted"), ("speech_to_action", "end of speech to first action")] + names
        header = f"{'family':<14} {'n':>4} " + " ".join(f"{title[:22]:>22}" for _, title in names)
        lines.append("Stage times in ms, median / worst over every run of the family:")
        lines.append(header)
        families = sorted({r["family"] for r in rows})
        for family in families + ["all"]:
            group = [r for r in rows if r["outcome"] != "SKIPPED" and (family == "all" or r["family"] == family)]
            cells = []
            for name, _ in names:
                values = [v for v in (stage(r, name) for r in group) if v is not None]
                cells.append(f"{statistics.median(values):.0f} / {max(values):.0f}" if values else "-")
            lines.append(f"{family:<14} {len(group):>4} " + " ".join(f"{c:>22}" for c in cells))
        lines.append("")
    return lines


def main(argv):
    if len(argv) >= 2 and argv[1] == "summary":
        runs = []
        for path in argv[2:]:
            rows = read_lines(path)
            label = rows[0].get("label") if rows else path
            runs.append((label or path, rows))
        for line in summary_lines(runs):
            print(line)
        return 0
    if len(argv) < 3:
        print(__doc__)
        return 2
    label = argv[argv.index("--label") + 1] if "--label" in argv else os.path.basename(argv[2].rstrip("/"))
    judge_run(argv[1], argv[2], label)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
