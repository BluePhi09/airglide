#!/bin/bash
# Runs the built app through a list of requests and judges what it did with each one.
#
#   scripts/bench/run.sh [list.json]
#
# Needs the built app (./build.sh) and python3. Every request runs on the real desktop: the app opens apps,
# types and clicks, so leave the Mac alone while it runs. The app is started from this shell, so it has the
# permissions this terminal has; it needs Accessibility, and the model configurations also Screen Recording.
# Results land in $BENCH_OUT (default dist/bench): machine.json, summary.txt and one folder per configuration
# with observed.jsonl, results.jsonl, table.txt, probe.json and the app's output. One line per request is printed
# as it finishes. A low score is not a failure; the script fails only when the app crashes or hangs.
#
# Optional environment:
#   BENCH_CONFIGS      what to run, in order (default demo):
#                        demo     the offline preview, no model
#                        chat     provider "OpenAI compatible" with screen context and actions, against a local
#                                 stand-in model that answers with hand-written ideal replies
#                        tools    provider "Mac tools" against the same stand-in
#                        speech   the offline preview, with the words fed through the app's end-of-speech detection
#                        capture  each line said once as in chat, recording every request the app sends,
#                                 screenshots included, in capture/fixtures. Only on a machine with nothing
#                                 private on screen.
#   BENCH_APP          the app binary (default dist/Airglide.app/Contents/MacOS/Airglide)
#   BENCH_OUT          results folder (default dist/bench)
#   BENCH_PASSES       passes over the list in demo (default 5)
#   BENCH_VARIANTS     when demo says the hearing variants: first (first pass) | all | none (default first)
#   BENCH_MODEL_PASSES passes in chat and tools (default 2); they say no variants
#   BENCH_SPEECH_PASSES passes in speech (default 2)
#   BENCH_SPEECH_VARIANTS when speech says the hearing variants: first | all | none (default none)
#   BENCH_TIMEOUT      seconds one request may take (default 20)
#   BENCH_ONLY         comma-separated request ids
#   BENCH_WITHOUT      comma-separated apps this Mac cannot run; entries that set them up are skipped
#   BENCH_SHOTS        1 to keep a screenshot after each request of the first pass (local files only)
#   BENCH_PORT         port of the stand-in model (default 8765)
set -uo pipefail
cd "$(dirname "$0")/../.."

list=${1:-scripts/bench/requests.json}
app=${BENCH_APP:-dist/Airglide.app/Contents/MacOS/Airglide}
out=${BENCH_OUT:-dist/bench}
timeout=${BENCH_TIMEOUT:-20}
port=${BENCH_PORT:-8765}
reports=~/Library/Logs/DiagnosticReports
status=0

[ -x "$app" ] || { echo "No app at $app. Build it with ./build.sh first."; exit 2; }
mkdir -p "$out" "$reports"
commit=${BENCH_COMMIT:-$(git rev-parse --short HEAD 2>/dev/null || echo unknown)}
os="macOS $(sw_vers -productVersion) ($(sw_vers -buildVersion))"
cpu=$(sysctl -n machdep.cpu.brand_string 2>/dev/null || uname -m)
cores=$(sysctl -n hw.ncpu)
memory=$(sysctl -n hw.memsize)
display=$(system_profiler SPDisplaysDataType 2>/dev/null | sed -n 's/.*Resolution: \([0-9]*\) x \([0-9]*\).*/\1x\2/p' | head -n 1)
cat > "$out/machine.json" <<EOF
{"os": "$os", "cpu": "$cpu", "cores": $cores, "memory_bytes": $memory, "display": "${display:-unknown}",
 "commit": "$commit", "list": "$list", "started": "$(date -u +%Y-%m-%dT%H:%M:%SZ)"}
EOF
echo "Benchmark of $commit on $os, $cpu, $cores cores, $((memory / 1073741824)) GB, display ${display:-unknown}"

common=(--bench "$list" --bench-timeout "$timeout" --bench-states "$PWD/scripts/bench/states.json"
        --bench-endpoint "http://127.0.0.1:$port/v1/chat/completions")
[ "${BENCH_SHOTS:-0}" = 1 ] && common+=(--bench-shots)
[ -n "${BENCH_ONLY:-}" ] && common+=(--bench-only "$BENCH_ONLY")
[ -n "${BENCH_WITHOUT:-}" ] && common+=(--bench-without "$BENCH_WITHOUT")

# Runs one configuration: its name, then the app options. The app writes one line per request; when it stops
# answering it records the request it was on and quits, and the run goes on from the next request.
run() {
    local name=$1
    shift
    local dir=$out/$name stub="" provider=demo
    case " $* " in *" --bench-provider chat "*) provider=chat ;; *" --bench-provider tools "*) provider=tools ;; esac
    rm -rf "$dir"
    mkdir -p "$dir"
    echo "::group::Benchmark: $name"
    if [ "$provider" != demo ]; then
        local record=()
        [ "$name" = capture ] && record=(--record "$dir/fixtures")
        python3 scripts/bench/standin_model.py --port "$port" --current "$dir/current.json" \
            --replies scripts/bench/ideal-replies.json --captured-commit "$commit" --captured-os "$os" \
            --captured-display "${display:-unknown}" ${record[@]+"${record[@]}"} 2> "$dir/standin.log" &
        stub=$!
        for _ in $(seq 50); do
            nc -z 127.0.0.1 "$port" 2>/dev/null && break
            sleep 0.1
        done
    fi
    local marker start=0 code=0 launches=0
    marker=$(mktemp)
    while [ $launches -lt 12 ]; do
        launches=$((launches + 1))
        "$app" "${common[@]}" --bench-out "$dir" --bench-start "$start" "$@" \
            > "$dir/app.out" 2> >(tee -a "$dir/app.err" >&2)
        code=$?
        [ "$code" = 3 ] || break
        status=1
        start=$(wc -l < "$dir/observed.jsonl" | tr -d ' ')
        echo "The app stopped answering; going on from request $((start + 1))."
    done
    [ -n "$stub" ] && kill "$stub" 2>/dev/null
    if [ "$code" != 0 ]; then
        echo "The app exited with status $code."
        status=1
    fi
    local found
    found=$(find "$reports" -newer "$marker" -name 'Airglide*' 2>/dev/null)
    rm -f "$marker"
    if [ -n "$found" ]; then
        echo "New crash reports: $found"
        cp $found "$dir/" 2>/dev/null
        status=1
    fi
    echo "::endgroup::"
    if [ -s "$dir/observed.jsonl" ]; then
        python3 scripts/bench/judge.py "$list" "$dir" --label "$os $commit $name" | tee "$dir/table.txt"
    fi
}

for config in ${BENCH_CONFIGS:-demo}; do
    case $config in
        demo) run demo --bench-provider demo --bench-passes "${BENCH_PASSES:-5}" --bench-variants "${BENCH_VARIANTS:-first}" ;;
        chat) run chat --bench-provider chat --bench-passes "${BENCH_MODEL_PASSES:-2}" --bench-variants none ;;
        tools) run tools --bench-provider tools --bench-passes "${BENCH_MODEL_PASSES:-2}" --bench-variants none ;;
        speech) run speech --bench-provider demo --bench-passes "${BENCH_SPEECH_PASSES:-2}" \
                    --bench-variants "${BENCH_SPEECH_VARIANTS:-none}" --bench-speech ;;
        capture) run capture --bench-provider chat --bench-passes 1 --bench-variants none --bench-ignore-needs ;;
        *) echo "Unknown configuration: $config"; status=2 ;;
    esac
done

results=$(ls "$out"/*/results.jsonl 2>/dev/null)
if [ -n "$results" ]; then
    python3 scripts/bench/judge.py summary $results > "$out/summary.txt"
    echo "BENCH-BEGIN"
    cat "$out/summary.txt"
    echo "BENCH-END"
fi
exit $status
