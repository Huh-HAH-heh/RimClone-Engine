cmake_minimum_required(VERSION 3.20)
project(nanovdb_terrain_builder LANGUAGES CXX)

if(NOT DEFINED NANOVDB_ROOT)
    message(FATAL_ERROR "Set NANOVDB_ROOT to the OpenVDB checkout's nanovdb folder.")
endif()

add_executable(nanovdb-terrain-builder main.cpp)
target_include_directories(nanovdb-terrain-builder PRIVATE "${NANOVDB_ROOT}")
target_compile_features(nanovdb-terrain-builder PRIVATE cxx_std_17)

if(MSVC)
    target_compile_options(nanovdb-terrain-builder PRIVATE /W4 /permissive-)
else()
    target_compile_options(nanovdb-terrain-builder PRIVATE -Wall -Wextra -Wpedantic)
endif()
