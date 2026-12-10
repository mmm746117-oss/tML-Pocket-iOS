#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "${ROOT}"
BUILD="${TML_CONVERTER_BUILD_ROOT:-${ROOT}/build/ios-converter-qualification}"
JOBS="$(sysctl -n hw.ncpu)"
cmake -S ios/qualification -B "${BUILD}/host" \
    -DCMAKE_BUILD_TYPE=Release -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0
cmake --build "${BUILD}/host" --parallel "${JOBS}"
ctest --test-dir "${BUILD}/host" --output-on-failure
cmake -S ios/qualification -B "${BUILD}/device" \
    -DCMAKE_SYSTEM_NAME=iOS -DCMAKE_OSX_SYSROOT=iphoneos \
    -DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=15.0 \
    -DCMAKE_BUILD_TYPE=Release
cmake --build "${BUILD}/device" --target terraria_converter --parallel "${JOBS}"
LIB="${BUILD}/device/converter/libterraria_converter.dylib"
test -f "${LIB}"
xcrun lipo "${LIB}" -verify_arch arm64
xcrun vtool -show-build "${LIB}" | tee "${BUILD}/device-build-info.txt"
grep -Eq 'platform[[:space:]]+IOS([[:space:]]|$)' "${BUILD}/device-build-info.txt"
xcrun nm -gU "${LIB}" | grep '_tml_converter_synthetic_smoke$'
xcrun nm -gU "${LIB}" | grep '_tml_prepare_ios_sounds$'
xcrun nm -gU "${LIB}" | grep '_tml_prepare_ios_art$'
xcrun nm -gU "${LIB}" | grep '_tml_prepare_ios_music$'
xcrun otool -L "${LIB}" | tee "${BUILD}/device-dependencies.txt"
if tail -n +3 "${BUILD}/device-dependencies.txt" | grep -Ev '^[[:space:]]+(/usr/lib/|/System/Library/Frameworks/)'; then
    echo "Unexpected non-system dependency" >&2
    exit 1
fi
echo "PASS: linked arm64 iOS converter qualification library (not device-executed)"
