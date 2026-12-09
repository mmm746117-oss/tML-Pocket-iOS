/* cc -std=c11 -Wall -Wextra -Werror -Iios/tests/native-input-shims
 *    ios/tests/TouchInputTests.c -o build/touch-input-tests
 * Tests the production injector with an SDL event sink; UIKit/device behaviour
 * remains a separate iOS qualification step. */
#include <assert.h>
#include <stdio.h>
#include <string.h>
#include "../native/src/ios_sdl_input.c"

enum EventKind { MOTION, BUTTON, KEY, WHEEL };
typedef struct TestEvent {
    enum EventKind kind;
    int code;
    bool down;
    float x;
    float y;
} TestEvent;

static SDL_Window test_window = {1180, 820, false};
static bool has_window = true;
static bool key_state[SDL_SCANCODE_COUNT];
static unsigned virtual_buttons;
static unsigned hardware_buttons;
static float mouse_x;
static float mouse_y;
static TestEvent events[4096];
static unsigned event_count;
static SDL_Event queued_keyboard_events[64];
static unsigned queued_keyboard_count;
static bool text_event_enabled;
static bool reject_keyboard_event;

SDL_WindowID SDL_GetWindowID(SDL_Window *window) { return window ? 17 : 0; }
void SDL_SetEventEnabled(uint32_t type, bool enabled)
{
    assert(type == SDL_EVENT_TEXT_INPUT);
    text_event_enabled = enabled;
}
bool SDL_PushEvent(SDL_Event *event)
{
    if (reject_keyboard_event) return false;
    assert(queued_keyboard_count < 64);
    queued_keyboard_events[queued_keyboard_count++] = *event;
    return true;
}

static void record(enum EventKind kind, int code, bool down, float x, float y)
{
    assert(event_count < sizeof(events) / sizeof(events[0]));
    events[event_count++] = (TestEvent){kind, code, down, x, y};
}

SDL_Window *SDL_GetKeyboardFocus(void) { return has_window ? &test_window : NULL; }
SDL_Window *SDL_GetMouseFocus(void) { return SDL_GetKeyboardFocus(); }
SDL_Window **SDL_GetWindows(int *count) { *count = 0; return NULL; }
bool SDL_GetWindowSize(SDL_Window *window, int *width, int *height)
{
    *width = window->width;
    *height = window->height;
    return true;
}
bool SDL_GetWindowRelativeMouseMode(SDL_Window *window) { return window->relative; }
bool SDL_SetWindowRelativeMouseMode(SDL_Window *window, bool enabled)
{
    window->relative = enabled;
    return true;
}
bool SDL_SendKeyboardKey(Uint64 timestamp, SDL_KeyboardID keyboard, int rawcode, SDL_Scancode scancode, bool down)
{
    (void)timestamp; (void)keyboard; (void)rawcode;
    key_state[scancode] = down;
    record(KEY, scancode, down, 0.0f, 0.0f);
    return true;
}
void SDL_SendMouseButton(Uint64 timestamp, SDL_Window *window, SDL_MouseID mouse, Uint8 button, bool down)
{
    (void)timestamp; (void)window;
    unsigned *buttons = mouse == kTmlVirtualMouse ? &virtual_buttons : &hardware_buttons;
    if (down) *buttons |= 1u << button;
    else *buttons &= ~(1u << button);
    record(BUTTON, button, down, mouse_x, mouse_y);
}
void SDL_SendMouseMotion(Uint64 timestamp, SDL_Window *window, SDL_MouseID mouse, bool relative, float x, float y)
{
    (void)timestamp; (void)window; (void)mouse;
    assert(!relative);
    mouse_x = x;
    mouse_y = y;
    record(MOTION, 0, false, x, y);
}
void SDL_SendMouseWheel(Uint64 timestamp, SDL_Window *window, SDL_MouseID mouse, float x, float y, int direction)
{
    (void)timestamp; (void)window; (void)mouse; (void)direction;
    record(WHEEL, 0, false, x, y);
}

static bool left_down(void)
{
    return ((virtual_buttons | hardware_buttons) & (1u << SDL_BUTTON_LEFT)) != 0;
}

static bool near(float actual, float expected)
{
    return fabsf(actual - expected) < 0.01f;
}

static void reset(void)
{
    TML_SDL_ResetTouchInput();
    memset(key_state, 0, sizeof(key_state));
    virtual_buttons = hardware_buttons = 0;
    event_count = 0;
    mouse_x = mouse_y = 0.0f;
    has_window = true;
    test_window = (SDL_Window){1180, 820, false};
}

static unsigned count_kind(enum EventKind kind)
{
    unsigned count = 0;
    for (unsigned i = 0; i < event_count; ++i) {
        if (events[i].kind == kind) ++count;
    }
    return count;
}

static void verify_scaling(void)
{
    const float scales[] = {0.65f, 0.80f, 1.0f};
    const int logical_widths[] = {1180, 2360};
    for (unsigned i = 0; i < sizeof(scales) / sizeof(scales[0]); ++i) {
        for (unsigned j = 0; j < sizeof(logical_widths) / sizeof(logical_widths[0]); ++j) {
            reset();
            test_window.width = logical_widths[j];
            test_window.height = logical_widths[j] == 1180 ? 820 : 1640;
            TmlTouchPoint normalized = tml_touch_normalize(295.0f, 615.0f, 1180.0f, 820.0f);
            TML_SDL_SendTouchPointer(1, normalized.x, normalized.y);
            TML_SDL_BeginTouchFrame();
            assert(near(mouse_x, test_window.width * 0.25f));
            assert(near(mouse_y, test_window.height * 0.75f));
            /* FNA's actual Mouse.GetState maps logical input to backbuffer. */
            int backbuffer_width = (int)(2360.0f * scales[i]);
            int backbuffer_height = (int)(1640.0f * scales[i]);
            int game_x = (int)((double)(int)mouse_x * backbuffer_width / test_window.width);
            int game_y = (int)((double)(int)mouse_y * backbuffer_height / test_window.height);
            assert(abs(game_x - (int)(backbuffer_width * 0.25f)) <= 1);
            assert(abs(game_y - (int)(backbuffer_height * 0.75f)) <= 1);
        }
    }
    reset();
    TML_SDL_SendTouchPointer(1, -0.5f, 1.5f);
    TML_SDL_BeginTouchFrame();
    assert(near(mouse_x, 0.0f) && near(mouse_y, 819.0f));
    assert(!tml_touch_normalize(0, 0, 0, 1).valid);
    assert(!tml_touch_normalize(NAN, 0, 1, 1).valid);
    assert(!tml_touch_normalize(0, 0, INFINITY, 1).valid);
    TML_SDL_ResetTouchInput();
    event_count = 0;
    TML_SDL_SendTouchPointer(1, NAN, 0.4f);
    TML_SDL_BeginTouchFrame();
    assert(!left_down() && event_count == 0);
    puts("PASS: direct coordinates across 65/80/100% render scales and logical/Retina sizes");
}

static void verify_fast_taps(void)
{
    reset();
    TML_SDL_SendTouchPointer(1, 0.25f, 0.30f);
    TML_SDL_SendTouchPointer(0, 0.25f, 0.30f);
    TML_SDL_SendTouchPointer(1, 0.75f, 0.65f);
    TML_SDL_SendTouchPointer(0, 0.75f, 0.65f);
    assert(event_count == 0);
    for (int frame = 0; frame < 4; ++frame) {
        TML_SDL_BeginTouchFrame();
        assert(left_down() == (frame % 2 == 0));
        assert(near(mouse_x, frame < 2 ? 295.0f : 885.0f));
        assert(near(mouse_y, frame < 2 ? 246.0f : 533.0f));
    }
    TML_SDL_BeginTouchFrame();
    assert(count_kind(BUTTON) == 4 && !left_down());
    puts("PASS: two complete taps between frames retain their down/up edges and individual positions");
}

static void verify_drag_and_multiple_controls(void)
{
    reset();
    test_window.relative = true;
    TML_SDL_SendTouchPointer(1, 0.2f, 0.2f);
    TML_SDL_SendKey(4, 1);  /* Move left. */
    TML_SDL_SendKey(44, 1); /* Jump at the same time. */
    TML_SDL_BeginTouchFrame();
    assert(left_down() && key_state[4] && key_state[44]);
    assert(!test_window.relative);
    TML_SDL_MoveTouchPointerNormalized(0.6f, 0.7f);
    TML_SDL_BeginTouchFrame();
    assert(left_down() && near(mouse_x, 708.0f) && near(mouse_y, 574.0f));
    TML_SDL_SendMouseButton(1, 1); /* Independent Use finger. */
    TML_SDL_MovePointerNormalized(0.8f, 0.4f);
    TML_SDL_SendTouchPointer(0, 0.6f, 0.7f);
    TML_SDL_SendKey(44, 0);
    TML_SDL_BeginTouchFrame();
    assert(left_down() && key_state[4] && !key_state[44]);
    assert(near(mouse_x, 944.0f) && near(mouse_y, 328.0f));
    assert(count_kind(BUTTON) == 1);
    TML_SDL_SendMouseButton(1, 0);
    TML_SDL_SendKey(4, 0);
    TML_SDL_BeginTouchFrame();
    assert(!left_down() && !key_state[4] && count_kind(BUTTON) == 2);

    reset();
    TML_SDL_SendTouchPointer(1, 0.2f, 0.2f);
    TML_SDL_MoveTouchPointerNormalized(0.8f, 0.7f);
    TML_SDL_SendTouchPointer(0, 0.8f, 0.7f); /* Entire drag before a slow input frame. */
    TML_SDL_BeginTouchFrame();
    assert(left_down() && near(mouse_x, 236.0f));
    TML_SDL_BeginTouchFrame();
    assert(left_down() && near(mouse_x, 944.0f) && near(mouse_y, 574.0f));
    TML_SDL_BeginTouchFrame();
    assert(!left_down() && count_kind(BUTTON) == 2);
    puts("PASS: absolute dragging, move+jump+use, and independent mouse-button ownership");
}

static void verify_key_taps_and_no_repeat(void)
{
    reset();
    TML_SDL_SendKey(41, 1);
    TML_SDL_SendKey(41, 1); /* Repeated UIKit delivery cannot start auto-repeat. */
    TML_SDL_SendKey(41, 0);
    TML_SDL_SendKey(41, 0);
    TML_SDL_BeginTouchFrame();
    assert(key_state[41] && count_kind(KEY) == 1);
    TML_SDL_BeginTouchFrame();
    assert(!key_state[41] && count_kind(KEY) == 2);
    for (int i = 0; i < 30; ++i) TML_SDL_BeginTouchFrame();
    assert(count_kind(KEY) == 2);
    TML_SDL_SendKey(44, 1);
    for (int i = 0; i < 30; ++i) {
        TML_SDL_SendKey(44, 1);
        TML_SDL_BeginTouchFrame();
    }
    assert(key_state[44] && count_kind(KEY) == 3);
    TML_SDL_SendKey(44, 0);
    TML_SDL_BeginTouchFrame();
    assert(!key_state[44] && count_kind(KEY) == 4);
    puts("PASS: quick virtual keys survive input polling without duplicate press or stuck autorepeat");
}

static void verify_cancellation(void)
{
    reset();
    TML_SDL_SendTouchPointer(1, 0.3f, 0.4f);
    TML_SDL_SendTouchPointer(0, 0.3f, 0.4f);
    TML_SDL_CancelTouchPointer();
    TML_SDL_BeginTouchFrame();
    assert(event_count == 0 && !left_down());
    TML_SDL_SendTouchPointer(1, 0.2f, 0.2f);
    TML_SDL_SendMouseButton(1, 1);
    TML_SDL_SendKey(4, 1);
    TML_SDL_BeginTouchFrame();
    TML_SDL_MovePointerNormalized(0.7f, 0.6f);
    TML_SDL_CancelTouchPointer();
    TML_SDL_BeginTouchFrame();
    assert(left_down() && near(mouse_x, 826.0f)); /* Use still held; its motion survives. */
    TML_SDL_CancelMouseButton(1);
    assert(!left_down());
    TML_SDL_CancelKey(4);
    assert(!key_state[4]);
    TML_SDL_SendTouchPointer(1, 0.9f, 0.9f);
    TML_SDL_SendKey(44, 1);
    TML_SDL_SendMouseWheel(1.0f);
    TML_SDL_ResetTouchInput(); /* Scene change / rotation / background / detach. */
    event_count = 0;
    for (int i = 0; i < 20; ++i) TML_SDL_BeginTouchFrame();
    assert(!left_down() && !key_state[44] && event_count == 0);
    puts("PASS: cancellation drops unobserved taps, releases immediately, and preserves other fingers");
}

static void verify_bounded_queue_and_hardware(void)
{
    reset();
    has_window = false;
    for (int i = 0; i < 200; ++i) {
        TML_SDL_SendTouchPointer(1, 0.4f, 0.4f);
        TML_SDL_SendTouchPointer(0, 0.4f, 0.4f);
        TML_SDL_SendKey(44, 1);
        TML_SDL_SendKey(44, 0);
        TML_SDL_BeginTouchFrame();
    }
    assert(event_count == 0);
    has_window = true;
    for (int i = 0; i < TML_TOUCH_PENDING_CAPACITY + 1; ++i) TML_SDL_BeginTouchFrame();
    assert(!left_down() && !key_state[44]);
    assert(tml_buttons[1].count == 0 && tml_keys[44].count == 0);
    SDL_SendMouseButton(0, &test_window, 2, 1, true); /* Physical mouse source. */
    TML_SDL_SendTouchPointer(1, 0.4f, 0.4f);
    TML_SDL_BeginTouchFrame();
    TML_SDL_ResetTouchInput();
    assert(left_down() && virtual_buttons == 0 && hardware_buttons != 0);
    puts("PASS: bounded input queues converge to released and reset does not release hardware mouse");
}

static void verify_fallback_keyboard(void)
{
    reset();
    queued_keyboard_count = 0;
    text_event_enabled = false;
    assert(TML_SDL_SendFallbackCharacter('A'));
    assert(TML_SDL_SendFallbackCharacter('b'));
    assert(TML_SDL_SendFallbackCharacter(8));
    assert(TML_SDL_SendFallbackCharacter(' '));
    assert(TML_SDL_SendFallbackCharacter('9'));
    assert(TML_SDL_SendFallbackCharacter(13));
    assert(text_event_enabled && queued_keyboard_count == 8);
    assert(queued_keyboard_events[0].type == SDL_EVENT_TEXT_INPUT);
    assert(queued_keyboard_events[0].text.windowID == 17);
    assert(strcmp(queued_keyboard_events[0].text.text, "A") == 0);
    assert(strcmp(queued_keyboard_events[1].text.text, "b") == 0);
    assert(queued_keyboard_events[2].type == SDL_EVENT_KEY_DOWN);
    assert(queued_keyboard_events[2].key.scancode == SDL_SCANCODE_BACKSPACE);
    assert(queued_keyboard_events[2].key.down);
    assert(queued_keyboard_events[3].type == SDL_EVENT_KEY_UP);
    assert(!queued_keyboard_events[3].key.down);
    assert(strcmp(queued_keyboard_events[4].text.text, " ") == 0);
    assert(strcmp(queued_keyboard_events[5].text.text, "9") == 0);
    assert(queued_keyboard_events[6].type == SDL_EVENT_KEY_DOWN);
    assert(queued_keyboard_events[6].key.scancode == SDL_SCANCODE_RETURN);
    assert(queued_keyboard_events[7].type == SDL_EVENT_KEY_UP);
    assert(!TML_SDL_SendFallbackCharacter(0) && !TML_SDL_SendFallbackCharacter(127));
    has_window = false;
    assert(!TML_SDL_SendFallbackCharacter('x'));
    has_window = true;
    reject_keyboard_event = true;
    assert(!TML_SDL_SendFallbackCharacter('x'));
    reject_keyboard_event = false;
    assert(queued_keyboard_count == 8);
    puts("PASS: built-in keyboard events retain text, order, control edges and report failure without native IME");
}

int main(void)
{
    verify_scaling();
    verify_fast_taps();
    verify_drag_and_multiple_controls();
    verify_key_taps_and_no_repeat();
    verify_cancellation();
    verify_bounded_queue_and_hardware();
    verify_fallback_keyboard();
    puts("PASS: native touch input regression suite");
    return 0;
}
