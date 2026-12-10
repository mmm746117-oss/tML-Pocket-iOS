#pragma once

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct {
    int32_t channels;
    int32_t rate;
    uint32_t frames;
    uint32_t loop_start;
    uint32_t loop_length;
    uint32_t setup_id;
} tml_fsb5_info;

typedef int (*tml_pcm_sink)(const void *pcm, size_t bytes, void *context);

// The input stays alive until the call returns. A nonzero sink result stops decoding.
// The sink can read format info during decoding. Discard it when the call fails.
// Returns 0 on success, -1 for invalid/unsupported audio and -2 on sink failure.
int tml_decode_fsb5_memory(const void *input, size_t size, tml_fsb5_info *info,
                          tml_pcm_sink sink, void *context);

#ifdef __cplusplus
}
#endif
