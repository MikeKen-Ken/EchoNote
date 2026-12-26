#!/bin/bash
# Runs flora-cli on a Mac inside a minimal app bundle, so macOS asks for System Audio Recording and
# Microphone permission in the CLI's own name and remembers it. Run from a plain terminal, the
# terminal app is asked instead; hosts that cannot show the prompt (IDE terminals, agents) hang
# ~90 s and capture nothing. Same arguments as flora-cli:
#   scripts/mac-cli.sh loopback clip.m4a
# Signed with "Flora Dev" (scripts/mac-dev-cert.sh makes it, once) so macOS keeps the permissions
# across rebuilds; FLORA_SIGN_IDENTITY=<codesign identity> picks another; without either, ad-hoc
# signing is asked again whenever the build changes.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet build "$root/tools/Flora.Cli" -p:FloraPlatform=mac -v q --nologo >/dev/null
out="$root/tools/Flora.Cli/bin/Debug/net8.0"
app="$root/artifacts/mac-cli/Flora CLI.app"
mkdir -p "$app/Contents/MacOS"
rsync -a --delete "$out/" "$app/Contents/MacOS/"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>app.echonote.desktop.cli</string>
  <key>CFBundleName</key><string>Flora CLI</string>
  <key>CFBundleExecutable</key><string>flora-cli</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>LSMinimumSystemVersion</key><string>14.2</string>
  <key>LSUIElement</key><true/>
  <key>NSAudioCaptureUsageDescription</key><string>flora-cli listens to what this Mac plays, to check the live subtitles.</string>
  <key>NSMicrophoneUsageDescription</key><string>flora-cli listens to the microphone, to check the live subtitles.</string>
</dict></plist>
PLIST
# Signed by "Flora Dev" when the keychain has it (a stable signature: macOS keeps the permissions
# across rebuilds), else ad hoc (asked again after every build).
identity="${FLORA_SIGN_IDENTITY:-}"
if [[ -z "$identity" ]] && security find-certificate -c "Flora Dev" >/dev/null 2>&1; then identity="Flora Dev"; fi
codesign --force --deep --sign "${identity:--}" "$app"

log="$(mktemp -t flora-cli)"
follower=""
cleanup() {
  if [[ -n "$follower" ]]; then kill "$follower" 2>/dev/null || true; fi
  rm -f "$log"
}
trap cleanup EXIT
envs=()
while IFS='=' read -r name value; do
  [[ "$name" == FLORA_* || "$name" == DOTNET_ROOT ]] && envs+=(--env "$name=$value")
done < <(env)
open -W -n --stdout "$log" --stderr "$log" ${envs[@]+"${envs[@]}"} "$app" --args "$@" &
opener=$!
tail -n +1 -f "$log" &
follower=$!
disown "$follower"
status=0
wait "$opener" || status=$?
sleep 0.5
exit "$status"
