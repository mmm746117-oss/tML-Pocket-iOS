cmake_minimum_required(VERSION 3.22)
project(tml_apple_converter_qualification LANGUAGES C CXX)
if(NOT APPLE)
    message(FATAL_ERROR "This qualification project requires an Apple SDK")
endif()
set(CMAKE_C_STANDARD 11)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(TML_APPLE_CONVERTER_QUALIFICATION ON)
add_subdirectory("../../android/native/mobile-terraria" converter)
# iOS: cross-compile and link the complete converter; no execution on the host.
# macOS: run the same exported synthetic self-test without any game data.
if(NOT CMAKE_SYSTEM_NAME STREQUAL "iOS")
    enable_testing()
    add_executable(converter_smoke SmokeMain.cpp)
    target_link_libraries(converter_smoke PRIVATE terraria_converter)
    add_test(NAME converter_synthetic_smoke
        COMMAND converter_smoke "${CMAKE_CURRENT_BINARY_DIR}/smoke-work")
endif()
