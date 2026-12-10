#!/usr/bin/env bash
set -euo pipefail

# Qualification only: reproduce the exact upstream source revision used by
# the existing overlay, but eliminate the mixed interpreter build and link patch.
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$ROOT"
WORK="$ROOT/build/jit-only"
SOURCE="$WORK/runtime-src"
STAGE="$WORK/stage"
TAG=v11.0.0
EXPECTED_COMMIT=deae2e32bf0e018e09d64597b7c59b62b73bb3ce
mkdir -p "$WORK"
if [[ ! -d "$SOURCE/.git" ]]; then
    git clone --depth 1 --branch "$TAG" https://github.com/dotnet/runtime.git "$SOURCE"
fi
test "$(git -C "$SOURCE" rev-parse HEAD)" = "$EXPECTED_COMMIT"
test -z "$(git -C "$SOURCE" status --porcelain --untracked-files=no)"
(
    cd "$SOURCE"
    # The iOS MSBuild defaults enable FeatureInterpreter. CMake also supplies
    # a nonempty generator-expression default if FEATURE_INTERPRETER is absent.
    # Turn it off at BOTH layers so neither managed CoreLib nor native linking
    # picks up interpreter code. No upstream source patch is required.
    ./build.sh --os ios --arch arm64 --configuration Release \
        --subset clr.native+clr.corelib --dynamiccodecompiled true \
        -p:FeatureInterpreter=false -p:CMakeArgs=-DFEATURE_INTERPRETER:BOOL=OFF
)
CACHE="$SOURCE/artifacts/obj/coreclr/ios.arm64.Release/CMakeCache.txt"
if ! grep -q '^FEATURE_INTERPRETER:BOOL=OFF"$SOURCE/artifacts/bin/coreclr/ios.arm64.Release"
rm -rf "$STAGE"
mkdir -p "$STAGE/native" "$STAGE/bcl"
for lib in libcoreclr.dylib libclrjit.dylib; do
    test -s "$PRODUCT/$lib"
    cp "$PRODUCT/$lib" "$STAGE/native/$lib"
    lipo -verify_arch arm64 "$STAGE/native/$lib"
done
if [[ -e "$PRODUCT/libclrinterpreter.dylib" ]]; then
    echo "Unexpected separate interpreter in clean runtime output" >&2
    exit 1
fi
CORELIB="$(find "$PRODUCT" -maxdepth 3 -name System.Private.CoreLib.dll -print -quit)"
test -n "$CORELIB" && test -s "$CORELIB"
cp "$CORELIB" "$STAGE/bcl/System.Private.CoreLib.dll"
# Validate the same dispatch implementation as final IPA verification.
nm -U "$STAGE/native/libcoreclr.dylib" > "$WORK/coreclr-symbols.txt"
for symbol in _coreclr_initialize _coreclr_execute_assembly _VSD_ResolveWorker; do
    grep -Eq "[[:space:]]$symbol$" "$WORK/coreclr-symbols.txt"
done
tar -czf "$WORK/coreclr-ios-arm64-jit-only.tar.gz" -C "$STAGE" native bcl
shasum -a 256 "$WORK/coreclr-ios-arm64-jit-only.tar.gz"
 "$CACHE"; then
    echo "Expected explicit FEATURE_INTERPRETER=OFF in native CMake cache" >&2
    exit 1
fi
echo "Verified interpreter disabled at native configuration"
PRODUCT="$SOURCE/artifacts/bin/coreclr/ios.arm64.Release"
rm -rf "$STAGE"
mkdir -p "$STAGE/native" "$STAGE/bcl"
for lib in libcoreclr.dylib libclrjit.dylib; do
    test -s "$PRODUCT/$lib"
    cp "$PRODUCT/$lib" "$STAGE/native/$lib"
    lipo -verify_arch arm64 "$STAGE/native/$lib"
done
if [[ -e "$PRODUCT/libclrinterpreter.dylib" ]]; then
    echo "Unexpected separate interpreter in clean runtime output" >&2
    exit 1
fi
CORELIB="$(find "$PRODUCT" -maxdepth 3 -name System.Private.CoreLib.dll -print -quit)"
test -n "$CORELIB" && test -s "$CORELIB"
cp "$CORELIB" "$STAGE/bcl/System.Private.CoreLib.dll"
# Validate the same dispatch implementation as final IPA verification.
nm -U "$STAGE/native/libcoreclr.dylib" > "$WORK/coreclr-symbols.txt"
for symbol in _coreclr_initialize _coreclr_execute_assembly _VSD_ResolveWorker; do
    grep -Eq "[[:space:]]$symbol$" "$WORK/coreclr-symbols.txt"
done
tar -czf "$WORK/coreclr-ios-arm64-jit-only.tar.gz" -C "$STAGE" native bcl
shasum -a 256 "$WORK/coreclr-ios-arm64-jit-only.tar.gz"
