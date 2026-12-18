#!/usr/bin/env bash
# Tests the packaging scripts of spec 21 NA-10 (D45, D46) and spec 24 (D68): the version numbers of Otomo.App.Heads.props,
# scripts/package-linux.sh (the AppImage and its update feed) on a small stand-in publish folder, and scripts/package-android.sh's signing paths.
# The real AppImage is tested by scripts/test-native-linux.sh --appimage <file>.
#
# Usage: scripts/test-packaging.sh [--skip-android] [--keep]
#   --skip-android  leave out the two Android Release builds (a few minutes each)
#   --keep          keep the work folder
# Needs: the .NET SDK; the tools of scripts/package-linux.sh, fetched (scripts/package-linux.sh --fetch-tools);
# fusermount3 or fusermount to mount and start the AppImage (else an extracted copy is checked); for Android: the maui-android workload, ANDROID_HOME (or
# ANDROID_SDK_ROOT) with build-tools, and JAVA_HOME (JDK 21). The release-signing check makes a throwaway keystore with
# random passwords in the work folder (0700); they are kept in memory and never printed or written elsewhere.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ANDROID=1
KEEP=0
while (( $# > 0 )); do
  case "$1" in
    --skip-android) ANDROID=0 ;;
    --keep) KEEP=1 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

WORK="$(umask 077 && mktemp -d "${TMPDIR:-/tmp}/otomo-packaging-test.XXXXXX")"
PASSED=0
FAILED=0
cleanup() {
  local status=$?
  if [[ $status == 0 && $KEEP == 0 ]]; then rm -rf "$WORK"; else echo "work folder: $WORK" >&2; fi
  exit "$status"
}
trap cleanup EXIT INT TERM

check() {
  local name="$1"
  shift
  if "$@" >>"$WORK/checks.log" 2>&1; then
    PASSED=$((PASSED + 1)); echo "ok   $name"
  else
    FAILED=$((FAILED + 1)); echo "FAIL $name"
  fi
}
fails() { ! "$@"; }

# --- Version numbers (D46) -------------------------------------------------------------------------------------------
HEAD_PROJECT="$ROOT/src/Otomo.App.Linux/Otomo.App.Linux.csproj"
version_is() {
  local version="$1" code="$2" display="$3" out
  out="$(dotnet msbuild "$HEAD_PROJECT" "-p:Version=$version" -getProperty:ApplicationVersion -getProperty:ApplicationDisplayVersion)"
  [[ "$out" == *"\"ApplicationVersion\": \"$code\""* && "$out" == *"\"ApplicationDisplayVersion\": \"$display\""* ]] \
    || { echo "$version: $out"; return 1; }
}
version_refused() {
  local out
  if out="$(dotnet msbuild "$HEAD_PROJECT" -t:OtomoCheckAppVersion "-p:Version=$1" -nologo -v:q 2>&1)"; then return 1; fi
  [[ "$out" == *"cannot give the app's version numbers (D46)"* ]]
}
check "version 0.1.0 → code 10099, shown 0.1.0" version_is 0.1.0 10099 0.1.0
check "version 1.2.3 → code 1020399" version_is 1.2.3 1020399 1.2.3
check "version 1.2.3-rc.4 → code 1020304, shown 1.2.3" version_is 1.2.3-rc.4 1020304 1.2.3
check "a release orders after its prereleases (1.2.3-rc.98 < 1.2.3)" version_is 1.2.3-rc.98 1020398 1.2.3
check "build metadata is ignored (2.0.0-beta.12+abc.1 → 2000012)" version_is 2.0.0-beta.12+abc.1 2000012 2.0.0
check "the largest version 999.99.99 → 999999999 (below Android's limit)" version_is 999.99.99 999999999 999.99.99
check "the check passes 0.1.0" dotnet msbuild "$HEAD_PROJECT" -t:OtomoCheckAppVersion -p:Version=0.1.0 -nologo -v:q
for bad in 1.100.0 0.1 0.1.0-preview 0.1.0-rc.99 1000.0.0 v1.0.0; do
  check "the check refuses $bad" version_refused "$bad"
done

# --- AppImage (D45) --------------------------------------------------------------------------------------------------
FAKE="$WORK/publish"
mkdir -p "$FAKE/server/linux-x64" "$FAKE/wwwroot/assets" "$FAKE/private"
cat > "$FAKE/Otomo.App.Linux" <<'EOF'
#!/bin/sh
# Stand-in for the app's launcher: reports where it runs from and what it got.
printf 'self=%s\n' "$(readlink -f "$0")"
printf 'appdir=%s\nappimage=%s\n' "$APPDIR" "$APPIMAGE"
for arg in "$@"; do printf 'arg=%s\n' "$arg"; done
EOF
chmod 755 "$FAKE/Otomo.App.Linux"
printf '{"targets":{"x":{"Otomo.App.Linux/1.2.3-rc.4":{}}}}\n' > "$FAKE/Otomo.App.Linux.deps.json"
printf '#!/bin/sh\necho server\n' > "$FAKE/server/linux-x64/otomo-server"
chmod 755 "$FAKE/server/linux-x64/otomo-server"
printf '<!doctype html>\n' > "$FAKE/wwwroot/index.html"
printf 'x' > "$FAKE/wwwroot/assets/app.js"
printf 'private' > "$FAKE/private/data"
chmod 600 "$FAKE/private/data"
chmod 750 "$FAKE/private"

OUT="$WORK/packages"
check "package-linux.sh packages a publish folder" "$ROOT/scripts/package-linux.sh" linux-x64 --publish-dir "$FAKE" --out "$OUT"
IMAGE="$OUT/otomo-1.2.3-rc.4-x86_64.AppImage"
check "the AppImage is named by the publish's version and architecture" test -x "$IMAGE"
check "no stage folder is left" bash -c "! ls -A '$OUT' | grep -q '^\\.'"
check "the update feed is beside it: releases.linux-x64.json naming the full package (D68)" bash -c "
  grep -q '\"FileName\":\"io.otomo.app-1.2.3-rc.4-linux-x64-full.nupkg\"' '$OUT/releases.linux-x64.json' &&
  [[ -s '$OUT/io.otomo.app-1.2.3-rc.4-linux-x64-full.nupkg' ]] && [[ \"\$(ls '$OUT' | wc -l)\" == 3 ]]"
check "the AppImage starts with the type 2 runtime (ELF, magic AI 02)" \
  bash -c "[[ \"\$(head -c 11 '$IMAGE' | od -An -c | tr -s ' ')\" == ' 177 E L F 002 001 001 \\0 A I 002' ]]"

# Every start of an AppImage runs with an empty environment: no display, no session bus, a private runtime folder,
# APPIMAGELAUNCHER_DISABLE (AppImageLauncher, where it is the binfmt handler, otherwise asks in a dialog) and Qt
# offscreen, under a timeout, so nothing can reach the desktop of the machine that runs the test.
mkdir -p "$WORK/runtime" && chmod 700 "$WORK/runtime"
APPIMAGE_ENV=(env -i PATH=/usr/bin:/bin XDG_RUNTIME_DIR="$WORK/runtime" APPIMAGELAUNCHER_DISABLE=1
  QT_QPA_PLATFORM=offscreen timeout 60)
appimage() { "${APPIMAGE_ENV[@]}" "$@"; }
if command -v fusermount3 >/dev/null || command -v fusermount >/dev/null; then
  # The image as the app sees it: mounted read-only by the runtime.
  # exec: the background job is timeout itself, so stopping it below stops the runtime, which unmounts.
  (exec "${APPIMAGE_ENV[@]}" "$IMAGE" --appimage-mount) >"$WORK/mount.out" 2>/dev/null &
  MOUNT_PID=$!
  for _ in $(seq 1 50); do [[ -s "$WORK/mount.out" ]] && break; sleep 0.1; done
  R="$(head -n 1 "$WORK/mount.out")"
  [[ -d "$R/usr" ]] || { echo "the AppImage did not mount" >&2; exit 1; }
  MODES_OF=(-printf '%m %y %p\n')
else
  # No FUSE: the extracted copy, whose folders the runtime creates 0755, so only files are compared by mode.
  echo "no fusermount3 or fusermount: checking an extracted copy"
  MOUNT_PID=""
  mkdir -p "$WORK/extract"
  (cd "$WORK/extract" && appimage "$IMAGE" --appimage-extract >/dev/null 2>&1)
  R="$WORK/extract/squashfs-root"
  MODES_OF=(-type f -printf '%m %y %p\n')
fi
check "AppRun links to the launcher in usr/bin" \
  bash -c "[[ \"\$(readlink '$R/AppRun')\" == usr/bin/Otomo.App.Linux ]]"
# usr/bin is the publish folder plus Velopack's updater and its manifest (D68).
check "usr/bin has the publish folder's files and Velopack's UpdateNix and sq.version" \
  diff -r -x UpdateNix -x sq.version "$FAKE" "$R/usr/bin"
check "UpdateNix is executable and sq.version names the app, version and channel" bash -c "
  [[ -x '$R/usr/bin/UpdateNix' ]] && grep -q '<id>io.otomo.app</id>' '$R/usr/bin/sq.version' &&
  grep -q '<version>1.2.3-rc.4</version>' '$R/usr/bin/sq.version' && grep -q '<channel>linux-x64</channel>' '$R/usr/bin/sq.version'"
modes() { (cd "$1" && find . ! -name UpdateNix ! -name sq.version "${MODES_OF[@]}" | sort); }
check "and their modes (0600 file, 0750 folder, executables)" diff <(modes "$FAKE") <(modes "$R/usr/bin")
check "the desktop entry is at the top and in usr/share/applications" \
  cmp "$R/io.otomo.app.desktop" "$R/usr/share/applications/io.otomo.app.desktop"
check "the desktop entry is valid" desktop-file-validate "$R/io.otomo.app.desktop"
check "the desktop entry is the source's plus X-AppImage-Version" \
  diff <(grep -v '^X-AppImage-Version=' "$R/io.otomo.app.desktop") "$ROOT/src/Otomo.App.Linux/Packaging/io.otomo.app.desktop"
check "X-AppImage-Version is the publish's version" grep -qx 'X-AppImage-Version=1.2.3-rc.4' "$R/io.otomo.app.desktop"
check "the entry handles otomo:// and names the icon io.otomo.app" \
  bash -c "grep -qx 'MimeType=x-scheme-handler/otomo;' '$R/io.otomo.app.desktop' && grep -qx 'Icon=io.otomo.app' '$R/io.otomo.app.desktop'"
check "the icon is at the top and in hicolor (SVG and 256 px PNG)" bash -c "
  cmp '$R/io.otomo.app.svg' '$ROOT/src/Otomo.App.Linux/Packaging/io.otomo.app.svg' &&
  cmp '$R/io.otomo.app.svg' '$R/usr/share/icons/hicolor/scalable/apps/io.otomo.app.svg' &&
  file '$R/usr/share/icons/hicolor/256x256/apps/io.otomo.app.png' | grep -q 'PNG image data, 256 x 256'"
check ".DirIcon is the 256 px PNG" cmp "$R/.DirIcon" "$R/usr/share/icons/hicolor/256x256/apps/io.otomo.app.png"
if [[ -n "$MOUNT_PID" ]]; then
  kill "$MOUNT_PID" 2>/dev/null || true
  wait "$MOUNT_PID" 2>/dev/null || true
  RUN="$(appimage "$IMAGE" 'otomo://open?route=/agents' 2>&1 || true)"
  check "the AppImage runs its launcher from its mount, with the arguments" bash -c "
    grep -q '^self=/tmp/\.mount_otomo.*/usr/bin/Otomo.App.Linux\$' <<<\"\$1\" &&
    grep -qx 'arg=otomo://open?route=/agents' <<<\"\$1\" && grep -qx 'appimage=$IMAGE' <<<\"\$1\"" _ "$RUN"
  check "no mount of it is left" bash -c "! grep -q '/\.mount_otomo' /proc/self/mounts"
fi

# Refusals: a debug build, a missing server, an unknown runtime ID, tools that do not match their SHA-256.
cp -a "$FAKE" "$WORK/debug" && mkdir -p "$WORK/debug/wwwroot/_dev"
check "refuses a debug build (wwwroot/_dev)" fails "$ROOT/scripts/package-linux.sh" linux-x64 --publish-dir "$WORK/debug" --out "$WORK/x"
cp -a "$FAKE" "$WORK/noserver" && rm -rf "$WORK/noserver/server"
check "refuses a publish without its server" fails "$ROOT/scripts/package-linux.sh" linux-x64 --publish-dir "$WORK/noserver" --out "$WORK/x"
check "refuses an unknown runtime ID" fails "$ROOT/scripts/package-linux.sh" linux-musl-x64 --publish-dir "$FAKE" --out "$WORK/x"
check "nothing was packaged by the refused runs" bash -c "[[ ! -e '$WORK/x' ]] || [[ -z \"\$(ls -A '$WORK/x')\" ]]"

# --- Android signing (D46) -------------------------------------------------------------------------------------------
unset_signing=(-u ANDROID_KEYSTORE_BASE64 -u ANDROID_KEYSTORE_PASSWORD -u ANDROID_KEY_ALIAS -u ANDROID_KEY_PASSWORD)
partial_refused() {
  local out
  if out="$(env "${unset_signing[@]}" ANDROID_KEYSTORE_BASE64=AAAA ANDROID_KEY_ALIAS=otomo \
    "$ROOT/scripts/package-android.sh" --out "$WORK/android-partial" 2>&1)"; then return 1; fi
  [[ "$out" == *"missing: ANDROID_KEYSTORE_PASSWORD ANDROID_KEY_PASSWORD"* && "$out" != *AAAA* ]]
}
check "package-android.sh stops when only some signing variables are set" partial_refused
check "and builds nothing" bash -c "[[ ! -e '$WORK/android-partial' ]]"
bad_base64() {
  local out
  if out="$(env "${unset_signing[@]}" ANDROID_KEYSTORE_BASE64='not base64!' ANDROID_KEYSTORE_PASSWORD=x \
    ANDROID_KEY_ALIAS=x ANDROID_KEY_PASSWORD=x TMPDIR="$WORK/tmp-bad" \
    "$ROOT/scripts/package-android.sh" --out "$WORK/android-bad" 2>&1)"; then return 1; fi
  [[ "$out" == *"ANDROID_KEYSTORE_BASE64 is not valid base64"* ]]
}
mkdir -p "$WORK/tmp-bad"
check "stops on a keystore that is not base64" bad_base64
check "and leaves no keystore folder behind" bash -c "! compgen -G '$WORK/tmp-bad/otomo-keystore.*' >/dev/null"

if [[ $ANDROID == 1 ]]; then
  [[ -n "${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}" && -n "${JAVA_HOME:-}" ]] \
    || { echo "set ANDROID_HOME and JAVA_HOME, or pass --skip-android" >&2; exit 2; }
  SDK="${ANDROID_HOME:-$ANDROID_SDK_ROOT}"
  APKSIGNER="$(find "$SDK/build-tools" -maxdepth 2 -name apksigner | sort -V | tail -n 1)"
  [[ -x "$APKSIGNER" ]] || { echo "no apksigner in $SDK/build-tools" >&2; exit 2; }
  export PATH="$JAVA_HOME/bin:$PATH"
  signer_dn() { "$APKSIGNER" verify --print-certs "$1" | sed -n 's/^.*certificate DN: //p' | head -n 1; }

  # Without secrets: the debug key.
  check "builds the debug-key APK without signing variables" \
    env "${unset_signing[@]}" "$ROOT/scripts/package-android.sh" --version 1.2.3-rc.4 --out "$WORK/android-debug"
  check "only otomo-1.2.3-rc.4-android-debugkey.apk" \
    bash -c "[[ \"\$(ls -A '$WORK/android-debug')\" == otomo-1.2.3-rc.4-android-debugkey.apk ]]"
  check "it is signed with the Android debug key" \
    bash -c "[[ \"\$1\" == 'CN=Android Debug, O=Android, C=US' ]]" _ "$(signer_dn "$WORK/android-debug/otomo-1.2.3-rc.4-android-debugkey.apk")"

  # With a throwaway release keystore: random passwords, a key in the work folder only.
  KEYS="$WORK/keys"
  (umask 077 && mkdir -p "$KEYS")
  store_pass="$(head -c 24 /dev/urandom | base64 | tr -dc 'A-Za-z0-9')"
  key_pass="$(head -c 24 /dev/urandom | base64 | tr -dc 'A-Za-z0-9')"
  # keytool reads the passwords from the environment (:env), not from its command line. JKS, because PKCS12 stores
  # have one password for the store and its keys (keytool ignores a separate key password there): so both variables
  # are exercised with different values.
  STORE_PASS="$store_pass" KEY_PASS="$key_pass" keytool -genkeypair -keystore "$KEYS/test.jks" -storetype JKS \
    -storepass:env STORE_PASS -keypass:env KEY_PASS -alias otomo-test -keyalg RSA -keysize 2048 -validity 2 \
    -dname 'CN=otomo packaging test' >/dev/null 2>&1
  mkdir -p "$WORK/tmp-signed"
  set +e
  env "${unset_signing[@]}" ANDROID_KEYSTORE_BASE64="$(base64 -w0 "$KEYS/test.jks")" \
    ANDROID_KEYSTORE_PASSWORD="$store_pass" ANDROID_KEY_ALIAS=otomo-test ANDROID_KEY_PASSWORD="$key_pass" \
    TMPDIR="$WORK/tmp-signed" "$ROOT/scripts/package-android.sh" --version 1.2.3 --out "$WORK/android-signed" \
    >"$WORK/android-signed.log" 2>&1
  signed_status=$?
  set -e
  check "builds the signed APK and AAB with the release keystore" test "$signed_status" -eq 0
  check "exactly otomo-1.2.3-android.apk and .aab" \
    bash -c "[[ \"\$(ls -A '$WORK/android-signed' | tr '\n' ' ')\" == 'otomo-1.2.3-android.aab otomo-1.2.3-android.apk ' ]]"
  check "the APK is signed with the release key" \
    bash -c "[[ \"\$1\" == 'CN=otomo packaging test' ]]" _ "$(signer_dn "$WORK/android-signed/otomo-1.2.3-android.apk")"
  check "the AAB is signed with the release key" \
    bash -c "keytool -printcert -jarfile '$WORK/android-signed/otomo-1.2.3-android.aab' | grep -q 'Owner: CN=otomo packaging test'"
  check "the decoded keystore was deleted" bash -c "! compgen -G '$WORK/tmp-signed/otomo-keystore.*' >/dev/null"
  no_secret_in() {
    ! grep -rqaF -e "$store_pass" -e "$key_pass" "$@"
  }
  check "no password in the build's output or the packages" no_secret_in "$WORK/android-signed.log" "$WORK/android-signed"
  check "no password in the Android build's intermediate files" \
    no_secret_in "$ROOT/src/Otomo.App/obj/Release" "$ROOT/src/Otomo.App/bin/Release"
  unset store_pass key_pass
fi

echo "$PASSED passed, $FAILED failed"
(( FAILED == 0 ))
