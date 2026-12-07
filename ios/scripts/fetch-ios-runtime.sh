#!/usr/bin/env bash
set -euo pipefail

RUNTIME_VERSION="${IOS_DOTNET_RUNTIME_VERSION:-11.0.0}"
OUT_DIR="${1:?Usage: fetch-ios-runtime.sh <output-dir>}"
CACHE_DIR="${IOS_CACHE_DIR:-build/ios-cache}"
NUPKG="${CACHE_DIR}/Microsoft.NETCore.App.Runtime.ios-arm64.${RUNTIME_VERSION}.nupkg"
URL="https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.runtime.ios-arm64/${RUNTIME_VERSION}/microsoft.netcore.app.runtime.ios-arm64.${RUNTIME_VERSION}.nupkg"

mkdir -p "${CACHE_DIR}" "${OUT_DIR}/native" "${OUT_DIR}/bcl"

if [[ ! -f "${NUPKG}" ]]; then
    echo "[iOS Runtime] Downloading Microsoft.NETCore.App.Runtime.ios-arm64 ${RUNTIME_VERSION}..."
    curl -fsSL "${URL}" -o "${NUPKG}.tmp"
    mv "${NUPKG}.tmp" "${NUPKG}"
else
    echo "[iOS Runtime] Using cached ${NUPKG}"
fi

if [[ "${RUNTIME_VERSION}" == "11.0.0" ]]; then
    expected='VCxVSAjX4xgj1AznhxTV2hKelQT89yOEbS53O5CehxtnX6ZM0ZWm4Qq6AdUvXU47Nub502fOXeBSY+N0L3C+ig=='
    actual="$(openssl dgst -sha512 -binary "${NUPKG}" | openssl base64 -A)"
    [[ "${actual}" == "${expected}" ]] || { echo "NuGet runtime SHA512 mismatch" >&2; exit 1; }
fi
echo "NuGet interpreter ${RUNTIME_VERSION}" > "${OUT_DIR}/runtime-source.txt"
TMP_EXTRACT="$(mktemp -d)"
trap 'rm -rf "${TMP_EXTRACT}"' EXIT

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
            cp -f "${dylib}" "${OUT_DIR}/native/${base}"
            ;;
    esac
done

# Copy managed BCL assemblies (omit the 250 MB R2R dylib so the IPA stays compact).
BCL_SRC="$(find "${TMP_EXTRACT}/runtimes/ios-arm64/lib" -maxdepth 1 -type d -name 'net*' | head -n 1)"
if [[ -z "${BCL_SRC}" ]]; then
    echo "[iOS Runtime] ERROR: Could not locate managed BCL folder in runtime pack." >&2
    exit 1
fi
cp -f "${BCL_SRC}"/*.dll "${OUT_DIR}/bcl/"

# Overlay RyuJIT + Interpreter CoreCLR build if available (Microsoft's NuGet ios-arm64 pack
# is built with FeatureDynamicCodeCompiled=false / interpreter-only).
JIT_OVERLAY_URL="${IOS_CORECLR_JIT_URL:-https://github.com/Khuraie/tML-Pocket-iOS/releases/download/coreclr-ios-jit-${RUNTIME_VERSION}/coreclr-ios-arm64-jit-${RUNTIME_VERSION}.tar.gz}"
JIT_OVERLAY_TAR="${IOS_CORECLR_JIT_TARBALL:-${CACHE_DIR}/coreclr-ios-arm64-jit-${RUNTIME_VERSION}.tar.gz}"
if [[ ! -f "${JIT_OVERLAY_TAR}" && -n "${JIT_OVERLAY_URL}" ]]; then
    echo "[iOS Runtime] Checking for RyuJIT-enabled CoreCLR overlay: ${JIT_OVERLAY_URL}"
    if curl -fsSL "${JIT_OVERLAY_URL}" -o "${JIT_OVERLAY_TAR}.tmp"; then
        mv "${JIT_OVERLAY_TAR}.tmp" "${JIT_OVERLAY_TAR}"
    else
        rm -f "${JIT_OVERLAY_TAR}.tmp"
        echo "[iOS Runtime] Note: RyuJIT CoreCLR overlay not found; falling back to NuGet interpreter-only CoreCLR."
    fi
fi

if [[ -f "${JIT_OVERLAY_TAR}" ]]; then
    if [[ "${RUNTIME_VERSION}" == "11.0.0" && -z "${IOS_CORECLR_JIT_TARBALL:-}" && -z "${IOS_CORECLR_JIT_URL:-}" ]]; then
        echo "f4c7516e5e5dd0cf3c00794abbf5927eeb680b57aadbd6be1d0ffea43fc198f3  ${JIT_OVERLAY_TAR}" | shasum -a 256 -c -
    fi
    OVERLAY_TMP="$(mktemp -d)"
    tar -xzf "${JIT_OVERLAY_TAR}" -C "${OVERLAY_TMP}"
    if [[ -d "${OVERLAY_TMP}/native" ]]; then
        cp -f "${OVERLAY_TMP}/native/"*.dylib "${OUT_DIR}/native/"
    fi
    if [[ -d "${OVERLAY_TMP}/bcl" ]]; then
        cp -f "${OVERLAY_TMP}/bcl/"*.dll "${OUT_DIR}/bcl/"
    fi
    rm -rf "${OVERLAY_TMP}"
    echo "JIT overlay ${RUNTIME_VERSION}" > "${OUT_DIR}/runtime-source.txt"
    echo "[iOS Runtime] Applied RyuJIT + Interpreter CoreCLR overlay from ${JIT_OVERLAY_TAR}."
fi

echo "[iOS Runtime] Prepared $(ls "${OUT_DIR}/native" | wc -l | tr -d ' ') native dylibs and $(ls "${OUT_DIR}/bcl" | wc -l | tr -d ' ') BCL DLLs."
