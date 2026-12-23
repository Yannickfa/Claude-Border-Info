#!/bin/bash
# Baut dist/ClaudeBorderInfo-mac.zip. Braucht nur die Xcode-Befehlszeilenwerkzeuge (xcode-select --install).
set -euo pipefail
cd "$(dirname "$0")/.."
# Eine Version fuer Windows und Mac. VERSION=... nur zum Testen
version=${VERSION:-$(sed -n 's/^\[assembly: AssemblyInformationalVersion("\([0-9A-Za-z.-]*\)").*/\1/p' ClaudeRand.cs)}
out=${OUT:-dist}
test -n "$version"
app="$out/Claude Border Info.app"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"

for arch in arm64 x86_64; do
    xcrun swiftc -O -swift-version 5 -parse-as-library -module-name BorderInfo -target "$arch-apple-macos12.0" \
        mac/BorderInfo.swift -o "$tmp/$arch"
done
lipo -create "$tmp/arm64" "$tmp/x86_64" -output "$app/Contents/MacOS/ClaudeBorderInfo"
strip -x "$app/Contents/MacOS/ClaudeBorderInfo"

mkdir "$tmp/icon.iconset"
for s in 16 32 128 256 512; do
    sips -z $s $s mac/icon.png --out "$tmp/icon.iconset/icon_${s}x${s}.png" > /dev/null
    sips -z $((s * 2)) $((s * 2)) mac/icon.png --out "$tmp/icon.iconset/icon_${s}x${s}@2x.png" > /dev/null
done
iconutil -c icns "$tmp/icon.iconset" -o "$app/Contents/Resources/icon.icns"

cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
    <key>CFBundleIdentifier</key><string>io.github.yannickfa.claude-border-info</string>
    <key>CFBundleName</key><string>Claude Border Info</string>
    <key>CFBundleDisplayName</key><string>Claude Border Info</string>
    <key>CFBundleExecutable</key><string>ClaudeBorderInfo</string>
    <key>CFBundleIconFile</key><string>icon</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleShortVersionString</key><string>$version</string>
    <key>CFBundleVersion</key><string>${version%%-*}</string>
    <key>LSMinimumSystemVersion</key><string>12.0</string>
    <key>LSUIElement</key><true/>
    <key>NSHighResolutionCapable</key><true/>
</dict></plist>
EOF
plutil -lint "$app/Contents/Info.plist"

# Ad hoc: ohne Apple-Developer-Konto, aber Apple Silicon startet nichts ganz ohne Signatur
codesign --force --sign - "$app"
rm -f "$out/ClaudeBorderInfo-mac.zip"
ditto -c -k --keepParent "$app" "$out/ClaudeBorderInfo-mac.zip"
ls -l "$out/ClaudeBorderInfo-mac.zip"
