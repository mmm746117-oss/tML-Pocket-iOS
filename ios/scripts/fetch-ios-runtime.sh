#!/usr/bin/env bash
set -euo pipefail

RUNTIME_VERSION="${IOS_DOTNET_RUNTIME_VERSION:-11.0.0}"
OUT_DIR="${1:?Usage: fetch-ios-runtime.sh <output-dir>}"
CACHE_DIR="${IOS_CACHE_DIR:-build/ios-cache}"
NUPKG="${CACHE_DIR}/Microsoft.NETCore.App.Runtime.ios-arm64.${RUNTIME_VERSION}.nupkg"
URL="https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.runtime.ios-arm64/${RUNTIME_VERSION}/microsoft.netcore.app.runtime.ios-arm64.${RUNTIME_VERSION}.nupkg"

mkdir -p "${CACHE_DIR}" "${OUT_DIR}"
# Never retain a file from a previous runtime flavor or version in either profile.
rm -rf "${OUT_DIR}/native" "${OUT_DIR}/bcl" "${OUT_DIR}/interpreter"
mkdir -p "${OUT_DIR}/native" "${OUT_DIR}/bcl" \
    "${OUT_DIR}/interpreter/native" "${OUT_DIR}/interpreter/bcl"

if [[ ! -f "${NUPKG}" ]]; then
    echo "[iOS Runtime] Downloading Microsoft.NETCore.App.Runtime.ios-arm64 ${RUNTIME_VERSION}..."
    curl -fsSL "${URL}" -o "${NUPKG}.tmp"
    mv "${NUPKG}.tmp" "${NUPKG}"
else
    echo "[iOS Runtime] Using cached ${NUPKG}"
fi

NUPKG_SHA512="$(openssl dgst -sha512 -binary "${NUPKG}" | openssl base64 -A)"
if [[ "${RUNTIME_VERSION}" == "11.0.0" ]]; then
    expected='VCxVSAjX4xgj1AznhxTV2hKelQT89yOEbS53O5CehxtnX6ZM0ZWm4Qq6AdUvXU47Nub502fOXeBSY+N0L3C+ig=='
    [[ "${NUPKG_SHA512}" == "${expected}" ]] || { echo "NuGet runtime SHA512 mismatch" >&2; exit 1; }
fi
echo "NuGet interpreter ${RUNTIME_VERSION}" > "${OUT_DIR}/interpreter/runtime-source.txt"
TMP_EXTRACT="$(mktemp -d)"
OVERLAY_TMP=""
trap 'rm -rf "${TMP_EXTRACT}"; if [[ -n "${OVERLAY_TMP}" ]]; then rm -rf "${OVERLAY_TMP}"; fi' EXIT

unzip -q -o "${NUPKG}" \
    "runtimes/ios-arm64/native/*.dylib" \
    "runtimes/ios-arm64/lib/net*/*.dll" \
    -d "${TMP_EXTRACT}"

# Copy runtime native dylibs (exclude desktop debugger-only dac/dbi dylibs).
for dylib in "${TMP_EXTRACT}"/runtimes/ios-arm64/native/*.dylib; do
    base="$(basename "${dylib}")"
    case "${base}" in
        libmscordaccore.dylib|libmscordbi.dylib)
            continue
            ;;
        *)
            cp -f "${dylib}" "${OUT_DIR}/interpreter/native/${base}"
            ;;
    esac
done

# Copy managed BCL assemblies (omit the 250 MB R2R dylib so the IPA stays compact).
BCL_SRC="$(find "${TMP_EXTRACT}/runtimes/ios-arm64/lib" -maxdepth 1 -type d -name 'net*' | head -n 1)"
if [[ -z "${BCL_SRC}" ]]; then
    echo "[iOS Runtime] ERROR: Could not locate managed BCL folder in runtime pack." >&2
    exit 1
fi
cp -f "${BCL_SRC}"/*.dll "${OUT_DIR}/interpreter/bcl/"

# The JIT profile uses the same official supporting libraries, but its CoreCLR,
# JIT/interpreter modules and CoreLib are replaced together below. The untouched
# interpreter profile must never receive any file from that overlay.
cp -f "${OUT_DIR}/interpreter/native/"*.dylib "${OUT_DIR}/native/"
cp -f "${OUT_DIR}/interpreter/bcl/"*.dll "${OUT_DIR}/bcl/"

# Build the separate RyuJIT profile (the official profile is interpreter-only).
# A JIT-only qualification artifact must come from the pinned-source build job.
JIT_OVERLAY_KIND="${IOS_CORECLR_JIT_KIND:-mixed}"
case "${JIT_OVERLAY_KIND}" in
    mixed) ;;
    jit-only)
        [[ -n "${IOS_CORECLR_JIT_TARBALL:-}" && -s "${IOS_CORECLR_JIT_TARBALL}" ]] || {
            echo "JIT-only qualification requires an explicit, existing overlay tarball" >&2
            exit 1
        }
        ;;
    *) echo "Unknown JIT overlay kind: ${JIT_OVERLAY_KIND}" >&2; exit 1 ;;
esac
JIT_OVERLAY_URL="${IOS_CORECLR_JIT_URL:-https://github.com/Khuraie/tML-Pocket-iOS/releases/download/coreclr-ios-jit-${RUNTIME_VERSION}/coreclr-ios-arm64-jit-${RUNTIME_VERSION}.tar.gz}"
JIT_OVERLAY_TAR="${IOS_CORECLR_JIT_TARBALL:-${CACHE_DIR}/coreclr-ios-arm64-jit-${RUNTIME_VERSION}.tar.gz}"
if [[ ! -f "${JIT_OVERLAY_TAR}" && -n "${JIT_OVERLAY_URL}" ]]; then
    echo "[iOS Runtime] Checking for RyuJIT-enabled CoreCLR overlay: ${JIT_OVERLAY_URL}"
    if curl -fsSL "${JIT_OVERLAY_URL}" -o "${JIT_OVERLAY_TAR}.tmp"; then
        mv "${JIT_OVERLAY_TAR}.tmp" "${JIT_OVERLAY_TAR}"
    else
        rm -f "${JIT_OVERLAY_TAR}.tmp"
        echo "[iOS Runtime] ERROR: RyuJIT CoreCLR overlay is required for the JIT runtime profile." >&2
        exit 1
    fi
fi

if [[ -f "${JIT_OVERLAY_TAR}" ]]; then
    if [[ "${RUNTIME_VERSION}" == "11.0.0" && -z "${IOS_CORECLR_JIT_TARBALL:-}" && -z "${IOS_CORECLR_JIT_URL:-}" ]]; then
        echo "f4c7516e5e5dd0cf3c00794abbf5927eeb680b57aadbd6be1d0ffea43fc198f3  ${JIT_OVERLAY_TAR}" | shasum -a 256 -c -
    fi
    OVERLAY_TMP="$(mktemp -d)"
    tar -xzf "${JIT_OVERLAY_TAR}" -C "${OVERLAY_TMP}"
    for required in native/libcoreclr.dylib native/libclrjit.dylib bcl/System.Private.CoreLib.dll; do
        [[ -s "${OVERLAY_TMP}/${required}" ]] || { echo "JIT overlay is missing ${required}" >&2; exit 1; }
    done
    if [[ "${JIT_OVERLAY_KIND}" == "jit-only" ]]; then
        [[ ! -e "${OVERLAY_TMP}/native/libclrinterpreter.dylib" ]] || {
            echo "JIT-only overlay unexpectedly contains a separate interpreter" >&2; exit 1;
        }
        rm -f "${OUT_DIR}/native/libclrinterpreter.dylib"
    else
        [[ -s "${OVERLAY_TMP}/native/libclrinterpreter.dylib" ]] || {
            echo "Mixed JIT overlay is missing libclrinterpreter.dylib" >&2; exit 1;
        }
    fi
    cp -f "${OVERLAY_TMP}/native/"*.dylib "${OUT_DIR}/native/"
    cp -f "${OVERLAY_TMP}/bcl/"*.dll "${OUT_DIR}/bcl/"
    rm -rf "${OVERLAY_TMP}"
    if [[ "${JIT_OVERLAY_KIND}" == "jit-only" ]]; then
        echo "JIT-only overlay ${RUNTIME_VERSION}" > "${OUT_DIR}/runtime-source.txt"
    else
        echo "JIT overlay ${RUNTIME_VERSION}" > "${OUT_DIR}/runtime-source.txt"
    fi
    echo "[iOS Runtime] Applied ${JIT_OVERLAY_KIND} RyuJIT overlay from ${JIT_OVERLAY_TAR}."
else
    echo "[iOS Runtime] ERROR: JIT overlay archive is missing." >&2
    exit 1
fi

# Native hashes describe the source files before install-name changes/signing;
# Mach-O UUIDs and BCL hashes are also checked in the final packaged IPA.
python3 - "${OUT_DIR}" "${RUNTIME_VERSION}" "${NUPKG_SHA512}" "${JIT_OVERLAY_TAR}" "${JIT_OVERLAY_KIND}" <<'PY'
import hashlib
import json
import struct
import sys
import uuid
from pathlib import Path

root = Path(sys.argv[1])
overlay_digest = hashlib.sha256(Path(sys.argv[4]).read_bytes()).hexdigest()

def native_identity(path):
    data = path.read_bytes()
    if len(data) < 32 or struct.unpack_from("<I", data)[0] != 0xFEEDFACF:
        raise SystemExit("Runtime native file is not a 64-bit Mach-O: " + str(path))
    commands = struct.unpack_from("<I", data, 16)[0]
    offset = 32
    identifier = None
    for _ in range(commands):
        command, size = struct.unpack_from("<II", data, offset)
        if size < 8 or offset + size > len(data):
            raise SystemExit("Invalid Mach-O load command: " + str(path))
        if command == 0x1B:
            identifier = str(uuid.UUID(bytes=data[offset + 8:offset + 24]))
        offset += size
    if identifier is None:
        raise SystemExit("Runtime native file has no UUID: " + str(path))
    return {"uuid": identifier, "sourceSha256": hashlib.sha256(data).hexdigest()}

for flavor, directory in (("jit", root), ("interpreter", root / "interpreter")):
    manifest = {
        "schemaVersion": 1,
        "flavor": flavor,
        "runtimeVersion": sys.argv[2],
        "nugetSha512": sys.argv[3],
        "jitOverlaySha256": overlay_digest if flavor == "jit" else None,
        "jitOverlayKind": sys.argv[5] if flavor == "jit" else None,
        "native": {path.name: native_identity(path) for path in sorted((directory / "native").glob("*.dylib"))},
        "bcl": {path.name: hashlib.sha256(path.read_bytes()).hexdigest() for path in sorted((directory / "bcl").glob("*.dll"))},
    }
    for required in ("libcoreclr.dylib", "libSystem.Native.dylib"):
        if required not in manifest["native"]:
            raise SystemExit("Runtime profile is missing " + required)
    if "System.Private.CoreLib.dll" not in manifest["bcl"]:
        raise SystemExit("Runtime profile is missing System.Private.CoreLib.dll")
    (directory / "runtime-profile.json").write_text(json.dumps(manifest, indent=2, sort_keys=True) + "\n")
    print("[iOS Runtime] Prepared " + flavor + ": " + str(len(manifest["native"])) +
          " native dylibs and " + str(len(manifest["bcl"])) + " BCL DLLs.")
PY
