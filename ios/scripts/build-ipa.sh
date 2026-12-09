#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "${REPO_ROOT}"

BUILD_ROOT="${IOS_BUILD_ROOT:-${REPO_ROOT}/build/ios}"
NATIVE_BUILD="${BUILD_ROOT}/native"
RUNTIME_STAGE="${BUILD_ROOT}/runtime-stage"
MANAGED_STAGE="${BUILD_ROOT}/managed-stage"
PAYLOAD_DIR="${BUILD_ROOT}/Payload"
APP_DIR="${PAYLOAD_DIR}/tMLPocket.app"
IPA_PATH="${BUILD_ROOT}/tMLPocket-ios-unsigned.ipa"

JOBS="$(sysctl -n hw.ncpu 2>/dev/null || echo 4)"
IOS_SDK="$(xcrun --sdk iphoneos --show-sdk-path)"

echo "=== Host content-import regression tests ==="
TEST_DIR="$(mktemp -d)"
trap 'rm -rf "${TEST_DIR}"' EXIT
xcrun --sdk macosx swiftc -o "${TEST_DIR}/content-tests" ios/app/ZipExtractor.swift ios/app/ContentInventory.swift ios/app/TmodHeader.swift ios/app/QualificationLog.swift ios/tests/ContentPreflightTests.swift
python3 ios/tests/make-fixtures.py "${TEST_DIR}/fixtures"
"${TEST_DIR}/content-tests" "${TEST_DIR}/fixtures"
xcrun --sdk macosx swiftc -o "${TEST_DIR}/resource-store-tests" ios/app/TerrariaResourceStore.swift ios/tests/TerrariaResourceStoreTests.swift
"${TEST_DIR}/resource-store-tests"
python3 ios/tests/test_prepare_terraria_content.py

echo "=== [1/6] Fetching .NET iOS ARM64 CoreCLR runtime ==="
bash ios/scripts/fetch-ios-runtime.sh "${RUNTIME_STAGE}"

echo "=== [2/6] Building managed assemblies (Host, Bootstrap, iOS, optional Patches/Gameplay) ==="
rm -rf "${MANAGED_STAGE}"
mkdir -p "${MANAGED_STAGE}/launcher/MonoMod.iOS"

dotnet publish managed/MobileLauncher.Host/MobileLauncher.Host.csproj \
    -c Release -o "${MANAGED_STAGE}/host-pub"
dotnet publish managed/MobileLauncher.Ios/MobileLauncher.Ios.csproj \
    -c Release -o "${MANAGED_STAGE}/ios-pub"

cp -f "${MANAGED_STAGE}/host-pub/MobileLauncher.Host.dll" "${MANAGED_STAGE}/launcher/"
cp -f "${MANAGED_STAGE}/host-pub/MobileLauncher.Bootstrap.dll" "${MANAGED_STAGE}/launcher/"
cp -f "${MANAGED_STAGE}/host-pub/MobileLauncher.Host.deps.json" "${MANAGED_STAGE}/launcher/" || true
cp -f "${MANAGED_STAGE}/host-pub/MobileLauncher.Host.runtimeconfig.json" "${MANAGED_STAGE}/launcher/" || true

cp -f "${MANAGED_STAGE}/ios-pub/MobileLauncher.Ios.dll" "${MANAGED_STAGE}/launcher/"
for dll in "${MANAGED_STAGE}/ios-pub"/*.dll; do
    base="$(basename "${dll}")"
    if [[ "${base}" != "MobileLauncher.Ios.dll" ]]; then
        cp -f "${dll}" "${MANAGED_STAGE}/launcher/MonoMod.iOS/${base}"
    fi
done

if [[ -f "${REPO_ROOT}/build/game-references/tModLoader.dll" ]]; then
    echo "Found compile-only game references; building MobileLauncher.Patches & MobileLauncher.Gameplay..."
    dotnet build external/tML-Pocket-Patches/MobileLauncher.Patches.csproj -c Release -p:DirectoryBuildPropsPath="${REPO_ROOT}/managed/Directory.Build.props" -o "${MANAGED_STAGE}/patches-pub"
    cp "${MANAGED_STAGE}/patches-pub/MobileLauncher.Patches.dll" "${MANAGED_STAGE}/launcher/"
    dotnet build managed/MobileLauncher.Gameplay/MobileLauncher.Gameplay.csproj -c Release -o "${MANAGED_STAGE}/gameplay-pub"
    cp "${MANAGED_STAGE}/gameplay-pub/MobileLauncher.Gameplay.dll" "${MANAGED_STAGE}/launcher/"
else
    echo "No build/game-references/tModLoader.dll found; building minimal vertical-slice PoC (Patches/Gameplay optional)."
fi

cmake -S ios/qualification -B "${BUILD_ROOT}/converter" -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_SYSTEM_NAME=iOS -DCMAKE_OSX_SYSROOT=iphoneos -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET=15.0
cmake --build "${BUILD_ROOT}/converter" --target terraria_converter --parallel "${JOBS}"

echo "=== [3/6] Cross-compiling iOS native stack (SDL3 Metal, sdl2-compat, FNA3D Metal, FAudio, libmain) ==="
cmake -S ios/native -B "${NATIVE_BUILD}" \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_SYSTEM_NAME=iOS \
    -DCMAKE_OSX_SYSROOT=iphoneos \
    -DCMAKE_OSX_ARCHITECTURES=arm64 \
    -DCMAKE_OSX_DEPLOYMENT_TARGET=15.0 \
    -DCMAKE_MACOSX_RPATH=ON \
    -DCMAKE_INSTALL_NAME_DIR="@rpath"

cmake --build "${NATIVE_BUILD}" --target main FNA3D FAudio-shared SDL2 SDL3-shared -j "${JOBS}"

echo "=== [4/6] Assembling tMLPocket.app bundle and normalizing @rpath install names ==="
rm -rf "${PAYLOAD_DIR}" "${IPA_PATH}"
mkdir -p "${APP_DIR}/Frameworks/Interpreter" "${APP_DIR}/runtime/bcl" \
    "${APP_DIR}/runtime/interpreter/bcl" "${APP_DIR}/launcher"

cp "${BUILD_ROOT}/converter/converter/libterraria_converter.dylib" "${APP_DIR}/Frameworks/"

# The host selects one complete runtime profile before loading support libraries.
cp "${RUNTIME_STAGE}/runtime-source.txt" "${APP_DIR}/runtime/"
cp "${RUNTIME_STAGE}/runtime-profile.json" "${APP_DIR}/runtime/"
cp -f "${RUNTIME_STAGE}/native/"*.dylib "${APP_DIR}/Frameworks/"
cp -f "${RUNTIME_STAGE}/bcl/"*.dll "${APP_DIR}/runtime/bcl/"
cp "${RUNTIME_STAGE}/interpreter/runtime-source.txt" "${APP_DIR}/runtime/interpreter/"
cp "${RUNTIME_STAGE}/interpreter/runtime-profile.json" "${APP_DIR}/runtime/interpreter/"
cp -f "${RUNTIME_STAGE}/interpreter/native/"*.dylib "${APP_DIR}/Frameworks/Interpreter/"
cp -f "${RUNTIME_STAGE}/interpreter/bcl/"*.dll "${APP_DIR}/runtime/interpreter/bcl/"

# Copy managed launcher + MonoMod.iOS
cp -R "${MANAGED_STAGE}/launcher/"* "${APP_DIR}/launcher/"

UI_SRC="${REPO_ROOT}/ui/launcher/dist"
if [[ ! -f "${UI_SRC}/ios-ui.txt" ]]; then
    echo "Build the iOS launcher UI with npm --prefix ui/launcher run build -- --mode ios" >&2
    exit 1
fi
mkdir -p "${APP_DIR}/ui"
cp -R "${UI_SRC}/." "${APP_DIR}/ui/"
find "${APP_DIR}/ui" -name '*.map' -delete

# Preserve distribution notices alongside the linked native components.
NOTICE_DIR="${APP_DIR}/Licenses"
mkdir -p "${NOTICE_DIR}"
cp LICENSE THIRD_PARTY_NOTICES.md "${NOTICE_DIR}/"
cp android/native/mobile-terraria/third-party/pvrtc/LICENSE "${NOTICE_DIR}/PowerVR.txt"
cp external/FNA3D/LICENSE "${NOTICE_DIR}/FNA3D.txt"
cp external/FNA3D/MojoShader/LICENSE.txt "${NOTICE_DIR}/MojoShader.txt"
cp external/FAudio/LICENSE "${NOTICE_DIR}/FAudio.txt"
cp external/tML-Pocket-Patches/LICENSE "${NOTICE_DIR}/tML-Pocket-Patches.txt"
cp "${TML_SDL3_SOURCE_DIR:-${NATIVE_BUILD}/_deps/sdl3-src}/LICENSE.txt" "${NOTICE_DIR}/SDL3.txt"
cp "${NATIVE_BUILD}/_deps/sdl2_compat-src/LICENSE.txt" "${NOTICE_DIR}/sdl2-compat.txt"
DEPS="${BUILD_ROOT}/converter/_deps"
cp "${DEPS}/mobile_lz4-src/lib/LICENSE" "${NOTICE_DIR}/LZ4.txt"
cp "${DEPS}/mobile_vgmstream-src/COPYING" "${NOTICE_DIR}/vgmstream.txt"
cp "${DEPS}/mobile_ogg-src/COPYING" "${NOTICE_DIR}/Ogg.txt"
cp "${DEPS}/mobile_vorbis-src/COPYING" "${NOTICE_DIR}/Vorbis.txt"

# Locate and copy our built native dylibs (dereferencing symlinks into real Mach-O binaries).
copy_native_dylib() {
    local pattern="$1"
    local dest_name="$2"
    local found
    found="$(find "${NATIVE_BUILD}" -type f -name "${pattern}" ! -path '*/CMakeFiles/*' | head -n 1)"
    if [[ -z "${found}" ]]; then
        found="$(find "${NATIVE_BUILD}" -name "${pattern}" ! -path '*/CMakeFiles/*' | head -n 1)"
    fi
    if [[ -z "${found}" ]]; then
        echo "ERROR: Built native library matching '${pattern}' not found under ${NATIVE_BUILD}" >&2
        exit 1
    fi
    cp -fL "${found}" "${APP_DIR}/Frameworks/${dest_name}"
    echo "  Bundled ${dest_name} <- ${found}"
}

copy_native_dylib "libSDL3*.dylib" "libSDL3.dylib"
copy_native_dylib "libSDL2*.dylib" "libSDL2.dylib"
copy_native_dylib "libFNA3D*.dylib" "libFNA3D.dylib"
copy_native_dylib "libFAudio*.dylib" "libFAudio.dylib"
copy_native_dylib "libmain.dylib" "libmain.dylib"

# Normalize install names & dependency paths on every bundled dylib so no host paths remain.
normalize_dylib() {
    local dylib="$1"
    local base
    base="$(basename "${dylib}")"
    local library_dir
    library_dir="$(dirname "${dylib}")"
    local relative_path="${dylib#"${APP_DIR}/Frameworks/"}"
    chmod u+w "${dylib}"
    install_name_tool -id "@rpath/${relative_path}" "${dylib}"
    while IFS= read -r dep; do
        [[ -z "${dep}" ]] && continue
        [[ "${dep}" == "@rpath/${relative_path}" ]] && continue
        case "${dep}" in
            /System/*|/usr/lib/*|@rpath/libswift*.dylib)
                continue
                ;;
        esac
        local dep_base
        dep_base="$(basename "${dep}")"
        if [[ "${dep_base}" == libSDL3*.dylib ]]; then
            dep_base="libSDL3.dylib"
        elif [[ "${dep_base}" == libSDL2*.dylib ]]; then
            dep_base="libSDL2.dylib"
        elif [[ "${dep_base}" == libFNA3D*.dylib ]]; then
            dep_base="libFNA3D.dylib"
        elif [[ "${dep_base}" == libFAudio*.dylib ]]; then
            dep_base="libFAudio.dylib"
        fi
        local replacement
        if [[ -f "${library_dir}/${dep_base}" ]]; then
            replacement="@loader_path/${dep_base}"
        elif [[ "${library_dir}" != "${APP_DIR}/Frameworks" ]]; then
            echo "ERROR: Nested runtime dependency leaves its selected profile: ${relative_path} -> ${dep}" >&2
            exit 1
        else
            replacement="@rpath/${dep_base}"
        fi
        if [[ "${dep}" != "${replacement}" ]]; then
            echo "  Rewriting ${relative_path}: ${dep} -> ${replacement}"
            install_name_tool -change "${dep}" "${replacement}" "${dylib}"
        fi
    done < <(otool -L "${dylib}" | tail -n +2 | awk '{print $1}')
}

while IFS= read -r -d '' dylib; do
    normalize_dylib "${dylib}"
done < <(find "${APP_DIR}/Frameworks" -type f -name '*.dylib' -print0)

echo "=== [5/6] Compiling Swift iOS application ==="
xcrun --sdk iphoneos swiftc \
    -target arm64-apple-ios15.0 \
    -sdk "${IOS_SDK}" \
    -O \
    -import-objc-header "${REPO_ROOT}/ios/native/include/ios_host.h" \
    -L "${APP_DIR}/Frameworks" \
    -lmain \
    -Xlinker -rpath -Xlinker @executable_path/Frameworks \
    -framework UIKit \
    -framework WebKit \
    -framework Foundation \
    -framework UniformTypeIdentifiers \
    -lterraria_converter -lcompression -lz \
    "${REPO_ROOT}/ios/app/AppDelegate.swift" \
    "${REPO_ROOT}/ios/app/IosLauncherState.swift" \
    "${REPO_ROOT}/ios/app/MobileTerrariaPreparation.swift" \
    "${REPO_ROOT}/ios/app/WebLauncherViewController.swift" \
    "${REPO_ROOT}/ios/app/LauncherViewController.swift" \
    "${REPO_ROOT}/ios/app/TmodHeader.swift" \
    "${REPO_ROOT}/ios/app/SystemQualification.swift" \
    "${REPO_ROOT}/ios/app/QualificationLog.swift" \
    "${REPO_ROOT}/ios/app/ContentInventory.swift" \
    "${REPO_ROOT}/ios/app/ZipExtractor.swift" \
    -o "${APP_DIR}/tMLPocket"

cp "${TEST_DIR}/fixtures/deflated.zip" "${APP_DIR}/qualification.zip"
python3 ios/scripts/make-content-inventory.py "${APP_DIR}/pocket-desktop-inventory-v1.txt" "${APP_DIR}/pocket-reference-artwork.tsv"
cp -f "${REPO_ROOT}/ios/app/Info.plist" "${APP_DIR}/Info.plist"
/usr/libexec/PlistBuddy -c "Add :TMLCommit string $(git rev-parse HEAD)" "${APP_DIR}/Info.plist"
if [[ -n "${IOS_BUILD_NUMBER:-}" ]]; then
    /usr/libexec/PlistBuddy -c "Set :CFBundleVersion ${IOS_BUILD_NUMBER}" "${APP_DIR}/Info.plist"
fi
printf 'APPL????' > "${APP_DIR}/PkgInfo"

# Verify zero non-system host paths in the main executable or Frameworks.
echo "=== Verifying Mach-O load commands ==="
otool -L "${APP_DIR}/tMLPocket"
for dylib in "${APP_DIR}/Frameworks/libmain.dylib" "${APP_DIR}/Frameworks/libFNA3D.dylib" "${APP_DIR}/Frameworks/libFAudio.dylib" "${APP_DIR}/Frameworks/libSDL2.dylib" "${APP_DIR}/Frameworks/libSDL3.dylib" "${APP_DIR}/Frameworks/libcoreclr.dylib" "${APP_DIR}/Frameworks/Interpreter/libcoreclr.dylib"; do
    echo "--- $(basename "${dylib}") ---"
    otool -L "${dylib}"
done

# Ad-hoc sign frameworks and app bundle with entitlements (TrollStore honors these directly;
# SideStore/AltStore/LiveContainer re-sign with the user's certificate during sideloading).
while IFS= read -r -d '' dylib; do
    codesign --force --sign - "${dylib}"
done < <(find "${APP_DIR}/Frameworks" -type f -name '*.dylib' -print0)
codesign --force --sign - --entitlements "${REPO_ROOT}/ios/app/entitlements.plist" "${APP_DIR}"

echo "=== [6/6] Packaging unsigned IPA ==="
(cd "${BUILD_ROOT}" && zip -qry "${IPA_PATH}" Payload)
python3 ios/scripts/verify-ipa.py "${IPA_PATH}"
ls -lh "${IPA_PATH}"
echo "Built iOS IPA: ${IPA_PATH}"
