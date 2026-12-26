cmake_minimum_required(VERSION 3.20)
project(nanovdb_fixture LANGUAGES CXX)

if(NOT DEFINED NANOVDB_ROOT)
    message(FATAL_ERROR "Set NANOVDB_ROOT to the openvdb/nanovdb folder.")
endif()

add_executable(nanovdb-fixture main.cpp)
target_include_directories(nanovdb-fixture PRIVATE "${NANOVDB_ROOT}")
target_compile_features(nanovdb-fixture PRIVATE cxx_std_17)
