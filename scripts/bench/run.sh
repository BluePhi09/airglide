#!/bin/bash
# Runs the built app through a list of requests and judges what it did with each one.
#
#   scripts/bench/run.sh [list.json]
#
# Needs the built app (./build.sh) and python3. Every request runs on the real desktop: the app opens apps,
# types and clicks, so leave the Mac alone while it runs. The app is started from this shell, so it has the
# permissions this terminal has; it needs Accessibility, and the model configurations also Screen Recording.
# Results land in $BENCH_OUT (default dist/bench): machine.json, summary.txt and one folder per configuration
# with observed.jsonl, results.jsonl, probe.json and the app's output. A low score is not a failure; the script
# fails only when the app crashes or hangs.
#
# Optional environment:
#   BENCH_APP          the app binary (default dist/Airglide.app/Contents/MacOS/Airglide)
#   BENCH_OUT          results folder (default dist/bench)
#   BENCH_PASSES       passes over the list (default 5)
#   BENCH_MODEL_PASSES passes in the stand-in model configurations (default BENCH_PASSES)
#   BENCH_VARIANTS     when the hearing variants are said: first (first pass) | all | none (default first)
#   BENCH_PROVIDERS    configurations: demo (no model), chat and tools (a local stand-in model) (default demo)
#   BENCH_SPEECH       1 to also run the list through the app's end-of-speech detection, no model (default 0)
#   BENCH_SPEECH_PASSES  passes in that mode (default 3)
#   BENCH_TIMEOUT      seconds one request may take (default 20)
#   BENCH_ONLY         comma-separated request ids
#   BENCH_CAPTURE      1 to first say each line once to the stand-in model as provider "OpenAI compatible"
#                      and record every request the app sends, screenshots included, in chat-capture/fixtures.
#                      Only on a machine with nothing private on screen.
#   BENCH_SHOTS        1 to keep a screenshot after each request of the first pass (local files only)
#   BENCH_PORT         port of the stand-in model (default 8765)
#   BENCH_RUN_MINUTES  a configuration that runs longer counts as a hang (default 75)
set -uo pipefail
cd "$(dirname "$0")/../.."

list=${1:-scripts/bench/requests.json}
app=${BENCH_APP:-dist/Airglide.app/Contents/MacOS/Airglide}
out=${BENCH_OUT:-dist/bench}
passes=${BENCH_PASSES:-5}
variants=${BENCH_VARIANTS:-first}
providers=${BENCH_PROVIDERS:-demo}
timeout=${BENCH_TIMEOUT:-20}
port=${BENCH_PORT:-8765}
minutes=${BENCH_RUN_MINUTES:-75}
reports=~/Library/Logs/DiagnosticReports
status=0

[ -x "$app" ] || { echo "No app at $app. Build it with ./build.sh first."; exit 2; }
mkdir -p "$out" "$reports"
commit=${BENCH_COMMIT:-$(git rev-parse --short HEAD 2>/dev/null || echo unknown)}
os="macOS $(sw_vers -productVersion) ($(sw_vers -buildVersion))"
cpu=$(sysctl -n machdep.cpu.brand_string 2>/dev/null || uname -m)
cores=$(sysctl -n hw.ncpu)
memory=$(sysctl -n hw.memsize)
cat > "$out/machine.json" <<EOF
{"os": "$os", "cpu": "$cpu", "cores": $cores, "memory_bytes": $memory, "commit": "$commit",
 "list": "$list", "passes": $passes, "variants": "$variants", "started": "$(date -u +%Y-%m-%dT%H:%M:%SZ)"}
EOF
display=$(system_profiler SPDisplaysDataType 2>/dev/null | sed -n 's/.*Resolution: \([0-9]*\) x \([0-9]*\).*/\1x\2/p' | head -n 1)
echo "Benchmark of $commit on $os, $cpu, $cores cores, $((memory / 1073741824)) GB, display ${display:-unknown}; list $list"

extra=(--bench-states "$PWD/scripts/bench/states.json")
[ "${BENCH_SHOTS:-0}" = 1 ] && extra+=(--bench-shots)
[ -n "${BENCH_ONLY:-}" ] && extra+=(--bench-only "$BENCH_ONLY")

# Runs one configuration: name, provider, passes, hearing variants, then extra app options.
run() {
    local name=$1 provider=$2 count=$3 said=$4
    shift 4
    local dir=$out/$name stub=""
    rm -rf "$dir"
    mkdir -p "$dir"
    echo "::group::Benchmark: $name"
    if [ "$provider" != demo ]; then
        local record=()
        [ "$name" = chat-capture ] && record=(--record "$dir/fixtures")
        python3 scripts/bench/standin_model.py --port "$port" --current "$dir/current.json" \
            --replies scripts/bench/ideal-replies.json --captured-commit "$commit" --captured-os "$os" \
            --captured-display "${display:-unknown}" ${record[@]+"${record[@]}"} 2> "$dir/standin.log" &
        stub=$!
        for _ in $(seq 50); do
            nc -z 127.0.0.1 "$port" 2>/dev/null && break
            sleep 0.1
        done
    fi
    local marker
    marker=$(mktemp)
    "$app" --bench "$list" --bench-out "$dir" --bench-provider "$provider" --bench-passes "$count" \
        --bench-variants "$said" --bench-timeout "$timeout" \
        --bench-endpoint "http://127.0.0.1:$port/v1/chat/completions" "${extra[@]}" "$@" \
        > "$dir/app.out" 2> "$dir/app.err" &
    local pid=$! started=$SECONDS code
    while kill -0 "$pid" 2>/dev/null; do
        if [ $((SECONDS - started)) -gt $((minutes * 60)) ]; then
            echo "The app hung: still running after $minutes minutes."
            kill "$pid"
            sleep 2
            kill -9 "$pid" 2>/dev/null
            status=1
            break
        fi
        sleep 2
    done
    wait "$pid"
    code=$?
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
    echo "--- app output (last lines)"
    tail -n 25 "$dir/app.err"
    echo "::endgroup::"
    if [ -s "$dir/observed.jsonl" ]; then
        python3 scripts/bench/judge.py "$list" "$dir" --label "$os $commit $name" | tee "$dir/table.txt"
    fi
}

if [ "${BENCH_CAPTURE:-0}" = 1 ]; then
    run chat-capture chat 1 none --bench-ignore-needs
fi
for provider in $providers; do
    count=$passes
    [ "$provider" != demo ] && count=${BENCH_MODEL_PASSES:-$passes}
    run "$provider-text" "$provider" "$count" "$variants"
done
if [ "${BENCH_SPEECH:-0}" = 1 ]; then
    run demo-speech demo "${BENCH_SPEECH_PASSES:-3}" "$variants" --bench-speech
fi

results=$(ls "$out"/*/results.jsonl 2>/dev/null)
if [ -n "$results" ]; then
    python3 scripts/bench/judge.py summary $results > "$out/summary.txt"
    echo "BENCH-BEGIN"
    cat "$out/summary.txt"
    echo "BENCH-END"
fi
exit $status
