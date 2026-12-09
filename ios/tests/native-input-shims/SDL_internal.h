#ifndef TML_TEST_SDL_INTERNAL_H
#define TML_TEST_SDL_INTERNAL_H

/* Only the SDL boundary is replaced. TouchInputTests compiles and exercises the
 * real native injector, queue, ownership, and coordinate mapping. The iOS build
 * separately compiles the injector against the pinned SDL source. */
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>

#define SDL_DECLSPEC
#define SDL_SCANCODE_COUNT 512
#define SDL_GLOBAL_KEYBOARD_ID 0
#define SDL_BUTTON_LEFT 1
#define SDL_MOUSEWHEEL_NORMAL 0
#define SDL_clamp(value, minimum, maximum) ((value) < (minimum) ? (minimum) : ((value) > (maximum) ? (maximum) : (value)))
#define SDL_free free

typedef uint8_t Uint8;
typedef uint64_t Uint64;
typedef uint32_t SDL_MouseID;
typedef uint32_t SDL_KeyboardID;
typedef int SDL_Scancode;
typedef struct SDL_Window {
    int width;
    int height;
    bool relative;
} SDL_Window;

SDL_Window *SDL_GetKeyboardFocus(void);
SDL_Window *SDL_GetMouseFocus(void);
SDL_Window **SDL_GetWindows(int *count);
bool SDL_GetWindowSize(SDL_Window *window, int *width, int *height);
bool SDL_GetWindowRelativeMouseMode(SDL_Window *window);
bool SDL_SetWindowRelativeMouseMode(SDL_Window *window, bool enabled);

#endif
