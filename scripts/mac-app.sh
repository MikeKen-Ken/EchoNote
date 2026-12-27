#!/bin/bash
# Builds 拾声 for macOS as an app bundle and starts it: artifacts/mac-app/Flora Dev.app (named apart
# from an installed Flora.app in Launchpad and Spotlight; same bundle ID, so the same permissions).
# Permissions (System Audio Recording, Microphone) need a bundle: macOS asks in the app's name and
# remembers the answer for its signature. Arguments go to the app:
#   scripts/mac-app.sh                       # build and start
#   scripts/mac-app.sh --show setup          # open the first-run setup
#   scripts/mac-app.sh --show settings       # open the settings
#   scripts/mac-app.sh --background --say "Hi"   # 同声传译's voice says it (--into-room: into BlackHole)
#   scripts/mac-app.sh --feed talk.m4a       # listen to a file instead of the Mac
#   FLORA_NO_RUN=1 scripts/mac-app.sh        # build only
# Signed with "Flora Release" when this Mac has the release certificate (then it shares its permissions
# with an installed release), else "Flora Dev" (scripts/mac-dev-cert.sh makes it, once), so macOS keeps
# the permissions across rebuilds; FLORA_SIGN_IDENTITY=<codesign identity> picks another; without any,
# ad-hoc signing is asked again whenever the build changes. FLORA_CONFIG=Release for a release build.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
config="${FLORA_CONFIG:-Debug}"
dotnet build "$root/src/Flora.Mac" -c "$config" -v q --nologo >/dev/null
out="$root/src/Flora.Mac/bin/$config/net8.0"
csproj_version="$(sed -n 's:.*<Version[^>]*>\([^<]*\)</Version>.*:\1:p' "$root/src/Flora.Mac/Flora.Mac.csproj" | head -n 1)"
props_version="$(sed -n 's:.*<Version[^>]*>\([^<]*\)</Version>.*:\1:p' "$root/Directory.Build.props" | head -n 1)"
version="${csproj_version:-$props_version}"
app="$root/artifacts/mac-app/Flora Dev.app"
# The development copy used to be Flora.app, which looked just like the installed one.
old="$root/artifacts/mac-app/Flora.app"
if [[ -d "$old" ]]; then
  /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -u "$old" 2>/dev/null || true
  rm -rf "$old"
fi
# A development build carries no .NET of its own: the app is told where it is.
"$root/scripts/mac-bundle.sh" "$out" "$app" "$version" "$out" "${DOTNET_ROOT:-$HOME/.dotnet}" >/dev/null
# LaunchServices caches Info.plist: tell it about the new one (its LSEnvironment).
/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f "$app" 2>/dev/null || true
echo "built $app"
[[ -n "${FLORA_NO_RUN:-}" ]] && exit 0

# One copy at a time, the installed one included: both use the same data folder and microphone routing.
pkill -f '\.app/Contents/MacOS/Flora( |$)' 2>/dev/null && sleep 1 || true
open -n "$app" --args "$@"
echo "log: $HOME/Library/Application Support/Flora/Local/debug.log"
