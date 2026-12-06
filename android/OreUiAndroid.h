#pragma once

#include <cstdint>
#include <string>

#include <nlohmann/json.hpp>

namespace bedd::android {

struct OreUiStatus {
    bool        available          = false;
    bool        hookedFunctionCall = false;
    bool        hookedObjectCall   = false;
    std::string v8Version;
    std::string gamefaceVersion;
    uint64_t    v8Calls            = 0;
    std::string lastUrl;
    std::string reason;
};

struct OreUiHookBackend {
    bool (*install)(void* target, void* detour, void** originalOut) = nullptr;
    void (*remove)(void* target, void* detour)                      = nullptr;
};

class OreUiManager {
public:
    /// Resolve V8/Cohtml symbols from libminecraftpe.so (via RTLD_NOLOAD / RTLD_DEFAULT)
    /// and install inline hooks if all required symbols and V8 major version verify cleanly.
    /// Never throws or crashes if libminecraftpe.so or V8 symbols are absent.
    bool init(OreUiHookBackend backend);

    /// Wake any pending oreui RPC waiter and unhook V8 detours cleanly.
    void shutdown();

    /// Return current hook status, V8/Gameface versions, call counter, and last seen URL.
    [[nodiscard]] OreUiStatus getStatus();

    /// Execute the PC-compatible read-only DOM walker in the Ore UI V8 context.
    [[nodiscard]] nlohmann::json run(
        std::string const& urlFilter,
        int                timeoutMs,
        int                maxNodes = 2000,
        int                maxText  = 200
    );
};

[[nodiscard]] OreUiManager& oreUi();

} // namespace bedd::android
