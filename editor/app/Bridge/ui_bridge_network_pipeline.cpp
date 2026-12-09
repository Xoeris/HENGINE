#include <cstdint>

extern "C" {
    __declspec(dllexport) void* BridgeNet_GnsConnect(const char* host, uint16_t port);
    __declspec(dllexport) int BridgeNet_GnsGetState(void* conn);
    __declspec(dllexport) float BridgeNet_EnetGetRtt(void* peer);
    __declspec(dllexport) float BridgeNet_EnetGetPacketLoss(void* peer);
    __declspec(dllexport) void* BridgeNet_ZmqCreateSocket(int type);
    __declspec(dllexport) int BridgeNet_ZmqGetPendingMessages(void* sock);
    __declspec(dllexport) int BridgeNet_Lz4Compress(uint8_t* src, int src_size, uint8_t* dst, int dst_max);
    __declspec(dllexport) int BridgeNet_ZstdCompress(uint8_t* src, int src_size, uint8_t* dst, int dst_max, int level);
    __declspec(dllexport) void* BridgePipeline_UsdLiveLinkConnect(const char* host, int port);
    __declspec(dllexport) int BridgePipeline_UsdGetPrimCount(void* stage);
    __declspec(dllexport) int BridgePipeline_OpenCueGetJobs(char** out_names, int* out_states, int max);
    __declspec(dllexport) int BridgePipeline_RezGetPackages(char** out_names, char** out_versions, int max);
}

namespace hengine::app::ui::bridge {
    void* BridgeNet_GnsConnect(const char* host, uint16_t port) { return nullptr; }
    int BridgeNet_GnsGetState(void* conn) { return 0; }
    float BridgeNet_EnetGetRtt(void* peer) { return 0.0f; }
    float BridgeNet_EnetGetPacketLoss(void* peer) { return 0.0f; }
    void* BridgeNet_ZmqCreateSocket(int type) { return nullptr; }
    int BridgeNet_ZmqGetPendingMessages(void* sock) { return 0; }
    int BridgeNet_Lz4Compress(uint8_t* src, int src_size, uint8_t* dst, int dst_max) { return 0; }
    int BridgeNet_ZstdCompress(uint8_t* src, int src_size, uint8_t* dst, int dst_max, int level) { return 0; }
    void* BridgePipeline_UsdLiveLinkConnect(const char* host, int port) { return nullptr; }
    int BridgePipeline_UsdGetPrimCount(void* stage) { return 0; }
    int BridgePipeline_OpenCueGetJobs(char** out_names, int* out_states, int max) { return 0; }
    int BridgePipeline_RezGetPackages(char** out_names, char** out_versions, int max) { return 0; }
}

void* BridgeNet_GnsConnect(const char* host, uint16_t port) { return hengine::app::ui::bridge::BridgeNet_GnsConnect(host, port); }
int BridgeNet_GnsGetState(void* conn) { return hengine::app::ui::bridge::BridgeNet_GnsGetState(conn); }
float BridgeNet_EnetGetRtt(void* peer) { return hengine::app::ui::bridge::BridgeNet_EnetGetRtt(peer); }
float BridgeNet_EnetGetPacketLoss(void* peer) { return hengine::app::ui::bridge::BridgeNet_EnetGetPacketLoss(peer); }
void* BridgeNet_ZmqCreateSocket(int type) { return hengine::app::ui::bridge::BridgeNet_ZmqCreateSocket(type); }
int BridgeNet_ZmqGetPendingMessages(void* sock) { return hengine::app::ui::bridge::BridgeNet_ZmqGetPendingMessages(sock); }
int BridgeNet_Lz4Compress(uint8_t* src, int src_size, uint8_t* dst, int dst_max) { return hengine::app::ui::bridge::BridgeNet_Lz4Compress(src, src_size, dst, dst_max); }
int BridgeNet_ZstdCompress(uint8_t* src, int src_size, uint8_t* dst, int dst_max, int level) { return hengine::app::ui::bridge::BridgeNet_ZstdCompress(src, src_size, dst, dst_max, level); }
void* BridgePipeline_UsdLiveLinkConnect(const char* host, int port) { return hengine::app::ui::bridge::BridgePipeline_UsdLiveLinkConnect(host, port); }
int BridgePipeline_UsdGetPrimCount(void* stage) { return hengine::app::ui::bridge::BridgePipeline_UsdGetPrimCount(stage); }
int BridgePipeline_OpenCueGetJobs(char** out_names, int* out_states, int max) { return hengine::app::ui::bridge::BridgePipeline_OpenCueGetJobs(out_names, out_states, max); }
int BridgePipeline_RezGetPackages(char** out_names, char** out_versions, int max) { return hengine::app::ui::bridge::BridgePipeline_RezGetPackages(out_names, out_versions, max); }
