#!/bin/bash
# Packages 拾声 for macOS with Velopack, as the Windows app is: for each architecture a self-contained
# Flora.app (no .NET to install) that updates itself from the GitHub releases.
#   artifacts/Flora-mac-arm64.dmg, Flora-mac-x64.dmg   what people download: the app and an
#                                                      Applications shortcut
#   artifacts/mac-releases/                            the update feed (releases.osx-<arch>.json)
#                                                      and full packages the installed apps fetch
# Usage: scripts/package-mac.sh [version] [arm64|x64 ...]
# FLORA_RELEASE_NOTES=<file>: the notes the 发现新版本 box shows. Needs vpk (dotnet tool install -g
# vpk --version 1.2.161, the Velopack package's version). Signed with FLORA_SIGN_IDENTITY, else
# "Flora Release" when the keychain has it (the release's fixed certificate: an update keeps the
# permissions people granted), else "Flora Dev". Not notarized (no Apple Developer ID): the first open
# goes through System Settings › Privacy & Security › Open Anyway, as README says; updates the app
# downloads itself aren't quarantined and open without asking.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
csproj_version="$(sed -n 's:.*<Version[^>]*>\([^<]*\)</Version>.*:\1:p' "$root/src/Flora.Mac/Flora.Mac.csproj" | head -n 1)"
props_version="$(sed -n 's:.*<Version[^>]*>\([^<]*\)</Version>.*:\1:p' "$root/Directory.Build.props" | head -n 1)"
version="${1:-${csproj_version:-$props_version}}"
shift || true
arches=("$@")
[[ ${#arches[@]} -eq 0 ]] && arches=(arm64 x64)
identity="${FLORA_SIGN_IDENTITY:-}"
if [[ -z "$identity" ]]; then
  for name in "Flora Release" "Flora Dev"; do
    if security find-certificate -c "$name" >/dev/null 2>&1; then identity="$name"; break; fi
  done
fi
# FLORA_UNSIGNED=1 (the pull-request CI, which has no certificate): packaging is checked, unsigned.
sign=()
if [[ -n "$identity" ]]; then sign=(--signAppIdentity "$identity")
elif [[ -n "${FLORA_UNSIGNED:-}" ]]; then identity="nobody (unsigned)"
else echo "no signing certificate: run scripts/mac-dev-cert.sh, or set FLORA_SIGN_IDENTITY" >&2; exit 1
fi
vpk="$(command -v vpk || echo "$HOME/.dotnet/tools/vpk")"

# Under a .noindex folder: Spotlight skips it, so these copies never show up in Launchpad.
work="$root/artifacts/mac-build.noindex"
rm -rf "$work"
mkdir -p "$work" "$root/artifacts/mac-releases"

# A framework-dependent build draws the icon (it runs on this Mac whatever the target); Info.plist
# carries the permission texts and the bundle ID.
dotnet build "$root/src/Flora.Mac" -c Release -p:Version="$version" -v q --nologo >/dev/null
"$root/scripts/mac-bundle.sh" --meta "$work/meta" "$version" "$root/src/Flora.Mac/bin/Release/net8.0"

notes=()
[[ -n "${FLORA_RELEASE_NOTES:-}" ]] && notes=(--releaseNotes "$FLORA_RELEASE_NOTES")

for arch in "${arches[@]}"; do
  pub="$work/publish/$arch"
  # One file: the managed assemblies, deps.json and the translations inside the Flora executable, the
  # native libraries beside it. Contents/MacOS then holds only Mach-O code, whose signatures live in
  # the files themselves; anything else there is signed through extended attributes, which an update
  # package (a zip) doesn't carry, and the updated app's signature would no longer verify.
  dotnet publish "$root/src/Flora.Mac" -c Release -r "osx-$arch" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
    -p:Version="$version" -p:DebugType=none -o "$pub" -v q --nologo >/dev/null
  for f in "$pub"/*; do
    file -b "$f" | grep -q '^Mach-O' || { echo "not Mach-O, can't go in Contents/MacOS: $f" >&2; exit 1; }
  done
  out="$work/vpk/$arch"
  # The title names the bundle: Flora.app, as installed by earlier versions (Finder shows 拾声 from Info.plist).
  "$vpk" pack --packId Flora.App --packVersion "$version" --packDir "$pub" --mainExe Flora \
    --packTitle Flora --packAuthors MikeKen-Ken --icon "$work/meta/Flora.icns" --plist "$work/meta/Info.plist" \
    --channel "osx-$arch" --runtime "osx-$arch" "${sign[@]+"${sign[@]}"}" --delta none \
    "${notes[@]+"${notes[@]}"}" --outputDir "$out" >"$work/vpk-$arch.log" 2>&1 || { cat "$work/vpk-$arch.log"; exit 1; }
  # The update feed and package; the .pkg installer and portable zip aren't published (the dmg is).
  cp "$out/releases.osx-$arch.json" "$out/Flora.App-$version-osx-$arch-full.nupkg" "$root/artifacts/mac-releases/"

  stage="$work/dmg/$arch"
  mkdir -p "$stage"
  ditto -x -k "$out/Flora.App-osx-$arch-Portable.zip" "$stage"
  [[ -d "$stage/Flora.app" ]] || { echo "no Flora.app in the portable zip" >&2; ls "$stage" >&2; exit 1; }
  [[ ${#sign[@]} -eq 0 ]] || codesign --verify --deep --strict "$stage/Flora.app"
  ln -s /Applications "$stage/Applications"
  dmg="$root/artifacts/Flora-mac-$arch.dmg"
  rm -f "$dmg"
  hdiutil create -quiet -volname "拾声 $version" -srcfolder "$stage" -fs HFS+ -format UDZO "$dmg"
  echo "built $dmg ($(du -h "$dmg" | cut -f1)), signed by $identity"
done
ls "$root/artifacts/mac-releases"
