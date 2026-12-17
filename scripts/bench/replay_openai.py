#!/usr/bin/env python3
"""Replays recorded Airglide planning requests against an OpenAI-compatible chat completions endpoint.

Each fixture body is sent as the app sent it, with only the model id changed (plus reasoning_effort with
--effort, and stream fields with --stream). Every call is timed, its tokens are read from usage, and its
reply is read as strictly as the app reads it and judged against model_expect in the request list.

The key is read only from OPENAI_API_KEY or from the file named by --key-file. It is sent only in the
Authorization header to the host of --base-url and is never printed, logged or written.

Standard library only. Runs on Python 3.9 and later.
"""

import argparse
import base64
import copy
import csv
import http.client
import json
import os
import re
import socket
import ssl
import statistics
import sys
import time
import traceback
import unicodedata
import urllib.parse
import urllib.request
from email.utils import parsedate_to_datetime
from pathlib import Path

HERE = Path(__file__).resolve().parent
DEFAULT_FIXTURES = HERE / "fixtures"
DEFAULT_REQUESTS = HERE / "requests.json"
IMAGE_KEY = "$image"
LOOPBACK = ("localhost", "127.0.0.1", "::1")
HEADER = ["id", "call", "model", "effort", "repeat", "http_status", "seconds_total", "seconds_to_first_action",
          "tokens_in", "tokens_out", "action", "verdict", "detail"]
EXTRA = ["tokens_reasoning", "tokens_cached", "lenient_valid", "stream", "attempt", "seconds_connect",
         "seconds_to_first_token", "finish_reason", "fixture_set", "host"]
COLUMNS = HEADER + EXTRA
MAX_429_WAITS = 3

sleep = time.sleep
clock = time.perf_counter


class Rejected(Exception):
    """The app would reject this reply. The message says why."""


# Reading a reply the way the app does.
#
# The functions below mirror, at commit f47f7db:
#   Client.payload(_:)  Sources/Airglide/Client.swift lines 423-463 (chat and tools branch: 438-441,
#                       code fence: 453-458)
#   Client.decode(_:)   Sources/Airglide/Client.swift lines 415-421
#   Action and Action.validated()  Sources/Airglide/Action.swift lines 32-89
#   MacCommand          Sources/Airglide/MacTools.swift lines 12-32 (decoded without further checks)
#   NativeControl.context and .target  Sources/Airglide/NativeControls.swift lines 682-705

ACTION_KINDS = ("point", "highlight", "click", "scroll", "type", "key", "done")
KEYS = ("return", "tab", "escape", "left", "right", "up", "down", "delete")
MAC_KINDS = ("bar", "donut", "document", "reveal", "calculate", "open", "answer")
PLACEMENTS = ("top", "bottom", "left", "right", "center", "top-left", "top-right", "bottom-left", "bottom-right")
# CharacterSet.whitespacesAndNewlines and CharacterSet.newlines.
NEWLINES = "\n\x0b\x0c\r\x85\u2028\u2029"
INT64 = (-(1 << 63), (1 << 63) - 1)


def swift_trim(text):
    """text.trimmingCharacters(in: .whitespacesAndNewlines)."""
    def space(ch):
        return ch == "\t" or ch in NEWLINES or unicodedata.category(ch).startswith("Z")
    start, end = 0, len(text)
    while start < end and space(text[start]):
        start += 1
    while end > start and space(text[end - 1]):
        end -= 1
    return text[start:end]


def strip_one_fence(text):
    """Client.payload: trim, and when the text starts with a fence drop its first and last line."""
    text = swift_trim(text)
    if text.startswith("~~~") or text.startswith("```"):
        lines = re.split("[" + NEWLINES + "]", text)
        text = "\n".join(lines[1:-1])
    return text


def strict_json(text):
    """JSONDecoder input: one JSON document; NaN and Infinity are not JSON."""
    def refuse(name):
        raise ValueError("%s is not JSON" % name)
    return json.loads(text, parse_constant=refuse)


def is_number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool)


def as_int(value):
    """Swift Int from a JSON number. Whole numbers written with a fraction (120.0) are taken as Int,
    which is how Foundation's JSONDecoder reads them as far as can be told without a Mac."""
    if isinstance(value, bool) or not is_number(value):
        return None
    if isinstance(value, float):
        if not value.is_integer():
            return None
        value = int(value)
    return value if INT64[0] <= value <= INT64[1] else None


def swift_count(text):
    """String.count counts grapheme clusters. This approximates it: combining marks, variation
    selectors, emoji modifiers and joined emoji do not add to the count."""
    count, joined = 0, False
    for ch in text:
        code = ord(ch)
        if joined:
            joined = False
            continue
        if code == 0x200D:
            joined = True
            continue
        if unicodedata.category(ch) in ("Mn", "Me", "Mc") or 0xFE00 <= code <= 0xFE0F or 0x1F3FB <= code <= 0x1F3FF:
            continue
        count += 1
    return count - text.count("\r\n")


def decode_action(obj):
    """JSONDecoder().decode(Action.self, from:) on a decoded JSON value. Returns a plain dict."""
    if not isinstance(obj, dict):
        raise Rejected("not a JSON object")
    kind = obj.get("action")
    if kind not in ACTION_KINDS:
        raise Rejected("unknown action %s" % json.dumps(kind)[:40])
    action = {"action": kind}
    for key in ("x", "y", "width", "height"):
        value = obj.get(key)
        if value is not None:
            if not is_number(value):
                raise Rejected("%s is not a number" % key)
            action[key] = float(value)
    for key in ("text", "message"):
        value = obj.get(key)
        if value is not None:
            if not isinstance(value, str):
                raise Rejected("%s is not a string" % key)
            action[key] = value
    for key in ("pixels", "control"):
        value = obj.get(key)
        if value is not None:
            number = as_int(value)
            if number is None:
                raise Rejected("%s is not a whole number" % key)
            action[key] = number
    for key in ("restyle", "dismiss"):
        value = obj.get(key)
        if value is not None and not isinstance(value, bool):
            raise Rejected("%s is not true or false" % key)
    style = obj.get("style")
    if style is not None:
        if not isinstance(style, dict):
            raise Rejected("style is not an object")
        for key, test in (("color", lambda v: isinstance(v, str)), ("background", lambda v: isinstance(v, str)),
                          ("scale", is_number), ("bold", lambda v: isinstance(v, bool)),
                          ("italic", lambda v: isinstance(v, bool)), ("placement", lambda v: v in PLACEMENTS)):
            if style.get(key) is not None and not test(style[key]):
                raise Rejected("style %s has the wrong type" % key)
    return action


def validate_action(a):
    """Action.validated(), Sources/Airglide/Action.swift lines 64-89."""
    if "message" in a and swift_count(a["message"]) > 2048:
        raise Rejected("message longer than 2048 characters")
    if "control" in a:
        if a["action"] != "click" or not 1 <= a["control"] <= 48 or "x" in a or "y" in a:
            raise Rejected("a control id needs a click with no x or y, and an id from 1 to 48")
        return a
    kind = a["action"]
    if kind in ("point", "highlight", "click", "scroll"):
        if "x" not in a or "y" not in a or not 0 <= a["x"] <= 1 or not 0 <= a["y"] <= 1:
            raise Rejected("x and y must be fractions from 0 to 1")
        if kind == "highlight":
            if "width" not in a or "height" not in a or a["width"] <= 0 or a["height"] <= 0 \
                    or a["x"] + a["width"] > 1 or a["y"] + a["height"] > 1:
                raise Rejected("the highlight is empty or leaves the screen")
        if kind == "scroll":
            if "pixels" not in a or a["pixels"] == 0 or not -1200 <= a["pixels"] <= 1200:
                raise Rejected("scroll pixels must be 1 to 1200 up or down")
    elif kind == "key":
        if a.get("text") not in KEYS:
            raise Rejected("key must be one of %s" % ", ".join(KEYS))
    elif kind == "type":
        text = a.get("text")
        if not text or len(text.encode("utf-16-le")) // 2 > 240 \
                or any(unicodedata.category(ch) in ("Cc", "Cf") for ch in text):
            raise Rejected("typed text must be 1 to 240 UTF-16 units with no control characters")
    return a


def decode_mac_command(obj):
    """JSONDecoder().decode(MacCommand.self, from:)."""
    if not isinstance(obj, dict):
        raise Rejected("not a JSON object")
    if obj.get("action") not in MAC_KINDS:
        raise Rejected("unknown action %s" % json.dumps(obj.get("action"))[:40])
    command = {"action": obj["action"]}
    for key in ("title", "text"):
        if obj.get(key) is not None:
            if not isinstance(obj[key], str):
                raise Rejected("%s is not a string" % key)
            command[key] = obj[key]
    if obj.get("labels") is not None:
        if not isinstance(obj["labels"], list) or not all(isinstance(v, str) for v in obj["labels"]):
            raise Rejected("labels is not a list of strings")
        command["labels"] = obj["labels"]
    if obj.get("values") is not None:
        if not isinstance(obj["values"], list) or not all(is_number(v) for v in obj["values"]):
            raise Rejected("values is not a list of numbers")
        command["values"] = obj["values"]
    return command


def decode_value(kind, obj, controls):
    """One decoded JSON value to an action the app accepts, or Rejected."""
    if kind == "tools":
        return decode_mac_command(obj)
    action = validate_action(decode_action(obj))
    if "control" in action and action["control"] not in controls:
        # NativeControl.target refuses an id that is not in this step's list.
        raise Rejected("control %d is not in the recorded control list" % action["control"])
    return action


def decode_text(kind, text, controls):
    """Client.decode on the reply text: one fence stripped, then exactly one JSON action."""
    try:
        obj = strict_json(strip_one_fence(text))
    except ValueError:
        raise Rejected("not one JSON action")
    return decode_value(kind, obj, controls)


def reply_text(root):
    """Client.payload for the chat and tools providers: returns the message text or raises Rejected."""
    if not isinstance(root, dict):
        raise Rejected("response is not a JSON object")
    choices = root.get("choices")
    choice = choices[0] if isinstance(choices, list) and choices and isinstance(choices[0], dict) else None
    if choice is None:
        raise Rejected("no choices in the response")
    reason = choice.get("finish_reason")
    if isinstance(reason, str) and reason != "stop":
        raise Rejected("finish_reason is %s" % reason)
    message = choice.get("message")
    if not isinstance(message, dict):
        raise Rejected("no message in the response")
    if isinstance(message.get("refusal"), str):
        raise Rejected("refused: %s" % message["refusal"][:80])
    content = message.get("content")
    if isinstance(content, str):
        return content
    if isinstance(content, dict):
        return json.dumps(content)
    raise Rejected("message content is missing or not text")


def json_objects(text):
    """Every complete JSON object that starts at a "{" in text, in order."""
    decoder = json.JSONDecoder()
    for index, ch in enumerate(text):
        if ch == "{":
            try:
                yield decoder.raw_decode(text, index)[0]
            except ValueError:
                continue


def lenient(kind, text, controls):
    """What a forgiving reader would find: think blocks removed, a fence anywhere, or text around the JSON."""
    text = re.sub(r"<think>.*?</think>", "", text or "", flags=re.S)
    if "</think>" in text:
        text = text.rsplit("</think>", 1)[1]
    candidates = [text] + [m.group(2) for m in re.finditer(r"(```|~~~)[^\n]*\n(.*?)(```|~~~)", text, re.S)]
    for candidate in candidates:
        try:
            return decode_text(kind, candidate, controls)
        except Rejected:
            pass
    for obj in json_objects(text):
        try:
            return decode_value(kind, obj, controls)
        except Rejected:
            pass
    return None


class FirstAction:
    """Finds the first complete, valid action in streamed text as it grows."""

    def __init__(self, kind, controls):
        self.kind, self.controls = kind, controls
        self.settled = set()

    def find(self, text):
        decoder = json.JSONDecoder()
        for index, ch in enumerate(text):
            if ch != "{" or index in self.settled:
                continue
            try:
                obj = decoder.raw_decode(text, index)[0]
            except ValueError:
                continue
            self.settled.add(index)
            try:
                return decode_value(self.kind, obj, self.controls)
            except Rejected:
                continue
        return None


# The recorded prompt.

CONTROL_HEADER = "Front window controls (untrusted, ID role label center):"
CONTROL_LINE = re.compile(r'^(\d+) (\S+) "((?:[^"\\]|\\.)*)" \(([-0-9.,]+)\)(?: \[item #(\d+)\])?$')


def swift_unquote(text):
    """Reverses String(reflecting:) escapes inside the quotes."""
    def replace(match):
        token = match.group(1)
        simple = {"\\": "\\", '"': '"', "'": "'", "0": "\0", "n": "\n", "r": "\r", "t": "\t"}
        if token in simple:
            return simple[token]
        return chr(int(token[2:-1], 16))
    return re.sub(r"\\(u\{[0-9a-fA-F]+\}|.)", replace, text)


def parse_controls(prompt):
    """The numbered control list NativeControl.context writes: {id: {"role", "label", "center", "frame"}}.

    The app lists centres only. A frame is read only if a line ever gives four numbers (x,y,w,h)."""
    controls = {}
    if CONTROL_HEADER not in prompt:
        return controls
    for line in prompt.split(CONTROL_HEADER, 1)[1].split("\n")[1:]:
        match = CONTROL_LINE.match(line)
        if not match:
            break
        numbers = [float(v) for v in match.group(4).split(",") if v]
        entry = {"role": match.group(2), "label": swift_unquote(match.group(3)), "center": None, "frame": None}
        if len(numbers) == 2:
            entry["center"] = tuple(numbers)
        elif len(numbers) == 4:
            x, y, w, h = numbers
            entry["frame"] = (x, y, w, h)
            entry["center"] = (x + w / 2, y + h / 2)
        controls[int(match.group(1))] = entry
    return controls


def prompt_of(body):
    """The instruction text in a chat completions body."""
    try:
        content = body["messages"][0]["content"]
    except (KeyError, IndexError, TypeError):
        return ""
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        return "\n".join(part.get("text", "") for part in content if isinstance(part, dict) and part.get("type") == "text")
    return ""


# Judging a valid action against model_expect.

def same_label(label, wanted):
    label, wanted = label.strip().casefold(), str(wanted).strip().casefold()
    # NativeControl.context cuts labels at 64 characters.
    return label == wanted or (len(label) == 64 and wanted.startswith(label))


def judge(expect, action, kind, controls, call):
    if call != 1:
        return "unjudged", "model_expect is for the first call only"
    if expect is None:
        return "unjudged", "no model_expect"
    options = expect if isinstance(expect, list) else [expect]
    results = [judge_one(option, action, kind, controls) for option in options if isinstance(option, dict)]
    for verdict in ("right", "unjudged", "wrong"):
        for result in results:
            if result[0] == verdict:
                return result
    return "unjudged", "model_expect is not understood"


def judge_one(expect, a, kind, controls):
    want = str(expect.get("action", "")).lower()
    value = expect.get("value")
    if kind == "tools":
        if want == "chart" and value is not None:
            # {"action": "chart", "value": "bar"} in the request list; a pie chart is drawn as a donut.
            want, value = {"pie": "donut"}.get(str(value).lower(), str(value).lower()), None
        if want not in MAC_KINDS:
            return "unjudged", "model_expect is not a Mac tools action"
        if a["action"] != want:
            return "wrong", "expected %s, got %s" % (want, a["action"])
        if value is not None and str(a.get("text", "")).replace(" ", "").casefold() != str(value).replace(" ", "").casefold():
            return "wrong", "expected %s %s, got %s" % (want, json.dumps(value), json.dumps(a.get("text")))
        return "right", "as expected"
    got = a["action"]
    if want == "done":
        if got != "done":
            return "wrong", "expected done, got %s" % got
        missing = [w for w in expect.get("contains") or [] if str(w).casefold() not in a.get("message", "").casefold()]
        if missing:
            return "wrong", "the answer lacks %s" % ", ".join(json.dumps(w) for w in missing)
        return "right", "as expected"
    if want in ("chart", "move"):
        return "unjudged", "%s is not an action the planning reply can express" % want
    if want == "key":
        if got == "key" and a.get("text") == str(value).lower():
            return "right", "as expected"
        return "wrong", "expected key %s" % value
    if want == "type":
        if got == "type" and a.get("text", "").strip() == str(value).strip():
            return "right", "as expected"
        return "wrong", "expected typing %s" % json.dumps(value)
    if want == "scroll":
        if str(value).lower() not in ("up", "down"):
            return "unjudged", "scroll direction %s is not up or down" % json.dumps(value)
        if got != "scroll":
            return "wrong", "expected scroll %s, got %s" % (value, got)
        down = a["pixels"] < 0  # positive up, negative down
        return ("right", "as expected") if down == (str(value).lower() == "down") else ("wrong", "scrolled the other way")
    if want == "shortcut":
        return "wrong", "expected shortcut %s, which the action format cannot express" % value
    if want in ("click", "point"):
        label = expect.get("control")
        if label is None:
            return "unjudged", "model_expect names no control"
        if want == "click" and got != "click":
            return "wrong", "expected a click on %s, got %s" % (json.dumps(label), got)
        if want == "point" and got not in ("point", "highlight"):
            return "wrong", "expected pointing at %s, got %s" % (json.dumps(label), got)
        if "control" in a:
            chosen = controls[a["control"]]["label"]
            if same_label(chosen, label):
                return "right", "as expected"
            return "wrong", "clicked %s, expected %s" % (json.dumps(chosen), json.dumps(label))
        x, y = a["x"], a["y"]
        if got == "highlight":
            x, y = x + a["width"] / 2, y + a["height"] / 2
        targets = [c for c in controls.values() if same_label(c["label"], label)]
        if not targets:
            return "unjudged", "%s is not in the recorded control list" % json.dumps(label)
        frames = [c["frame"] for c in targets if c["frame"]]
        if not frames:
            cx, cy = targets[0]["center"]
            return "unjudged", "at %.3f,%.3f; the prompt gives control centres, not frames (%s at %.3f,%.3f)" % (
                x, y, json.dumps(label), cx, cy)
        if any(fx <= x <= fx + fw and fy <= y <= fy + fh for fx, fy, fw, fh in frames):
            return "right", "inside the expected control"
        return "wrong", "outside %s" % json.dumps(label)
    return "unjudged", "model_expect action %s is not understood" % json.dumps(want)


def compact(a, kind, controls):
    if a is None:
        return ""
    parts = [a["action"]]
    if kind == "tools":
        for key in ("text", "title"):
            if key in a:
                parts.append("%s=%s" % (key, json.dumps(a[key][:60], ensure_ascii=False)))
        if "values" in a:
            parts.append("values=%s" % json.dumps(a["values"])[:60])
        return " ".join(parts)
    if "control" in a:
        parts.append("control=%d" % a["control"])
        if a["control"] in controls:
            parts.append(json.dumps(controls[a["control"]]["label"], ensure_ascii=False))
    for key in ("x", "y", "width", "height"):
        if key in a:
            parts.append("%s=%.3f" % (key, a[key]))
    if "pixels" in a:
        parts.append("pixels=%d" % a["pixels"])
    if "text" in a:
        parts.append(json.dumps(a["text"][:60], ensure_ascii=False))
    if "message" in a and a["action"] in ("done", "point", "highlight"):
        parts.append(json.dumps(a["message"][:60], ensure_ascii=False))
    return " ".join(parts)


# Fixtures and request lists.

def load_expectations(path):
    """{request id: model_expect} from a request list; an absent file gives {}."""
    path = Path(path)
    if not path.is_file():
        return {}
    with path.open(encoding="utf-8") as handle:
        data = json.load(handle)
    return {entry["id"]: entry.get("model_expect") for entry in data.get("requests", []) if entry.get("id")}


class Fixture:
    def __init__(self, path, data, root):
        self.path = path
        self.folder = path.parent
        self.id = data["id"]
        self.call = int(data["call"])
        self.provider = data.get("provider", "chat")
        self.body = data["body"]
        self.synthetic = bool(data.get("synthetic"))
        try:
            self.set = str(path.parent.relative_to(root)) if path.parent != root else path.parent.name
        except ValueError:
            self.set = path.parent.name
        prompt = prompt_of(self.body)
        self.kind = "tools" if self.provider == "tools" or prompt.startswith("You operate Mac apps") else "action"
        self.controls = parse_controls(prompt) if self.kind == "action" else {}

    @property
    def name(self):
        return "%s.%d" % (self.id, self.call)


def discover(paths, default_root):
    """Fixtures under each path, and lines saying what was skipped and why."""
    fixtures, notes, synthetic = [], [], 0
    for root in paths:
        root = Path(root)
        files = [root] if root.is_file() else sorted(root.rglob("*.json"))
        for item in files:
            if not re.match(r"^.+\.\d+\.json$", item.name):
                continue
            try:
                data = json.loads(item.read_text(encoding="utf-8"))
            except (OSError, ValueError) as error:
                notes.append("skipped %s: %s" % (item.name, type(error).__name__))
                continue
            if not isinstance(data, dict) or not isinstance(data.get("body"), dict) or "id" not in data:
                continue
            fixture = Fixture(item, data, root if root.is_dir() else item.parent)
            if fixture.synthetic and root.resolve() == Path(default_root).resolve():
                synthetic += 1
                continue
            if fixture.provider not in ("chat", "tools"):
                notes.append("skipped %s: %s bodies are not chat completions" % (fixture.name, fixture.provider))
                continue
            fixtures.append(fixture)
    if synthetic:
        notes.append("skipped %d synthetic fixtures (name their folder with --fixtures to replay them)" % synthetic)
    fixtures.sort(key=lambda f: (f.set, f.id, f.call))
    return fixtures, notes


def insert_images(node, folder):
    """Puts each recorded image back: a data URL for chat completions, bare base64 where recorded so."""
    if isinstance(node, dict):
        if IMAGE_KEY in node and set(node) <= {IMAGE_KEY, "as", "mime"}:
            name = node[IMAGE_KEY]
            if "/" in name or "\\" in name or name.startswith("."):
                raise ValueError("image name %s is not a plain file name" % json.dumps(name))
            data = base64.b64encode((Path(folder) / name).read_bytes()).decode("ascii")
            if node.get("as", "data_url") == "base64":
                return data
            return "data:%s;base64,%s" % (node.get("mime", "image/jpeg"), data)
        return {key: insert_images(value, folder) for key, value in node.items()}
    if isinstance(node, list):
        return [insert_images(value, folder) for value in node]
    return node


def build_body(fixture, model, effort=None, stream=False):
    body = insert_images(copy.deepcopy(fixture.body), fixture.folder)
    body["model"] = model
    if effort:
        body["reasoning_effort"] = effort
    if stream:
        body["stream"] = True
        body["stream_options"] = {"include_usage": True}
    return body


def summarise_images(node):
    """The body with each image shown by its size instead of its bytes, for --dry-run."""
    if isinstance(node, dict):
        return {key: summarise_images(value) for key, value in node.items()}
    if isinstance(node, list):
        return [summarise_images(value) for value in node]
    if isinstance(node, str) and node.startswith("data:image/") and ";base64," in node:
        head, data = node.split(";base64,", 1)
        return "<%s, %d bytes, sent as a data URL>" % (head[5:], len(base64.b64decode(data)))
    return node


# The key.

class Secret:
    """Keeps the key out of everything that is printed or written."""

    def __init__(self, key):
        self.key = key or ""

    def leaks(self, text):
        key = self.key
        if not key or not text:
            return False
        if key in text:
            return True
        return len(key) >= 16 and (key[:10] in text or key[-6:] in text)

    def scrub(self, text, withhold=True):
        """Text that holds the key, or part of it, is withheld whole; with withhold=False only the key
        and its fragments are cut out (used for tracebacks)."""
        text = "" if text is None else str(text)
        if self.key and self.leaks(text):
            if withhold:
                return "(withheld because it held part of the key)"
            text = text.replace(self.key, "[key removed]")
            if len(self.key) >= 16:
                text = text.replace(self.key[:10], "[key removed]").replace(self.key[-6:], "[key removed]")
        return re.sub(r"\b(sk|pk|rk)-[A-Za-z0-9_\-*.]{6,}", r"\1-[redacted]", text)


ACTIVE = Secret(None)


def read_key(args, env, out):
    """Returns the key, or None with a message saying how to provide it."""
    if args.key_file:
        path = Path(args.key_file).expanduser()
        try:
            key = path.read_text(encoding="utf-8").strip()
            mode = path.stat().st_mode
        except (OSError, UnicodeDecodeError) as error:
            out("Could not read the key file %s: %s." % (path, getattr(error, "strerror", None) or type(error).__name__))
            return None
        if os.name == "posix" and mode & 0o077:
            out("Note: other users can read %s. Run: chmod 600 %s" % (path, path))
        source = "the key file"
    else:
        key = (env.get("OPENAI_API_KEY") or "").strip()
        source = "OPENAI_API_KEY"
    if not key:
        out("No API key. Put the key in a file that only you can read and pass --key-file FILE, or set\n"
            "OPENAI_API_KEY without typing the key on the command line, for example:\n"
            "  read -rs OPENAI_API_KEY && export OPENAI_API_KEY   (paste the key, then press Return)")
        return None
    if not re.fullmatch(r"[\x21-\x7e]+", key):
        out("The key in %s has spaces or characters that cannot be sent in a header. "
            "The file should hold only the key." % source)
        return None
    return key


# HTTP.

class Endpoint:
    """One kept-alive connection to the host of --base-url, as the app's URLSession keeps one."""

    def __init__(self, base_url, key, timeout):
        parts = urllib.parse.urlsplit(base_url.strip())
        self.scheme, self.host = parts.scheme, parts.hostname or ""
        self.port = parts.port or (443 if self.scheme == "https" else 80)
        path = parts.path.rstrip("/")
        self.path = path if path.endswith("/chat/completions") else path + "/chat/completions"
        self.key, self.timeout, self.connection = key, timeout, None
        self.problem = None
        if self.scheme not in ("http", "https") or not self.host:
            self.problem = "The base URL must start with https://."
        elif self.scheme == "http" and self.host not in LOOPBACK:
            self.problem = "Use an HTTPS base URL, or HTTP only on localhost."
        elif parts.username or parts.password or parts.query or parts.fragment:
            self.problem = "Leave user names, query strings and fragments out of the base URL."

    @property
    def label(self):
        default = 443 if self.scheme == "https" else 80
        return self.host if self.port == default else "%s:%d" % (self.host, self.port)

    def proxy(self):
        if self.host in LOOPBACK or self.scheme != "https":
            return None
        url = urllib.request.getproxies().get("https")
        if not url or urllib.request.proxy_bypass(self.host):
            return None
        return urllib.parse.urlsplit(url if "://" in url else "http://" + url)

    def open(self):
        if self.scheme == "http":
            return http.client.HTTPConnection(self.host, self.port, timeout=self.timeout)
        context = ssl.create_default_context()
        proxy = self.proxy()
        if proxy is None:
            return http.client.HTTPSConnection(self.host, self.port, timeout=self.timeout, context=context)
        connection = http.client.HTTPSConnection(proxy.hostname, proxy.port or 8080, timeout=self.timeout, context=context)
        headers = {}
        if proxy.username:
            token = "%s:%s" % (urllib.parse.unquote(proxy.username), urllib.parse.unquote(proxy.password or ""))
            headers["Proxy-Authorization"] = "Basic " + base64.b64encode(token.encode()).decode()
        connection.set_tunnel(self.host, self.port, headers)
        return connection

    def close(self):
        if self.connection is not None:
            self.connection.close()
            self.connection = None

    def post(self, data, stream, watch):
        """Sends one request. watch(text, piece, now) is told about streamed text as it grows."""
        result = {"status": None, "connect": None, "first_token": None, "root": None, "error": None,
                  "retry_after": None, "sent": None}
        try:
            if self.connection is None:
                started = clock()
                self.connection = self.open()
                self.connection.connect()
                result["connect"] = clock() - started
                try:
                    self.connection.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                except (OSError, AttributeError):
                    pass
            headers = {"Content-Type": "application/json",
                       "Accept": "text/event-stream" if stream else "application/json"}
            if self.key:
                headers["Authorization"] = "Bearer " + self.key
            started = result["sent"] = clock()
            self.connection.request("POST", self.path, body=data, headers=headers)
            response = self.connection.getresponse()
            result["status"] = response.status
            result["retry_after"] = response.getheader("retry-after-ms"), response.getheader("retry-after")
            kind = (response.getheader("Content-Type") or "").lower()
            if stream and response.status == 200 and "text/event-stream" in kind:
                result["root"], result["first_token"], result["error"] = read_events(response, started, watch)
            else:
                raw = response.read()
                result["raw"] = raw
            result["total"] = clock() - started
            if response.will_close:
                self.close()
        except socket.timeout:
            self.close()
            result["error"] = "no answer within %g s" % self.timeout
        except (OSError, http.client.HTTPException, ssl.SSLError) as error:
            self.close()
            result["error"] = "connection failed: %s: %s" % (type(error).__name__, error)
        return result


def read_events(response, started, watch):
    """Reads chat completion chunks; returns (equivalent response, seconds to first text, error)."""
    content, refusal, saw_content = [], [], False
    finish, usage, first, error = None, None, None, None
    pending = []

    def handle(payload):
        nonlocal finish, usage, first, error, saw_content
        if payload == "[DONE]":
            return
        try:
            chunk = json.loads(payload)
        except ValueError:
            error = "a streamed event is not JSON"
            return
        if not isinstance(chunk, dict):
            return
        if chunk.get("error") is not None:
            error = "the stream reported an error: %s" % api_error(chunk)
        if isinstance(chunk.get("usage"), dict):
            usage = chunk["usage"]
        for choice in chunk.get("choices") or []:
            if not isinstance(choice, dict) or choice.get("index", 0) != 0:
                continue
            delta = choice.get("delta") or {}
            if isinstance(delta.get("content"), str):
                saw_content = True
                if delta["content"]:
                    if first is None:
                        first = clock() - started
                    content.append(delta["content"])
                    watch("".join(content), delta["content"], clock())
            if isinstance(delta.get("refusal"), str):
                refusal.append(delta["refusal"])
            if choice.get("finish_reason") is not None:
                finish = choice["finish_reason"]

    while True:
        line = response.readline()
        if not line:
            break
        line = line.decode("utf-8", "replace").rstrip("\r\n")
        if not line:
            if pending:
                handle("\n".join(pending))
                pending = []
        elif line.startswith("data:"):
            pending.append(line[6:] if line.startswith("data: ") else line[5:])
    if pending:
        handle("\n".join(pending))
    message = {"role": "assistant", "content": "".join(content) if saw_content else None,
               "refusal": "".join(refusal) if refusal else None}
    root = {"choices": [{"index": 0, "message": message, "finish_reason": finish}], "usage": usage}
    return root, first, error


def api_error(root, secret=None):
    """The type and message of an API error body, nothing else, each withheld if it holds the key."""
    scrub = secret.scrub if secret else (lambda text: text)
    error = root.get("error") if isinstance(root, dict) else None
    if isinstance(error, dict):
        kind = error.get("type") or error.get("code") or "error"
        return "%s: %s" % (scrub(str(kind)[:80]), scrub(str(error.get("message") or "")[:200]))
    if isinstance(error, str):
        return scrub(error[:200])
    return "no error details"


def wait_seconds(headers):
    """Seconds to wait after HTTP 429, from retry-after-ms or Retry-After; 5 s when absent, at most 120 s."""
    millis, value = headers or (None, None)
    seconds = None
    try:
        if millis:
            seconds = float(millis) / 1000
        elif value:
            seconds = float(value)
    except ValueError:
        try:
            seconds = parsedate_to_datetime(value).timestamp() - time.time()
        except (TypeError, ValueError):
            seconds = None
    return min(120.0, max(1.0, seconds if seconds is not None else 5.0))


# One call and its row.

def number(value):
    return "" if value is None else "%.3f" % value


def tokens(usage, *path):
    node = usage
    for key in path:
        node = node.get(key) if isinstance(node, dict) else None
    return node if isinstance(node, int) and not isinstance(node, bool) else None


def run_call(endpoint, fixture, model, expect, args, secret):
    body = build_body(fixture, model, args.effort, args.stream)
    data = json.dumps(body, ensure_ascii=False).encode("utf-8")
    finder = FirstAction(fixture.kind, fixture.controls)
    seen = {"at": None}

    def watch(text, piece, now):
        # An object can only become complete when a closing brace arrives.
        if seen["at"] is None and "}" in piece and finder.find(text) is not None:
            seen["at"] = now

    result = endpoint.post(data, args.stream, watch)
    row = dict.fromkeys(COLUMNS, "")
    row.update(id=fixture.id, call=fixture.call, model=model, effort=args.effort or "",
               stream="yes" if args.stream else "no", fixture_set=fixture.set, host=endpoint.label,
               http_status="" if result["status"] is None else result["status"],
               seconds_connect=number(result["connect"]))
    if result["status"] is None:
        row.update(verdict="error", detail=result["error"])
        return row, result
    row["seconds_total"] = number(result["total"])
    row["seconds_to_first_token"] = number(result["first_token"])
    root = result["root"]
    if root is None:
        try:
            root = json.loads(result.get("raw") or b"")
        except ValueError:
            root = None
    if not 200 <= result["status"] <= 299:
        row.update(verdict="error", detail="HTTP %d %s" % (
            result["status"], api_error(root, secret) if root is not None else "with a body that is not JSON"))
        return row, result
    if result["error"]:
        row.update(verdict="error", detail=result["error"])
        return row, result
    usage = root.get("usage") if isinstance(root, dict) else None
    row["tokens_in"] = tokens(usage, "prompt_tokens") if tokens(usage, "prompt_tokens") is not None else ""
    row["tokens_out"] = tokens(usage, "completion_tokens") if tokens(usage, "completion_tokens") is not None else ""
    reasoning = tokens(usage, "completion_tokens_details", "reasoning_tokens")
    cached = tokens(usage, "prompt_tokens_details", "cached_tokens")
    row["tokens_reasoning"] = "" if reasoning is None else reasoning
    row["tokens_cached"] = "" if cached is None else cached
    try:
        choice = root["choices"][0]
        row["finish_reason"] = choice.get("finish_reason") or ""
    except (KeyError, IndexError, TypeError):
        pass
    text = None
    try:
        if root is None:
            raise Rejected("response is not JSON")
        text = reply_text(root)
        action = decode_text(fixture.kind, text, fixture.controls)
    except Rejected as problem:
        found = lenient(fixture.kind, text, fixture.controls) if text is not None else None
        detail = str(problem)
        if text is not None and "not one JSON action" in detail:
            detail += ": " + json.dumps(text[:80], ensure_ascii=False)
        if found is not None:
            detail += "; a lenient reading finds: " + compact(found, fixture.kind, fixture.controls)
        row.update(verdict="invalid", detail=detail, lenient_valid="yes" if found is not None else "no")
        return row, result
    verdict, detail = judge(expect, action, fixture.kind, fixture.controls, fixture.call)
    row.update(verdict=verdict, detail=detail, action=compact(action, fixture.kind, fixture.controls),
               lenient_valid="yes")
    if args.stream:
        row["seconds_to_first_action"] = number(seen["at"] - result["sent"] if seen["at"] is not None else None)
    else:
        row["seconds_to_first_action"] = row["seconds_total"]
    return row, result


# Results.

def slot(row):
    return (row["id"], str(row["call"]), row["model"], row["effort"], row["stream"], str(row["repeat"]))


def read_rows(path):
    with Path(path).open(newline="", encoding="utf-8") as handle:
        reader = csv.DictReader(handle)
        if reader.fieldnames is None or reader.fieldnames[:len(HEADER)] != HEADER:
            raise ValueError("%s does not have the replay header" % path)
        return list(reader)


def summary(rows, models, effort, stream):
    """Per model: outcomes at the first try, times and tokens. Lines to print."""
    lines = []
    for model in models:
        own = [r for r in rows if r["model"] == model and r["effort"] == (effort or "") and r["stream"] == stream]
        final = {}
        for row in own:
            key = slot(row)
            if key not in final or int(row["attempt"] or 1) >= int(final[key]["attempt"] or 1):
                final[key] = row
        finals = list(final.values())
        lines.append("")
        lines.append("%s  (effort %s, stream %s, host %s)" % (
            model, effort or "not set", stream, ", ".join(sorted({r["host"] for r in own})) or "-"))
        if not finals:
            lines.append("  no calls")
            continue
        requests = len({(r["id"], r["call"]) for r in finals})
        repeats = len({r["repeat"] for r in finals})
        lines.append("  requests %d, calls %d (each call counted once, no retries hidden)" % (requests, len(finals)))
        counts = {v: sum(1 for r in finals if r["verdict"] == v) for v in ("right", "wrong", "invalid", "unjudged", "error")}
        lines.append("  first try: " + ", ".join("%s %d (%d%%)" % (v, n, round(100.0 * n / len(finals))) for v, n in counts.items()))
        lenient_count = sum(1 for r in finals if r["verdict"] == "invalid" and r["lenient_valid"] == "yes")
        if counts["invalid"]:
            lines.append("  invalid replies a lenient reader would accept: %d of %d" % (lenient_count, counts["invalid"]))
        ok = [r for r in finals if r["verdict"] in ("right", "wrong", "unjudged", "invalid") and r["seconds_total"]]
        for column in ("seconds_total", "seconds_to_first_action"):
            values = [float(r[column]) for r in ok if r[column]]
            if values:
                lines.append("  %s: median %.3f, worst %.3f (%d calls)" % (column, statistics.median(values), max(values), len(values)))
            else:
                lines.append("  %s: none" % column)
        first = [float(r["seconds_total"]) for r in ok if r["repeat"] == "1" and r["seconds_total"]]
        if first and repeats > 1:
            lines.append("  seconds_total, repeat 1 only: median %.3f (later repeats can hit the provider's prompt cache)"
                         % statistics.median(first))
        for column, label in (("tokens_in", "tokens in"), ("tokens_out", "tokens out"),
                              ("tokens_reasoning", "reasoning tokens"), ("tokens_cached", "cached prompt tokens")):
            values = [int(r[column]) for r in ok if r[column] != ""]
            if values:
                lines.append("  %s: median %g" % (label, statistics.median(values)))
        errors = {}
        for row in own:
            if row["verdict"] == "error":
                status = row["http_status"] or "no response"
                errors[status] = errors.get(status, 0) + 1
        lines.append("  HTTP errors: " + (", ".join("%s x%d" % item for item in sorted(errors.items())) or "none")
                     + "  (429s are waited out and the call is made again, each as its own row)")
    return lines


def main(argv=None, env=None, stdout=None, stderr=None):
    env = os.environ if env is None else env
    stdout = stdout or sys.stdout
    stderr = stderr or sys.stderr
    secret = ACTIVE
    secret.key = ""

    def out(line=""):
        print(secret.scrub(line), file=stdout, flush=True)

    def err(line):
        print(secret.scrub(line), file=stderr, flush=True)

    parser = argparse.ArgumentParser(description="Replay recorded planning requests against an OpenAI-compatible endpoint.")
    parser.add_argument("--fixtures", action="append", metavar="PATH",
                        help="fixture folder or file (default: fixtures/ next to this script; repeatable)")
    parser.add_argument("--requests", default=str(DEFAULT_REQUESTS), metavar="FILE",
                        help="request list with model_expect (default: requests.json next to this script)")
    parser.add_argument("--models", required=True, help="comma-separated model ids")
    parser.add_argument("--base-url", default="https://api.openai.com/v1")
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--effort", help='adds "reasoning_effort": EFFORT to each body')
    parser.add_argument("--stream", action="store_true", help="stream the replies and time the first valid action")
    parser.add_argument("--only", help="comma-separated request ids or id.call names")
    parser.add_argument("--out", default="results.csv", help="CSV to write (default: results.csv)")
    parser.add_argument("--resume", action="store_true", help="continue an existing CSV, skipping calls it has")
    parser.add_argument("--timeout", type=float, default=60.0, help="seconds without data before giving up (default 60)")
    parser.add_argument("--max-requests", type=int, default=100, help="refuse to make more calls than this (default 100)")
    parser.add_argument("--key-file", help="file holding only the key (otherwise OPENAI_API_KEY is used)")
    parser.add_argument("--dry-run", action="store_true", help="print what would be sent and send nothing")
    try:
        args = parser.parse_args(argv)
    except SystemExit as exit:
        return exit.code
    models = [m.strip() for m in args.models.split(",") if m.strip()]
    if not models or args.repeats < 1:
        err("Name at least one model with --models, and use --repeats 1 or more.")
        return 2

    endpoint = Endpoint(args.base_url, None, args.timeout)
    if endpoint.problem:
        err(endpoint.problem)
        return 2
    default_root = DEFAULT_FIXTURES
    fixtures, notes = discover(args.fixtures or [default_root], default_root)
    if args.only:
        wanted = {w.strip() for w in args.only.split(",") if w.strip()}
        fixtures = [f for f in fixtures if f.id in wanted or f.name in wanted]
    for note in notes:
        err(note)
    if not fixtures:
        err("No fixtures to replay.")
        return 2
    main_list = load_expectations(args.requests)
    local_lists = {}

    def expectation(fixture):
        if fixture.folder not in local_lists:
            local_lists[fixture.folder] = load_expectations(fixture.folder / "requests.json")
        lists = (local_lists[fixture.folder], main_list)
        for table in lists:
            if fixture.id in table:
                return table[fixture.id]
        return None

    stream = "yes" if args.stream else "no"
    slots = [(repeat, fixture, model) for repeat in range(1, args.repeats + 1) for fixture in fixtures for model in models]

    if args.dry_run:
        key_note = "<from %s, not shown>" % ("--key-file" if args.key_file else "OPENAI_API_KEY") \
            if (args.key_file or env.get("OPENAI_API_KEY")) else "<no key set>"
        out("Dry run: would make %d calls to %s (POST %s), one at a time. Nothing is sent." % (len(slots), endpoint.label, endpoint.path))
        out("Headers: Content-Type: application/json; Authorization: Bearer %s" % key_note)
        for fixture in fixtures:
            body = summarise_images(build_body(fixture, "<model>", args.effort, args.stream))
            out("")
            out("%s (%s) x models %s x %d repeats; model_expect %s" % (
                fixture.name, fixture.set, ", ".join(models), args.repeats, json.dumps(expectation(fixture))))
            out(json.dumps(body, indent=2, ensure_ascii=False))
        return 0

    key = read_key(args, env, err)
    if key is None:
        return 2
    secret.key = key
    endpoint.key = key

    path = Path(args.out)
    previous = []
    fresh = not path.exists() or not path.stat().st_size
    if not fresh:
        if not args.resume:
            err("%s already exists. Pass --resume to continue it, or choose another --out." % path)
            return 2
        try:
            previous = read_rows(path)
        except (OSError, ValueError) as error:
            err(str(error))
            return 2
    done = {slot(r) for r in previous if r["http_status"] != "429"}
    attempts = {}
    for row in previous:
        attempts[slot(row)] = max(attempts.get(slot(row), 0), int(row["attempt"] or 1))
    todo = [(r, f, m) for r, f, m in slots if (f.id, str(f.call), m, args.effort or "", stream, str(r)) not in done]
    if len(todo) > args.max_requests:
        err("That is %d calls, more than --max-requests %d. Raise the cap or narrow the run with --only." % (len(todo), args.max_requests))
        return 3
    out("Will make %d calls to %s, one at a time (%d fixtures x %d models x %d repeats%s). Safety cap: %d."
        % (len(todo), endpoint.label, len(fixtures), len(models), args.repeats,
           ", %d already in %s" % (len(slots) - len(todo), path) if len(todo) != len(slots) else "", args.max_requests))
    if endpoint.host in LOOPBACK:
        out("This is a local endpoint. If it is model_stub.py, replies are canned and times are simulated.")

    handle = path.open("a", newline="", encoding="utf-8")
    writer = csv.DictWriter(handle, fieldnames=COLUMNS, lineterminator="\n")
    if fresh:
        writer.writeheader()
        handle.flush()
    made, code = 0, 0
    try:
        for index, (repeat, fixture, model) in enumerate(todo, 1):
            waits = 0
            while True:
                if made >= args.max_requests:
                    err("Stopped at the safety cap of %d calls." % args.max_requests)
                    code = 3
                    break
                key_slot = (fixture.id, str(fixture.call), model, args.effort or "", stream, str(repeat))
                attempt = attempts.get(key_slot, 0) + 1
                attempts[key_slot] = attempt
                try:
                    row, result = run_call(endpoint, fixture, model, expectation(fixture), args, secret)
                except (OSError, ValueError) as error:
                    row = dict.fromkeys(COLUMNS, "")
                    row.update(id=fixture.id, call=fixture.call, model=model, effort=args.effort or "", stream=stream,
                               fixture_set=fixture.set, host=endpoint.label, verdict="error",
                               detail="could not build the request: %s" % error)
                    result = {"status": None}
                made += 1
                row["repeat"] = repeat
                row["attempt"] = attempt
                row = {column: secret.scrub(value) if isinstance(value, str) else value for column, value in row.items()}
                writer.writerow(row)
                handle.flush()
                err("[%d/%d] %s %s r%d: %s %ss %s %s" % (
                    index, len(todo), model, fixture.name, repeat, row["http_status"] or "-", row["seconds_total"] or "-",
                    row["verdict"], row["action"] or row["detail"][:80]))
                if result.get("status") == 429 and waits < MAX_429_WAITS:
                    waits += 1
                    pause = wait_seconds(result.get("retry_after"))
                    err("  rate limited (HTTP 429); waiting %.1f s, then calling again (counted as a new row)" % pause)
                    sleep(pause)
                    continue
                break
            if code:
                break
    except KeyboardInterrupt:
        err("Interrupted after %d calls. The rows so far are in %s; run again with --resume to continue." % (made, path))
        code = 130
    finally:
        handle.close()
        endpoint.close()
    try:
        rows = read_rows(path)
    except (OSError, ValueError):
        rows = []
    out("")
    out("Summary from %s%s" % (path, " (local endpoint: if it is the stub, times are simulated)" if endpoint.host in LOOPBACK else ""))
    for line in summary(rows, models, args.effort, stream):
        out(line)
    return code


def guarded(argv=None, env=None, stdout=None, stderr=None):
    """main(), with any unexpected error printed without the key."""
    env = os.environ if env is None else env
    try:
        return main(argv, env, stdout, stderr)
    except Exception:
        text = traceback.format_exc()
        for key in (ACTIVE.key, (env.get("OPENAI_API_KEY") or "").strip()):
            if key:
                text = Secret(key).scrub(text, withhold=False)
        print("Unexpected error:\n" + text, file=stderr or sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(guarded())
