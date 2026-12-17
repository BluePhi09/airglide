#!/bin/bash
# Checks that requests land every time, not once. Each run starts the built app afresh, typed requests go to it with
# desktop actions run without review and the request and key reports on, and each try is judged by its reply and by
# its effect in the other app:
#   demo-script          every request the README clips show, in order, three times in one session
#   demo-script-fresh    the same once more after a fresh start
#   repeats              ten tries in one session of keys sent to Safari, an app launch and a switch, the Calculator
#                        sum after a launch and Calculator keys
#   repeats-fresh-NN     try NN of each of those, the first requests after a fresh start, for NN from 01 to 10
# Fails when a request stalls, replies wrong or shows no effect, or when the app dies. Prints a table at the end.
# It quits Calculator, Safari, Preview, TextEdit, Google Chrome, Mail and any running Airglide as it goes, so run it
# where nothing is open in them.
set -uo pipefail
cd "$(dirname "$0")/.."

binary=dist/Airglide.app/Contents/MacOS/Airglide
out=${1:-dist/reliability}
reports=~/Library/Logs/DiagnosticReports
mkdir -p "$out" "$reports"
marker=$(mktemp)
status=0
started=$(date +%s)

swiftc -O -o "$out/sweep" scripts/pointer-sweep.swift || exit 1

# Chrome's first-run pages would stand between "Open Google Chrome" and its New Tab button on a Mac where it never ran.
mkdir -p ~/Library/Application\ Support/Google/Chrome
touch ~/Library/Application\ Support/Google/Chrome/First\ Run

run() {
    local name=$1 mode=$2 begun
    begun=$(date +%s)
    echo "::group::Reliability: $name"
    defaults write io.github.castor639.airglide finishedAccessSetup -bool true
    defaults write io.github.castor639.airglide automaticDesktopActions -bool true
    mkdir -p "$out/$name"
    pkill -x Airglide 2>/dev/null
    "$binary" --request-report --key-report > "$out/$name/app.log" 2>&1 &
    local pid=$!
    sleep 4
    if ! kill -0 "$pid" 2>/dev/null; then
        echo "The app did not stay up after launch."
        status=1
    else
        "$out/sweep" "$pid" "$out/$name" "$mode" || status=1
    fi
    if kill -0 "$pid" 2>/dev/null; then
        kill "$pid"
        wait "$pid" 2>/dev/null
    else
        wait "$pid"
        echo "The app exited with status $?."
        status=1
    fi
    echo "--- app output"
    grep -v 'key report:' "$out/$name/app.log" | tail -n 40
    echo "::endgroup::"
    echo "$name took $(($(date +%s) - begun)) s"
}

for app in Calculator Safari Preview TextEdit "Google Chrome" Mail; do pkill -x "$app" 2>/dev/null; done
sleep 1
run demo-script demo-script
run demo-script-fresh demo-script-fresh
run repeats repeats
for try in 01 02 03 04 05 06 07 08 09 10; do
    run "repeats-fresh-$try" "repeats-fresh-$try"
done
for app in Calculator Safari Preview TextEdit "Google Chrome"; do pkill -x "$app" 2>/dev/null; done

# One row per request and group across every run: tries, landed, unverified (the reply was right but the effect could
# not be read here), missed and not tried, with the mean and slowest seconds from Return to the request's end.
echo "Requests, typed, on this runner ($(sw_vers -productName) $(sw_vers -productVersion)):"
find "$out" -name rows.tsv | sort | xargs cat 2>/dev/null | awk -F'\t' '
    {
        key = $1 "\t" $2
        if (!(key in tries)) { order[++count] = key; tries[key] = 0 }
        if ($3 == "not tried") { skipped[key]++ } else { tries[key]++; seconds[key] += $4; if ($4 + 0 > slowest[key] + 0) slowest[key] = $4 + 0 }
        if ($3 == "landed") landed[key]++
        if ($3 == "unverified") unread[key]++
        if ($3 == "missed") missed[key]++
        if ($3 != "landed") notes[key] = notes[key] "    " $3 " in " $4 " s: " substr($5, 1, 2400) "\n"
    }
    END {
        if (count == 0) { print "No tries were recorded."; exit }
        printf "%-26s %-46s %5s %6s %10s %6s %9s %6s %5s\n", "group", "request", "tries", "landed", "unverified", "missed", "not tried", "mean s", "max s"
        for (i = 1; i <= count; i++) {
            split(order[i], part, "\t")
            k = order[i]
            printf "%-26s %-46s %5d %6d %10d %6d %9d %6.1f %5.1f\n", part[1], part[2], tries[k], landed[k], unread[k], missed[k], skipped[k], (tries[k] ? seconds[k] / tries[k] : 0), slowest[k]
        }
        for (i = 1; i <= count; i++) {
            k = order[i]
            if (k in notes) { split(k, part, "\t"); print ""; print "Not landed every time: \"" part[2] "\" (" part[1] ")"; printf "%s", notes[k] }
        }
    }'

sleep 5
found=$(find "$reports" -newer "$marker" \( -name 'Airglide*' -o -name 'sweep*' \) 2>/dev/null)
if [ -n "$found" ]; then
    echo "New crash reports:"
    for report in $found; do
        echo "=== $report"
        head -c 60000 "$report"
        cp "$report" "$out/"
    done
    status=1
else
    echo "No new crash report."
fi
echo "All runs took $(($(date +%s) - started)) s."
rm -f "$marker" "$out/sweep"
exit $status
