// Synthetic qualification runs on hosts and in the app without game data.
#include "converter.h"
#include "adpcm.h"
#include "fsb5.h"
#include "ios_music.h"
#include "lzx.h"
#include "xnb.h"
#include <array>
#include <cstdio>
#include <cstring>
#include <sstream>

#ifdef TML_CONVERTER_HOST_TOOLS
#include <chrono>
#include <limits>
#include <set>
#include <zlib.h>
#endif

namespace {
void checkFsb5(const terraria::fs::path &root)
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

    auto noLoop = bank;
    noLoop[12] = 16;
    noLoop.erase(noLoop.begin() + 68, noLoop.begin() + 80);
    const std::array<View, 2> music{noLoop, bank};
    const auto musicOutput = root / "music";
    writeIosMusic(musicOutput, music, [](const char *, int, int) {});
    const MappedFile waveBank(musicOutput / "Wave Bank.xwb");
    Reader wave{waveBank.bytes(), 52 + 96};
    require(wave.read<uint32_t>() == (uint32_t(adpcmFramesPerBlock) << 4) &&
        (wave.read<uint32_t>() & 3u) == 2, "One-shot cue did not use streaming ADPCM");
    wave.pos = 52 + 96 + 24 + 4;
    require((wave.read<uint32_t>() & 0x80000003u) == 0x80000000u, "Loop cue did not use precise PCM frames");
    wave.pos += 8;
    require(wave.read<uint32_t>() == 5 && wave.read<uint32_t>() == 7, "XACT changed the loop markers");
    require(fs::file_size(musicOutput / "TerrariaMusic.xgs") > 77 &&
        fs::file_size(musicOutput / "Sound Bank.xsb") > 138, "XACT settings or cues missing");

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

        checkFsb5(root);
        const Bytes pcm(adpcmFramesPerBlock * 2, 0);
        require(encodeMsAdpcm(pcm, 1).size() == adpcmBytesPerChannel,
            "Mono ADPCM block size");
        const Bytes stereo(adpcmFramesPerBlock * 4, 0);
        require(encodeMsAdpcm(stereo, 2).size() == 2 * adpcmBytesPerChannel,
            "Stereo ADPCM block size");
        Bytes musicPcm(adpcmFramesPerBlock * 12 + 4);
        for (size_t i = 0; i < musicPcm.size(); ++i) musicPcm[i] = uint8_t(i * 29);
        AdpcmWriter music;
        std::ostringstream rendered;
        music.push(rendered, View(musicPcm).first(204), 2);
        music.push(rendered, View(musicPcm).subspan(204, 500), 2);
        music.push(rendered, View(musicPcm).subspan(704), 2);
        music.finish(rendered, 2);
        const auto reference = encodeMsAdpcm(musicPcm, 2);
        const auto streamed = rendered.str();
        require(streamed.size() == reference.size() &&
            std::memcmp(streamed.data(), reference.data(), reference.size()) == 0,
            "Streaming XACT ADPCM differs from whole-buffer encoding");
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
        std::puts("PASS: atlas crop, premultiplied RGBA, dimension limit, truncated field, ADPCM mono/stereo, FSB5 Vorbis, streaming XACT and loop markers, LZX, XNB header, missing profile rejection");
        return 0;
    } catch (const std::exception &e) {
        std::fprintf(stderr, "FAIL: %s\n", e.what());
        return 1;
    } catch (...) {
        return 2;
    }
}

#ifdef TML_CONVERTER_HOST_TOOLS

namespace {
using namespace terraria;

uint32_t atlasKey(std::string name)
{
    for (auto &c : name) if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
    return crc32(0, reinterpret_cast<const uint8_t *>(name.data()), name.size());
}

void inspectAtlas(const UnityResources &profile, const char *desktopLayout, bool low)
{
    const Regions regions = readAtlasRegions(profile, low);
    if (low) {
        size_t records = 0, reducedAnimations = 0, changedFrameCounts = 0;
        for (const auto &[key, entries] : regions) {
            for (const auto &record : entries) {
                ++records;
                if (record.divisor == 1 || record.frames.empty()) continue;
                ++reducedAnimations;
                const auto androidColumns = (record.width * record.divisor + record.frameWidth - 1) / record.frameWidth;
                const auto androidRows = (record.height * record.divisor + record.frameHeight - 1) / record.frameHeight;
                if (size_t(androidColumns) * androidRows != record.frames.size()) ++changedFrameCounts;
            }
        }
        std::printf("{\"resolution\":\"low\",\"keys\":%zu,\"recordsParsed\":%zu,"
            "\"reducedAnimations\":%zu,\"differentAndroidFrameCounts\":%zu}\n",
            regions.size(), records, reducedAnimations, changedFrameCounts);
        return;
    }
    std::map<std::string, std::vector<const Region *>> bySheet;
    for (const auto &[key, records] : regions)
        for (const auto &record : records) bySheet[record.sheet].push_back(&record);
    size_t rectangles = 0, animations = 0, reduced = 0, missing = 0, failed = 0;
    uint64_t rgbaBytes = 0;
    for (const auto &[path, records] : bySheet) {
        if (!profile.assets.contains(path)) {
            missing += records.size();
            continue;
        }
        const auto atlas = loadAtlas(profile, path);
        for (const auto *record : records) {
            if (record->divisor != 1 && !record->frames.empty()) {
                ++reduced;
                continue;
            }
            try {
                auto texture = texturePayload(unpackSprite(atlas, *record));
                rgbaBytes += texture.size() - 20;
                if (record->frames.empty()) ++rectangles;
                else ++animations;
            } catch (const std::exception &e) {
                if (failed < 10) std::fprintf(stderr, "%s: %s\n", path.c_str(), e.what());
                ++failed;
            }
        }
    }
    std::printf("{\"resolution\":\"%s\",\"keys\":%zu,\"rectangles\":%zu,\"animations\":%zu,"
        "\"rgbaBytes\":%llu,\"unsupportedReducedAnimations\":%zu,\"missingAtlasRecords\":%zu,\"failed\":%zu}\n",
        low ? "low" : "high", regions.size(), rectangles, animations, static_cast<unsigned long long>(rgbaBytes),
        reduced, missing, failed);

    if (desktopLayout) {
        std::ifstream inventory(desktopLayout);
        std::string path;
        std::getline(inventory, path); // Path, Width, Height header.
        size_t required = 0, direct = 0, exact = 0, missingHash = 0, dimensionMismatch = 0, ambiguous = 0;
        int width, height;
        while (std::getline(inventory, path, '\t') && inventory >> width >> height) {
            inventory.ignore(std::numeric_limits<std::streamsize>::max(), '\n');
            if (!path.starts_with("Images/")) continue;
            ++required;
            auto mobile = "content/" + path;
            for (auto &c : mobile) if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
            if (auto asset = profile.assets.find(mobile); asset != profile.assets.end() && asset->second.type == UnityAsset::Texture) {
                auto texture = profile.texture(asset->second);
                if (texture.width == width && texture.height == height) ++direct;
                else ++dimensionMismatch;
                continue;
            }
            auto relative = fs::path(path.substr(7)).replace_extension(".png");
            auto found = regions.find(atlasKey(relative.generic_string()));
            if (found == regions.end()) found = regions.find(atlasKey(relative.filename().string()));
            if (found == regions.end()) {
                ++missingHash;
                continue;
            }
            const auto count = std::ranges::count_if(found->second, [&](const Region &r) {
                return profile.assets.contains(r.sheet) && r.width * r.divisor == width && r.height * r.divisor == height;
            });
            if (count == 1) ++exact;
            else if (count > 1) ++ambiguous;
            else ++dimensionMismatch;
        }
        require(required > 0, "The desktop layout supplied no image rows");
        std::printf("{\"desktopImages\":%zu,\"directDimensions\":%zu,\"atlasDimensions\":%zu,"
            "\"missingHashes\":%zu,\"sizeOrSheetMismatch\":%zu,\"ambiguous\":%zu}\n",
            required, direct, exact, missingHash, dimensionMismatch, ambiguous);
    }
    require(failed == 0 && missing == 0, "Atlas source reconstruction failed");
}
}

extern "C" __attribute__((visibility("default")))
int tml_inspect_ios_unity(const char *workdir, const char *desktopLayout) noexcept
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
        inspectAtlas(profile, desktopLayout, false);
        inspectAtlas(profile, nullptr, true);
        constexpr std::array<std::string_view, 5> fonts{"combat_crit", "combat_text", "death_text", "item_stack", "mouse_text"};
        size_t fontsDecoded = 0, fontsFailed = 0;
        for (auto font : fonts) {
            try {
                require(!fontPayload(profile, "content/fonts/" + std::string(font)).empty(), "Empty font payload");
                ++fontsDecoded;
            } catch (const std::exception &e) {
                std::fprintf(stderr, "Font %.*s: %s\n", int(font.size()), font.data(), e.what());
                ++fontsFailed;
            }
        }
        std::printf("{\"fontPayloadsDecoded\":%zu,\"fontsFailed\":%zu}\n", fontsDecoded, fontsFailed);
        return failed || fontsFailed ? 1 : 0;
    } catch (const std::exception &e) {
        std::fprintf(stderr, "%s\n", e.what());
        return 1;
    }
}
#endif
