#ifndef TML_IOS_TOUCH_INPUT_STATE_H
#define TML_IOS_TOUCH_INPUT_STATE_H

#include <math.h>
#include <stdbool.h>
#include <stdint.h>
#include <string.h>

/* UIKit and the game consume input at different rates. Keep a press and release
 * distinct until at least one game input sample has observed each state. The
 * position belongs to the transition, so two taps before a slow frame still hit
 * their respective targets. This code has no UIKit or SDL dependencies. */
#define TML_TOUCH_PENDING_CAPACITY 16

typedef struct TmlTouchPoint {
    float x;
    float y;
    bool valid;
} TmlTouchPoint;

typedef struct TmlTouchTransition {
    bool down;
    TmlTouchPoint point;
} TmlTouchTransition;

typedef struct TmlTouchButtonState {
    uint32_t owners;
    bool applied;
    unsigned head;
    unsigned count;
    TmlTouchTransition pending[TML_TOUCH_PENDING_CAPACITY];
} TmlTouchButtonState;

static inline float tml_touch_clamp(float value, float maximum)
{
    return value < 0.0f ? 0.0f : (value > maximum ? maximum : value);
}

static inline TmlTouchPoint tml_touch_normalize(float x, float y, float width, float height)
{
    TmlTouchPoint point = {0};
    if (!isfinite(x) || !isfinite(y) || !isfinite(width) || !isfinite(height) ||
        width <= 0.0f || height <= 0.0f) {
        return point;
    }
    point.x = tml_touch_clamp(x / width, 1.0f);
    point.y = tml_touch_clamp(y / height, 1.0f);
    point.valid = true;
    return point;
}

static inline TmlTouchPoint tml_touch_window_point(TmlTouchPoint normalized, int width, int height)
{
    TmlTouchPoint point = {0};
    if (!normalized.valid || !isfinite(normalized.x) || !isfinite(normalized.y) ||
        width <= 0 || height <= 0) {
        return point;
    }
    /* SDL coordinates are logical window units. FNA applies its own
     * backbuffer/window scale, including Retina and the launch render scale. */
    point.x = tml_touch_clamp(normalized.x * (float)width, (float)(width - 1));
    point.y = tml_touch_clamp(normalized.y * (float)height, (float)(height - 1));
    point.valid = true;
    return point;
}

static inline void tml_touch_append(TmlTouchButtonState *state, bool down, TmlTouchPoint point)
{
    unsigned tail = (state->head + state->count) % TML_TOUCH_PENDING_CAPACITY;
    state->pending[tail] = (TmlTouchTransition){down, point};
    ++state->count;
}

static inline void tml_touch_set(TmlTouchButtonState *state, unsigned source, bool down, TmlTouchPoint point)
{
    if (source >= 32) {
        return;
    }
    uint32_t owner = UINT32_C(1) << source;
    bool was_down = state->owners != 0;
    if (down) {
        state->owners |= owner;
    } else {
        state->owners &= ~owner;
    }
    bool is_down = state->owners != 0;
    if (was_down == is_down) {
        return;
    }

    if (state->count == TML_TOUCH_PENDING_CAPACITY) {
        /* Bound latency and storage during an event flood. Collapse old input,
         * retain a complete unobserved tap, and always converge to the held
         * state. A full queue must never discard the final release. */
        state->head = 0;
        state->count = 0;
        if (!state->applied && !is_down) {
            tml_touch_append(state, true, point);
        }
        if (state->applied != is_down || state->count != 0) {
            tml_touch_append(state, is_down, point);
        }
        return;
    }
    tml_touch_append(state, is_down, point);
}

static inline bool tml_touch_next(TmlTouchButtonState *state, TmlTouchTransition *transition)
{
    if (state->count == 0) {
        return false;
    }
    *transition = state->pending[state->head];
    state->head = (state->head + 1) % TML_TOUCH_PENDING_CAPACITY;
    --state->count;
    state->applied = transition->down;
    return true;
}

/* Cancellation is immediate; a pending tap must not appear in a later scene.
 * Removing one source leaves a concurrently held control pressed. */
static inline bool tml_touch_cancel(TmlTouchButtonState *state, unsigned source, bool *down)
{
    if (source >= 32) {
        return false;
    }
    state->owners &= ~(UINT32_C(1) << source);
    state->head = 0;
    state->count = 0;
    *down = state->owners != 0;
    bool changed = state->applied != *down;
    state->applied = *down;
    return changed;
}

static inline bool tml_touch_reset(TmlTouchButtonState *state)
{
    bool was_down = state->applied;
    memset(state, 0, sizeof(*state));
    return was_down;
}

#endif
