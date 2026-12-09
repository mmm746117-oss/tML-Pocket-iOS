#include "SDL_internal.h"
void SDL_SendMouseButton(Uint64 timestamp, SDL_Window *window, SDL_MouseID mouse, Uint8 button, bool down);
void SDL_SendMouseMotion(Uint64 timestamp, SDL_Window *window, SDL_MouseID mouse, bool relative, float x, float y);
void SDL_SendMouseWheel(Uint64 timestamp, SDL_Window *window, SDL_MouseID mouse, float x, float y, int direction);
