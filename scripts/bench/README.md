# Benchmark kit

How often does Airglide do a spoken request right at the first try? `requests.json` is a fixed list of
requests with the result each one must have. The same list is used by the tests, by a run of the built app,
and by a person scoring it by voice on a Mac, so every change can be judged by the same number.

## requests.json

`{"version": 1, "requests": [...]}`. Each request:

- `id`: stable, lowercase words joined by hyphens. Never reused or renamed. A new expectation changes `expect`, not the id.
- `category`: apps, tabs-windows, editing, keys, scroll, click, charts, drawing, files, answer, screen or multi-step.
- `source`: video (shown in a published clip), report (a failure a user reported, worded as reported) or everyday.
- `say`: the line as a person says it. Keep it short: listening ends after 0.8 seconds of silence.
- `variants`: what a speech recogniser plausibly writes for the same words (no punctuation, a final period,
  a filler such as "please", "and" heard for "in", number forms such as "ten ten" and "1010"). Each must be
  understood exactly like `say`.
- `setup`, all optional:
  - `front`: the app to bring to the front first.
  - `open`: apps that must be running.
  - `selection`: text to select first.
  - `after`: the id of a request that runs just before, for follow-ups such as "make it a pie chart".
  - `needs`: accessibility, screen or model, so a run without them can skip instead of failing.
  - `state`: one plain sentence about the window to set up, such as "Chrome has two tabs open".
- `expect`, all optional; every key given must hold. This is what the app must end up doing:
  - `front_app`: the app in front afterwards.
  - `input`: the input the app decides to post and the app it goes to:
    `{"kind": "shortcut" | "key" | "type" | "click" | "scroll", "value": "cmd+w" | "return" | "hello" | "Save" | "down", "app": "Safari"}`.
    A list means several inputs in that order.
  - `review`: true when an approval prompt must appear before anything is done.
  - `output_file`: a regular expression the name of a new file in the output folder must match.
  - `reply_contains`: lowercase words or phrases that must all be in the reply.
  - `reply`: "any" when any answer is right.
  - `reply_style`: red, bigger or dismissed, for requests that change the reply on screen.
  - `ask`: true when the right result is one short question instead of an action.
  - `status_contains`: phrases that must be in the status line.
  - `calls`: how many model calls the request should take (0 means decided on the Mac).
  - `not_running`: apps that must not be running afterwards.
  - `pointer_at`: where the mouse pointer must be afterwards, such as top-left.
  - `window_text`: lowercase text that must show in the front window afterwards, such as Calculator's display.
  - `drawing`: what Airglide must draw: `{"kind": "live-diagram"}`, `{"kind": "diagram-topic", "label": "speech", "parent": "voice control"}`,
    `{"kind": "clock"}`, `{"kind": "clock", "time": "10:10"}` or `{"kind": "clock-ticks"}`.
  - `window`: a window Airglide must show with the result: "drawing" (the diagram or clock as it is drawn) or
    "email draft" (the unsent draft with its address, subject and chart).
  - `recipient`: the exact address an email draft must go to, in the case written here.
  - `points_at`: the control Airglide must point at, such as Save.
- `model_expect`: null when no model should be needed. Otherwise the right first action for a model shown the
  screen and its list of controls: `{"action": "click", "control": "7"}`, `{"action": "key", "value": "return"}`,
  `{"action": "shortcut", "value": "cmd+w"}`, `{"action": "type", "value": "hello"}`, `{"action": "scroll", "value": "down"}`,
  `{"action": "point", "control": "Save"}`, `{"action": "done"}`, plus `{"action": "chart", "value": "bar"}` for a chart,
  `{"action": "move", "value": "top-left"}` for the mouse pointer, and `"contains": [...]` on `done` for words the answer
  must have. A list gives alternatives when more than one first action is right.
- `human`: one sentence a tester reads to judge the result by eye.
- `wrong`: what counts as wrong, as opposed to not done.
- `note`: where the line comes from, and anything still open about it.

Some requests describe results the app cannot produce yet. They stay in the list so the score shows the gap.

## Outcomes

- RIGHT: the expected result at the first try.
- WRONG: something else was done, or a valid request got an error that blames the user.
- REFUSED: it said it cannot, or only explained how.
- NEEDS MODEL: it was handed to a model where none is available.
- NOT DONE: nothing visible happened, or it timed out.
- SKIPPED: the run lacked something in `needs`.
- NOT REACHABLE: only in runs with a stand-in model. The instructions the app gives the model have no way to
  express the right result, so even the best reply cannot be right.

## The test run

`swift test` includes `FirstTryBenchmark`, which says every request and variant to the real app code with a fixed
list of apps and prints a table between the lines `BENCHMARK-BEGIN` and `BENCHMARK-END`. It never posts input:
each step is reported just before it would reach the desktop and is answered in its place. Model replies come
from a stand-in endpoint on 127.0.0.1 that answers with fixtures, not real model output: "ideal" is the best reply
the app's own instructions allow, and "messy" is the same reply wrapped the way models often wrap it (a code
fence, a `<think>` block, a sentence before it, or plain prose). The score never fails the test run.
Two outcomes exist only there: RIGHT DECISION (r) when the app decided the right step but the result also needs a
window these tests cannot see, and UNKNOWN STEP (?) when the app decided a kind of step the benchmark does not know
yet; such a step is listed by its description until the benchmark learns to score it.

## Model stand-in and replay

Two standard-library Python 3 scripts (3.9 or later, macOS or Linux, nothing to install) that measure the
cloud-model part of a request without the app: `model_stub.py` records the exact requests the app sends,
and `replay_openai.py` sends those recordings to a real OpenAI-compatible endpoint and times and judges
the replies.

### model_stub.py: a stand-in model that records

```sh
python3 scripts/bench/model_stub.py --port 8765 --record scripts/bench/fixtures/my-set \
  --captured-commit "$(git rev-parse --short HEAD)" --captured-os "macOS 15.5" --captured-display 1024x768
```

Then, in Airglide's Manage Models, add a profile with provider **OpenAI compatible**, endpoint
`http://127.0.0.1:8765/v1/chat/completions`, any model id and any key (for example `stub`). The Mac tools
provider works on the same path; the Messages API (`/v1/messages`) and Gemini
(`/v1beta/models/{model}:generateContent`) paths answer in their own shapes. The stub listens on
127.0.0.1 only, prints one line per call to standard error, and stops cleanly on SIGTERM or Ctrl-C.

- Replies are canned: `{"action":"done","message":"Stub reply"}` unless `--replies FILE` says otherwise
  (see `stub_replies.json` for the format: match by request text or id, content, refusal, finish reason,
  per-reply delay, HTTP error status with `Retry-After`).
- `--delay-ms` and `--chunk-ms` add simulated delays. Token counts in replies are made up. Nothing timed
  against the stub says anything about a real model.
- Streaming (`"stream": true`) is answered with chat completion chunks as server-sent events. Only the
  chat completions path streams.

**What a fixture holds** (`<request id>.<call>.json`, see the shared format): the request id (from the
`User request:` line of the instruction, matched against `say` and `variants` in `requests.json`; an
unlisted request gets a slug of its words), the call number, the provider, the path without its query
string, what `--captured-*` gave, the body size in bytes, and the exact JSON body with each inline image
replaced by `{"$image": "<file>"}` and written next to it byte for byte.

**What is never recorded or printed**: request headers (so no `Authorization`, `x-api-key` or
`x-goog-api-key` value), query strings (where a `key=` can hide), and any call whose body holds one of
those key values (it is answered but not saved). The body itself is kept as sent, including window
titles, app names and control labels, so capture only on a machine with nothing private on screen.

### replay_openai.py: replay recordings against a real endpoint

```sh
(umask 077; pbpaste > ~/.openai-key)      # once: the key from the clipboard into a private file
python3 scripts/bench/replay_openai.py --fixtures scripts/bench/fixtures/my-set \
  --models MODEL_A,MODEL_B --key-file ~/.openai-key --dry-run | head -1     # how many calls
python3 scripts/bench/replay_openai.py --fixtures scripts/bench/fixtures/my-set \
  --models MODEL_A,MODEL_B --key-file ~/.openai-key --max-requests 300 --out results.csv
```

Options: `--base-url` (default `https://api.openai.com/v1`; plain HTTP only on localhost), `--repeats`
(default 3), `--effort VALUE` (adds `"reasoning_effort": VALUE`, any value the endpoint accepts),
`--stream`, `--only id,id.call`, `--requests FILE` (default `requests.json` next to the script; a
fixture folder may also hold its own `requests.json`), `--timeout` (default 60 s without data, as the
app), `--max-requests` (default 100; a run that needs more is refused before anything is sent),
`--resume` (continue an interrupted CSV without repeating its calls), `--dry-run`.

- The key is read only from `--key-file` or `OPENAI_API_KEY`, sent only in the `Authorization` header to
  the `--base-url` host, and never printed or written. Error messages from the API are shown as type and
  message only, and withheld if they hold any part of the key.
- The body is the fixture's body with the image put back and `model` set. Nothing else changes unless
  `--effort` or `--stream` is given. Calls are made one at a time over one kept-alive connection, as the
  app's URLSession does; the time to open it is in `seconds_connect`, not in `seconds_total`.
- Every call is a row, written as soon as it ends. HTTP 429 is waited out (`Retry-After`, at most 120 s,
  three times) and the call is made again as a new row with the next `attempt` number. Nothing else is
  retried.
- The fixtures folder default skips the synthetic set; name a folder with `--fixtures` to replay it.

The CSV has the shared header
`id,call,model,effort,repeat,http_status,seconds_total,seconds_to_first_action,tokens_in,tokens_out,action,verdict,detail`
followed by `tokens_reasoning,tokens_cached,lenient_valid,stream,attempt,seconds_connect,seconds_to_first_token,finish_reason,fixture_set,host`.

- `seconds_total`: request sent to whole body received. `seconds_to_first_action`: with `--stream`, until
  the streamed text first holds one complete action that passes the app's checks; without it, the same
  as `seconds_total`. It is blank when the app would reject the reply.
- `verdict`: `invalid` when the app as it is today would reject the reply (finish reason other than
  `stop`, a refusal, not exactly one JSON action after stripping one leading code fence, an action that
  fails `Action.validated()`, or a control id that is not in the recorded list); otherwise `right` or
  `wrong` against `model_expect` for the first call of a request, or `unjudged` (no `model_expect`, a
  later call, a click by coordinates when the prompt gives control centres but no frames, or an
  expectation such as a mouse move that a planning reply cannot express). A shortcut expectation is
  always `wrong`, because a planning reply has no shortcut action. `error`: no reply to judge (HTTP
  error or no answer); `http_status` and `detail` say which.
- `lenient_valid`: whether a forgiving reader (text around the JSON, a fence anywhere, `<think>` blocks)
  would have found a valid action, so the cost of strict reading shows.
- The summary per model counts each call once, gives median and worst times, median tokens, and HTTP
  errors by status. Later repeats of the same body can be served from the provider's prompt cache
  (see `tokens_cached`), which the app's changing screenshots would not get, so the summary also gives
  the median for repeat 1 alone.

### Synthetic set

`fixtures/synthetic/` holds seven made-up calls written by `make_synthetic_fixtures.py`: instruction text
copied from the app's source, invented window and control lists, and a 64x40 grey JPEG made by the
script. Every file is marked `"synthetic": true`. Results on the synthetic set show only that the tools
work; they say nothing about any model.

## Running the built app through the list (run.sh)

`run.sh` starts the built app with `--bench`, which says each request to the real app the way a finished spoken
request reaches it, records what the app does (route, review prompt, input it posts and to which app, reply,
status, front app, new files, model calls and the time of each step) and judges it with `judge.py` into
`results.jsonl` and a table between `BENCH-BEGIN` and `BENCH-END`. The app runs on the real desktop: it opens apps,
types and clicks, quits the apps it started, and sets the clipboard for entries with a selection. Leave the Mac alone
while it runs. The terminal it starts from must have Accessibility, and Screen Recording for the model configurations.

```sh
./build.sh
scripts/bench/run.sh                                      # demo, 5 passes, hearing variants in the first pass
BENCH_CONFIGS="demo speech" BENCH_PASSES=1 BENCH_VARIANTS=none scripts/bench/run.sh   # the short run
```

Results land in `dist/bench/<configuration>/` (`observed.jsonl`, `results.jsonl`, `table.txt`, `probe.json`, the
app's output) with `dist/bench/machine.json` and `dist/bench/summary.txt`. Configurations (`BENCH_CONFIGS`):

- `demo`: no model. The words skip the microphone, the recognizer and the end-of-speech detector.
- `speech`: no model. The words reach the app through a stand-in recognizer, one partial transcript per word,
  so the app's own end-of-speech detection decides when they are a request. "End of speech" is the last partial.
- `chat`, `tools`: provider OpenAI compatible (screen context and actions on) or Mac tools, against
  `standin_model.py` on 127.0.0.1, which answers with the hand-written replies in `ideal-replies.json`. Their
  outcomes show how the app handles those replies, not how good a model is.
- `capture`: each line once as in `chat`, recording every request the app sends (screenshots included) in the
  fixture format. Only on a machine with nothing private on screen, such as a CI runner.

Other settings: `BENCH_PASSES` (demo, default 5), `BENCH_VARIANTS` (demo: first, all or none, default first),
`BENCH_MODEL_PASSES` (chat and tools, default 2), `BENCH_SPEECH_PASSES` (default 2), `BENCH_SPEECH_VARIANTS`
(default none), `BENCH_TIMEOUT` (seconds per request, default 20), `BENCH_ONLY` (ids), `BENCH_WITHOUT` (apps the
Mac cannot start, whose entries are skipped), `BENCH_SHOTS=1` (a screenshot after each request, local only),
`BENCH_APP`, `BENCH_OUT`, `BENCH_PORT`. `states.json` turns each `state` sentence into steps (keys, a local page
from `pages/`, typed text, the clipboard); `permissions.sh` records what macOS lets the app do.

On the Mac workflow, branches named `claude/mac-bench*` run the benchmark job: build, permission probe, capture,
then by default `demo speech`, one pass, each entry's own line, on macos-15, with a 25-minute limit. A manual run
(workflow_dispatch) takes `bench_os` (a JSON list such as `["macos-15","macos-26"]`), `bench_configs`,
`bench_passes`, `bench_variants` and `bench_minutes`; for example `demo chat tools speech`, 5 passes, `first` and
90 minutes for the full run.
