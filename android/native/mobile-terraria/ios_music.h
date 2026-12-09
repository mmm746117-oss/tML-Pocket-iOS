#pragma once

#include "converter.h"

namespace terraria {
// Generate the control files for a streaming XACT bank. Audio comes from the
// caller's local resources. Each cue addresses the matching entry in the bank.
void writeIosMusicMetadata(const fs::path &output, std::span<const uint8_t> loopedTracks);
void writeIosMusic(const fs::path &output, std::span<const View> sources, const Progress &progress);
}
