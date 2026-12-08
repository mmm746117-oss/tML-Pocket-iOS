#include "fsb5.h"

#include <stdbool.h>
#include <stdlib.h>
#include <string.h>

#include "libvgmstream.h"
#include "libvgmstream_streamfile.h"

typedef struct {
    const uint8_t *data;
    size_t size;
} bank_view;

static uint32_t read_u32(const uint8_t *p)
{
    return (uint32_t)p[0] | (uint32_t)p[1] << 8 | (uint32_t)p[2] << 16 | (uint32_t)p[3] << 24;
}

// Bound the sample metadata and packet framing before invoking a decoder that
// can substitute silence at EOF. Other Android codecs retain vgmstream's parser.
static bool validate_bank(bank_view view, tml_fsb5_info *info)
{
    const uint8_t *data = view.data;
    if (!data || view.size < 68 || memcmp(data, "FSB5", 4) != 0 || read_u32(data + 8) != 1)
        return false;

    uint32_t version = read_u32(data + 4);
    size_t base = version == 0 ? 64 : 60;
    size_t headers = read_u32(data + 12), names = read_u32(data + 16), payload = read_u32(data + 20);
    if (version > 1 || headers < 8 || headers > view.size - base ||
        names > view.size - base - headers || payload != view.size - base - headers - names)
        return false;

    if (read_u32(data + 24) != 15)
        return true;

    uint32_t sample_low = read_u32(data + base);
    uint32_t sample_high = read_u32(data + base + 4);
    uint32_t frames = sample_high >> 2;
    if (frames == 0 || (sample_high & 3u) || (sample_low >> 7))
        return false;

    bool more = (sample_low & 1u) != 0, has_setup = false;
    size_t pos = base + 8, header_end = base + headers;
    while (more) {
        if (header_end - pos < 4)
            return false;
        uint32_t tag = read_u32(data + pos);
        pos += 4;
        size_t length = (tag >> 1) & 0xffffff;
        if (length > header_end - pos)
            return false;
        switch (tag >> 25) {
            case 1:
                if (length != 1) return false;
                break;
            case 2:
            case 14:
                if (length != 4) return false;
                break;
            case 3:
                if (length != 4 && length != 8) return false;
                info->loop_start = read_u32(data + pos);
                uint64_t end = length == 8 ? (uint64_t)read_u32(data + pos + 4) + 1 : frames;
                if (end > frames || info->loop_start >= end) return false;
                info->loop_length = (uint32_t)end - info->loop_start;
                break;
            case 11:
                if (has_setup || length < 4) return false;
                info->setup_id = read_u32(data + pos);
                has_setup = true;
                break;
        }
        more = (tag & 1u) != 0;
        pos += length;
    }
    while (pos < header_end && data[pos] == 0)
        ++pos;
    if (!has_setup || pos != header_end)
        return false;

    size_t packets = 0;
    pos = header_end + names;
    while (view.size - pos >= 2) {
        uint16_t length = (uint16_t)(data[pos] | data[pos + 1] << 8);
        pos += 2;
        if (length == 0 || length == UINT16_MAX) {
            // Both sentinel values are used by FMOD. Any remaining bytes are alignment padding.
            while (pos < view.size && (data[pos] == 0 || data[pos] == 255))
                ++pos;
            break;
        }
        if (length > view.size - pos || (data[pos] & 1u))
            return false;
        ++packets;
        pos += length;
    }
    if (view.size - pos == 1 && data[pos] == 0)
        ++pos;
    info->frames = frames;
    // The pinned FSB Vorbis decoder uses at most 2048 samples per block,
    // with half-window overlap and no PCM from the initial packet alone.
    return pos == view.size && packets >= 2 && frames <= 1024ull * (packets - 1);
}

static int read_bank(void *context, uint8_t *dst, int64_t offset, int count)
{
    const bank_view *view = context;
    if (offset < 0 || (uint64_t)offset >= view->size || count <= 0)
        return 0;
    size_t available = view->size - (size_t)offset;
    if ((size_t)count > available)
        count = (int)available;
    memcpy(dst, view->data + offset, (size_t)count);
    return count;
}

static int64_t size_bank(void *context)
{
    return (int64_t)((const bank_view *)context)->size;
}

static const char *name_bank(void *context)
{
    (void)context;
    return "clip.fsb";
}

static void close_bank(libstreamfile_t *stream)
{
    free(stream);
}

static libstreamfile_t *open_bank(void *context, const char *filename)
{
    if (strcmp(filename, "clip.fsb") != 0)
        return NULL;
    libstreamfile_t *file = malloc(sizeof(*file));
    if (file)
        *file = (libstreamfile_t){context, read_bank, size_bank, name_bank, open_bank, close_bank};
    return file;
}

__attribute__((visibility("default")))
int tml_decode_fsb5_memory(const void *input, size_t size, tml_fsb5_info *info,
                          tml_pcm_sink sink, void *context)
{
    bank_view view = {input, size};
    tml_fsb5_info metadata = {0};
    if (!info || !sink || size > INT32_MAX || !validate_bank(view, &metadata))
        return -1;

    libstreamfile_t *source = open_bank(&view, "clip.fsb");
    if (!source)
        return -1;
    libvgmstream_config_t config = {
        .disable_config_override = true,
        .ignore_loop = true,
        .force_sfmt = LIBVGMSTREAM_SFMT_PCM16,
    };
    libvgmstream_t *stream = libvgmstream_create(source, 0, &config);
    libstreamfile_close(source);
    if (!stream)
        return -1;

    int result = -1;
    const libvgmstream_format_t *format = stream->format;
    if (format->channels < 1 || format->channels > 2 || format->sample_rate <= 0 ||
        format->sample_rate > 192000 || format->sample_size != 2 || format->play_samples <= 0 ||
        format->play_samples >= (1 << 28) || format->subsong_count != 1 ||
        (metadata.frames && format->play_samples != metadata.frames))
        goto close_stream;

    int64_t frames = 0;
    while (!stream->decoder->done) {
        if (libvgmstream_render(stream) < 0)
            goto close_stream;
        int samples = stream->decoder->buf_samples;
        if (samples <= 0 || frames + samples > format->play_samples)
            goto close_stream;
        if (sink(stream->decoder->buf, (size_t)samples * format->channels * 2, context)) {
            result = -2;
            goto close_stream;
        }
        frames += samples;
    }
    if (frames == format->play_samples) {
        metadata.channels = format->channels;
        metadata.rate = format->sample_rate;
        metadata.frames = (uint32_t)frames;
        *info = metadata;
        result = 0;
    }

close_stream:
    libvgmstream_free(stream);
    return result;
}
