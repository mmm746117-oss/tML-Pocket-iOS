#!/usr/bin/env bash
set -euo pipefail

# Qualification only: use the pinned source revision of the existing overlay,
# but omit interpreter code and the mixed-runtime CMake linkage modification.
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
    # iOS MSBuild defaults enable the interpreter. The native upstream code
    # uses $<${FEATURE_INTERPRETER}:FEATURE_INTERPRETER>, which requires 0/1,
    # not OFF/ON. The explicit 0 also prevents interpreter objects being linked.
    ./build.sh --os ios --arch arm64 --configuration Release \
        --subset clr.native+clr.corelib --dynamiccodecompiled true \
        -p:FeatureInterpreter=false -p:CMakeArgs=-DFEATURE_INTERPRETER:STRING=0
)
CACHE="$SOURCE/artifacts/obj/coreclr/ios.arm64.Release/CMakeCache.txt"
if ! grep -q '^FEATURE_INTERPRETER:STRING=0$' "$CACHE"; then
    echo "Expected explicit FEATURE_INTERPRETER=0 in native CMake cache" >&2
    exit 1
fi
echo "Verified interpreter disabled at native configuration"
PRODUCT="$SOURCE/artifacts/bin/coreclr/ios.arm64.Release"
rm -rf "$STAGE"
mkdir -p "$STAGE/native" "$STAGE/bcl"
for lib in libcoreclr.dylib libclrjit.dylib; do
    if [[ ! -s "$PRODUCT/$lib" ]]; then
        echo "Missing native runtime product: $PRODUCT/$lib" >&2
        ls -la "$PRODUCT" >&2
        exit 1
    fi
    cp "$PRODUCT/$lib" "$STAGE/native/$lib"
    # Apple's lipo takes the input filename before its operation. Use the
    # same exact architecture check as the existing final IPA verifier.
    if [[ "$(xcrun lipo "$STAGE/native/$lib" -archs)" != "arm64" ]]; then
        echo "Expected a single arm64 slice: $STAGE/native/$lib" >&2
        exit 1
    fi
done
if [[ -e "$PRODUCT/libclrinterpreter.dylib" ]]; then
    echo "Unexpected separate interpreter in clean runtime output" >&2
    exit 1
fi
CORELIB="$PRODUCT/IL/System.Private.CoreLib.dll"
if [[ ! -s "$CORELIB" ]]; then
    echo "Missing built System.Private.CoreLib.dll under $PRODUCT" >&2
    exit 1
fi
cp "$CORELIB" "$STAGE/bcl/System.Private.CoreLib.dll"
# Validate the same dispatch implementation as final IPA verification.
xcrun nm -U "$STAGE/native/libcoreclr.dylib" > "$WORK/coreclr-symbols.txt"
for symbol in _coreclr_initialize _coreclr_execute_assembly _VSD_ResolveWorker; do
    if ! grep -Eq "[[:space:]]$symbol$" "$WORK/coreclr-symbols.txt"; then
        echo "Missing required native symbol: $symbol" >&2
        exit 1
    fi
done
tar -czf "$WORK/coreclr-ios-arm64-jit-only.tar.gz" -C "$STAGE" native bcl
shasum -a 256 "$WORK/coreclr-ios-arm64-jit-only.tar.gz"

# Preserve matching symbols for offline crash diagnosis, never in the IPA.
DIAG="$WORK/symbolication"
mkdir -p "$DIAG"
for lib in libcoreclr.dylib libclrjit.dylib; do
    xcrun dwarfdump --uuid "$PRODUCT/$lib" > "$DIAG/$lib.uuid.txt" || true
    xcrun nm -n -U "$PRODUCT/$lib" > "$DIAG/$lib.symbols.txt" || true
    if [[ -s "$PRODUCT/$lib.dwarf" ]]; then
        cp "$PRODUCT/$lib.dwarf" "$DIAG/"
        xcrun dwarfdump --uuid "$DIAG/$lib.dwarf" > "$DIAG/$lib.dwarf.uuid.txt" || true
    fi
done
