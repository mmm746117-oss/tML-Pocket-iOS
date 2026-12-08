#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 4 ]]; then
    echo "Usage: $0 TMODLOADER_ZIP SOUND_XNB FRAME_COUNT SAMPLE_RATE" >&2
    exit 2
fi

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
archive="$1"
actual="$(sha256sum < "$archive" | cut -d' ' -f1)"
if [[ "$actual" != 60dd4d8cdbd3ed8c5e0246807214a6b2551810d9fc2262192083082b346a29fc ]]; then
    echo "Expected the official tModLoader v2025.12.3.0 release ZIP" >&2
    exit 2
fi

scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
cp "$repo/tools/FnaSoundProbe/"{FnaSoundProbe.csproj,Program.cs} "$scratch/"
mkdir "$scratch/native"
unzip -q -j "$archive" Libraries/FNA/1.0.0/FNA.dll \
    'Libraries/Native/Linux/*' -d "$scratch/native"
SDL_AUDIODRIVER=dummy SDL_VIDEODRIVER=dummy LD_LIBRARY_PATH="$scratch/native" \
    dotnet run --project "$scratch/FnaSoundProbe.csproj" -c Release \
    -p:FnaProbeNativeDir="$scratch/native" -- "$scratch/native" "$2" "$3" "$4"
