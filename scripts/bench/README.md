# Benchmark kit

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

### Synthetic set

`fixtures/synthetic/` holds seven made-up calls written by `make_synthetic_fixtures.py`: instruction text
copied from the app's source, invented window and control lists, and a 64x40 grey JPEG made by the
script. Every file is marked `"synthetic": true`. Results on the synthetic set show only that the tools
work; they say nothing about any model.
