#!/usr/bin/env bash
# Builds the Windows app packages (spec 21 §6.7, NA-10, D62; spec 24, D68) into artifacts/packages/, under Git Bash on
# Windows:
#   otomo-<version>-windows-<arch>-setup.exe        Velopack's installer: installs for the user into
#                                                    %LOCALAPPDATA%\io.otomo.app with a Start menu shortcut
#   otomo-<version>-windows-<arch>.zip              the same app, portable: one folder with Update.exe and current\
#                                                    (the unpackaged app, which registers otomo:// for the user at
#                                                    every start); unpack it anywhere
#   releases.<rid>.json, io.otomo.app-<version>-<rid>-full.nupkg
#                                                    the update feed of the release (Velopack channel <rid>), which
#                                                    the installed and the portable app update from
#   otomo-<version>-windows-<arch>.msix             with WINDOWS_CERT_BASE64 and WINDOWS_CERT_PASSWORD: signed
#   otomo-<version>-windows-<arch>-unsigned.msix    without them: for Add-AppxPackage -AllowUnsigned (no updater)
# All hold the self-contained app (no .NET or Windows App Runtime needed) with otomo-server in server\<rid>\.
#
# Usage: scripts/package-windows.sh [--rid <rid>] [--version <V>] [--out <folder>] [--no-msix]
#                                   [-- <extra dotnet publish arguments>]
#   --rid       win-x64 (default) or win-arm64
#   --version   the app's version (-p:Version; default: Directory.Build.props), which gives the MSIX version (D46, D62)
#   --out       where the packages go (default: artifacts/packages)
#   --no-msix   no MSIX
#   e.g.        scripts/package-windows.sh --version 0.2.0 -- -p:OtomoSpaPrebuiltDir=D:/spa
#
# Signing reads only these environment variables (CI secrets, D46), never files in the repository or arguments:
#   WINDOWS_CERT_BASE64     the code-signing certificate with its private key (.pfx), base64
#   WINDOWS_CERT_PASSWORD   its password
#   WINDOWS_TIMESTAMP_URL   the RFC 3161 time stamp server (default: http://timestamp.digicert.com)
# Both set: signtool signs the installer, the executables of the Velopack packages (vpk's --signTemplate, with the
# certificate imported into the user's store for the run and named by its thumbprint, so no password reaches vpk or
# its log) and the MSIX, whose publisher is the certificate's subject; the .pfx goes into a private temporary folder
# deleted on exit. None set: nothing is signed and the MSIX publisher carries Windows' "unsigned" OID. One set: the
# script stops.
# Needs Windows with the .NET SDK and the maui workload, PowerShell, tar.exe (System32) and, to sign, the Windows SDK;
# vpk is the dotnet tool of .config/dotnet-tools.json (dotnet tool restore).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/src/Otomo.App/Otomo.App.csproj"
FRAMEWORK=net11.0-windows10.0.19041.0
RID=win-x64
OUT="$ROOT/artifacts/packages"
VERSION=""
MSIX=1
EXTRA=()
UNSIGNED_PUBLISHER="CN=otomo, OID.2.25.311729368913984317654407730594956997722=1"

usage() { sed -n '2,33p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }

while (( $# > 0 )); do
  case "$1" in
    --rid) shift; RID="${1:?--rid needs a value}" ;;
    --version) shift; VERSION="${1:?--version needs a value}" ;;
    --out) shift; OUT="${1:?--out needs a folder}" ;;
    --no-msix) MSIX=0 ;;
    --) shift; EXTRA=("$@"); break ;;
    -h|--help) usage ;;
    *) echo "unknown option: $1" >&2; usage ;;
  esac
  shift
done

case "$RID" in
  win-x64) ARCH=x64 ;;
  win-arm64) ARCH=arm64 ;;
  *) echo "unknown runtime ID: $RID (win-x64, win-arm64)" >&2; exit 2 ;;
esac

if [[ -n "${WINDOWS_CERT_BASE64:-}" && -n "${WINDOWS_CERT_PASSWORD:-}" ]]; then
  SIGNED=1
elif [[ -z "${WINDOWS_CERT_BASE64:-}" && -z "${WINDOWS_CERT_PASSWORD:-}" ]]; then
  SIGNED=0
else
  echo "MSIX signing needs both WINDOWS_CERT_BASE64 and WINDOWS_CERT_PASSWORD" >&2
  exit 1
fi

case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*) ;;
  *) echo "package-windows.sh runs on Windows (Git Bash) only" >&2; exit 2 ;;
esac
for tool in dotnet powershell cygpath; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 2; }
done
TAR="$(cygpath -u "${SYSTEMROOT:-C:\\Windows}")/System32/tar.exe"
[[ -x "$TAR" ]] || { echo "missing: $TAR" >&2; exit 2; }
winpath() { cygpath -m "$1"; }

if [[ -z "$VERSION" ]]; then
  VERSION="$(dotnet msbuild "$(winpath "$PROJECT")" -getProperty:Version)"
fi
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$ ]] \
  || { echo "not a version: $VERSION" >&2; exit 2; }
NAME_VERSION="${VERSION%%+*}"

mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
WORK="$(mktemp -d "$OUT/.windows.XXXXXX")"
cleanup() { rm -rf "$WORK"; }
trap cleanup EXIT

# --- the installer, the portable zip and the update feed (Velopack, D68) ------------------------------------------
"$ROOT/scripts/publish-desktop.sh" "$RID" "-p:Version=$VERSION" "${EXTRA[@]}"
PUBLISHED="$ROOT/artifacts/desktop/$RID"
[[ -f "$PUBLISHED/Otomo.App.exe" ]] || { echo "missing: $PUBLISHED/Otomo.App.exe" >&2; exit 1; }
[[ -f "$PUBLISHED/wwwroot/index.html" ]] || { echo "missing: $PUBLISHED/wwwroot/index.html" >&2; exit 1; }

if (( SIGNED )); then
  SIGNTOOL="$(ls -d "/c/Program Files (x86)/Windows Kits/10/bin/"10.*/x64/signtool.exe 2>/dev/null | sort -V | tail -1)"
  [[ -x "$SIGNTOOL" ]] || { echo "missing: signtool.exe (Windows SDK)" >&2; exit 2; }
  mkdir -p "$WORK/cert"
  chmod 700 "$WORK/cert"
  PFX="$WORK/cert/cert.pfx"
  printf '%s' "$WINDOWS_CERT_BASE64" | base64 -d > "$PFX"
  # For vpk: the certificate in the user's store for this run (removed on exit), named by its thumbprint. The password
  # goes to PowerShell through its environment, never on a command line.
  THUMBPRINT="$(OTOMO_PFX="$(winpath "$PFX")" powershell -NoProfile -NonInteractive -Command \
    '(Import-PfxCertificate -FilePath $env:OTOMO_PFX -CertStoreLocation Cert:\CurrentUser\My -Password (ConvertTo-SecureString $env:WINDOWS_CERT_PASSWORD -AsPlainText -Force)).Thumbprint' \
    | tr -d '\r')"
  [[ "$THUMBPRINT" =~ ^[0-9A-F]{40}$ ]] || { echo "could not import the certificate" >&2; exit 1; }
  cleanup() {
    OTOMO_THUMBPRINT="$THUMBPRINT" powershell -NoProfile -NonInteractive -Command \
      'Remove-Item -LiteralPath "Cert:\CurrentUser\My\$env:OTOMO_THUMBPRINT" -ErrorAction SilentlyContinue' || true
    rm -rf "$WORK"
  }
fi

NAME="otomo-$NAME_VERSION-windows-$ARCH"
VPK_OUT="$WORK/vpk"
vpk_args=(pack --packId io.otomo.app --packVersion "$NAME_VERSION" --packTitle otomo --packAuthors otomo
  --channel "$RID" --runtime "$RID" --packDir "$(winpath "$PUBLISHED")" --mainExe Otomo.App.exe
  --delta None --shortcuts StartMenuRoot --outputDir "$(winpath "$VPK_OUT")" --yes
  # vpk looks for VelopackApp in Otomo.App.exe's own code; the hooks run first in Program.Main through
  # Otomo.App.Shared (AppUpdateStartup.Run), which that check cannot see.
  --skipVeloAppCheck)
# The app's icon, as the MAUI build made it for this head, for the installer and the uninstall entry.
ICON="$(find "$ROOT/src/Otomo.App/obj/Release" -path "*windows*" -name appicon.ico 2>/dev/null | head -n 1 || true)"
[[ -z "$ICON" ]] || vpk_args+=(--icon "$(winpath "$ICON")")
if (( SIGNED )); then
  # vpk runs the template through the shell; signtool's folder goes on PATH so the template needs no quoted path.
  export PATH="$(dirname "$SIGNTOOL"):$PATH"
  vpk_args+=(--signTemplate "signtool.exe sign /q /fd SHA256 /sha1 $THUMBPRINT /tr ${WINDOWS_TIMESTAMP_URL:-http://timestamp.digicert.com} /td SHA256 {{file}}")
fi
(cd "$ROOT" && dotnet tool restore >/dev/null && dotnet tool run vpk -- "${vpk_args[@]}")

setup=("$VPK_OUT"/*-Setup.exe)
portable=("$VPK_OUT"/*-Portable.zip)
[[ -f "${setup[0]}" && -f "${portable[0]}" ]] || { echo "vpk made no Setup.exe or Portable.zip:" >&2; ls "$VPK_OUT" >&2; exit 1; }
SETUP="$OUT/$NAME-setup.exe"
cp "${setup[0]}" "$SETUP"
echo "installer: $SETUP ($(du -h "$SETUP" | cut -f1))"
# The portable zip gets one top folder named like the zip, as the server archives (D52).
ZIP="$OUT/$NAME.zip"
rm -f "$ZIP"
mkdir -p "$WORK/zip/$NAME"
"$TAR" -x -f "$(winpath "${portable[0]}")" -C "$(winpath "$WORK/zip/$NAME")"
[[ -f "$WORK/zip/$NAME/Update.exe" && -f "$WORK/zip/$NAME/current/Otomo.App.exe" ]] \
  || { echo "the portable zip has no Update.exe and current\\Otomo.App.exe" >&2; exit 1; }
"$TAR" -a -c -f "$(winpath "$ZIP")" -C "$(winpath "$WORK/zip")" "$NAME"
echo "zip: $ZIP ($(du -h "$ZIP" | cut -f1))"
for f in "releases.$RID.json" "io.otomo.app-$NAME_VERSION-$RID-full.nupkg"; do
  [[ -f "$VPK_OUT/$f" ]] || { echo "vpk made no $f:" >&2; ls "$VPK_OUT" >&2; exit 1; }
  cp "$VPK_OUT/$f" "$OUT/$f"
done
echo "update feed: $OUT/releases.$RID.json"

(( MSIX )) || exit 0

# --- the MSIX ---------------------------------------------------------------------------------------------------------
if (( SIGNED )); then
  # The password goes to PowerShell through its environment, never on a command line.
  PUBLISHER="$(OTOMO_PFX="$(winpath "$PFX")" powershell -NoProfile -NonInteractive -Command \
    '$c = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($env:OTOMO_PFX, $env:WINDOWS_CERT_PASSWORD); $c.Subject' \
    | tr -d '\r')"
  [[ -n "$PUBLISHER" ]] || { echo "could not read the certificate's subject" >&2; exit 1; }
  MSIX_NAME="$NAME.msix"
else
  PUBLISHER="$UNSIGNED_PUBLISHER"
  MSIX_NAME="$NAME-unsigned.msix"
fi
echo "MSIX publisher: $PUBLISHER"

# The server comes from the zip's folder (OtomoMsixServer); the publisher through the environment (OtomoMsixPublisher),
# since a -p: value cannot hold the commas of a certificate subject.
OtomoMsixPublisher="$PUBLISHER" dotnet publish "$(winpath "$PROJECT")" -f "$FRAMEWORK" \
  "-p:OtomoAppTargetFrameworks=$FRAMEWORK" -c Release -r "$RID" --self-contained -nologo \
  -p:WindowsPackageType=MSIX -p:WindowsAppSDKSelfContained=true -p:GenerateAppxPackageOnBuild=true \
  -p:AppxPackageSigningEnabled=false -p:AppxBundle=Never "-p:AppxPackageDir=$(winpath "$WORK/appx")/" \
  -p:OtomoBundleServer=false "-p:OtomoMsixServerDir=$(winpath "$PUBLISHED/server/$RID")" \
  "-p:Version=$VERSION" "${EXTRA[@]}"

mapfile -t built < <(find "$WORK/appx" -name '*.msix')
(( ${#built[@]} == 1 )) || { echo "expected one .msix in $WORK/appx, found ${#built[@]}" >&2; find "$WORK/appx" >&2; exit 1; }
MSIX_FILE="$OUT/$MSIX_NAME"
rm -f "$OUT/$NAME.msix" "$OUT/$NAME-unsigned.msix"
cp "${built[0]}" "$MSIX_FILE"

if (( SIGNED )); then
  # signtool takes the password only as an argument; it is not echoed, and the runner is ours alone.
  MSYS_NO_PATHCONV=1 "$SIGNTOOL" sign /q /fd SHA256 /f "$(cygpath -w "$PFX")" /p "$WINDOWS_CERT_PASSWORD" \
    /tr "${WINDOWS_TIMESTAMP_URL:-http://timestamp.digicert.com}" /td SHA256 "$(cygpath -w "$MSIX_FILE")"
  MSYS_NO_PATHCONV=1 "$SIGNTOOL" verify /pa /q "$(cygpath -w "$MSIX_FILE")"
fi
echo "msix: $MSIX_FILE ($(du -h "$MSIX_FILE" | cut -f1))"
