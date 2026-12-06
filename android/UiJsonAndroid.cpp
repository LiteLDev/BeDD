#include "UiJsonAndroid.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace bedd::android {

namespace {

using json = nlohmann::json;

// Bedrock::NotNullNonOwnerPtr<ISceneStack> layout (24 bytes, returned via AAPCS64 x8 indirect return).
struct BedrockNonOwnerPtrRaw {
    void* aliveFlag = nullptr; // +0x00
    void* ctrlBlock = nullptr; // +0x08 (atomic<int64_t> shared_owners at +0x08)
    void* ptr       = nullptr; // +0x10 (ISceneStack*)
};
static_assert(sizeof(BedrockNonOwnerPtrRaw) == 24);

using CiGetCurrentSceneStackFn = BedrockNonOwnerPtrRaw (*)(void* ci);
using SceneStackGetTopSceneFn  = void* (*)(void* ss);

struct Vec2 {
    float x = 0.0f;
    float y = 0.0f;
};

constexpr int    kMaxDepth        = 40;
constexpr int    kDefaultMaxNodes = 500;
constexpr int    kMaxNodesCap     = 5000;
constexpr int    kDefaultMaxText  = 200;
constexpr int    kMaxTextCap      = 4096;
constexpr size_t kMaxChildren     = 4096;
constexpr size_t kMaxComponents   = 64;
constexpr size_t kMaxRawStrLen    = 65536;

inline uintptr_t stripTag(uintptr_t p) noexcept {
    return p & 0x00FFFFFFFFFFFFFFULL;
}

inline bool isSanePtr(void const* p) noexcept {
    uintptr_t const v = stripTag(reinterpret_cast<uintptr_t>(p));
    return v >= 0x10000ULL;
}

inline bool isSaneAddr(uintptr_t p) noexcept {
    return stripTag(p) >= 0x10000ULL;
}

template <typename T>
inline T readField(void const* base, int32_t offset) noexcept {
    T val{};
    std::memcpy(&val, reinterpret_cast<uint8_t const*>(base) + offset, sizeof(T));
    return val;
}

// Strictly read-only Android NDK libc++ std::__ndk1::basic_string<char> reader (24 bytes, never mutates or frees).
std::string readMcLibcxxString(void const* addr, size_t maxLen) {
    if (!isSanePtr(addr)) return {};
    uint64_t words[3]{0, 0, 0};
    std::memcpy(words, addr, sizeof(words));

    if ((words[0] & 1ULL) == 0ULL) {
        size_t const len = static_cast<size_t>((words[0] & 0xFFULL) >> 1u);
        if (len > 22u) return {};
        auto const*  buf = reinterpret_cast<char const*>(words) + 1;
        size_t const n   = std::min(len, maxLen);
        return std::string(buf, n);
    }

    uint64_t const len = words[1];
    auto const*    ptr = reinterpret_cast<char const*>(words[2]);
    if (!isSanePtr(ptr) || len > kMaxRawStrLen) return {};
    size_t const n = std::min<size_t>(static_cast<size_t>(len), maxLen);
    return std::string(ptr, n);
}

std::string clipText(std::string s, size_t maxLen) {
    if (s.size() > maxLen) {
        s.resize(maxLen);
    }
    return s;
}

bool isUiSceneInstance(uintptr_t sceneVptr, GameAnchors const& a) noexcept {
    uintptr_t const vt = stripTag(sceneVptr);
    if (vt == 0) return false;
    if (vt == stripTag(a.vtableUIScene)) return true;

    // Also handle derived UIScene subclasses by checking the getWidth virtual method slot match.
    if (a.vtableUIScene != 0 && a.uiSceneGetWidthSlot >= 0 && isSaneAddr(vt)) {
        uintptr_t const expectedGetWidth =
            readField<uintptr_t>(reinterpret_cast<void const*>(a.vtableUIScene), a.uiSceneGetWidthSlot * 8);
        uintptr_t const actualGetWidth =
            readField<uintptr_t>(reinterpret_cast<void const*>(vt), a.uiSceneGetWidthSlot * 8);
        if (expectedGetWidth != 0 && stripTag(actualGetWidth) == stripTag(expectedGetWidth)) {
            return true;
        }
    }
    return false;
}

} // namespace

nlohmann::json walkLegacyUiOnGameThread(
    void*                 clientInstance,
    GameAnchors const&    anchors,
    nlohmann::json const& req,
    int                   clientWidth,
    int                   clientHeight
) {
    bool const includeInvisible = req.contains("includeInvisible") && req["includeInvisible"].is_boolean()
                               && req["includeInvisible"].get<bool>();
    int        maxNodes = kDefaultMaxNodes;
    if (req.contains("maxNodes") && req["maxNodes"].is_number_integer()) {
        maxNodes = std::clamp(req["maxNodes"].get<int>(), 1, kMaxNodesCap);
    }
    int maxText = kDefaultMaxText;
    if (req.contains("maxText") && req["maxText"].is_number_integer()) {
        maxText = std::clamp(req["maxText"].get<int>(), 8, kMaxTextCap);
    }

    BedrockNonOwnerPtrRaw ssHandle =
        reinterpret_cast<CiGetCurrentSceneStackFn>(anchors.ciGetCurrentSceneStackVa)(clientInstance);
    void* ss = ssHandle.ptr;
    struct NonOwnerReleaseGuard {
        void* ctrlBlock = nullptr;
        ~NonOwnerReleaseGuard() noexcept {
            if (isSanePtr(ctrlBlock)) {
                auto* refCount = reinterpret_cast<std::atomic<int64_t>*>(
                    reinterpret_cast<uint8_t*>(ctrlBlock) + 8
                );
                refCount->fetch_sub(1, std::memory_order_acq_rel);
            }
        }
    } ssGuard{ssHandle.ctrlBlock};
    if (!isSanePtr(ss)) {
        return json{
            {"ok",    false                     },
            {"code",  "not_ready"               },
            {"error", "no active SceneStack"    },
        };
    }

    void* scene = reinterpret_cast<SceneStackGetTopSceneFn>(anchors.sceneStackGetTopSceneVa)(ss);
    if (!isSanePtr(scene)) {
        return json{
            {"ok",        true         },
            {"sceneType", "none"       },
            {"nodes",     json::array()},
            {"nodeCount", 0            },
            {"truncated", false        },
        };
    }

    uintptr_t const sceneVptr = readField<uintptr_t>(scene, 0);
    if (anchors.vtableOreUIScene != 0 && stripTag(sceneVptr) == stripTag(anchors.vtableOreUIScene)) {
        return json{
            {"ok",        true                                                          },
            {"sceneType", "oreui"                                                       },
            {"nodes",     json::array()                                                 },
            {"nodeCount", 0                                                             },
            {"truncated", false                                                         },
            {"hint",      "top scene is OreUI; use the oreui op to inspect its DOM"     },
        };
    }

    if (!isUiSceneInstance(sceneVptr, anchors)) {
        return json{
            {"ok",        true         },
            {"sceneType", "unknown"    },
            {"nodes",     json::array()},
            {"nodeCount", 0            },
            {"truncated", false        },
        };
    }

    void* screenView = readField<void*>(scene, anchors.uiSceneScreenViewOff);
    if (!isSanePtr(screenView)) {
        return json{
            {"ok",        true         },
            {"sceneType", "json_ui"    },
            {"nodes",     json::array()},
            {"nodeCount", 0            },
            {"truncated", false        },
        };
    }

    Vec2 const viewSize = readField<Vec2>(screenView, anchors.screenViewSizeOff);
    double const sx =
        (std::isfinite(viewSize.x) && viewSize.x > 0.0f && clientWidth > 0)
            ? (static_cast<double>(clientWidth) / static_cast<double>(viewSize.x))
            : 1.0;
    double const sy =
        (std::isfinite(viewSize.y) && viewSize.y > 0.0f && clientHeight > 0)
            ? (static_cast<double>(clientHeight) / static_cast<double>(viewSize.y))
            : 1.0;

    void* visualTree = readField<void*>(screenView, anchors.screenViewVisualTreeOff);
    if (!isSanePtr(visualTree)) {
        return json{
            {"ok",        true                                                    },
            {"sceneType", "json_ui"                                               },
            {"viewport",  {{"width", clientWidth}, {"height", clientHeight}}      },
            {"uiSize",    {{"width", viewSize.x}, {"height", viewSize.y}}         },
            {"nodes",     json::array()                                           },
            {"nodeCount", 0                                                       },
            {"truncated", false                                                   },
        };
    }

    // VisualTree::mRootControl is std::shared_ptr<UIControl>; word 0 is UIControl*.
    void* rootCtrl = readField<void*>(visualTree, anchors.visualTreeRootControlOff);
    if (!isSanePtr(rootCtrl)) {
        return json{
            {"ok",        true                                                    },
            {"sceneType", "json_ui"                                               },
            {"viewport",  {{"width", clientWidth}, {"height", clientHeight}}      },
            {"uiSize",    {{"width", viewSize.x}, {"height", viewSize.y}}         },
            {"nodes",     json::array()                                           },
            {"nodeCount", 0                                                       },
            {"truncated", false                                                   },
        };
    }

    uintptr_t const vtText         = stripTag(anchors.vtableTextComponent);
    uintptr_t const vtButton       = stripTag(anchors.vtableButtonComponent);
    uintptr_t const vtSprite       = stripTag(anchors.vtableSpriteComponent);
    uintptr_t const vtLayout       = stripTag(anchors.vtableLayoutComponent);
    uintptr_t const vtToggle       = stripTag(anchors.vtableToggleComponent);
    uintptr_t const vtFocus        = stripTag(anchors.vtableFocusComponent);
    uintptr_t const vtCustomRender = stripTag(anchors.vtableCustomRenderComponent);
    uintptr_t const vtTextEdit     = stripTag(anchors.vtableTextEditComponent);
    uintptr_t const vtSlider       = stripTag(anchors.vtableSliderComponent);
    uintptr_t const vtScrollView   = stripTag(anchors.vtableScrollViewComponent);

    struct Frame {
        void*       ctrl          = nullptr;
        int         depth         = 0;
        bool        parentVisible = true;
        Vec2        parentPos{0.0f, 0.0f};
        std::string path;
    };

    std::string const rootName =
        readMcLibcxxString(reinterpret_cast<uint8_t const*>(rootCtrl) + anchors.uiControlNameOff, 256u);

    std::vector<Frame> stack;
    stack.reserve(128u);
    stack.push_back(Frame{rootCtrl, 0, true, Vec2{0.0f, 0.0f}, "/" + rootName});

    std::unordered_set<uintptr_t> visited;
    visited.reserve(static_cast<size_t>(std::min(maxNodes, 1024)));

    json nodes     = json::array();
    bool truncated = false;

    while (!stack.empty()) {
        Frame f = std::move(stack.back());
        stack.pop_back();

        if (!isSanePtr(f.ctrl)) continue;
        uintptr_t const ctrlKey = stripTag(reinterpret_cast<uintptr_t>(f.ctrl));
        if (!visited.insert(ctrlKey).second) continue;

        uint16_t const flags = readField<uint16_t>(f.ctrl, anchors.uiControlFlagsOff);
        uint32_t const visBits =
            (static_cast<uint32_t>(flags) & anchors.uiControlVisibleBitsMask)
            >> static_cast<uint32_t>(anchors.uiControlVisibleBitsLsb);
        bool const visible = f.parentVisible && (visBits != 0u);

        if (!includeInvisible && !visible) {
            continue;
        }

        if (static_cast<int>(nodes.size()) >= maxNodes) {
            truncated = true;
            break;
        }

        std::string const name =
            readMcLibcxxString(reinterpret_cast<uint8_t const*>(f.ctrl) + anchors.uiControlNameOff, 256u);

        bool const posDirty = (anchors.uiControlCachedPosDirtyBit >= 0)
                           && (((flags >> static_cast<uint32_t>(anchors.uiControlCachedPosDirtyBit)) & 1u) != 0u);
        Vec2 const cachedPos = readField<Vec2>(f.ctrl, anchors.uiControlCachedPosOff);
        Vec2 const relPos    = readField<Vec2>(f.ctrl, anchors.uiControlPosOff);
        Vec2 const ctrlSize  = readField<Vec2>(f.ctrl, anchors.uiControlSizeOff);

        Vec2 absPos = posDirty ? Vec2{f.parentPos.x + relPos.x, f.parentPos.y + relPos.y} : cachedPos;
        if (!std::isfinite(absPos.x)) absPos.x = 0.0f;
        if (!std::isfinite(absPos.y)) absPos.y = 0.0f;
        float const szW = std::isfinite(ctrlSize.x) ? ctrlSize.x : 0.0f;
        float const szH = std::isfinite(ctrlSize.y) ? ctrlSize.y : 0.0f;

        // Inspect UIComponent vector (std::vector<std::unique_ptr<UIComponent>>, stride 8)
        bool        hasText         = false;
        bool        hasButton       = false;
        bool        hasToggle       = false;
        bool        hasTextEdit     = false;
        bool        hasSlider       = false;
        bool        hasScrollView   = false;
        bool        hasFocus        = false;
        std::string textVal;
        json        compNames = json::array();

        uintptr_t const compBegin = readField<uintptr_t>(f.ctrl, anchors.uiControlComponentsOff);
        uintptr_t const compEnd   = readField<uintptr_t>(f.ctrl, anchors.uiControlComponentsOff + 8);
        if (isSaneAddr(compBegin) && compEnd > compBegin && ((compEnd - compBegin) & 7u) == 0u) {
            size_t const compCount =
                std::min<size_t>(static_cast<size_t>((compEnd - compBegin) / 8u), kMaxComponents);
            auto const* compArr = reinterpret_cast<void* const*>(compBegin);
            for (size_t i = 0; i < compCount; ++i) {
                void* comp = compArr[i];
                if (!isSanePtr(comp)) continue;
                uintptr_t const cvt = stripTag(readField<uintptr_t>(comp, 0));
                if (cvt == 0) continue;

                if (vtText != 0 && cvt == vtText) {
                    hasText = true;
                    compNames.push_back("text");
                    if (textVal.empty() && anchors.textComponentTextOff >= 0) {
                        textVal = clipText(
                            readMcLibcxxString(
                                reinterpret_cast<uint8_t const*>(comp) + anchors.textComponentTextOff,
                                static_cast<size_t>(maxText)
                            ),
                            static_cast<size_t>(maxText)
                        );
                    }
                } else if (vtButton != 0 && cvt == vtButton) {
                    hasButton = true;
                    compNames.push_back("button");
                } else if (vtSprite != 0 && cvt == vtSprite) {
                    compNames.push_back("sprite");
                } else if (vtLayout != 0 && cvt == vtLayout) {
                    compNames.push_back("layout");
                } else if (vtToggle != 0 && cvt == vtToggle) {
                    hasToggle = true;
                    compNames.push_back("toggle");
                } else if (vtFocus != 0 && cvt == vtFocus) {
                    hasFocus = true;
                    compNames.push_back("focus");
                } else if (vtCustomRender != 0 && cvt == vtCustomRender) {
                    compNames.push_back("custom_render");
                } else if (vtTextEdit != 0 && cvt == vtTextEdit) {
                    hasTextEdit = true;
                    compNames.push_back("text_edit");
                } else if (vtSlider != 0 && cvt == vtSlider) {
                    hasSlider = true;
                    compNames.push_back("slider");
                } else if (vtScrollView != 0 && cvt == vtScrollView) {
                    hasScrollView = true;
                    compNames.push_back("scroll_view");
                }
            }
        }

        char const* role = "group";
        if (hasTextEdit) role = "text_input";
        else if (hasSlider) role = "slider";
        else if (hasToggle) role = "toggle";
        else if (hasButton) role = "button";
        else if (hasScrollView) role = "scroll";
        else if (hasText) role = "text";

        bool const interactive = hasButton || hasToggle || hasTextEdit || hasSlider || hasFocus;

        json node = {
            {"name",        name                                                                          },
            {"path",        f.path                                                                        },
            {"depth",       f.depth                                                                       },
            {"role",        role                                                                          },
            {"visible",     visible                                                                       },
            {"interactive", interactive                                                                   },
            {"components",  std::move(compNames)                                                          },
            {"uiBounds",
             {{"x", absPos.x}, {"y", absPos.y}, {"width", szW}, {"height", szH}}                         },
            {"bounds",
             {{"x", static_cast<double>(absPos.x) * sx},
              {"y", static_cast<double>(absPos.y) * sy},
              {"width", static_cast<double>(szW) * sx},
              {"height", static_cast<double>(szH) * sy}}                                                 },
        };
        if (hasText && !textVal.empty()) {
            node["text"] = textVal;
        }
        nodes.push_back(std::move(node));

        // Walk children (std::vector<std::shared_ptr<UIControl>>, stride 16; word 0 = UIControl*)
        if (f.depth >= kMaxDepth) continue;

        uintptr_t const chBegin = readField<uintptr_t>(f.ctrl, anchors.uiControlChildrenOff);
        uintptr_t const chEnd   = readField<uintptr_t>(f.ctrl, anchors.uiControlChildrenOff + 8);
        if (!isSaneAddr(chBegin) || chEnd <= chBegin || ((chEnd - chBegin) & 15u) != 0u) continue;

        size_t const chCount =
            std::min<size_t>(static_cast<size_t>((chEnd - chBegin) / 16u), kMaxChildren);

        std::vector<std::pair<void*, std::string>> childEntries;
        childEntries.reserve(chCount);
        std::unordered_map<std::string, int> nameCount;
        for (size_t i = 0; i < chCount; ++i) {
            void* ch = readField<void*>(reinterpret_cast<void const*>(chBegin + i * 16u), 0);
            if (!isSanePtr(ch)) continue;
            std::string chName =
                readMcLibcxxString(reinterpret_cast<uint8_t const*>(ch) + anchors.uiControlNameOff, 256u);
            ++nameCount[chName];
            childEntries.emplace_back(ch, std::move(chName));
        }

        std::unordered_map<std::string, int> nameSeen;
        std::vector<Frame>                   nextFrames;
        nextFrames.reserve(childEntries.size());
        for (auto& [ch, chName] : childEntries) {
            std::string chPath = f.path + "/" + chName;
            int const   nth    = nameSeen[chName]++;
            if (nameCount[chName] > 1) {
                chPath += "[" + std::to_string(nth) + "]";
            }
            nextFrames.push_back(Frame{ch, f.depth + 1, visible, absPos, std::move(chPath)});
        }
        for (auto it = nextFrames.rbegin(); it != nextFrames.rend(); ++it) {
            stack.push_back(std::move(*it));
        }
    }

    size_t const nodeCount = nodes.size();
    return json{
        {"ok",        true                                               },
        {"sceneType", "json_ui"                                          },
        {"viewport",  {{"width", clientWidth}, {"height", clientHeight}} },
        {"uiSize",    {{"width", viewSize.x}, {"height", viewSize.y}}    },
        {"nodes",     std::move(nodes)                                   },
        {"nodeCount", nodeCount                                          },
        {"truncated", truncated                                          },
    };
}

} // namespace bedd::android
