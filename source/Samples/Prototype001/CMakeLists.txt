add_executable(Prototype001 main.cpp)
target_link_libraries(Prototype001 PRIVATE HLIBEngineAPI HLIBEngineScene)
target_compile_definitions(Prototype001 PRIVATE HLIB_ENGINE_SHADER_DIR="${HLIB_DIR}/engine/Shaders")
