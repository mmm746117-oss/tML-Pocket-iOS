#pragma once

#include "converter.h"
#include <array>

namespace terraria {
// Terraria's PC streaming wave bank uses 70 bytes per channel per block.
constexpr int adpcmBytesPerChannel = 70;
constexpr int adpcmFramesPerBlock = (adpcmBytesPerChannel - 6) * 2;
Bytes encodeMsAdpcm(View pcm, int channels);

// Convert complete blocks as PCM arrives, retaining only the final partial block.
class AdpcmWriter {
public:
    size_t push(std::ostream &output, View pcm, int channels);
    size_t finish(std::ostream &output, int channels);

private:
    std::array<uint8_t, adpcmFramesPerBlock * 4> pending{};
    size_t pendingSize = 0;
};
}
