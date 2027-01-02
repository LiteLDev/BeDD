#include "BeddNetOps.h"
#include "BeddRpc.h"

#include <dlfcn.h>
#include <unistd.h>

#ifdef __ANDROID__
#include <android/log.h>
#endif

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <limits>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

namespace bedd::android {

namespace {

using json  = nlohmann::json;
using Clock = std::chrono::steady_clock;

#ifdef __ANDROID__
#define BEDD_NET_LOGI(fmt, ...) __android_log_print(ANDROID_LOG_INFO, "BeDD", "net: " fmt, ##__VA_ARGS__)
#define BEDD_NET_LOGW(fmt, ...) __android_log_print(ANDROID_LOG_WARN, "BeDD", "net: " fmt, ##__VA_ARGS__)
#define BEDD_NET_LOGE(fmt, ...) __android_log_print(ANDROID_LOG_ERROR, "BeDD", "net: " fmt, ##__VA_ARGS__)
#else
#define BEDD_NET_LOGI(fmt, ...) ((void)0)
#define BEDD_NET_LOGW(fmt, ...) ((void)0)
#define BEDD_NET_LOGE(fmt, ...) ((void)0)
#endif

// ============================================================================
// 1. TBI-safe low-level memory & ARM64 ABI helpers (verified across 4 MCPE versions)
// ============================================================================

inline uintptr_t stripTag(uintptr_t p) noexcept {
    return p & 0x00FFFFFFFFFFFFFFULL;
}

inline bool isSanePtr(void const* p) noexcept {
    return stripTag(reinterpret_cast<uintptr_t>(p)) >= 0x10000ULL;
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

template <typename T>
inline void writeField(void* base, int32_t offset, T const& val) noexcept {
    std::memcpy(reinterpret_cast<uint8_t*>(base) + offset, &val, sizeof(T));
}

inline uintptr_t vtableSlot(void const* obj, int slot) noexcept {
    if (!isSanePtr(obj) || slot < 0) return 0;
    auto const vt = readField<uintptr_t>(obj, 0);
    if (!isSaneAddr(vt)) return 0;
    return readField<uintptr_t>(reinterpret_cast<void const*>(vt), slot * static_cast<int32_t>(sizeof(uintptr_t)));
}

// Android NDK libc++ std::__ndk1::basic_string<char> (sizeof == 24):
//   Short SSO: (b0 & 1) == 0 -> size = b0 >> 1 (<= 22), data = ptr + 1
//   Long heap: (b0 & 1) == 1 -> size = u64[+8], data = ptr[+16]
std::string readLibcxxString(void const* strObj, size_t maxBytes = (16u << 20)) {
    if (!isSanePtr(strObj)) return {};
    auto const* bytes = reinterpret_cast<uint8_t const*>(strObj);
    uint8_t const b0  = bytes[0];
    if ((b0 & 1u) == 0u) {
        size_t const len = std::min<size_t>(static_cast<size_t>(b0 >> 1u), 22u);
        return std::string(reinterpret_cast<char const*>(bytes + 1), len);
    }
    uint64_t const size = readField<uint64_t>(strObj, 8);
    auto const*    data = readField<char const*>(strObj, 16);
    if (!isSanePtr(data) || size == 0 || size > maxBytes) return {};
    return std::string(data, static_cast<size_t>(size));
}

// Dynamic symbols resolved from libminecraftpe.so / RTLD_DEFAULT
using DeleteVoidFn  = void (*)(void*);
using ReleaseWeakFn = void (*)(void*);
using RecMutexFn    = void (*)(void*);

std::atomic<void*> gMcDeleteFn{nullptr};
std::atomic<void*> gReleaseWeakFn{nullptr};
std::atomic<void*> gRecMutexLockFn{nullptr};
std::atomic<void*> gRecMutexUnlockFn{nullptr};

void resolveRuntimeSymbols() {
    void* mcpe = ::dlopen("libminecraftpe.so", RTLD_NOLOAD | RTLD_NOW);
    auto  find = [&](char const* sym) -> void* {
        void* p = mcpe ? ::dlsym(mcpe, sym) : nullptr;
        if (!p) p = ::dlsym(RTLD_DEFAULT, sym);
        return p;
    };

    if (!gMcDeleteFn.load(std::memory_order_acquire)) {
        void* p = find("_ZdlPv");
        if (!p) p = reinterpret_cast<void*>(&std::free);
        gMcDeleteFn.store(p, std::memory_order_release);
    }
    if (!gReleaseWeakFn.load(std::memory_order_acquire)) {
        gReleaseWeakFn.store(
            find("_ZNSt6__ndk119__shared_weak_count14__release_weakEv"),
            std::memory_order_release
        );
    }
    if (!gRecMutexLockFn.load(std::memory_order_acquire)) {
        gRecMutexLockFn.store(find("_ZNSt6__ndk115recursive_mutex4lockEv"), std::memory_order_release);
    }
    if (!gRecMutexUnlockFn.load(std::memory_order_acquire)) {
        gRecMutexUnlockFn.store(find("_ZNSt6__ndk115recursive_mutex6unlockEv"), std::memory_order_release);
    }

    if (mcpe) ::dlclose(mcpe);
}

class McRecMutexLock {
public:
    explicit McRecMutexLock(void* mutexPtr) noexcept : mMutex(mutexPtr) {
        if (!isSanePtr(mMutex)) {
            mMutex = nullptr;
            return;
        }
        auto lockFn   = reinterpret_cast<RecMutexFn>(gRecMutexLockFn.load(std::memory_order_acquire));
        auto unlockFn = reinterpret_cast<RecMutexFn>(gRecMutexUnlockFn.load(std::memory_order_acquire));
        if (lockFn && unlockFn) {
            lockFn(mMutex);
            mLocked = true;
        }
    }
    ~McRecMutexLock() noexcept {
        if (mLocked && mMutex) {
            auto unlockFn = reinterpret_cast<RecMutexFn>(gRecMutexUnlockFn.load(std::memory_order_acquire));
            if (unlockFn) unlockFn(mMutex);
        }
    }
    McRecMutexLock(McRecMutexLock const&)            = delete;
    McRecMutexLock& operator=(McRecMutexLock const&) = delete;

    [[nodiscard]] bool locked() const noexcept { return mLocked; }

private:
    void* mMutex  = nullptr;
    bool  mLocked = false;
};

// Verified ReadOnlyBinaryStream (sizeof == 0x40)
struct alignas(8) McReadOnlyBinaryStream {
    uintptr_t   vptr           = 0;
    uint8_t     mOwnedBuffer[24]{};
    char const* mData          = nullptr;
    size_t      mSize          = 0;
    size_t      mReadPointer   = 0;
    uint8_t     mHasOverflowed = 0;
    uint8_t     mPad[7]{};

    McReadOnlyBinaryStream(uintptr_t vtableVa, std::string_view view) noexcept
        : vptr(vtableVa), mData(view.data()), mSize(view.size()), mReadPointer(0), mHasOverflowed(0) {}

    ~McReadOnlyBinaryStream() noexcept {
        if (isSaneAddr(vptr)) {
            auto dtorVa = readField<uintptr_t>(reinterpret_cast<void const*>(vptr), 0);
            if (isSaneAddr(dtorVa)) {
                reinterpret_cast<void (*)(void*)>(dtorVa)(this);
            }
        }
    }

    McReadOnlyBinaryStream(McReadOnlyBinaryStream const&)            = delete;
    McReadOnlyBinaryStream& operator=(McReadOnlyBinaryStream const&) = delete;
};
static_assert(sizeof(McReadOnlyBinaryStream) == 0x40, "ReadOnlyBinaryStream must be 0x40 bytes");
static_assert(offsetof(McReadOnlyBinaryStream, mData) == 0x20);
static_assert(offsetof(McReadOnlyBinaryStream, mSize) == 0x28);
static_assert(offsetof(McReadOnlyBinaryStream, mReadPointer) == 0x30);
static_assert(offsetof(McReadOnlyBinaryStream, mHasOverflowed) == 0x38);

// Verified BinaryStream (sizeof == 0x48)
struct alignas(8) McBinaryStream {
    uintptr_t   vptr           = 0;
    uint8_t     mOwnedBuffer[24]{};
    char const* mData          = nullptr;
    size_t      mSize          = 0;
    size_t      mReadPointer   = 0;
    uint8_t     mHasOverflowed = 0;
    uint8_t     mPad[7]{};
    void*       mBuffer        = nullptr;

    explicit McBinaryStream(uintptr_t vtableVa) noexcept
        : vptr(vtableVa), mData(reinterpret_cast<char const*>(&mOwnedBuffer[1])), mBuffer(&mOwnedBuffer[0]) {}

    ~McBinaryStream() noexcept {
        if (isSaneAddr(vptr)) {
            auto dtorVa = readField<uintptr_t>(reinterpret_cast<void const*>(vptr), 0);
            if (isSaneAddr(dtorVa)) {
                reinterpret_cast<void (*)(void*)>(dtorVa)(this);
            }
        }
    }

    [[nodiscard]] std::string extractBytes() const {
        return readLibcxxString(&mOwnedBuffer[0]);
    }

    McBinaryStream(McBinaryStream const&)            = delete;
    McBinaryStream& operator=(McBinaryStream const&) = delete;
};
static_assert(sizeof(McBinaryStream) == 0x48, "BinaryStream must be 0x48 bytes");
static_assert(offsetof(McBinaryStream, mOwnedBuffer) == 0x08);
static_assert(offsetof(McBinaryStream, mBuffer) == 0x40);

// Verified Bedrock::Result<void> (sizeof == 0x48, AAPCS64 x8 indirect sret via non-trivial dtor)
struct alignas(8) BedrockResultVoid {
    uint8_t errorInfo[0x40]{};
    uint8_t hasValue{0};
    uint8_t pad[7]{};

    BedrockResultVoid() noexcept = default;
    BedrockResultVoid(BedrockResultVoid const&) = delete;
    BedrockResultVoid& operator=(BedrockResultVoid const&) = delete;
    ~BedrockResultVoid() noexcept {}
};
static_assert(sizeof(BedrockResultVoid) == 0x48, "Bedrock::Result<void> must be 0x48 bytes");
static_assert(offsetof(BedrockResultVoid, hasValue) == 0x40);

// Verified std::__ndk1::shared_ptr<Packet> (sizeof == 0x10, AAPCS64 x8 indirect sret via non-trivial dtor)
struct alignas(8) McSharedPtrRaw {
    void* ptr{nullptr};
    void* ctrl{nullptr};

    McSharedPtrRaw() noexcept = default;
    McSharedPtrRaw(McSharedPtrRaw const&) = delete;
    McSharedPtrRaw& operator=(McSharedPtrRaw const&) = delete;
    ~McSharedPtrRaw() noexcept {}
};
static_assert(sizeof(McSharedPtrRaw) == 16, "McSharedPtrRaw must be 16 bytes");

// Verified std::__ndk1::vector<T> (sizeof == 24, AAPCS64 x8 indirect sret via non-trivial dtor)
struct alignas(8) McVectorRaw {
    uint8_t* begin{nullptr};
    uint8_t* end{nullptr};
    uint8_t* cap{nullptr};

    McVectorRaw() noexcept = default;
    McVectorRaw(McVectorRaw const&) = delete;
    McVectorRaw& operator=(McVectorRaw const&) = delete;
    ~McVectorRaw() noexcept {}
};
static_assert(sizeof(McVectorRaw) == 24, "McVectorRaw must be 24 bytes");

// Verified std::string_view return in (x0=data, x1=size)
struct SvPair {
    char const* data = nullptr;
    size_t      size = 0;
};

using CreatePacketFn = McSharedPtrRaw (*)(int32_t);
using PktGetIdFn     = int32_t (*)(void const*);
using PktGetNameFn   = SvPair (*)(void const*);
using PktWriteCtxFn  = void (*)(void const*, void*, void const*);
using PktWritePlainFn = void (*)(void const*, void*);
using PktReadCtxFn   = BedrockResultVoid (*)(void*, void*, void const*);
using PktReadPlainFn = BedrockResultVoid (*)(void*, void*);

// RAII owner for a MinecraftPackets::createPacket(id) shared_ptr<Packet>
class PacketHolder {
public:
    PacketHolder() noexcept = default;
    PacketHolder(void* pkt, void* ctrl) noexcept : mPtr(pkt), mCtrl(ctrl) {}
    PacketHolder(PacketHolder&& o) noexcept : mPtr(o.mPtr), mCtrl(o.mCtrl) {
        o.mPtr  = nullptr;
        o.mCtrl = nullptr;
    }
    PacketHolder& operator=(PacketHolder&& o) noexcept {
        if (this != &o) {
            reset();
            mPtr    = o.mPtr;
            mCtrl   = o.mCtrl;
            o.mPtr  = nullptr;
            o.mCtrl = nullptr;
        }
        return *this;
    }
    PacketHolder(PacketHolder const&)            = delete;
    PacketHolder& operator=(PacketHolder const&) = delete;
    ~PacketHolder() noexcept { reset(); }

    void reset() noexcept {
        void* ctrl = mCtrl;
        mPtr       = nullptr;
        mCtrl      = nullptr;
        if (!isSanePtr(ctrl)) return;

        // libc++ __shared_weak_count::__release_shared():
        //   __shared_owners_ at +0x08 (init 0 == 1 owner).
        //   If fetch_sub(1, acq_rel) == 0 -> call vtable[2](ctrl) (__on_zero_shared), then __release_weak(ctrl).
        auto* sharedOwners = reinterpret_cast<int64_t*>(reinterpret_cast<uint8_t*>(ctrl) + 0x08);
        int64_t const prev = __atomic_fetch_sub(sharedOwners, 1, __ATOMIC_ACQ_REL);
        if (prev == 0) {
            uintptr_t const onZeroShared = vtableSlot(ctrl, 2);
            if (isSaneAddr(onZeroShared)) {
                reinterpret_cast<void (*)(void*)>(onZeroShared)(ctrl);
            }
            auto relWeak = reinterpret_cast<ReleaseWeakFn>(gReleaseWeakFn.load(std::memory_order_acquire));
            if (relWeak) {
                relWeak(ctrl);
            } else {
                auto* weakOwners     = reinterpret_cast<int64_t*>(reinterpret_cast<uint8_t*>(ctrl) + 0x10);
                int64_t const prevWk = __atomic_fetch_sub(weakOwners, 1, __ATOMIC_ACQ_REL);
                if (prevWk == 0) {
                    uintptr_t const onZeroWeak = vtableSlot(ctrl, 3);
                    if (isSaneAddr(onZeroWeak)) {
                        reinterpret_cast<void (*)(void*)>(onZeroWeak)(ctrl);
                    }
                }
            }
        }
    }

    [[nodiscard]] void* get() const noexcept { return mPtr; }
    explicit operator bool() const noexcept { return isSanePtr(mPtr); }

private:
    void* mPtr  = nullptr;
    void* mCtrl = nullptr;
};

// ============================================================================
// 2. Global immutable anchors & hook management
// ============================================================================

std::mutex         gInitMutex;
std::atomic<bool>  gInitialized{false};
GameAnchors        gAnchors; // Immutable snapshot captured in init() before installing hooks
GameOpsHookBackend gBackend{};
int32_t            gSnsToNsOff = -1; // Decoded from LoopbackPacketSender::sendToClient(id)
int32_t            gUserSubIdOff = -1; // Optional decoded UserEntityIdentifierComponent::mClientSubId offset

// Cached client NetworkSystem* (populated from onGameTick(ci) and client-side LoopbackPacketSender hooks)
std::atomic<void*> gClientNs{nullptr};

int32_t decodeSnsToNsOff(GameAnchors const& a) noexcept {
    // LoopbackPacketSender::sendToClient(id) has:
    //   ldr x8, [x0/x19, #0x20]
    //   add x0, x8, #<snsToNsOff>   (0x18 in 1.26.10/40, 0x20 in 1.26.60/66)
    //   b   NetworkSystem::send
    if (a.isValidCodePtr(a.lpsSendToClientIdVa)) {
        auto const* insns = reinterpret_cast<uint32_t const*>(a.lpsSendToClientIdVa);
        int32_t     found = -1;
        for (int i = 0; i < 48; ++i) {
            uint32_t const w = insns[i];
            // ADD X0, Xn, #imm12 (sh == 0): 0x91000000 mask 0xFFC0001F
            if ((w & 0xFFC0001Fu) == 0x91000000u) {
                int32_t const imm = static_cast<int32_t>((w >> 10) & 0xFFFu);
                if (imm >= 0x08 && imm <= 0x40) {
                    found = imm;
                }
            }
            // Stop at tail branch or ret
            if ((w & 0xFC000000u) == 0x14000000u || w == 0xD65F03C0u) {
                if (found >= 0) return found;
            }
        }
        if (found >= 0) return found;
    }
    return a.cnsToNsOff >= 0 ? a.cnsToNsOff : 0x20;
}

int32_t decodeUserSubIdOff(GameAnchors const& a) noexcept {
    // In 1.26.10/40: LoopbackPacketSender::sendToClient(user) has `ldrb w3, [x1, #0xb0]`
    // Encoding: LDRB Wt, [Xn, #imm12]: (w & 0xFFC003FFu) == 0x39400023u (Rt=3, Rn=1)
    if (a.isValidCodePtr(a.lpsSendToClientUserVa)) {
        auto const* insns = reinterpret_cast<uint32_t const*>(a.lpsSendToClientUserVa);
        for (int i = 0; i < 48; ++i) {
            uint32_t const w = insns[i];
            if ((w & 0xFFC003FFu) == 0x39400023u) {
                int32_t const imm = static_cast<int32_t>((w >> 10) & 0xFFFu);
                if (imm >= 0x80 && imm <= 0x200) return imm;
            }
        }
    }
    return -1;
}

// ============================================================================
// 3. Game object helpers (Packet, ClientInstance, LocalPlayer, ReflectionCtx)
// ============================================================================

PacketHolder createPacket(int32_t id) {
    if (!gAnchors.isValidCodePtr(gAnchors.mcCreatePacketVa)) return {};
    auto           fn  = reinterpret_cast<CreatePacketFn>(gAnchors.mcCreatePacketVa);
    McSharedPtrRaw raw = fn(id);
    return PacketHolder(raw.ptr, raw.ctrl);
}

int32_t packetGetId(void const* pkt) noexcept {
    uintptr_t const va = vtableSlot(pkt, gAnchors.pktGetIdSlot);
    if (!isSaneAddr(va)) return -1;
    return reinterpret_cast<PktGetIdFn>(va)(pkt);
}

std::string packetGetName(void const* pkt) {
    uintptr_t const va = vtableSlot(pkt, gAnchors.pktGetNameSlot);
    if (!isSaneAddr(va)) return {};
    SvPair const sv = reinterpret_cast<PktGetNameFn>(va)(pkt);
    if (!isSanePtr(sv.data) || sv.size == 0) return {};
    return std::string(sv.data, std::min<size_t>(sv.size, 128u));
}

std::string extractResultErrorAndCleanup(BedrockResultVoid& res) {
    if (res.hasValue != 0) return {};
    int32_t errVal = 0;
    std::memcpy(&errVal, &res.errorInfo[0], sizeof(errVal));
    std::string out = "err=" + std::to_string(errVal);

    // Verified ARM64 Bedrock::ErrorInfo layout (0x40 bytes):
    //   +0x00: int32_t error_code value, +0x08: error_category const*
    //   +0x10: vector<CallStackFrame> { begin, end, cap }, stride 0x50
    //   Each frame: +0x20 std::__ndk1::string message, +0x48 uint8_t hasMessage
    auto delFn  = reinterpret_cast<DeleteVoidFn>(gMcDeleteFn.load(std::memory_order_acquire));
    auto* begin = readField<uint8_t*>(res.errorInfo, 0x10);
    auto* end   = readField<uint8_t*>(res.errorInfo, 0x18);
    if (isSanePtr(begin) && isSanePtr(end) && end >= begin) {
        size_t const bytes = static_cast<size_t>(end - begin);
        if (bytes % 0x50u == 0 && bytes <= 0x50u * 32u) {
            for (uint8_t* f = begin; f < end; f += 0x50u) {
                if (f[0x48] != 0) {
                    std::string msg = readLibcxxString(f + 0x20);
                    if (!msg.empty()) {
                        out += "; " + msg;
                    }
                    if ((f[0x20] & 1u) != 0 && delFn) {
                        void* heapPtr = readField<void*>(f, 0x30);
                        if (isSanePtr(heapPtr)) delFn(heapPtr);
                    }
                }
            }
            if (delFn) delFn(begin);
        }
    }
    return out;
}

bool packetRead(void* pkt, McReadOnlyBinaryStream& stream, void const* reflCtx, std::string* outErr = nullptr) noexcept {
    if (!isSanePtr(pkt)) return false;
    if (isSanePtr(reflCtx) && gAnchors.pktReadCtxSlot >= 0) {
        uintptr_t const va = vtableSlot(pkt, gAnchors.pktReadCtxSlot);
        if (isSaneAddr(va)) {
            BedrockResultVoid res = reinterpret_cast<PktReadCtxFn>(va)(pkt, &stream, reflCtx);
            if (res.hasValue != 0) return true;
            if (outErr) *outErr = "ctx(" + extractResultErrorAndCleanup(res) + ", readPtr=" + std::to_string(stream.mReadPointer) + ")";
            else (void)extractResultErrorAndCleanup(res);
            return false;
        }
    }
    if (gAnchors.pktReadPlainSlot >= 0) {
        uintptr_t const va = vtableSlot(pkt, gAnchors.pktReadPlainSlot);
        if (isSaneAddr(va)) {
            BedrockResultVoid res = reinterpret_cast<PktReadPlainFn>(va)(pkt, &stream);
            if (res.hasValue != 0) return true;
            if (outErr) *outErr = "plain(" + extractResultErrorAndCleanup(res) + ", readPtr=" + std::to_string(stream.mReadPointer) + ")";
            else (void)extractResultErrorAndCleanup(res);
            return false;
        }
    }
    return false;
}

bool packetWrite(void const* pkt, McBinaryStream& stream, void const* reflCtx) noexcept {
    if (!isSanePtr(pkt)) return false;
    if (isSanePtr(reflCtx) && gAnchors.pktWriteCtxSlot >= 0) {
        uintptr_t const va = vtableSlot(pkt, gAnchors.pktWriteCtxSlot);
        if (isSaneAddr(va)) {
            reinterpret_cast<PktWriteCtxFn>(va)(pkt, &stream, reflCtx);
            return true;
        }
    }
    if (gAnchors.pktWritePlainSlot >= 0) {
        uintptr_t const va = vtableSlot(pkt, gAnchors.pktWritePlainSlot);
        if (isSaneAddr(va)) {
            reinterpret_cast<PktWritePlainFn>(va)(pkt, &stream);
            return true;
        }
    }
    return false;
}

void* ciGetLocalPlayer(void* ci) noexcept {
    if (!isSanePtr(ci)) return nullptr;
    uintptr_t va = gAnchors.ciGetLocalPlayerVa;
    if (!isSaneAddr(va) && gAnchors.ciGetLocalPlayerSlot >= 0) {
        va = vtableSlot(ci, gAnchors.ciGetLocalPlayerSlot);
    }
    if (!isSaneAddr(va)) return nullptr;
    void* lp = reinterpret_cast<void* (*)(void*)>(va)(ci);
    return isSanePtr(lp) ? lp : nullptr;
}

void* ciGetPacketSender(void* ci) noexcept {
    if (!isSanePtr(ci)) return nullptr;
    uintptr_t va = gAnchors.ciGetPacketSenderVa;
    if (!isSaneAddr(va) && gAnchors.ciGetPacketSenderSlot >= 0) {
        va = vtableSlot(ci, gAnchors.ciGetPacketSenderSlot);
    }
    if (isSaneAddr(va)) {
        void* lps = reinterpret_cast<void* (*)(void*)>(va)(ci);
        if (isSanePtr(lps)) return lps;
    }
    if (gAnchors.ciPacketSenderOff >= 0) {
        void* lps = readField<void*>(ci, gAnchors.ciPacketSenderOff);
        if (isSanePtr(lps)) return lps;
    }
    return nullptr;
}

void* lpsGetClientNetworkSystem(void* lps) noexcept {
    if (!isSanePtr(lps) || gAnchors.lpsNetworkPtrOff < 0 || gAnchors.lpsNetworkTagOff < 0 || gAnchors.cnsToNsOff < 0) {
        return nullptr;
    }
    uint32_t const tag = readField<uint32_t>(lps, gAnchors.lpsNetworkTagOff);
    if (tag != 0u) return nullptr;
    void* netObj = readField<void*>(lps, gAnchors.lpsNetworkPtrOff);
    if (!isSanePtr(netObj)) return nullptr;
    return reinterpret_cast<uint8_t*>(netObj) + gAnchors.cnsToNsOff;
}

void* lpsGetServerNetworkSystem(void* lps) noexcept {
    if (!isSanePtr(lps) || gAnchors.lpsNetworkPtrOff < 0 || gAnchors.lpsNetworkTagOff < 0 || gSnsToNsOff < 0) {
        return nullptr;
    }
    uint32_t const tag = readField<uint32_t>(lps, gAnchors.lpsNetworkTagOff);
    if (tag != 1u) return nullptr;
    void* netObj = readField<void*>(lps, gAnchors.lpsNetworkPtrOff);
    if (!isSanePtr(netObj)) return nullptr;
    return reinterpret_cast<uint8_t*>(netObj) + gSnsToNsOff;
}

void const* nsGetReflectionCtx(void const* ns) noexcept {
    if (!isSanePtr(ns) || gAnchors.nsReflectionCtxOff < 0) return nullptr;
    void const* ctx = readField<void const*>(ns, gAnchors.nsReflectionCtxOff);
    return isSanePtr(ctx) ? ctx : nullptr;
}

void const* getClientReflectionCtx(void* ci) noexcept {
    void* ns = nullptr;
    if (isSanePtr(ci)) {
        if (void* lps = ciGetPacketSender(ci)) {
            ns = lpsGetClientNetworkSystem(lps);
            if (isSanePtr(ns)) {
                gClientNs.store(ns, std::memory_order_release);
            }
        }
    }
    if (!isSanePtr(ns)) {
        ns = gClientNs.load(std::memory_order_acquire);
    }
    return nsGetReflectionCtx(ns);
}

bool lpSendNetworkPacket(void* lp, void* packet) noexcept {
    if (!isSanePtr(lp) || !isSanePtr(packet)) return false;
    uintptr_t va = gAnchors.lpSendNetworkPacketVa;
    if (!isSaneAddr(va) && gAnchors.lpSendNetworkPacketSlot >= 0) {
        va = vtableSlot(lp, gAnchors.lpSendNetworkPacketSlot);
    }
    if (!isSaneAddr(va)) return false;
    reinterpret_cast<void (*)(void*, void*)>(va)(lp, packet);
    return true;
}

// ============================================================================
// 4. Shared wire-encoding & Base64 helpers
// ============================================================================

std::optional<std::string> base64Decode(std::string_view in) {
    auto value = [](char c) -> int {
        if (c >= 'A' && c <= 'Z') return c - 'A';
        if (c >= 'a' && c <= 'z') return c - 'a' + 26;
        if (c >= '0' && c <= '9') return c - '0' + 52;
        if (c == '+') return 62;
        if (c == '/') return 63;
        return -1;
    };
    while (!in.empty() && in.back() == '=') in.remove_suffix(1);
    if (in.size() % 4 == 1) return std::nullopt;
    std::string out;
    out.reserve(in.size() * 3 / 4);
    uint32_t acc  = 0;
    int      bits = 0;
    for (char c : in) {
        int const v = value(c);
        if (v < 0) return std::nullopt;
        acc = (acc << 6) | static_cast<uint32_t>(v);
        bits += 6;
        if (bits >= 8) {
            bits -= 8;
            out.push_back(static_cast<char>((acc >> bits) & 0xFFu));
        }
    }
    if (acc & ((1u << bits) - 1u)) return std::nullopt;
    return out;
}

size_t readPacketHeader(std::string_view b, uint32_t& header) noexcept {
    header = 0;
    for (size_t i = 0; i < b.size() && i < 5; ++i) {
        auto const c = static_cast<uint8_t>(b[i]);
        header |= static_cast<uint32_t>(c & 0x7fu) << (7u * i);
        if ((c & 0x80u) == 0u) return i + 1;
    }
    return 0;
}

uint32_t packetIdOfWire(std::string_view b) noexcept {
    uint32_t h = 0;
    if (readPacketHeader(b, h) == 0) return 0;
    return h & 0x3ffu;
}

void appendVarUInt(std::string& out, uint32_t v) {
    while (v >= 0x80u) {
        out.push_back(static_cast<char>((v & 0x7fu) | 0x80u));
        v >>= 7u;
    }
    out.push_back(static_cast<char>(v));
}

void appendZigZag32(std::string& out, int32_t v) {
    uint32_t const enc = (static_cast<uint32_t>(v) << 1u) ^ static_cast<uint32_t>(v >> 31);
    appendVarUInt(out, enc);
}

uint64_t steadyNowUs() noexcept {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::microseconds>(Clock::now().time_since_epoch()).count()
    );
}

// ============================================================================
// 5. Feature 1: `send` (PC Send.cpp parity)
// ============================================================================

constexpr std::array<int, 4>  kSendDefaultAllow{9, 77, 78, 97};
constexpr std::array<int, 4>  kSendAlwaysRefused{1, 30, 144, 147};
constexpr std::array<int, 20> kSendClientOwned{
    1, 4, 8, 23, 30, 44, 45, 75, 93, 94, 113, 115, 129, 135, 144, 147, 152, 175, 193, 312
};

std::mutex              gSendMutex;
std::atomic<bool>       gSendAllowAll{false};
std::atomic<uint64_t>   gSendSent{0};
std::atomic<uint64_t>   gSendRefused{0};
std::atomic<uint64_t>   gSendFailed{0};
std::string             gSendLastError; // guarded by gSendMutex

bool sendAlwaysRefused(int id) noexcept {
    return std::find(kSendAlwaysRefused.begin(), kSendAlwaysRefused.end(), id) != kSendAlwaysRefused.end();
}

bool sendClientOwned(int id) noexcept {
    return std::find(kSendClientOwned.begin(), kSendClientOwned.end(), id) != kSendClientOwned.end();
}

int sendEndId() noexcept {
    return gAnchors.mcMaxPacketId > 0 ? gAnchors.mcMaxPacketId + 1 : 400;
}

bool sendIdAllowed(int id, bool allowAll) noexcept {
    if (sendAlwaysRefused(id)) return false;
    if (allowAll) return id > 0 && id < sendEndId() && !sendClientOwned(id);
    return std::find(kSendDefaultAllow.begin(), kSendDefaultAllow.end(), id) != kSendDefaultAllow.end();
}

json sendAllowListJson(bool allowAll) {
    json a = json::array();
    if (allowAll) {
        int const endId = sendEndId();
        for (int id = 1; id < endId; ++id) {
            if (sendIdAllowed(id, true)) a.push_back(id);
        }
        return a;
    }
    for (int id : kSendDefaultAllow) {
        if (!sendAlwaysRefused(id)) a.push_back(id);
    }
    return a;
}

json sendFail(char const* code, std::string const& error) {
    if (std::strcmp(code, "refused") == 0) {
        gSendRefused.fetch_add(1, std::memory_order_relaxed);
    } else {
        gSendFailed.fetch_add(1, std::memory_order_relaxed);
    }
    {
        std::lock_guard lock(gSendMutex);
        gSendLastError = error;
    }
    return {
        {"ok",    false},
        {"code",  code },
        {"error", error},
    };
}

json sendStatsJson() {
    std::lock_guard lock(gSendMutex);
    return {
        {"sent",      gSendSent.load(std::memory_order_relaxed)   },
        {"refused",   gSendRefused.load(std::memory_order_relaxed)},
        {"failed",    gSendFailed.load(std::memory_order_relaxed) },
        {"lastError", gSendLastError                              },
    };
}

// ============================================================================
// 6. Feature 2: `tap` (TapSink + TapJournal + Writer Thread + Remote/Loopback Hooks)
// ============================================================================

enum class TapKind : uint8_t { Clientbound = 1, ServerboundEcho = 2, Marker = 4 };
enum TapFlag : uint8_t {
    kFlagReplay       = 1,
    kFlagReserialized = 2,
    kFlagLocal        = 4,
    kFlagSuppressed   = 8,
};
enum class TapLink : int { None = 0, Remote = 1, Local = 2 };

struct TapFrame {
    TapKind     kind{};
    uint8_t     flags{};
    uint64_t    seq{};
    uint64_t    tUs{};
    std::string bytes; // varint header + body, or UTF-8 JSON for markers
};

constexpr size_t   kTapLagCap      = 32u << 20;
constexpr size_t   kTapJournalCap  = 16u << 20;
constexpr size_t   kTapHeaderSize  = 24;
constexpr uint32_t kTapMaxFrameLen = (16u << 20) + 20;

std::atomic<uint64_t> gTapSeq{0};
std::atomic<int>      gTapLinkType{static_cast<int>(TapLink::None)};

// --- 6A. TapJournal (16 MiB compacting join journal, PC TapJournal.cpp parity) ---

namespace journal {

enum : uint32_t {
    kText                        = 9,
    kSetTime                     = 10,
    kStartGame                   = 11,
    kAddPlayer                   = 12,
    kAddEntity                   = 13,
    kRemoveEntity                = 14,
    kAddItemEntity               = 15,
    kTakeItemEntity              = 17,
    kMoveEntity                  = 18,
    kMovePlayer                  = 19,
    kUpdateBlock                 = 21,
    kLevelEvent                  = 25,
    kEntityEvent                 = 27,
    kMobEffect                   = 28,
    kUpdateAttributes            = 29,
    kMobEquipment                = 31,
    kMobArmorEquipment           = 32,
    kSetEntityData               = 39,
    kSetEntityMotion             = 40,
    kSetHealth                   = 42,
    kAnimate                     = 44,
    kInventoryContent            = 49,
    kInventorySlot               = 50,
    kLevelChunk                  = 58,
    kPlaySound                   = 86,
    kStopSound                   = 87,
    kMoveEntityDelta             = 111,
    kNetworkStackLatency         = 115,
    kSpawnParticleEffect         = 118,
    kLevelSoundEventV2           = 120,
    kNetworkChunkPublisherUpdate = 121,
    kLevelSoundEvent             = 123,
    kLevelEventGeneric           = 124,
    kSubChunk                    = 174,
    kUpdateAbilities             = 187,
    kCurrentStructureFeature     = 314,
};

bool isTransient(uint32_t id) noexcept {
    switch (id) {
    case kText:
    case kAnimate:
    case kPlaySound:
    case kStopSound:
    case kNetworkStackLatency:
    case kSpawnParticleEffect:
    case kLevelSoundEventV2:
    case kLevelSoundEvent:
    case kLevelEventGeneric: return true;
    default: return false;
    }
}

struct Reader {
    std::string_view b;
    size_t           i  = 0;
    bool             ok = true;

    uint64_t uvarint() noexcept {
        uint64_t v = 0;
        for (int shift = 0; shift < 70; shift += 7) {
            if (i >= b.size()) break;
            auto const c = static_cast<uint8_t>(b[i++]);
            v |= static_cast<uint64_t>(c & 0x7fu) << shift;
            if ((c & 0x80u) == 0u) return v;
        }
        ok = false;
        return 0;
    }
    int64_t zigzag() noexcept {
        uint64_t const v = uvarint();
        return static_cast<int64_t>(v >> 1) ^ -static_cast<int64_t>(v & 1);
    }
    int64_t le(size_t n) noexcept {
        if (i + n > b.size()) {
            ok = false;
            return 0;
        }
        uint64_t v = 0;
        for (size_t k = 0; k < n; ++k) {
            v |= static_cast<uint64_t>(static_cast<uint8_t>(b[i + k])) << (8u * k);
        }
        i += n;
        return n == 4 ? static_cast<int64_t>(static_cast<int32_t>(v)) : static_cast<int64_t>(v);
    }
    uint8_t u8() noexcept { return static_cast<uint8_t>(le(1)); }
    void    skip(size_t n) noexcept {
        if (n > b.size() - i) ok = false;
        else i += n;
    }
    std::string_view str() noexcept {
        auto const n = static_cast<size_t>(uvarint());
        if (!ok || n > b.size() - i) {
            ok = false;
            return {};
        }
        std::string_view const s = b.substr(i, n);
        i += n;
        return s;
    }
};

uint64_t fnv(std::string_view s) noexcept {
    uint64_t h = 0xcbf29ce484222325ULL;
    for (char c : s) h = (h ^ static_cast<uint8_t>(c)) * 0x100000001b3ULL;
    return h;
}

int64_t attributeSet(Reader& r) noexcept {
    uint64_t       h = 0;
    uint64_t const n = r.uvarint();
    if (n > 1024) {
        r.ok = false;
        return 0;
    }
    for (uint64_t k = 0; k < n && r.ok; ++k) {
        r.skip(24);
        h += fnv(r.str());
        uint64_t const mods = r.uvarint();
        if (mods > 1024) {
            r.ok = false;
            return 0;
        }
        for (uint64_t m = 0; m < mods && r.ok; ++m) {
            r.str();
            r.str();
            r.skip(13);
        }
    }
    return r.ok ? static_cast<int64_t>(h | 1ULL) : 0;
}

int64_t metadataSet(Reader& r) noexcept {
    uint64_t       h = 0;
    uint64_t const n = r.uvarint();
    if (n > 1024) {
        r.ok = false;
        return 0;
    }
    for (uint64_t k = 0; k < n && r.ok; ++k) {
        uint64_t const key = r.uvarint();
        h += fnv(std::string_view(reinterpret_cast<char const*>(&key), sizeof(key)));
        switch (r.uvarint()) {
        case 0: r.skip(1); break;
        case 1: r.skip(2); break;
        case 2: r.uvarint(); break;
        case 3: r.skip(4); break;
        case 4: r.str(); break;
        case 6:
            r.uvarint();
            r.uvarint();
            r.uvarint();
            break;
        case 7: r.uvarint(); break;
        case 8: r.skip(12); break;
        default: return 0; // 5 = NBT: not walked
        }
    }
    return r.ok ? static_cast<int64_t>(h | 1ULL) : 0;
}

struct Key {
    uint32_t id = 0;
    int64_t  a = 0, b = 0, c = 0, d = 0;
    bool     operator==(Key const&) const = default;
};

struct KeyHash {
    size_t operator()(Key const& k) const noexcept {
        uint64_t h = k.id;
        for (int64_t v : {k.a, k.b, k.c, k.d}) {
            h = (h ^ static_cast<uint64_t>(v)) * 0x100000001b3ULL;
        }
        return static_cast<size_t>(h);
    }
};

struct Parsed {
    uint32_t                id = 0;
    std::optional<Key>      key;
    std::vector<Key>        parts;
    std::optional<uint64_t> entity;
    int64_t                 unique = 0;
};

Parsed parse(std::string_view bytes) {
    Reader r{bytes};
    Parsed p;
    p.id     = static_cast<uint32_t>(r.uvarint() & 0x3ffu);
    auto key = [&](int64_t a = 0, int64_t b = 0, int64_t c = 0, int64_t d = 0) { p.key = Key{p.id, a, b, c, d}; };
    auto rt  = [&] {
        p.entity = r.uvarint();
        return static_cast<int64_t>(*p.entity);
    };

    switch (p.id) {
    case kLevelChunk: {
        int64_t const x = r.zigzag(), z = r.zigzag(), dim = r.zigzag();
        key(x, z, dim);
        break;
    }
    case kSubChunk: {
        r.u8(); // cache_enabled
        int64_t const  dim = r.zigzag();
        int64_t const  ox = r.le(4), oy = r.le(4), oz = r.le(4);
        uint64_t const n = r.uvarint();
        if (n <= 4096) {
            for (uint64_t k = 0; k < n && r.ok; ++k) {
                auto const dx = static_cast<int8_t>(r.u8());
                auto const dy = static_cast<int8_t>(r.u8());
                auto const dz = static_cast<int8_t>(r.u8());
                r.u8(); // result
                if (r.u8()) r.str(); // payload
                for (int m = 0; m < 2 && r.ok; ++m) {
                    r.u8(); // type
                    if (r.u8()) {
                        for (int row = 0; row < 16 && r.ok; ++row) {
                            r.skip(static_cast<size_t>(r.uvarint()));
                        }
                    }
                }
                if (r.u8()) r.skip(8); // blob id
                p.parts.push_back(Key{kSubChunk, dim, ox + dx, oy + dy, oz + dz});
            }
        } else {
            r.ok = false;
        }
        if (!r.ok) p.parts.clear();
        break;
    }
    case kUpdateBlock: {
        int64_t const x = r.zigzag(), y = r.zigzag(), z = r.zigzag();
        r.uvarint();
        r.uvarint();
        int64_t const layer = static_cast<int64_t>(r.uvarint());
        key(x, y, z, layer);
        break;
    }
    case kAddEntity:
    case kAddItemEntity: {
        int64_t const unique = r.zigzag();
        rt();
        key(unique);
        break;
    }
    case kAddPlayer:
        r.skip(16); // uuid
        r.str();    // username
        key(rt());
        break;
    case kRemoveEntity: p.unique = r.zigzag(); break;
    case kInventoryContent: key(static_cast<int64_t>(r.uvarint())); break;
    case kInventorySlot: {
        int64_t const window = static_cast<int64_t>(r.uvarint());
        int64_t const slot   = static_cast<int64_t>(r.uvarint());
        key(window, slot);
        break;
    }
    case kLevelEvent: key(r.zigzag()); break;
    case kUpdateAbilities: key(r.le(8)); break;
    case kSetTime:
    case kSetHealth:
    case kNetworkChunkPublisherUpdate:
    case kCurrentStructureFeature: key(); break;
    case kSetEntityMotion:
    case kMoveEntity:
    case kMovePlayer:
    case kMobArmorEquipment: key(rt()); break;
    case kMoveEntityDelta: {
        int64_t const e = rt();
        int64_t       mask = 0;
        for (int f = 0; f < 6 && r.ok; ++f) {
            if (!r.u8()) continue;
            mask |= (1LL << f);
            r.skip(f < 3 ? 4u : 1u);
        }
        key(e, mask);
        break;
    }
    case kUpdateAttributes: {
        int64_t const e = rt();
        if (int64_t const set = attributeSet(r)) key(e, set);
        break;
    }
    case kSetEntityData: {
        int64_t const e = rt();
        if (int64_t const set = metadataSet(r)) key(e, set);
        break;
    }
    case kMobEffect: {
        int64_t const e = rt();
        r.u8();
        key(e, r.zigzag());
        break;
    }
    case kEntityEvent:
    case kMobEquipment:
    case kTakeItemEntity: rt(); break;
    default: break;
    }

    if (!r.ok) {
        p.key.reset();
        if (p.id != kRemoveEntity) p.unique = 0;
    }
    return p;
}

struct Entry {
    std::shared_ptr<TapFrame const> frame;
    std::optional<Key>              key;
    std::optional<uint64_t>         entity;
    uint32_t                        id = 0;
    std::vector<Key>                parts;
};

struct Stats {
    uint64_t frames    = 0;
    uint64_t bytes     = 0;
    bool     complete  = true;
    uint64_t seen      = 0;
    uint64_t compacted = 0;
    uint64_t pruned    = 0;
    uint64_t transient = 0;
    uint64_t resets    = 0;
    uint64_t overCap   = 0;
    uint64_t replays   = 0;
};

std::mutex                                       gMutex;
std::map<uint64_t, Entry>                        gFrames;
std::unordered_map<Key, uint64_t, KeyHash>       gKeyed;
std::unordered_map<uint64_t, std::set<uint64_t>> gEntities;
std::set<uint64_t>                               gPlayers;
std::unordered_map<Key, uint64_t, KeyHash>       gParts;
std::unordered_map<uint64_t, size_t>             gLiveParts;
uint64_t                                         gBytes    = 0;
bool                                             gComplete = true;
int                                              gLastLink = 0;
Stats                                            gStats{};

void eraseLocked(std::map<uint64_t, Entry>::iterator it) {
    Entry const& e = it->second;
    gBytes -= e.frame->bytes.size();
    if (e.key) gKeyed.erase(*e.key);
    if (e.entity) {
        if (auto eit = gEntities.find(*e.entity); eit != gEntities.end()) {
            eit->second.erase(it->first);
            if (eit->second.empty()) gEntities.erase(eit);
        }
    }
    if (e.id == kAddPlayer) gPlayers.erase(it->first);
    for (Key const& part : e.parts) {
        if (auto pit = gParts.find(part); pit != gParts.end() && pit->second == it->first) {
            gParts.erase(pit);
        }
    }
    gLiveParts.erase(it->first);
    gFrames.erase(it);
}

void clearLocked() {
    gFrames.clear();
    gKeyed.clear();
    gEntities.clear();
    gPlayers.clear();
    gParts.clear();
    gLiveParts.clear();
    gBytes    = 0;
    gComplete = true;
}

void resetLocked() {
    clearLocked();
    ++gStats.resets;
}

void dropEntityLocked(uint64_t runtime) {
    auto eit = gEntities.find(runtime);
    if (eit == gEntities.end()) return;
    std::set<uint64_t> seqs = std::move(eit->second);
    gEntities.erase(eit);
    for (uint64_t seq : seqs) {
        if (auto it = gFrames.find(seq); it != gFrames.end()) eraseLocked(it);
    }
    ++gStats.pruned;
}

bool addPlayerHasUnique(std::string const& bytes, int64_t unique) {
    char pattern[8];
    for (int k = 0; k < 8; ++k) {
        pattern[k] = static_cast<char>(static_cast<uint64_t>(unique) >> (8u * k));
    }
    std::string_view const needle(pattern, sizeof(pattern));
    for (size_t at = bytes.find(needle, 18); at != std::string::npos; at = bytes.find(needle, at + 1)) {
        if (at + 11 > bytes.size()) break;
        auto const perm   = static_cast<uint8_t>(bytes[at + 8]);
        auto const cmd    = static_cast<uint8_t>(bytes[at + 9]);
        auto const layers = static_cast<uint8_t>(bytes[at + 10]);
        if (perm <= 4 && cmd <= 5 && layers >= 1 && layers <= 8) return true;
    }
    return false;
}

void removeEntityLocked(int64_t unique) {
    for (uint32_t id : {kAddEntity, kAddItemEntity}) {
        auto kit = gKeyed.find(Key{id, unique});
        if (kit == gKeyed.end()) continue;
        auto it = gFrames.find(kit->second);
        if (it == gFrames.end()) continue;
        if (it->second.entity) dropEntityLocked(*it->second.entity);
        else eraseLocked(it);
        return;
    }
    for (uint64_t seq : gPlayers) {
        auto it = gFrames.find(seq);
        if (it == gFrames.end() || !addPlayerHasUnique(it->second.frame->bytes, unique)) continue;
        if (it->second.entity) dropEntityLocked(*it->second.entity);
        else eraseLocked(it);
        return;
    }
}

void recordLocked(std::shared_ptr<TapFrame const> const& f, Parsed const& p) {
    ++gStats.seen;
    if (p.id == kStartGame) resetLocked();
    if (isTransient(p.id)) {
        ++gStats.transient;
        return;
    }
    if (p.id == kRemoveEntity) {
        removeEntityLocked(p.unique);
        return;
    }
    if (!f) return;

    auto old = gFrames.end();
    if (p.key) {
        if (auto kit = gKeyed.find(*p.key); kit != gKeyed.end()) old = gFrames.find(kit->second);
    }
    uint64_t const freed = (old != gFrames.end()) ? old->second.frame->bytes.size() : 0;
    if (gBytes - freed + f->bytes.size() > kTapJournalCap) {
        if (gComplete) {
            BEDD_NET_LOGW("tap journal exceeded %zu MiB; late attach incomplete until next join", kTapJournalCap >> 20);
        }
        gComplete = false;
        ++gStats.overCap;
        return;
    }
    if (old != gFrames.end()) {
        eraseLocked(old);
        ++gStats.compacted;
    }
    gBytes += f->bytes.size();
    if (p.key) gKeyed[*p.key] = f->seq;
    if (p.entity) gEntities[*p.entity].insert(f->seq);
    if (p.id == kAddPlayer) gPlayers.insert(f->seq);
    gFrames[f->seq] = Entry{f, p.key, p.entity, p.id, p.parts};
    if (!p.parts.empty()) {
        gLiveParts[f->seq] = p.parts.size();
        for (Key const& part : p.parts) {
            auto [pit, added] = gParts.try_emplace(part, f->seq);
            if (added || pit->second == f->seq) continue;
            uint64_t const older = pit->second;
            pit->second          = f->seq;
            auto live            = gLiveParts.find(older);
            if (live == gLiveParts.end() || --live->second > 0) continue;
            if (auto oit = gFrames.find(older); oit != gFrames.end()) {
                eraseLocked(oit);
                ++gStats.compacted;
            }
        }
    }
}

void onFrame(TapFrame const& f) {
    if ((f.flags & kFlagReplay) != 0) return;
    bool const keep = (f.kind == TapKind::Clientbound);
    Parsed     p;
    std::shared_ptr<TapFrame const> copy;
    if (keep) {
        p = parse(f.bytes);
        if (!isTransient(p.id) && p.id != kRemoveEntity) {
            copy = std::make_shared<TapFrame const>(f);
        }
    }
    std::lock_guard lock(gMutex);
    int const       link = gTapLinkType.load(std::memory_order_acquire);
    if (link != gLastLink) {
        gLastLink = link;
        if (link != static_cast<int>(TapLink::None)) resetLocked();
    }
    if (f.kind == TapKind::Marker && f.bytes.find("\"LINK_UP\"") != std::string::npos) {
        resetLocked();
    }
    if (keep) recordLocked(copy, p);
}

std::vector<TapFrame> snapshotForReplay(bool& outComplete) {
    std::vector<std::shared_ptr<TapFrame const>> ptrs;
    {
        std::lock_guard lock(gMutex);
        ptrs.reserve(gFrames.size());
        for (auto const& [seq, e] : gFrames) ptrs.push_back(e.frame);
        outComplete = gComplete;
        ++gStats.replays;
    }
    std::vector<TapFrame> out;
    out.reserve(ptrs.size());
    for (auto const& ptr : ptrs) {
        TapFrame f = *ptr;
        f.flags    = static_cast<uint8_t>(f.flags | kFlagReplay);
        out.push_back(std::move(f));
    }
    return out;
}

void clear() {
    std::lock_guard lock(gMutex);
    clearLocked();
    gLastLink = static_cast<int>(TapLink::None);
}

Stats getStats() {
    std::lock_guard lock(gMutex);
    Stats s    = gStats;
    s.frames   = gFrames.size();
    s.bytes    = gBytes;
    s.complete = gComplete;
    return s;
}

} // namespace journal

// --- 6B. Single-subscriber writer thread & live queue (PC Tap.cpp parity) ---

std::thread           gTapWriter;
std::atomic<bool>     gTapEnabled{false};
std::atomic<bool>     gTapStopping{false};
std::atomic<bool>     gTapAttached{false};
std::atomic<bool>     gTapUnsubscribeRequested{false};

std::mutex              gQueueMutex;
std::condition_variable gQueueCv;
std::deque<TapFrame>    gQueue;
size_t                  gQueuedBytes    = 0;
bool                    gQueueOverflow  = false;
uint64_t                gOverflowFrames = 0;

std::atomic<uint64_t> gTapIn{0};
std::atomic<uint64_t> gTapOut{0};
std::atomic<uint64_t> gTapDropped{0};
std::atomic<uint64_t> gTapSent{0};
std::atomic<uint64_t> gTapReaders{0};

std::mutex                      gSubMutex;
std::condition_variable         gSubCv;
std::shared_ptr<ws::Connection> gPendingConn;
bool                            gSubscribed = false;
uint64_t                        gSubConnId  = 0;

std::mutex gLastJournalMutex;
json       gLastJournal{
    {"frames",   0    },
    {"bytes",    0    },
    {"complete", false},
};

// Link state (shared by remote & loopback capture hooks)
std::mutex           gLinkMutex;
std::atomic<void*>   gServerConn{nullptr};
std::atomic<void*>   gServerBatchedPeer{nullptr};
std::atomic<bool>    gLoopbackJoined{false};
std::atomic<uint64_t> gLoopbackClientbound{0};
std::atomic<uint64_t> gLoopbackEcho{0};
std::atomic<uint64_t> gLoopbackBytes{0};
std::atomic<uint64_t> gLoopbackGuest{0};

char const* tapLinkTypeName(int type) noexcept {
    return type == static_cast<int>(TapLink::Local) ? "local" : "remote";
}

json tapLinkJson() {
    int const type = gTapLinkType.load(std::memory_order_acquire);
    json      j{
        {"state", type == static_cast<int>(TapLink::None) ? "down" : "up"},
    };
    if (type != static_cast<int>(TapLink::None)) {
        j["type"] = tapLinkTypeName(type);
    }
    return j;
}

TapFrame makeMarkerFrame(json const& j) {
    return TapFrame{
        TapKind::Marker,
        0,
        gTapSeq.fetch_add(1, std::memory_order_relaxed) + 1,
        steadyNowUs(),
        j.dump(),
    };
}

void tapEnqueue(TapFrame&& f) {
    if (!gTapAttached.load(std::memory_order_acquire)) return;
    {
        std::lock_guard lock(gQueueMutex);
        if (!gTapAttached.load(std::memory_order_relaxed)) return;
        if (gQueueOverflow) {
            ++gOverflowFrames;
            return;
        }
        gQueuedBytes += kTapHeaderSize + f.bytes.size();
        if (gQueuedBytes > kTapLagCap) {
            gQueueOverflow  = true;
            gOverflowFrames = gQueue.size() + 1;
            gQueue.clear();
            gQueuedBytes = 0;
        } else {
            gQueue.push_back(std::move(f));
        }
    }
    gQueueCv.notify_one();
}

void tapEmit(TapKind kind, uint8_t flags, std::string bytes) {
    if (!gTapEnabled.load(std::memory_order_acquire)) return;
    TapFrame f{
        kind,
        flags,
        gTapSeq.fetch_add(1, std::memory_order_relaxed) + 1,
        steadyNowUs(),
        std::move(bytes),
    };
    // Journal records first so a frame is either in the replay snapshot or in the live queue (or both, deduped by seq)
    journal::onFrame(f);
    if (gTapAttached.load(std::memory_order_acquire)) {
        tapEnqueue(std::move(f));
    }
}

bool tapFrameWanted(TapKind kind) noexcept {
    if (!gTapEnabled.load(std::memory_order_relaxed)) return false;
    // TapJournal always records Clientbound frames so late subscribers get a complete replay.
    if (kind == TapKind::Clientbound) return true;
    return gTapAttached.load(std::memory_order_relaxed);
}

bool tapWriteFrame(ws::Connection& conn, TapFrame const& f) {
    if (f.bytes.size() + 20 > kTapMaxFrameLen) {
        gTapDropped.fetch_add(1, std::memory_order_relaxed);
        BEDD_NET_LOGW("tap: %zu byte frame exceeds limit; disconnecting reader", f.bytes.size());
        (void)tapWriteFrame(
            conn,
            makeMarkerFrame({
                {"m",     "DROPPED"},
                {"count", 1        },
            })
        );
        return false;
    }
    char           header[kTapHeaderSize]{};
    uint32_t const len = static_cast<uint32_t>(f.bytes.size() + 20);
    std::memcpy(header, &len, 4); // ARM64 little-endian
    header[4] = static_cast<char>(f.kind);
    header[5] = static_cast<char>(f.flags);
    std::memcpy(header + 8, &f.seq, 8);
    std::memcpy(header + 16, &f.tUs, 8);
    if (!conn.send(ws::kBinary, {std::string_view(header, kTapHeaderSize), std::string_view(f.bytes)})) {
        return false;
    }
    gTapSent.fetch_add(1, std::memory_order_relaxed);
    return true;
}

void tapServeReader(ws::Connection& conn) {
    {
        std::lock_guard lock(gQueueMutex);
        gQueue.clear();
        gQueuedBytes    = 0;
        gQueueOverflow  = false;
        gOverflowFrames = 0;
        gTapAttached.store(true, std::memory_order_release);
    }
    gTapReaders.fetch_add(1, std::memory_order_relaxed);

    bool                  complete     = false;
    std::vector<TapFrame> replayFrames = journal::snapshotForReplay(complete);
    uint64_t              lastReplayed = 0;
    uint64_t              replayBytes  = 0;
    for (auto const& f : replayFrames) {
        lastReplayed = std::max(lastReplayed, f.seq);
        replayBytes += f.bytes.size();
    }
    json journalInfo{
        {"frames",   replayFrames.size()},
        {"bytes",    replayBytes        },
        {"complete", complete           },
    };
    {
        std::lock_guard lock(gLastJournalMutex);
        gLastJournal = journalInfo;
    }

    json hello{
        {"m",          "HELLO"                         },
        {"v",          1                               },
        {"tap",        1                               },
        {"protocol",   2                               },
        {"platform",   "android"                       },
        {"mod",        std::string(kModVersion)        },
        {"modVersion", std::string(kModVersion)        },
        {"pid",        static_cast<int64_t>(::getpid())},
        {"link",       tapLinkJson()                   },
        {"journal",    journalInfo                     },
    };

    bool ok         = true;
    bool closeOnErr = false;

    if (!gTapUnsubscribeRequested.load(std::memory_order_acquire) && !gTapStopping.load(std::memory_order_acquire)) {
        ok = tapWriteFrame(conn, makeMarkerFrame(hello))
          && tapWriteFrame(
                 conn,
                 makeMarkerFrame({
                     {"m",      "REPLAY_BEGIN"     },
                     {"frames", replayFrames.size()},
                 })
             );
        for (size_t i = 0; ok && i < replayFrames.size(); ++i) {
            if (gTapUnsubscribeRequested.load(std::memory_order_acquire) || gTapStopping.load(std::memory_order_acquire)) {
                break;
            }
            ok = tapWriteFrame(conn, replayFrames[i]);
        }
        replayFrames.clear();
        replayFrames.shrink_to_fit();
        if (ok && !gTapUnsubscribeRequested.load(std::memory_order_acquire) && !gTapStopping.load(std::memory_order_acquire)) {
            ok = tapWriteFrame(
                conn,
                makeMarkerFrame({
                    {"m",        "REPLAY_END"},
                    {"complete", complete    },
                })
            );
        }
        if (!ok) closeOnErr = true;
    }

    std::deque<TapFrame> batch;
    while (ok && !gTapStopping.load(std::memory_order_acquire)
           && !gTapUnsubscribeRequested.load(std::memory_order_acquire)) {
        uint64_t dropped = 0;
        {
            std::unique_lock lock(gQueueMutex);
            gQueueCv.wait_for(lock, std::chrono::milliseconds(250), [] {
                return gTapStopping.load(std::memory_order_relaxed)
                    || gTapUnsubscribeRequested.load(std::memory_order_relaxed)
                    || gQueueOverflow || !gQueue.empty();
            });
            if (gTapStopping.load(std::memory_order_relaxed)
                || gTapUnsubscribeRequested.load(std::memory_order_relaxed)) {
                break;
            }
            if (gQueueOverflow) {
                dropped = gOverflowFrames;
            } else {
                batch.swap(gQueue);
                gQueuedBytes = 0;
            }
        }
        if (dropped > 0) {
            gTapDropped.fetch_add(dropped, std::memory_order_relaxed);
            BEDD_NET_LOGW("tap: reader lagged >%zu MiB; %llu frames dropped", kTapLagCap >> 20, static_cast<unsigned long long>(dropped));
            (void)tapWriteFrame(
                conn,
                makeMarkerFrame({
                    {"m",     "DROPPED"},
                    {"count", dropped  },
                })
            );
            ok         = false;
            closeOnErr = true;
            break;
        }
        if (batch.empty()) {
            if (conn.closed()) break;
            continue;
        }
        for (auto const& f : batch) {
            if (gTapUnsubscribeRequested.load(std::memory_order_acquire) || gTapStopping.load(std::memory_order_acquire)) {
                break;
            }
            if (f.kind == TapKind::Clientbound && f.seq <= lastReplayed) continue;
            if (!(ok = tapWriteFrame(conn, f))) {
                closeOnErr = true;
                break;
            }
        }
        batch.clear();
    }

    {
        std::lock_guard lock(gQueueMutex);
        gTapAttached.store(false, std::memory_order_release);
        gQueue.clear();
        gQueuedBytes    = 0;
        gQueueOverflow  = false;
        gOverflowFrames = 0;
    }

    if (closeOnErr && !conn.closed()) {
        conn.close(1013, "tap reader dropped");
    }
}

void tapWriterLoop() {
    while (!gTapStopping.load(std::memory_order_acquire)) {
        std::shared_ptr<ws::Connection> conn;
        {
            std::unique_lock lock(gSubMutex);
            gSubCv.wait(lock, [] {
                return gTapStopping.load(std::memory_order_relaxed) || gPendingConn != nullptr;
            });
            if (gTapStopping.load(std::memory_order_relaxed)) break;
            conn = std::move(gPendingConn);
        }
        if (conn) {
            BEDD_NET_LOGI("tap: client %llu subscribed", static_cast<unsigned long long>(conn->id()));
            tapServeReader(*conn);
            BEDD_NET_LOGI("tap: client %llu left the tap", static_cast<unsigned long long>(conn->id()));
        }
        {
            std::lock_guard lock(gSubMutex);
            gSubscribed = false;
            gSubConnId  = 0;
            gTapUnsubscribeRequested.store(false, std::memory_order_release);
        }
        gSubCv.notify_all();
    }
    {
        std::lock_guard lock(gSubMutex);
        gPendingConn.reset();
        gSubscribed = false;
        gSubConnId  = 0;
    }
    gSubCv.notify_all();
}

// --- 6C. Link management & packet capture hooks ---

void tapLinkDown(std::string reason) {
    bool emitDown = false;
    {
        std::lock_guard lock(gLinkMutex);
        if (gServerConn.exchange(nullptr, std::memory_order_acq_rel) != nullptr
            || gTapLinkType.load(std::memory_order_acquire) != static_cast<int>(TapLink::None)) {
            gServerBatchedPeer.store(nullptr, std::memory_order_release);
            gTapLinkType.store(static_cast<int>(TapLink::None), std::memory_order_release);
            gLoopbackJoined.store(false, std::memory_order_release);
            emitDown = true;
        }
    }
    if (emitDown) {
        BEDD_NET_LOGI("tap: link down (%s)", reason.c_str());
        tapEmit(
            TapKind::Marker,
            0,
            json{
                {"m",      "LINK_DOWN"      },
                {"reason", std::move(reason)},
            }.dump()
        );
    }
}

void syncClientLink(void* ns) {
    if (!isSanePtr(ns) || gAnchors.nsConnectionsOff < 0 || gAnchors.netConnTypeOff < 0) return;

    void*   activeConn  = nullptr;
    TapLink activeType  = TapLink::None;
    void*   batchedPeer = nullptr;

    {
        void* mutexPtr = (gAnchors.nsConnectionsMutexOff >= 0)
                           ? (reinterpret_cast<uint8_t*>(ns) + gAnchors.nsConnectionsMutexOff)
                           : nullptr;
        McRecMutexLock guard(mutexPtr);

        auto const vecBegin = readField<uintptr_t>(ns, gAnchors.nsConnectionsOff);
        auto const vecEnd   = readField<uintptr_t>(ns, gAnchors.nsConnectionsOff + 8);
        if (isSaneAddr(vecBegin) && vecEnd >= vecBegin && ((vecEnd - vecBegin) % sizeof(void*)) == 0) {
            size_t const count = std::min<size_t>((vecEnd - vecBegin) / sizeof(void*), 64u);
            auto const*  elems = reinterpret_cast<void* const*>(vecBegin);
            for (size_t i = 0; i < count; ++i) {
                void* c = elems[i];
                if (!isSanePtr(c)) continue;
                int32_t const connType = readField<int32_t>(c, gAnchors.netConnTypeOff);
                activeConn             = c;
                activeType             = (connType == 1) ? TapLink::Local : TapLink::Remote;
                if (activeType == TapLink::Remote && gAnchors.netConnBatchedPeerOff >= 0) {
                    void* bp = readField<void*>(c, gAnchors.netConnBatchedPeerOff);
                    if (isSanePtr(bp)) batchedPeer = bp;
                }
                break;
            }
        }
    }

    if (activeConn == nullptr) {
        if (gServerConn.load(std::memory_order_acquire) != nullptr) {
            tapLinkDown("connection closed");
        }
        return;
    }

    bool shouldEmitUp   = false;
    bool shouldEmitDown = false;
    {
        std::lock_guard lock(gLinkMutex);
        void* const prevConn = gServerConn.load(std::memory_order_acquire);
        int const   prevType = gTapLinkType.load(std::memory_order_acquire);
        if (prevConn == activeConn && prevType == static_cast<int>(activeType)) {
            if (activeType == TapLink::Remote && isSanePtr(batchedPeer)
                && gServerBatchedPeer.load(std::memory_order_acquire) != batchedPeer) {
                gServerBatchedPeer.store(batchedPeer, std::memory_order_release);
            }
            return;
        }
        if (prevConn != nullptr && prevConn != activeConn) {
            shouldEmitDown = true;
        }
        gServerConn.store(activeConn, std::memory_order_release);
        gServerBatchedPeer.store(batchedPeer, std::memory_order_release);
        gTapLinkType.store(static_cast<int>(activeType), std::memory_order_release);
        gLoopbackJoined.store(false, std::memory_order_release);
        shouldEmitUp = true;
    }

    if (shouldEmitDown) {
        tapEmit(
            TapKind::Marker,
            0,
            json{
                {"m",      "LINK_DOWN"                 },
                {"reason", "replaced by a new connection"},
            }.dump()
        );
    }
    if (shouldEmitUp) {
        BEDD_NET_LOGI("tap: link up (%s)", tapLinkTypeName(static_cast<int>(activeType)));
        tapEmit(
            TapKind::Marker,
            0,
            json{
                {"m",    "LINK_UP"                                     },
                {"type", tapLinkTypeName(static_cast<int>(activeType))},
            }.dump()
        );
    }
}

bool shouldSkipEchoPacket(uint32_t id) noexcept {
    return id == 1u || id == 3u || id == 4u || id == 193u;
}

// Inspects server NetworkSystem::mConnections to tell whether `targetId` (optional) is the local player.
// On singleplayer (all connections have mType == 1), fast-paths true without touching NetworkIdentifier layout.
bool serverIsLocalPeer(void* serverNs, void const* targetId) noexcept {
    if (!isSanePtr(serverNs) || gAnchors.nsConnectionsOff < 0 || gAnchors.netConnTypeOff < 0) {
        return true; // best effort when server NS unavailable
    }
    void* mutexPtr = (gAnchors.nsConnectionsMutexOff >= 0)
                       ? (reinterpret_cast<uint8_t*>(serverNs) + gAnchors.nsConnectionsMutexOff)
                       : nullptr;
    McRecMutexLock guard(mutexPtr);

    auto const vecBegin = readField<uintptr_t>(serverNs, gAnchors.nsConnectionsOff);
    auto const vecEnd   = readField<uintptr_t>(serverNs, gAnchors.nsConnectionsOff + 8);
    if (!isSaneAddr(vecBegin) || vecEnd < vecBegin || ((vecEnd - vecBegin) % sizeof(void*)) != 0) {
        return true;
    }
    size_t const count = std::min<size_t>((vecEnd - vecBegin) / sizeof(void*), 64u);
    auto const*  elems = reinterpret_cast<void* const*>(vecBegin);

    bool        hasLocal  = false;
    bool        hasRemote = false;
    void const* localConn = nullptr;
    for (size_t i = 0; i < count; ++i) {
        void* c = elems[i];
        if (!isSanePtr(c)) continue;
        int32_t const connType = readField<int32_t>(c, gAnchors.netConnTypeOff);
        if (connType == 1) {
            hasLocal  = true;
            localConn = c;
        } else {
            hasRemote = true;
        }
    }
    if (!hasLocal) return false;
    if (!hasRemote) return true; // pure singleplayer (no LAN guests)
    if (!isSanePtr(targetId) || !isSanePtr(localConn)) return false;
    // Hosted LAN world: NetworkConnection::mId is at +0x00; compare leading 16 bytes + type tag at +0xa8.
    if (std::memcmp(localConn, targetId, 16) != 0) return false;
    if (gAnchors.netConnTypeOff >= 0xac) {
        if (readField<uint32_t>(localConn, 0xa8) != readField<uint32_t>(targetId, 0xa8)) return false;
    }
    return true;
}

std::string reserializePacket(void const* ns, void const* pkt, uint8_t targetSubId) {
    if (!isSanePtr(pkt) || !isSaneAddr(gAnchors.vtableBinaryStream)) return {};
    int32_t const rawId = packetGetId(pkt);
    if (rawId < 0) return {};
    uint32_t const id        = static_cast<uint32_t>(rawId) & 0x3ffu;
    uint8_t const  senderSub = (gAnchors.pktSenderSubIdOff >= 0)
                                 ? readField<uint8_t>(pkt, gAnchors.pktSenderSubIdOff)
                                 : 0u;

    void const* reflCtx = nsGetReflectionCtx(ns);
    if (!isSanePtr(reflCtx)) {
        reflCtx = nsGetReflectionCtx(gClientNs.load(std::memory_order_acquire));
    }

    McBinaryStream stream(gAnchors.vtableBinaryStream);
    if (!packetWrite(pkt, stream, reflCtx)) return {};
    std::string body = stream.extractBytes();

    std::string out;
    out.reserve(body.size() + 5);
    uint32_t const hdr = id | ((static_cast<uint32_t>(senderSub) & 3u) << 10u)
                       | ((static_cast<uint32_t>(targetSubId) & 3u) << 12u);
    appendVarUInt(out, hdr);
    out.append(body);
    return out;
}

void loopbackPublish(TapKind kind, void const* ns, void const* pkt, uint8_t targetSubId) {
    int32_t const rawId = packetGetId(pkt);
    if (rawId < 0) return;
    uint32_t const id = static_cast<uint32_t>(rawId) & 0x3ffu;
    if (kind == TapKind::Clientbound) {
        gTapIn.fetch_add(1, std::memory_order_relaxed);
        gLoopbackClientbound.fetch_add(1, std::memory_order_relaxed);
        if (id == 11u) gLoopbackJoined.store(true, std::memory_order_release); // start_game
    } else {
        gTapOut.fetch_add(1, std::memory_order_relaxed);
        gLoopbackEcho.fetch_add(1, std::memory_order_relaxed);
    }
    if (!tapFrameWanted(kind)) return;
    std::string bytes = reserializePacket(ns, pkt, targetSubId);
    if (bytes.empty()) return;
    gLoopbackBytes.fetch_add(bytes.size(), std::memory_order_relaxed);
    tapEmit(kind, static_cast<uint8_t>(kFlagReserialized | kFlagLocal), std::move(bytes));
}

// Thread-local re-entrancy guard matching PC TapLoopback.cpp
thread_local void const* tLoopbackPublished = nullptr;

template <typename Fn>
void loopbackGuarded(void const* pkt, bool published, Fn&& callOrig) {
    if (!published) {
        callOrig();
        return;
    }
    struct Restore {
        void const* prev;
        ~Restore() noexcept { tLoopbackPublished = prev; }
    } restore{tLoopbackPublished};
    tLoopbackPublished = pkt;
    callOrig();
}

bool loopbackIsLocalLink() noexcept {
    int const t = gTapLinkType.load(std::memory_order_acquire);
    if (t == static_cast<int>(TapLink::Local)) return true;
    if (t == static_cast<int>(TapLink::None)) {
        void* cns = gClientNs.load(std::memory_order_acquire);
        if (isSanePtr(cns)) {
            syncClientLink(cns);
            return gTapLinkType.load(std::memory_order_acquire) == static_cast<int>(TapLink::Local);
        }
    }
    return false;
}

bool loopbackShouldEcho(void* lps, void const* pkt, void*& outClientNs) {
    if (!isSanePtr(pkt) || tLoopbackPublished == pkt) return false;
    void* cns = lpsGetClientNetworkSystem(lps);
    if (!isSanePtr(cns)) return false;
    gClientNs.store(cns, std::memory_order_release);
    syncClientLink(cns);
    outClientNs = cns;
    int32_t const rawId = packetGetId(pkt);
    if (rawId < 0) return false;
    uint32_t const id = static_cast<uint32_t>(rawId) & 0x3ffu;
    if (id == 1u) gLoopbackJoined.store(false, std::memory_order_release);
    if (gTapLinkType.load(std::memory_order_acquire) != static_cast<int>(TapLink::Local)) return false;
    return !shouldSkipEchoPacket(id);
}

bool loopbackToLocalPlayer(void* lps, void const* targetId, void const* pkt, void*& outServerNs) {
    if (!isSanePtr(pkt) || tLoopbackPublished == pkt) return false;
    void* sns = lpsGetServerNetworkSystem(lps);
    if (!isSanePtr(sns)) return false;
    if (!loopbackIsLocalLink()) return false;
    if (!serverIsLocalPeer(sns, targetId)) {
        gLoopbackGuest.fetch_add(1, std::memory_order_relaxed);
        return false;
    }
    outServerNs = sns;
    return true;
}

// --- Hook trampolines & detours ---

using NsSendFn               = void (*)(void*, void const*, void const*, uint8_t);
using NsSendInternalFn       = void (*)(void*, void const*, void const*, void const*);
using NsRunEventsFn          = void (*)(void*, bool);
using NsOnConnectionClosedFn = void (*)(void*, void const*, int32_t, void const*, void const*, bool, void const*);
using BnpReceivePacketFn     = int32_t (*)(void*, void*, void const*);
using LpsSendFn              = void (*)(void*, void*);
using LpsSendToFn            = void (*)(void*, void const*, uint8_t, void*);
using LpsSendToServerFn      = void (*)(void*, void*);
using LpsSendToClientUserFn  = void (*)(void*, void const*, void const*);
using LpsSendToClientIdFn    = void (*)(void*, void const*, void const*, uint8_t);
using LpsSendToClientsFn     = void (*)(void*, void const*, void const*);
using LpsSendBroadcastFn     = void (*)(void*, void const*);
using LpsSendBroadcastExFn   = void (*)(void*, void const*, uint8_t, void const*);
using CnhHandleIsrFn         = void (*)(void*, void const*, void const*);

void* gOrigNsSend                = nullptr;
void* gOrigNsSendInternal        = nullptr;
void* gOrigNsRunEvents           = nullptr;
void* gOrigNsOnConnectionClosed  = nullptr;
void* gOrigBnpReceivePacket      = nullptr;
void* gOrigLpsSend               = nullptr;
void* gOrigLpsSendTo             = nullptr;
void* gOrigLpsSendToServer       = nullptr;
void* gOrigLpsSendToClientUser   = nullptr;
void* gOrigLpsSendToClientId     = nullptr;
void* gOrigLpsSendToClients      = nullptr;
void* gOrigLpsSendBroadcast      = nullptr;
void* gOrigLpsSendBroadcastExcept = nullptr;
void* gOrigCnhHandleIsr          = nullptr;

void hookNsSend(void* self, void const* id, void const* pkt, uint8_t recipientSubId) {
    if (isSanePtr(self) && self == gClientNs.load(std::memory_order_acquire)) {
        syncClientLink(self);
        if (isSanePtr(pkt) && gAnchors.ccStatusEnabledOff >= 0 && packetGetId(pkt) == 129) {
            auto* mutablePkt = const_cast<void*>(pkt);
            if (readField<uint8_t>(mutablePkt, gAnchors.ccStatusEnabledOff) != 0) {
                writeField<uint8_t>(mutablePkt, gAnchors.ccStatusEnabledOff, 0);
                BEDD_NET_LOGI("tap: disabled ClientCacheStatusPacket::mEnabled");
            }
        }
    }
    auto orig = reinterpret_cast<NsSendFn>(__atomic_load_n(&gOrigNsSend, __ATOMIC_ACQUIRE));
    if (orig) orig(self, id, pkt, recipientSubId);
}

void hookNsSendInternal(void* self, void const* id, void const* pkt, void const* dataStr) {
    if (isSanePtr(self) && self == gClientNs.load(std::memory_order_acquire)
        && gTapLinkType.load(std::memory_order_acquire) == static_cast<int>(TapLink::Remote)) {
        std::string wire = readLibcxxString(dataStr);
        if (!wire.empty() && !shouldSkipEchoPacket(packetIdOfWire(wire))) {
            gTapOut.fetch_add(1, std::memory_order_relaxed);
            if (tapFrameWanted(TapKind::ServerboundEcho)) {
                tapEmit(TapKind::ServerboundEcho, 0, std::move(wire));
            }
        }
    }
    auto orig = reinterpret_cast<NsSendInternalFn>(__atomic_load_n(&gOrigNsSendInternal, __ATOMIC_ACQUIRE));
    if (orig) orig(self, id, pkt, dataStr);
}

void hookNsRunEvents(void* self, bool networkIsCritical) {
    auto orig = reinterpret_cast<NsRunEventsFn>(__atomic_load_n(&gOrigNsRunEvents, __ATOMIC_ACQUIRE));
    if (orig) orig(self, networkIsCritical);
    if (isSanePtr(self) && self == gClientNs.load(std::memory_order_acquire)) {
        syncClientLink(self);
    }
}

void hookNsOnConnectionClosed(
    void*       self,
    void const* id,
    int32_t     discoReason,
    void const* msgFromServer,
    void const* msgBodyOverride,
    bool        skipDisconnectMessage,
    void const* sessionSummary
) {
    if (isSanePtr(self) && self == gClientNs.load(std::memory_order_acquire)) {
        std::string reason = "disconnect(" + std::to_string(discoReason) + ")";
        std::string msg    = readLibcxxString(msgFromServer, 512);
        if (!msg.empty()) {
            reason += ": ";
            reason += msg;
        }
        tapLinkDown(std::move(reason));
    }
    auto orig = reinterpret_cast<NsOnConnectionClosedFn>(__atomic_load_n(&gOrigNsOnConnectionClosed, __ATOMIC_ACQUIRE));
    if (orig) orig(self, id, discoReason, msgFromServer, msgBodyOverride, skipDisconnectMessage, sessionSummary);
}

int32_t hookBnpReceivePacket(void* self, void* outDataStr, void const* outTimePoint) {
    auto orig = reinterpret_cast<BnpReceivePacketFn>(__atomic_load_n(&gOrigBnpReceivePacket, __ATOMIC_ACQUIRE));
    if (!orig) return 1; // BUSY
    int32_t const status = orig(self, outDataStr, outTimePoint);
    if (status == 0 // NetworkPeer::DataStatus::OK (HasData)
        && isSanePtr(self) && self == gServerBatchedPeer.load(std::memory_order_acquire)
        && gTapLinkType.load(std::memory_order_acquire) == static_cast<int>(TapLink::Remote)) {
        gTapIn.fetch_add(1, std::memory_order_relaxed);
        if (tapFrameWanted(TapKind::Clientbound)) {
            std::string wire = readLibcxxString(outDataStr);
            if (!wire.empty()) {
                tapEmit(TapKind::Clientbound, 0, std::move(wire));
            }
        }
    }
    return status;
}

void hookLpsSend(void* self, void* pkt) {
    void*      cns       = nullptr;
    bool const published = loopbackShouldEcho(self, pkt, cns);
    if (published) loopbackPublish(TapKind::ServerboundEcho, cns, pkt, 0);
    auto orig = reinterpret_cast<LpsSendFn>(__atomic_load_n(&gOrigLpsSend, __ATOMIC_ACQUIRE));
    loopbackGuarded(pkt, published, [&] {
        if (orig) orig(self, pkt);
    });
}

void hookLpsSendTo(void* self, void const* id, uint8_t subId, void* pkt) {
    void* ns        = nullptr;
    bool  published = false;
    if (loopbackToLocalPlayer(self, id, pkt, ns)) {
        loopbackPublish(TapKind::Clientbound, ns, pkt, subId);
        published = true;
    } else if (loopbackShouldEcho(self, pkt, ns)) {
        loopbackPublish(TapKind::ServerboundEcho, ns, pkt, 0);
        published = true;
    }
    auto orig = reinterpret_cast<LpsSendToFn>(__atomic_load_n(&gOrigLpsSendTo, __ATOMIC_ACQUIRE));
    loopbackGuarded(pkt, published, [&] {
        if (orig) orig(self, id, subId, pkt);
    });
}

void hookLpsSendToServer(void* self, void* pkt) {
    void*      cns       = nullptr;
    bool const published = loopbackShouldEcho(self, pkt, cns);
    if (published) loopbackPublish(TapKind::ServerboundEcho, cns, pkt, 0);
    auto orig = reinterpret_cast<LpsSendToServerFn>(__atomic_load_n(&gOrigLpsSendToServer, __ATOMIC_ACQUIRE));
    loopbackGuarded(pkt, published, [&] {
        if (orig) orig(self, pkt);
    });
}

void hookLpsSendToClientUser(void* self, void const* userIdComp, void const* pkt) {
    void*      sns   = nullptr;
    bool const local = isSanePtr(userIdComp) && loopbackToLocalPlayer(self, userIdComp, pkt, sns);
    if (local) {
        uint8_t const subId = (gUserSubIdOff >= 0) ? readField<uint8_t>(userIdComp, gUserSubIdOff) : 0u;
        loopbackPublish(TapKind::Clientbound, sns, pkt, subId);
    }
    auto orig = reinterpret_cast<LpsSendToClientUserFn>(__atomic_load_n(&gOrigLpsSendToClientUser, __ATOMIC_ACQUIRE));
    loopbackGuarded(pkt, local, [&] {
        if (orig) orig(self, userIdComp, pkt);
    });
}

void hookLpsSendToClientId(void* self, void const* id, void const* pkt, uint8_t subId) {
    void*      sns   = nullptr;
    bool const local = loopbackToLocalPlayer(self, id, pkt, sns);
    if (local) loopbackPublish(TapKind::Clientbound, sns, pkt, subId);
    auto orig = reinterpret_cast<LpsSendToClientIdFn>(__atomic_load_n(&gOrigLpsSendToClientId, __ATOMIC_ACQUIRE));
    loopbackGuarded(pkt, local, [&] {
        if (orig) orig(self, id, pkt, subId);
    });
}

void hookLpsSendToClients(void* self, void const* idsVec, void const* pkt) {
    void* sns   = nullptr;
    bool  local = false;
    if (isSanePtr(idsVec) && isSanePtr(pkt) && tLoopbackPublished != pkt) {
        auto const vecBegin = readField<uintptr_t>(idsVec, 0);
        auto const vecEnd   = readField<uintptr_t>(idsVec, 8);
        if (vecEnd > vecBegin) {
            sns = lpsGetServerNetworkSystem(self);
            if (isSanePtr(sns) && loopbackIsLocalLink()) {
                // In singleplayer (all connections Local), any non-empty recipient list targets the local player.
                // In hosted LAN, check leading element or fallback when local player has joined.
                if (serverIsLocalPeer(sns, reinterpret_cast<void const*>(vecBegin))
                    || gLoopbackJoined.load(std::memory_order_acquire)) {
                    local = true;
                }
            }
        }
    }
    if (local) loopbackPublish(TapKind::Clientbound, sns, pkt, 0);
    auto orig = reinterpret_cast<LpsSendToClientsFn>(__atomic_load_n(&gOrigLpsSendToClients, __ATOMIC_ACQUIRE));
    loopbackGuarded(pkt, local, [&] {
        if (orig) orig(self, idsVec, pkt);
    });
}

void hookLpsSendBroadcast(void* self, void const* pkt) {
    void*      sns   = lpsGetServerNetworkSystem(self);
    bool const local = isSanePtr(pkt) && tLoopbackPublished != pkt && isSanePtr(sns)
                    && gLoopbackJoined.load(std::memory_order_acquire) && loopbackIsLocalLink();
    if (local) loopbackPublish(TapKind::Clientbound, sns, pkt, 0);
    auto orig = reinterpret_cast<LpsSendBroadcastFn>(__atomic_load_n(&gOrigLpsSendBroadcast, __ATOMIC_ACQUIRE));
    loopbackGuarded(pkt, local, [&] {
        if (orig) orig(self, pkt);
    });
}

void hookLpsSendBroadcastExcept(void* self, void const* exceptId, uint8_t exceptSubId, void const* pkt) {
    void*      sns   = lpsGetServerNetworkSystem(self);
    bool const local = isSanePtr(pkt) && tLoopbackPublished != pkt && isSanePtr(sns)
                    && gLoopbackJoined.load(std::memory_order_acquire) && loopbackIsLocalLink()
                    && !(exceptSubId == 0u && serverIsLocalPeer(sns, exceptId));
    if (local) loopbackPublish(TapKind::Clientbound, sns, pkt, 0);
    auto orig = reinterpret_cast<LpsSendBroadcastExFn>(__atomic_load_n(&gOrigLpsSendBroadcastExcept, __ATOMIC_ACQUIRE));
    loopbackGuarded(pkt, local, [&] {
        if (orig) orig(self, exceptId, exceptSubId, pkt);
    });
}

// ============================================================================
// 7. Feature 3: `stack` (ItemStackRequest wire rewrite + view + Response resync)
// ============================================================================

constexpr int    kPacketItemStackRequest   = 147;
constexpr int     kPacketInventoryTx              = 30;
constexpr size_t  kStackIdMapCap                  = 256;
constexpr int32_t kStackFirstClientReqId          = -0x40000001;
// InventoryTransactionPacket(InventoryMismatch) wire formats:
//   - 1.26.40+ (Cereal + actions): {legacyReqId=0, hasLegacySlots=0, type=1 (InventoryMismatch), actions=0} (4 bytes)
//   - 1.26.3x  (Cereal, empty):    {legacyReqId=0, hasLegacySlots=0, type=1 (InventoryMismatch)}             (3 bytes)
//   - 1.26.10–1.26.2x (legacy):    {legacyReqId=0,                   type=1 (InventoryMismatch), actions=0} (3 bytes)
// Each wire layout only consumes exact bytes without overflow on its matching schema.
constexpr char    kInventoryMismatchWireCereal[4]          = {0x00, 0x00, 0x01, 0x00};
constexpr char    kInventoryMismatchWireCerealNoActions[3] = {0x00, 0x00, 0x01};
constexpr char    kInventoryMismatchWireLegacy[3]          = {0x00, 0x01, 0x00};

std::mutex                       gStackMutex;
std::unordered_map<int32_t, int32_t> gStackIdMap;      // callerReqId -> clientReqId
std::deque<int32_t>              gStackIdOrder;
std::unordered_set<int32_t>      gStackAwaiting;       // pending clientReqIds
std::deque<int32_t>              gStackAwaitingOrder;
int32_t                          gStackNextClientId = kStackFirstClientReqId;

std::atomic<bool>     gStackResyncDue{false};
std::atomic<bool>     gStackResponseHooked{false};
std::atomic<uint64_t> gStackSent{0};
std::atomic<uint64_t> gStackAnswered{0};
std::atomic<uint64_t> gStackRejected{0};
std::atomic<uint64_t> gStackFailed{0};
std::atomic<uint64_t> gStackResyncs{0};

json stackFail(char const* code, std::string const& error) {
    gStackFailed.fetch_add(1, std::memory_order_relaxed);
    return {
        {"ok",    false},
        {"code",  code },
        {"error", error},
    };
}

// Response hook: ClientNetworkHandler::handle(NetworkIdentifier const&, ItemStackResponsePacket const&)
void hookHandleItemStackResponse(void* self, void const* sourceNetId, void const* pkt) {
    auto orig = reinterpret_cast<CnhHandleIsrFn>(__atomic_load_n(&gOrigCnhHandleIsr, __ATOMIC_ACQUIRE));
    if (orig) orig(self, sourceNetId, pkt);

    if (!isSanePtr(pkt) || gAnchors.isrResponsesOff < 0) return;
    // std::vector<ItemStackResponseInfo> at pkt + isrResponsesOff, stride 0x30:
    //   +0x00: uint8_t mResult (0 == Success)
    //   +0x10: int32_t mClientRequestId
    constexpr size_t kIsrInfoStride = 0x30;
    auto const       vecBegin       = readField<uintptr_t>(pkt, gAnchors.isrResponsesOff);
    auto const       vecEnd         = readField<uintptr_t>(pkt, gAnchors.isrResponsesOff + 8);
    if (!isSaneAddr(vecBegin) || vecEnd <= vecBegin || ((vecEnd - vecBegin) % kIsrInfoStride) != 0) return;

    size_t const count = std::min<size_t>((vecEnd - vecBegin) / kIsrInfoStride, 256u);
    bool         needResync = false;
    {
        std::lock_guard lock(gStackMutex);
        if (gStackAwaiting.empty()) return;
        for (size_t i = 0; i < count; ++i) {
            auto const*   elem        = reinterpret_cast<uint8_t const*>(vecBegin) + i * kIsrInfoStride;
            uint8_t const result      = readField<uint8_t>(elem, 0x00);
            int32_t const clientReqId = readField<int32_t>(elem, 0x10);
            if (gStackAwaiting.erase(clientReqId) == 0) continue;
            gStackAnswered.fetch_add(1, std::memory_order_relaxed);
            if (result == 0u) {
                needResync = true;
            } else {
                gStackRejected.fetch_add(1, std::memory_order_relaxed);
            }
        }
    }
    if (needResync) {
        gStackResyncDue.store(true, std::memory_order_release);
    }
}

void sendInventoryResync(void* ci) {
    if (!isSanePtr(ci)) return;
    void* lp = ciGetLocalPlayer(ci);
    if (!isSanePtr(lp)) return;
    if (!isSaneAddr(gAnchors.vtableReadOnlyBinaryStream)) return;

    void const* const reflCtx = getClientReflectionCtx(ci);
    std::string       diag;
    auto tryDeserialize = [&](char const* tag, std::string_view wire, void const* ctx) -> PacketHolder {
        PacketHolder pkt = createPacket(kPacketInventoryTx);
        if (!pkt) return {};
        McReadOnlyBinaryStream stream(gAnchors.vtableReadOnlyBinaryStream, wire);
        std::string            err;
        bool const             ok = packetRead(pkt.get(), stream, ctx, &err);
        if (ok && stream.mHasOverflowed == 0 && stream.mReadPointer == wire.size()) {
            BEDD_NET_LOGI(
                "stack: inventory resync deserialized via %s (%s, %zuB)",
                tag,
                ctx ? "ctx" : "plain",
                wire.size()
            );
            return pkt;
        }
        if (!diag.empty()) diag += " | ";
        diag += std::string(tag) + "(" + (ctx ? "ctx" : "plain") + "): ok=" + (ok ? "1" : "0")
              + " ovf=" + std::to_string(stream.mHasOverflowed) + " ptr=" + std::to_string(stream.mReadPointer) + "/"
              + std::to_string(wire.size());
        if (!err.empty()) diag += " err=" + err;
        return {};
    };

    struct Candidate {
        char const*      tag;
        std::string_view wire;
    };
    Candidate const candidates[] = {
        {"cereal4", std::string_view(kInventoryMismatchWireCereal, sizeof(kInventoryMismatchWireCereal))                  },
        {"cereal3", std::string_view(kInventoryMismatchWireCerealNoActions, sizeof(kInventoryMismatchWireCerealNoActions))},
        {"legacy3", std::string_view(kInventoryMismatchWireLegacy, sizeof(kInventoryMismatchWireLegacy))                  },
    };

    PacketHolder pkt;
    for (auto const& c : candidates) {
        pkt = tryDeserialize(c.tag, c.wire, reflCtx);
        if (pkt) break;
    }
    if (!pkt && reflCtx != nullptr) {
        for (auto const& c : candidates) {
            pkt = tryDeserialize(c.tag, c.wire, nullptr);
            if (pkt) break;
        }
    }
    // Self-discovery fallback: serialize a default InventoryTransactionPacket (NormalTransactionData,
    // variant index 0) using the game's own writer, then locate the unique variant-tag byte where
    // 0x01 (InventoryMismatchData) deserializes cleanly in-place while 0x02 (ItemUseTransactionData)
    // overflows/fails. Handles intermediate Cereal wire layouts (e.g. 1.26.3x) without hardcoding.
    if (!pkt && isSaneAddr(gAnchors.vtableBinaryStream)) {
        auto toHex = [](std::string_view sv) {
            static constexpr char kHex[] = "0123456789abcdef";
            std::string           out;
            out.reserve(sv.size() * 3);
            for (size_t i = 0; i < sv.size(); ++i) {
                if (i) out.push_back(' ');
                auto const b = static_cast<uint8_t>(sv[i]);
                out.push_back(kHex[b >> 4]);
                out.push_back(kHex[b & 0xf]);
            }
            return out;
        };
        void const* const ctxOrder[2] = {reflCtx, nullptr};
        int const         ctxCount    = (reflCtx != nullptr) ? 2 : 1;
        for (int ciIdx = 0; ciIdx < ctxCount && !pkt; ++ciIdx) {
            void const* const probeCtx = ctxOrder[ciIdx];
            PacketHolder      probePkt = createPacket(kPacketInventoryTx);
            if (!probePkt) continue;
            McBinaryStream outStream(gAnchors.vtableBinaryStream);
            if (!packetWrite(probePkt.get(), outStream, probeCtx)) continue;
            std::string const probeWire = outStream.extractBytes();
            BEDD_NET_LOGI(
                "stack: inventory resync probe write (%s, %zuB): [%s]",
                probeCtx ? "ctx" : "plain",
                probeWire.size(),
                toHex(probeWire).c_str()
            );
            if (probeWire.empty() || probeWire.size() > 64) continue;
            for (size_t i = probeWire.size(); i-- > 0;) {
                if (probeWire[i] != 0x00) continue;
                std::string cand1 = probeWire;
                cand1[i]          = 0x01;
                PacketHolder p1   = tryDeserialize("probe1", cand1, probeCtx);
                if (!p1) continue;
                std::string cand2 = probeWire;
                cand2[i]          = 0x02;
                PacketHolder p2   = tryDeserialize("probe2", cand2, probeCtx);
                if (p2) continue; // not the variant tag (e.g. arbitrary int field)
                BEDD_NET_LOGI(
                    "stack: inventory resync discovered variant tag at byte %zu/%zu (%s): [%s]",
                    i,
                    probeWire.size(),
                    probeCtx ? "ctx" : "plain",
                    toHex(cand1).c_str()
                );
                pkt = std::move(p1);
                break;
            }
        }
    }
    if (!pkt) {
        BEDD_NET_LOGE(
            "stack: inventory resync packet failed to deserialize (reflCtx=%p): %s",
            reflCtx,
            diag.c_str()
        );
        return;
    }
    if (lpSendNetworkPacket(lp, pkt.get())) {
        gStackResyncs.fetch_add(1, std::memory_order_relaxed);
    }
}

// --- 7A. Bedrock 1.21.20–1.26 ItemStackRequest wire-bytes rewriter ---

struct IsrRewriteResult {
    bool                                    ok = false;
    std::string                             error;
    std::string                             rewrittenBody;
    json                                    ids = json::array();
    json                                    map = json::object();
    std::vector<std::pair<int32_t, int32_t>> assigned; // (callerId, clientId)
};

IsrRewriteResult rewriteItemStackRequestBody(
    std::string_view                     body,
    std::unordered_map<int32_t, int32_t> workingMap,
    int32_t&                             inOutNextClientId
) {
    IsrRewriteResult res;
    size_t           pos = 0;

    auto failParse = [&](std::string msg) -> IsrRewriteResult {
        res.ok    = false;
        res.error = std::move(msg);
        return res;
    };

    auto readU8 = [&](uint8_t& v) -> bool {
        if (pos >= body.size()) return false;
        v = static_cast<uint8_t>(body[pos++]);
        return true;
    };
    auto readUvarint = [&](uint32_t& outVal, size_t& rawStart, size_t& rawLen) -> bool {
        rawStart = pos;
        outVal   = 0;
        for (int shift = 0; shift < 35; shift += 7) {
            if (pos >= body.size()) return false;
            auto const c = static_cast<uint8_t>(body[pos++]);
            outVal |= static_cast<uint32_t>(c & 0x7fu) << shift;
            if ((c & 0x80u) == 0u) {
                rawLen = pos - rawStart;
                return true;
            }
        }
        return false;
    };
    auto readZigZag32 = [&](int32_t& outVal) -> bool {
        uint32_t u = 0;
        size_t   s = 0, n = 0;
        if (!readUvarint(u, s, n)) return false;
        outVal = static_cast<int32_t>((u >> 1u) ^ -static_cast<int32_t>(u & 1u));
        return true;
    };
    auto copyBytes = [&](size_t n) -> bool {
        if (n > body.size() - pos) return false;
        res.rewrittenBody.append(body.data() + pos, n);
        pos += n;
        return true;
    };
    auto copyUvarint = [&](uint32_t& val) -> bool {
        size_t s = 0, n = 0;
        if (!readUvarint(val, s, n)) return false;
        res.rewrittenBody.append(body.data() + s, n);
        return true;
    };
    auto copyString = [&]() -> bool {
        uint32_t len = 0;
        if (!copyUvarint(len)) return false;
        return copyBytes(len);
    };
    auto copySlotInfo = [&]() -> bool {
        // Bedrock 1.21.20+ FullContainerName: u8 container_enum + u8 has_dynamic_id + optional le_i32 dynamic_id
        uint8_t containerEnum = 0;
        uint8_t hasDyn        = 0;
        if (!readU8(containerEnum)) return false;
        res.rewrittenBody.push_back(static_cast<char>(containerEnum));
        if (!readU8(hasDyn)) return false;
        res.rewrittenBody.push_back(static_cast<char>(hasDyn));
        if (hasDyn != 0u) {
            if (!copyBytes(4)) return false;
        }
        // u8 slot
        if (!copyBytes(1)) return false;
        // zigzag_i32 stack_network_id (negative => ItemStackRequestId; rename if present in map)
        int32_t sid = 0;
        if (!readZigZag32(sid)) return false;
        if (sid < 0) {
            if (auto it = workingMap.find(sid); it != workingMap.end()) {
                sid = it->second;
            }
        }
        appendZigZag32(res.rewrittenBody, sid);
        return true;
    };
    auto copyRecipeIngredient = [&]() -> bool {
        uint8_t type = 0;
        if (!readU8(type)) return false;
        res.rewrittenBody.push_back(static_cast<char>(type));
        switch (type) {
        case 0: break; // Invalid
        case 1: {      // Internal (IntIdMeta): le_i16 itemId; if itemId != 0: le_i16 auxValue
            if (pos + 2 > body.size()) return false;
            int16_t itemId = 0;
            std::memcpy(&itemId, body.data() + pos, 2);
            if (!copyBytes(2)) return false;
            if (itemId != 0 && !copyBytes(2)) return false;
            break;
        }
        case 2: // Molang: string expr + u8 version
            if (!copyString() || !copyBytes(1)) return false;
            break;
        case 3: // ItemTag: string tag
            if (!copyString()) return false;
            break;
        case 4: // Deferred (StringIdMeta): string name + le_i16 aux
            if (!copyString() || !copyBytes(2)) return false;
            break;
        case 5: // ComplexAlias: string name
            if (!copyString()) return false;
            break;
        default: return false;
        }
        // zigzag32 count
        uint32_t dummy = 0;
        return copyUvarint(dummy);
    };

    res.rewrittenBody.reserve(body.size() + 32);

    uint32_t reqCount = 0;
    if (!copyUvarint(reqCount)) return failParse("item_stack_request missing request count");
    if (reqCount == 0) return failParse("item_stack_request has no request");
    if (reqCount > 256) return failParse("item_stack_request has too many requests");

    auto allocClientId = [&]() -> int32_t {
        int32_t const cid = inOutNextClientId;
        inOutNextClientId = (inOutNextClientId > std::numeric_limits<int32_t>::min() + 1)
                              ? (inOutNextClientId - 2)
                              : kStackFirstClientReqId;
        return cid;
    };

    for (uint32_t r = 0; r < reqCount; ++r) {
        int32_t callerId = 0;
        if (!readZigZag32(callerId)) return failParse("item_stack_request truncated request id");
        int32_t const clientId = allocClientId();
        workingMap[callerId]   = clientId;
        res.assigned.emplace_back(callerId, clientId);
        res.ids.push_back(clientId);
        res.map[std::to_string(callerId)] = clientId;
        appendZigZag32(res.rewrittenBody, clientId);

        uint32_t actionCount = 0;
        if (!copyUvarint(actionCount)) return failParse("item_stack_request truncated action count");
        if (actionCount > 256) return failParse("item_stack_request has too many actions");

        bool copiedTailVerbatim = false;
        for (uint32_t a = 0; a < actionCount; ++a) {
            uint8_t actionType = 0;
            if (!readU8(actionType)) return failParse("item_stack_request truncated action type");
            res.rewrittenBody.push_back(static_cast<char>(actionType));

            bool     actionOk = true;
            uint32_t dummy    = 0;
            switch (actionType) {
            case 0: // Take
            case 1: // Place
                actionOk = copyBytes(1) && copySlotInfo() && copySlotInfo();
                break;
            case 2: // Swap
                actionOk = copySlotInfo() && copySlotInfo();
                break;
            case 3: // Drop: count(u8), src(SlotInfo), randomly(u8)
                actionOk = copyBytes(1) && copySlotInfo() && copyBytes(1);
                break;
            case 4: // Destroy: count(u8), src(SlotInfo)
            case 5: // Consume: count(u8), src(SlotInfo)
                actionOk = copyBytes(1) && copySlotInfo();
                break;
            case 6: // Create: result_slot_id(u8)
                actionOk = copyBytes(1);
                break;
            case 9:  // ScreenLabTableCombine
            case 18: // CraftNonImplemented
                actionOk = true;
                break;
            case 10: // BeaconPayment: primary(zz32), secondary(zz32)
                actionOk = copyUvarint(dummy) && copyUvarint(dummy);
                break;
            case 11: { // MineBlock: hotbar_slot(zz32), predicted_durability(zz32), stack_network_id(zz32)
                actionOk = copyUvarint(dummy) && copyUvarint(dummy);
                if (actionOk) {
                    int32_t sid = 0;
                    actionOk    = readZigZag32(sid);
                    if (actionOk) {
                        if (sid < 0) {
                            if (auto it = workingMap.find(sid); it != workingMap.end()) sid = it->second;
                        }
                        appendZigZag32(res.rewrittenBody, sid);
                    }
                }
                break;
            }
            case 12: // CraftRecipe: recipe_network_id(uvarint), times_crafted(u8)
            case 14: // CraftCreative: creative_item_network_id(uvarint), times_crafted(u8)
                actionOk = copyUvarint(dummy) && copyBytes(1);
                break;
            case 13: { // CraftRecipeAuto: recipe_id(uvarint), times_crafted_2(u8), times_crafted(u8), ingredients_count(u8), ingredients[]
                uint8_t ingCount = 0;
                actionOk         = copyUvarint(dummy) && copyBytes(2) && readU8(ingCount);
                if (actionOk) {
                    res.rewrittenBody.push_back(static_cast<char>(ingCount));
                    for (uint8_t k = 0; k < ingCount && actionOk; ++k) {
                        actionOk = copyRecipeIngredient();
                    }
                }
                break;
            }
            case 15: // CraftRecipeOptional: recipe_network_id(uvarint), filtered_string_index(le_i32)
                actionOk = copyUvarint(dummy) && copyBytes(4);
                break;
            case 16: // CraftRepairAndDisenchant: recipe_network_id(uvarint), repair_cost(zz32)
                actionOk = copyUvarint(dummy) && copyUvarint(dummy);
                break;
            case 17: // CraftLoom: pattern_id(string), times_crafted(u8)
                actionOk = copyString() && copyBytes(1);
                break;
            default:
                // Unknown/deprecated action (e.g. 19 CraftResultsDeprecated): if this is the final request,
                // copy remaining bytes verbatim and let the game's Packet::read validate the exact layout.
                if (r + 1 == reqCount) {
                    res.rewrittenBody.append(body.data() + pos, body.size() - pos);
                    pos                = body.size();
                    copiedTailVerbatim = true;
                    break;
                }
                return failParse("item_stack_request unsupported action type " + std::to_string(actionType));
            }
            if (copiedTailVerbatim) break;
            if (!actionOk) {
                return failParse("item_stack_request truncated action " + std::to_string(actionType));
            }
        }

        if (copiedTailVerbatim) break;

        // customNames: uvarint count + count strings
        uint32_t nameCount = 0;
        if (!copyUvarint(nameCount) || nameCount > 64) {
            return failParse("item_stack_request invalid custom names");
        }
        for (uint32_t k = 0; k < nameCount; ++k) {
            if (!copyString()) return failParse("item_stack_request truncated custom name");
        }
        // filterStringCause: le_i32
        if (!copyBytes(4)) return failParse("item_stack_request truncated filter string cause");
    }

    // Append any trailing bytes so Packet::read reports the exact trailing-bytes error message if mismatched.
    if (pos < body.size()) {
        res.rewrittenBody.append(body.data() + pos, body.size() - pos);
    }
    res.ok = true;
    return res;
}

// --- 7B. Inventory view helpers (`stack` `view: true`) ---

bool isItemStackNull(void const* isb) noexcept {
    if (!isSanePtr(isb)) return true;
    if (gAnchors.emptyItemVa != 0 && reinterpret_cast<uintptr_t>(isb) == gAnchors.emptyItemVa) return true;
    if (gAnchors.itemStackValidOff < 0 || gAnchors.itemStackCountOff < 0 || gAnchors.itemStackItemOff < 0) return true;
    uint8_t const valid = readField<uint8_t>(isb, gAnchors.itemStackValidOff);
    uint8_t const count = readField<uint8_t>(isb, gAnchors.itemStackCountOff);
    if (valid == 0 || count == 0) return true;
    // Verified ARM64 ABI: ItemStackBase::mItem (+0x08) is WeakPtr<Item> (double dereference: Counter* -> Item*).
    void* weakCounter = readField<void*>(isb, gAnchors.itemStackItemOff);
    if (!isSanePtr(weakCounter)) return true;
    void* item = readField<void*>(weakCounter, 0);
    return !isSanePtr(item);
}

json itemStackToJson(void const* isb, int slot) {
    uint8_t const count       = readField<uint8_t>(isb, gAnchors.itemStackCountOff);
    void*         weakCounter = readField<void*>(isb, gAnchors.itemStackItemOff);
    void*         item        = readField<void*>(weakCounter, 0);

    std::string rawName;
    if (isSanePtr(item) && gAnchors.itemRawNameIdOff >= 0) {
        // HashedString layout: mHash (+0x00), mStr (+0x08)
        rawName = readLibcxxString(reinterpret_cast<uint8_t const*>(item) + gAnchors.itemRawNameIdOff + 8, 4096);
    }

    json j{
        {"slot",  slot                    },
        {"item",  std::move(rawName)      },
        {"count", static_cast<int>(count) },
    };

    if (gAnchors.itemStackNetIdVariantOff >= 0) {
        auto const*   var = reinterpret_cast<uint8_t const*>(isb) + gAnchors.itemStackNetIdVariantOff;
        uint32_t const idx = readField<uint32_t>(var, 0x10);
        // Verified critical ABI: index 0 (ItemStackNetId) stores int32 at +0x00,
        // whereas index 1 (ItemStackRequestId) stores int32 at +0x08.
        if (idx == 0u) {
            j["stackId"] = readField<int32_t>(var, 0x00);
        } else if (idx == 1u) {
            j["stackId"] = readField<int32_t>(var, 0x08);
        }
    }
    return j;
}

json containerItemsJson(void* container, int beginSlot, int endSlot) {
    json a = json::array();
    if (!isSanePtr(container) || gAnchors.containerGetSizeSlot < 0 || gAnchors.containerGetItemSlot < 0) return a;
    uintptr_t const getSizeVa = vtableSlot(container, gAnchors.containerGetSizeSlot);
    uintptr_t const getItemVa = vtableSlot(container, gAnchors.containerGetItemSlot);
    if (!isSaneAddr(getSizeVa) || !isSaneAddr(getItemVa)) return a;

    int const size  = reinterpret_cast<int (*)(void const*)>(getSizeVa)(container);
    int const limit = std::min(endSlot, std::max(0, size));
    auto      getItemFn = reinterpret_cast<void const* (*)(void const*, int)>(getItemVa);

    for (int i = beginSlot; i < limit; ++i) {
        void const* item = getItemFn(container, i);
        if (!isItemStackNull(item)) {
            a.push_back(itemStackToJson(item, i));
        }
    }
    return a;
}

json buildOpenContainerJson(void* cmm) {
    int8_t containerId   = -1;
    int8_t containerType = -1;

    if (gAnchors.cmmGetContainerIdSlot >= 0) {
        uintptr_t const va = vtableSlot(cmm, gAnchors.cmmGetContainerIdSlot);
        if (isSaneAddr(va)) containerId = static_cast<int8_t>(reinterpret_cast<uint8_t (*)(void const*)>(va)(cmm));
    } else if (gAnchors.cmmContainerIdOff >= 0) {
        containerId = readField<int8_t>(cmm, gAnchors.cmmContainerIdOff);
    }

    if (gAnchors.cmmGetContainerTypeSlot >= 0) {
        uintptr_t const va = vtableSlot(cmm, gAnchors.cmmGetContainerTypeSlot);
        if (isSaneAddr(va)) containerType = static_cast<int8_t>(reinterpret_cast<uint8_t (*)(void const*)>(va)(cmm));
    } else if (gAnchors.cmmContainerTypeOff >= 0) {
        containerType = readField<int8_t>(cmm, gAnchors.cmmContainerTypeOff);
    }

    json items = json::array();
    if (gAnchors.cmmGetItemCopiesSlot >= 0 && gAnchors.sizeofItemStack > 0) {
        uintptr_t const getCopiesVa = vtableSlot(cmm, gAnchors.cmmGetItemCopiesSlot);
        if (isSaneAddr(getCopiesVa)) {
            using GetItemCopiesFn = McVectorRaw (*)(void const*);
            McVectorRaw vec       = reinterpret_cast<GetItemCopiesFn>(getCopiesVa)(cmm);
            if (isSanePtr(vec.begin) && vec.end >= vec.begin) {
                auto const stride    = static_cast<size_t>(gAnchors.sizeofItemStack);
                auto const totalBytes = static_cast<size_t>(vec.end - vec.begin);
                if (totalBytes % stride == 0) {
                    size_t const count = std::min<size_t>(totalBytes / stride, 4096u);
                    for (size_t i = 0; i < count; ++i) {
                        void* elem = vec.begin + i * stride;
                        if (!isItemStackNull(elem)) {
                            items.push_back(itemStackToJson(elem, static_cast<int>(i)));
                        }
                    }
                    // Destroy every game-constructed ItemStack element before freeing the vector storage.
                    for (size_t i = 0; i < count; ++i) {
                        void*           elem   = vec.begin + i * stride;
                        uintptr_t const dtorVa = vtableSlot(elem, 0);
                        if (isSaneAddr(dtorVa)) {
                            reinterpret_cast<void (*)(void*)>(dtorVa)(elem);
                        }
                    }
                }
                auto delFn = reinterpret_cast<DeleteVoidFn>(gMcDeleteFn.load(std::memory_order_acquire));
                if (delFn) delFn(vec.begin);
            }
        }
    }

    return {
        {"containerId", static_cast<int>(containerId)  },
        {"type",        static_cast<int>(containerType)},
        {"items",       std::move(items)               },
    };
}

// ============================================================================
// 8. Hook registry table (clean install/uninstall & status reporting)
// ============================================================================

struct HookEntry {
    char const* name      = nullptr;
    uintptr_t   targetVa  = 0;
    void*       detour    = nullptr;
    void**      origSlot  = nullptr;
    bool        installed = false;
};

std::vector<HookEntry> gTapHooks;
HookEntry              gStackHook{};

json tapHooksJson() {
    json j = json::object();
    std::lock_guard lock(gInitMutex);
    for (auto const& h : gTapHooks) {
        j[h.name] = h.installed;
    }
    return j;
}

json tapInfoJson() {
    auto const js = journal::getStats();
    bool       subscribed = false;
    {
        std::lock_guard lock(gSubMutex);
        subscribed = gSubscribed;
    }
    json lastReplay;
    {
        std::lock_guard lock(gLastJournalMutex);
        lastReplay = gLastJournal;
    }
    return {
        {"enabled",    gTapEnabled.load(std::memory_order_acquire) },
        {"subscribed", subscribed                                  },
        {"attached",   gTapAttached.load(std::memory_order_acquire)},
        {"link",       tapLinkJson()                               },
        {"counters",
         {
             {"in", gTapIn.load(std::memory_order_relaxed)},
             {"out", gTapOut.load(std::memory_order_relaxed)},
             {"dropped", gTapDropped.load(std::memory_order_relaxed)},
             {"sent", gTapSent.load(std::memory_order_relaxed)},
             {"readers", gTapReaders.load(std::memory_order_relaxed)},
         }                                                         },
        {"hooks",      tapHooksJson()                              },
        {"replay",     true                                        },
        {"journal",
         {
             {"frames", js.frames},
             {"bytes", js.bytes},
             {"complete", js.complete},
         }                                                         },
        {"lastReplay", std::move(lastReplay)                       },
        {"loopback",
         {
             {"clientbound", gLoopbackClientbound.load(std::memory_order_relaxed)},
             {"echo", gLoopbackEcho.load(std::memory_order_relaxed)},
             {"bytes", gLoopbackBytes.load(std::memory_order_relaxed)},
             {"guest", gLoopbackGuest.load(std::memory_order_relaxed)},
         }                                                         },
    };
}

} // namespace

// ============================================================================
// 9. Public BeddNetOps methods
// ============================================================================

json BeddNetOps::readHeldItemJson(void const* player) const {
    if (!gInitialized.load(std::memory_order_acquire) || !gAnchors.hasHeldItem || !isSanePtr(player)) return nullptr;
    auto const* supplies = readField<void const*>(player, gAnchors.playerSuppliesOff);
    if (!isSanePtr(supplies)) return nullptr;
    int const slot = readField<int32_t>(supplies, gAnchors.playerInventorySelectedOff);
    if (slot < 0 || slot >= 9) return nullptr;
    auto const* inv = readField<void const*>(supplies, gAnchors.playerInventoryInventoryOff);
    if (!isSanePtr(inv) || stripTag(readField<uintptr_t>(inv, 0)) != gAnchors.vtableInventory) return nullptr;
    auto const size = vtableSlot(inv, gAnchors.containerGetSizeSlot);
    auto const get  = vtableSlot(inv, gAnchors.containerGetItemSlot);
    if (!gAnchors.isValidCodePtr(size) || !gAnchors.isValidCodePtr(get)) return nullptr;
    if (slot >= reinterpret_cast<int (*)(void const*)>(size)(inv)) return nullptr;
    auto const* item = reinterpret_cast<void const* (*)(void const*, int)>(get)(inv, slot);
    if (isItemStackNull(item)) return nullptr;
    auto stack = itemStackToJson(item, slot);
    return json{{"name", std::move(stack.at("item"))}, {"count", stack.at("count")}};
}

bool BeddNetOps::init(GameOpsHookBackend backend) {
    std::lock_guard lock(gInitMutex);
    if (gInitialized.load(std::memory_order_acquire)) return true;

    resolveRuntimeSymbols();
    gBackend      = backend;
    gAnchors      = gameOps().getAnchors();
    gSnsToNsOff   = decodeSnsToNsOff(gAnchors);
    gUserSubIdOff = decodeUserSubIdOff(gAnchors);

    // Install tap capture hooks if anchors support tap
    gTapHooks.clear();
    if (gAnchors.canTap && gBackend.hook != nullptr) {
        gTapHooks = {
            {"NetworkSystem::send",                         gAnchors.nsSendVa,                    reinterpret_cast<void*>(&hookNsSend),                 &gOrigNsSend,                 false},
            {"NetworkSystem::_sendInternal",                gAnchors.nsSendInternalVa,            reinterpret_cast<void*>(&hookNsSendInternal),         &gOrigNsSendInternal,         false},
            {"NetworkSystem::runEvents",                    gAnchors.nsRunEventsVa,               reinterpret_cast<void*>(&hookNsRunEvents),            &gOrigNsRunEvents,            false},
            {"NetworkSystem::onConnectionClosed",           gAnchors.nsOnConnectionClosedVa,      reinterpret_cast<void*>(&hookNsOnConnectionClosed),   &gOrigNsOnConnectionClosed,   false},
            {"BatchedNetworkPeer::_receivePacket",          gAnchors.bnpReceivePacketVa,          reinterpret_cast<void*>(&hookBnpReceivePacket),       &gOrigBnpReceivePacket,       false},
            {"LoopbackPacketSender::send",                  gAnchors.lpsSendVa,                   reinterpret_cast<void*>(&hookLpsSend),                &gOrigLpsSend,                false},
            {"LoopbackPacketSender::sendTo",                gAnchors.lpsSendToVa,                 reinterpret_cast<void*>(&hookLpsSendTo),              &gOrigLpsSendTo,              false},
            {"LoopbackPacketSender::sendToServer",          gAnchors.lpsSendToServerVa,           reinterpret_cast<void*>(&hookLpsSendToServer),        &gOrigLpsSendToServer,        false},
            {"LoopbackPacketSender::sendToClient(user)",    gAnchors.lpsSendToClientUserVa,       reinterpret_cast<void*>(&hookLpsSendToClientUser),    &gOrigLpsSendToClientUser,    false},
            {"LoopbackPacketSender::sendToClient(id)",      gAnchors.lpsSendToClientIdVa,         reinterpret_cast<void*>(&hookLpsSendToClientId),      &gOrigLpsSendToClientId,      false},
            {"LoopbackPacketSender::sendToClients",         gAnchors.lpsSendToClientsVa,          reinterpret_cast<void*>(&hookLpsSendToClients),       &gOrigLpsSendToClients,       false},
            {"LoopbackPacketSender::sendBroadcast",         gAnchors.lpsSendBroadcastVa,          reinterpret_cast<void*>(&hookLpsSendBroadcast),       &gOrigLpsSendBroadcast,       false},
            {"LoopbackPacketSender::sendBroadcast(except)", gAnchors.lpsSendBroadcastExceptVa,    reinterpret_cast<void*>(&hookLpsSendBroadcastExcept), &gOrigLpsSendBroadcastExcept, false},
        };

        int installedCount = 0;
        for (auto& h : gTapHooks) {
            if (!gAnchors.isValidCodePtr(h.targetVa)) continue;
            if (h.origSlot) __atomic_store_n(h.origSlot, nullptr, __ATOMIC_RELEASE);
            bool const hooked = gBackend.hook(reinterpret_cast<void*>(h.targetVa), h.detour, h.origSlot);
            if (hooked && h.origSlot && __atomic_load_n(h.origSlot, __ATOMIC_ACQUIRE) != nullptr) {
                h.installed = true;
                ++installedCount;
            } else {
                if (hooked && gBackend.unhook) {
                    gBackend.unhook(reinterpret_cast<void*>(h.targetVa), h.detour);
                }
                if (h.origSlot) __atomic_store_n(h.origSlot, nullptr, __ATOMIC_RELEASE);
                BEDD_NET_LOGW("tap: failed to hook %s at 0x%llx", h.name, static_cast<unsigned long long>(h.targetVa));
            }
        }

        gTapStopping.store(false, std::memory_order_release);
        gTapUnsubscribeRequested.store(false, std::memory_order_release);
        gTapEnabled.store(true, std::memory_order_release);
        gTapWriter = std::thread(tapWriterLoop);
        BEDD_NET_LOGI("tap: initialized (%d/%zu hooks installed)", installedCount, gTapHooks.size());
    }

    // Install ItemStackResponsePacket handler hook for stack resync
    gStackHook = HookEntry{
        "ClientNetworkHandler::handle(ItemStackResponsePacket)",
        gAnchors.cnhHandleItemStackResponseVa,
        reinterpret_cast<void*>(&hookHandleItemStackResponse),
        &gOrigCnhHandleIsr,
        false,
    };
    if (gAnchors.canStack && gBackend.hook != nullptr && gAnchors.isValidCodePtr(gStackHook.targetVa)) {
        if (gStackHook.origSlot) __atomic_store_n(gStackHook.origSlot, nullptr, __ATOMIC_RELEASE);
        bool const hooked = gBackend.hook(reinterpret_cast<void*>(gStackHook.targetVa), gStackHook.detour, gStackHook.origSlot);
        if (hooked && gStackHook.origSlot && __atomic_load_n(gStackHook.origSlot, __ATOMIC_ACQUIRE) != nullptr) {
            gStackHook.installed = true;
            gStackResponseHooked.store(true, std::memory_order_release);
            BEDD_NET_LOGI("stack: hooked ClientNetworkHandler::handle(ItemStackResponsePacket)");
        } else {
            if (hooked && gBackend.unhook) {
                gBackend.unhook(reinterpret_cast<void*>(gStackHook.targetVa), gStackHook.detour);
            }
            if (gStackHook.origSlot) __atomic_store_n(gStackHook.origSlot, nullptr, __ATOMIC_RELEASE);
            BEDD_NET_LOGW("stack: failed to hook ClientNetworkHandler::handle(ItemStackResponsePacket)");
        }
    }

    gInitialized.store(true, std::memory_order_release);
    return gAnchors.canSend || gAnchors.canTap || gAnchors.canStack;
}

void BeddNetOps::shutdown() {
    if (!gInitialized.exchange(false, std::memory_order_acq_rel)) return;

    gTapEnabled.store(false, std::memory_order_release);

    {
        std::lock_guard lock(gInitMutex);
        if (gBackend.unhook != nullptr) {
            for (auto& h : gTapHooks) {
                if (h.installed && h.targetVa != 0) {
                    gBackend.unhook(reinterpret_cast<void*>(h.targetVa), h.detour);
                    h.installed = false;
                }
                if (h.origSlot) __atomic_store_n(h.origSlot, nullptr, __ATOMIC_RELEASE);
            }
            if (gStackHook.installed && gStackHook.targetVa != 0) {
                gBackend.unhook(reinterpret_cast<void*>(gStackHook.targetVa), gStackHook.detour);
                gStackHook.installed = false;
            }
            __atomic_store_n(&gOrigCnhHandleIsr, nullptr, __ATOMIC_RELEASE);
        }
        gTapHooks.clear();
        gStackResponseHooked.store(false, std::memory_order_release);
    }

    {
        std::lock_guard lock(gSubMutex);
        gTapStopping.store(true, std::memory_order_release);
        gTapUnsubscribeRequested.store(true, std::memory_order_release);
        gPendingConn.reset();
    }
    gQueueCv.notify_all();
    gSubCv.notify_all();

    if (gTapWriter.joinable()) {
        gTapWriter.join();
    }

    journal::clear();
    gClientNs.store(nullptr, std::memory_order_release);
    gServerConn.store(nullptr, std::memory_order_release);
    gServerBatchedPeer.store(nullptr, std::memory_order_release);
    gTapLinkType.store(static_cast<int>(TapLink::None), std::memory_order_release);
    gLoopbackJoined.store(false, std::memory_order_release);
    gStackResyncDue.store(false, std::memory_order_release);
    {
        std::lock_guard lock(gStackMutex);
        gStackIdMap.clear();
        gStackIdOrder.clear();
        gStackAwaiting.clear();
        gStackAwaitingOrder.clear();
    }
}

void BeddNetOps::onClientDisconnected(uint64_t connId) {
    bool matched = false;
    {
        std::lock_guard lock(gSubMutex);
        if (gSubscribed && gSubConnId == connId) {
            matched = true;
            gTapUnsubscribeRequested.store(true, std::memory_order_release);
            if (gPendingConn && gPendingConn->id() == connId) {
                gPendingConn.reset();
                gSubscribed = false;
                gSubConnId  = 0;
            }
        }
    }
    if (matched) {
        gQueueCv.notify_all();
        gSubCv.notify_all();
    }
}

void BeddNetOps::onGameTick(void* ci) {
    if (!gInitialized.load(std::memory_order_relaxed)) return;

    // Fast-path: lazily cache client NetworkSystem* once ClientInstance has a PacketSender
    if (gClientNs.load(std::memory_order_relaxed) == nullptr && isSanePtr(ci)) {
        if (void* lps = ciGetPacketSender(ci)) {
            if (void* ns = lpsGetClientNetworkSystem(lps)) {
                gClientNs.store(ns, std::memory_order_release);
            }
        }
    }

    // Fast-path: single relaxed load; only touch game state when an accepted stack response requested resync
    if (!gStackResyncDue.load(std::memory_order_relaxed)) return;
    if (gStackResyncDue.exchange(false, std::memory_order_acq_rel)) {
        sendInventoryResync(ci);
    }
}

nlohmann::json BeddNetOps::opSend(nlohmann::json const& req) {
    if (!gInitialized.load(std::memory_order_acquire) || !gAnchors.canSend) {
        return {
            {"ok",    false                                          },
            {"code",  "unavailable"                                  },
            {"error", "send anchors are not available on this binary"},
        };
    }

    if (!req.contains("buf")) {
        if (req.contains("allowAll") && req["allowAll"].is_boolean()) {
            gSendAllowAll.store(req["allowAll"].get<bool>(), std::memory_order_release);
        }
        bool const allowAll = gSendAllowAll.load(std::memory_order_acquire);
        return {
            {"ok",       true                       },
            {"allow",    sendAllowListJson(allowAll)},
            {"allowAll", allowAll                   },
            {"stats",    sendStatsJson()            },
        };
    }

    if (!req["buf"].is_string()) {
        return sendFail("bad_args", "'buf' must be a base64 string");
    }

    auto bytes = base64Decode(req["buf"].get<std::string>());
    if (!bytes) {
        return sendFail("bad_args", "'buf' is not base64");
    }

    uint32_t     header = 0;
    size_t const hdrLen = readPacketHeader(*bytes, header);
    if (hdrLen == 0) {
        return sendFail("bad_args", "'buf' has no packet header");
    }

    int const  id       = static_cast<int>(header & 0x3ffu);
    bool const allowAll = gSendAllowAll.load(std::memory_order_acquire)
                       || (req.contains("allowAll") && req["allowAll"].is_boolean() && req["allowAll"].get<bool>());
    if (!sendIdAllowed(id, allowAll)) {
        return sendFail(
            "refused",
            "packet id " + std::to_string(id)
                + ((allowAll && (sendClientOwned(id) || sendAlwaysRefused(id)))
                       ? " is the client's own (not sent, even with allowAll)"
                       : " is not allowed (sendAllow)")
        );
    }

    int timeoutMs = 3000;
    if (req.contains("timeoutMs")) {
        if (!req["timeoutMs"].is_number_integer()) {
            return sendFail("bad_args", "'timeoutMs' must be an integer");
        }
        timeoutMs = static_cast<int>(std::clamp<int64_t>(req["timeoutMs"].get<int64_t>(), 1, 10000));
    }

    std::string const body = bytes->substr(hdrLen);
    json              result;
    std::string       dispatchErr;

    bool const ran = gameOps().runOnGameThread(
        [&](void* ci) {
            if (!isSanePtr(ci)) {
                result = sendFail("not_in_level", "the client is not in a world");
                return;
            }
            void* lp = ciGetLocalPlayer(ci);
            if (!isSanePtr(lp)) {
                result = sendFail("not_in_level", "no local player");
                return;
            }
            PacketHolder pkt = createPacket(id);
            if (!pkt) {
                result = sendFail("bad_args", "the game has no packet with id " + std::to_string(id));
                return;
            }
            if (!isSaneAddr(gAnchors.vtableReadOnlyBinaryStream)) {
                result = sendFail("unavailable", "ReadOnlyBinaryStream vtable not resolved");
                return;
            }
            McReadOnlyBinaryStream stream(gAnchors.vtableReadOnlyBinaryStream, body);
            void const* const      reflCtx = getClientReflectionCtx(ci);
            std::string const      pktName = packetGetName(pkt.get());

            if (!packetRead(pkt.get(), stream, reflCtx)) {
                result = sendFail("bad_args", pktName + " did not read");
                return;
            }
            if (stream.mHasOverflowed != 0) {
                result = sendFail("bad_args", pktName + " is truncated");
                return;
            }
            if (stream.mReadPointer != body.size()) {
                result = sendFail(
                    "bad_args",
                    pktName + " has " + std::to_string(body.size() - stream.mReadPointer)
                        + " bytes the game does not read (protocol mismatch?)"
                );
                return;
            }
            if (!lpSendNetworkPacket(lp, pkt.get())) {
                result = sendFail("unavailable", "LocalPlayer::sendNetworkPacket anchor missing");
                return;
            }
            gSendSent.fetch_add(1, std::memory_order_relaxed);
            result = {
                {"ok",       true   },
                {"packetId", id     },
                {"name",     pktName},
            };
        },
        timeoutMs,
        dispatchErr
    );

    if (!ran) {
        if (dispatchErr.find("timeout") != std::string::npos || dispatchErr.find("timed out") != std::string::npos) {
            return sendFail("timeout", "the client thread did not send it in time; nothing was sent");
        }
        return sendFail("not_in_level", dispatchErr.empty() ? "game thread unavailable" : dispatchErr);
    }
    return result;
}

nlohmann::json BeddNetOps::opStack(nlohmann::json const& req) {
    if (!gInitialized.load(std::memory_order_acquire) || !gAnchors.canStack) {
        return {
            {"ok",      false                                         },
            {"code",    "unavailable"                                 },
            {"enabled", false                                         },
            {"error",   "stack anchors are not available on this binary"},
        };
    }

    if (!req.contains("buf") && !req.contains("view")) {
        return {
            {"ok",      true },
            {"enabled", true },
            {"via",     "raw"},
            {"stats",
             {
                 {"sent", gStackSent.load(std::memory_order_relaxed)},
                 {"answered", gStackAnswered.load(std::memory_order_relaxed)},
                 {"rejected", gStackRejected.load(std::memory_order_relaxed)},
                 {"failed", gStackFailed.load(std::memory_order_relaxed)},
                 {"resyncs", gStackResyncs.load(std::memory_order_relaxed)},
             }           },
        };
    }

    int timeoutMs = 3000;
    if (req.contains("timeoutMs")) {
        if (!req["timeoutMs"].is_number_integer()) {
            return stackFail("bad_args", "'timeoutMs' must be an integer");
        }
        int64_t const t = req["timeoutMs"].get<int64_t>();
        if (t <= 0 || t > 60000) {
            return stackFail("bad_args", "'timeoutMs' must be 1..60000");
        }
        timeoutMs = static_cast<int>(t);
    }

    bool const isView = req.contains("view") && req["view"].is_boolean() && req["view"].get<bool>();
    std::string rawBody;
    if (!isView) {
        if (!req.contains("buf") || !req["buf"].is_string()) {
            return stackFail("bad_args", "'buf' must be a base64 string");
        }
        auto bytes = base64Decode(req["buf"].get<std::string>());
        if (!bytes) {
            return stackFail("bad_args", "'buf' is not base64");
        }
        uint32_t     header = 0;
        size_t const hdrLen = readPacketHeader(*bytes, header);
        if (hdrLen == 0) {
            return stackFail("bad_args", "'buf' has no packet header");
        }
        int const id = static_cast<int>(header & 0x3ffu);
        if (id != kPacketItemStackRequest) {
            return stackFail("bad_args", "packet id " + std::to_string(id) + " is not item_stack_request (147)");
        }
        rawBody = bytes->substr(hdrLen);
    }

    json        result;
    std::string dispatchErr;
    bool const  ran = gameOps().runOnGameThread(
        [&](void* ci) {
            if (!isSanePtr(ci)) {
                result = stackFail("not_in_level", "the client is not in a world");
                return;
            }
            void* lp = ciGetLocalPlayer(ci);
            if (!isSanePtr(lp)) {
                result = stackFail("not_in_level", "no local player");
                return;
            }

            if (isView) {
                json invItems = json::array();
                if (gAnchors.playerSuppliesOff >= 0 && gAnchors.playerInventoryInventoryOff >= 0) {
                    void* supplies = readField<void*>(lp, gAnchors.playerSuppliesOff);
                    if (isSanePtr(supplies)) {
                        void* inv = readField<void*>(supplies, gAnchors.playerInventoryInventoryOff);
                        if (isSanePtr(inv)) {
                            invItems = containerItemsJson(inv, 0, 36);
                        }
                    }
                }

                json uiItems = json::array();
                if (gAnchors.playerUiContainerOff >= 0) {
                    void* uiContainer = reinterpret_cast<uint8_t*>(lp) + gAnchors.playerUiContainerOff;
                    uiItems           = containerItemsJson(uiContainer, 0, 64);
                }

                json r{
                    {"ok",        true               },
                    {"inventory", std::move(invItems)},
                    {"ui",        std::move(uiItems) },
                };

                if (gAnchors.playerContainerManagerOff >= 0) {
                    void* cmm = readField<void*>(lp, gAnchors.playerContainerManagerOff);
                    if (isSanePtr(cmm)) {
                        r["open"] = buildOpenContainerJson(cmm);
                    }
                }
                result = std::move(r);
                return;
            }

            std::unordered_map<int32_t, int32_t> snapshotMap;
            int32_t                              nextId = kStackFirstClientReqId;
            {
                std::lock_guard lock(gStackMutex);
                snapshotMap = gStackIdMap;
                nextId      = gStackNextClientId;
            }

            PacketHolder pkt = createPacket(kPacketItemStackRequest);
            if (!pkt) {
                result = stackFail("bad_args", "the game has no item_stack_request packet");
                return;
            }
            if (!isSaneAddr(gAnchors.vtableReadOnlyBinaryStream)) {
                result = stackFail("unavailable", "ReadOnlyBinaryStream vtable not resolved");
                return;
            }

            void const* const reflCtx = getClientReflectionCtx(ci);
            IsrRewriteResult  rw;

            if (gAnchors.isrIsCereal) {
                // 1.26.40+ Cereal ItemStackRequestPacket: deserialize unmodified wire bytes first
                // (just like PC Stack.cpp), then mutate mRequests in memory.
                McReadOnlyBinaryStream stream(gAnchors.vtableReadOnlyBinaryStream, rawBody);
                std::string            readErr;
                if (!packetRead(pkt.get(), stream, reflCtx, &readErr)) {
                    result = stackFail(
                        "bad_args",
                        readErr.empty() ? "item_stack_request did not read" : ("item_stack_request did not read: " + readErr)
                    );
                    return;
                }
                if (stream.mHasOverflowed != 0) {
                    result = stackFail("bad_args", "item_stack_request is truncated");
                    return;
                }
                if (stream.mReadPointer != rawBody.size()) {
                    result = stackFail(
                        "bad_args",
                        "item_stack_request has " + std::to_string(rawBody.size() - stream.mReadPointer)
                            + " bytes the game does not read (another protocol version?)"
                    );
                    return;
                }

                auto* const pktBytes = reinterpret_cast<uint8_t*>(pkt.get());
                auto* const reqBegin = readField<uint8_t*>(pktBytes, gAnchors.isrRequestsOff);
                auto* const reqEnd   = readField<uint8_t*>(pktBytes, gAnchors.isrRequestsOff + 8);
                auto const  reqStride = static_cast<size_t>(gAnchors.isrRequestStride);
                if (!isSanePtr(reqBegin) || !isSanePtr(reqEnd) || reqEnd <= reqBegin
                    || (static_cast<size_t>(reqEnd - reqBegin) % reqStride) != 0) {
                    result = stackFail("bad_args", "item_stack_request has no request");
                    return;
                }

                size_t const reqCount = static_cast<size_t>(reqEnd - reqBegin) / reqStride;
                if (reqCount == 0 || reqCount > 256) {
                    result = stackFail("bad_args", "item_stack_request has invalid request count");
                    return;
                }

                auto allocClientId = [&]() -> int32_t {
                    int32_t const cid = nextId;
                    nextId            = (nextId > std::numeric_limits<int32_t>::min() + 1) ? (nextId - 2)
                                                                                           : kStackFirstClientReqId;
                    return cid;
                };
                auto renameSlotVariant = [&](uint8_t* slotPtr) {
                    uint8_t* const varPtr = slotPtr + gAnchors.isrSlotNetIdVariantOff;
                    uint32_t const varIdx = readField<uint32_t>(varPtr, 0x10);
                    if (varIdx != 1u) return; // only ItemStackRequestId (index 1); server stack IDs stay
                    int32_t const curId = readField<int32_t>(varPtr, 0x08);
                    if (auto it = snapshotMap.find(curId); it != snapshotMap.end()) {
                        int32_t const newId = it->second;
                        std::memcpy(varPtr + 0x08, &newId, sizeof(newId));
                    }
                };

                auto const actStride = static_cast<size_t>(gAnchors.isrActionVariantStride);
                for (size_t r = 0; r < reqCount; ++r) {
                    uint8_t* const reqPtr   = reqBegin + r * reqStride;
                    int32_t const  callerId = readField<int32_t>(reqPtr, gAnchors.isrDataClientIdOff);
                    int32_t const  clientId = allocClientId();
                    std::memcpy(reqPtr + gAnchors.isrDataClientIdOff, &clientId, sizeof(clientId));
                    snapshotMap[callerId] = clientId;
                    rw.assigned.emplace_back(callerId, clientId);
                    rw.ids.push_back(clientId);
                    rw.map[std::to_string(callerId)] = clientId;

                    auto* const actBegin = readField<uint8_t*>(reqPtr, gAnchors.isrDataActionsOff);
                    auto* const actEnd   = readField<uint8_t*>(reqPtr, gAnchors.isrDataActionsOff + 8);
                    if (isSanePtr(actBegin) && isSanePtr(actEnd) && actEnd > actBegin
                        && (static_cast<size_t>(actEnd - actBegin) % actStride) == 0) {
                        size_t const actCount = static_cast<size_t>(actEnd - actBegin) / actStride;
                        for (size_t a = 0; a < actCount; ++a) {
                            uint8_t* const actPtr = actBegin + a * actStride;
                            uint32_t const vIdx   = readField<uint32_t>(actPtr, gAnchors.isrActionVariantIndexOff);
                            if (vIdx < 6u) {
                                int32_t const sOff = gAnchors.isrActionSrcOff[vIdx];
                                int32_t const dOff = gAnchors.isrActionDstOff[vIdx];
                                if (sOff >= 0) renameSlotVariant(actPtr + sOff);
                                if (dOff >= 0) renameSlotVariant(actPtr + dOff);
                            }
                        }
                    }
                }
                rw.ok = true;
            } else {
                // Pre-1.26.40 manual ItemStackRequestPacket: rewrite request IDs & pending stack IDs in wire bytes
                rw = rewriteItemStackRequestBody(rawBody, std::move(snapshotMap), nextId);
                if (!rw.ok) {
                    result = stackFail("bad_args", rw.error);
                    return;
                }

                McReadOnlyBinaryStream stream(gAnchors.vtableReadOnlyBinaryStream, rw.rewrittenBody);
                std::string            readErr;
                if (!packetRead(pkt.get(), stream, reflCtx, &readErr)) {
                    result = stackFail(
                        "bad_args",
                        readErr.empty() ? "item_stack_request did not read" : ("item_stack_request did not read: " + readErr)
                    );
                    return;
                }
                if (stream.mHasOverflowed != 0) {
                    result = stackFail("bad_args", "item_stack_request is truncated");
                    return;
                }
                if (stream.mReadPointer != rw.rewrittenBody.size()) {
                    result = stackFail(
                        "bad_args",
                        "item_stack_request has " + std::to_string(rw.rewrittenBody.size() - stream.mReadPointer)
                            + " bytes the game does not read (another protocol version?)"
                    );
                    return;
                }
            }

            // Commit ID mappings & awaiting set right before sending
            {
                std::lock_guard lock(gStackMutex);
                gStackNextClientId = nextId;
                for (auto const& [callerId, clientId] : rw.assigned) {
                    if (gStackIdMap.insert_or_assign(callerId, clientId).second) {
                        gStackIdOrder.push_back(callerId);
                    }
                    while (gStackIdOrder.size() > kStackIdMapCap) {
                        gStackIdMap.erase(gStackIdOrder.front());
                        gStackIdOrder.pop_front();
                    }
                    if (gStackAwaiting.insert(clientId).second) {
                        gStackAwaitingOrder.push_back(clientId);
                    }
                    while (gStackAwaitingOrder.size() > kStackIdMapCap) {
                        gStackAwaiting.erase(gStackAwaitingOrder.front());
                        gStackAwaitingOrder.pop_front();
                    }
                }
            }

            if (!lpSendNetworkPacket(lp, pkt.get())) {
                // Roll back awaiting ids if send couldn't invoke
                std::lock_guard lock(gStackMutex);
                for (auto const& [callerId, clientId] : rw.assigned) {
                    (void)callerId;
                    gStackAwaiting.erase(clientId);
                }
                result = stackFail("unavailable", "LocalPlayer::sendNetworkPacket anchor missing");
                return;
            }

            gStackSent.fetch_add(rw.assigned.size(), std::memory_order_relaxed);
            result = {
                {"ok",         true                },
                {"via",        "raw"               },
                {"requestIds", std::move(rw.ids)   },
                {"map",        std::move(rw.map)   },
            };
        },
        timeoutMs,
        dispatchErr
    );

    if (!ran) {
        if (dispatchErr.find("timeout") != std::string::npos || dispatchErr.find("timed out") != std::string::npos) {
            return stackFail("timeout", "the client thread did not send it in time");
        }
        return stackFail("not_in_level", dispatchErr.empty() ? "game thread unavailable" : dispatchErr);
    }
    return result;
}

nlohmann::json BeddNetOps::opTap(
    nlohmann::json const&                  req,
    std::shared_ptr<ws::Connection> const& conn,
    std::function<void()>&                 outAfterReply
) {
    if (!gInitialized.load(std::memory_order_acquire) || !gTapEnabled.load(std::memory_order_acquire)) {
        return {
            {"ok",    false                                          },
            {"code",  "disabled"                                     },
            {"key",   "tap"                                          },
            {"error", "the tap is not available on this binary"      },
        };
    }

    if (req.contains("action") && !req["action"].is_string()) {
        return {
            {"ok",    false                        },
            {"code",  "bad_request"                },
            {"error", "'action' must be a string"  },
        };
    }

    std::string const action = req.value("action", std::string{});
    if (action.empty() || action == "status") {
        json r{
            {"ok", true},
        };
        r.update(tapInfoJson());
        return r;
    }

    if (action == "unsubscribe" || action == "stop") {
        {
            std::unique_lock lock(gSubMutex);
            gTapUnsubscribeRequested.store(true, std::memory_order_release);
            if (gPendingConn) {
                gPendingConn.reset();
                gSubscribed = false;
                gSubConnId  = 0;
            }
            gQueueCv.notify_all();
            gSubCv.notify_all();
            if (gSubscribed && std::this_thread::get_id() != gTapWriter.get_id()) {
                gSubCv.wait_for(lock, std::chrono::milliseconds(500), [] {
                    return !gSubscribed || gTapStopping.load(std::memory_order_relaxed);
                });
            }
        }
        return {
            {"ok",         true },
            {"subscribed", false},
        };
    }

    if (action != "subscribe" && action != "start") {
        return {
            {"ok",    false                                                                        },
            {"code",  "bad_request"                                                                },
            {"error", "unknown tap action '" + action + "' (subscribe, unsubscribe, status)"       },
        };
    }

    if (!conn) {
        return {
            {"ok",    false                                },
            {"code",  "bad_request"                        },
            {"error", "subscribe needs a client connection"},
        };
    }

    {
        std::lock_guard lock(gSubMutex);
        if (gTapStopping.load(std::memory_order_acquire)) {
            return {
                {"ok",    false             },
                {"code",  "disabled"        },
                {"error", "BeDD is unloading"},
            };
        }
        if (gSubscribed) {
            return {
                {"ok",    false                                                        },
                {"code",  "busy"                                                       },
                {"error", "another client is subscribed to the tap (one at a time)"    },
            };
        }
        gSubscribed = true;
        gSubConnId  = conn->id();
        gTapUnsubscribeRequested.store(false, std::memory_order_release);
    }

    outAfterReply = [conn]() {
        {
            std::lock_guard lock(gSubMutex);
            if (gTapStopping.load(std::memory_order_acquire)
                || gTapUnsubscribeRequested.load(std::memory_order_acquire)
                || !gSubscribed || gSubConnId != conn->id() || conn->closed()) {
                if (gSubscribed && gSubConnId == conn->id()) {
                    gSubscribed = false;
                    gSubConnId  = 0;
                }
                gSubCv.notify_all();
                return;
            }
            gPendingConn = conn;
        }
        gSubCv.notify_all();
    };

    return {
        {"ok", true},
    };
}

nlohmann::json BeddNetOps::getStatusJson() const {
    bool const init = gInitialized.load(std::memory_order_acquire);
    return {
        {"initialized", init                                                      },
        {"canSend",     init && gAnchors.canSend                                  },
        {"canTap",      init && gAnchors.canTap                                   },
        {"canStack",    init && gAnchors.canStack                                 },
        {"send",
         {
             {"enabled", init && gAnchors.canSend},
             {"allowAll", gSendAllowAll.load(std::memory_order_relaxed)},
             {"stats", sendStatsJson()},
         }                                                                        },
        {"tap",         tapInfoJson()                                             },
        {"stack",
         {
             {"enabled", init && gAnchors.canStack},
             {"hooked", gStackResponseHooked.load(std::memory_order_relaxed)},
             {"via", "raw"},
             {"stats",
              {
                  {"sent", gStackSent.load(std::memory_order_relaxed)},
                  {"answered", gStackAnswered.load(std::memory_order_relaxed)},
                  {"rejected", gStackRejected.load(std::memory_order_relaxed)},
                  {"failed", gStackFailed.load(std::memory_order_relaxed)},
                  {"resyncs", gStackResyncs.load(std::memory_order_relaxed)},
              }},
         }                                                                        },
    };
}

BeddNetOps& netOps() {
    static BeddNetOps instance;
    return instance;
}

} // namespace bedd::android
