// Experimental qualification only. No game data, import UI or production bridge.
#include "converter.h"
#include "adpcm.h"
#include "lzx.h"
#include "xnb.h"
#include <array>
#include <cstdio>

extern "C" __attribute__((visibility("default")))
int tml_converter_synthetic_smoke(const char *workdir) noexcept
{
    try {
        using namespace terraria;
        require(workdir != nullptr, "Missing scratch path");
        const fs::path root(workdir);
        // Caller owns a dedicated, initially nonexistent scratch directory.
        require(!fs::exists(root), "Scratch directory already exists");
        fs::create_directories(root);
        struct Cleanup {
            fs::path path;
            ~Cleanup() { std::error_code ec; fs::remove_all(path, ec); }
        } cleanup{root};

        const Bytes pcm(adpcmFramesPerBlock * 2, 0);
        require(encodeMsAdpcm(pcm, 1).size() == adpcmBytesPerChannel,
            "Mono ADPCM block size");
        const Bytes stereo(adpcmFramesPerBlock * 4, 0);
        require(encodeMsAdpcm(stereo, 2).size() == 2 * adpcmBytesPerChannel,
            "Stereo ADPCM block size");
        require(!encodeXnbLzx(pcm).empty(), "LZX encoding failed");

        constexpr std::array<std::string_view, 1> readers{"SyntheticReader"};
        const auto output = root / "synthetic.xnb";
        writeXnb(output, readers, pcm, false);
        std::ifstream file(output, std::ios::binary);
        std::array<uint8_t, 10> header{};
        require(bool(file.read(reinterpret_cast<char *>(header.data()), header.size())),
            "XNB header missing");
        Reader r{header};
        require(r.read<uint32_t>() == 0x77424e58 && r.read<uint8_t>() == 5,
            "Invalid XNB magic or version");
        r.read<uint8_t>();
        require(r.read<uint32_t>() == fs::file_size(output), "XNB file size mismatch");
        file.close();

        // Link and call the actual converter; missing inventory must fail
        // before any conversion output is published.
        bool rejected = false;
        try {
            convert(root / "missing", root / "result", [](const char *, int, int) {});
        } catch (const std::exception &e) {
            rejected = std::string_view(e.what()) == "Resource inventory is missing";
        }
        require(rejected && !fs::exists(root / "result"), "Missing profile not rejected");
        std::puts("PASS: ADPCM mono/stereo, LZX, XNB header, missing profile rejection");
        return 0;
    } catch (const std::exception &e) {
        std::fprintf(stderr, "FAIL: %s\n", e.what());
        return 1;
    } catch (...) {
        return 2;
    }
}
