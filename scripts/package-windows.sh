#!/usr/bin/env bash
# Builds the Windows app packages (spec 21 §6.7, NA-10, D62) into artifacts/packages/, under Git Bash on Windows:
#   otomo-<version>-windows-<arch>.zip              always: the unpackaged app (scripts/publish-desktop.sh), which
#                                                    registers otomo:// for the user at every start
#   otomo-<version>-windows-<arch>.msix             with WINDOWS_CERT_BASE64 and WINDOWS_CERT_PASSWORD: signed
#   otomo-<version>-windows-<arch>-unsigned.msix    without them: for Add-AppxPackage -AllowUnsigned
# Both hold the self-contained app (no .NET or Windows App Runtime needed) with otomo-server in server\<rid>\.
#
# Usage: scripts/package-windows.sh [--rid <rid>] [--version <V>] [--out <folder>] [--no-msix]
#                                   [-- <extra dotnet publish arguments>]
#   --rid       win-x64 (default) or win-arm64
#   --version   the app's version (-p:Version; default: Directory.Build.props), which gives the MSIX version (D46, D62)
#   --out       where the packages go (default: artifacts/packages)
#   --no-msix   the zip only
#   e.g.        scripts/package-windows.sh --version 0.2.0 -- -p:OtomoSpaPrebuiltDir=D:/spa
#
# Signing reads only these environment variables (CI secrets, D46), never files in the repository or arguments:
#   WINDOWS_CERT_BASE64     the code-signing certificate with its private key (.pfx), base64
#   WINDOWS_CERT_PASSWORD   its password
#   WINDOWS_TIMESTAMP_URL   the RFC 3161 time stamp server (default: http://timestamp.digicert.com)
# Both set: the package's publisher is the certificate's subject and signtool signs it; the .pfx goes into a private
# temporary folder deleted on exit. None set: the publisher carries Windows' "unsigned" OID. One set: the script stops.
# Needs Windows with the .NET SDK and the maui workload, PowerShell, tar.exe (System32) and, to sign, the Windows SDK.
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

usage() { sed -n '2,24p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }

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

# --- the zip ----------------------------------------------------------------------------------------------------------
"$ROOT/scripts/publish-desktop.sh" "$RID" "-p:Version=$VERSION" "${EXTRA[@]}"
PUBLISHED="$ROOT/artifacts/desktop/$RID"
[[ -f "$PUBLISHED/Otomo.App.exe" ]] || { echo "missing: $PUBLISHED/Otomo.App.exe" >&2; exit 1; }
[[ -f "$PUBLISHED/wwwroot/index.html" ]] || { echo "missing: $PUBLISHED/wwwroot/index.html" >&2; exit 1; }

NAME="otomo-$NAME_VERSION-windows-$ARCH"
ZIP="$OUT/$NAME.zip"
rm -f "$ZIP"
mkdir -p "$WORK/zip"
cp -R "$PUBLISHED" "$WORK/zip/$NAME"
# One top folder named like the zip, as the server archives (D52).
"$TAR" -a -c -f "$(winpath "$ZIP")" -C "$(winpath "$WORK/zip")" "$NAME"
echo "zip: $ZIP ($(du -h "$ZIP" | cut -f1))"

(( MSIX )) || exit 0

# --- the MSIX ---------------------------------------------------------------------------------------------------------
if (( SIGNED )); then
  mkdir -p "$WORK/cert"
  chmod 700 "$WORK/cert"
  PFX="$WORK/cert/cert.pfx"
  printf '%s' "$WINDOWS_CERT_BASE64" | base64 -d > "$PFX"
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
  SIGNTOOL="$(ls -d "/c/Program Files (x86)/Windows Kits/10/bin/"10.*/x64/signtool.exe 2>/dev/null | sort -V | tail -1)"
  [[ -x "$SIGNTOOL" ]] || { echo "missing: signtool.exe (Windows SDK)" >&2; exit 2; }
  # signtool takes the password only as an argument; it is not echoed, and the runner is ours alone.
  MSYS_NO_PATHCONV=1 "$SIGNTOOL" sign /q /fd SHA256 /f "$(cygpath -w "$PFX")" /p "$WINDOWS_CERT_PASSWORD" \
    /tr "${WINDOWS_TIMESTAMP_URL:-http://timestamp.digicert.com}" /td SHA256 "$(cygpath -w "$MSIX_FILE")"
  MSYS_NO_PATHCONV=1 "$SIGNTOOL" verify /pa /q "$(cygpath -w "$MSIX_FILE")"
fi
echo "msix: $MSIX_FILE ($(du -h "$MSIX_FILE" | cut -f1))"
