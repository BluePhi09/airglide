#!/bin/bash
# Records what macOS lets the built app do when it is started from this shell and when it is started with
# `open`. On a GitHub Actions macOS runner, and only there, it then tries to grant the missing permissions the
# way UI-test jobs do on such throwaway machines, and records again.
#
#   scripts/bench/permissions.sh [output folder]
set -uo pipefail
cd "$(dirname "$0")/../.."

app=$PWD/dist/Airglide.app
binary=$app/Contents/MacOS/Airglide
out=${1:-dist/bench/permissions}
mkdir -p "$out"
out=$(cd "$out" && pwd)

# Starts the app in probe mode, from the shell or with open, and waits up to a minute for it to finish.
probe() {
    local name=$1 how=$2 pid
    local dir=$out/$name
    mkdir -p "$dir"
    if [ "$how" = shell ]; then
        "$binary" --bench-probe --bench-out "$dir" --bench-shots > "$dir/app.out" 2> "$dir/app.err" &
        pid=$!
    else
        open -W -n --stdout "$dir/app.out" --stderr "$dir/app.err" "$app" --args \
            --bench-probe --bench-out "$dir" --bench-shots &
        pid=$!
    fi
    for _ in $(seq 60); do
        kill -0 "$pid" 2>/dev/null || break
        sleep 1
    done
    if kill -0 "$pid" 2>/dev/null; then
        echo "$name: the probe did not finish in a minute"
        pkill -f "Airglide.app/Contents/MacOS/Airglide --bench-probe"
        kill "$pid" 2>/dev/null
    fi
    wait "$pid" 2>/dev/null
    echo "=== $name (started from $how)"
    cat "$dir/probe.json" 2>/dev/null || { echo "no probe.json"; tail -n 20 "$dir/app.err"; }
    echo
}

probe shell-before shell

if [ "${GITHUB_ACTIONS:-}" != true ] || [ "${CI:-}" != true ]; then
    probe open-before open
    echo "Not a GitHub Actions runner: nothing granted."
    exit 0
fi

# The first screen capture shows an alert that would stay in front of every request; answer it as a person would.
swiftc -O -o "$out/allow" scripts/bench/allow-capture-alert.swift && "$out/allow" 15
rm -f "$out/allow"
probe open-before open

bundle=$(defaults read "$app/Contents/Info" CFBundleIdentifier)
system_db="/Library/Application Support/com.apple.TCC/TCC.db"
user_db="$HOME/Library/Application Support/com.apple.TCC/TCC.db"
echo "::group::TCC databases"
echo "SIP: $(csrutil status 2>&1)"
ls -l "$system_db" "$user_db" 2>&1
echo "--- system access table"
sudo sqlite3 "$system_db" '.schema access' 2>&1
echo "--- runner entries in the system database"
sudo sqlite3 "$system_db" "SELECT service, client, client_type, auth_value FROM access ORDER BY client" 2>&1 | head -n 80
echo "--- runner entries in the user database"
sqlite3 "$user_db" "SELECT service, client, client_type, auth_value, indirect_object_identifier FROM access ORDER BY client" 2>&1 | head -n 80
echo "::endgroup::"

requirement=$(codesign -d -r- "$app" 2>&1 | sed -n 's/^designated => //p')
csreq=NULL
if [ -n "$requirement" ] && echo "$requirement" | csreq -r- -b "$out/csreq.bin" 2>/dev/null; then
    csreq="X'$(xxd -p "$out/csreq.bin" | tr -d '\n')'"
fi
echo "Designated requirement: ${requirement:-none}"

# One row per service: allowed (2), set by the system (4), for the app's bundle identifier (client type 0).
grant() {
    local where=$1 service=$2 object=${3:-UNUSED} db=$user_db run=""
    [ "$where" = system ] && db=$system_db && run=sudo
    local sql="INSERT OR REPLACE INTO access (service, client, client_type, auth_value, auth_reason, auth_version, csreq, indirect_object_identifier, flags) VALUES ('$service', '$bundle', 0, 2, 4, 1, $csreq, '$object', 0);"
    local result
    result=$($run sqlite3 "$db" "$sql" 2>&1) && result=ok
    echo "grant $service ${object/UNUSED/} in the $where database: $result"
}
for service in kTCCServiceAccessibility kTCCServiceScreenCapture kTCCServicePostEvent kTCCServiceListenEvent \
               kTCCServiceMicrophone kTCCServiceSpeechRecognition; do
    grant system "$service"
    grant user "$service"
done
for target in com.apple.finder com.apple.systemevents com.apple.Safari com.apple.TextEdit; do
    grant user kTCCServiceAppleEvents "$target"
done
sudo pkill -9 tccd 2>/dev/null
pkill -9 tccd 2>/dev/null
sleep 3

probe shell-after shell
probe open-after open
