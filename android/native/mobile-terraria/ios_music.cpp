#include "ios_music.h"

#include <array>
#include <cmath>

namespace terraria {
namespace {
constexpr uint16_t contentVersion = 46;
constexpr uint8_t unityVolume = 180;

void setOffset(Bytes &data, size_t at, size_t target)
{
    for (size_t i = 0; i < 4; ++i)
        data.at(at + i) = uint8_t(target >> (8 * i));
}

void floatValue(Bytes &data, float value)
{
    put(data, std::bit_cast<uint32_t>(value));
}

void names(Bytes &data, size_t indexField, size_t namesField, std::span<const std::string> values)
{
    const size_t index = data.size();
    setOffset(data, indexField, index);
    data.resize(index + values.size() * 6, 0xff);
    setOffset(data, namesField, data.size());
    for (size_t i = 0; i < values.size(); ++i) {
        setOffset(data, index + 6 * i, data.size());
        append(data, values[i]);
        put(data, 0, 1);
    }
}

void volumePoint(Bytes &data, float input, float centibels)
{
    floatValue(data, input);
    floatValue(data, centibels);
    put(data, 0, 1); // Linear interpolation between control points.
}

Bytes globalSettings(std::array<size_t, 2> &volumeCurves)
{
    constexpr size_t offsets = 33;
    const std::array<std::string, 3> categories{"Global", "Default", "Music"};
    const std::array<std::string, 3> variables{"NumCueInstances", "Volume", "VolumeDirect"};
    Bytes data;
    append(data, "XGSF");
    for (uint32_t field : {uint32_t(contentVersion), 42u, 0u}) put(data, field, 2);
    put(data, 0, 8);
    put(data, 3, 1);
    for (size_t count : {categories.size(), variables.size(), size_t(0), size_t(0),
                         volumeCurves.size(), size_t(0), size_t(0)}) put(data, count, 2);
    data.resize(offsets + 11 * 4);

    setOffset(data, offsets, data.size());
    for (size_t i = 0; i < categories.size(); ++i) {
        put(data, 255, 1); // Independent music cues can overlap during a crossfade.
        put(data, 0); // Fade durations are managed by the game.
        put(data, 0, 1);
        put(data, i == 0 ? 0xffff : 0, 2);
        put(data, unityVolume, 1);
        put(data, 2, 1); // Public category.
    }

    setOffset(data, offsets + 4, data.size());
    for (size_t i = 0; i < variables.size(); ++i) {
        // FAudio reserves variable index zero for the cue instance counter.
        put(data, i == 0 ? 15 : 5, 1);
        floatValue(data, i == 0 ? 0.0f : 1.0f);
        floatValue(data, 0.0f);
        floatValue(data, i == 0 ? 255.0f : 1.0f);
    }

    names(data, offsets + 3 * 4, offsets + 6 * 4, categories);
    names(data, offsets + 5 * 4, offsets + 7 * 4, variables);

    setOffset(data, offsets + 8 * 4, data.size());
    volumeCurves[0] = data.size();
    put(data, 1, 2); // Volume variable index.
    put(data, 3, 1);
    put(data, 0, 2); // Affects XACT volume, in centibels.
    volumePoint(data, 0.0f, -10000.0f);
    volumePoint(data, 0.01f, -3069.0f);
    volumePoint(data, 1.0f, 0.0f);

    volumeCurves[1] = data.size();
    put(data, 2, 2); // VolumeDirect variable index.
    put(data, 18, 1);
    put(data, 0, 2);
    volumePoint(data, 0.0f, -10000.0f);
    for (int power = -16; power <= 0; ++power) {
        const float amplitude = std::ldexp(1.0f, power);
        volumePoint(data, amplitude, 2000.0f * std::log10(amplitude));
    }
    return data;
}

Bytes soundBank(std::span<const uint8_t> loopedTracks, const std::array<size_t, 2> &volumeCurves)
{
    constexpr size_t offsets = 34;
    constexpr size_t bankName = 74;
    Bytes data;
    append(data, "SDBK");
    for (uint32_t field : {uint32_t(contentVersion), 43u, 0u}) put(data, field, 2);
    put(data, 0, 8);
    put(data, 1, 1);
    for (size_t field : {loopedTracks.size(), size_t(0), size_t(0), loopedTracks.size()}) put(data, field, 2);
    put(data, 1, 1); // One streaming wave bank.
    put(data, loopedTracks.size(), 2);
    data.resize(bankName, 0xff);
    append(data, "Sound Bank");
    data.resize(bankName + 64);
    setOffset(data, offsets + 6 * 4, data.size());
    append(data, "Wave Bank");
    data.resize(data.size() + 64 - std::string_view("Wave Bank").size());

    std::vector<size_t> soundOffsets;
    setOffset(data, offsets + 9 * 4, data.size());
    for (size_t slot = 0; slot < loopedTracks.size(); ++slot) {
        const size_t sound = data.size();
        soundOffsets.push_back(sound);
        put(data, 3, 1); // One authored wave event and a volume RPC block.
        put(data, 2, 2); // Music category.
        put(data, unityVolume, 1);
        put(data, 0, 2); // Pitch.
        put(data, 0, 1); // Priority.
        put(data, 46, 2); // Sound, one track, and one wave event.
        put(data, 1, 1); // Track count.
        put(data, 11, 2); // RPC block length including this field.
        put(data, volumeCurves.size(), 1);
        for (size_t curve : volumeCurves) put(data, curve);
        put(data, unityVolume, 1);
        put(data, sound + 30); // Wave event offset.
        put(data, 0); // No track filter.
        put(data, 1, 1); // One event at time zero.
        put(data, 1); // Play wave.
        put(data, 0, 2); // No random delay.
        put(data, 0xff, 1);
        put(data, 0, 1); // Wave flags.
        put(data, slot, 2);
        put(data, 0, 1); // Wave bank index.
        put(data, loopedTracks[slot] ? 255 : 0, 1);
        put(data, 0); // No wave position or angle.
    }

    std::vector<std::string> cueNames;
    setOffset(data, offsets, data.size());
    for (size_t slot = 0; slot < soundOffsets.size(); ++slot) {
        put(data, 4, 1); // Cue references a sound directly.
        put(data, soundOffsets[slot]);
        cueNames.push_back("Music_" + std::to_string(slot + 1));
    }
    names(data, offsets + 8 * 4, offsets + 2 * 4, cueNames);
    return data;
}
}

void writeIosMusicMetadata(const fs::path &output, std::span<const uint8_t> loopedTracks)
{
    require(!loopedTracks.empty() && loopedTracks.size() <= 1024, "Invalid XACT cue count");
    std::array<size_t, 2> volumeCurves{};
    const auto settings = globalSettings(volumeCurves);
    const auto cues = soundBank(loopedTracks, volumeCurves);
    save(output / "TerrariaMusic.xgs", settings);
    save(output / "Sound Bank.xsb", cues);
}
}
