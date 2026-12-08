cmake_minimum_required(VERSION 3.22)
project(tml_apple_converter_qualification LANGUAGES C CXX)
set(CMAKE_C_STANDARD 11)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(TML_CONVERTER_QUALIFICATION ON)
add_subdirectory("../../android/native/mobile-terraria" converter)
# iOS: cross-compile and link the complete converter; no execution on the host.
# macOS: run the same exported synthetic self-test without any game data.
if(NOT CMAKE_SYSTEM_NAME STREQUAL "iOS")
    target_compile_definitions(terraria_converter PRIVATE TML_CONVERTER_HOST_TOOLS)
    enable_testing()
    add_executable(converter_smoke SmokeMain.cpp)
    target_link_libraries(converter_smoke PRIVATE terraria_converter)
    add_test(NAME converter_synthetic_smoke
        COMMAND converter_smoke "${CMAKE_CURRENT_BINARY_DIR}/smoke-work")
endif()
