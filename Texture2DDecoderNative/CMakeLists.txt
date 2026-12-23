cmake_minimum_required(VERSION 3.10)
project(Texture2DDecoderNative CXX)

if(NOT CMAKE_BUILD_TYPE AND NOT CMAKE_CONFIGURATION_TYPES)
    set(CMAKE_BUILD_TYPE Release CACHE STRING "Build type" FORCE)
endif()

option(T2D_ENABLE_LTO "Enable link-time optimization" OFF)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED True)

# Macro used in dllexport.h to export functions
add_compile_definitions(_T2D_DLL)

# Source files based on the .vcxproj
set(SOURCES
    astc.cpp
    atc.cpp
    bcn.cpp
    crunch.cpp
    dllmain.cpp
    etc.cpp
    pvrtc.cpp
    simd_dispatch.cpp
    unitycrunch.cpp
)

# Create a shared library (.so on Linux, .dylib on macOS, .dll on Windows)
add_library(Texture2DDecoderNative SHARED ${SOURCES})

if(CMAKE_CXX_COMPILER_ID MATCHES "GNU|Clang")
    target_compile_options(Texture2DDecoderNative PRIVATE -fno-strict-aliasing)
endif()

if(T2D_ENABLE_LTO)
    include(CheckIPOSupported)
    check_ipo_supported(RESULT T2D_IPO_SUPPORTED OUTPUT T2D_IPO_ERROR)
    if(T2D_IPO_SUPPORTED)
        set_property(TARGET Texture2DDecoderNative PROPERTY INTERPROCEDURAL_OPTIMIZATION TRUE)
    else()
        message(WARNING "LTO requested but not supported: ${T2D_IPO_ERROR}")
    endif()
endif()

if(APPLE)
    set_target_properties(Texture2DDecoderNative PROPERTIES
        MACOSX_RPATH ON
        INSTALL_NAME_DIR "@rpath"
        BUILD_WITH_INSTALL_RPATH ON
    )
endif()

install(TARGETS Texture2DDecoderNative RUNTIME DESTINATION . LIBRARY DESTINATION .)

# Include directories
target_include_directories(Texture2DDecoderNative PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}
    ${CMAKE_CURRENT_SOURCE_DIR}/crunch
    ${CMAKE_CURRENT_SOURCE_DIR}/fp16
    ${CMAKE_CURRENT_SOURCE_DIR}/unitycrunch
)
