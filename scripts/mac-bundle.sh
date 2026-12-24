#!/bin/bash
# Wraps a build folder of src/Flora.Mac into Flora.app and signs it (scripts/mac-app.sh, development):
#   scripts/mac-bundle.sh <build dir> <Flora.app> <version> <icon tool dir> [dotnet root]
# Or only writes the bundle's Info.plist and Flora.icns into a folder, for Velopack to build the
# release's app from (scripts/package-mac.sh):
#   scripts/mac-bundle.sh --meta <folder> <version> <icon tool dir>
# <icon tool dir>: a framework-dependent build that draws the icon (`dotnet Flora.dll --export-iconset`).
# [dotnet root]: for a development build, which carries no .NET of its own; leave it out for a
# self-contained publish. Signed with FLORA_SIGN_IDENTITY, else "Flora Release" or "Flora Dev" when
# the keychain has it, else ad hoc.
set -euo pipefail
meta=""
if [[ "$1" == "--meta" ]]; then
  meta="$2"; version="$3"; icon_tool="$4"; dotnet_root=""
  mkdir -p "$meta"
  plist="$meta/Info.plist"; icns="$meta/Flora.icns"
else
  src="$1"; app="$2"; version="$3"; icon_tool="$4"; dotnet_root="${5:-}"
  mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
  rsync -a --delete "$src/" "$app/Contents/MacOS/"
  plist="$app/Contents/Info.plist"; icns="$app/Contents/Resources/Flora.icns"
fi

# The app icon, rendered by the app itself (Icons.Mark from assets/icon.png).
iconset_tmp=""
cleanup() {
  if [[ -n "$iconset_tmp" ]]; then rm -rf "$iconset_tmp"; fi
}
trap cleanup EXIT

xml_escape() {
  local s="$1"
  s="${s//&/&amp;}"
  s="${s//</&lt;}"
  s="${s//>/&gt;}"
  s="${s//\"/&quot;}"
  s="${s//\'/&apos;}"
  printf '%s' "$s"
}

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
icons_cs="$repo_root/src/Flora.Mac/Icons.cs"
icon_png="$repo_root/assets/icon.png"
if [[ ! -f "$icns" || "$icons_cs" -nt "$icns" || "$icon_png" -nt "$icns" ]]; then
  iconset_tmp="$(mktemp -d)"
  set="$iconset_tmp/Flora.iconset"
  dotnet "$icon_tool/Flora.dll" --export-iconset "$set" >/dev/null
  iconutil -c icns -o "$icns" "$set"
fi

# A development build finds .NET through LSEnvironment, however it is started (a script, Finder,
# the login items, the system reopening it after a permission change).
version_xml="$(xml_escape "$version")"
env_entry=""
if [[ -n "$dotnet_root" ]]; then
  dotnet_root_xml="$(xml_escape "$dotnet_root")"
  env_entry="<key>LSEnvironment</key><dict><key>DOTNET_ROOT</key><string>$dotnet_root_xml</string></dict>"
fi

cat > "$plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>app.echonote.desktop</string>
  <key>CFBundleName</key><string>拾声 · EchoNote</string>
  <key>CFBundleDisplayName</key><string>拾声 · EchoNote</string>
  <key>CFBundleExecutable</key><string>Flora</string>
  <key>CFBundleIconFile</key><string>Flora</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version_xml</string>
  <key>CFBundleVersion</key><string>$version_xml</string>
  <key>LSMinimumSystemVersion</key><string>14.2</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.productivity</string>
  <key>NSHighResolutionCapable</key><true/>
  $env_entry
  <key>NSAudioCaptureUsageDescription</key><string>拾声收听会议软件和视频里对方的声音，实时生成字幕和纪要。声音在本机识别，不会上传录音。</string>
  <key>NSMicrophoneUsageDescription</key><string>拾声收听你和会议室里的人说话，实时生成字幕和纪要。声音在本机识别，不会上传录音。</string>
</dict></plist>
PLIST
[[ -n "$meta" ]] && exit 0

# A fixed signature: macOS keeps the app's permissions (microphone, system audio, input monitoring,
# screen recording) for as long as the certificate stays the same, from build to build and version
# to version. Ad hoc changes with every build and is asked again.
identity="${FLORA_SIGN_IDENTITY:-}"
# The release certificate first when this Mac has it: the development copy and an installed release
# then share one set of permissions (macOS keys them to the bundle ID and the signature; with two
# certificates each copy's grant shows as on in System Settings but refuses the other).
if [[ -z "$identity" ]]; then
  for name in "Flora Release" "Flora Dev"; do
    if security find-certificate -c "$name" >/dev/null 2>&1; then identity="$name"; break; fi
  done
fi
keychain_args=()
[[ -n "${FLORA_SIGN_KEYCHAIN:-}" ]] && keychain_args=(--keychain "$FLORA_SIGN_KEYCHAIN")
codesign --force --deep "${keychain_args[@]+"${keychain_args[@]}"}" --sign "${identity:--}" "$app"
codesign --verify --deep "$app"
echo "signed $app (${identity:-ad hoc})"
