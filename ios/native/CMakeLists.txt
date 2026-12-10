cmake_minimum_required(VERSION 3.22)
project(tml_pocket_ios_native LANGUAGES C CXX OBJC OBJCXX)

set(CMAKE_C_STANDARD 11)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
set(CMAKE_MACOSX_RPATH ON)
set(CMAKE_INSTALL_NAME_DIR "@rpath")
set(CMAKE_BUILD_WITH_INSTALL_RPATH ON)
set(CMAKE_INSTALL_RPATH "@loader_path;@executable_path/Frameworks")

set(LIBS_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../external")

include(FetchContent)

# Use the same pinned SDL3 fork as Android, configured for pure iOS Metal + CoreAudio.
FetchContent_Declare(
    SDL3
    URL https://codeload.github.com/RotatingArtDev/SDL/zip/8cddfc209463f76072304c0425024fed47c69361
    URL_HASH SHA256=0eb11d4e57e48d4fdf595849f80b5a669369e3c1c6f1235546c67cc366f734db
    PATCH_COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/cmake/PatchSdl3Ios.cmake"
)
if(DEFINED ENV{TML_SDL3_SOURCE_DIR} AND NOT "$ENV{TML_SDL3_SOURCE_DIR}" STREQUAL "")
    set(FETCHCONTENT_SOURCE_DIR_SDL3 "$ENV{TML_SDL3_SOURCE_DIR}" CACHE PATH "Local SDL3 source override" FORCE)
endif()

set(SDL_SHARED ON CACHE BOOL "" FORCE)
set(SDL_STATIC OFF CACHE BOOL "" FORCE)
set(SDL_TESTS OFF CACHE BOOL "" FORCE)
set(SDL_EXAMPLES OFF CACHE BOOL "" FORCE)
set(SDL_GPU ON CACHE BOOL "" FORCE)
set(SDL_METAL ON CACHE BOOL "" FORCE)
set(SDL_VULKAN OFF CACHE BOOL "" FORCE)
set(SDL_OPENGL OFF CACHE BOOL "" FORCE)
set(SDL_OPENGLES OFF CACHE BOOL "" FORCE)
set(SDL_VIDEO_OPENGL OFF CACHE BOOL "" FORCE)
set(SDL_VIDEO_OPENGL_ES OFF CACHE BOOL "" FORCE)
set(SDL_VIDEO_OPENGL_ES2 OFF CACHE BOOL "" FORCE)
set(SDL_VIDEO_OPENGL_EGL OFF CACHE BOOL "" FORCE)
set(SDL_HIDAPI_LIBUSB OFF CACHE BOOL "" FORCE)
FetchContent_MakeAvailable(SDL3)

# Source overrides and restored FetchContent trees can bypass PATCH_COMMAND.
# Reapply the idempotent UIKit patch before compiling the required focus exports.
execute_process(
    COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/cmake/PatchSdl3Ios.cmake"
    WORKING_DIRECTORY "${SDL3_SOURCE_DIR}"
    COMMAND_ERROR_IS_FATAL ANY
)

# Export internal SDL3 keyboard/mouse state injection for iOS No-JIT virtual touch controls.
target_sources(SDL3-shared PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/src/ios_sdl_input.c")
set_source_files_properties("${CMAKE_CURRENT_SOURCE_DIR}/src/ios_sdl_input.c" PROPERTIES SKIP_PRECOMPILE_HEADERS 1)

set(SDL3_INCLUDE_DIRS "${SDL3_SOURCE_DIR}/include")
set(SDL3_LIBRARIES SDL3-shared)

# sdl2-compat wrapping SDL3 for FNA's SDL2 P/Invokes.
set(SDL2COMPAT_TESTS OFF CACHE BOOL "" FORCE)
set(SDL2COMPAT_INSTALL OFF CACHE BOOL "" FORCE)
set(SDL2COMPAT_X11 OFF CACHE BOOL "" FORCE)
set(SDL2COMPAT_STATIC OFF CACHE BOOL "" FORCE)
FetchContent_Declare(
    sdl2_compat
    URL https://codeload.github.com/libsdl-org/sdl2-compat/zip/9831c2e1fcf0a115a351339dfa29d7f32e202f36
    URL_HASH SHA256=7400ef9e08cc705891f7966b68b5759c4b74860e6a1a3dc389ac30579bd07a54
    PATCH_COMMAND "${CMAKE_COMMAND}" -P "${CMAKE_CURRENT_SOURCE_DIR}/cmake/PatchSdl2CompatIos.cmake"
)
FetchContent_MakeAvailable(sdl2_compat)

# Force clean unversioned @rpath/libSDL2.dylib install name so FNA resolves it directly.
set_target_properties(SDL2 PROPERTIES
    OUTPUT_NAME "SDL2"
    INSTALL_NAME_DIR "@rpath"
    MACOSX_RPATH ON
)

include(cmake/FaudioIos.cmake)
include(cmake/Fna3dIos.cmake)

# Native iOS CoreCLR host, UIKit bridge, No-JIT touch overlay, and MonoMod W^X memory helpers.
add_library(main SHARED
    src/ios_coreclr.cpp
    src/ios_library_inventory.cpp
    src/ios_monomod.cpp
    src/ios_bridge.mm
    src/ios_touch_overlay.mm
)
set_source_files_properties(src/ios_touch_overlay.mm PROPERTIES COMPILE_OPTIONS "-fobjc-arc")

target_include_directories(main PUBLIC
    "${CMAKE_CURRENT_SOURCE_DIR}/include"
)

target_include_directories(main PRIVATE
    "${SDL3_INCLUDE_DIRS}"
)

target_link_libraries(main PRIVATE
    SDL3-shared
    "-framework Foundation"
    "-framework CoreGraphics"
    "-framework UIKit"
    "-framework Metal"
    "-framework QuartzCore"
    "-framework AudioToolbox"
    "-framework AVFoundation"
    "-framework CoreAudio"
)

set_target_properties(main PROPERTIES
    OUTPUT_NAME "main"
    INSTALL_NAME_DIR "@rpath"
    MACOSX_RPATH ON
)

add_dependencies(main FAudio-shared FNA3D SDL2)
