#pragma once

// Compile-time Minecraft Bedrock version helpers populated by xmake.lua (--mc_version=26.xx).
#ifndef BEDD_MC_MAJOR
#define BEDD_MC_MAJOR 26
#endif

#ifndef BEDD_MC_MINOR
#define BEDD_MC_MINOR 60
#endif

#ifndef BEDD_MC_VERSION_NUM
#define BEDD_MC_VERSION_NUM (BEDD_MC_MAJOR * 100 + BEDD_MC_MINOR)
#endif

#define BEDD_MC_AT_LEAST(maj, min) (BEDD_MC_VERSION_NUM >= ((maj) * 100 + (min)))
#define BEDD_MC_BEFORE(maj, min)   (BEDD_MC_VERSION_NUM < ((maj) * 100 + (min)))

#include <cstddef>
#include <cstring>
#include <new>
#include <optional>
#include <type_traits>

namespace bedd::compat {

// LeviLamina 26.20 headers declare (without defining) copy operations on NetherNet::P2P::NetworkID
// and NetherNet::Realms::NetworkID, causing LNK2019 when copying NetworkIdentifier by value.
// NetworkIdentifier itself is trivially destructible POD bytes; store/copy via memcpy on 26.20.
template <class T>
class OptionalValue {
public:
    OptionalValue()                     = default;
    OptionalValue(OptionalValue const&) = default;

    explicit operator bool() const noexcept { return mHas; }
    T const& operator*() const noexcept { return *std::launder(reinterpret_cast<T const*>(mBuf)); }
    void     emplace(T const& v) noexcept {
        static_assert(std::is_trivially_destructible_v<T>);
        if (static_cast<void const*>(mBuf) != static_cast<void const*>(&v)) {
            std::memcpy(mBuf, &v, sizeof(T));
        }
        mHas = true;
    }
    OptionalValue& operator=(T const& v) noexcept {
        emplace(v);
        return *this;
    }
    OptionalValue& operator=(OptionalValue const& other) noexcept {
        if (this == &other) return *this;
        if (other.mHas) emplace(*other);
        else reset();
        return *this;
    }
    void reset() noexcept { mHas = false; }

private:
    alignas(T) std::byte mBuf[sizeof(T)]{};
    bool mHas = false;
};

#if BEDD_MC_BEFORE(26, 32)
template <class T>
using OptionalNetId = OptionalValue<T>;
#else
template <class T>
using OptionalNetId = std::optional<T>;
#endif

} // namespace bedd::compat
