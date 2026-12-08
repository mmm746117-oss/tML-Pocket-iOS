// Experimental qualification only. No game data, import UI or production bridge.
#include "converter.h"
#include "adpcm.h"
#include "fsb5.h"
#include "lzx.h"
#include "xnb.h"
#include <array>
#include <cstdio>

namespace {
void checkFsb5()
{
    using namespace terraria;
    Bytes bank;
    append(bank, "FSB5");
    for (unsigned value : {1u, 1u, 28u, 0u, 8u, 15u})
        put(bank, value);
    bank.resize(60);
    put(bank, (uint64_t{128} << 34) | (8 << 1) | 1, 8);
    put(bank, (3u << 25) | (8 << 1) | 1);
    put(bank, 5);
    put(bank, 11); // Inclusive final frame in the FSB loop chunk.
    put(bank, (11u << 25) | (4 << 1));
    put(bank, 0xcada6a40);
    append(bank, Bytes{1, 0, 0, 1, 0, 0, 0, 0});
    tml_fsb5_info info{};
    size_t bytes = 0;
    auto count = [](const void *, size_t n, void *context) {
        *static_cast<size_t *>(context) += n;
        return 0;
    };
    int rc = tml_decode_fsb5_memory(bank.data(), bank.size(), &info, count, &bytes);
    require(rc == 0 && bytes == 256 && info.channels == 1 && info.rate == 44100 &&
        info.frames == 128 && info.loop_start == 5 && info.loop_length == 7 &&
        info.setup_id == 0xcada6a40, "Synthetic FSB5 Vorbis synthesis or loop metadata");
    auto cancel = [](const void *, size_t, void *) { return 1; };
    require(tml_decode_fsb5_memory(bank.data(), bank.size(), &info, cancel, nullptr) == -2,
        "FSB5 decoder ignored sink cancellation");
    require(tml_decode_fsb5_memory(bank.data(), bank.size() - 1, &info, count, &bytes) == -1,
        "Truncated FSB5 bank accepted");
    bank[94] = bank[95] = 255;
    require(tml_decode_fsb5_memory(bank.data(), bank.size(), &info, count, &bytes) == 0,
        "FSB5 0xffff end marker rejected");
    bank[88] = 0xfe;
    require(tml_decode_fsb5_memory(bank.data(), bank.size(), &info, count, &bytes) == -1,
        "Oversized FSB5 packet accepted");
}
}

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

        checkFsb5();
        const Bytes pcm(adpcmFramesPerBlock * 2, 0);
        require(encodeMsAdpcm(pcm, 1).size() == adpcmBytesPerChannel,
            "Mono ADPCM block size");
        const Bytes stereo(adpcmFramesPerBlock * 4, 0);
        require(encodeMsAdpcm(stereo, 2).size() == 2 * adpcmBytesPerChannel,
            "Stereo ADPCM block size");
        require(!encodeXnbLzx(pcm).empty(), "LZX encoding failed");

        Image atlas(2, 1);
        atlas.rgba = {1, 2, 3, 255, 200, 120, 60, 128};
        Region crop{"fixture", 1, 0, 1, 1, 2, 0, 0, {}};
        auto sprite = unpackSprite(atlas, crop);
        require(sprite.width == 2 && sprite.height == 2, "Atlas crop dimensions");
        const auto texture = texturePayload(std::move(sprite));
        require(texture.size() == 36, "Texture payload size");
        for (size_t i = 20; i < texture.size(); i += 4)
            require(texture[i] == 100 && texture[i + 1] == 60 && texture[i + 2] == 30 &&
                texture[i + 3] == 128, "Atlas crop or premultiplied alpha mismatch");
        crop.x = 2;
        try {
            unpackSprite(atlas, crop);
            throw std::logic_error("Invalid crop accepted");
        } catch (const std::runtime_error &) { }
        try {
            Image oversized(8193, 8193);
            throw std::logic_error("Oversized texture accepted");
        } catch (const std::runtime_error &) { }
        try {
            Reader truncated{View(pcm).first(1)};
            truncated.read<uint32_t>();
            throw std::logic_error("Truncated field accepted");
        } catch (const std::runtime_error &) { }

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
        std::puts("PASS: atlas crop, premultiplied RGBA, dimension limit, truncated field, ADPCM mono/stereo, FSB5 Vorbis, LZX, XNB header, missing profile rejection");
        return 0;
    } catch (const std::exception &e) {
        std::fprintf(stderr, "FAIL: %s\n", e.what());
        return 1;
    } catch (...) {
        return 2;
    }
}

#ifdef TML_CONVERTER_HOST_TOOLS
#include "unity.h"
#include <chrono>
#include <set>

extern "C" __attribute__((visibility("default")))
int tml_inspect_ios_unity(const char *workdir) noexcept
{
    try {
        using namespace terraria;
        const auto start = std::chrono::steady_clock::now();
        UnityResources profile(workdir, [](const char *, int, int) {});
        require(profile.isIos2019(), "Expected the iOS Unity 2019.4.15f1 / serialized v21 profile");
        size_t textures = 0, text = 0, audio = 0, failed = 0;
        uint64_t pixels = 0;
        std::set<const uint8_t *> audioBanks;
        for (const auto &[name, asset] : profile.assets) {
            try {
                switch (asset.type) {
                    case UnityAsset::Texture: {
                        auto image = profile.texture(asset);
                        pixels += uint64_t(image.width) * image.height;
                        ++textures;
                        break;
                    }
                    case UnityAsset::Text:
                        profile.text(asset);
                        ++text;
                        break;
                    case UnityAsset::Audio:
                        audioBanks.insert(profile.audio(asset).data());
                        ++audio;
                        break;
                }
            } catch (const std::exception &e) {
                std::fprintf(stderr, "%s: %s\n", name.c_str(), e.what());
                ++failed;
            }
        }
        const auto seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
        std::printf("{\"texturePathsDecoded\":%zu,\"decodedPixels\":%llu,\"textPathsRead\":%zu,"
            "\"audioPathsResolved\":%zu,\"uniqueAudioBanksResolved\":%zu,\"failed\":%zu,\"seconds\":%.3f}\n",
            textures, static_cast<unsigned long long>(pixels), text, audio, audioBanks.size(), failed, seconds);
        return failed ? 1 : 0;
    } catch (const std::exception &e) {
        std::fprintf(stderr, "%s\n", e.what());
        return 1;
    }
}
#endif
