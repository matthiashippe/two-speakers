#!/bin/zsh
# Builds "Two Speakers.app" and a zip for handing over.
#   ./build.sh            release build, signed with the first Developer ID (else Apple Development, else ad hoc)
#   ./build.sh snapshots  renders every screen in German and English to build/snapshots and refreshes the app icon
# Notarizes when NOTARY_KEY_ID, NOTARY_ISSUER_ID and NOTARY_KEY_PATH (an App Store Connect API key) are set.
set -euo pipefail
cd "$(dirname "$0")"

mode=${1:-release}
config=release; [[ $mode == snapshots ]] && config=debug
swift build -c $config

app="build/Two Speakers.app"
rm -rf build && mkdir -p "$app/Contents/MacOS"
cp .build/$config/TwoSpeakers "$app/Contents/MacOS/"
cp -R Resources/ "$app/Contents/Resources/"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Two Speakers</string>
  <key>CFBundleDisplayName</key><string>Two Speakers</string>
  <key>CFBundleIdentifier</key><string>eu.hippe.twospeakers</string>
  <key>CFBundleExecutable</key><string>TwoSpeakers</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundleDevelopmentRegion</key><string>en</string>
  <key>CFBundleLocalizations</key><array><string>en</string><string>de</string></array>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>CFBundleVersion</key><string>2</string>
  <key>LSMinimumSystemVersion</key><string>14.2</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.music</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSMicrophoneUsageDescription</key><string>To sync, the app briefly listens for when the sound comes out of each speaker.</string>
  <key>NSAudioCaptureUsageDescription</key><string>The app plays your Mac's sound on both speakers.</string>
</dict>
</plist>
PLIST

if [[ $mode == snapshots ]]; then
  codesign --force --sign - "$app"
  # Launched through LaunchServices the app is active, so buttons render in the accent color; blue is the macOS default.
  for locale in de_DE en_US; do
    lang=${locale%_*}
    open -W -n "$app" --args -AppleLanguages "($lang)" -AppleLocale $locale -AppleAccentColor 4 \
      -AppleHighlightColor "0.698039 0.843137 1.000000 Blue" --snapshots "$PWD/build/snapshots/$lang"
  done
  iconset=build/AppIcon.iconset && mkdir -p $iconset
  for size in 16 32 128 256 512; do
    sips -z $size $size build/snapshots/de/icon-1024.png --out $iconset/icon_${size}x${size}.png >/dev/null
    sips -z $((size * 2)) $((size * 2)) build/snapshots/de/icon-1024.png --out $iconset/icon_${size}x${size}@2x.png >/dev/null
  done
  iconutil -c icns $iconset -o Resources/AppIcon.icns
  echo "Done: build/snapshots"
  exit
fi

# A real signing identity keeps the microphone and audio permissions across rebuilds; ad hoc as fallback.
identities=$(security find-identity -v -p codesigning)
identity=$(awk -F'"' '/Developer ID Application/ {print $2; exit}' <<<"$identities")
[[ -z $identity ]] && identity=$(awk -F'"' '/Apple Development/ {print $2; exit}' <<<"$identities")
codesign --force --options runtime --timestamp --entitlements TwoSpeakers.entitlements --sign "${identity:--}" "$app"

zip="build/Two Speakers.zip"
ditto -c -k --keepParent "$app" "$zip"
if [[ $identity == "Developer ID Application"* && -n ${NOTARY_KEY_ID:-} ]]; then
  xcrun notarytool submit "$zip" --key "$NOTARY_KEY_PATH" --key-id "$NOTARY_KEY_ID" --issuer "$NOTARY_ISSUER_ID" --wait
  xcrun stapler staple "$app"
  rm "$zip" && ditto -c -k --keepParent "$app" "$zip"
fi
echo "Done: $app"
