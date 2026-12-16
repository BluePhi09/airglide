#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
swift build -c release
bin=$(swift build -c release --show-bin-path)
app=dist/Airglide.app
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp "$bin/Airglide" "$app/Contents/MacOS/"
# -S removes the debug symbol table entries, which hold the absolute paths of the sources and
# object files, and -x removes the local symbols. Global and undefined symbols, which dyld binds
# and looks up, stay, so the executable runs as before.
strip -S -x "$app/Contents/MacOS/Airglide"
cp Airglide.plist "$app/Contents/Info.plist"
cp Airglide.icns "$app/Contents/Resources/"
codesign --force --sign "${SIGN_IDENTITY:--}" "$app"
codesign --verify --strict "$app"
ditto -c -k --keepParent "$app" dist/Airglide-Mac.zip

# The shipped binary must not contain the path of this checkout.
text=$(strings -a "$app/Contents/MacOS/Airglide")
count=$(grep -cF -e "$PWD" -e "$(pwd -P)" <<< "$text" || true)
echo "Build paths in the binary: $count"
if [ "$count" != 0 ]; then
    grep -F -e "$PWD" -e "$(pwd -P)" <<< "$text" >&2 || true
    echo "Build paths remain in the binary" >&2
    exit 1
fi
