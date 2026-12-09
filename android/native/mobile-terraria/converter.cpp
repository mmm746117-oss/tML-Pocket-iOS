#include "control_art.h"
#include "adpcm.h"
#include "fsb5.h"
#ifdef TML_CONVERTER_IOS_IMPORT
#include "ios_music.h"
#endif

#include <array>
#include <charconv>
#include <cstdio>
#include <exception>
#include <limits>
#include <list>
#include <set>
#include <unordered_set>
#include <zlib.h>

namespace terraria {
namespace {
constexpr std::array<std::string_view, 1> textureReaders{"Microsoft.Xna.Framework.Content.Texture2DReader"};
constexpr std::array<std::string_view, 1> soundReaders{"Microsoft.Xna.Framework.Content.SoundEffectReader"};
constexpr std::array<std::string_view, 8> fontReaders{
    "ReLogic.Graphics.DynamicSpriteFontReader, ReLogic",
    "Microsoft.Xna.Framework.Content.Texture2DReader",
    "Microsoft.Xna.Framework.Content.ListReader`1[[Microsoft.Xna.Framework.Rectangle, FNA]]",
    "Microsoft.Xna.Framework.Content.ListReader`1[[System.Char, mscorlib]]",
    "Microsoft.Xna.Framework.Content.ListReader`1[[Microsoft.Xna.Framework.Vector3, FNA]]",
    "Microsoft.Xna.Framework.Content.RectangleReader",
    "Microsoft.Xna.Framework.Content.CharReader",
    "Microsoft.Xna.Framework.Content.Vector3Reader",
};
uint32_t key(std::string name)
{
    for (auto &c : name) if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
    return crc32(0, reinterpret_cast<const uint8_t *>(name.data()), name.size());
}

struct Required {
    std::string path;
    int width, height;
};

std::string mobileResourcePath(const std::string &name)
{
    auto path = "content/" + name.substr(0, name.size() - 4);
    for (auto &c : path) if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
    return path;
}

std::vector<Required> inventory(const fs::path &path)
{
    std::ifstream input(path, std::ios::binary);
    require(input.is_open(), "Resource inventory is missing");
    std::vector<Required> result;
    std::string name;
    int width, height;
    while (std::getline(input, name, '\t')) {
        require(bool(input >> width >> height) && input.get() == '\n', "Invalid resource inventory");
        result.push_back({name, width, height});
    }
    require(!result.empty(), "Empty resource inventory");
    return result;
}

struct Audio {
    tml_fsb5_info info{};
    Bytes samples;
};

Audio decode(View fsb, size_t limit = std::numeric_limits<size_t>::max(),
             const std::function<bool()> &cancelled = {})
{
    Audio result{};
    struct DecodeState {
        Bytes &samples;
        size_t limit;
        const std::function<bool()> &cancelled;
    } state{result.samples, limit, cancelled};
    auto collect = [](const void *pcm, size_t size, void *context) -> int {
        try {
            auto &state = *static_cast<DecodeState *>(context);
            if (size > state.limit - state.samples.size() || (state.cancelled && state.cancelled())) return -1;
            append(state.samples, View(static_cast<const uint8_t *>(pcm), size));
            return 0;
        } catch (...) {
            return -1;
        }
    };
    require(tml_decode_fsb5_memory(fsb.data(), fsb.size(), &result.info, collect, &state) == 0,
        "Invalid, unsupported or unreadable FSB5 audio");
    return result;
}

Bytes soundPayload(const Audio &audio)
{
    Bytes output;
    const uint32_t alignment = audio.info.channels * 2;
    put(output, 18);
    put(output, 1, 2);
    put(output, audio.info.channels, 2);
    put(output, audio.info.rate);
    put(output, audio.info.rate * alignment);
    put(output, alignment, 2);
    put(output, 16, 2);
    put(output, 0, 2); // PCM WAVEFORMATEX has no extension.
    put(output, audio.samples.size());
    append(output, audio.samples);
    put(output, audio.info.loop_start);
    put(output, audio.info.loop_length);
    put(output, uint64_t(audio.info.frames) * 1000 / audio.info.rate);
    return output;
}

std::vector<int> musicOrder(View soundBank)
{
    Reader bank{soundBank};
    require(bank.read<uint32_t>() == 0x4b424453 && bank.read<uint16_t>() == 46 &&
        bank.read<uint16_t>() == 43, "Unsupported XACT sound bank");
    bank.pos = 19;
    const auto simple = bank.read<uint16_t>();
    const auto complex = bank.read<uint16_t>();
    bank.pos = 27;
    require(simple > 0 && !complex && bank.read<uint8_t>() == 1 && bank.read<uint16_t>() == simple,
        "Expected a single XACT wave bank");
    bank.pos = 34;
    const auto cues = bank.read<uint32_t>();
    bank.pos += 20;
    const auto waveBank = bank.read<uint32_t>();
    bank.pos += 4;
    const auto names = bank.read<uint32_t>();
    const auto sounds = bank.read<uint32_t>();
    require(waveBank >= 138 && waveBank <= sounds && sounds <= cues && cues <= names &&
        uint64_t(cues) + 5 * simple <= names && uint64_t(names) + 6 * simple <= soundBank.size(),
        "Invalid XACT sound bank offsets");
    Reader waveName{slice(soundBank, waveBank, 64)};
    require(waveName.string() == "Wave Bank", "Unexpected XACT wave bank name");
    std::vector<int> order(simple);
    std::set<int> numbers;
    for (int i = 0; i < simple; ++i) {
        bank.pos = cues + 5 * i;
        require(bank.read<uint8_t>() == 4, "Unsupported XACT cue");
        const auto sound = bank.read<uint32_t>();
        bank.pos = names + 6 * i;
        const auto nameOffset = bank.read<uint32_t>();
        require(nameOffset < soundBank.size() && sound >= sounds && uint64_t(sound) + 12 <= cues,
            "Invalid XACT cue offsets");
        bank.pos = nameOffset;
        const auto name = bank.string();
        require(name.starts_with("Music_"), "Unexpected XACT cue name");
        int number = 0;
        auto parsed = std::from_chars(name.data() + 6, name.data() + name.size(), number);
        require(parsed.ec == std::errc{} && parsed.ptr == name.data() + name.size() && number > 0 &&
            numbers.insert(number).second, "Invalid XACT music number");
        bank.pos = sound;
        require(!(bank.read<uint8_t>() & 1), "Unsupported XACT sound type");
        bank.pos = sound + 9;
        const auto slot = bank.read<uint16_t>();
        require(bank.read<uint8_t>() == 0 && slot < order.size() && !order[slot], "Invalid XACT wave slot");
        order[slot] = number;
    }
    return order;
}

struct EncodedMusic {
    tml_fsb5_info info;
    size_t bytes;
    bool pcm;
};

EncodedMusic encodeMusic(View source, std::ostream &output, bool preserveLoops,
    size_t limit, const std::function<void()> &checkpoint)
{
    struct Conversion {
        std::ostream &output;
        AdpcmWriter writer;
        tml_fsb5_info info{};
        bool preserveLoops;
        size_t limit;
        const std::function<void()> &checkpoint;
        size_t written = 0;
        std::exception_ptr error;
    } state{output, {}, {}, preserveLoops, limit, checkpoint};
    auto encode = [](const void *bytes, size_t size, void *context) {
        auto &state = *static_cast<Conversion *>(context);
        try {
            if (state.checkpoint) state.checkpoint();
            const View pcm(static_cast<const uint8_t *>(bytes), size);
            if (state.preserveLoops && state.info.loop_length) {
                require(size <= state.limit - state.written, "XACT wave bank size limit exceeded");
                write(state.output, pcm);
                state.written += size;
            } else {
                state.written += state.writer.push(state.output, pcm, state.info.channels);
                require(state.written <= state.limit, "XACT wave bank size limit exceeded");
            }
            return 0;
        } catch (...) {
            state.error = std::current_exception();
            return -1;
        }
    };
    const int rc = tml_decode_fsb5_memory(source.data(), source.size(), &state.info, encode, &state);
    if (state.error) std::rethrow_exception(state.error);
    require(rc == 0, "Unable to decode FSB5 music");
    const bool pcm = preserveLoops && state.info.loop_length;
    if (!pcm) state.written += state.writer.finish(output, state.info.channels);
    require(state.written > 0 && state.written <= limit, "Invalid XACT track size");
    return {state.info, state.written, pcm};
}

std::vector<uint8_t> writeMusicWaveBank(const fs::path &content, std::span<const View> sources,
    const Progress &progress, std::unordered_set<uint32_t> &audioSetupIds, bool mobile)
{
    constexpr uint32_t alignment = 2048, headerSize = 52, bankInfoSize = 96, entrySize = 24;
    const std::array<uint8_t, alignment> zeros{};
    const auto aligned = [](uint64_t size) { return (size + alignment - 1) / alignment * alignment; };
    const uint32_t metadataEnd = headerSize + bankInfoSize + sources.size() * entrySize;
    const uint32_t dataStart = aligned(metadataEnd);
    fs::create_directories(content);
    auto bank = outputFile(content / "Wave Bank.xwb");
    bank.seekp(dataStart);
    Bytes entries;
    uint32_t offset = 0;
    std::vector<uint8_t> loops;
    for (size_t i = 0; i < sources.size(); ++i) {
        const auto checkpoint = [&] { progress("music", i, sources.size()); };
        checkpoint();
        const auto [info, encodedBytes, pcm] = encodeMusic(sources[i], bank, mobile,
            std::numeric_limits<uint32_t>::max() - dataStart - offset, mobile ? checkpoint : std::function<void()>{});
        if (info.setup_id) audioSetupIds.insert(info.setup_id);
        require(info.rate > 0 && info.rate < (1 << 18), "Unsupported XACT sample rate");
        const uint32_t frames = pcm ? encodedBytes / (2 * info.channels)
            : encodedBytes / (adpcmBytesPerChannel * info.channels) * adpcmFramesPerBlock;
        require(frames > 0 && frames < (1 << 28), "XACT track exceeds the sample limit");
        const uint64_t length = aligned(encodedBytes);
        require(dataStart + offset + length < (1ull << 32), "XACT wave bank size limit exceeded");
        constexpr uint32_t adpcmTag = 2;
        const uint32_t waveFormat = pcm ? (1u << 31) | uint32_t(2 * info.channels) << 23
            : adpcmTag | uint32_t(adpcmBytesPerChannel - 22) << 23;
        const uint32_t format = waveFormat | uint32_t(info.channels) << 2 | uint32_t(info.rate) << 5;
        const uint32_t loopStart = pcm ? info.loop_start : 0;
        const uint32_t loopLength = mobile ? info.loop_length : frames;
        require(loopStart <= frames && loopLength <= frames - loopStart, "Invalid XACT loop range");
        for (uint32_t field : {frames << 4, format, offset, uint32_t(encodedBytes), loopStart, loopLength}) put(entries, field);
        loops.push_back(loopLength != 0);
        write(bank, View(zeros).first(length - encodedBytes));
        offset += length;
    }
    Bytes metadata;
    append(metadata, "WBND");
    for (uint32_t field : {46u, 44u, headerSize, bankInfoSize, headerSize + bankInfoSize,
        uint32_t(entries.size()), metadataEnd, 0u, 0u, 0u, dataStart, offset}) put(metadata, field);
    put(metadata, 1);
    put(metadata, sources.size());
    append(metadata, "Wave Bank");
    metadata.resize(headerSize + 8 + 64);
    for (uint32_t field : {entrySize, 64u, alignment, 0u, 0u, 0u}) put(metadata, field);
    append(metadata, entries);
    bank.seekp(0);
    write(bank, metadata);
    bank.close();
    if (mobile) progress("music", sources.size(), sources.size());
    return loops;
}

int music(const UnityResources &unity, const fs::path &workspace, const fs::path &content,
    const Progress &progress, std::unordered_set<uint32_t> &audioSetupIds)
{
    MappedFile settings(workspace / "TerrariaMusic.xgs");
    Reader settingsReader{settings.bytes()};
    require(settings.bytes().size() >= 77 && settingsReader.read<uint32_t>() == 0x46534758 &&
        settingsReader.read<uint16_t>() == 46 && settingsReader.read<uint16_t>() == 42,
        "Unsupported XACT settings");
    MappedFile soundBank(workspace / "Sound Bank.xsb");
    const auto tracks = musicOrder(soundBank.bytes());
    std::vector<View> sources;
    for (int number : tracks) sources.push_back(unity.audio(unity.get("content/music/music_" + std::to_string(number))));
    writeMusicWaveBank(content, sources, progress, audioSetupIds, false);
    save(content / "TerrariaMusic.xgs", settings.bytes());
    save(content / "Sound Bank.xsb", soundBank.bytes());
    return tracks.size();
}

struct AtlasAlias {
    std::string_view desktopPath, mobilePath;
};

// The mobile atlas indexes these NPC textures under their town profile names.
constexpr AtlasAlias atlasAliases[] = {
    {"Images/NPC_107.xnb", "TownNPCs/GoblinTinkerer_Default.png"},
    {"Images/NPC_108.xnb", "TownNPCs/Wizard_Default.png"},
    {"Images/NPC_108_Alt_1.xnb", "TownNPCs/Wizard_Default_Party.png"},
    {"Images/NPC_124.xnb", "TownNPCs/Mechanic_Default.png"},
    {"Images/NPC_124_Alt_1.xnb", "TownNPCs/Mechanic_Default_Party.png"},
    {"Images/NPC_142.xnb", "TownNPCs/Santa_Default.png"},
    {"Images/NPC_142_Alt_1.xnb", "TownNPCs/Santa_Default_Party.png"},
    {"Images/NPC_160.xnb", "TownNPCs/Truffle_Default.png"},
    {"Images/NPC_17.xnb", "TownNPCs/Merchant_Default.png"},
    {"Images/NPC_178.xnb", "TownNPCs/Steampunker_Default.png"},
    {"Images/NPC_178_Alt_1.xnb", "TownNPCs/Steampunker_Default_Party.png"},
    {"Images/NPC_17_Alt_1.xnb", "TownNPCs/Merchant_Default_Party.png"},
    {"Images/NPC_18.xnb", "TownNPCs/Nurse_Default.png"},
    {"Images/NPC_18_Alt_1.xnb", "TownNPCs/Nurse_Default_Party.png"},
    {"Images/NPC_19.xnb", "TownNPCs/ArmsDealer_Default.png"},
    {"Images/NPC_20.xnb", "TownNPCs/Dryad_Default.png"},
    {"Images/NPC_207.xnb", "TownNPCs/DyeTrader_Default.png"},
    {"Images/NPC_207_Alt_1.xnb", "TownNPCs/DyeTrader_Default_Party.png"},
    {"Images/NPC_208.xnb", "TownNPCs/PartyGirl_Default.png"},
    {"Images/NPC_209.xnb", "TownNPCs/Cyborg_Default.png"},
    {"Images/NPC_209_Alt_1.xnb", "TownNPCs/Cyborg_Default_Party.png"},
    {"Images/NPC_22.xnb", "TownNPCs/Guide_Default.png"},
    {"Images/NPC_227.xnb", "TownNPCs/Painter_Default.png"},
    {"Images/NPC_227_Alt_1.xnb", "TownNPCs/Painter_Default_Party.png"},
    {"Images/NPC_228.xnb", "TownNPCs/WitchDoctor_Default.png"},
    {"Images/NPC_229.xnb", "TownNPCs/Pirate_Default.png"},
    {"Images/NPC_229_Alt_1.xnb", "TownNPCs/Pirate_Default_Party.png"},
    {"Images/NPC_353.xnb", "TownNPCs/Stylist_Default.png"},
    {"Images/NPC_353_Alt_1.xnb", "TownNPCs/Stylist_Default_Party.png"},
    {"Images/NPC_368.xnb", "TownNPCs/TravelingMerchant_Default.png"},
    {"Images/NPC_368_Alt_1.xnb", "TownNPCs/TravelingMerchant_Default_Party.png"},
    {"Images/NPC_369.xnb", "TownNPCs/Angler_Default.png"},
    {"Images/NPC_369_Alt_1.xnb", "TownNPCs/Angler_Default_Party.png"},
    {"Images/NPC_37.xnb", "TownNPCs/OldMan_Default.png"},
    {"Images/NPC_38_Alt_1.xnb", "TownNPCs/Demolitionist_Default_Party.png"},
    {"Images/NPC_441.xnb", "TownNPCs/TaxCollector_Default.png"},
    {"Images/NPC_441_Alt_1.xnb", "TownNPCs/TaxCollector_Default_Party.png"},
    {"Images/NPC_453.xnb", "TownNPCs/SkeletonMerchant_Default.png"},
    {"Images/NPC_453_Alt_1.xnb", "TownNPCs/SkeletonMerchant_Default_Party.png"},
    {"Images/NPC_54.xnb", "TownNPCs/Clothier_Default.png"},
    {"Images/NPC_54_Alt_1.xnb", "TownNPCs/Clothier_Default_Party.png"},
    {"Images/NPC_588.xnb", "TownNPCs/Golfer_Default.png"},
    {"Images/NPC_588_Alt_1.xnb", "TownNPCs/Golfer_Default_Party.png"},
    {"Images/NPC_633.xnb", "TownNPCs/BestiaryGirl_Default.png"},
    {"Images/NPC_633_Alt_1.xnb", "TownNPCs/BestiaryGirl_Default_Transformed.png"},
    {"Images/NPC_633_Alt_2.xnb", "TownNPCs/BestiaryGirl_Default_Transformed.png"},
    {"Images/NPC_637.xnb", "TownNPCs/Cat_Siamese.png"},
    {"Images/NPC_638.xnb", "TownNPCs/Dog_Labrador.png"},
    {"Images/NPC_656.xnb", "TownNPCs/Bunny_White.png"},
    {"Images/NPC_663.xnb", "TownNPCs/Princess_Default.png"},
    {"Images/NPC_670.xnb", "TownNPCs/SlimeBlue_Default.png"},
    {"Images/NPC_678.xnb", "TownNPCs/SlimeGreen_Default.png"},
    {"Images/NPC_679.xnb", "TownNPCs/SlimeOld_Default.png"},
    {"Images/NPC_680.xnb", "TownNPCs/SlimePurple_Default.png"},
    {"Images/NPC_681.xnb", "TownNPCs/SlimeRainbow_Default.png"},
    {"Images/NPC_682.xnb", "TownNPCs/SlimeRed_Default.png"},
    {"Images/NPC_683.xnb", "TownNPCs/SlimeYellow_Default.png"},
    {"Images/NPC_684.xnb", "TownNPCs/SlimeCopper_Default.png"},
};

struct AtlasHashAlias {
    std::string_view desktopPath;
    uint32_t spriteHash;
};

// These atlas records have the target dimensions and matching premultiplied pixels.
constexpr AtlasHashAlias atlasHashAliases[] = {
    {"Images/Background_276.xnb", 0xe326a66f},
    {"Images/NPC_363.xnb", 0xda796757},
    {"Images/NPC_365.xnb", 0x553992f7},
    {"Images/NPC_373.xnb", 0x1125b4f2},
    {"Images/NPC_565.xnb", 0x36e9a7cd},
    {"Images/NPC_567.xnb", 0x4c29f4ad},
    {"Images/NPC_573.xnb", 0x72f581c8},
    {"Images/NPC_577.xnb", 0x87752708},
    {"Images/NPC_603.xnb", 0x5e18abed},
    {"Images/NPC_609.xnb", 0x14a8b34c},
    {"Images/UI/DisplaySlots_4.xnb", 0xfa94b98c},
    {"Images/UI/DisplaySlots_5.xnb", 0xbd34c35c},
};

// The same PE sprites back the launcher's mobile list and search controls.
constexpr AtlasHashAlias uiIconAliases[] = {
    {"Images/UI/ButtonDelete.xnb", 0x0bde99f1},
    {"Images/UI/ButtonPlay.xnb", 0x9c60fdad},
    {"Images/UI/ButtonRename.xnb", 0x11a35941},
    {"Images/UI/ButtonSeed.xnb", 0xd361f275},
    {"Images/UI/SearchCancel.xnb", 0x8bbb7e6a},
};

// PE shares indexed background pixels across variants and keeps each variant's palette.
constexpr AtlasAlias backgroundPaletteSources[] = {
    {"Images/Background_10.xnb", "background_30.png"},
    {"Images/Background_102.xnb", "background_104.png"},
    {"Images/Background_103.xnb", "background_104.png"},
    {"Images/Background_11.xnb", "background_31.png"},
    {"Images/Background_16.xnb", "background_15.png"},
    {"Images/Background_177.xnb", "background_275.png"},
    {"Images/Background_208.xnb", "background_207.png"},
    {"Images/Background_211.xnb", "background_213.png"},
    {"Images/Background_212.xnb", "background_213.png"},
    {"Images/Background_23.xnb", "background_22.png"},
    {"Images/Background_24.xnb", "background_22.png"},
    {"Images/Background_25.xnb", "background_22.png"},
    {"Images/Background_48.xnb", "background_46.png"},
    {"Images/Background_50.xnb", "background_52.png"},
    {"Images/Background_51.xnb", "background_52.png"},
    {"Images/Background_57.xnb", "background_56.png"},
    {"Images/Background_58.xnb", "background_56.png"},
    {"Images/Background_61.xnb", "background_60.png"},
    {"Images/Background_9.xnb", "background_29.png"},
    {"Images/Background_97.xnb", "background_95.png"},
};

Image sharedPaletteTexture(const UnityResources &unity, const Regions &regions, const Region &target,
    const Required &item)
{
    const auto background = std::ranges::find(backgroundPaletteSources, item.path, &AtlasAlias::desktopPath);
    const bool water = item.path.starts_with("Images/Misc/water_") && item.width == 48 && item.height == 1360;
    require(background != std::end(backgroundPaletteSources) || water, "Missing PE atlas image");
    const auto sourceName = water ? "misc/water_0.png" : std::string(background->mobilePath);
    const auto source = regions.find(key(sourceName));
    require(source != regions.end() && source->second.size() == 1, "Missing or ambiguous shared PE atlas image");
    const auto &region = source->second.front();
    auto indices = unpackSprite(unity.texture(unity.get(region.sheet)), region);
    const auto palette = unity.texture(unity.get(target.sheet + "_p"));
    require(palette.width == 256 && palette.height == 1 && indices.width == item.width &&
        target.width * target.divisor == item.width && target.height * target.divisor == item.height,
        "Unexpected shared PE atlas dimensions");
    const bool extendBottom = item.path == "Images/Background_208.xnb" && indices.height == 400 && item.height == 464;
    require(indices.height == item.height || extendBottom, "Unexpected shared PE atlas height");

    Image result(item.width, item.height);
    for (size_t i = 0; i < indices.rgba.size(); i += 4)
        std::copy_n(palette.rgba.data() + palette.offset(indices.rgba[i + 3], 0), 4, result.rgba.data() + i);
    if (extendBottom) {
        const auto row = result.rgba.data() + result.offset(0, indices.height - 1);
        for (int x = 1; x < result.width; ++x)
            require(std::equal(row, row + 4, row + x * 4), "PE background does not end in a solid row");
        for (int y = indices.height; y < result.height; ++y)
            std::copy_n(row, size_t(result.width) * 4, result.rgba.data() + result.offset(0, y));
    }
    return result;
}

Image repackSunflower(const Image &image)
{
    constexpr int frames = 19;
    constexpr int mobileFrameHeight = 54, targetFrameHeight = 53;
    require(image.width == 52 && image.height == 1028, "Unexpected PE sunflower frame layout");
    Image result(image.width, frames * targetFrameHeight);
    const auto checkPadding = [&](int row) {
        for (int x = 0; x < image.width; ++x)
            require(image.rgba[image.offset(x, row) + 3] == 0, "PE sunflower frame padding is not transparent");
    };
    for (int frame = 0; frame < frames; ++frame) {
        checkPadding(frame * mobileFrameHeight);
        const auto source = image.rgba.data() + image.offset(0, frame * mobileFrameHeight + 1);
        const auto target = result.rgba.data() + result.offset(0, frame * targetFrameHeight);
        std::copy_n(source, size_t(image.width) * targetFrameHeight * 4, target);
    }
    for (int row = frames * mobileFrameHeight; row < image.height; ++row) checkPadding(row);
    return result;
}

struct MinimapLayout {
    std::string_view name;
    std::array<int, 4> mobileOpening, targetOpening;
};

constexpr MinimapLayout minimapLayouts[] = {
    {"Default", {20, 18, 252, 160}, {8, 14, 240, 246}},
    {"Golden", {18, 16, 254, 162}, {8, 8, 244, 244}},
    {"Leaf", {26, 22, 246, 160}, {22, 22, 246, 250}},
    {"Remix", {20, 18, 252, 160}, {10, 10, 242, 242}},
    {"Retro", {20, 18, 252, 160}, {10, 10, 242, 242}},
    {"Sticks", {22, 20, 250, 160}, {12, 12, 240, 242}},
    {"StoneGold", {18, 16, 254, 160}, {12, 12, 248, 248}},
    {"TwigLeaf", {20, 20, 252, 152}, {32, 20, 246, 242}},
    {"Valkyrie", {20, 24, 252, 160}, {10, 16, 242, 242}},
};

Image fitSlices(const Image &image, int width, int height,
    const std::array<int, 4> &sourceOpening, const std::array<int, 4> &targetOpening)
{
    const std::array srcX{0, sourceOpening[0], sourceOpening[2], image.width};
    const std::array srcY{0, sourceOpening[1], sourceOpening[3], image.height};
    const std::array dstX{0, targetOpening[0], targetOpening[2], width};
    const std::array dstY{0, targetOpening[1], targetOpening[3], height};
    require(srcX[2] < image.width && srcY[2] < image.height && dstX[2] < width && dstY[2] < height,
        "Unexpected sliced texture dimensions");
    Image result(width, height);
    const auto sample = [](int pos, const auto &src, const auto &dst) {
        const int segment = pos < dst[1] ? 0 : pos < dst[2] ? 1 : 2;
        return src[segment] + (pos - dst[segment]) * (src[segment + 1] - src[segment]) /
            (dst[segment + 1] - dst[segment]);
    };
    for (int y = 0; y < height; ++y) {
        const int sy = sample(y, srcY, dstY);
        for (int x = 0; x < width; ++x) {
            const int sx = sample(x, srcX, dstX);
            std::copy_n(image.rgba.data() + image.offset(sx, sy), 4, result.rgba.data() + result.offset(x, y));
        }
    }
    return result;
}

Image fitIcon(const Image &image, int width, int height)
{
    Image result(width, height);
    const double scale = std::min({1.0, double(width) / image.width, double(height) / image.height});
    const int iconWidth = std::max(1, int(image.width * scale));
    const int iconHeight = std::max(1, int(image.height * scale));
    const int left = (width - iconWidth) / 2, top = (height - iconHeight) / 2;
    for (int y = 0; y < iconHeight; ++y) {
        for (int x = 0; x < iconWidth; ++x) {
            const int sx = (2 * x + 1) * image.width / (2 * iconWidth);
            const int sy = (2 * y + 1) * image.height / (2 * iconHeight);
            std::copy_n(image.rgba.data() + image.offset(sx, sy), 4, result.rgba.data() + result.offset(left + x, top + y));
        }
    }
    return result;
}

Image fitBestiaryStat(const Image &image, int width, int height)
{
    // The desktop UI right-aligns the stat text within the texture's full width.
    Image result(width, height);
    const auto icon = fitIcon(image, 30, height);
    for (int y = 0; y < height; ++y)
        std::copy_n(icon.rgba.data() + icon.offset(0, y), size_t(icon.width) * 4, result.rgba.data() + result.offset(0, y));
    return result;
}

bool isPanel(std::string_view path)
{
    return path == "Images/Chat_Back.xnb" || path == "Images/HairStyleBack.xnb" || path == "Images/ClothesStyleBack.xnb";
}

bool isMapModeIcon(std::string_view path)
{
    return path.size() == sizeof("Images/Map_0.xnb") - 1 && path.starts_with("Images/Map_") &&
        path[11] >= '0' && path[11] <= '7';
}

bool isMinimapZoomButton(std::string_view path)
{
    return path.starts_with("Images/UI/Minimap/") &&
        (path.ends_with("/MinimapButton_ZoomIn.xnb") || path.ends_with("/MinimapButton_ZoomOut.xnb"));
}

Image adaptMobileUiTexture(const Required &item, Image image)
{
    if (item.path == "Images/UI/Sunflower_Loading.xnb" && item.width == 52 &&
        item.height == 1007 && image.height != item.height)
        image = repackSunflower(image);
    if (item.width == 22 && item.height == 22 && image.width == 32 && image.height == 32 &&
        (item.path == "Images/UI/ButtonCloudActive.xnb" || item.path == "Images/UI/ButtonCloudInactive.xnb" ||
         item.path == "Images/UI/ButtonFavoriteActive.xnb" || item.path == "Images/UI/ButtonFavoriteInactive.xnb"))
        image = fitIcon(image, item.width, item.height);
    if (image.width != item.width || image.height != item.height) {
        const std::string_view path = item.path;
        if (isMapModeIcon(path) || isMinimapZoomButton(path) ||
            std::ranges::find(uiIconAliases, path, &AtlasHashAlias::desktopPath) != std::end(uiIconAliases)) {
            image = fitIcon(image, item.width, item.height);
        } else if (isPanel(path) && image.width == 32 && image.height == 32) {
            image = fitSlices(image, item.width, item.height,
                {8, 8, 24, 24}, {8, 8, item.width - 8, item.height - 8});
        } else if (path.starts_with("Images/UI/Bestiary/Stat_") && image.width == 32 && image.height == 32 &&
            item.height == 31 && (item.width == 47 || item.width == 96)) {
            image = fitBestiaryStat(image, item.width, item.height);
        } else if (path == "Images/UI/Bestiary/Portrait_Front.xnb" && image.width == 16 && image.height == 16 &&
            item.width == 193 && item.height == 112) {
            image = fitSlices(image, item.width, item.height,
                {4, 4, 12, 12}, {4, 4, item.width - 4, item.height - 4});
        } else if (path.starts_with("Images/UI/Minimap/") && path.ends_with("/MinimapFrame.xnb") &&
            image.width == 272 && image.height == 180) {
            const auto theme = path.substr(18, path.find('/', 18) - 18);
            const auto layout = std::ranges::find(minimapLayouts, theme, &MinimapLayout::name);
            require(layout != std::end(minimapLayouts), "Unknown minimap theme");
            image = fitSlices(image, item.width, item.height, layout->mobileOpening, layout->targetOpening);
        }
    }
    return image;
}

// Verified against the decoded 2026.09.3.1 profile textures. The checksums cover
// the complete premultiplied RGBA canvas, including transparent sprite padding.
struct CanvasAdjustment {
    std::string_view path;
    int sourceWidth, sourceHeight, targetWidth, targetHeight, x, y;
    uint32_t pixelCrc;
};

constexpr CanvasAdjustment canvasAdjustments[] = {
    {"Images/Glow_110.xnb", 50, 252, 64, 252, 12, 0, 0x657596e9},
    {"Images/Glow_95.xnb", 28, 28, 32, 32, 2, 2, 0x771181c3},
    {"Images/Tiles_552.xnb", 214, 36, 208, 36, 0, 0, 0x49d474e8},
};

Bytes adjustedTexture(const Required &item, const Image &image)
{
    const auto rule = std::ranges::find(canvasAdjustments, item.path, &CanvasAdjustment::path);
    require(rule != std::end(canvasAdjustments) && image.width == rule->sourceWidth &&
        image.height == rule->sourceHeight && item.width == rule->targetWidth &&
        item.height == rule->targetHeight, "Unexpected texture dimensions");
    Image canvas(item.width, item.height);
    const auto width = std::min(image.width, canvas.width - rule->x);
    const auto height = std::min(image.height, canvas.height - rule->y);
    for (int y = 0; y < height; ++y) {
        std::copy_n(image.rgba.data() + image.offset(0, y), size_t(width) * 4,
            canvas.rgba.data() + canvas.offset(rule->x, y + rule->y));
    }
    auto payload = texturePayload(std::move(canvas));
    const auto pixels = View(payload).subspan(20);
    require(crc32(0, pixels.data(), pixels.size()) == rule->pixelCrc,
        "Adjusted texture pixels differ from the target profile");
    return payload;
}


}

#ifdef TML_CONVERTER_HOST_TOOLS
extern "C" __attribute__((visibility("default")))
int tml_fsb5_sound_xnb(const void *source, size_t size, const char *destination) noexcept
{
    try {
        require(source && destination, "Missing FSB5 input or output path");
        auto audio = decode(View(static_cast<const uint8_t *>(source), size));
        writeXnb(destination, soundReaders, soundPayload(audio), false);
        return 0;
    } catch (...) {
        return -1;
    }
}
#endif

#ifdef TML_CONVERTER_IOS_IMPORT
void writeIosMusic(const fs::path &output, std::span<const View> sources, const Progress &progress)
{
    require(!sources.empty() && sources.size() <= 1024, "Invalid XACT track count");
    std::unordered_set<uint32_t> audioSetupIds;
    const auto loops = writeMusicWaveBank(output, sources, progress, audioSetupIds, true);
    writeIosMusicMetadata(output, loops);
}

extern "C" __attribute__((visibility("default")))
int tml_prepare_ios_music(const char *workspace, const char *output,
    int (*progress)(const char *, int, int, void *), void *context, char *error, size_t errorSize) noexcept
{
    const auto notify = [&](const char *phase, int completed, int total) {
        require(!progress || progress(phase, completed, total, context) == 0, "Conversion cancelled");
    };
    try {
        require(workspace && output, "Missing mobile music workspace");
        const fs::path destination(output);
        UnityResources unity(workspace, notify);
        require(unity.isIos2019(), "Expected iOS Unity 2019.4.15f1 / serialized v21 resources");

        // v2025.12.3.0 MusicID.Count is 92, including the reserved zero slot.
        constexpr int lastMusicId = 91;
        std::vector<View> sources;
        std::string missing;
        int missingCount = 0;
        for (int number = 1; number <= lastMusicId; ++number) {
            const auto found = unity.assets.find("content/music/music_" + std::to_string(number));
            if (found == unity.assets.end() || found->second.type != UnityAsset::Audio) {
                if (missingCount++ > 0) missing += ',';
                missing += std::to_string(number);
            } else {
                sources.push_back(unity.audio(found->second));
            }
        }
        if (missingCount == 0) writeIosMusic(destination, sources, notify);
        notify("music", lastMusicId, lastMusicId);
        const auto report = "{\"profile\":\"ios-build993\",\"expectedTracks\":" + std::to_string(lastMusicId) +
            ",\"preparedTracks\":" + std::to_string(missingCount ? 0 : lastMusicId) +
            ",\"missingTrackCount\":" + std::to_string(missingCount) +
            ",\"missingTrackIds\":[" + missing + "]}\n";
        save(destination / "music.json", View(reinterpret_cast<const uint8_t *>(report.data()), report.size()));
        return 0;
    } catch (const std::exception &failure) {
        if (error && errorSize) std::snprintf(error, errorSize, "%s", failure.what());
        return -1;
    } catch (...) {
        if (error && errorSize) std::snprintf(error, errorSize, "%s", "Unexpected native conversion error");
        return -1;
    }
}

namespace {
// The supplied inventory is reference metadata. A dimension match alone does
// not certify Terraria version parity or identify otherwise unnamed sprites.
struct ImageMatch {
    const Region *region = nullptr;
    bool sawName = false;
    bool ambiguous = false;
    bool alias = false;
};

ImageMatch atlasMatch(const UnityResources &unity, const Regions &regions,
    const Required &item, uint32_t id, bool exactDimensions)
{
    ImageMatch match;
    const auto found = regions.find(id);
    if (found == regions.end()) return match;
    match.sawName = true;
    for (const auto &region : found->second) {
        const auto sheet = unity.assets.find(region.sheet);
        if (sheet == unity.assets.end() || sheet->second.type != UnityAsset::Texture) continue;
        if (exactDimensions && (region.width * region.divisor != item.width ||
                region.height * region.divisor != item.height)) continue;
        if (match.region) return {nullptr, true, true};
        match.region = &region;
    }
    return match;
}

ImageMatch findIosAtlasMatch(const UnityResources &unity, const Regions &regions,
    const Required &item, bool exactDimensions)
{
    const auto relative = fs::path(item.path.substr(7)).replace_extension(".png");
    std::vector<std::pair<uint32_t, bool>> ids{{key(relative.generic_string()), false}};
    if (relative.has_parent_path()) ids.emplace_back(key(relative.filename().string()), false);
    if (const auto alias = std::ranges::find(atlasAliases, item.path, &AtlasAlias::desktopPath);
        alias != std::end(atlasAliases)) {
        ids.emplace_back(key(std::string(alias->mobilePath)), true);
        const fs::path name(alias->mobilePath);
        if (name.has_parent_path()) ids.emplace_back(key(name.filename().string()), true);
    }
    for (const auto aliases : {std::span<const AtlasHashAlias>(atlasHashAliases), std::span<const AtlasHashAlias>(uiIconAliases)}) {
        if (const auto alias = std::ranges::find(aliases, item.path, &AtlasHashAlias::desktopPath);
            alias != aliases.end()) ids.emplace_back(alias->spriteHash, true);
    }
    if (isMapModeIcon(item.path)) {
        const int state = item.path[11] - '0';
        if (state % 4 == 0) ids.emplace_back(0x80987346, true);
        if (state % 4 == 2) ids.emplace_back(state < 4 ? 0xd2a2c6bb : 0xd2d1d2bc, true);
    }

    ImageMatch result;
    for (const auto &[id, alias] : ids) {
        const auto match = atlasMatch(unity, regions, item, id, exactDimensions);
        if (match.region || match.ambiguous) return {match.region, true, match.ambiguous, alias};
        result.sawName |= match.sawName;
    }
    return result;
}

int nearestPowerOfTwo(int dimension)
{
    const auto lower = static_cast<int>(std::bit_floor(static_cast<unsigned>(dimension)));
    return dimension - lower < 2 * lower - dimension ? lower : 2 * lower;
}

Image adaptIosTexture(const Required &item, Image image)
{
    const auto name = std::string_view(item.path);
    constexpr std::string_view gorePrefix = "Images/Gore_", extension = ".xnb";
    int gore = 0;
    if (name.starts_with(gorePrefix) && name.ends_with(extension)) {
        const auto number = name.substr(gorePrefix.size(), name.size() - gorePrefix.size() - extension.size());
        const auto parsed = std::from_chars(number.data(), number.data() + number.size(), gore);
        if (parsed.ec != std::errc{} || parsed.ptr != number.data() + number.size()) gore = 0;
    }
    // Build 993's affected sprites already have power-of-two dimensions.
    // Bring them to desktop dimensions using the mobile pixels.
    if (((gore >= 1288 && gore <= 1382) || name == "Images/Projectile_1012.xnb") &&
        image.width == nearestPowerOfTwo(item.width) && image.height == nearestPowerOfTwo(item.height)) {
        Image result(item.width, item.height);
        for (int y = 0; y < result.height; ++y) {
            for (int x = 0; x < result.width; ++x) {
                const int sx = (2 * x + 1) * image.width / (2 * result.width);
                const int sy = (2 * y + 1) * image.height / (2 * result.height);
                std::copy_n(image.rgba.data() + image.offset(sx, sy), 4, result.rgba.data() + result.offset(x, y));
            }
        }
        return result;
    }
    return adaptMobileUiTexture(item, std::move(image));
}
}

extern "C" __attribute__((visibility("default")))
int tml_prepare_ios_art(const char *workspace, const char *layout, const char *output,
    int (*progress)(const char *, int, int, void *), void *context, char *error, size_t errorSize) noexcept
{
    const auto notify = [&](const char *phase, int completed, int total) {
        require(!progress || progress(phase, completed, total, context) == 0, "Conversion cancelled");
    };
    try {
        require(workspace && layout && output, "Missing mobile artwork workspace or reference inventory");
        const auto required = inventory(layout);
        require(required.size() <= 20000, "Too many artwork inventory rows");
        std::set<std::string> unique;
        uint64_t estimatedBytes = 0;
        for (const auto &item : required) {
            require(item.path.starts_with("Images/") && item.path.ends_with(".xnb") &&
                item.width > 0 && item.height > 0 && uint64_t(item.width) * item.height <= 8192ull * 8192 &&
                item.path.find("//") == std::string::npos && item.path.find("/.") == std::string::npos &&
                std::ranges::all_of(item.path, [](unsigned char c) {
                    return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                        c == '_' || c == '-' || c == '/' || c == ' ' || c == '.';
                }) && unique.insert(mobileResourcePath(item.path)).second, "Invalid or duplicate artwork inventory row");
            estimatedBytes += uint64_t(item.width) * item.height * 4 + 256;
        }
        require(estimatedBytes <= (3ull << 30), "Artwork reference exceeds the output size limit");
        fs::create_directories(output);
        require(fs::space(output).available >= estimatedBytes, "Insufficient storage for converted artwork");
        const fs::path destination(output);
        UnityResources unity(workspace, notify, false);
        require(unity.isIos2019(), "Expected iOS Unity 2019.4.15f1 / serialized v21 resources");
        require(fs::space(output).available >= estimatedBytes, "Insufficient storage after unpacking Unity resources");
        const auto regions = readAtlasRegions(unity);

        struct Work { const Required *item; const Region *region; bool alias; bool layout; };
        std::map<std::string, std::vector<Work>> sheets;
        auto coverage = outputFile(destination / "image-coverage.tsv");
        coverage << "Path\tStatus\n";
        int done = 0, direct = 0, atlas = 0, aliases = 0, layouts = 0, unresolved = 0;
        const int total = static_cast<int>(required.size());
        auto mark = [&](const Required &item, const char *status) {
            coverage << item.path << '\t' << status << '\n';
            notify("images", ++done, total);
        };
        const auto saveImage = [&](const Required &item, Image image) {
            writeXnb(destination / item.path, textureReaders, texturePayload(std::move(image)), false);
        };
        const auto saveAdapted = [&](const Required &item, Image image) {
            try {
                image = adaptIosTexture(item, std::move(image));
            } catch (const std::runtime_error &) {
                return false;
            }
            if (image.width != item.width || image.height != item.height) return false;
            saveImage(item, std::move(image));
            ++layouts;
            mark(item, "mobile-layout");
            return true;
        };

        for (const auto &item : required) {
            notify("images", done, total);
            bool sawName = false;
            if (auto directAsset = unity.assets.find(mobileResourcePath(item.path));
                directAsset != unity.assets.end() && directAsset->second.type == UnityAsset::Texture) {
                auto image = unity.texture(directAsset->second);
                if (image.width == item.width && image.height == item.height) {
                    saveImage(item, std::move(image));
                    ++direct;
                    if (direct % 32 == 0) unity.releaseResidentPages();
                    mark(item, "direct");
                    continue;
                }
                sawName = true;
            }
            if (isMapModeIcon(item.path)) {
                const int state = (item.path[11] - '0') % 4;
                const auto icon = state == 1 ? "content/images/ui/minimapdefault/hideminimap"
                    : state == 3 ? "content/images/ui/minimapdefault/showminimap" : "";
                if (const auto asset = unity.assets.find(icon);
                    asset != unity.assets.end() && asset->second.type == UnityAsset::Texture) {
                    if (saveAdapted(item, loadAtlas(unity, icon))) continue;
                    sawName = true;
                }
            }
            auto match = findIosAtlasMatch(unity, regions, item, true);
            sawName |= match.sawName;
            const bool layout = !match.region && !match.ambiguous;
            if (layout) {
                match = findIosAtlasMatch(unity, regions, item, false);
                sawName |= match.sawName;
            }
            if (match.region) {
                sheets[match.region->sheet].push_back(Work{&item, match.region, match.alias, layout});
            } else {
                ++unresolved;
                mark(item, match.ambiguous ? "ambiguous" : sawName ? "dimensions-or-sheet" : "missing");
            }
        }
        for (const auto &[path, jobs] : sheets) {
            notify("images", done, total);
            const auto sheet = loadAtlas(unity, path);
            unity.releaseResidentPages();
            for (const auto &job : jobs) {
                auto image = unpackSprite(sheet, *job.region);
                if (job.layout) {
                    if (!saveAdapted(*job.item, std::move(image))) {
                        ++unresolved;
                        mark(*job.item, "unsupported-layout");
                    }
                    continue;
                }
                saveImage(*job.item, std::move(image));
                if (job.alias) ++aliases;
                else ++atlas;
                mark(*job.item, job.alias ? "named-atlas-alias" : "atlas");
            }
        }
        coverage.close();
        constexpr std::array<std::string_view, 5> fonts{
            "Combat_Crit", "Combat_Text", "Death_Text", "Item_Stack", "Mouse_Text"};
        for (size_t i = 0; i < fonts.size(); ++i) {
            notify("fonts", static_cast<int>(i), static_cast<int>(fonts.size()));
            const auto name = std::string(fonts[i]);
            const auto target = "Fonts/" + name + ".xnb";
            writeXnb(destination / target, fontReaders, fontPayload(unity, mobileResourcePath(target)), false);
        }
        notify("fonts", static_cast<int>(fonts.size()), static_cast<int>(fonts.size()));
        const auto report = "{\"profile\":\"ios-build993\",\"artworkRevision\":2,\"status\":\"partial\",\"referenceImages\":" +
            std::to_string(total) + ",\"directImages\":" + std::to_string(direct) + ",\"atlasImages\":" +
            std::to_string(atlas) + ",\"namedAtlasAliases\":" + std::to_string(aliases) +
            ",\"adaptedImages\":" + std::to_string(layouts) + ",\"unresolvedImages\":" + std::to_string(unresolved) + ",\"fonts\":" +
            std::to_string(fonts.size()) + ",\"desktopContentPublished\":false}\n";
        save(destination / "artwork.json", View(reinterpret_cast<const uint8_t *>(report.data()), report.size()));
        return 0;
    } catch (const std::exception &failure) {
        if (error && errorSize) std::snprintf(error, errorSize, "%s", failure.what());
        return -1;
    } catch (...) {
        if (error && errorSize) std::snprintf(error, errorSize, "%s", "Unexpected native conversion error");
        return -1;
    }
}

extern "C" __attribute__((visibility("default")))
int tml_prepare_ios_sounds(const char *workspace, const char *output,
    int (*progress)(const char *, int, int, void *), void *context, char *error, size_t errorSize) noexcept
{
    const auto notify = [&](const char *phase, int completed, int total) {
        return progress && progress(phase, completed, total, context) != 0;
    };
    try {
        require(workspace && output, "Missing mobile import workspace");
        constexpr auto maxClipBytes = 16 * 1024 * 1024;
        constexpr std::string_view prefix = "content/sounds/";
        const fs::path destination(output);
        UnityResources unity(workspace, [&](const char *stage, int done, int total) {
            require(!notify(stage, done, total), "Conversion cancelled");
        });
        require(unity.isIos2019(), "Expected iOS Unity 2019.4.15f1 / serialized v21 resources");

        int count = 0;
        for (const auto &[path, asset] : unity.assets)
            if (path.starts_with(prefix) && asset.type == UnityAsset::Audio) ++count;
        require(count > 0, "No mobile sound effects found");

        uint64_t pcmBytes = 0;
        int complete = 0;
        for (const auto &[path, asset] : unity.assets) {
            if (!path.starts_with(prefix) || asset.type != UnityAsset::Audio) continue;
            require(!notify("sounds", complete, count), "Conversion cancelled");
            const auto name = std::string_view(path).substr(prefix.size());
            require(!name.empty() && name.size() <= 128 && name.front() != '/' && name.back() != '/' &&
                name.find("//") == std::string_view::npos && std::ranges::all_of(name, [](char c) {
                    return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '/';
                }), "Unsupported mobile sound effect name");
            try {
                auto audio = decode(unity.audio(asset), maxClipBytes, [&] {
                    return notify("sounds", complete, count);
                });
                pcmBytes += audio.samples.size();
                writeXnb(destination / "sound-effects" / (std::string(name) + ".xnb"),
                    soundReaders, soundPayload(audio), false);
            } catch (const std::exception &failure) {
                throw std::runtime_error(std::string(name) + ": " + failure.what());
            }
            ++complete;
        }
        require(!notify("sounds", complete, count), "Conversion cancelled");
        const auto report = "{\"profile\":\"ios-build993\",\"status\":\"partial\",\"soundEffects\":" +
            std::to_string(complete) + ",\"decodedPcmBytes\":" + std::to_string(pcmBytes) +
            ",\"desktopContentPublished\":false}\n";
        save(destination / "preparation.json",
            View(reinterpret_cast<const uint8_t *>(report.data()), report.size()));
        return 0;
    } catch (const std::exception &failure) {
        if (error && errorSize) std::snprintf(error, errorSize, "%s", failure.what());
        return -1;
    } catch (...) {
        if (error && errorSize) std::snprintf(error, errorSize, "%s", "Unexpected native conversion error");
        return -1;
    }
}
#endif

std::string convert(const fs::path &workspace, const fs::path &output, const Progress &progress)
{
    const auto required = inventory(workspace / "inventory.tsv");
    const auto content = output / "Content";
    fs::create_directories(content);
    UnityResources unity(workspace, progress);
    require(!unity.isIos2019(), "iOS desktop mapping has not been qualified");
    auto regions = readAtlasRegions(unity);
    const auto controlRecipes = workspace / "control-recipes";
    int controlSprites = 0;
    if (fs::is_regular_file(controlRecipes))
        controlSprites = extractControlArt(unity, regions, controlRecipes, output / "mobile-controls");
    std::list<std::pair<std::string, Image>> sheets;
    const auto texture = [&](const Required &item, auto asset) {
        if (asset != unity.assets.end() && asset->second.type == UnityAsset::Texture)
            return unity.texture(asset->second);
        const fs::path relative = fs::path(item.path.substr(7)).replace_extension(".png");
        auto entries = regions.find(key(relative.generic_string()));
        if (entries == regions.end()) entries = regions.find(key(relative.filename().string()));
        if (entries == regions.end() || std::ranges::none_of(entries->second, [&](const Region &region) {
            return unity.assets.contains(region.sheet);
        })) {
            const auto alias = std::ranges::find(atlasHashAliases, item.path, &AtlasHashAlias::desktopPath);
            if (alias != std::end(atlasHashAliases)) {
                const auto alternate = regions.find(alias->spriteHash);
                if (alternate != regions.end()) entries = alternate;
            }
        }
        if (entries == regions.end()) {
            const auto alias = std::ranges::find(atlasAliases, item.path, &AtlasAlias::desktopPath);
            if (alias != std::end(atlasAliases)) {
                entries = regions.find(key(std::string(alias->mobilePath)));
                if (entries == regions.end())
                    entries = regions.find(key(fs::path(alias->mobilePath).filename().string()));
            }
        }
        if (entries == regions.end() && isMapModeIcon(item.path)) {
            const int state = item.path[11] - '0';
            switch (state % 4) {
                case 1: return loadAtlas(unity, "content/images/ui/minimapdefault/hideminimap");
                case 2: entries = regions.find(state < 4 ? 0xd2a2c6bb : 0xd2d1d2bc); break;
                case 3: return loadAtlas(unity, "content/images/ui/minimapdefault/showminimap");
                default: entries = regions.find(0x80987346); break;
            }
        }
        if (entries == regions.end() && isMinimapZoomButton(item.path)) {
            entries = regions.find(item.path.ends_with("/MinimapButton_ZoomIn.xnb") ? 0xb0ab9470 : 0xc5ab9c74);
        }
        if (entries == regions.end()) {
            const auto icon = std::ranges::find(uiIconAliases, item.path, &AtlasHashAlias::desktopPath);
            if (icon != std::end(uiIconAliases)) entries = regions.find(icon->spriteHash);
        }
        require(entries != regions.end(), "No atlas entry");
        const Region *chosen = nullptr;
        for (const auto &region : entries->second) {
            if (entries->second.size() > 1 && (region.width * region.divisor != item.width ||
                region.height * region.divisor != item.height)) continue;
            require(!chosen, "Ambiguous atlas entry");
            chosen = &region;
        }
        require(chosen, "No matching atlas entry");
        if (!unity.assets.contains(chosen->sheet))
            return sharedPaletteTexture(unity, regions, *chosen, item);
        auto cached = std::ranges::find_if(sheets, [&](const auto &sheet) { return sheet.first == chosen->sheet; });
        if (cached == sheets.end()) {
            if (sheets.size() == 4) sheets.pop_back();
            sheets.emplace_front(chosen->sheet, loadAtlas(unity, chosen->sheet));
        } else sheets.splice(sheets.begin(), sheets, cached);
        return unpackSprite(sheets.front().second, *chosen);
    };
    int images = 0, sounds = 0, fonts = 0;
    std::vector<int> silentItemSounds;
    std::unordered_set<uint32_t> audioSetupIds;
    for (size_t i = 0; i < required.size(); ++i) {
        progress("assets", i, required.size());
        const auto &item = required[i];
        const auto mobile = mobileResourcePath(item.path);
        const auto asset = unity.assets.find(mobile);
        try {
            if (item.path.starts_with("Images/")) {
                auto image = adaptMobileUiTexture(item, texture(item, asset));
                const auto payload = image.width == item.width && image.height == item.height
                    ? texturePayload(std::move(image))
                    : adjustedTexture(item, image);
                writeXnb(content / item.path, textureReaders, payload);
                ++images;
            } else if (item.path.starts_with("Sounds/")) {
                Audio audio;
                if (asset != unity.assets.end()) {
                    audio = decode(unity.audio(asset->second));
                    if (audio.info.setup_id) audioSetupIds.insert(audio.info.setup_id);
                } else {
                    constexpr std::string_view itemPrefix = "content/sounds/item_";
                    if (!mobile.starts_with(itemPrefix)) throw std::runtime_error("Missing Unity asset: " + mobile);
                    int number = 0;
                    const auto end = mobile.data() + mobile.size();
                    const auto parsed = std::from_chars(mobile.data() + itemPrefix.size(), end, number);
                    // Older PE builds omit these item sounds. Keep their XNB slots valid.
                    if (parsed.ec != std::errc{} || parsed.ptr != end || number < 199 || number > 210)
                        throw std::runtime_error("Missing Unity asset: " + mobile);
                    audio = Audio{{1, 22050, 220, 0, 0, 0}, Bytes(220 * 2, 0)};
                    silentItemSounds.push_back(number);
                }
                writeXnb(content / item.path, soundReaders, soundPayload(audio), false);
                ++sounds;
            } else {
                writeXnb(content / item.path, fontReaders, fontPayload(unity, mobile));
                ++fonts;
            }
        } catch (const std::exception &failure) {
            throw std::runtime_error(item.path + ": " + failure.what());
        }
    }
    sheets.clear();
    const auto tracks = music(unity, workspace, content, progress, audioSetupIds);
    std::string report = "{\"complete\":true,\"missing\":[],\"required_files\":" +
        std::to_string(required.size() + 3) + ",\"converted\":{\"Images\":" + std::to_string(images) +
        ",\"Sounds\":" + std::to_string(sounds) + ",\"Fonts\":" + std::to_string(fonts) +
        "},\"music_tracks_from_apk\":" + std::to_string(tracks) +
        ",\"control_sprites\":" + std::to_string(controlSprites) + ",\"fallback_textures\":[],\"silent_item_sounds\":[";
    for (size_t i = 0; i < silentItemSounds.size(); ++i) {
        if (i) report += ',';
        report += std::to_string(silentItemSounds[i]);
    }
    report += "],\"vorbis_setup_ids\":[";
    size_t setupIndex = 0;
    for (uint32_t id : audioSetupIds) {
        if (setupIndex++) report += ',';
        report += std::to_string(id);
    }
    report += "]}\n";
    save(output / "conversion-report.json", View(reinterpret_cast<const uint8_t *>(report.data()), report.size()));
    return report;
}
}
