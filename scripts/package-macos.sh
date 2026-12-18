#!/usr/bin/env bash
# Builds the macOS app package (spec 21 §6.7, NA-10, D61; spec 24, D68) into artifacts/packages/:
#   with the Apple secrets: otomo-<version>-macos-<arch>.zip, signed with the Developer ID certificate (hardened
#                           runtime), with Velopack's updater (Contents/MacOS/UpdateMac, sq.version), notarized and
#                           stapled; and the update feed of the release (Velopack channel <rid>):
#                           releases.<rid>.json and io.otomo.app-<version>-<rid>-full.nupkg
#   without them:           otomo-<version>-macos-<arch>-adhoc.zip, ad-hoc signed, without the updater (spec 24 §6.6)
# The zip holds otomo.app (signatures and modes kept). The app is the Release publish of src/Otomo.App.MacOS
# (scripts/publish-desktop.sh) with otomo-server in Contents/MonoBundle/server/<rid>/ (D61).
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
# Signed, the script signs the bundle inside out (D61), then vpk (the dotnet tool of .config/dotnet-tools.json) adds its
# updater, signs only what it added and the bundle again (--signDisableDeep) with the same identity and entitlements,
# notarizes with a notarytool profile in the temporary keychain, staples and zips.
# Needs macOS with Xcode (codesign, ditto, PlistBuddy; notarytool and stapler for notarization), the .NET SDK (vpk, when
# signed) and, unless --app is given, the macos and maui workloads.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/src/Otomo.App.MacOS/Otomo.App.MacOS.csproj"
RID=osx-arm64
OUT="$ROOT/artifacts/packages"
VERSION=""
APP_IN=""
EXTRA=()

usage() { sed -n '2,34p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }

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
  # Its name, for vpk (the certificate's subject, "Developer ID Application: <name> (<team>)").
  identity_name="$(security find-identity -v -p codesigning "$KEYCHAIN" \
    | awk -v id="$identity" '$2 == id { sub(/^[^"]*"/, ""); sub(/"[^"]*$/, ""); print; exit }')"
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
  # Velopack (D68): vpk adds the updater, signs it and the bundle, notarizes, staples and zips. notarytool reads the
  # API key from a profile in the temporary keychain.
  xcrun notarytool store-credentials otomo-notary --key "$KEYDIR/notary.p8" --key-id "$APPLE_NOTARY_KEY_ID" \
    --issuer "$APPLE_NOTARY_ISSUER" --keychain "$KEYCHAIN" >/dev/null
  echo "Adding the updater, notarizing (this waits for Apple)"
  (cd "$ROOT" && dotnet tool run vpk -- pack --packId io.otomo.app --packVersion "$NAME_VERSION" --packTitle otomo \
    --packAuthors otomo --channel "$RID" --runtime "$RID" --packDir "$APP" --mainExe "$(basename "$main")" \
    --delta None --noInst --signDisableDeep --signAppIdentity "$identity_name" \
    --signEntitlements "$KEYDIR/entitlements.plist" --keychain "$KEYCHAIN" --notaryProfile otomo-notary \
    --outputDir "$STAGE/vpk" --yes)
  portable=("$STAGE"/vpk/*-Portable.zip)
  [[ -f "${portable[0]}" ]] || { echo "vpk made no Portable.zip:" >&2; ls "$STAGE/vpk" >&2; exit 1; }
  for f in "releases.$RID.json" "io.otomo.app-$NAME_VERSION-$RID-full.nupkg"; do
    [[ -f "$STAGE/vpk/$f" ]] || { echo "vpk made no $f:" >&2; ls "$STAGE/vpk" >&2; exit 1; }
  done
  # The zip as users get it: the stapled app, accepted by Gatekeeper, with the updater beside its executable.
  mkdir -p "$STAGE/check"
  ditto -x -k "${portable[0]}" "$STAGE/check"
  checked=("$STAGE"/check/*.app)
  [[ -d "${checked[0]}" && -x "${checked[0]}/Contents/MacOS/UpdateMac" ]] || { echo "the zip has no app with UpdateMac" >&2; exit 1; }
  codesign --verify --deep --strict --verbose=2 "${checked[0]}"
  xcrun stapler validate "${checked[0]}"
  spctl --assess --type execute --verbose=2 "${checked[0]}"
  rm -f "$OUT/$NAME-adhoc.zip" "$OUT/$NAME.zip"
  cp "${portable[0]}" "$OUT/$NAME.zip"
  cp "$STAGE/vpk/releases.$RID.json" "$STAGE/vpk/io.otomo.app-$NAME_VERSION-$RID-full.nupkg" "$OUT/"
  du -h "$OUT/$NAME.zip"
  echo "update feed: $OUT/releases.$RID.json"
else
  NAME="$NAME-adhoc"
  rm -f "$OUT/otomo-$NAME_VERSION-macos-$ARCH.zip" "$OUT/$NAME.zip"
  ditto -c -k --keepParent "$APP" "$OUT/$NAME.zip"
  du -h "$OUT/$NAME.zip"
fi
