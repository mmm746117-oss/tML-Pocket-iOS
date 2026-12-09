#include "SDL_internal.h"
#include "events/SDL_keyboard_c.h"
#include "events/SDL_mouse_c.h"
#include "ios_touch_input_state.h"

static const SDL_MouseID kTmlVirtualMouse = 0x544D4C;
enum { TML_SURFACE_SOURCE = 0, TML_CONTROL_SOURCE = 1, TML_MOUSE_BUTTON_COUNT = 6 };

/* Called only on the SDL/UIKit main thread. Hardware input never enters these
 * queues; the virtual surface and Use button share ownership of left mouse. */
static TmlTouchButtonState tml_keys[SDL_SCANCODE_COUNT];
static TmlTouchButtonState tml_buttons[TML_MOUSE_BUTTON_COUNT];
static TmlTouchPoint tml_pointer;
static TmlTouchPoint tml_sampled_pointer;
static unsigned tml_pointer_source;
static bool tml_pointer_dirty;
static float tml_wheel;

static SDL_Window *tml_find_window(void)
{
    SDL_Window *window = SDL_GetKeyboardFocus();
    if (!window) {
        window = SDL_GetMouseFocus();
    }
    if (!window) {
        int count = 0;
        SDL_Window **windows = SDL_GetWindows(&count);
        if (windows) {
            if (count > 0) {
                window = windows[0];
            }
            SDL_free(windows);
        }
    }
    return window;
}

SDL_DECLSPEC void TML_SDL_SendKey(int scancode, int down)
{
    if (scancode <= 0 || scancode >= SDL_SCANCODE_COUNT) {
        return;
    }
    tml_touch_set(&tml_keys[scancode], TML_CONTROL_SOURCE, down != 0, (TmlTouchPoint){0});
}

SDL_DECLSPEC void TML_SDL_SendMouseButton(int button, int down)
{
    if (button <= 0 || button >= TML_MOUSE_BUTTON_COUNT) {
        return;
    }
    tml_touch_set(&tml_buttons[button], TML_CONTROL_SOURCE, down != 0, tml_pointer);
}

SDL_DECLSPEC void TML_SDL_SendMouseWheel(float y)
{
    if (isfinite(y)) {
        tml_wheel = SDL_clamp(tml_wheel + y, -16.0f, 16.0f);
    }
}

/* A visible in-game keyboard must not depend on SDL's hidden UIKit
 * responder, SDL keyboard focus, or text_input_active. Push normal SDL events
 * to the same window that receives gameplay input; sdl2-compat forwards them
 * to FNA. Printable ASCII strings have static storage until consumed. */
SDL_DECLSPEC bool TML_SDL_SendFallbackCharacter(int code)
{
    SDL_Window *window = tml_find_window();
    if (!window || !((code >= 32 && code <= 126) || code == 8 || code == 13)) {
        return false;
    }
    SDL_WindowID window_id = SDL_GetWindowID(window);
    if (!window_id) {
        return false;
    }
    SDL_Event event = {0};
    if (code == 8 || code == 13) {
        /* FNA translates these key-down events into TextInputEXT control
         * characters. Queue both edges in order, without a second text event. */
        event.type = SDL_EVENT_KEY_DOWN;
        event.key.windowID = window_id;
        event.key.scancode = code == 8 ? SDL_SCANCODE_BACKSPACE : SDL_SCANCODE_RETURN;
        event.key.key = code == 8 ? SDLK_BACKSPACE : SDLK_RETURN;
        event.key.down = true;
        if (!SDL_PushEvent(&event)) {
            return false;
        }
        event.type = SDL_EVENT_KEY_UP;
        event.key.down = false;
        event.common.timestamp = 0;
        return SDL_PushEvent(&event);
    }
    static char characters[127][2];
    characters[code][0] = (char)code;
    event.type = SDL_EVENT_TEXT_INPUT;
    event.text.windowID = window_id;
    event.text.text = characters[code];
    // SDL2 compatibility can disable text events when the system IME is hidden.
    SDL_SetEventEnabled(SDL_EVENT_TEXT_INPUT, true);
    return SDL_PushEvent(&event);
}

static void tml_set_pointer(unsigned source, TmlTouchPoint point)
{
    if (point.valid) {
        tml_pointer = point;
        tml_pointer_source = source;
        tml_pointer_dirty = true;
    }
}

SDL_DECLSPEC void TML_SDL_MovePointerNormalized(float normX, float normY)
{
    tml_set_pointer(TML_CONTROL_SOURCE, tml_touch_normalize(normX, normY, 1.0f, 1.0f));
}

SDL_DECLSPEC void TML_SDL_MoveTouchPointerNormalized(float normX, float normY)
{
    tml_set_pointer(TML_SURFACE_SOURCE, tml_touch_normalize(normX, normY, 1.0f, 1.0f));
}

SDL_DECLSPEC void TML_SDL_SendTouchPointer(int down, float normX, float normY)
{
    TmlTouchPoint point = tml_touch_normalize(normX, normY, 1.0f, 1.0f);
    if (!point.valid) {
        return;
    }
    /* Lifting the direct finger must not move a still-held Use control's aim. */
    if (down || (tml_buttons[SDL_BUTTON_LEFT].owners & ~(UINT32_C(1) << TML_SURFACE_SOURCE)) == 0) {
        tml_set_pointer(TML_SURFACE_SOURCE, point);
    }
    tml_touch_set(&tml_buttons[SDL_BUTTON_LEFT], TML_SURFACE_SOURCE, down != 0, point);
}

static void tml_move_pointer(SDL_Window *window, TmlTouchPoint normalized)
{
    int w = 0;
    int h = 0;
    if (!window || !SDL_GetWindowSize(window, &w, &h)) {
        return;
    }
    TmlTouchPoint point = tml_touch_window_point(normalized, w, h);
    if (point.valid) {
        /* Direct touch always addresses the point under the finger, including
         * when desktop game code previously requested relative mouse input. */
        if (SDL_GetWindowRelativeMouseMode(window)) {
            SDL_SetWindowRelativeMouseMode(window, false);
        }
        SDL_SendMouseMotion(0, window, kTmlVirtualMouse, false, point.x, point.y);
        tml_sampled_pointer = normalized;
    }
}

SDL_DECLSPEC void TML_SDL_BeginTouchFrame(void)
{
    SDL_Window *window = tml_find_window();
    if (!window) {
        return;
    }

    TmlTouchTransition transition;
    bool moved_for_button = false;
    for (int button = 1; button < TML_MOUSE_BUTTON_COUNT; ++button) {
        TmlTouchButtonState *state = &tml_buttons[button];
        if (state->applied && state->count != 0) {
            const TmlTouchTransition *next = &state->pending[state->head];
            if (!next->down && next->point.valid &&
                (!tml_sampled_pointer.valid || next->point.x != tml_sampled_pointer.x ||
                 next->point.y != tml_sampled_pointer.y)) {
                /* A drag can move and end between slow frames. Publish its
                 * final position while still held before publishing release,
                 * so polled UI sliders/items can consume the completed drag. */
                tml_move_pointer(window, next->point);
                moved_for_button = true;
                continue;
            }
        }
        if (tml_touch_next(state, &transition)) {
            if (transition.point.valid) {
                tml_move_pointer(window, transition.point);
                moved_for_button = true;
            }
            SDL_SendMouseButton(0, window, kTmlVirtualMouse, (Uint8)button, transition.down);
        }
    }
    if (!moved_for_button && tml_pointer_dirty) {
        tml_move_pointer(window, tml_pointer);
        tml_pointer_dirty = false;
    }
    for (int scancode = 1; scancode < SDL_SCANCODE_COUNT; ++scancode) {
        if (tml_touch_next(&tml_keys[scancode], &transition)) {
            SDL_SendKeyboardKey(0, SDL_GLOBAL_KEYBOARD_ID, 0, (SDL_Scancode)scancode, transition.down);
        }
    }
    if (tml_wheel != 0.0f) {
        SDL_SendMouseWheel(0, window, kTmlVirtualMouse, 0.0f, tml_wheel, SDL_MOUSEWHEEL_NORMAL);
        tml_wheel = 0.0f;
    }
}

SDL_DECLSPEC void TML_SDL_CancelKey(int scancode)
{
    if (scancode <= 0 || scancode >= SDL_SCANCODE_COUNT) {
        return;
    }
    if (tml_touch_reset(&tml_keys[scancode])) {
        SDL_SendKeyboardKey(0, SDL_GLOBAL_KEYBOARD_ID, 0, (SDL_Scancode)scancode, false);
    }
}

static void tml_cancel_mouse_source(int button, unsigned source)
{
    bool down = false;
    if (button <= 0 || button >= TML_MOUSE_BUTTON_COUNT) {
        return;
    }
    bool changed = tml_touch_cancel(&tml_buttons[button], source, &down);
    SDL_Window *window = tml_find_window();
    if (changed && window) {
        SDL_SendMouseButton(0, window, kTmlVirtualMouse, (Uint8)button, down);
    }
    if (tml_pointer_source == source) {
        tml_pointer_dirty = false;
    }
}

SDL_DECLSPEC void TML_SDL_CancelTouchPointer(void)
{
    tml_cancel_mouse_source(SDL_BUTTON_LEFT, TML_SURFACE_SOURCE);
}

SDL_DECLSPEC void TML_SDL_CancelMouseButton(int button)
{
    tml_cancel_mouse_source(button, TML_CONTROL_SOURCE);
}

SDL_DECLSPEC void TML_SDL_ResetTouchInput(void)
{
    SDL_Window *window = tml_find_window();
    for (int scancode = 1; scancode < SDL_SCANCODE_COUNT; ++scancode) {
        TML_SDL_CancelKey(scancode);
    }
    for (int button = 1; button < TML_MOUSE_BUTTON_COUNT; ++button) {
        if (tml_touch_reset(&tml_buttons[button]) && window) {
            SDL_SendMouseButton(0, window, kTmlVirtualMouse, (Uint8)button, false);
        }
    }
    tml_pointer = (TmlTouchPoint){0};
    tml_sampled_pointer = (TmlTouchPoint){0};
    tml_pointer_dirty = false;
    tml_wheel = 0.0f;
}
