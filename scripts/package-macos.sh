#!/usr/bin/env bash
# Builds the macOS app package (spec 21 §6.7, NA-10, D61) into artifacts/packages/:
#   with the Apple secrets: otomo-<version>-macos-<arch>.zip, signed with the Developer ID certificate (hardened
#                           runtime), notarized and stapled
#   without them:           otomo-<version>-macos-<arch>-adhoc.zip, ad-hoc signed
# The zip holds otomo.app, made with ditto (signatures and modes kept). The app is the Release publish of
# src/Otomo.App.MacOS (scripts/publish-desktop.sh) with otomo-server in Contents/MonoBundle/server/<rid>/ (D61).
#
# Usage: scripts/package-macos.sh [--rid <rid>] [--version <V>] [--out <folder>] [--app <otomo.app>]
#                                 [-- <extra dotnet publish arguments>]
#   --rid       osx-arm64 (default) or osx-x64
#   --version   the app's version (-p:Version; default: Directory.Build.props), which also gives the bundle versions (D46)
#   --out       where the package goes (default: artifacts/packages)
#   --app       sign and zip this published otomo.app instead of publishing (its version must be --version)
#   e.g.        scripts/package-macos.sh --version 0.2.0 -- -p:OtomoSpaPrebuiltDir=web/build
#
# Signing reads only these environment variables (CI secrets, D46), never files in the repository or arguments:
#   APPLE_CERT_P12_BASE64        the Developer ID Application certificate with its private key (.p12), base64
#   APPLE_CERT_PASSWORD          its password
#   APPLE_TEAM_ID                the team ID the certificate belongs to
#   APPLE_NOTARY_KEY_P8_BASE64   an App Store Connect API key (.p8) for notarization, base64
#   APPLE_NOTARY_KEY_ID          its key ID
#   APPLE_NOTARY_ISSUER          its issuer ID
# All six set: the certificate goes into a temporary keychain and the key into a private temporary folder (0700), both
# deleted on exit. None set: ad-hoc signing. Some set: the script stops.
# Needs macOS with Xcode (codesign, ditto, PlistBuddy; notarytool and stapler for notarization) and, unless --app is
# given, the .NET SDK with the macos and maui workloads.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/src/Otomo.App.MacOS/Otomo.App.MacOS.csproj"
RID=osx-arm64
OUT="$ROOT/artifacts/packages"
VERSION=""
APP_IN=""
EXTRA=()

usage() { sed -n '2,27p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }

while (( $# > 0 )); do
  case "$1" in
    --rid) shift; RID="${1:?--rid needs a value}" ;;
    --version) shift; VERSION="${1:?--version needs a value}" ;;
    --out) shift; OUT="${1:?--out needs a folder}" ;;
    --app) shift; APP_IN="${1:?--app needs a folder}" ;;
    --) shift; EXTRA=("$@"); break ;;
    -h|--help) usage ;;
    *) echo "unknown option: $1" >&2; usage ;;
  esac
  shift
done

case "$RID" in
  osx-arm64) ARCH=arm64 ;;
  osx-x64) ARCH=x64 ;;
  *) echo "unknown runtime ID: $RID (osx-arm64, osx-x64)" >&2; exit 2 ;;
esac

secrets=(APPLE_CERT_P12_BASE64 APPLE_CERT_PASSWORD APPLE_TEAM_ID APPLE_NOTARY_KEY_P8_BASE64 APPLE_NOTARY_KEY_ID APPLE_NOTARY_ISSUER)
set_count=0
missing=()
for name in "${secrets[@]}"; do
  if [[ -n "${!name:-}" ]]; then set_count=$((set_count + 1)); else missing+=("$name"); fi
done
if (( set_count > 0 && set_count < ${#secrets[@]} )); then
  echo "Developer ID signing needs all of ${secrets[*]}; missing: ${missing[*]}" >&2
  exit 1
fi
SIGNED=0
(( set_count == ${#secrets[@]} )) && SIGNED=1

[[ "$(uname -s)" == Darwin ]] || { echo "package-macos.sh runs on macOS only" >&2; exit 2; }
for tool in codesign ditto /usr/libexec/PlistBuddy file; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 2; }
done

if [[ -z "$VERSION" ]]; then
  command -v dotnet >/dev/null || { echo "missing: dotnet" >&2; exit 2; }
  VERSION="$(dotnet msbuild "$PROJECT" -getProperty:Version)"
fi
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$ ]] \
  || { echo "not a version: $VERSION" >&2; exit 2; }
NAME_VERSION="${VERSION%%+*}"

mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
STAGE="$(mktemp -d "$OUT/.macos.XXXXXX")"
KEYDIR=""
KEYCHAIN=""
cleanup() {
  [[ -z "$KEYCHAIN" ]] || security delete-keychain "$KEYCHAIN" 2>/dev/null || true
  [[ -z "$KEYDIR" ]] || rm -rf "$KEYDIR"
  rm -rf "$STAGE"
}
trap cleanup EXIT

# The app: published here, or given.
if [[ -z "$APP_IN" ]]; then
  "$ROOT/scripts/publish-desktop.sh" "$RID" "-p:Version=$VERSION" "${EXTRA[@]}"
  APP_IN="$ROOT/artifacts/desktop/$RID/otomo.app"
fi
[[ -f "$APP_IN/Contents/Info.plist" ]] || { echo "not an app bundle: $APP_IN" >&2; exit 2; }
APP="$STAGE/otomo.app"
ditto "$APP_IN" "$APP"
server="$APP/Contents/MonoBundle/server/$RID/otomo-server"
[[ -x "$server" ]] || { echo "missing: $server (D61)" >&2; exit 1; }
shown="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$APP/Contents/Info.plist")"
[[ "$shown" == "${NAME_VERSION%%-*}" ]] \
  || { echo "the app's version is $shown, not ${NAME_VERSION%%-*} (publish it with -p:Version=$VERSION)" >&2; exit 1; }
main="$APP/Contents/MacOS/$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$APP/Contents/Info.plist")"
[[ -x "$main" ]] || { echo "missing: $main" >&2; exit 1; }

SIGN=(--force --sign -)
if (( SIGNED )); then
  KEYDIR="$(umask 077 && mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/otomo-apple.XXXXXX")"
  (umask 077 && printf '%s' "$APPLE_CERT_P12_BASE64" | base64 -D > "$KEYDIR/cert.p12") \
    || { echo "APPLE_CERT_P12_BASE64 is not valid base64" >&2; exit 1; }
  (umask 077 && printf '%s' "$APPLE_NOTARY_KEY_P8_BASE64" | base64 -D > "$KEYDIR/notary.p8") \
    || { echo "APPLE_NOTARY_KEY_P8_BASE64 is not valid base64" >&2; exit 1; }
  [[ -s "$KEYDIR/cert.p12" && -s "$KEYDIR/notary.p8" ]] || { echo "an Apple secret decodes to nothing" >&2; exit 1; }
  # A keychain of its own with a throwaway password, searched before the user's, deleted on exit. `security` takes the
  # certificate's password only as an argument; nothing here prints it.
  KEYCHAIN="$KEYDIR/otomo.keychain-db"
  kc_password="$(openssl rand -hex 24)"
  security create-keychain -p "$kc_password" "$KEYCHAIN"
  security set-keychain-settings -lut 3600 "$KEYCHAIN"
  security unlock-keychain -p "$kc_password" "$KEYCHAIN"
  security import "$KEYDIR/cert.p12" -k "$KEYCHAIN" -f pkcs12 -P "$APPLE_CERT_PASSWORD" -T /usr/bin/codesign >/dev/null
  security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$kc_password" "$KEYCHAIN" >/dev/null
  # shellcheck disable=SC2046
  security list-keychains -d user -s "$KEYCHAIN" $(security list-keychains -d user | tr -d '"')
  identity="$(security find-identity -v -p codesigning "$KEYCHAIN" \
    | awk -v team="($APPLE_TEAM_ID)" 'index($0, "Developer ID Application") && index($0, team) { print $2; exit }')"
  [[ -n "$identity" ]] || { echo "no Developer ID Application identity of team $APPLE_TEAM_ID in APPLE_CERT_P12_BASE64" >&2; exit 1; }
  # .NET runs with a JIT and loads its own native libraries: the hardened runtime needs these exceptions.
  cat > "$KEYDIR/entitlements.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>com.apple.security.cs.allow-jit</key>
	<true/>
	<key>com.apple.security.cs.allow-unsigned-executable-memory</key>
	<true/>
	<key>com.apple.security.cs.disable-library-validation</key>
	<true/>
</dict>
</plist>
EOF
  SIGN=(--force --sign "$identity" --keychain "$KEYCHAIN" --options runtime --timestamp --entitlements "$KEYDIR/entitlements.plist")
  echo "Packaging the macOS app $VERSION ($RID), signed with Developer ID ($APPLE_TEAM_ID) and notarized"
else
  echo "Packaging the macOS app $VERSION ($RID), ad-hoc signed (no Apple secrets in the environment)"
fi

# Inside out (D61): every Mach-O file in the bundle, deepest first, except the main executable, which the bundle's own
# signature covers; then the bundle.
machos=()
while IFS= read -r -d '' f; do
  [[ "$f" == "$main" ]] && continue
  if file -b "$f" | grep -q '^Mach-O'; then machos+=("$f"); fi
done < <(find "$APP/Contents" -type f -print0)
echo "Signing ${#machos[@]} Mach-O files and the bundle"
if (( ${#machos[@]} > 0 )); then
  printf '%s\n' "${machos[@]}" | awk -F/ '{ print NF "\t" $0 }' | sort -rn | cut -f2- | while IFS= read -r f; do
    codesign "${SIGN[@]}" "$f"
  done
fi
codesign "${SIGN[@]}" "$APP"
codesign --verify --deep --strict --verbose=2 "$APP"
codesign --verify --strict "$server"

NAME="otomo-$NAME_VERSION-macos-$ARCH"
if (( SIGNED )); then
  ditto -c -k --keepParent "$APP" "$STAGE/notarize.zip"
  echo "Notarizing (this waits for Apple)"
  xcrun notarytool submit "$STAGE/notarize.zip" --key "$KEYDIR/notary.p8" --key-id "$APPLE_NOTARY_KEY_ID" \
    --issuer "$APPLE_NOTARY_ISSUER" --wait --output-format plist > "$STAGE/notary.plist"
  status="$(/usr/libexec/PlistBuddy -c 'Print :status' "$STAGE/notary.plist")"
  if [[ "$status" != Accepted ]]; then
    id="$(/usr/libexec/PlistBuddy -c 'Print :id' "$STAGE/notary.plist" 2>/dev/null || true)"
    echo "notarization: $status" >&2
    [[ -z "$id" ]] || xcrun notarytool log "$id" --key "$KEYDIR/notary.p8" --key-id "$APPLE_NOTARY_KEY_ID" --issuer "$APPLE_NOTARY_ISSUER" >&2 || true
    exit 1
  fi
  xcrun stapler staple "$APP"
  spctl --assess --type execute --verbose=2 "$APP"
  rm -f "$OUT/$NAME-adhoc.zip"
else
  NAME="$NAME-adhoc"
  rm -f "$OUT/otomo-$NAME_VERSION-macos-$ARCH.zip"
fi
rm -f "$OUT/$NAME.zip"
ditto -c -k --keepParent "$APP" "$OUT/$NAME.zip"
du -h "$OUT/$NAME.zip"
