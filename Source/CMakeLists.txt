cmake_minimum_required(VERSION 3.22)
project(HENGINE VERSION 0.1.0 LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE RelWithDebInfo)
endif()

# Consume HLIB.Engine via a relative path variable (never an absolute path, HLIB-Plan L-3).
set(HLIB_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../../../libraries/open-source/HLIB"
    CACHE PATH "Path to the HLIB repository")
if(NOT EXISTS "${HLIB_DIR}/CMakeLists.txt")
  message(FATAL_ERROR "HLIB not found at HLIB_DIR=${HLIB_DIR}")
endif()

set(HLIB_VULKAN_HEADERS_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../ThirdParty/vulkan-headers/include"
    CACHE PATH "Vendored Khronos Vulkan headers for HLIB.Engine" FORCE)
set(HLIB_BUILD_CODEEDITOR OFF CACHE BOOL "" FORCE)

enable_testing()
add_subdirectory("${HLIB_DIR}" "${CMAKE_CURRENT_BINARY_DIR}/hlib")

# Compatibility target aliases while HENGINE consumers finish migrating.
if(TARGET HLIBEngineRendering)
  set_target_properties(HLIBEngineRendering PROPERTIES OUTPUT_NAME "HENGINERender")
  add_library(HENGINERender ALIAS HLIBEngineRendering)
endif()

add_subdirectory(Samples/Prototype001)
