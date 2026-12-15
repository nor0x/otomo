#!/usr/bin/env bash
# Builds the Android app packages (spec 21 §6.7, NA-10, D46) into artifacts/packages/:
#   with the release keystore: otomo-<version>-android.apk and otomo-<version>-android.aab (for Play)
#   without it:                otomo-<version>-android-debugkey.apk, signed with this machine's .NET Android debug key
# A Release build of src/Otomo.App for net11.0-android (android-arm64 and android-x64).
#
# Usage: scripts/package-android.sh [--version <V>] [--out <folder>] [-- <extra dotnet publish arguments>]
#   --version   the app's version (-p:Version; default: Directory.Build.props), which also gives the version code (D46)
#   --out       where the packages go (default: artifacts/packages)
#   e.g.        scripts/package-android.sh --version 0.2.0 -- -p:OtomoSpaPrebuiltDir=web/build
#
# Release signing reads only these environment variables (CI secrets), never files in the repository or arguments:
#   ANDROID_KEYSTORE_BASE64   the keystore (JKS or PKCS12), base64
#   ANDROID_KEYSTORE_PASSWORD its password
#   ANDROID_KEY_ALIAS         the key's alias
#   ANDROID_KEY_PASSWORD      the key's password
# All four set: the keystore is decoded into a private temporary file (0600, deleted on exit) and the passwords reach
# the build as env: references, never on a command line. None set: the debug key. Some set: the script stops.
# Needs: the .NET SDK with the maui-android workload, the Android SDK (ANDROID_HOME or ANDROID_SDK_ROOT) and JDK 21
# (JAVA_HOME), base64.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/src/Otomo.App/Otomo.App.csproj"
FRAMEWORK=net11.0-android
OUT="$ROOT/artifacts/packages"
VERSION=""
EXTRA=()

usage() { sed -n '2,24p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }

while (( $# > 0 )); do
  case "$1" in
    --version) shift; VERSION="${1:?--version needs a value}" ;;
    --out) shift; OUT="${1:?--out needs a folder}" ;;
    --) shift; EXTRA=("$@"); break ;;
    -h|--help) usage ;;
    *) echo "unknown option: $1" >&2; usage ;;
  esac
  shift
done

secrets=(ANDROID_KEYSTORE_BASE64 ANDROID_KEYSTORE_PASSWORD ANDROID_KEY_ALIAS ANDROID_KEY_PASSWORD)
set_count=0
missing=()
for name in "${secrets[@]}"; do
  if [[ -n "${!name:-}" ]]; then set_count=$((set_count + 1)); else missing+=("$name"); fi
done
if (( set_count > 0 && set_count < ${#secrets[@]} )); then
  echo "release signing needs all of ${secrets[*]}; missing: ${missing[*]}" >&2
  exit 1
fi
SIGNED=0
(( set_count == ${#secrets[@]} )) && SIGNED=1

command -v dotnet >/dev/null || { echo "missing: dotnet" >&2; exit 2; }
if [[ -z "$VERSION" ]]; then
  VERSION="$(dotnet msbuild "$PROJECT" -getProperty:Version -p:TargetFramework=$FRAMEWORK)"
fi
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$ ]] \
  || { echo "not a version: $VERSION" >&2; exit 2; }
NAME_VERSION="${VERSION%%+*}"

args=(-f "$FRAMEWORK" -c Release -nologo "-p:Version=$VERSION")
sdk="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}"
[[ -n "$sdk" ]] && args+=("-p:AndroidSdkDirectory=$sdk")
[[ -n "${JAVA_HOME:-}" ]] && args+=("-p:JavaSdkDirectory=$JAVA_HOME")

mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
STAGE="$(mktemp -d "$OUT/.android.XXXXXX")"
KEYDIR=""
cleanup() {
  rm -rf "$STAGE"
  [[ -z "$KEYDIR" ]] || rm -rf "$KEYDIR"
}
trap cleanup EXIT

if (( SIGNED )); then
  KEYDIR="$(umask 077 && mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/otomo-keystore.XXXXXX")"
  keystore="$KEYDIR/release.keystore"
  (umask 077 && printf '%s' "$ANDROID_KEYSTORE_BASE64" | base64 -d > "$keystore") \
    || { echo "ANDROID_KEYSTORE_BASE64 is not valid base64" >&2; exit 1; }
  [[ -s "$keystore" ]] || { echo "ANDROID_KEYSTORE_BASE64 decodes to nothing" >&2; exit 1; }
  args+=(-p:AndroidKeyStore=true "-p:AndroidSigningKeyStore=$keystore" "-p:AndroidSigningKeyAlias=$ANDROID_KEY_ALIAS"
    -p:AndroidSigningStorePass=env:ANDROID_KEYSTORE_PASSWORD -p:AndroidSigningKeyPass=env:ANDROID_KEY_PASSWORD
    "-p:AndroidPackageFormats=aab%3Bapk")
  echo "Building the Android packages $VERSION, signed with the release keystore"
else
  args+=(-p:AndroidKeyStore=false "-p:AndroidPackageFormats=apk")
  echo "Building the Android package $VERSION, signed with the debug key (no release keystore in the environment)"
fi

dotnet publish "$PROJECT" "${args[@]}" -o "$STAGE/publish" "${EXTRA[@]}"

apk="$(find "$STAGE/publish" -maxdepth 1 -name '*-Signed.apk' | head -n 1)"
[[ -n "$apk" ]] || { echo "the build made no signed APK" >&2; exit 1; }
if (( SIGNED )); then
  aab="$(find "$STAGE/publish" -maxdepth 1 -name '*-Signed.aab' | head -n 1)"
  [[ -n "$aab" ]] || { echo "the build made no signed AAB" >&2; exit 1; }
  rm -f "$OUT/otomo-$NAME_VERSION-android-debugkey.apk"
  cp "$apk" "$OUT/otomo-$NAME_VERSION-android.apk"
  cp "$aab" "$OUT/otomo-$NAME_VERSION-android.aab"
  du -h "$OUT/otomo-$NAME_VERSION-android.apk" "$OUT/otomo-$NAME_VERSION-android.aab"
else
  rm -f "$OUT/otomo-$NAME_VERSION-android.apk" "$OUT/otomo-$NAME_VERSION-android.aab"
  cp "$apk" "$OUT/otomo-$NAME_VERSION-android-debugkey.apk"
  du -h "$OUT/otomo-$NAME_VERSION-android-debugkey.apk"
fi
