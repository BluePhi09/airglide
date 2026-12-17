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
