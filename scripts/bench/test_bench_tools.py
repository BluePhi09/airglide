"""Tests for model_stub.py and replay_openai.py. Run: python3 -m unittest discover -s scripts/bench -p 'test_*.py'"""

import base64
import contextlib
import http.client
import io
import json
import os
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import make_synthetic_fixtures as synthetic  # noqa: E402
import model_stub  # noqa: E402

FAKE_KEY = "test-key-not-real"
SYNTHETIC = HERE / "fixtures" / "synthetic"

REQUESTS = {
    "version": 1,
    "requests": [
        {"id": "open-calculator", "say": "open calculator",
         "variants": ["Open calculator.", "open the calculator"], "model_expect": None},
        {"id": "click-save", "say": "click save", "variants": [], "model_expect": {"action": "click", "control": "Save"}},
    ],
}


def post(port, path, body, headers=None, raw=None):
    """Sends one POST straight to 127.0.0.1 (no proxy) and returns (status, headers, body bytes)."""
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=10)
    data = raw if raw is not None else json.dumps(body).encode()
    connection.request("POST", path, body=data, headers=dict({"Content-Type": "application/json"}, **(headers or {})))
    response = connection.getresponse()
    payload = response.read()
    connection.close()
    return response.status, dict(response.getheaders()), payload


def all_bytes(folder):
    return b"".join(p.read_bytes() for p in Path(folder).rglob("*") if p.is_file())


class StubServer:
    """Runs model_stub in this process on a free port and collects its log lines."""

    def __init__(self, folder=None, replies=None, requests=None, **options):
        self.lines = []
        self.stub = model_stub.Stub(record=folder, requests=requests, replies=replies or {},
                                    log=self.lines.append, **options)
        self.server = model_stub.make_server(self.stub)
        self.port = self.server.server_address[1]
        self.url = "http://127.0.0.1:%d/v1" % self.port

    def __enter__(self):
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        return self

    def __exit__(self, *exc):
        self.server.shutdown()
        self.server.server_close()


class TempDir:
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="bench-test-"))
        self.requests = self.tmp / "requests.json"
        self.requests.write_text(json.dumps(REQUESTS))

    def tearDown(self):
        shutil.rmtree(str(self.tmp), ignore_errors=True)


class StubTests(TempDir, unittest.TestCase):
    def test_records_exact_body_and_never_stores_keys(self):
        jpeg = synthetic.picture()
        prompt = synthetic.instruction("Open calculator.", workspace="Front app: Finder (com.apple.finder).")
        body = synthetic.chat_body(prompt, jpeg)
        record = self.tmp / "rec"
        with StubServer(record, requests=self.requests) as stub:
            status, headers, payload = post(
                stub.port, "/v1/chat/completions?key=" + FAKE_KEY, body,
                {"Authorization": "Bearer " + FAKE_KEY, "x-api-key": FAKE_KEY, "x-goog-api-key": FAKE_KEY})
        self.assertEqual(status, 200)
        reply = json.loads(payload)
        self.assertEqual(reply["choices"][0]["message"]["content"], '{"action":"done","message":"Stub reply"}')
        self.assertEqual(reply["choices"][0]["finish_reason"], "stop")
        saved = json.loads((record / "open-calculator.1.json").read_text())
        self.assertEqual(saved["id"], "open-calculator")
        self.assertEqual(saved["call"], 1)
        self.assertEqual(saved["provider"], "chat")
        self.assertEqual(saved["path"], "/v1/chat/completions")
        expected = json.loads(json.dumps(body))
        expected["messages"][0]["content"][1]["image_url"]["url"] = {"$image": "open-calculator.1.jpg"}
        self.assertEqual(saved["body"], expected)
        self.assertEqual((record / "open-calculator.1.jpg").read_bytes(), jpeg)
        self.assertEqual(sorted(p.name for p in record.iterdir()), ["open-calculator.1.jpg", "open-calculator.1.json"])
        self.assertNotIn(FAKE_KEY.encode(), all_bytes(record))
        self.assertNotIn(FAKE_KEY, "\n".join(stub.lines))
        self.assertEqual(len(stub.lines), 1)
        self.assertIn("POST /v1/chat/completions id=open-calculator call=1", stub.lines[0])
        self.assertIn("image=yes", stub.lines[0])
        self.assertIn("bytes=%d" % len(json.dumps(body).encode()), stub.lines[0])

    def test_refuses_to_record_a_body_holding_the_key(self):
        body = synthetic.chat_body(synthetic.instruction("open calculator " + FAKE_KEY, has_image=False), b"")
        record = self.tmp / "rec"
        with StubServer(record, requests=self.requests) as stub:
            status, _, _ = post(stub.port, "/v1/chat/completions", body, {"Authorization": "Bearer " + FAKE_KEY})
        self.assertEqual(status, 200)
        self.assertEqual(list(record.iterdir()), [])
        self.assertIn("id=unknown", stub.lines[0])
        self.assertIn("not recorded", stub.lines[0])
        self.assertNotIn(FAKE_KEY, "\n".join(stub.lines))

    def test_request_ids_come_from_the_request_list(self):
        record = self.tmp / "rec"
        with StubServer(record, requests=self.requests) as stub:
            post(stub.port, "/v1/chat/completions", synthetic.chat_body(synthetic.instruction("open the calculator"), b""))
            post(stub.port, "/v1/chat/completions", synthetic.chat_body(synthetic.instruction("Open calculator."), b""))
            wrapped = "Standing user instructions, when relevant to this request:\nBe quick\n" \
                      "Preserve the required response format. The current request takes precedence.\n" \
                      "Current request: click save\nThe last click missed."
            post(stub.port, "/v1/chat/completions", synthetic.chat_body(synthetic.instruction(wrapped), b""))
            post(stub.port, "/v1/chat/completions", synthetic.chat_body(synthetic.instruction("Explain or point only. click save"), b""))
            post(stub.port, "/v1/chat/completions", synthetic.chat_body(synthetic.instruction("Draw a red Circle!"), b""))
            post(stub.port, "/v1/chat/completions", synthetic.tools_body(synthetic.MAC_TOOLS_INSTRUCTIONS + "\nLast output: \nUser: open calculator"))
        names = sorted(p.name for p in record.iterdir())
        self.assertEqual(names, ["click-save.1.json", "click-save.2.json", "draw-a-red-circle.1.json",
                                 "open-calculator.1.json", "open-calculator.2.json", "open-calculator.3.json"])
        tools = json.loads((record / "open-calculator.3.json").read_text())
        self.assertEqual(tools["provider"], "tools")
        # A restarted stub continues the numbering instead of overwriting.
        with StubServer(record, requests=self.requests) as stub:
            post(stub.port, "/v1/chat/completions", synthetic.chat_body(synthetic.instruction("click save"), b""))
        self.assertTrue((record / "click-save.3.json").exists())

    def test_messages_and_gemini_shapes(self):
        jpeg = synthetic.picture()
        image = base64.b64encode(jpeg).decode()
        prompt = synthetic.instruction("click save")
        messages = {"model": "m", "max_tokens": 1024, "messages": [{"role": "user", "content": [
            {"type": "image", "source": {"type": "base64", "media_type": "image/jpeg", "data": image}},
            {"type": "text", "text": prompt}]}]}
        gemini = {"contents": [{"role": "user", "parts": [{"inlineData": {"mimeType": "image/jpeg", "data": image}},
                                                          {"text": prompt}]}]}
        record = self.tmp / "rec"
        replies = {"replies": [{"match": "click save", "content": '{"action":"click","control":2}'}]}
        with StubServer(record, replies=replies, requests=self.requests) as stub:
            _, _, first = post(stub.port, "/v1/messages", messages, {"x-api-key": FAKE_KEY})
            _, _, second = post(stub.port, "/v1beta/models/gem-x:generateContent", gemini, {"x-goog-api-key": FAKE_KEY})
        first, second = json.loads(first), json.loads(second)
        self.assertEqual(first["content"][0]["text"], '{"action":"click","control":2}')
        self.assertEqual(first["stop_reason"], "end_turn")
        self.assertEqual(second["candidates"][0]["content"]["parts"][0]["text"], '{"action":"click","control":2}')
        self.assertEqual(second["candidates"][0]["finishReason"], "STOP")
        self.assertEqual(second["modelVersion"], "gem-x")
        one = json.loads((record / "click-save.1.json").read_text())
        two = json.loads((record / "click-save.2.json").read_text())
        self.assertEqual(one["provider"], "messages")
        self.assertEqual(one["body"]["messages"][0]["content"][0]["source"]["data"], {"$image": "click-save.1.jpg", "as": "base64"})
        self.assertEqual(two["provider"], "gemini")
        self.assertEqual(two["body"]["contents"][0]["parts"][0]["inlineData"]["data"], {"$image": "click-save.2.jpg", "as": "base64"})
        self.assertEqual((record / "click-save.2.jpg").read_bytes(), jpeg)
        self.assertNotIn(FAKE_KEY.encode(), all_bytes(record))

    def test_streams_chat_completion_chunks_with_usage(self):
        replies = {"usage": {"note": "made up", "prompt_tokens": 100, "completion_tokens": 9},
                   "replies": [{"match": "click save", "content": '{"action":"click","control":4}'}]}
        body = synthetic.chat_body(synthetic.instruction("click save"), b"")
        body.update(stream=True, stream_options={"include_usage": True})
        with StubServer(replies=replies, requests=self.requests, chunk_chars=5) as stub:
            status, headers, payload = post(stub.port, "/v1/chat/completions", body)
        self.assertEqual(status, 200)
        self.assertEqual(headers["Content-Type"], "text/event-stream")
        events = [line[6:] for line in payload.decode().split("\n") if line.startswith("data: ")]
        self.assertEqual(events[-1], "[DONE]")
        chunks = [json.loads(e) for e in events[:-1]]
        text = "".join(c["choices"][0]["delta"].get("content") or "" for c in chunks if c["choices"])
        self.assertEqual(text, '{"action":"click","control":4}')
        self.assertEqual([c["choices"][0]["finish_reason"] for c in chunks if c["choices"]][-1], "stop")
        self.assertEqual(chunks[-1]["usage"], {"prompt_tokens": 100, "completion_tokens": 9, "total_tokens": 109})
        self.assertTrue(all(c["object"] == "chat.completion.chunk" for c in chunks))

    def test_simulated_delay_and_error_replies(self):
        replies = {"replies": [
            {"match": "click save", "status": 429, "retry_after": 2, "times": 1},
            {"match": "click save", "content": '{"action":"done"}', "delay_ms": 120}]}
        body = synthetic.chat_body(synthetic.instruction("click save"), b"")
        with StubServer(replies=replies, requests=self.requests) as stub:
            status, headers, payload = post(stub.port, "/v1/chat/completions", body)
            self.assertEqual(status, 429)
            self.assertEqual(headers["Retry-After"], "2")
            self.assertEqual(json.loads(payload)["error"]["type"], "rate_limit_error")
            started = time.monotonic()
            status, _, payload = post(stub.port, "/v1/chat/completions", body)
            self.assertGreaterEqual(time.monotonic() - started, 0.12)
        self.assertEqual(status, 200)

    def test_rejects_a_body_that_is_not_json(self):
        with StubServer() as stub:
            status, _, _ = post(stub.port, "/v1/chat/completions", None, raw=b"not json")
        self.assertEqual(status, 400)
        self.assertIn("not JSON", stub.lines[0])

    def test_stops_cleanly_on_sigterm(self):
        record = self.tmp / "rec"
        port_file = self.tmp / "port"
        process = subprocess.Popen(
            [sys.executable, str(HERE / "model_stub.py"), "--port", "0", "--record", str(record),
             "--requests", str(self.requests), "--port-file", str(port_file)],
            stderr=subprocess.PIPE, stdout=subprocess.DEVNULL)
        try:
            deadline = time.monotonic() + 10
            while not port_file.exists() or not port_file.read_text().strip():
                self.assertLess(time.monotonic(), deadline, "the stub did not start")
                time.sleep(0.05)
            port = int(port_file.read_text())
            post(port, "/v1/chat/completions?key=" + FAKE_KEY,
                 synthetic.chat_body(synthetic.instruction("open calculator"), synthetic.picture()),
                 {"Authorization": "Bearer " + FAKE_KEY})
            process.send_signal(signal.SIGTERM)
            _, errors = process.communicate(timeout=10)
        finally:
            if process.poll() is None:
                process.kill()
        self.assertEqual(process.returncode, 0)
        log = errors.decode()
        self.assertIn("listening on http://127.0.0.1:%d" % port, log)
        self.assertIn("id=open-calculator call=1", log)
        self.assertIn("stopped after 1 calls", log)
        self.assertNotIn(FAKE_KEY, log)
        self.assertNotIn(FAKE_KEY.encode(), all_bytes(record))


class SyntheticSetTests(TempDir, unittest.TestCase):
    def test_committed_set_matches_the_generator(self):
        out = self.tmp / "set"
        synthetic.write_set(out, SYNTHETIC / "requests.json")
        made = sorted(p.name for p in out.iterdir())
        committed = sorted(p.name for p in SYNTHETIC.glob("synthetic-*"))
        self.assertEqual(made, committed)
        for name in made:
            self.assertEqual((out / name).read_bytes(), (SYNTHETIC / name).read_bytes(), name)

    def test_set_is_marked_synthetic_and_holds_no_key(self):
        for item in SYNTHETIC.glob("synthetic-*.json"):
            data = json.loads(item.read_text())
            self.assertTrue(data["synthetic"], item.name)
            self.assertTrue(data["id"].startswith("synthetic-"))
        self.assertNotIn(b"synthetic-key-not-real", all_bytes(SYNTHETIC))


if __name__ == "__main__":
    unittest.main()
