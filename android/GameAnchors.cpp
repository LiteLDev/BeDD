#include "GameAnchors.h"

#ifndef BEDD_OFFLINE_ELF_LOADER
#include <dlfcn.h>
#include <elf.h>
#include <link.h>
#else
#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif
#include <cstdlib>
#include <fstream>
#endif

#include <algorithm>
#include <array>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <unordered_map>
#include <utility>
#include <vector>

namespace bedd::android {

namespace {

#ifdef BEDD_OFFLINE_ELF_LOADER

using Elf64_Addr   = uint64_t;
using Elf64_Off    = uint64_t;
using Elf64_Half   = uint16_t;
using Elf64_Word   = uint32_t;
using Elf64_Sword  = int32_t;
using Elf64_Xword  = uint64_t;
using Elf64_Sxword = int64_t;

struct Elf64_Ehdr {
    unsigned char e_ident[16];
    Elf64_Half    e_type;
    Elf64_Half    e_machine;
    Elf64_Word    e_version;
    Elf64_Addr    e_entry;
    Elf64_Off     e_phoff;
    Elf64_Off     e_shoff;
    Elf64_Word    e_flags;
    Elf64_Half    e_ehsize;
    Elf64_Half    e_phentsize;
    Elf64_Half    e_phnum;
    Elf64_Half    e_shentsize;
    Elf64_Half    e_shnum;
    Elf64_Half    e_shstrndx;
};

struct Elf64_Phdr {
    Elf64_Word  p_type;
    Elf64_Word  p_flags;
    Elf64_Off   p_offset;
    Elf64_Addr  p_vaddr;
    Elf64_Addr  p_paddr;
    Elf64_Xword p_filesz;
    Elf64_Xword p_memsz;
    Elf64_Xword p_align;
};

struct Elf64_Dyn {
    Elf64_Sxword d_tag;
    union {
        Elf64_Xword d_val;
        Elf64_Addr  d_ptr;
    } d_un;
};

struct Elf64_Rela {
    Elf64_Addr   r_offset;
    Elf64_Xword  r_info;
    Elf64_Sxword r_addend;
};

struct Elf64_Sym {
    Elf64_Word    st_name;
    unsigned char st_info;
    unsigned char st_other;
    Elf64_Half    st_shndx;
    Elf64_Addr    st_value;
    Elf64_Xword   st_size;
};

static_assert(sizeof(Elf64_Ehdr) == 64);
static_assert(sizeof(Elf64_Phdr) == 56);
static_assert(sizeof(Elf64_Dyn) == 16);
static_assert(sizeof(Elf64_Rela) == 24);
static_assert(sizeof(Elf64_Sym) == 24);

#ifndef ElfW
#define ElfW(type) Elf64_##type
#endif

constexpr uint32_t PT_LOAD         = 1u;
constexpr uint32_t PT_DYNAMIC      = 2u;
constexpr uint32_t PT_GNU_EH_FRAME = 0x6474e550u;
constexpr uint32_t PT_GNU_RELRO    = 0x6474e552u;

constexpr uint32_t PF_X = 1u;
constexpr uint32_t PF_W = 2u;
constexpr uint32_t PF_R = 4u;

constexpr int64_t DT_NULL           = 0;
constexpr int64_t DT_PLTRELSZ       = 2;
constexpr int64_t DT_STRTAB         = 5;
constexpr int64_t DT_SYMTAB         = 6;
constexpr int64_t DT_RELA           = 7;
constexpr int64_t DT_RELASZ         = 8;
constexpr int64_t DT_RELAENT        = 9;
constexpr int64_t DT_STRSZ          = 10;
constexpr int64_t DT_SYMENT         = 11;
constexpr int64_t DT_JMPREL         = 23;
constexpr int64_t DT_RELRSZ         = 35;
constexpr int64_t DT_RELR           = 36;
constexpr int64_t DT_RELRENT        = 37;
constexpr int64_t DT_ANDROID_RELA   = 0x60000011;
constexpr int64_t DT_ANDROID_RELASZ = 0x60000012;

constexpr uint32_t R_AARCH64_ABS64     = 257u;
constexpr uint32_t R_AARCH64_GLOB_DAT  = 1025u;
constexpr uint32_t R_AARCH64_JUMP_SLOT = 1026u;
constexpr uint32_t R_AARCH64_RELATIVE  = 1027u;

constexpr uint16_t SHN_UNDEF     = 0u;
constexpr uint16_t SHN_ABS       = 0xfff1u;
constexpr uint8_t  STT_FUNC      = 2u;
constexpr uint8_t  STT_GNU_IFUNC = 10u;

#endif // BEDD_OFFLINE_ELF_LOADER

// -----------------------------------------------------------------------------
// Pure bit-level ARM64 instruction decoders (1-to-1 with verify_anchors_matrix)
// -----------------------------------------------------------------------------

constexpr uint32_t kInsnRet       = 0xD65F03C0u;
constexpr uint32_t kInsnFmovS8S0  = 0x1E204008u;

inline int64_t signExt(uint32_t val, int bits) noexcept {
    uint64_t const sign = 1ULL << (bits - 1);
    return static_cast<int64_t>((static_cast<uint64_t>(val) ^ sign) - sign);
}

struct BranchTarget {
    bool      isBl   = false; // false = B, true = BL
    uintptr_t target = 0;
};

std::optional<BranchTarget> decBBl(uint32_t w, uintptr_t pc) noexcept {
    uint32_t const op = w & 0xFC000000u;
    if (op == 0x14000000u || op == 0x94000000u) {
        int64_t const disp = signExt(w & 0x03FFFFFFu, 26) * 4;
        return BranchTarget{op == 0x94000000u, static_cast<uintptr_t>(static_cast<int64_t>(pc) + disp)};
    }
    return std::nullopt;
}

struct RegBranch {
    bool    isBlr = false; // false = BR, true = BLR
    uint8_t rn    = 0;
};

std::optional<RegBranch> decBrBlr(uint32_t w) noexcept {
    if ((w & 0xFFFFFC1Fu) == 0xD61F0000u) {
        return RegBranch{false, static_cast<uint8_t>((w >> 5) & 0x1Fu)};
    }
    if ((w & 0xFFFFFC1Fu) == 0xD63F0000u) {
        return RegBranch{true, static_cast<uint8_t>((w >> 5) & 0x1Fu)};
    }
    return std::nullopt;
}

struct MemOp {
    uint8_t rt  = 0;
    uint8_t rn  = 0;
    int32_t off = 0;
};

std::optional<MemOp> decLdrXUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xF9400000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 8u),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decStrXUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xF9000000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 8u),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decStrWUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xB9000000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 4u),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decLdrbUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0x39400000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>((w >> 10) & 0xFFFu),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decStrbUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0x39000000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>((w >> 10) & 0xFFFu),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decLdrSUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xBD400000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 4u),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decStrSUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xBD000000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 4u),
        };
    }
    return std::nullopt;
}

struct LdpSOp {
    uint8_t rt1 = 0;
    uint8_t rt2 = 0;
    uint8_t rn  = 0;
    int32_t off = 0;
};

std::optional<LdpSOp> decLdpS(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0x2D400000u) {
        return LdpSOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 10) & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 15) & 0x7Fu, 7) * 4),
        };
    }
    return std::nullopt;
}

struct RegPair {
    uint8_t dst = 0;
    uint8_t src = 0;
};

std::optional<RegPair> decMovXReg(uint32_t w) noexcept {
    if ((w & 0xFFE0FFE0u) == 0xAA0003E0u) {
        return RegPair{static_cast<uint8_t>(w & 0x1Fu), static_cast<uint8_t>((w >> 16) & 0x1Fu)};
    }
    return std::nullopt;
}

std::optional<std::pair<uint8_t, uint32_t>> decCmpWImm(uint32_t w) noexcept {
    if ((w & 0xFFC0001Fu) == 0x7100001Fu) {
        return std::make_pair(static_cast<uint8_t>((w >> 5) & 0x1Fu), (w >> 10) & 0xFFFu);
    }
    return std::nullopt;
}

std::optional<uint8_t> isFmovS1_0(uint32_t w) noexcept {
    if ((w & 0xFFFFFFE0u) == 0x1E2E1000u) {
        return static_cast<uint8_t>(w & 0x1Fu);
    }
    return std::nullopt;
}

inline bool isFcmpSZero(uint32_t w) noexcept {
    return (w & 0xFFFFFC0Fu) == 0x1E202008u;
}

inline bool isFdivS(uint32_t w) noexcept {
    return (w & 0xFFE0FC00u) == 0x1E201800u;
}

inline bool isFmulS(uint32_t w) noexcept {
    return (w & 0xFFE0FC00u) == 0x1E200800u;
}

std::optional<RegPair> isEorWImm1(uint32_t w) noexcept {
    if ((w & 0xFFFFFC00u) == 0x52000000u) {
        return RegPair{static_cast<uint8_t>(w & 0x1Fu), static_cast<uint8_t>((w >> 5) & 0x1Fu)};
    }
    return std::nullopt;
}

inline bool isMovW0_1(uint32_t w) noexcept {
    return w == 0x52800020u;
}

struct AdrpOp {
    uint8_t   rd   = 0;
    uintptr_t page = 0;
};

std::optional<AdrpOp> decAdrp(uint32_t w, uintptr_t pc) noexcept {
    if ((w & 0x9F000000u) == 0x90000000u) {
        uint8_t const  rd    = static_cast<uint8_t>(w & 0x1Fu);
        uint32_t const imm21 = (((w >> 5) & 0x7FFFFu) << 2) | ((w >> 29) & 3u);
        uintptr_t const page =
            static_cast<uintptr_t>(static_cast<int64_t>(pc & ~uintptr_t{0xFFFu}) + (signExt(imm21, 21) << 12));
        return AdrpOp{rd, page};
    }
    return std::nullopt;
}

struct AddImmOp {
    uint8_t  rd  = 0;
    uint8_t  rn  = 0;
    uint32_t imm = 0;
};

std::optional<AddImmOp> decAddXUimm(uint32_t w) noexcept {
    if ((w & 0xFF800000u) == 0x91000000u) {
        uint8_t const  rd    = static_cast<uint8_t>(w & 0x1Fu);
        uint8_t const  rn    = static_cast<uint8_t>((w >> 5) & 0x1Fu);
        uint32_t const imm12 = (w >> 10) & 0xFFFu;
        uint32_t const shift = ((w >> 22) & 1u) ? 12u : 0u;
        return AddImmOp{rd, rn, imm12 << shift};
    }
    return std::nullopt;
}

struct MovImmOp {
    uint8_t  rd    = 0;
    uint16_t imm16 = 0;
    uint8_t  hw    = 0;
};

std::optional<MovImmOp> decMovzW(uint32_t w) noexcept {
    if ((w & 0xFF800000u) == 0x52800000u) {
        return MovImmOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint16_t>((w >> 5) & 0xFFFFu),
            static_cast<uint8_t>((w >> 21) & 3u),
        };
    }
    return std::nullopt;
}

std::optional<MovImmOp> decMovkW(uint32_t w) noexcept {
    if ((w & 0xFF800000u) == 0x72800000u) {
        return MovImmOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint16_t>((w >> 5) & 0xFFFFu),
            static_cast<uint8_t>((w >> 21) & 3u),
        };
    }
    return std::nullopt;
}

std::optional<uint8_t> decMovWWzr(uint32_t w) noexcept {
    if ((w & 0xFFFFFFE0u) == 0x2A1F03E0u) {
        return static_cast<uint8_t>(w & 0x1Fu);
    }
    return std::nullopt;
}

std::optional<MemOp> decLdrWUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xB9400000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 4u),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decLdrhUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0x79400000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 2u),
        };
    }
    return std::nullopt;
}

struct PairMemOp {
    uint8_t rt1 = 0;
    uint8_t rt2 = 0;
    uint8_t rn  = 0;
    int32_t off = 0;
};

std::optional<PairMemOp> decLdpXUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xA9400000u) {
        return PairMemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 10) & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 15) & 0x7Fu, 7) * 8),
        };
    }
    return std::nullopt;
}

std::optional<PairMemOp> decLdpWUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0x29400000u) {
        return PairMemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 10) & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 15) & 0x7Fu, 7) * 4),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decLdrXPre(uint32_t w) noexcept {
    if ((w & 0xFFE00C00u) == 0xF8400C00u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 12) & 0x1FFu, 9)),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decLdurX(uint32_t w) noexcept {
    if ((w & 0xFFE00C00u) == 0xF8400000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 12) & 0x1FFu, 9)),
        };
    }
    return std::nullopt;
}

std::optional<PairMemOp> decStpS(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0x2D000000u) {
        return PairMemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 10) & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 15) & 0x7Fu, 7) * 4),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decLdrDUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xFD400000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 8u),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decStrDUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xFD000000u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(((w >> 10) & 0xFFFu) * 8u),
        };
    }
    return std::nullopt;
}

struct UbfxOp {
    uint8_t rd    = 0;
    uint8_t rn    = 0;
    uint8_t lsb   = 0;
    uint8_t width = 0;
};

std::optional<UbfxOp> decUbfxW(uint32_t w) noexcept {
    if ((w & 0xFF800000u) == 0x53000000u) {
        uint8_t const immr = static_cast<uint8_t>((w >> 16) & 0x3Fu);
        uint8_t const imms = static_cast<uint8_t>((w >> 10) & 0x3Fu);
        if (imms >= immr) {
            return UbfxOp{
                static_cast<uint8_t>(w & 0x1Fu),
                static_cast<uint8_t>((w >> 5) & 0x1Fu),
                immr,
                static_cast<uint8_t>(imms - immr + 1u),
            };
        }
    }
    return std::nullopt;
}

std::optional<RegPair> decFcvtzsWS(uint32_t w) noexcept {
    if ((w & 0xFFFFFC00u) == 0x1E380000u) {
        return RegPair{static_cast<uint8_t>(w & 0x1Fu), static_cast<uint8_t>((w >> 5) & 0x1Fu)};
    }
    return std::nullopt;
}

struct UmaddlOp {
    uint8_t rd = 0;
    uint8_t rn = 0;
    uint8_t rm = 0;
    uint8_t ra = 0;
};

std::optional<UmaddlOp> decUmaddl(uint32_t w) noexcept {
    if ((w & 0xFFE08000u) == 0x9BA00000u) {
        return UmaddlOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<uint8_t>((w >> 16) & 0x1Fu),
            static_cast<uint8_t>((w >> 10) & 0x1Fu),
        };
    }
    return std::nullopt;
}

struct TbzOp {
    bool    isTbnz = false;
    uint8_t rt     = 0;
    uint8_t bit    = 0;
};

std::optional<TbzOp> decTbzTbnz(uint32_t w) noexcept {
    if ((w & 0x7E000000u) == 0x36000000u) {
        bool const    isTbnz = ((w >> 24) & 1u) != 0;
        uint8_t const b5     = static_cast<uint8_t>((w >> 31) & 1u);
        uint8_t const b40    = static_cast<uint8_t>((w >> 19) & 0x1Fu);
        return TbzOp{isTbnz, static_cast<uint8_t>(w & 0x1Fu), static_cast<uint8_t>((b5 << 5) | b40)};
    }
    return std::nullopt;
}

std::optional<std::pair<uint8_t, uint8_t>> decBicsWzr(uint32_t w) noexcept {
    if ((w & 0xFFE0FC1Fu) == 0x6A20001Fu) {
        return std::make_pair(static_cast<uint8_t>((w >> 5) & 0x1Fu), static_cast<uint8_t>((w >> 16) & 0x1Fu));
    }
    return std::nullopt;
}

std::optional<AdrpOp> decAdr(uint32_t w, uintptr_t pc) noexcept {
    if ((w & 0x9F000000u) == 0x10000000u) {
        uint8_t const  rd    = static_cast<uint8_t>(w & 0x1Fu);
        uint32_t const imm21 = (((w >> 5) & 0x7FFFFu) << 2) | ((w >> 29) & 3u);
        uintptr_t const dst  = static_cast<uintptr_t>(static_cast<int64_t>(pc) + signExt(imm21, 21));
        return AdrpOp{rd, dst};
    }
    return std::nullopt;
}

std::optional<std::pair<uint8_t, uint32_t>> decCmpWUimm(uint32_t w) noexcept {
    if ((w & 0xFF80001Fu) == 0x7100001Fu) {
        uint8_t const  rn    = static_cast<uint8_t>((w >> 5) & 0x1Fu);
        uint32_t const imm12 = (w >> 10) & 0xFFFu;
        uint32_t const sh    = ((w >> 22) & 1u) ? 12u : 0u;
        return std::make_pair(rn, imm12 << sh);
    }
    return std::nullopt;
}

std::optional<RegPair> decMovWReg(uint32_t w) noexcept {
    if ((w & 0xFFE0FFE0u) == 0x2A0003E0u) {
        return RegPair{static_cast<uint8_t>(w & 0x1Fu), static_cast<uint8_t>((w >> 16) & 0x1Fu)};
    }
    return std::nullopt;
}

std::optional<MemOp> decLdrXPost(uint32_t w) noexcept {
    if ((w & 0xFFE00C00u) == 0xF8400400u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 12) & 0x1FFu, 9)),
        };
    }
    return std::nullopt;
}

std::optional<std::pair<uint8_t, int32_t>> decCbzX(uint32_t w) noexcept {
    if ((w & 0xFF000000u) == 0xB4000000u) {
        return std::make_pair(
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 5) & 0x7FFFFu, 19) * 4)
        );
    }
    return std::nullopt;
}

std::optional<std::pair<uint8_t, int32_t>> decCbzW(uint32_t w) noexcept {
    if ((w & 0xFF000000u) == 0x34000000u) {
        return std::make_pair(
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 5) & 0x7FFFFu, 19) * 4)
        );
    }
    return std::nullopt;
}

std::optional<PairMemOp> decStpXUimm(uint32_t w) noexcept {
    if ((w & 0xFFC00000u) == 0xA9000000u) {
        return PairMemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 10) & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 15) & 0x7Fu, 7) * 8),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decStrQPre(uint32_t w) noexcept {
    if ((w & 0xFFE00C00u) == 0x3C800C00u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 12) & 0x1FFu, 9)),
        };
    }
    return std::nullopt;
}

std::optional<MemOp> decStrXPre(uint32_t w) noexcept {
    if ((w & 0xFFE00C00u) == 0xF8000C00u) {
        return MemOp{
            static_cast<uint8_t>(w & 0x1Fu),
            static_cast<uint8_t>((w >> 5) & 0x1Fu),
            static_cast<int32_t>(signExt((w >> 12) & 0x1FFu, 9)),
        };
    }
    return std::nullopt;
}

// -----------------------------------------------------------------------------
// Runtime Memory Image View of libminecraftpe.so (via dl_iterate_phdr)
// -----------------------------------------------------------------------------

struct AddrRange {
    uintptr_t start = 0;
    uintptr_t end   = 0;
};

struct VtableCandidate {
    uintptr_t              zts      = 0;
    uintptr_t              zti      = 0;
    int64_t                offToTop = 0;
    uintptr_t              vtable   = 0;
    std::vector<uintptr_t> slots;
};

struct RuntimeImage {
    bool                   found    = false;
    std::string            path;
    uintptr_t              loadBias = 0;
    std::vector<AddrRange> roRanges;    // readable rodata regions (excluding .dynstr)
    AddrRange              rxMain{};    // primary R-X PT_LOAD containing .text (+ .plt)
    AddrRange              textRange{}; // refined .text bounds
    AddrRange              relroRange{};
    std::vector<AddrRange> rwRanges; // R/W PT_LOAD segments (for relocated .got reads)
    AddrRange              ehHdrRange{};
    AddrRange              dynstrRange{};
    uintptr_t              dynsymAddr = 0;
    AddrRange              jmprelRange{};
    std::vector<AddrRange> allExecRanges; // all loaded libraries' PF_X segments (for __cxa_pure_virtual etc.)
    uintptr_t              cxaPureVirtual    = 0;
    uintptr_t              cxaDeletedVirtual = 0;

    std::vector<uintptr_t>                      ehStarts;
    std::vector<std::pair<uintptr_t, uint32_t>> relroSorted; // (ptrValue, qwordIndex)

    [[nodiscard]] bool isText(uintptr_t va) const noexcept {
        return va >= textRange.start && va < textRange.end && (va & 3u) == 0u;
    }

    [[nodiscard]] bool isRodata(uintptr_t va) const noexcept {
        for (auto const& r : roRanges) {
            if (va >= r.start && va < r.end) return true;
        }
        return false;
    }

    [[nodiscard]] bool isInAllExec(uintptr_t va) const noexcept {
        auto it = std::upper_bound(
            allExecRanges.begin(),
            allExecRanges.end(),
            va,
            [](uintptr_t addr, AddrRange const& r) { return addr < r.start; }
        );
        if (it != allExecRanges.begin()) {
            --it;
            if (va >= it->start && va < it->end) return true;
        }
        return false;
    }

    [[nodiscard]] bool isCodeOrExt(uintptr_t va) const noexcept {
        if (va == 0 || (va & 3u) != 0u) return false;
        if (va >= rxMain.start && va < rxMain.end) return true;
        if (va == cxaPureVirtual || va == cxaDeletedVirtual) return true;
        return isInAllExec(va);
    }

    [[nodiscard]] bool isPureVirtual(uintptr_t va) const noexcept {
        if (va == 0 || (va & 3u) != 0u) return false;
        if ((cxaPureVirtual != 0 && va == cxaPureVirtual) || (cxaDeletedVirtual != 0 && va == cxaDeletedVirtual)) {
            return true;
        }
#ifndef BEDD_OFFLINE_ELF_LOADER
        if (!(va >= rxMain.start && va < rxMain.end) && isInAllExec(va)) {
            Dl_info dli{};
            if (::dladdr(reinterpret_cast<void const*>(va), &dli) != 0 && dli.dli_sname != nullptr) {
                std::string_view const nm(dli.dli_sname);
                if (nm.find("pure_virtual") != std::string_view::npos
                    || nm.find("deleted_virtual") != std::string_view::npos) {
                    return true;
                }
            }
        }
#endif
        return false;
    }

    // Strict Itanium vtable slot filter: accepts .text/.plt inside libminecraftpe.so
    // or __cxa_pure_virtual/__cxa_deleted_virtual, rejecting adjacent RTTI typeinfo vptrs & rodata.
    [[nodiscard]] bool isVtableSlotStrict(uintptr_t va) const noexcept {
        if (va == 0 || (va & 3u) != 0u) return false;
        if (isText(va)) return true;
        return isPureVirtual(va);
    }

    [[nodiscard]] std::optional<uint32_t> readRodataUInt(uintptr_t va, size_t nBytes) const noexcept {
        if (nBytes != 1u && nBytes != 2u && nBytes != 4u) return std::nullopt;
        for (auto const& r : roRanges) {
            if (va >= r.start && va + nBytes <= r.end) {
                uint32_t val = 0;
                std::memcpy(&val, reinterpret_cast<void const*>(va), nBytes);
                return val;
            }
        }
        return std::nullopt;
    }

    [[nodiscard]] uint64_t readRelroU64(uintptr_t va) const noexcept {
        uint64_t val = 0;
        std::memcpy(&val, reinterpret_cast<void const*>(va), sizeof(val));
        return val;
    }

    [[nodiscard]] int64_t readRelroI64(uintptr_t va) const noexcept {
        int64_t val = 0;
        std::memcpy(&val, reinterpret_cast<void const*>(va), sizeof(val));
        return val;
    }

    [[nodiscard]] std::pair<uintptr_t, uintptr_t> funcBounds(uintptr_t pc) const noexcept {
        if (ehStarts.empty()) {
            return {pc, pc + 0x400u};
        }
        auto it = std::upper_bound(ehStarts.begin(), ehStarts.end(), pc);
        if (it == ehStarts.begin()) {
            return {pc, pc + 0x400u};
        }
        uintptr_t const start = *std::prev(it);
        uintptr_t       end   = (it != ehStarts.end()) ? *it : (start + 0x1000u);
        if (end > textRange.end) end = textRange.end;
        if (end <= start) end = std::min(start + 0x400u, textRange.end);
        if (end - start > 0x20000u) end = start + 0x20000u;
        return {start, end};
    }

    [[nodiscard]] std::pair<uint32_t const*, size_t> getInsns(uintptr_t startVa, size_t maxCount) const noexcept {
        if (!isText(startVa)) return {nullptr, 0};
        size_t const avail = static_cast<size_t>((textRange.end - startVa) / 4u);
        size_t const cnt   = std::min(maxCount, avail);
        return {reinterpret_cast<uint32_t const*>(startVa), cnt};
    }

    [[nodiscard]] std::tuple<size_t, uint32_t const*, size_t>
    getFuncInsns(uintptr_t fnVa, size_t maxInsns = 2048) const noexcept {
        auto const [st, en] = funcBounds(fnVa);
        if (fnVa < textRange.start || fnVa >= textRange.end || en <= fnVa) {
            return {0, nullptr, 0};
        }
        size_t const cnt = std::min(maxInsns, std::max<size_t>(1u, static_cast<size_t>((en - fnVa) / 4u)));
        auto const [ptr, actual] = getInsns(fnVa, cnt);
        return {static_cast<size_t>(en - st), ptr, actual};
    }

    [[nodiscard]] std::vector<uintptr_t> findRelroRefs(uintptr_t targetVa) const {
        std::vector<uintptr_t> refs;
        auto const             lo = std::lower_bound(
            relroSorted.begin(),
            relroSorted.end(),
            targetVa,
            [](auto const& entry, uintptr_t val) { return entry.first < val; }
        );
        for (auto it = lo; it != relroSorted.end() && it->first == targetVa; ++it) {
            refs.push_back(relroRange.start + static_cast<uintptr_t>(it->second) * 8u);
        }
        std::sort(refs.begin(), refs.end());
        return refs;
    }

    [[nodiscard]] std::vector<uintptr_t> findRodataCstrExact(std::string_view s) const {
        std::vector<uintptr_t> res;
        if (s.empty()) return res;
        for (auto const& r : roRanges) {
            auto const*  base = reinterpret_cast<uint8_t const*>(r.start);
            size_t const len  = static_cast<size_t>(r.end - r.start);
            if (len < s.size() + 1u) continue;

            // Handle string at offset 0 of region
            if (std::memcmp(base, s.data(), s.size()) == 0 && base[s.size()] == 0) {
                res.push_back(r.start);
            }

            size_t pos = 0;
            while (pos + s.size() + 2u <= len) {
                void const* hit = std::memchr(base + pos, static_cast<unsigned char>(s[0]), len - pos - s.size());
                if (!hit) break;
                size_t const idx = static_cast<size_t>(static_cast<uint8_t const*>(hit) - base);
                if (idx > 0 && base[idx - 1] == 0 && base[idx + s.size()] == 0
                    && std::memcmp(base + idx, s.data(), s.size()) == 0) {
                    res.push_back(r.start + idx);
                }
                pos = idx + 1u;
            }
        }
        return res;
    }

    // Tail-merged safe exact C-string search (does NOT require leading NUL).
    [[nodiscard]] std::vector<uintptr_t> findRodataCstrTail(std::string_view s) const {
        std::vector<uintptr_t> res;
        if (s.empty()) return res;
        for (auto const& r : roRanges) {
            auto const*  base = reinterpret_cast<uint8_t const*>(r.start);
            size_t const len  = static_cast<size_t>(r.end - r.start);
            if (len < s.size() + 1u) continue;

            size_t pos = 0;
            while (pos + s.size() + 1u <= len) {
                void const* hit = std::memchr(base + pos, static_cast<unsigned char>(s[0]), len - pos - s.size());
                if (!hit) break;
                size_t const idx = static_cast<size_t>(static_cast<uint8_t const*>(hit) - base);
                if (base[idx + s.size()] == 0 && std::memcmp(base + idx, s.data(), s.size()) == 0) {
                    res.push_back(r.start + idx);
                }
                pos = idx + 1u;
            }
        }
        return res;
    }

    [[nodiscard]] std::optional<std::string> readRodataCstr(uintptr_t va, size_t maxLen = 96) const {
        for (auto const& r : roRanges) {
            if (va >= r.start && va < r.end) {
                auto const*  p     = reinterpret_cast<char const*>(va);
                size_t const avail = std::min<size_t>(maxLen, static_cast<size_t>(r.end - va));
                size_t       n     = 0;
                while (n < avail && p[n] != '\0') ++n;
                return std::string(p, n);
            }
        }
        return std::nullopt;
    }

    [[nodiscard]] uint64_t readGotU64(uintptr_t va) const noexcept {
        if ((va & 7u) != 0u) return 0;
        if (relroRange.start != 0 && va >= relroRange.start && va + 8u <= relroRange.end) {
            return readRelroU64(va);
        }
        for (auto const& r : rwRanges) {
            if (va >= r.start && va + 8u <= r.end) {
                uint64_t val = 0;
                std::memcpy(&val, reinterpret_cast<void const*>(va), sizeof(val));
                return val;
            }
        }
        return 0;
    }

    [[nodiscard]] std::vector<int32_t> extractBlrVoffs(uintptr_t fnVa, size_t maxInsns = 64) const {
        std::vector<int32_t> voffs;
        auto const [sz, insns, cnt] = getFuncInsns(fnVa, maxInsns);
        (void)sz;
        if (!insns || cnt == 0) return voffs;
        for (size_t k = 1u; k < cnt; ++k) {
            auto const br = decBrBlr(insns[k]);
            if (!br || !br->isBlr) continue;
            size_t const jMin = (k > 5u) ? (k - 5u) : 0u;
            for (size_t j = k; j-- > jMin;) {
                if (auto const dl = decLdrXUimm(insns[j]); dl && dl->rt == br->rn) {
                    if (dl->off > 0 && (dl->off % 8) == 0) {
                        voffs.push_back(dl->off);
                    }
                    break;
                }
            }
        }
        return voffs;
    }

    struct AdrpAddHit {
        uintptr_t pc = 0;
        uint8_t   rd = 0;
        uintptr_t va = 0;
    };

    [[nodiscard]] std::vector<AdrpAddHit> findAdrpAddTargetsInFunc(uintptr_t fnVa, size_t maxInsns = 2000) const {
        std::vector<AdrpAddHit> out;
        auto const [sz, insns, cnt] = getFuncInsns(fnVa, maxInsns);
        (void)sz;
        if (!insns || cnt == 0) return out;
        std::array<bool, 32>      hasPage{};
        std::array<uintptr_t, 32> pages{};
        for (size_t i = 0; i < cnt; ++i) {
            uint32_t const  w  = insns[i];
            uintptr_t const pc = fnVa + i * 4u;
            if (auto const ap = decAdrp(w, pc)) {
                hasPage[ap->rd] = true;
                pages[ap->rd]   = ap->page;
                continue;
            }
            if (auto const ad = decAddXUimm(w)) {
                if (hasPage[ad->rn]) {
                    uintptr_t const va = pages[ad->rn] + ad->imm;
                    out.push_back(AdrpAddHit{pc, ad->rd, va});
                    if (ad->rd != ad->rn) hasPage[ad->rd] = false;
                    continue;
                }
            }
            if (auto const dl = decLdrXUimm(w)) {
                hasPage[dl->rt] = false;
            }
        }
        return out;
    }

    // Single-pass zero-allocation batch BL caller scanner across .text
    [[nodiscard]] std::unordered_map<uintptr_t, std::vector<uintptr_t>>
    findBlCallersBatch(std::vector<uintptr_t> const& targetVas) const {
        std::unordered_map<uintptr_t, std::vector<uintptr_t>> results;
        if (targetVas.empty() || textRange.start >= textRange.end) return results;

        uint64_t bloom = 0;
        for (uintptr_t va : targetVas) {
            if (!isText(va)) continue;
            results.try_emplace(va);
            uint64_t const h = (static_cast<uint64_t>(va >> 2) * 0x9E3779B97F4A7C15ULL) >> 58;
            bloom |= (1ULL << h);
        }
        if (results.empty()) return results;

        auto const*  insns = reinterpret_cast<uint32_t const*>(textRange.start);
        size_t const n     = static_cast<size_t>((textRange.end - textRange.start) / 4u);
        for (size_t i = 0; i < n; ++i) {
            uint32_t const w = insns[i];
            if ((w & 0xFC000000u) != 0x94000000u) continue; // BL
            int64_t const   imm26 = signExt(w & 0x03FFFFFFu, 26);
            uintptr_t const pc    = textRange.start + i * 4u;
            uintptr_t const dest  = static_cast<uintptr_t>(static_cast<int64_t>(pc) + (imm26 << 2));
            uint64_t const  h     = (static_cast<uint64_t>(dest >> 2) * 0x9E3779B97F4A7C15ULL) >> 58;
            if ((bloom & (1ULL << h)) == 0) continue;
            auto it = results.find(dest);
            if (it != results.end()) {
                it->second.push_back(pc);
            }
        }
        return results;
    }

    // Single-pass zero-allocation batch B (tail-branch) caller scanner across .text
    [[nodiscard]] std::unordered_map<uintptr_t, std::vector<uintptr_t>>
    findBCallersBatch(std::vector<uintptr_t> const& targetVas) const {
        std::unordered_map<uintptr_t, std::vector<uintptr_t>> results;
        if (targetVas.empty() || textRange.start >= textRange.end) return results;

        uint64_t bloom = 0;
        for (uintptr_t va : targetVas) {
            if (!isText(va)) continue;
            results.try_emplace(va);
            uint64_t const h = (static_cast<uint64_t>(va >> 2) * 0x9E3779B97F4A7C15ULL) >> 58;
            bloom |= (1ULL << h);
        }
        if (results.empty()) return results;

        auto const*  insns = reinterpret_cast<uint32_t const*>(textRange.start);
        size_t const n     = static_cast<size_t>((textRange.end - textRange.start) / 4u);
        for (size_t i = 0; i < n; ++i) {
            uint32_t const w = insns[i];
            if ((w & 0xFC000000u) != 0x14000000u) continue; // B
            int64_t const   imm26 = signExt(w & 0x03FFFFFFu, 26);
            uintptr_t const pc    = textRange.start + i * 4u;
            uintptr_t const dest  = static_cast<uintptr_t>(static_cast<int64_t>(pc) + (imm26 << 2));
            uint64_t const  h     = (static_cast<uint64_t>(dest >> 2) * 0x9E3779B97F4A7C15ULL) >> 58;
            if ((bloom & (1ULL << h)) == 0) continue;
            auto it = results.find(dest);
            if (it != results.end()) {
                it->second.push_back(pc);
            }
        }
        return results;
    }

    [[nodiscard]] std::vector<std::pair<uintptr_t, std::string>> findRodataCstrSubstr(std::string_view sub) const {
        std::vector<std::pair<uintptr_t, std::string>> res;
        if (sub.empty()) return res;
        std::set<uintptr_t> seen;

        for (auto const& r : roRanges) {
            auto const*  base = reinterpret_cast<uint8_t const*>(r.start);
            size_t const len  = static_cast<size_t>(r.end - r.start);
            if (len < sub.size()) continue;

            size_t pos = 0;
            while (pos + sub.size() <= len) {
                void const* hit = std::memchr(base + pos, static_cast<unsigned char>(sub[0]), len - pos - sub.size() + 1u);
                if (!hit) break;
                size_t const idx = static_cast<size_t>(static_cast<uint8_t const*>(hit) - base);
                if (std::memcmp(base + idx, sub.data(), sub.size()) == 0) {
                    size_t st = idx;
                    while (st > 0 && base[st - 1] != 0) {
                        --st;
                    }
                    uintptr_t const va = r.start + st;
                    if (seen.insert(va).second) {
                        size_t en = idx + sub.size();
                        while (en < len && base[en] != 0 && (en - st) < 512u) {
                            ++en;
                        }
                        if (en < len && base[en] == 0) {
                            res.emplace_back(va, std::string(reinterpret_cast<char const*>(base + st), en - st));
                        }
                    }
                    pos = idx + sub.size();
                } else {
                    pos = idx + 1u;
                }
            }
        }
        return res;
    }

    [[nodiscard]] std::vector<VtableCandidate> resolvePrimaryVtable(std::string_view ztsName) const {
        std::vector<VtableCandidate> result;
        auto const                   ztsHits = findRodataCstrTail(ztsName);

        std::vector<std::pair<uintptr_t, uintptr_t>> ztiCands;
        for (uintptr_t ztsVa : ztsHits) {
            for (uintptr_t ref : findRelroRefs(ztsVa)) {
                if (ref < relroRange.start + 8u) continue;
                uintptr_t const ztiVa = ref - 8u;
                uint64_t const  vptr  = readRelroU64(ztiVa);
                if (vptr != 0 && !isText(static_cast<uintptr_t>(vptr)) && !isRodata(static_cast<uintptr_t>(vptr))) {
                    ztiCands.emplace_back(ztsVa, ztiVa);
                }
            }
        }

        for (auto const& [ztsVa, ztiVa] : ztiCands) {
            for (uintptr_t ref : findRelroRefs(ztiVa)) {
                if (ref < relroRange.start + 8u || ref + 16u > relroRange.end) continue;
                int64_t const   offToTop = readRelroI64(ref - 8u);
                uintptr_t const firstFn  = static_cast<uintptr_t>(readRelroU64(ref + 8u));
                if (offToTop == 0 && isCodeOrExt(firstFn)) {
                    VtableCandidate cand;
                    cand.zts    = ztsVa;
                    cand.zti    = ztiVa;
                    cand.vtable = ref + 8u;
                    uintptr_t cur = ref + 8u;
                    while (cur + 8u <= relroRange.end && cand.slots.size() < 2048u) {
                        uintptr_t const fn = static_cast<uintptr_t>(readRelroU64(cur));
                        if (!isCodeOrExt(fn)) break;
                        cand.slots.push_back(fn);
                        cur += 8u;
                    }
                    result.push_back(std::move(cand));
                }
            }
        }
        return result;
    }

    // Strict Itanium sub-vtable resolver (primary off_to_top==0 and secondary off_to_top<0).
    // Uses isVtableSlotStrict() to stop before adjacent RTTI typeinfo vptrs / rodata.
    [[nodiscard]] std::vector<VtableCandidate> resolveSubVtablesStrict(std::string_view ztsName) const {
        std::vector<VtableCandidate> result;
        std::set<uintptr_t>          seenVt;
        auto const                   ztsHits = findRodataCstrTail(ztsName);

        for (uintptr_t ztsVa : ztsHits) {
            for (uintptr_t ref : findRelroRefs(ztsVa)) {
                if (ref < relroRange.start + 8u) continue;
                uintptr_t const ztiVa = ref - 8u;
                uint64_t const  vptr  = readRelroU64(ztiVa);
                if (vptr == 0 || isText(static_cast<uintptr_t>(vptr)) || isRodata(static_cast<uintptr_t>(vptr))) {
                    continue;
                }
                for (uintptr_t r2 : findRelroRefs(ztiVa)) {
                    if (r2 < relroRange.start + 8u || r2 + 16u > relroRange.end) continue;
                    int64_t const   offToTop = readRelroI64(r2 - 8u);
                    uintptr_t const firstFn  = static_cast<uintptr_t>(readRelroU64(r2 + 8u));
                    if (offToTop <= 0 && isVtableSlotStrict(firstFn)) {
                        uintptr_t const vtVa = r2 + 8u;
                        if (!seenVt.insert(vtVa).second) continue;
                        VtableCandidate cand;
                        cand.zts      = ztsVa;
                        cand.zti      = ztiVa;
                        cand.offToTop = offToTop;
                        cand.vtable   = vtVa;
                        uintptr_t cur = vtVa;
                        while (cur + 8u <= relroRange.end && cand.slots.size() < 2048u) {
                            uintptr_t const fn = static_cast<uintptr_t>(readRelroU64(cur));
                            if (!isVtableSlotStrict(fn)) break;
                            cand.slots.push_back(fn);
                            cur += 8u;
                        }
                        result.push_back(std::move(cand));
                    }
                }
            }
        }
        std::sort(result.begin(), result.end(), [](VtableCandidate const& a, VtableCandidate const& b) {
            if (a.offToTop != b.offToTop) return a.offToTop > b.offToTop; // 0 first, then -0x8, -0x20, ...
            return a.vtable < b.vtable;
        });
        return result;
    }

    // Resolve an ARM64 .plt stub VA -> external dynamic symbol name at runtime.
    [[nodiscard]] std::string resolvePltSymbolName(uintptr_t pltVa) const {
        if (pltVa < rxMain.start || pltVa + 12u > rxMain.end || (pltVa & 3u) != 0u) return {};
        auto const*  insns = reinterpret_cast<uint32_t const*>(pltVa);
        size_t const maxN  = std::min<size_t>(4u, static_cast<size_t>((rxMain.end - pltVa) / 4u));
        uintptr_t    gotVa = 0;
        for (size_t i = 0; i + 1u < maxN; ++i) {
            auto const ap = decAdrp(insns[i], pltVa + i * 4u);
            auto const dl = decLdrXUimm(insns[i + 1u]);
            if (ap && dl && ap->rd == dl->rn) {
                gotVa = ap->page + static_cast<uintptr_t>(dl->off);
                break;
            }
        }
        if (gotVa == 0) return {};

#ifndef BEDD_OFFLINE_ELF_LOADER
        // Fast path: eager RELRO/BIND_NOW GOT entry resolved to target shared library symbol.
        uintptr_t const resolved = static_cast<uintptr_t>(readGotU64(gotVa));
        if (resolved != 0 && !(resolved >= rxMain.start && resolved < rxMain.end)) {
            Dl_info dli{};
            if (::dladdr(reinterpret_cast<void const*>(resolved), &dli) != 0 && dli.dli_sname != nullptr) {
                return std::string(dli.dli_sname);
            }
        }
#endif

        // Fallback: inspect DT_JMPREL + DT_SYMTAB + DT_STRTAB directly.
        if (jmprelRange.start != 0 && jmprelRange.end > jmprelRange.start && dynsymAddr != 0
            && dynstrRange.start != 0 && dynstrRange.end > dynstrRange.start) {
            size_t const nRel = static_cast<size_t>((jmprelRange.end - jmprelRange.start) / sizeof(ElfW(Rela)));
            auto const*  rels = reinterpret_cast<ElfW(Rela) const*>(jmprelRange.start);
            auto const*  syms = reinterpret_cast<ElfW(Sym) const*>(dynsymAddr);
            for (size_t i = 0; i < nRel; ++i) {
                uint64_t const rType = static_cast<uint64_t>(rels[i].r_info) & 0xFFFFFFFFULL;
                if (rType != 1026ULL) continue; // R_AARCH64_JUMP_SLOT
                uintptr_t const rVa = loadBias + static_cast<uintptr_t>(rels[i].r_offset);
                if (rVa == gotVa || static_cast<uintptr_t>(rels[i].r_offset) == gotVa) {
                    size_t const   symIdx = static_cast<size_t>(static_cast<uint64_t>(rels[i].r_info) >> 32);
                    uint32_t const stName = syms[symIdx].st_name;
                    if (dynstrRange.start + stName < dynstrRange.end) {
                        auto const*  p     = reinterpret_cast<char const*>(dynstrRange.start + stName);
                        size_t const avail = static_cast<size_t>(dynstrRange.end - (dynstrRange.start + stName));
                        size_t       len   = 0;
                        while (len < avail && len < 256u && p[len] != '\0') ++len;
                        return std::string(p, len);
                    }
                    break;
                }
            }
        }
        return {};
    }

    // Single-pass zero-allocation batch ADRP+ADD xref scanner across .text
    [[nodiscard]] std::unordered_map<uintptr_t, std::vector<uintptr_t>>
    findAdrpAddXrefsBatch(std::vector<uintptr_t> const& targetVas, size_t window = 8) const {
        std::unordered_map<uintptr_t, std::vector<uintptr_t>> results;
        if (targetVas.empty() || textRange.start >= textRange.end) return results;

        // Build compact page -> [(pageOff, fullVa)] lookup table + fast 64-bit bloom filter on page>>12
        std::unordered_map<uintptr_t, std::vector<std::pair<uint32_t, uintptr_t>>> byPage;
        uint64_t                                                                    pageBloom = 0;
        for (uintptr_t va : targetVas) {
            results.try_emplace(va);
            uintptr_t const page = va & ~uintptr_t{0xFFFu};
            uint32_t const  off  = static_cast<uint32_t>(va & 0xFFFu);
            auto&           vec  = byPage[page];
            bool            dup  = false;
            for (auto const& p : vec) {
                if (p.second == va) {
                    dup = true;
                    break;
                }
            }
            if (!dup) {
                vec.emplace_back(off, va);
            }
            uint64_t const h = (static_cast<uint64_t>(page >> 12) * 0x9E3779B97F4A7C15ULL) >> 58;
            pageBloom |= (1ULL << h);
        }

        auto const*  insns = reinterpret_cast<uint32_t const*>(textRange.start);
        size_t const n     = static_cast<size_t>((textRange.end - textRange.start) / 4u);

        for (size_t i = 0; i < n; ++i) {
            uint32_t const w = insns[i];
            if ((w & 0x9F000000u) != 0x90000000u) continue; // ADRP

            uint32_t const  immlo = (w >> 29) & 0x3u;
            uint32_t const  immhi = (w >> 5) & 0x7FFFFu;
            int64_t const   imm21 = signExt((immhi << 2) | immlo, 21);
            uintptr_t const pc    = textRange.start + i * 4u;
            uintptr_t const page =
                static_cast<uintptr_t>(static_cast<int64_t>(pc & ~uintptr_t{0xFFFu}) + (imm21 * 4096LL));

            uint64_t const h = (static_cast<uint64_t>(page >> 12) * 0x9E3779B97F4A7C15ULL) >> 58;
            if ((pageBloom & (1ULL << h)) == 0) continue;

            auto it = byPage.find(page);
            if (it == byPage.end()) continue;

            uint8_t const rd  = static_cast<uint8_t>(w & 0x1Fu);
            size_t const  end = std::min(i + 1u + window, n);
            for (size_t j = i + 1u; j < end; ++j) {
                uint32_t const w2 = insns[j];
                // ADD Xd, Xn, #imm12 (sh=0)
                if ((w2 & 0xFFC00000u) == 0x91000000u && ((w2 >> 5) & 0x1Fu) == rd) {
                    uint32_t const imm12 = (w2 >> 10) & 0xFFFu;
                    for (auto const& [wantOff, fullVa] : it->second) {
                        if (wantOff == imm12) {
                            results[fullVa].push_back(pc);
                            break;
                        }
                    }
                    break;
                }
                if ((w2 & 0x9F000000u) == 0x90000000u && (w2 & 0x1Fu) == rd) {
                    break;
                }
            }
        }

        for (auto& [va, pcs] : results) {
            std::sort(pcs.begin(), pcs.end());
        }
        return results;
    }

    void parseEhFrameHdr() {
        if (ehHdrRange.start == 0 || ehHdrRange.end <= ehHdrRange.start + 12u) return;
        auto const*  hdr  = reinterpret_cast<uint8_t const*>(ehHdrRange.start);
        size_t const size = static_cast<size_t>(ehHdrRange.end - ehHdrRange.start);
        uint8_t const ver       = hdr[0];
        uint8_t const ptrEnc    = hdr[1];
        uint8_t const fdeCntEnc = hdr[2];
        uint8_t const tblEnc    = hdr[3];
        if (ver != 1 || fdeCntEnc != 0x03u || tblEnc != 0x3Bu) return;

        size_t fdeCntOff = 4u;
        if (ptrEnc == 0xFFu) {
            fdeCntOff = 4u;
        } else if ((ptrEnc & 0x0Fu) == 0x03u || (ptrEnc & 0x0Fu) == 0x0Bu) {
            fdeCntOff = 8u;
        } else if ((ptrEnc & 0x0Fu) == 0x04u || (ptrEnc & 0x0Fu) == 0x0Cu) {
            fdeCntOff = 12u;
        } else {
            return;
        }
        if (fdeCntOff + 4u > size) return;

        uint32_t fdeCount = 0;
        std::memcpy(&fdeCount, hdr + fdeCntOff, sizeof(fdeCount));
        size_t const tableOff = fdeCntOff + 4u;
        if (fdeCount == 0 || tableOff + static_cast<size_t>(fdeCount) * 8u > size) return;

        ehStarts.reserve(fdeCount);
        auto const* pairs = reinterpret_cast<int32_t const*>(hdr + tableOff);
        for (uint32_t i = 0; i < fdeCount; ++i) {
            int64_t const rel = static_cast<int64_t>(pairs[static_cast<size_t>(i) * 2u]);
            ehStarts.push_back(static_cast<uintptr_t>(static_cast<int64_t>(ehHdrRange.start) + rel));
        }
        if (!std::is_sorted(ehStarts.begin(), ehStarts.end())) {
            std::sort(ehStarts.begin(), ehStarts.end());
        }
    }

    void buildRelroIndex() {
        if (relroRange.start == 0 || relroRange.end <= relroRange.start + 8u) return;
        size_t const count = static_cast<size_t>((relroRange.end - relroRange.start) / 8u);
        relroSorted.reserve(count / 2u);
        auto const* qwords = reinterpret_cast<uint64_t const*>(relroRange.start);
        for (size_t i = 0; i < count; ++i) {
            uint64_t const v = qwords[i];
            if (v >= 0x10000ULL) {
                relroSorted.emplace_back(static_cast<uintptr_t>(v), static_cast<uint32_t>(i));
            }
        }
        std::sort(
            relroSorted.begin(),
            relroSorted.end(),
            [](auto const& a, auto const& b) { return a.first < b.first; }
        );
    }
};

#ifndef BEDD_OFFLINE_ELF_LOADER
std::string_view baseName(std::string_view path) noexcept {
    size_t const slash = path.find_last_of('/');
    return (slash == std::string_view::npos) ? path : path.substr(slash + 1u);
}
#endif

void addRangeExcluding(std::vector<AddrRange>& dst, uintptr_t start, uintptr_t end, AddrRange excl) {
    if (start >= end) return;
    if (excl.start >= excl.end || excl.end <= start || excl.start >= end) {
        dst.push_back({start, end});
        return;
    }
    if (start < excl.start) dst.push_back({start, excl.start});
    if (excl.end < end) dst.push_back({excl.end, end});
}

#ifndef BEDD_OFFLINE_ELF_LOADER
int phdrCallback(struct dl_phdr_info* info, size_t /*size*/, void* data) {
    auto* img = static_cast<RuntimeImage*>(data);
    if (!info) return 0;

    uintptr_t const bias = static_cast<uintptr_t>(info->dlpi_addr);

    // Record all executable PT_LOAD segments from all libraries (for isCodeOrExt)
    for (ElfW(Half) i = 0; i < info->dlpi_phnum; ++i) {
        auto const& ph = info->dlpi_phdr[i];
        if (ph.p_type == PT_LOAD && (ph.p_flags & PF_X) != 0 && ph.p_memsz > 0) {
            uintptr_t const st = bias + static_cast<uintptr_t>(ph.p_vaddr);
            uintptr_t const en = st + static_cast<uintptr_t>(ph.p_memsz);
            img->allExecRanges.push_back({st, en});
        }
    }

    if (!info->dlpi_name || info->dlpi_name[0] == '\0' || img->found) {
        return 0;
    }

    if (baseName(info->dlpi_name) != "libminecraftpe.so") {
        return 0;
    }

    img->found    = true;
    img->path     = info->dlpi_name;
    img->loadBias = bias;

    std::vector<AddrRange> rOnlyLoads;
    std::vector<AddrRange> rxLoads;
    std::vector<AddrRange> rwLoads;
    uintptr_t              dynAddr = 0;
    size_t                 dynSize = 0;

    for (ElfW(Half) i = 0; i < info->dlpi_phnum; ++i) {
        auto const& ph = info->dlpi_phdr[i];
        uintptr_t const st = bias + static_cast<uintptr_t>(ph.p_vaddr);
        uintptr_t const en = st + static_cast<uintptr_t>(ph.p_memsz);
        if (ph.p_type == PT_LOAD && ph.p_memsz > 0) {
            bool const r = (ph.p_flags & PF_R) != 0;
            bool const w = (ph.p_flags & PF_W) != 0;
            bool const x = (ph.p_flags & PF_X) != 0;
            if (r && x && !w) {
                rxLoads.push_back({st, en});
            } else if (r && !w && !x) {
                rOnlyLoads.push_back({st, en});
            } else if (r && w) {
                rwLoads.push_back({st, en});
            }
        } else if (ph.p_type == PT_GNU_EH_FRAME && ph.p_memsz > 0) {
            img->ehHdrRange = {st, en};
        } else if (ph.p_type == PT_GNU_RELRO && ph.p_memsz > 0) {
            img->relroRange = {st, en};
        } else if (ph.p_type == PT_DYNAMIC && ph.p_memsz > 0) {
            dynAddr = st;
            dynSize = static_cast<size_t>(ph.p_memsz);
        }
    }

    // Locate .dynstr / .dynsym / .rela.plt via PT_DYNAMIC
    if (dynAddr != 0 && dynSize >= sizeof(ElfW(Dyn))) {
        uintptr_t   strtabRaw = 0;
        size_t      strsz     = 0;
        uintptr_t   symtabRaw = 0;
        uintptr_t   jmprelRaw = 0;
        size_t      pltrelsz  = 0;
        auto const* dyn       = reinterpret_cast<ElfW(Dyn) const*>(dynAddr);
        size_t const nDyn     = dynSize / sizeof(ElfW(Dyn));
        for (size_t i = 0; i < nDyn; ++i) {
            if (dyn[i].d_tag == DT_NULL) break;
            if (dyn[i].d_tag == DT_STRTAB) strtabRaw = static_cast<uintptr_t>(dyn[i].d_un.d_ptr);
            if (dyn[i].d_tag == DT_STRSZ) strsz = static_cast<size_t>(dyn[i].d_un.d_val);
            if (dyn[i].d_tag == DT_SYMTAB) symtabRaw = static_cast<uintptr_t>(dyn[i].d_un.d_ptr);
            if (dyn[i].d_tag == DT_JMPREL) jmprelRaw = static_cast<uintptr_t>(dyn[i].d_un.d_ptr);
            if (dyn[i].d_tag == DT_PLTRELSZ) pltrelsz = static_cast<size_t>(dyn[i].d_un.d_val);
        }
        if (strtabRaw != 0 && strsz > 0) {
            uintptr_t strAddr = strtabRaw;
            if (strAddr < bias) strAddr = bias + strtabRaw;
            img->dynstrRange = {strAddr, strAddr + strsz};
        }
        if (symtabRaw != 0) {
            uintptr_t symAddr = symtabRaw;
            if (symAddr < bias) symAddr = bias + symtabRaw;
            img->dynsymAddr = symAddr;
        }
        if (jmprelRaw != 0 && pltrelsz > 0) {
            uintptr_t jmpAddr = jmprelRaw;
            if (jmpAddr < bias) jmpAddr = bias + jmprelRaw;
            img->jmprelRange = {jmpAddr, jmpAddr + pltrelsz};
        }
    }

    // Pick largest R-X segment as primary code segment
    for (auto const& seg : rxLoads) {
        if ((seg.end - seg.start) > (img->rxMain.end - img->rxMain.start)) {
            img->rxMain = seg;
        }
    }

    // Save RW PT_LOAD segments for runtime relocated GOT reads
    img->rwRanges = rwLoads;

    // Fallback if PT_GNU_RELRO wasn't present: use largest RW segment
    if (img->relroRange.start == 0) {
        for (auto const& seg : rwLoads) {
            if ((seg.end - seg.start) > (img->relroRange.end - img->relroRange.start)) {
                img->relroRange = seg;
            }
        }
    }

    // Build rodata scan ranges:
    // 1. Any R-only PT_LOAD segments (standard split-rodata layout)
    // 2. If PT_GNU_EH_FRAME lies inside rxMain (Android NDK merged R-X layout used by libminecraftpe.so),
    //    the prefix [rxMain.start, ehHdrRange.start) holds .rodata!
    for (auto const& seg : rOnlyLoads) {
        addRangeExcluding(img->roRanges, seg.start, seg.end, img->dynstrRange);
    }
    if (img->ehHdrRange.start > img->rxMain.start && img->ehHdrRange.start < img->rxMain.end) {
        addRangeExcluding(img->roRanges, img->rxMain.start, img->ehHdrRange.start, img->dynstrRange);
    }

    return 0;
}
#else

struct MappedElfImage {
    uint8_t* ptr  = nullptr;
    size_t   size = 0;

    MappedElfImage() = default;
    MappedElfImage(MappedElfImage const&) = delete;
    MappedElfImage& operator=(MappedElfImage const&) = delete;

    ~MappedElfImage() {
        if (ptr) {
#ifdef _WIN32
            ::VirtualFree(ptr, 0, MEM_RELEASE);
#else
            std::free(ptr);
#endif
        }
    }
};

bool readSleb128(uint8_t const*& p, uint8_t const* end, int64_t& outVal) noexcept {
    uint64_t result = 0;
    unsigned shift  = 0;
    uint8_t  byte   = 0;
    do {
        if (p >= end || shift >= 64u) return false;
        byte = *p++;
        result |= static_cast<uint64_t>(byte & 0x7Fu) << shift;
        shift += 7u;
    } while ((byte & 0x80u) != 0);
    if (shift < 64u && (byte & 0x40u) != 0) {
        result |= (~0ULL << shift);
    }
    outVal = static_cast<int64_t>(result);
    return true;
}

bool loadOfflineElf64(std::string const& elfPath, MappedElfImage& mapped, RuntimeImage& img, std::string& errOut) {
    std::ifstream f(elfPath, std::ios::binary | std::ios::ate);
    if (!f) {
        errOut = "failed to open ELF file: " + elfPath;
        return false;
    }
    std::streamoff const fileSizeOff = f.tellg();
    if (fileSizeOff < static_cast<std::streamoff>(sizeof(Elf64_Ehdr))) {
        errOut = "ELF file too small: " + elfPath;
        return false;
    }
    uint64_t const fileSize = static_cast<uint64_t>(fileSizeOff);
    f.seekg(0, std::ios::beg);

    Elf64_Ehdr ehdr{};
    f.read(reinterpret_cast<char*>(&ehdr), sizeof(ehdr));
    if (!f) {
        errOut = "failed to read ELF header";
        return false;
    }
    if (ehdr.e_ident[0] != 0x7Fu || ehdr.e_ident[1] != 'E' || ehdr.e_ident[2] != 'L' || ehdr.e_ident[3] != 'F') {
        errOut = "invalid ELF magic";
        return false;
    }
    if (ehdr.e_ident[4] != 2u || ehdr.e_ident[5] != 1u) {
        errOut = "not little-endian ELF64";
        return false;
    }
    if (ehdr.e_machine != 183u) { // EM_AARCH64
        errOut = "not ARM64 (EM_AARCH64) ELF";
        return false;
    }
    if (ehdr.e_phnum == 0 || ehdr.e_phentsize != sizeof(Elf64_Phdr)) {
        errOut = "invalid ELF program header table";
        return false;
    }
    uint64_t const phTableSize = static_cast<uint64_t>(ehdr.e_phnum) * sizeof(Elf64_Phdr);
    if (ehdr.e_phoff > fileSize || phTableSize > fileSize - ehdr.e_phoff) {
        errOut = "program headers out of file bounds";
        return false;
    }

    std::vector<Elf64_Phdr> phdrs(ehdr.e_phnum);
    f.seekg(static_cast<std::streamoff>(ehdr.e_phoff), std::ios::beg);
    f.read(reinterpret_cast<char*>(phdrs.data()), static_cast<std::streamsize>(phTableSize));
    if (!f) {
        errOut = "failed to read program headers";
        return false;
    }

    uint64_t minVaddr    = UINT64_MAX;
    uint64_t maxVaddrEnd = 0;
    for (auto const& ph : phdrs) {
        if (ph.p_type == PT_LOAD && ph.p_memsz > 0) {
            uint64_t const lo = ph.p_vaddr & ~uint64_t{0xFFFu};
            uint64_t const hi = (ph.p_vaddr + ph.p_memsz + 0xFFFu) & ~uint64_t{0xFFFu};
            if (lo < minVaddr) minVaddr = lo;
            if (hi > maxVaddrEnd) maxVaddrEnd = hi;
        }
    }
    if (minVaddr == UINT64_MAX || maxVaddrEnd <= minVaddr) {
        errOut = "no loadable PT_LOAD segments";
        return false;
    }

    uint64_t const spanSizeU64 = maxVaddrEnd - minVaddr;
    if (spanSizeU64 > (2ULL << 30)) { // 2 GiB sanity cap
        errOut = "ELF virtual memory span exceeds 2 GiB";
        return false;
    }
    size_t const spanSize = static_cast<size_t>(spanSizeU64);

#ifdef _WIN32
    mapped.ptr = static_cast<uint8_t*>(::VirtualAlloc(nullptr, spanSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
#else
    void* rawMem = nullptr;
    if (::posix_memalign(&rawMem, 65536u, spanSize) == 0 && rawMem != nullptr) {
        std::memset(rawMem, 0, spanSize);
        mapped.ptr = static_cast<uint8_t*>(rawMem);
    }
#endif
    if (!mapped.ptr) {
        errOut = "failed to allocate memory buffer for ELF image";
        return false;
    }
    mapped.size = spanSize;

    // Copy PT_LOAD file contents into contiguous virtual address buffer
    for (auto const& ph : phdrs) {
        if (ph.p_type != PT_LOAD || ph.p_filesz == 0) continue;
        if (ph.p_offset > fileSize || ph.p_filesz > fileSize - ph.p_offset) {
            errOut = "PT_LOAD segment out of file bounds";
            return false;
        }
        uint64_t const relOff = ph.p_vaddr - minVaddr;
        if (relOff > spanSizeU64 || ph.p_filesz > spanSizeU64 - relOff) {
            errOut = "PT_LOAD segment out of mapped span";
            return false;
        }
        f.seekg(static_cast<std::streamoff>(ph.p_offset), std::ios::beg);
        f.read(reinterpret_cast<char*>(mapped.ptr + relOff), static_cast<std::streamsize>(ph.p_filesz));
        if (!f) {
            errOut = "failed to read PT_LOAD segment bytes";
            return false;
        }
    }

    uintptr_t const bias = reinterpret_cast<uintptr_t>(mapped.ptr) - static_cast<uintptr_t>(minVaddr);

    auto vaddrToPtr = [&](uint64_t vaddr, size_t nBytes) noexcept -> uint8_t* {
        if (vaddr < minVaddr) return nullptr;
        uint64_t const rel = vaddr - minVaddr;
        if (rel > spanSizeU64 || nBytes > spanSizeU64 - rel) return nullptr;
        return mapped.ptr + rel;
    };

    // Populate RuntimeImage using the exact same logic as phdrCallback
    img.found    = true;
    img.path     = elfPath;
    img.loadBias = bias;

    std::vector<AddrRange> rOnlyLoads;
    std::vector<AddrRange> rxLoads;
    std::vector<AddrRange> rwLoads;
    uint64_t               dynVaddr = 0;
    size_t                 dynSize  = 0;

    for (auto const& ph : phdrs) {
        uintptr_t const st = bias + static_cast<uintptr_t>(ph.p_vaddr);
        uintptr_t const en = st + static_cast<uintptr_t>(ph.p_memsz);
        if (ph.p_type == PT_LOAD && ph.p_memsz > 0) {
            bool const r = (ph.p_flags & PF_R) != 0;
            bool const w = (ph.p_flags & PF_W) != 0;
            bool const x = (ph.p_flags & PF_X) != 0;
            if (x) {
                img.allExecRanges.push_back({st, en});
            }
            if (r && x && !w) {
                rxLoads.push_back({st, en});
            } else if (r && !w && !x) {
                rOnlyLoads.push_back({st, en});
            } else if (r && w) {
                rwLoads.push_back({st, en});
            }
        } else if (ph.p_type == PT_GNU_EH_FRAME && ph.p_memsz > 0) {
            img.ehHdrRange = {st, en};
        } else if (ph.p_type == PT_GNU_RELRO && ph.p_memsz > 0) {
            img.relroRange = {st, en};
        } else if (ph.p_type == PT_DYNAMIC && ph.p_memsz > 0) {
            dynVaddr = ph.p_vaddr;
            dynSize  = static_cast<size_t>(ph.p_memsz);
        }
    }

    uint64_t strtabVaddr      = 0;
    size_t   strsz            = 0;
    uint64_t symtabVaddr      = 0;
    size_t   syment           = sizeof(Elf64_Sym);
    uint64_t relaVaddr        = 0;
    size_t   relasz           = 0;
    size_t   relaent          = sizeof(Elf64_Rela);
    uint64_t jmprelVaddr      = 0;
    size_t   pltrelsz         = 0;
    uint64_t relrVaddr        = 0;
    size_t   relrsz           = 0;
    size_t   relrent          = sizeof(uint64_t);
    uint64_t androidRelaVaddr = 0;
    size_t   androidRelasz    = 0;

    if (dynVaddr != 0 && dynSize >= sizeof(Elf64_Dyn)) {
        if (auto const* dynBytes = vaddrToPtr(dynVaddr, dynSize)) {
            auto const*  dyn  = reinterpret_cast<Elf64_Dyn const*>(dynBytes);
            size_t const nDyn = dynSize / sizeof(Elf64_Dyn);
            for (size_t i = 0; i < nDyn; ++i) {
                if (dyn[i].d_tag == DT_NULL) break;
                switch (dyn[i].d_tag) {
                case DT_STRTAB: strtabVaddr = dyn[i].d_un.d_ptr; break;
                case DT_STRSZ: strsz = static_cast<size_t>(dyn[i].d_un.d_val); break;
                case DT_SYMTAB: symtabVaddr = dyn[i].d_un.d_ptr; break;
                case DT_SYMENT:
                    if (dyn[i].d_un.d_val >= sizeof(Elf64_Sym)) syment = static_cast<size_t>(dyn[i].d_un.d_val);
                    break;
                case DT_RELA: relaVaddr = dyn[i].d_un.d_ptr; break;
                case DT_RELASZ: relasz = static_cast<size_t>(dyn[i].d_un.d_val); break;
                case DT_RELAENT:
                    if (dyn[i].d_un.d_val >= sizeof(Elf64_Rela)) relaent = static_cast<size_t>(dyn[i].d_un.d_val);
                    break;
                case DT_JMPREL: jmprelVaddr = dyn[i].d_un.d_ptr; break;
                case DT_PLTRELSZ: pltrelsz = static_cast<size_t>(dyn[i].d_un.d_val); break;
                case DT_RELR: relrVaddr = dyn[i].d_un.d_ptr; break;
                case DT_RELRSZ: relrsz = static_cast<size_t>(dyn[i].d_un.d_val); break;
                case DT_RELRENT:
                    if (dyn[i].d_un.d_val >= sizeof(uint64_t)) relrent = static_cast<size_t>(dyn[i].d_un.d_val);
                    break;
                case DT_ANDROID_RELA: androidRelaVaddr = dyn[i].d_un.d_ptr; break;
                case DT_ANDROID_RELASZ: androidRelasz = static_cast<size_t>(dyn[i].d_un.d_val); break;
                default: break;
                }
            }
        }
    }

    if (strtabVaddr != 0 && strsz > 0 && vaddrToPtr(strtabVaddr, strsz) != nullptr) {
        uintptr_t const strAddr = bias + static_cast<uintptr_t>(strtabVaddr);
        img.dynstrRange         = {strAddr, strAddr + strsz};
    }
    if (symtabVaddr != 0 && vaddrToPtr(symtabVaddr, syment) != nullptr) {
        img.dynsymAddr = bias + static_cast<uintptr_t>(symtabVaddr);
    }
    if (jmprelVaddr != 0 && pltrelsz > 0 && vaddrToPtr(jmprelVaddr, pltrelsz) != nullptr) {
        uintptr_t const jmpAddr = bias + static_cast<uintptr_t>(jmprelVaddr);
        img.jmprelRange         = {jmpAddr, jmpAddr + pltrelsz};
    }

    for (auto const& seg : rxLoads) {
        if ((seg.end - seg.start) > (img.rxMain.end - img.rxMain.start)) {
            img.rxMain = seg;
        }
    }
    img.rwRanges = rwLoads;
    if (img.relroRange.start == 0) {
        for (auto const& seg : rwLoads) {
            if ((seg.end - seg.start) > (img.relroRange.end - img.relroRange.start)) {
                img.relroRange = seg;
            }
        }
    }
    for (auto const& seg : rOnlyLoads) {
        addRangeExcluding(img.roRanges, seg.start, seg.end, img.dynstrRange);
    }
    if (img.ehHdrRange.start > img.rxMain.start && img.ehHdrRange.start < img.rxMain.end) {
        addRangeExcluding(img.roRanges, img.rxMain.start, img.ehHdrRange.start, img.dynstrRange);
    }

    // Synthetic external address ranges (non-overlapping with mapped ELF image):
    // - extExec: __cxa_pure_virtual, __cxa_deleted_virtual, and external STT_FUNC/JUMP_SLOT symbols
    // - extData: external RTTI type_info vtables (e.g. _ZTVN10__cxxabiv1... in libc++_shared.so), NOT executable
    uintptr_t const bufEnd      = reinterpret_cast<uintptr_t>(mapped.ptr) + mapped.size;
    uintptr_t const extExecBase = (bufEnd + 0x100000ULL) & ~uintptr_t{0xFFFFu};
    uintptr_t const extExecEnd  = extExecBase + 0x10000000ULL;
    uintptr_t const extDataBase = extExecEnd + 0x100000ULL;

    img.cxaPureVirtual    = extExecBase + 0x10u;
    img.cxaDeletedVirtual = extExecBase + 0x20u;
    img.allExecRanges.push_back({extExecBase, extExecEnd});

    auto applyRela = [&](uint64_t rOffset, uint64_t rInfo, int64_t rAddend) {
        uint8_t* dst = vaddrToPtr(rOffset, sizeof(uint64_t));
        if (!dst) return;

        uint32_t const rType  = static_cast<uint32_t>(rInfo & 0xFFFFFFFFULL);
        uint32_t const symIdx = static_cast<uint32_t>(rInfo >> 32);

        if (rType == R_AARCH64_RELATIVE) {
            uint64_t const val = static_cast<uint64_t>(static_cast<int64_t>(bias) + rAddend);
            std::memcpy(dst, &val, sizeof(val));
            return;
        }

        if (rType == R_AARCH64_ABS64 || rType == R_AARCH64_GLOB_DAT || rType == R_AARCH64_JUMP_SLOT) {
            uint64_t resolved = 0;
            if (symtabVaddr != 0) {
                uint64_t const symOff = static_cast<uint64_t>(symIdx) * static_cast<uint64_t>(syment);
                if (auto const* symPtr = vaddrToPtr(symtabVaddr + symOff, sizeof(Elf64_Sym))) {
                    Elf64_Sym sym{};
                    std::memcpy(&sym, symPtr, sizeof(sym));

                    std::string_view symName;
                    if (img.dynstrRange.start != 0 && img.dynstrRange.start + sym.st_name < img.dynstrRange.end) {
                        auto const*  p     = reinterpret_cast<char const*>(img.dynstrRange.start + sym.st_name);
                        size_t const avail = static_cast<size_t>(img.dynstrRange.end - (img.dynstrRange.start + sym.st_name));
                        size_t       len   = 0;
                        while (len < avail && p[len] != '\0') ++len;
                        symName = std::string_view(p, len);
                    }

                    if (symName == "__cxa_pure_virtual") {
                        resolved = static_cast<uint64_t>(static_cast<int64_t>(img.cxaPureVirtual) + rAddend);
                    } else if (symName == "__cxa_deleted_virtual") {
                        resolved = static_cast<uint64_t>(static_cast<int64_t>(img.cxaDeletedVirtual) + rAddend);
                    } else if (sym.st_shndx != SHN_UNDEF) {
                        uint64_t const symBase =
                            (sym.st_shndx == SHN_ABS) ? sym.st_value : (static_cast<uint64_t>(bias) + sym.st_value);
                        resolved = static_cast<uint64_t>(static_cast<int64_t>(symBase) + rAddend);
                    } else {
                        uint8_t const symType = static_cast<uint8_t>(sym.st_info & 0xFu);
                        if (rType == R_AARCH64_JUMP_SLOT || symType == STT_FUNC || symType == STT_GNU_IFUNC) {
                            uintptr_t const slotVa = extExecBase + 0x100u + static_cast<uintptr_t>(symIdx & 0xFFFFFFu) * 0x10u;
                            resolved = static_cast<uint64_t>(static_cast<int64_t>(slotVa) + rAddend);
                        } else {
                            uintptr_t const slotVa = extDataBase + 0x100u + static_cast<uintptr_t>(symIdx) * 0x100u;
                            resolved = static_cast<uint64_t>(static_cast<int64_t>(slotVa) + rAddend);
                        }
                    }
                }
            }
            std::memcpy(dst, &resolved, sizeof(resolved));
        }
    };

    // 1. Apply DT_RELA (.rela.dyn)
    if (relaVaddr != 0 && relasz > 0) {
        if (auto const* relaBytes = vaddrToPtr(relaVaddr, relasz)) {
            size_t const nRel = relasz / relaent;
            for (size_t i = 0; i < nRel; ++i) {
                Elf64_Rela r{};
                std::memcpy(&r, relaBytes + i * relaent, sizeof(r));
                applyRela(r.r_offset, r.r_info, r.r_addend);
            }
        }
    }

    // 2. Apply DT_JMPREL (.rela.plt)
    if (jmprelVaddr != 0 && pltrelsz > 0) {
        if (auto const* jmpBytes = vaddrToPtr(jmprelVaddr, pltrelsz)) {
            size_t const nRel = pltrelsz / sizeof(Elf64_Rela);
            for (size_t i = 0; i < nRel; ++i) {
                Elf64_Rela r{};
                std::memcpy(&r, jmpBytes + i * sizeof(Elf64_Rela), sizeof(r));
                applyRela(r.r_offset, r.r_info, r.r_addend);
            }
        }
    }

    // 3. Apply DT_RELR (.relr.dyn) if present
    if (relrVaddr != 0 && relrsz > 0) {
        if (auto const* relrBytes = vaddrToPtr(relrVaddr, relrsz)) {
            size_t const nRelr = relrsz / relrent;
            uint64_t     where = 0;
            for (size_t i = 0; i < nRelr; ++i) {
                uint64_t entry = 0;
                std::memcpy(&entry, relrBytes + i * relrent, sizeof(entry));
                if ((entry & 1ULL) == 0ULL) {
                    where = entry;
                    if (uint8_t* dst = vaddrToPtr(where, sizeof(uint64_t))) {
                        uint64_t val = 0;
                        std::memcpy(&val, dst, sizeof(val));
                        val += static_cast<uint64_t>(bias);
                        std::memcpy(dst, &val, sizeof(val));
                    }
                    where += sizeof(uint64_t);
                } else {
                    uint64_t const bitmap = entry >> 1;
                    for (size_t bit = 0; bit < 63u; ++bit) {
                        if ((bitmap & (1ULL << bit)) != 0ULL) {
                            if (uint8_t* dst = vaddrToPtr(where + bit * sizeof(uint64_t), sizeof(uint64_t))) {
                                uint64_t val = 0;
                                std::memcpy(&val, dst, sizeof(val));
                                val += static_cast<uint64_t>(bias);
                                std::memcpy(dst, &val, sizeof(val));
                            }
                        }
                    }
                    where += 63u * sizeof(uint64_t);
                }
            }
        }
    }

    // 4. Apply DT_ANDROID_RELA (APS2 packed relocations) if present
    if (androidRelaVaddr != 0 && androidRelasz > 4u) {
        if (auto const* p = vaddrToPtr(androidRelaVaddr, androidRelasz)) {
            auto const* end = p + androidRelasz;
            if (std::memcmp(p, "APS2", 4u) == 0) {
                p += 4u;
                int64_t numRelocs = 0;
                int64_t rOffset   = 0;
                if (readSleb128(p, end, numRelocs) && readSleb128(p, end, rOffset)) {
                    int64_t rInfo   = 0;
                    int64_t rAddend = 0;
                    while (numRelocs > 0 && p < end) {
                        int64_t groupSize  = 0;
                        int64_t groupFlags = 0;
                        if (!readSleb128(p, end, groupSize) || !readSleb128(p, end, groupFlags)) break;
                        int64_t groupOffsetDelta = 0;
                        if ((groupFlags & 2) != 0) {
                            if (!readSleb128(p, end, groupOffsetDelta)) break;
                        }
                        if ((groupFlags & 1) != 0) {
                            if (!readSleb128(p, end, rInfo)) break;
                        }
                        if ((groupFlags & 8) != 0) {
                            if ((groupFlags & 4) != 0) {
                                int64_t delta = 0;
                                if (!readSleb128(p, end, delta)) break;
                                rAddend += delta;
                            }
                        } else {
                            rAddend = 0;
                        }
                        for (int64_t i = 0; i < groupSize; ++i) {
                            if ((groupFlags & 2) != 0) {
                                rOffset += groupOffsetDelta;
                            } else {
                                int64_t delta = 0;
                                if (!readSleb128(p, end, delta)) break;
                                rOffset += delta;
                            }
                            if ((groupFlags & 1) == 0) {
                                if (!readSleb128(p, end, rInfo)) break;
                            }
                            if ((groupFlags & 8) != 0 && (groupFlags & 4) == 0) {
                                int64_t delta = 0;
                                if (!readSleb128(p, end, delta)) break;
                                rAddend += delta;
                            }
                            applyRela(static_cast<uint64_t>(rOffset), static_cast<uint64_t>(rInfo), rAddend);
                        }
                        numRelocs -= groupSize;
                    }
                }
            }
        }
    }

    return true;
}
#endif // BEDD_OFFLINE_ELF_LOADER

std::string formatHexRva(uintptr_t va, uintptr_t bias) {
    if (va == 0 || va < bias) return {};
    char buf[32]{};
    std::snprintf(buf, sizeof(buf), "0x%llx", static_cast<unsigned long long>(va - bias));
    return std::string(buf);
}

std::string formatHexOff(int32_t off) {
    if (off < 0) return {};
    char buf[32]{};
    std::snprintf(buf, sizeof(buf), "0x%x", static_cast<unsigned int>(off));
    return std::string(buf);
}

std::string formatHexPtr(uintptr_t va) {
    if (va == 0) return {};
    char buf[32]{};
    std::snprintf(buf, sizeof(buf), "0x%llx", static_cast<unsigned long long>(va));
    return std::string(buf);
}

// Wave 2B pure ARM64 micro-decoders (1-to-1 with verify_wave2b_net.py)
std::optional<uint32_t> decodeRetImmW0(RuntimeImage const& img, uintptr_t fn) noexcept {
    if (!img.isText(fn)) return std::nullopt;
    auto const [sz, insns, cnt] = img.getFuncInsns(fn, 4u);
    if (sz > 0x10u || !insns || cnt < 2u) return std::nullopt;
    if (insns[1] == kInsnRet) {
        if (auto const mz = decMovzW(insns[0]); mz && mz->rd == 0) {
            return static_cast<uint32_t>(mz->imm16) << (mz->hw * 16u);
        }
        if (auto const wz = decMovWWzr(insns[0]); wz && *wz == 0) {
            return 0u;
        }
    }
    return std::nullopt;
}

// Decode tiny virtual tail-call thunks:
//   ldr x8, [x0]; [mov x?, xzr]; ldr x?, [x8, #voff]; br x? -> {voff, zeroReg (-1 if none)}
std::optional<std::pair<int32_t, int>> decodeVcallTailThunk(RuntimeImage const& img, uintptr_t fn) noexcept {
    if (!img.isText(fn)) return std::nullopt;
    auto const [sz, insns, cnt] = img.getFuncInsns(fn, 6u);
    if (sz > 0x18u || !insns || cnt < 3u) return std::nullopt;
    auto const d0 = decLdrXUimm(insns[0]);
    if (!d0 || d0->rn != 0 || d0->off != 0) return std::nullopt;
    uint8_t const vtReg     = d0->rt;
    int32_t       voff      = -1;
    int           zeroReg   = -1;
    int           targetReg = -1;
    for (size_t i = 1u; i < cnt; ++i) {
        uint32_t const w = insns[i];
        if (auto const dl = decLdrXUimm(w); dl && dl->rn == vtReg && dl->off > 0 && (dl->off % 8) == 0) {
            voff      = dl->off;
            targetReg = dl->rt;
            continue;
        }
        if (auto const mv = decMovXReg(w); mv && mv->src == 31) {
            zeroReg = mv->dst;
            continue;
        }
        if (auto const br = decBrBlr(w); br && !br->isBlr && br->rn == targetReg && voff >= 0) {
            return std::make_pair(voff, zeroReg);
        }
    }
    return std::nullopt;
}

// Decode NetworkPeer / BatchedNetworkPeer delegating thunk:
//   ldr x0, [x0, #mPeerOff]; [cbz x0, ...]; ldr x?, [x0]; ldr x?, [x?, #voff]; br x? -> {mPeerOff, voff}
std::optional<std::pair<int32_t, int32_t>> decodePeerDelegateThunk(RuntimeImage const& img, uintptr_t fn) noexcept {
    if (!img.isText(fn)) return std::nullopt;
    auto const [sz, insns, cnt] = img.getFuncInsns(fn, 8u);
    if (sz > 0x20u || !insns || cnt < 4u) return std::nullopt;
    auto const d0 = decLdrXUimm(insns[0]);
    if (!d0 || d0->rt != 0 || d0->rn != 0 || d0->off <= 0) return std::nullopt;
    size_t idx = 1u;
    if (idx < cnt && decCbzX(insns[idx]).has_value()) ++idx;
    if (idx + 2u >= cnt) return std::nullopt;
    auto const d1 = decLdrXUimm(insns[idx]);
    auto const d2 = decLdrXUimm(insns[idx + 1u]);
    auto const d3 = decBrBlr(insns[idx + 2u]);
    if (d1 && d1->rn == 0 && d1->off == 0 && d2 && d2->rn == d1->rt && d2->off > 0 && (d2->off % 8) == 0 && d3
        && !d3->isBlr && d3->rn == d2->rt) {
        return std::make_pair(d0->off, d2->off);
    }
    return std::nullopt;
}

uintptr_t findExternalTailBranch(RuntimeImage const& img, uintptr_t fn, size_t maxInsns = 80u) noexcept {
    auto const [sz, insns, cnt] = img.getFuncInsns(fn, maxInsns);
    if (!insns || cnt == 0) return 0;
    for (size_t j = 0; j < cnt; ++j) {
        auto const br = decBBl(insns[j], fn + j * 4u);
        if (br && !br->isBl && !(br->target >= fn && br->target < fn + sz)) {
            return br->target;
        }
    }
    return 0;
}

std::vector<std::string> findFuncStrings(RuntimeImage const& img, uintptr_t fn, size_t maxInsns = 200u) {
    std::vector<std::string> out;
    if (!img.isText(fn)) return out;
    auto const [sz, insns, cnt] = img.getFuncInsns(fn, maxInsns);
    (void)insns;
    (void)cnt;
    size_t const lim = std::min(maxInsns, std::max<size_t>(1u, sz / 4u));
    for (auto const& hit : img.findAdrpAddTargetsInFunc(fn, lim)) {
        auto s = img.readRodataCstr(hit.va, 256u);
        if (!s || s->empty()) continue;
        bool printable = true;
        for (char c : *s) {
            auto const u = static_cast<unsigned char>(c);
            if (u < 32u || u >= 127u) {
                printable = false;
                break;
            }
        }
        if (printable && std::find(out.begin(), out.end(), *s) == out.end()) {
            out.push_back(std::move(*s));
        }
    }
    return out;
}

// Follow the register feeding BR/BLR back to the vtable slot load within this call site.
int32_t dispatchOffset(uint32_t const* code, size_t at) {
    auto const br = decBrBlr(code[at]);
    if (!br) return -1;
    for (size_t i = at; i > 0 && at - i < 24u;) {
        auto const w = code[--i];
        if (decBrBlr(w) || decBBl(w, 0) || w == kInsnRet) break;
        if (auto ld = decLdrXUimm(w); ld && ld->rt == br->rn) return ld->rn == 31 ? -1 : ld->off;
    }
    return -1;
}

void collectDirectCalls(RuntimeImage const& img, uintptr_t fn, std::set<uintptr_t>& targets) {
    auto const [size, p, n] = img.getFuncInsns(fn);
    for (size_t i = 0; i < n; ++i) {
        auto const b = decBBl(p[i], fn + i * 4);
        if (b && img.isText(b->target) && (b->isBl || b->target < fn || b->target >= fn + size)) {
            targets.insert(b->target);
        }
    }
}

// Level::getCurrentTick returns a reference into the LevelData supplied by a virtual call on `this`.
std::optional<std::pair<int32_t, int32_t>> decodeLevelTick(
    RuntimeImage const& img, std::vector<uintptr_t> const& levels, uintptr_t fn
) {
    auto const [size, p, n] = img.getFuncInsns(fn, 24u);
    if (!p || size > n * 4u) return std::nullopt;
    auto tickField = [](uint32_t insn) -> int32_t {
        auto const add = decAddXUimm(insn);
        if (!add || add->rd || add->rn || !add->imm || add->imm > 0x2000 || add->imm % 8) return -1;
        return static_cast<int32_t>(add->imm);
    };
    int32_t dataVoff = -1;
    int32_t tickOff  = -1;
    int     vptr     = -1;
    int     target   = -1;
    for (size_t i = 0; i < n; ++i) {
        if (auto const b = decBBl(p[i], fn + i * 4)) {
            if (b->isBl || dataVoff < 0 || tickOff >= 0) return std::nullopt;
            auto const [leaf, count] = img.getInsns(b->target, 2u);
            if (count != 2 || leaf[1] != kInsnRet) return std::nullopt;
            tickOff = tickField(leaf[0]);
            if (tickOff < 0) return std::nullopt;
            return std::pair{dataVoff, tickOff};
        }
        if (auto const br = decBrBlr(p[i])) {
            if (!br->isBlr || dataVoff >= 0 || target != br->rn) return std::nullopt;
            dataVoff = dispatchOffset(p, i);
            if (dataVoff <= 0 || static_cast<size_t>(dataVoff / 8) >= levels.size()) return std::nullopt;
            continue;
        }
        if (p[i] == kInsnRet) {
            if (dataVoff < 0 || tickOff < 0) return std::nullopt;
            return std::pair{dataVoff, tickOff};
        }
        if (dataVoff < 0) {
            if (auto const ld = decLdrXUimm(p[i])) {
                if (!ld->rn && !ld->off) vptr = ld->rt;
                else if (ld->rn == vptr && ld->off > 0) target = ld->rt;
            }
            continue;
        }
        // Frame restore may precede or follow the inline field addition.
        if ((p[i] & 0xFFC07FFFu) == 0xA8C07BFDu) continue; // ldp x29,x30,[sp],#imm
        if (auto ld = decLdrXPost(p[i]); ld && ld->rt == 30 && ld->rn == 31 && ld->off > 0) continue;
        if (tickOff >= 0 || (tickOff = tickField(p[i])) < 0) return std::nullopt;
    }
    return std::nullopt;
}

void resolveLevelTick(RuntimeImage const& img, GameAnchors& out, std::vector<uintptr_t> const& levels) {
    std::set<uintptr_t> getters;
    for (auto const& [_, name] : img.findRodataCstrSubstr("14getCurrentTick")) {
        // The adjacent __shared_ptr_emplace control block also names the property. Only the
        // MemberPropertyGetter itself has the invocation method in its third primary slot.
        if (name.find("__shared_ptr_emplace") != std::string::npos
            || name.find("9Scripting10Reflection20MemberPropertyGetterI") == std::string::npos
            || name.find("21ScriptModuleMinecraft12ScriptSystem") == std::string::npos
            || name.find("0E") == std::string::npos) continue;
        for (auto const& vt : img.resolvePrimaryVtable(name)) {
            if (vt.slots.size() > 2 && img.isText(vt.slots[2])) getters.insert(vt.slots[2]);
        }
    }
    if (getters.size() != 1) return;
    auto const invoke = *getters.begin();
    collectDirectCalls(img, invoke, getters);
    std::set<std::tuple<int, int32_t, int32_t>> matched;
    for (auto fn : getters) {
        for (auto off : img.extractBlrVoffs(fn, 512u)) {
            auto const slot = static_cast<size_t>(off / 8);
            if (slot >= levels.size()) continue;
            if (auto offsets = decodeLevelTick(img, levels, levels[slot])) {
                matched.emplace(off / 8, offsets->first, offsets->second);
            }
        }
    }
    if (matched.size() != 1) return;
    std::tie(out.levelGetCurrentTickSlot, out.levelGetLevelDataVoff, out.levelDataCurrentTickOff) = *matched.begin();
    out.levelGetCurrentTickVa = levels[out.levelGetCurrentTickSlot];
}

// The first matching RTTI string is normally the shared_ptr control block. Select
// the second (the actual property) by type, independent of rodata ordering.
std::set<uintptr_t> scriptBlockGetters(RuntimeImage const& img, std::string_view method) {
    std::set<uintptr_t> invokes;
    for (auto const& [_, name] : img.findRodataCstrSubstr(method)) {
        if (name.find("__shared_ptr_emplace") != std::string::npos
            || name.find("9Scripting10Reflection20MemberPropertyGetterI") == std::string::npos
            || name.find("21ScriptModuleMinecraft11ScriptBlock") == std::string::npos
            || name.find("0E") == std::string::npos) continue;
        for (auto const& vt : img.resolvePrimaryVtable(name)) {
            if (vt.slots.size() > 2 && img.isText(vt.slots[2])) invokes.insert(vt.slots[2]);
        }
    }
    if (invokes.size() != 1) return {};
    auto const invoke = *invokes.begin();
    collectDirectCalls(img, invoke, invokes);
    // Newer generic invokers pass the member function pointer in x2.
    auto const [_, p, n] = img.getFuncInsns(invoke, 512);
    for (size_t i = 0; i < n; ++i) {
        auto const adr = decAdr(p[i], invoke + i * 4);
        if (adr && adr->rd == 2 && img.isText(adr->page)) invokes.insert(adr->page);
    }
    return invokes;
}

// BlockSource::getBlock(BlockPos const&) is the first method after the destructor pair.
// Require its dispatch in both properties, then follow the returned Block const& in x0.
int blockDispatch(uint32_t const* p, size_t i) {
    auto const br = decBrBlr(p[i]);
    if (!br || !br->isBlr) return -1;
    int const off = dispatchOffset(p, i);
    if (off != 2 * static_cast<int>(sizeof(uintptr_t))) return -1;
    int vptr = -1;
    for (size_t j = i; j && i - j < 24;) {
        auto const w = p[--j];
        if (decBrBlr(w) || decBBl(w, 0) || w == kInsnRet) break;
        if (auto ld = decLdrXUimm(w)) {
            if (vptr < 0 && ld->rt == br->rn) vptr = ld->rn;
            else if (ld->rt == vptr) return ld->rn != 31 && !ld->off ? off / 8 : -1;
        }
    }
    return -1;
}

using BlockName = std::tuple<int, int32_t, int32_t>; // slot, Block::mBlockType, BlockType::mName

std::optional<BlockName> decodeBlockName(uint32_t const* p, size_t n, int slot) {
    int typeReg = -1, typeOff = -1, strReg = -1, strOff = -1, tag = -1;
    bool tagTest = false, longData = false;
    for (size_t i = 0; i < std::min<size_t>(n, 32); ++i) {
        auto const w = p[i];
        if (w == kInsnRet || decBBl(w, 0) || decBrBlr(w)) break;
        if (auto ld = decLdrXUimm(w); ld && !ld->rn && typeReg < 0 && ld->rt != 31) {
            typeReg = ld->rt;
            typeOff = ld->off;
            continue;
        }
        if (typeReg < 0) continue;
        if (auto add = decAddXUimm(w); add && add->rn == typeReg && add->rd != 31 && add->imm <= 0x2000
            && (tag < 0 || static_cast<int>(add->imm) == strOff)) {
            strReg = add->rd;
            strOff = static_cast<int>(add->imm);
        }
        if (auto ld = decLdrbUimm(w)) {
            if (ld->rn == typeReg && ld->off > 0) {
                if (strOff != ld->off) strReg = -1;
                strOff = ld->off;
            }
            else if (ld->rn != strReg || ld->off) continue;
            tag = ld->rt;
            tagTest = longData = false;
        }
        // ldrb wTag, [xType, #mStr]! also forms the short-string address.
        if ((w & 0xffe00c00u) == 0x38400c00u && int((w >> 5) & 31) == typeReg) {
            strOff = static_cast<int>(signExt((w >> 12) & 511, 9));
            strReg = typeReg;
            tag = w & 31;
            tagTest = longData = false;
        }
        if (strOff <= 8 || strOff % 8 || strOff > 0x2000 - 24) continue;
        if (auto tb = decTbzTbnz(w); tb && tb->rt == tag && !tb->bit) tagTest = true;
        if ((w & 0x7ffffc1fu) == 0x7200001fu && int((w >> 5) & 31) == tag) tagTest = true; // tst #1
        auto isData = [&](int rn, int off) {
            return (rn == typeReg && off == strOff + 16) || (rn == strReg && off == 16);
        };
        if (auto ld = decLdrXUimm(w); ld && isData(ld->rn, ld->off)) longData = true;
        if (auto ld = decLdpXUimm(w); ld && isData(ld->rn, ld->off + 8)) longData = true;
        if (tagTest && longData && typeOff > 0 && typeOff <= 0x2000 - 8) return BlockName{slot, typeOff, strOff - 8};
    }
    return std::nullopt;
}

constexpr uint64_t kAirHash = 0xbd584baf00003448ULL; // minecraft:air
using AirCheck = std::tuple<uintptr_t, uintptr_t, uint64_t>; // Block, BlockType, inline hash

std::optional<AirCheck> decodeBlockAir(
    RuntimeImage const& img, uintptr_t fn, uint32_t const* p, size_t at, size_t n, BlockName const& name
) {
    auto const [slot, typeOff, nameOff] = name;
    if (blockDispatch(p, at) != slot) return std::nullopt;
    int type = -1, hash = -1;
    std::array<uint64_t, 32> values{};
    for (size_t i = at + 1; i < std::min(n, at + 33); ++i) {
        auto const w = p[i];
        auto const pc = fn + i * 4;
        if (w == kInsnRet || decBrBlr(w)) break;
        if (auto b = decBBl(w, pc)) {
            if (hash >= 0 || !img.isText(b->target) || (type != -1 && type != 0)) break;
            // The call consumes either the Block in x0 or its BlockType loaded into x0.
            bool boolean = !b->isBl && (b->target < fn || b->target >= fn + n * 4);
            for (size_t j = i + 1; b->isBl && j < std::min(n, i + 9); ++j) {
                auto const tb = decTbzTbnz(p[j]);
                auto const st = decStrbUimm(p[j]);
                if ((tb && !tb->rt && !tb->bit) || (st && !st->rt) || p[j] == kInsnRet
                    || (p[j] & 0x7fffffe0u) == 0x12000000u || (p[j] & 0x7fffffffu) == 0x7200001fu) {
                    boolean = true;
                    break;
                }
                if (decBBl(p[j], 0) || decBrBlr(p[j])) break;
            }
            if (boolean) return AirCheck{type < 0 ? b->target : 0, type == 0 ? b->target : 0, 0};
            break;
        }
        // A replaced receiver invalidates the predicate, even if a later call returns a bool.
        if (auto mv = decMovXReg(w); mv && !mv->dst) {
            if (mv->src != type) break;
            type = 0;
            continue;
        }
        if (!(w & 31) && (decAddXUimm(w) || decAdr(w, pc) || decAdrp(w, pc) || decMovWReg(w)
                          || decMovzW(w) || decLdrWUimm(w) || decLdrbUimm(w))) break;
        if (auto ld = decLdrXUimm(w)) {
            if (!ld->rn && type < 0 && ld->off == typeOff) type = ld->rt;
            else if (ld->rn == type && ld->off == nameOff) hash = ld->rt;
            else if (!ld->rn || !ld->rt) break;
            auto const addr = values[ld->rn] + ld->off;
            values[ld->rt] = addr <= UINTPTR_MAX - 8 ? img.readGotU64(addr) : 0;
            if (img.isRodata(addr) && addr <= UINTPTR_MAX - 8 && img.isRodata(addr + 7)) {
                values[ld->rt] = img.readRelroU64(addr);
            }
        } else if (auto a = decAdrp(w, pc)) values[a->rd] = a->page;
        else if (auto a = decAdr(w, pc)) values[a->rd] = a->page;
        else if (auto a = decAddXUimm(w)) values[a->rd] = values[a->rn] + a->imm;
        else if ((w & 0xff800000u) == 0xd2800000u || (w & 0xff800000u) == 0xf2800000u) {
            auto& v = values[w & 31];
            unsigned const shift = ((w >> 21) & 3) * 16;
            v = (w & 0x20000000u) ? v & ~(0xffffULL << shift) : 0;
            v |= uint64_t((w >> 5) & 0xffff) << shift;
        } else if ((w & 0xffe0fc1fu) == 0xeb00001fu) { // cmp xHash, xAir
            int const a = (w >> 5) & 31, b = (w >> 16) & 31;
            if ((a == hash && values[b] == kAirHash) || (b == hash && values[a] == kAirHash)) {
                return AirCheck{0, 0, kAirHash};
            }
        }
    }
    return std::nullopt;
}

void resolveBlockProperties(RuntimeImage const& img, GameAnchors& out, std::vector<uintptr_t> const& blocks) {
    std::set<BlockName> names;
    for (auto fn : scriptBlockGetters(img, "9getTypeId")) {
        auto const [_, p, n] = img.getFuncInsns(fn, 512);
        for (size_t i = 0; i < n; ++i) {
            int const slot = blockDispatch(p, i);
            if (slot < 0 || size_t(slot) >= blocks.size() || !img.isText(blocks[slot])) continue;
            if (auto name = decodeBlockName(p + i + 1, n - i - 1, slot)) names.insert(*name);
        }
    }
    if (names.size() != 1) return;
    std::set<AirCheck> checks;
    for (auto fn : scriptBlockGetters(img, "5isAir")) {
        auto const [_, p, n] = img.getFuncInsns(fn, 512);
        for (size_t i = 0; i < n; ++i) {
            if (auto air = decodeBlockAir(img, fn, p, i, n, *names.begin())) checks.insert(*air);
        }
    }
    if (checks.size() != 1) return;
    std::tie(out.blockSourceGetBlockSlot, out.blockBlockTypeOff, out.blockTypeNameOff) = *names.begin();
    out.blockSourceGetBlockVa = blocks[out.blockSourceGetBlockSlot];
    std::tie(out.blockIsAirVa, out.blockTypeIsAirVa, out.blockAirHash) = *checks.begin();
}

constexpr uint32_t kHitResultHash = 0x5af5cf0e;
constexpr int32_t kHitPairStride = 2 * sizeof(AndroidHitResult);

// LocalPlayerContainer copies the primary/secondary hit pair from EnTT. Cross-check
// the storage lookup and copy layout, including the weak fields and byte tail.
void resolveHitResult(RuntimeImage const& img, GameAnchors& out) {
    auto const vt = img.resolvePrimaryVtable("N18HitResultContainer20LocalPlayerContainerE");
    if (vt.size() != 1) return;
    out.vtableHitResultLocalPlayer = vt.front().vtable;
    std::set<uintptr_t> chain;
    for (auto fn : vt.front().slots) {
        if (!img.isText(fn)) continue;
        chain.insert(fn);
        collectDirectCalls(img, fn, chain);
    }
    bool storage = false, layout = false;
    for (auto fn : chain) {
        auto const [_, p, n] = img.getFuncInsns(fn, 512);
        std::array<uint32_t, 32> imm{};
        std::array<unsigned, 32> fields{};
        auto field = [&](int reg, int off) {
            if (reg == 31) return;
            auto& seen = fields[reg];
            if (off == 0x38) seen |= 1;
            if (off == 0x40) seen |= 2;
            if (off == 0x48) seen |= 4;
            if (off == 0x7d) seen |= 8;
            if (seen == 15) layout = true;
        };
        bool hash = false;
        for (size_t i = 0; i < n; ++i) {
            auto const w = p[i];
            if (auto z = decMovzW(w); z && z->hw <= 1) imm[z->rd] = uint32_t(z->imm16) << (16 * z->hw);
            if (auto k = decMovkW(w); k && k->hw <= 1) {
                auto const shift = 16 * k->hw;
                imm[k->rd] = (imm[k->rd] & ~(0xffffu << shift)) | (uint32_t(k->imm16) << shift);
                if (imm[k->rd] == kHitResultHash) hash = true;
            }
            if (auto mul = decUmaddl(w); hash && mul
                && (imm[mul->rn] == kHitPairStride || imm[mul->rm] == kHitPairStride)) storage = true;
            for (auto ld : {decLdrXUimm(w), decStrXUimm(w), decLdrbUimm(w), decStrbUimm(w),
                            decLdrWUimm(w), decStrWUimm(w), decLdurX(w)}) {
                if (ld) field(ld->rn, ld->off);
            }
            // Unaligned weak pointer pairs may be copied with LDUR/STUR Q.
            if ((w & 0xffa00c00u) == 0x3c800000u) {
                int const off = static_cast<int>(signExt((w >> 12) & 511, 9));
                field((w >> 5) & 31, off);
                field((w >> 5) & 31, off + 8);
            }
            for (auto pair : {decLdpXUimm(w), decStpXUimm(w)}) {
                if (!pair) continue;
                field(pair->rn, pair->off);
                field(pair->rn, pair->off + 8);
            }
        }
    }
    if (!storage || !layout) return;
    out.hitResultEnttHash = kHitResultHash;
    out.hitResultComponentSize = kHitPairStride;
}

bool validHitStorage(GameAnchors const& a) {
    auto vector = [](int32_t begin, int32_t end) {
        return begin >= 8 && !(begin % 8) && GameAnchors::isValidFieldOff(end) && begin == end - 8;
    };
    return a.vtableHitResultLocalPlayer && a.hitResultEnttHash == kHitResultHash
        && a.hitResultComponentSize == kHitPairStride && a.actorEnttRegistryOff == 0x10 && a.actorEnttEntityOff == 0x18
        && vector(a.enttBucketsBeginOff, a.enttBucketsEndOff) && vector(a.enttNodesBeginOff, a.enttNodesEndOff)
        && a.enttNodesBeginOff > a.enttBucketsEndOff && a.enttSparsePagesOff >= 8 && !(a.enttSparsePagesOff % 8)
        && a.enttDensePagesOff >= 0x30 && a.enttDensePagesOff <= 0x80
        && !(a.enttDensePagesOff % 8) && a.enttSparsePagesOff < a.enttDensePagesOff - 8;
}

void resolveBlockSource(
    RuntimeImage const& img, GameAnchors& out, std::set<uintptr_t> const& picks,
    std::vector<uintptr_t> const& commandRefs
) {
    auto const sources = img.resolvePrimaryVtable("11BlockSource");
    auto const dims    = img.resolvePrimaryVtable("9Dimension");
    if (sources.size() != 1) return;
    out.vtableBlockSource = sources.front().vtable;
    auto const& blocks    = sources.front().slots;
    resolveBlockProperties(img, out, blocks);
    if (dims.size() != 1) return;
    auto const& dimension = dims.front().slots;

    // Dimension::getDimensionId is the unique word getter. BlockSource delegates to it
    // via its Dimension pointer; the Level getter instead returns the pointer directly.
    std::set<int32_t> idVoffs;
    for (size_t i = 0; i < dimension.size(); ++i) {
        auto const [p, n] = img.getInsns(dimension[i], 2);
        if (n != 2 || p[1] != kInsnRet) continue;
        if (auto ld = decLdrWUimm(p[0]); ld && !ld->rt && !ld->rn && ld->off >= 0x40) idVoffs.insert(i * 8);
    }
    auto pointerField = [&](uintptr_t fn) -> int32_t {
        auto const [p, n] = img.getInsns(fn, 2);
        if (n != 2 || p[1] != kInsnRet) return -1;
        auto ld = decLdrXUimm(p[0]);
        return ld && !ld->rt && !ld->rn ? ld->off : -1;
    };
    std::set<uintptr_t> levelGetters;
    std::set<std::pair<uintptr_t, int32_t>> idGetters;
    for (auto fn : blocks) {
        if (pointerField(fn) == 0x28) levelGetters.insert(fn);
        if (idVoffs.size() != 1) continue;
        auto const thunk = decodePeerDelegateThunk(img, fn);
        if (thunk && thunk->first <= 0x100 && thunk->second == *idVoffs.begin()) {
            idGetters.emplace(fn, thunk->first);
        }
    }
    if (idGetters.size() == 1) {
        out.blockSourceGetDimensionIdVa = idGetters.begin()->first;
        out.blockSourceDimensionOff     = idGetters.begin()->second;
    }
    if (levelGetters.size() == 1 && out.blockSourceDimensionOff != 0x28) {
        out.blockSourceGetLevelVa = *levelGetters.begin();
    }

    // Cross-check the Dimension getter used before the missing-BlockSource diagnostic
    // against Actor's tail dispatch immediately preceding BlockSource::clip in _pick.
    std::set<int32_t> sourceVoffs;
    for (auto pc : commandRefs) {
        auto const start = img.funcBounds(pc).first;
        for (auto off : img.extractBlrVoffs(start, (pc - start) / 4)) {
            auto const slot = static_cast<size_t>(off / 8);
            if (slot >= dimension.size()) continue;
            auto field = pointerField(dimension[slot]);
            if (field >= 0x40 && field < 0x400) sourceVoffs.insert(off);
        }
    }
    std::set<uintptr_t> actors;
    for (auto fn : picks) {
        auto const [size, p, n] = img.getFuncInsns(fn);
        for (size_t i = 0; i + 2 < n; ++i) {
            auto const call = decBBl(p[i], fn + i * 4);
            auto const vt   = decLdrXUimm(p[i + 1]);
            if (!call || !call->isBl || !vt || vt->rn || vt->off) continue;
            size_t j = i + 2;
            while (j < n && j <= i + 16 && !decBrBlr(p[j]) && !decBBl(p[j], fn + j * 4)) ++j;
            if (j >= n || j > i + 16) continue;
            auto const br = decBrBlr(p[j]);
            if (!br || !br->isBlr) continue;
            auto const params = dispatchOffset(p, j);
            if (params <= 0 || static_cast<size_t>(params / 8) >= blocks.size()) continue;
            auto const nested = img.extractBlrVoffs(blocks[params / 8], 64u);
            if (nested.empty() || nested.front() == params || static_cast<size_t>(nested.front() / 8) >= blocks.size()
                || !std::all_of(nested.begin(), nested.end(), [&](auto off) { return off == nested.front(); })) continue;
            auto const [bytes, body, count] = img.getFuncInsns(call->target, 96u);
            if (bytes > count * 4) continue;
            std::set<int32_t> tails;
            for (size_t k = 0; k < count; ++k) {
                if (auto b = decBrBlr(body[k]); b && !b->isBlr) tails.insert(dispatchOffset(body, k));
            }
            if (tails.size() == 1 && sourceVoffs.count(*tails.begin())) actors.insert(call->target);
        }
    }
    if (actors.size() == 1) out.actorGetDimensionBlockSourceVa = *actors.begin();
}

GameAnchors resolveGameAnchorsFromImage(
    RuntimeImage& img, std::chrono::steady_clock::time_point t0, std::atomic<bool> const* cancelled = nullptr
) {
    GameAnchors out;

    std::sort(
        img.allExecRanges.begin(),
        img.allExecRanges.end(),
        [](AddrRange const& a, AddrRange const& b) { return a.start < b.start; }
    );

    img.parseEhFrameHdr();
    if (!img.ehStarts.empty() && img.ehStarts.front() >= img.rxMain.start
        && img.ehStarts.front() < img.rxMain.end) {
        img.textRange.start = img.ehStarts.front();
        img.textRange.end   = img.rxMain.end;
    } else {
        img.textRange = img.rxMain;
    }
    img.buildRelroIndex();

    out.mcpeFound = true;
    out.mcpePath  = img.path;
    out.loadBias  = img.loadBias;
    out.textStart = img.textRange.start;
    out.textEnd   = img.textRange.end;
    out.relroStart = img.relroRange.start;
    out.relroEnd   = img.relroRange.end;

    auto addErr = [&out](std::string msg) { out.errors.push_back(std::move(msg)); };

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 1. RTTI Primary Vtables
    // =========================================================================
    constexpr std::array<char const*, 9> kRttiTargets = {
        "14ClientInstance",
        "11LocalPlayer",
        "6Player",
        "5Actor",
        "9Minecraft",
        "13MinecraftGame",
        "5Level",
        "10SceneStack",
        "15PlayerInventory",
    };

    std::unordered_map<std::string, VtableCandidate> vtables;
    for (char const* name : kRttiTargets) {
        if (cancelled && cancelled->load()) return {};
        auto cands = img.resolvePrimaryVtable(name);
        if (cands.size() != 1u) {
            addErr(std::string("RTTI ") + name + ": expected 1 primary vtable, got " + std::to_string(cands.size()));
            continue;
        }
        vtables.emplace(name, std::move(cands[0]));
    }

    auto setVtableField = [&vtables](char const* name, uintptr_t& dst) {
        auto it = vtables.find(name);
        if (it != vtables.end()) dst = it->second.vtable;
    };
    setVtableField("14ClientInstance", out.vtableClientInstance);
    setVtableField("11LocalPlayer", out.vtableLocalPlayer);
    setVtableField("6Player", out.vtablePlayer);
    setVtableField("5Actor", out.vtableActor);
    setVtableField("9Minecraft", out.vtableMinecraft);
    setVtableField("13MinecraftGame", out.vtableMinecraftGame);
    setVtableField("5Level", out.vtableLevel);
    setVtableField("10SceneStack", out.vtableSceneStack);
    setVtableField("15PlayerInventory", out.vtablePlayerInventory);

    if (vtables.size() != kRttiTargets.size()) {
        out.resolveMs =
            std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        return out;
    }

    // Wave 2A RTTI targets (resolved non-fatally so Wave 1 remains operational if any Wave 2A class changes)
    constexpr std::array<char const*, 18> kWave2aRttiTargets = {
        "9IntOption",
        "6Option",
        "31ClientInputUpdateSystemInternal",
        "23VanillaMoveInputHandler",
        "8GameMode",
        "12SurvivalMode",
        "21MinecraftInputHandler",
        "13AnimatePacket",
        "7UIScene",
        "N5OreUI5SceneE",
        "10VisualTree",
        "13TextComponent",
        "15ButtonComponent",
        "15SpriteComponent",
        "15LayoutComponent",
        "15ToggleComponent",
        "14FocusComponent",
        "21CustomRenderComponent",
    };
    for (char const* name : kWave2aRttiTargets) {
        auto cands = img.resolvePrimaryVtable(name);
        if (cands.size() != 1u) {
            addErr(std::string("RTTI ") + name + ": expected 1 primary vtable, got " + std::to_string(cands.size()));
            continue;
        }
        vtables.emplace(name, std::move(cands[0]));
    }

    // Options vs OptionRegistry (renamed between 1.26.10.4 and 1.26.40.5)
    for (char const* candName : {"7Options", "14OptionRegistry"}) {
        auto cands = img.resolvePrimaryVtable(candName);
        if (cands.size() == 1u) {
            out.optionsRttiClass = candName;
            vtables.emplace("Options", std::move(cands[0]));
            break;
        }
    }
    if (out.optionsRttiClass.empty()) {
        addErr("RTTI Options: neither 7Options nor 14OptionRegistry resolved uniquely");
    }

    // Optional extra UIComponent RTTIs (no hard error if absent)
    for (char const* optName : {"17TextEditComponent", "15SliderComponent", "19ScrollViewComponent"}) {
        auto cands = img.resolvePrimaryVtable(optName);
        if (cands.size() == 1u) {
            vtables.emplace(optName, std::move(cands[0]));
        }
    }

    setVtableField("Options", out.vtableOptions);
    setVtableField("9IntOption", out.vtableIntOption);
    setVtableField("6Option", out.vtableOption);
    setVtableField("31ClientInputUpdateSystemInternal", out.vtableClientInputUpdateSystem);
    setVtableField("23VanillaMoveInputHandler", out.vtableVanillaMoveInputHandler);
    setVtableField("8GameMode", out.vtableGameMode);
    setVtableField("12SurvivalMode", out.vtableSurvivalMode);
    setVtableField("21MinecraftInputHandler", out.vtableMinecraftInputHandler);
    setVtableField("13AnimatePacket", out.vtableAnimatePacket);
    setVtableField("7UIScene", out.vtableUIScene);
    setVtableField("N5OreUI5SceneE", out.vtableOreUIScene);
    setVtableField("10VisualTree", out.vtableVisualTree);
    setVtableField("13TextComponent", out.vtableTextComponent);
    setVtableField("15ButtonComponent", out.vtableButtonComponent);
    setVtableField("15SpriteComponent", out.vtableSpriteComponent);
    setVtableField("15LayoutComponent", out.vtableLayoutComponent);
    setVtableField("15ToggleComponent", out.vtableToggleComponent);
    setVtableField("14FocusComponent", out.vtableFocusComponent);
    setVtableField("21CustomRenderComponent", out.vtableCustomRenderComponent);
    setVtableField("17TextEditComponent", out.vtableTextEditComponent);
    setVtableField("15SliderComponent", out.vtableSliderComponent);
    setVtableField("19ScrollViewComponent", out.vtableScrollViewComponent);

    // Wave 2B RTTI targets (strict Itanium sub-vtable resolution, non-fatal so Wave 1/2A stay operational)
    constexpr std::array<char const*, 26> kWave2bRttiTargets = {
        "6Packet",
        "10TextPacket",
        "20CommandRequestPacket",
        "23ClientCacheStatusPacket",
        "20ReadOnlyBinaryStream",
        "12BinaryStream",
        "19ClientNetworkSystem",
        "13NetworkSystem",
        "20LoopbackPacketSender",
        "18BatchedNetworkPeer",
        "11NetworkPeer",
        "22ItemStackRequestPacket",
        "23ItemStackResponsePacket",
        "26InventoryTransactionPacket",
        "31PacketHandlerDispatcherInstanceI23ItemStackResponsePacketLb0EE",
        "16NetEventCallback",
        "20ClientNetworkHandler",
        "26LegacyClientNetworkHandler",
        "17PlayerUIContainer",
        "21ContainerManagerModel",
        "24HudContainerManagerModel",
        "9Inventory",
        "9Container",
        "13ItemStackBase",
        "9ItemStack",
        "4Item",
    };
    std::unordered_map<std::string, std::vector<VtableCandidate>> subvtables;
    for (char const* name : kWave2bRttiTargets) {
        auto allSv = img.resolveSubVtablesStrict(name);
        std::vector<VtableCandidate> prim;
        for (auto const& sv : allSv) {
            if (sv.offToTop == 0) prim.push_back(sv);
        }
        if (prim.size() != 1u) {
            addErr(std::string("RTTI ") + name + ": expected 1 primary vtable, got " + std::to_string(prim.size()));
            continue;
        }
        vtables.emplace(name, std::move(prim[0]));
        subvtables.emplace(name, std::move(allSv));
    }

    setVtableField("6Packet", out.vtablePacket);
    setVtableField("10TextPacket", out.vtableTextPacket);
    setVtableField("20CommandRequestPacket", out.vtableCommandRequestPacket);
    setVtableField("23ClientCacheStatusPacket", out.vtableClientCacheStatusPacket);
    setVtableField("20ReadOnlyBinaryStream", out.vtableReadOnlyBinaryStream);
    setVtableField("12BinaryStream", out.vtableBinaryStream);
    setVtableField("19ClientNetworkSystem", out.vtableClientNetworkSystem);
    setVtableField("13NetworkSystem", out.vtableNetworkSystem);
    setVtableField("20LoopbackPacketSender", out.vtableLoopbackPacketSender);
    setVtableField("18BatchedNetworkPeer", out.vtableBatchedNetworkPeer);
    setVtableField("11NetworkPeer", out.vtableNetworkPeer);
    setVtableField("22ItemStackRequestPacket", out.vtableItemStackRequestPacket);
    setVtableField("23ItemStackResponsePacket", out.vtableItemStackResponsePacket);
    setVtableField("26InventoryTransactionPacket", out.vtableInventoryTransactionPacket);
    setVtableField("20ClientNetworkHandler", out.vtableClientNetworkHandler);
    setVtableField("26LegacyClientNetworkHandler", out.vtableLegacyClientNetworkHandler);
    setVtableField("17PlayerUIContainer", out.vtablePlayerUIContainer);
    setVtableField("21ContainerManagerModel", out.vtableContainerManagerModel);
    setVtableField("24HudContainerManagerModel", out.vtableHudContainerManagerModel);
    setVtableField("9Inventory", out.vtableInventory);
    setVtableField("9Container", out.vtableContainer);
    setVtableField("13ItemStackBase", out.vtableItemStackBase);
    setVtableField("9ItemStack", out.vtableItemStack);
    setVtableField("4Item", out.vtableItem);

    auto const& ciSlots = vtables.at("14ClientInstance").slots;
    auto const& lpSlots = vtables.at("11LocalPlayer").slots;
    auto const& plSlots = vtables.at("6Player").slots;
    auto const& acSlots = vtables.at("5Actor").slots;
    auto const& mcSlots = vtables.at("9Minecraft").slots;
    auto const& mgSlots = vtables.at("13MinecraftGame").slots;
    auto const& lvSlots = vtables.at("5Level").slots;
    auto const& ssSlots = vtables.at("10SceneStack").slots;
    uintptr_t const piVt = vtables.at("15PlayerInventory").vtable;

    std::unordered_map<uintptr_t, int> ciFnToSlot;
    ciFnToSlot.reserve(ciSlots.size());
    for (size_t i = 0; i < ciSlots.size(); ++i) {
        ciFnToSlot[ciSlots[i]] = static_cast<int>(i);
    }

    std::unordered_map<uintptr_t, int> lpFnToSlot;
    lpFnToSlot.reserve(lpSlots.size());
    for (size_t i = 0; i < lpSlots.size(); ++i) {
        if (img.isText(lpSlots[i])) lpFnToSlot[lpSlots[i]] = static_cast<int>(i);
    }

    std::unordered_map<uintptr_t, int> lvFnToSlot;
    lvFnToSlot.reserve(lvSlots.size());
    for (size_t i = 0; i < lvSlots.size(); ++i) {
        lvFnToSlot[lvSlots[i]] = static_cast<int>(i);
    }

    // =========================================================================
    // Pre-collect ALL rodata/relro targets for ONE single batch ADRP+ADD scan
    // =========================================================================
    auto const hitsAsync    = img.findRodataCstrExact("requestLeaveGameAsync");
    auto const hitsLeave    = img.findRodataCstrExact("virtual void ClientInstance::requestLeaveGame(bool, bool)");
    auto const hitsPtr      = img.findRodataCstrExact("textures/ui/pointer");
    auto const hitsPs       = img.findRodataCstrExact("pause_screen");
    auto const hitsPsTail   = img.findRodataCstrTail("pause_screen");
    auto const hitsGfxVd    = img.findRodataCstrTail("gfx_viewdistance");
    auto const hitsRtVd     = img.findRodataCstrTail("raytracing_viewdistance");
    auto const hitsDfVd     = img.findRodataCstrTail("deferred_viewdistance");
    auto const hitsBtnSlot1 = img.findRodataCstrTail("button.slot1");
    auto const noSource     = img.findRodataCstrTail("CommandOrigin did not have a BlockSource");
    std::vector<uintptr_t> pickVts;
    std::set<uintptr_t> picks;
    for (auto const& [_, name] : img.findRodataCstrSubstr("ZN16InGamePlayScreen5_pickEfE3$_0")) {
        for (auto const& vt : img.resolvePrimaryVtable(name)) {
            pickVts.push_back(vt.vtable);
            if (vt.slots.size() > 6) collectDirectCalls(img, vt.slots[6], picks);
        }
    }

    constexpr std::array<char const*, 8> kMihTargetButtons = {
        "button.toggle_perspective",
        "button.drop",
        "button.hotbar_drop_all",
        "button.inventory",
        "button.pause",
        "button.destroy_or_attack",
        "button.build_or_interact",
        "button.block_select",
    };
    std::array<std::vector<uintptr_t>, 8> hitsMihButtons;
    for (size_t i = 0; i < kMihTargetButtons.size(); ++i) {
        hitsMihButtons[i] = img.findRodataCstrTail(kMihTargetButtons[i]);
    }

    std::vector<uintptr_t> lvLamVts;
    for (auto const& [_, s] : img.findRodataCstrSubstr("ZN5Level15isLeaveGameDone")) {
        for (auto const& c : img.resolvePrimaryVtable(s)) {
            lvLamVts.push_back(c.vtable);
        }
    }

    std::vector<uintptr_t> extVts;
    for (auto const& [_, s] : img.findRodataCstrSubstr("ZN14ClientInstance26_startExternalNetworkWorld")) {
        for (auto const& c : img.resolvePrimaryVtable(s)) {
            extVts.push_back(c.vtable);
        }
    }

    std::vector<uintptr_t> runEventsRelroBases;
    for (uintptr_t sva : img.findRodataCstrExact("void NetworkSystem::runEvents(bool)")) {
        for (uintptr_t r : img.findRelroRefs(sva)) {
            runEventsRelroBases.push_back(r);
            if (r >= img.relroRange.start + 8u) runEventsRelroBases.push_back(r - 8u);
            if (r >= img.relroRange.start + 16u) runEventsRelroBases.push_back(r - 16u);
        }
    }

    std::vector<uintptr_t> allXrefTargets;
    auto appendTargets = [&allXrefTargets](std::vector<uintptr_t> const& v) {
        allXrefTargets.insert(allXrefTargets.end(), v.begin(), v.end());
    };
    appendTargets(hitsAsync);
    appendTargets(hitsLeave);
    appendTargets(lvLamVts);
    appendTargets(extVts);
    appendTargets(hitsPtr);
    appendTargets(hitsPs);
    appendTargets(hitsPsTail);
    appendTargets(hitsGfxVd);
    appendTargets(hitsRtVd);
    appendTargets(hitsDfVd);
    appendTargets(hitsBtnSlot1);
    appendTargets(noSource);
    appendTargets(pickVts);
    for (auto const& v : hitsMihButtons) appendTargets(v);
    allXrefTargets.push_back(piVt);
    if (out.vtableAnimatePacket != 0) allXrefTargets.push_back(out.vtableAnimatePacket);
    if (out.vtableGameMode != 0) allXrefTargets.push_back(out.vtableGameMode);
    if (out.vtableTextComponent != 0) allXrefTargets.push_back(out.vtableTextComponent);
    // Wave 2B ADRP+ADD targets (batched into the same single .text scan)
    auto const hitsIsrPayload = img.findRodataCstrExact("ItemStackRequestPacketPayload");
    static constexpr char const* kIsrCerealActionNames[6] = {
        "ItemStackRequestTakeAction",
        "ItemStackRequestPlaceAction",
        "ItemStackRequestSwapAction",
        "ItemStackRequestDropAction",
        "ItemStackRequestDestroyAction",
        "ItemStackRequestConsumeAction",
    };
    std::array<std::vector<uintptr_t>, 6> hitsIsrActions;
    if (!hitsIsrPayload.empty()) {
        for (size_t i = 0; i < 6; ++i) {
            hitsIsrActions[i] = img.findRodataCstrExact(kIsrCerealActionNames[i]);
            appendTargets(hitsIsrActions[i]);
        }
    }
    appendTargets(runEventsRelroBases);
    if (out.vtableTextPacket != 0) allXrefTargets.push_back(out.vtableTextPacket);
    if (out.vtableCommandRequestPacket != 0) allXrefTargets.push_back(out.vtableCommandRequestPacket);
    if (out.vtableClientCacheStatusPacket != 0) allXrefTargets.push_back(out.vtableClientCacheStatusPacket);
    if (out.vtableBatchedNetworkPeer != 0) allXrefTargets.push_back(out.vtableBatchedNetworkPeer);
    if (out.vtableInventory != 0) allXrefTargets.push_back(out.vtableInventory);
    if (out.vtablePlayerUIContainer != 0) allXrefTargets.push_back(out.vtablePlayerUIContainer);
    if (out.vtableItem != 0) allXrefTargets.push_back(out.vtableItem);

    auto const xrefMap = img.findAdrpAddXrefsBatch(allXrefTargets, 8u);

    auto collectXrefs = [&xrefMap](std::vector<uintptr_t> const& vas) {
        std::vector<uintptr_t> pcs;
        for (uintptr_t va : vas) {
            auto it = xrefMap.find(va);
            if (it != xrefMap.end()) {
                pcs.insert(pcs.end(), it->second.begin(), it->second.end());
            }
        }
        return pcs;
    };

    auto slotsFromXrefs = [&](std::vector<uintptr_t> const& pcs, std::unordered_map<uintptr_t, int> const& fnToSlot) {
        std::set<int> slots;
        for (uintptr_t pc : pcs) {
            uintptr_t const fst = img.funcBounds(pc).first;
            auto            it  = fnToSlot.find(fst);
            if (it != fnToSlot.end()) slots.insert(it->second);
        }
        return std::vector<int>(slots.begin(), slots.end());
    };

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 2. timescale anchors
    // =========================================================================
    {
        std::vector<std::pair<int, uintptr_t>> scaleCands;
        for (size_t idx = 0; idx < mcSlots.size(); ++idx) {
            uintptr_t const fn = mcSlots[idx];
            if (!img.isText(fn)) continue;
            auto const [sz, insns, cnt] = img.getFuncInsns(fn, 40u);
            (void)sz;
            for (size_t j = 0; j < cnt; ++j) {
                auto const rd = isFmovS1_0(insns[j]);
                if (rd && *rd == 1) {
                    scaleCands.emplace_back(static_cast<int>(idx), fn);
                    break;
                }
            }
        }

        if (scaleCands.size() != 1u || scaleCands[0].first <= 0
            || static_cast<size_t>(scaleCands[0].first + 1) >= mcSlots.size()) {
            addErr("Minecraft::setSimTimeScale: expected 1 valid candidate, got " + std::to_string(scaleCands.size()));
        } else {
            int const       sScale  = scaleCands[0].first;
            uintptr_t const fnScale = scaleCands[0].second;
            out.mcSetSimTimeScaleSlot = sScale;
            out.mcSetSimTimeScaleVa   = fnScale;
            out.mcSetSimTimePauseSlot = sScale - 1;
            out.mcSetSimTimePauseVa   = mcSlots[static_cast<size_t>(sScale - 1)];
            out.mcGetSimPausedSlot    = sScale + 1;
            out.mcGetSimPausedVa      = mcSlots[static_cast<size_t>(sScale + 1)];

            // 2b) Minecraft::mSimTimer: first `ldr x?, [x0, #imm]`
            auto const [szScale, insnsScale, cntScale] = img.getFuncInsns(fnScale, 40u);
            int     simTimerReg = -1;
            int32_t simTimerOff = -1;
            for (size_t j = 0; j < cntScale; ++j) {
                auto const d = decLdrXUimm(insnsScale[j]);
                if (d && d->rn == 0) {
                    simTimerReg = d->rt;
                    simTimerOff = d->off;
                    break;
                }
            }
            if (simTimerOff < 0) {
                addErr("Minecraft::mSimTimer: no LDR X?, [X0, #imm] in setSimTimeScale");
            } else {
                out.mcSimTimerOff = simTimerOff;
            }

            // 2c) Timer::mTimeScale (non-inlined BL+B or 1.26.10.4 LTO-inlined)
            std::vector<uintptr_t> blTargets;
            std::vector<uintptr_t> bExtTargets;
            for (size_t j = 0; j < cntScale; ++j) {
                uintptr_t const pc = fnScale + j * 4u;
                auto const      br = decBBl(insnsScale[j], pc);
                if (br) {
                    if (br->isBl) {
                        blTargets.push_back(br->target);
                    } else if (!(br->target >= fnScale && br->target < fnScale + szScale)) {
                        bExtTargets.push_back(br->target);
                    }
                }
            }

            if (blTargets.size() == 1u && bExtTargets.size() == 1u) {
                uintptr_t const fnGetTs = blTargets[0];
                uintptr_t const fnSetTs = bExtTargets[0];
                out.timerInlined        = false;
                out.timerGetTimeScaleVa = fnGetTs;
                out.timerSetTimeScaleVa = fnSetTs;

                int32_t getOff = -1;
                auto const [gIns, gCnt] = img.getInsns(fnGetTs, 4u);
                if (gCnt >= 2u && gIns[1] == kInsnRet) {
                    auto const d = decLdrSUimm(gIns[0]);
                    if (d && d->rt == 0 && d->rn == 0) getOff = d->off;
                }

                int32_t setOff = -1;
                auto const [sSz, sIns, sCnt] = img.getFuncInsns(fnSetTs, 20u);
                (void)sSz;
                for (size_t j = 0; j < sCnt; ++j) {
                    auto const d = decStrSUimm(sIns[j]);
                    if (d && d->rn == 0) setOff = d->off;
                }

                if (getOff >= 0 && getOff == setOff) {
                    out.timerTimeScaleOff = getOff;
                } else {
                    addErr("Timer::mTimeScale mismatch");
                }
            } else if (blTargets.empty() && bExtTargets.empty() && simTimerReg >= 0) {
                out.timerInlined = true;
                std::set<int32_t> ldrOffs;
                std::set<int32_t> strOffs;
                for (size_t j = 0; j < cntScale; ++j) {
                    if (auto const dl = decLdrSUimm(insnsScale[j]); dl && dl->rn == simTimerReg) {
                        ldrOffs.insert(dl->off);
                    }
                    if (auto const ds = decStrSUimm(insnsScale[j]); ds && ds->rn == simTimerReg) {
                        strOffs.insert(ds->off);
                    }
                }
                std::vector<int32_t> both;
                for (int32_t o : ldrOffs) {
                    if (strOffs.count(o)) both.push_back(o);
                }
                if (both.size() == 1u) {
                    out.timerTimeScaleOff = both[0];
                    out.notes.emplace_back("Timer::getTimeScale/setTimeScale inlined into Minecraft::setSimTimeScale");
                } else {
                    addErr("Timer::mTimeScale (inlined): ambiguous offsets");
                }
            } else {
                addErr("Timer::getTimeScale/setTimeScale unexpected branch count");
            }

            // 2d) Timer::mTicksPerSecond
            uintptr_t const fnPause = out.mcSetSimTimePauseVa;
            auto const [pSz, pIns, pCnt] = img.getFuncInsns(fnPause, 80u);
            (void)pSz;
            std::vector<uintptr_t> pauseBls;
            for (size_t j = 0; j < pCnt; ++j) {
                auto const br = decBBl(pIns[j], fnPause + j * 4u);
                if (br && br->isBl) pauseBls.push_back(br->target);
            }

            int32_t tpsOff = -1;
            if (!out.timerInlined && pauseBls.size() >= 2u) {
                auto const [stSz, stIns, stCnt] = img.getFuncInsns(pauseBls[1], 40u);
                (void)stSz;
                for (size_t j = 0; j < stCnt && tpsOff < 0; ++j) {
                    auto const dl = decLdrSUimm(stIns[j]);
                    if (!dl) continue;
                    for (size_t k = j + 1u; k < std::min(stCnt, j + 5u); ++k) {
                        if (isFdivS(stIns[k])) {
                            tpsOff = dl->off;
                            break;
                        }
                    }
                }
            } else {
                for (size_t j = 0; j < pCnt && tpsOff < 0; ++j) {
                    auto const dl = decLdrSUimm(pIns[j]);
                    if (!dl) continue;
                    for (size_t k = j + 1u; k < std::min(pCnt, j + 6u); ++k) {
                        if (isFdivS(pIns[k])) {
                            tpsOff = dl->off;
                            break;
                        }
                    }
                }
            }
            if (tpsOff < 0) {
                addErr("Timer::mTicksPerSecond: could not decode");
            } else {
                out.timerTicksPerSecondOff = tpsOff;
            }
        }
    }

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 3. join anchors
    // =========================================================================
    {
        // 3a) CI::requestLeaveGameAsync
        auto const asyncSlots = slotsFromXrefs(collectXrefs(hitsAsync), ciFnToSlot);
        if (asyncSlots.size() != 1u) {
            addErr("CI::requestLeaveGameAsync: expected 1 slot, got " + std::to_string(asyncSlots.size()));
        } else {
            out.ciRequestLeaveGameAsyncSlot = asyncSlots[0];
            out.ciRequestLeaveGameAsyncVa   = ciSlots[static_cast<size_t>(asyncSlots[0])];
        }

        // 3b) CI::requestLeaveGame
        auto const leaveSlots = slotsFromXrefs(collectXrefs(hitsLeave), ciFnToSlot);
        if (leaveSlots.size() != 1u) {
            addErr("CI::requestLeaveGame: expected 1 slot, got " + std::to_string(leaveSlots.size()));
        } else {
            out.ciRequestLeaveGameSlot = leaveSlots[0];
            out.ciRequestLeaveGameVa   = ciSlots[static_cast<size_t>(leaveSlots[0])];
        }

        // 3c) Level::isLeaveGameDone -> CI::isLeaveGameDone + CI::mMinecraft
        auto const lvIlgdSlots = slotsFromXrefs(collectXrefs(lvLamVts), lvFnToSlot);
        if (lvIlgdSlots.size() != 1u) {
            addErr("Level::isLeaveGameDone: expected 1 slot, got " + std::to_string(lvIlgdSlots.size()));
        } else {
            int const     lvSlot = lvIlgdSlots[0];
            int32_t const lvVoff = lvSlot * 8;
            out.levelIsLeaveGameDoneSlot = lvSlot;

            auto dispatchesLevelIlgd = [&](auto&& self, uintptr_t fnVa, int depth) -> bool {
                auto const [sz, insns, cnt] = img.getFuncInsns(fnVa, 24u);
                if (sz > 0x50u || !insns) return false;
                bool                   hasVcall = false;
                bool                   hasRet1  = false;
                std::vector<uintptr_t> tailB;
                for (size_t j = 0; j < cnt; ++j) {
                    uint32_t const w = insns[j];
                    if (auto const dl = decLdrXUimm(w); dl && dl->off == lvVoff && j + 1u < cnt) {
                        if (auto const br = decBrBlr(insns[j + 1u]); br && !br->isBlr && br->rn == dl->rt) {
                            hasVcall = true;
                        }
                    }
                    if (isMovW0_1(w) && j + 1u < cnt && insns[j + 1u] == kInsnRet) {
                        hasRet1 = true;
                    }
                    if (auto const brDir = decBBl(w, fnVa + j * 4u);
                        brDir && !brDir->isBl && !(brDir->target >= fnVa && brDir->target < fnVa + sz)) {
                        tailB.push_back(brDir->target);
                    }
                }
                if (hasVcall && hasRet1) return true;
                if (depth > 0 && hasRet1) {
                    for (uintptr_t tgt : tailB) {
                        if (img.isText(tgt) && self(self, tgt, depth - 1)) return true;
                    }
                }
                return false;
            };

            struct IlgdCand {
                int         slot = -1;
                uintptr_t   fn   = 0;
                int32_t     mcOff = -1;
                char const* mode = "";
            };
            std::vector<IlgdCand> ilgdCands;
            for (size_t idx = 0; idx < ciSlots.size(); ++idx) {
                uintptr_t const fn = ciSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 24u);
                if (cnt < 2u || !insns) continue;
                auto const d0 = decLdrXUimm(insns[0]);
                if (!d0 || d0->rn != 0) continue;
                if (sz == 8u && d0->rt == 0) {
                    auto const br = decBBl(insns[1], fn + 4u);
                    if (br && !br->isBl && dispatchesLevelIlgd(dispatchesLevelIlgd, br->target, 1)) {
                        ilgdCands.push_back({static_cast<int>(idx), fn, d0->off, "2insn_forwarder"});
                    }
                } else if (sz <= 0x50u && dispatchesLevelIlgd(dispatchesLevelIlgd, fn, 0)) {
                    ilgdCands.push_back({static_cast<int>(idx), fn, d0->off, "inlined_forwarder"});
                }
            }
            if (ilgdCands.size() != 1u) {
                addErr("CI::isLeaveGameDone: expected 1 candidate, got " + std::to_string(ilgdCands.size()));
            } else {
                out.ciIsLeaveGameDoneSlot = ilgdCands[0].slot;
                out.ciIsLeaveGameDoneVa   = ilgdCands[0].fn;
                out.ciIsLeaveGameDoneForm = ilgdCands[0].mode;
                out.ciMinecraftOff        = ilgdCands[0].mcOff;
            }
        }

        // 3d) CI::_startExternalNetworkWorld & CI::connectToThirdPartyServer
        auto const extSlots = slotsFromXrefs(collectXrefs(extVts), ciFnToSlot);
        if (extSlots.size() != 1u) {
            addErr("CI::_startExternalNetworkWorld: expected 1 slot, got " + std::to_string(extSlots.size()));
        } else {
            int const     sExt    = extSlots[0];
            int32_t const extVoff = sExt * 8;
            out.ciStartExternalNetWorldSlot = sExt;
            out.ciStartExternalNetWorldVa   = ciSlots[static_cast<size_t>(sExt)];

            std::vector<std::pair<int, uintptr_t>> c3pCands;
            for (size_t idx = 0; idx < ciSlots.size(); ++idx) {
                uintptr_t const fn = ciSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 600u);
                (void)sz;
                bool matched = false;
                for (size_t j = 0; j < cnt && !matched; ++j) {
                    auto const dl = decLdrXUimm(insns[j]);
                    if (dl && dl->off == extVoff) {
                        for (size_t k = j + 1u; k < std::min(cnt, j + 8u); ++k) {
                            if (auto const br = decBrBlr(insns[k]); br && br->rn == dl->rt) {
                                matched = true;
                                break;
                            }
                        }
                    }
                }
                if (matched) c3pCands.emplace_back(static_cast<int>(idx), fn);
            }
            if (c3pCands.size() != 1u) {
                addErr("CI::connectToThirdPartyServer: expected 1 candidate, got " + std::to_string(c3pCands.size()));
            } else {
                out.ciConnectToThirdPartySlot = c3pCands[0].first;
                out.ciConnectToThirdPartyVa   = c3pCands[0].second;
            }
        }
    }

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 4. world & slot anchors (+ optional Minecraft::update from CI::update)
    // =========================================================================
    {
        // 4a) CI::update via "textures/ui/pointer"
        auto const updSlots = slotsFromXrefs(collectXrefs(hitsPtr), ciFnToSlot);
        if (updSlots.size() != 1u) {
            addErr("CI::update: expected 1 slot, got " + std::to_string(updSlots.size()));
        } else {
            out.ciUpdateSlot = updSlots[0];
            out.ciUpdateVa   = ciSlots[static_cast<size_t>(updSlots[0])];

            // Optional Minecraft::update
            if (out.ciMinecraftOff >= 0 && !mcSlots.empty()) {
                uintptr_t mcMin = UINTPTR_MAX;
                uintptr_t mcMax = 0;
                for (uintptr_t fn : mcSlots) {
                    if (img.isText(fn)) {
                        mcMin = std::min(mcMin, fn);
                        mcMax = std::max(mcMax, fn);
                    }
                }
                if (mcMin <= mcMax) {
                    uintptr_t const mcLo = (mcMin > 0x20000u) ? (mcMin - 0x20000u) : 0u;
                    uintptr_t const mcHi = mcMax + 0x20000u;
                    auto const [uSz, uIns, uCnt] = img.getFuncInsns(out.ciUpdateVa, 2048u);
                    (void)uSz;
                    std::set<uintptr_t> mcUpdCands;
                    for (size_t j = 0; j < uCnt; ++j) {
                        auto const br = decBBl(uIns[j], out.ciUpdateVa + j * 4u);
                        if (br && br->isBl && br->target >= mcLo && br->target <= mcHi) {
                            bool         loadedMc = false;
                            size_t const kStart   = (j >= 4u) ? (j - 4u) : 0u;
                            for (size_t k = kStart; k < j; ++k) {
                                auto const dl = decLdrXUimm(uIns[k]);
                                if (dl && dl->rt == 0 && dl->off == out.ciMinecraftOff) {
                                    loadedMc = true;
                                    break;
                                }
                            }
                            if (loadedMc) {
                                auto const [tst, ten] = img.funcBounds(br->target);
                                if (ten > tst && (ten - tst) >= 0x400u) {
                                    mcUpdCands.insert(br->target);
                                }
                            }
                        }
                    }
                    if (mcUpdCands.size() == 1u) {
                        out.mcUpdateVa = *mcUpdCands.begin();
                    } else {
                        out.notes.push_back(
                            "Minecraft::update: expected 1 candidate, got " + std::to_string(mcUpdCands.size())
                        );
                    }
                }
            }
        }

        // Optional world fields do not gate the existing ClientInstance snapshot.
        for (auto pc : collectXrefs(pickVts)) picks.insert(img.funcBounds(pc).first);
        resolveBlockSource(img, out, picks, collectXrefs(noSource));
        resolveLevelTick(img, out, lvSlots);
        resolveHitResult(img, out);

        // 4b) CI::getLocalPlayer via FP11LocalPlayerv lambda slot 6
        std::set<int> lpLamSlots;
        for (auto const& [_, s] : img.findRodataCstrSubstr("FP11LocalPlayerv")) {
            for (auto const& c : img.resolvePrimaryVtable(s)) {
                if (c.slots.size() <= 6u) continue;
                uintptr_t const fn = c.slots[6];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 128u);
                if (sz > 0x200u || !insns) continue;
                for (size_t j = 0; j + 1u < cnt; ++j) {
                    auto const dl = decLdrXUimm(insns[j]);
                    if (dl && dl->off >= 0x80 && (dl->off % 8) == 0) {
                        auto const br = decBrBlr(insns[j + 1u]);
                        if (br && br->isBlr && br->rn == dl->rt) {
                            int const slot = dl->off / 8;
                            if (slot >= 0 && static_cast<size_t>(slot) < ciSlots.size()) {
                                lpLamSlots.insert(slot);
                            }
                        }
                    }
                }
            }
        }
        if (lpLamSlots.size() != 1u) {
            addErr("CI::getLocalPlayer: expected 1 slot, got " + std::to_string(lpLamSlots.size()));
        } else {
            out.ciGetLocalPlayerSlot = *lpLamSlots.begin();
            out.ciGetLocalPlayerVa   = ciSlots[static_cast<size_t>(out.ciGetLocalPlayerSlot)];
        }

        // 4c) CI::getTopScreenName, CI::isInGame, CI::isShowingMenu via "pause_screen"
        auto const psXrefs = collectXrefs(hitsPs);
        std::set<std::pair<int, uintptr_t>> psShortSet;
        std::set<std::pair<int, uintptr_t>> psLongSet;
        for (uintptr_t pc : psXrefs) {
            auto const [fst, fen] = img.funcBounds(pc);
            auto it               = ciFnToSlot.find(fst);
            if (it != ciFnToSlot.end()) {
                if (fen > fst && (fen - fst) <= 0x20u) {
                    psShortSet.emplace(it->second, fst);
                } else {
                    psLongSet.emplace(it->second, fst);
                }
            }
        }

        auto extractBlrVoffs = [&](uintptr_t fnVa, size_t maxInsns) {
            return img.extractBlrVoffs(fnVa, maxInsns);
        };

        int32_t ssTopVoff   = -1;
        int32_t ciSsVoff    = -1;
        int32_t ssEmptyVoff = -1;

        if (psLongSet.size() == 1u) {
            auto const voffs = extractBlrVoffs(psLongSet.begin()->second, 64u);
            if (voffs.size() >= 2u) {
                ciSsVoff                       = voffs[0];
                ssTopVoff                      = voffs[1];
                out.sceneStackGetTopScreenSlot = ssTopVoff / 8;
            } else {
                addErr("pause_screen long CI caller: expected >=2 blr voffs");
            }
        } else {
            addErr("pause_screen long CI caller: expected 1, got " + std::to_string(psLongSet.size()));
        }

        if (psShortSet.size() == 1u) {
            uintptr_t const fnPsShort = psShortSet.begin()->second;
            auto const [ins4, cnt4]   = img.getInsns(fnPsShort, 4u);
            if (cnt4 == 4u) {
                auto const br = decBBl(ins4[3], fnPsShort + 12u);
                if (br && !br->isBl) {
                    auto const hvoffs = extractBlrVoffs(br->target, 64u);
                    if (hvoffs.size() >= 2u) {
                        ssEmptyVoff = hvoffs[1];
                    } else {
                        addErr("pause_screen short helper: expected >=2 blr voffs");
                    }
                } else {
                    addErr("pause_screen short CI caller: expected tail B at +12");
                }
            } else {
                addErr("pause_screen short CI caller: truncated");
            }
        } else {
            addErr("pause_screen short CI caller: expected 1, got " + std::to_string(psShortSet.size()));
        }

        // CI::getTopScreenName
        if (ssTopVoff >= 0) {
            std::vector<std::pair<int, uintptr_t>> tsnCands;
            for (size_t idx = 0; idx < ciSlots.size(); ++idx) {
                uintptr_t const fn = ciSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 100u);
                if (sz > 0x180u || !insns) continue;
                uint32_t savedX8Mask = 0;
                for (size_t j = 0; j < std::min<size_t>(14u, cnt); ++j) {
                    if (auto const mv = decMovXReg(insns[j]); mv && mv->src == 8) {
                        savedX8Mask |= (1u << mv->dst);
                    }
                }
                if (savedX8Mask == 0) continue;
                for (size_t j = 0; j < cnt; ++j) {
                    auto const dl = decLdrXUimm(insns[j]);
                    if (dl && dl->off == ssTopVoff) {
                        bool         restored = false;
                        bool         called   = false;
                        size_t const kStart   = (j >= 2u) ? (j - 2u) : 0u;
                        for (size_t k = kStart; k < std::min(cnt, j + 4u); ++k) {
                            if (auto const mv = decMovXReg(insns[k]);
                                mv && mv->dst == 8 && ((savedX8Mask & (1u << mv->src)) != 0)) {
                                restored = true;
                            }
                            if (auto const br = decBrBlr(insns[k]); br && br->isBlr && br->rn == dl->rt) {
                                called = true;
                            }
                        }
                        if (restored && called) {
                            tsnCands.emplace_back(static_cast<int>(idx), fn);
                            break;
                        }
                    }
                }
            }
            if (tsnCands.size() != 1u) {
                addErr("CI::getTopScreenName: expected 1 candidate, got " + std::to_string(tsnCands.size()));
            } else {
                out.ciGetTopScreenNameSlot = tsnCands[0].first;
                out.ciGetTopScreenNameVa   = tsnCands[0].second;
            }
        }

        // CI::isInGame & CI::isShowingMenu
        if (ciSsVoff >= 0 && ssEmptyVoff >= 0) {
            struct InGameCand {
                int       igSlot   = -1;
                uintptr_t igFn     = 0;
                int       menuSlot = -1;
            };
            std::vector<InGameCand> igCands;
            for (size_t idx = 0; idx < ciSlots.size(); ++idx) {
                uintptr_t const fn = ciSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 140u);
                if (sz < 0x80u || sz > 0x280u || !insns) continue;
                auto const voffs = extractBlrVoffs(fn, 96u);
                if (voffs.size() < 3u || voffs[0] != ciSsVoff || voffs[1] != ssEmptyVoff) continue;
                size_t const lim = std::min<size_t>(96u, cnt);
                for (size_t j = 0; j < lim; ++j) {
                    auto const dl = decLdrXUimm(insns[j]);
                    if (dl && dl->off > 0 && (dl->off % 8) == 0) {
                        for (size_t k = j + 1u; k + 1u < cnt && k < j + 4u; ++k) {
                            auto const br = decBrBlr(insns[k]);
                            if (br && br->isBlr && br->rn == dl->rt) {
                                auto const eor = isEorWImm1(insns[k + 1u]);
                                if (eor && eor->src == 0) {
                                    igCands.push_back({static_cast<int>(idx), fn, dl->off / 8});
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            if (igCands.size() != 1u || igCands[0].menuSlot < 0
                || static_cast<size_t>(igCands[0].menuSlot) >= ciSlots.size()) {
                addErr("CI::isInGame/isShowingMenu: expected 1 candidate, got " + std::to_string(igCands.size()));
            } else {
                out.ciIsInGameSlot      = igCands[0].igSlot;
                out.ciIsInGameVa        = igCands[0].igFn;
                out.ciIsShowingMenuSlot = igCands[0].menuSlot;
                out.ciIsShowingMenuVa   = ciSlots[static_cast<size_t>(igCands[0].menuSlot)];
            }
        }

        // 4d) CI::getCurrentInputMode & CI::getInput
        {
            std::vector<std::pair<int, int>> gimCands;
            for (size_t idx = 0; idx < ciSlots.size(); ++idx) {
                uintptr_t const fn = ciSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 12u);
                if (sz > 0x30u || cnt < 8u || !insns) continue;
                int32_t voff    = -1;
                bool    hasCmp3 = false;
                for (size_t j = 0; j < cnt; ++j) {
                    if (auto const dl = decLdrXUimm(insns[j]);
                        dl && dl->off > 0 && (dl->off % 8) == 0 && j + 1u < cnt) {
                        if (auto const br = decBrBlr(insns[j + 1u]); br && br->isBlr && br->rn == dl->rt) {
                            voff = dl->off;
                        }
                    }
                    if (auto const cmp = decCmpWImm(insns[j]); cmp && cmp->first == 0 && cmp->second == 3u) {
                        hasCmp3 = true;
                    }
                }
                if (voff >= 0 && hasCmp3) {
                    gimCands.emplace_back(static_cast<int>(idx), voff / 8);
                }
            }
            if (gimCands.size() != 1u || gimCands[0].second < 0
                || static_cast<size_t>(gimCands[0].second) >= ciSlots.size()) {
                addErr("CI::getCurrentInputMode: expected 1 candidate, got " + std::to_string(gimCands.size()));
            } else {
                int const       sGim  = gimCands[0].second;
                uintptr_t const fnGim = ciSlots[static_cast<size_t>(sGim)];
                out.ciGetCurrentInputModeSlot = sGim;
                out.ciGetCurrentInputModeVa   = fnGim;
                auto const [mSz, mIns, mCnt]  = img.getFuncInsns(fnGim, 16u);
                (void)mSz;
                int sGi = -1;
                for (size_t j = 0; j + 1u < mCnt; ++j) {
                    auto const dl = decLdrXUimm(mIns[j]);
                    if (dl && dl->off > 0 && (dl->off % 8) == 0) {
                        auto const br = decBrBlr(mIns[j + 1u]);
                        if (br && br->isBlr && br->rn == dl->rt) {
                            sGi = dl->off / 8;
                            break;
                        }
                    }
                }
                if (sGi < 0 || static_cast<size_t>(sGi) >= ciSlots.size()) {
                    addErr("CI::getInput: no vcall inside CI::getCurrentInputMode");
                } else {
                    out.ciGetInputSlot = sGi;
                    out.ciGetInputVa   = ciSlots[static_cast<size_t>(sGi)];
                }
            }
        }

        // 4e) CI::mMinecraftGame & MG::getMouseGrabbed / mMouseGrabbed
        {
            std::unordered_map<int32_t, int> fwdCounts;
            for (uintptr_t fn : ciSlots) {
                if (!img.isText(fn)) continue;
                auto const [ins4, cnt4] = img.getInsns(fn, 4u);
                if (cnt4 != 4u) continue;
                auto const d0 = decLdrXUimm(ins4[0]);
                auto const d1 = decLdrXUimm(ins4[1]);
                auto const d2 = decLdrXUimm(ins4[2]);
                auto const b3 = decBrBlr(ins4[3]);
                if (d0 && d0->rt == 0 && d0->rn == 0 && d1 && d1->rn == 0 && d1->off == 0 && d2 && b3 && !b3->isBlr
                    && b3->rn == d2->rt) {
                    ++fwdCounts[d0->off];
                }
            }
            int32_t bestOff   = -1;
            int     bestCount = 0;
            for (auto const& [off, cnt] : fwdCounts) {
                if (cnt > bestCount) {
                    bestCount = cnt;
                    bestOff   = off;
                }
            }
            if (bestOff < 0 || bestCount < 10) {
                addErr("CI::mMinecraftGame: insufficient 4-insn forwarders");
            } else {
                out.ciMinecraftGameOff = bestOff;
            }

            // MG::getMouseGrabbed & mMouseGrabbed
            struct ByteGetter {
                int       slot = -1;
                uintptr_t fn   = 0;
                int32_t   boff = -1;
            };
            std::vector<ByteGetter> byteGetters;
            for (size_t midx = 0; midx < mgSlots.size(); ++midx) {
                uintptr_t const mfn = mgSlots[midx];
                if (!img.isText(mfn)) continue;
                auto const [ins2, cnt2] = img.getInsns(mfn, 2u);
                if (cnt2 == 2u && ins2[1] == kInsnRet) {
                    auto const dl = decLdrbUimm(ins2[0]);
                    if (dl && dl->rt == 0 && dl->rn == 0) {
                        byteGetters.push_back({static_cast<int>(midx), mfn, dl->off});
                    }
                }
            }
            std::vector<ByteGetter> grabCands;
            for (auto const& bg : byteGetters) {
                bool hasWriter = false;
                for (uintptr_t rfn : mgSlots) {
                    if (!img.isText(rfn)) continue;
                    auto const [rsz, rins, rcnt] = img.getFuncInsns(rfn, 256u);
                    if (rsz > 0x500u || !rins) continue;
                    for (size_t j = 0; j < rcnt; ++j) {
                        if (auto const ds = decStrbUimm(rins[j]); ds && ds->off == bg.boff) {
                            hasWriter = true;
                            break;
                        }
                    }
                    if (hasWriter) break;
                }
                if (hasWriter) grabCands.push_back(bg);
            }
            if (grabCands.size() != 1u) {
                addErr("MG::getMouseGrabbed: expected 1 candidate, got " + std::to_string(grabCands.size()));
            } else {
                out.mgGetMouseGrabbedSlot = grabCands[0].slot;
                out.mgGetMouseGrabbedVa   = grabCands[0].fn;
                out.mgMouseGrabbedOff     = grabCands[0].boff;
            }
        }

        // 4f) Actor::mStateVectorComponent
        {
            std::vector<std::tuple<int, uintptr_t, int32_t>> svcCands;
            for (size_t idx = 0; idx < acSlots.size(); ++idx) {
                uintptr_t const fn = acSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [ins4, cnt4] = img.getInsns(fn, 4u);
                if (cnt4 == 4u && ins4[3] == kInsnRet) {
                    auto const d0 = decLdrXUimm(ins4[0]);
                    auto const d1 = decLdpS(ins4[1]);
                    auto const d2 = decLdrSUimm(ins4[2]);
                    if (d0 && d0->rn == 0 && d1 && d1->rt1 == 0 && d1->rt2 == 1 && d1->rn == d0->rt && d1->off == 0
                        && d2 && d2->rt == 2 && d2->rn == d0->rt && d2->off == 8) {
                        svcCands.emplace_back(static_cast<int>(idx), fn, d0->off);
                    }
                }
            }
            if (svcCands.size() != 1u) {
                addErr("Actor::mStateVectorComponent: expected 1 candidate, got " + std::to_string(svcCands.size()));
            } else {
                out.actorGetPositionSlot = std::get<0>(svcCands[0]);
                out.actorStateVectorOff  = std::get<2>(svcCands[0]);
            }
        }

        // 4g) Actor::mActorRotationComponent + Actor::getInterpolatedRotation
        {
            std::vector<std::tuple<int, uintptr_t, int32_t>> rotCands;
            for (size_t idx = 0; idx < acSlots.size(); ++idx) {
                uintptr_t const fn = acSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [ins3, cnt3] = img.getInsns(fn, 3u);
                if (cnt3 == 3u && ins3[2] == kInsnRet) {
                    auto const d0 = decLdrXUimm(ins3[0]);
                    auto const d1 = decLdrSUimm(ins3[1]);
                    if (d0 && d0->rn == 0 && d1 && d1->rt == 0 && d1->rn == d0->rt && d1->off == 4) {
                        rotCands.emplace_back(static_cast<int>(idx), fn, d0->off);
                    }
                }
            }
            if (rotCands.size() != 1u) {
                addErr("Actor::mActorRotationComponent: expected 1 candidate, got " + std::to_string(rotCands.size()));
            } else {
                int32_t const rotOff  = std::get<2>(rotCands[0]);
                out.actorGetYawLeafSlot = std::get<0>(rotCands[0]);
                out.actorRotationOff    = rotOff;

                std::vector<std::pair<int, uintptr_t>> girCands;
                for (size_t idx = 0; idx < acSlots.size(); ++idx) {
                    uintptr_t const fn = acSlots[idx];
                    if (!img.isText(fn)) continue;
                    auto const [sz, insns, cnt] = img.getFuncInsns(fn, 36u);
                    if (sz < 0x20u || sz > 0x90u || !insns) continue;
                    int  rotReg  = -1;
                    bool savesS0 = false;
                    bool has4    = false;
                    bool hasC    = false;
                    for (size_t j = 0; j < cnt; ++j) {
                        uint32_t const w = insns[j];
                        if (w == kInsnFmovS8S0) savesS0 = true;
                        if (auto const dl = decLdrXUimm(w); dl && dl->rn == 0 && dl->off == rotOff) {
                            rotReg = dl->rt;
                        } else if (rotReg >= 0) {
                            if (auto const ds = decLdrSUimm(w); ds && ds->rn == rotReg) {
                                if (ds->off == 4) has4 = true;
                                if (ds->off == 0xC) hasC = true;
                            }
                        }
                    }
                    if (rotReg >= 0 && savesS0 && has4 && hasC) {
                        girCands.emplace_back(static_cast<int>(idx), fn);
                    }
                }
                if (girCands.size() == 1u) {
                    out.actorGetInterpRotSlot = girCands[0].first;
                    out.actorGetInterpRotVa   = girCands[0].second;
                } else {
                    out.notes.push_back(
                        "Actor::getInterpolatedRotation: expected 1 candidate, got " + std::to_string(girCands.size())
                    );
                }
            }
        }

        // 4h) Player::mSupplies & PlayerInventory::mSelected
        {
            std::vector<uintptr_t> ctorXrefs;
            if (auto it = xrefMap.find(piVt); it != xrefMap.end()) {
                for (uintptr_t pc : it->second) {
                    auto const [st, en] = img.funcBounds(pc);
                    if (en > st && (en - st) > 0x500u) ctorXrefs.push_back(pc);
                }
            }
            if (ctorXrefs.size() != 1u) {
                addErr("Player::Player (PI::_ZTV xref): expected 1 ctor xref, got " + std::to_string(ctorXrefs.size()));
            } else {
                auto const [insns, cnt] = img.getInsns(ctorXrefs[0], 32u);
                int32_t mSelected = -1;
                for (size_t j = 0; j < std::min<size_t>(10u, cnt); ++j) {
                    auto const dw = decStrWUimm(insns[j]);
                    if (dw && dw->rt == 31 && dw->off >= 0x8 && dw->off <= 0x20) {
                        mSelected = dw->off;
                        break;
                    }
                }
                std::unordered_map<uint64_t, size_t> loadedX0;
                int32_t                              mSupplies = -1;
                for (size_t j = 0; j < cnt; ++j) {
                    uint32_t const w = insns[j];
                    if (auto const dl = decLdrXUimm(w); dl && dl->rt == 0 && dl->rn >= 19 && dl->off >= 0x200) {
                        uint64_t const key = (static_cast<uint64_t>(dl->rn) << 32) | static_cast<uint32_t>(dl->off);
                        loadedX0[key]      = j;
                    }
                    if (auto const ds = decStrXUimm(w); ds && ds->rt >= 19) {
                        uint64_t const key = (static_cast<uint64_t>(ds->rn) << 32) | static_cast<uint32_t>(ds->off);
                        auto           it  = loadedX0.find(key);
                        if (it != loadedX0.end() && j > it->second && (j - it->second) <= 6u) {
                            mSupplies = ds->off;
                            break;
                        }
                    }
                }
                if (mSelected < 0 || mSupplies < 0) {
                    addErr("Player::mSupplies/PI::mSelected decode failed");
                } else {
                    out.playerSuppliesOff          = mSupplies;
                    out.playerInventorySelectedOff = mSelected;
                }
            }
        }
    }

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 5. look anchors (LocalPlayer::localPlayerTurn & applyTurnDelta)
    // =========================================================================
    {
        uintptr_t lpLo = UINTPTR_MAX;
        uintptr_t lpHi = 0;
        for (size_t idx = 0; idx < lpSlots.size(); ++idx) {
            uintptr_t const fn = lpSlots[idx];
            if ((idx >= plSlots.size() || fn != plSlots[idx]) && img.isText(fn)) {
                lpLo = std::min(lpLo, fn);
                lpHi = std::max(lpHi, fn);
            }
        }

        std::vector<std::pair<uintptr_t, uintptr_t>> turnCands;
        if (lpLo <= lpHi && !img.ehStarts.empty()) {
            uintptr_t const scanLo = (lpLo > 0x4000u) ? (lpLo - 0x4000u) : 0u;
            uintptr_t const scanHi = lpHi + 0x4000u;
            auto const      it0    = std::lower_bound(img.ehStarts.begin(), img.ehStarts.end(), scanLo);
            auto const      it1    = std::upper_bound(img.ehStarts.begin(), img.ehStarts.end(), scanHi);

            for (auto it = it0; it != it1; ++it) {
                uintptr_t const fst = *it;
                uintptr_t const fen = (std::next(it) != img.ehStarts.end()) ? *std::next(it) : (fst + 0x200u);
                if (fen <= fst) continue;
                size_t const sz = static_cast<size_t>(fen - fst);
                if (sz < 0x80u || sz > 0x340u) continue;
                auto const [insns, cnt] = img.getInsns(fst, sz / 4u);
                if (!insns || cnt == 0) continue;

                bool      loadsX1    = false;
                bool      hasFmov1   = false;
                bool      hasFcmp0   = false;
                bool      hasFdiv    = false;
                int       fmulCnt    = 0;
                uintptr_t lastBlInLp = 0;
                for (size_t j = 0; j < cnt; ++j) {
                    uint32_t const w = insns[j];
                    if (j < 18u) {
                        if (auto const dl = decLdrXUimm(w); dl && dl->rn == 1 && dl->off == 0) loadsX1 = true;
                        if (auto const dp = decLdpS(w); dp && dp->rn == 1 && dp->off == 0) loadsX1 = true;
                    }
                    if (isFmovS1_0(w).has_value()) hasFmov1 = true;
                    if (isFcmpSZero(w)) hasFcmp0 = true;
                    if (isFdivS(w)) hasFdiv = true;
                    if (isFmulS(w)) ++fmulCnt;
                    if (auto const br = decBBl(w, fst + j * 4u);
                        br && br->isBl && br->target >= scanLo && br->target <= scanHi) {
                        lastBlInLp = br->target;
                    }
                }
                if (loadsX1 && hasFmov1 && hasFcmp0 && hasFdiv && fmulCnt >= 2 && lastBlInLp != 0) {
                    turnCands.emplace_back(fst, lastBlInLp);
                }
            }
        }
        if (turnCands.size() != 1u) {
            addErr("LocalPlayer::localPlayerTurn: expected 1 candidate, got " + std::to_string(turnCands.size()));
        } else {
            out.lpLocalPlayerTurnVa = turnCands[0].first;
            out.lpApplyTurnDeltaVa  = turnCands[0].second;
        }
    }

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 6. Wave 2A: settings anchors (renderDistance)
    // =========================================================================
    if (vtables.count("Options") && vtables.count("9IntOption")) {
        auto const& optSlots = vtables.at("Options").slots;
        auto const& ioSlots  = vtables.at("9IntOption").slots;

        // 6a) Decode OptionIDs for gfx_viewdistance, raytracing_viewdistance, deferred_viewdistance
        auto decodeOptId = [&](std::vector<uintptr_t> const& vas, char const* optName) -> int32_t {
            std::set<int32_t> foundIds;
            for (uintptr_t xpc : collectXrefs(vas)) {
                auto const [sub, scnt] = img.getInsns(xpc, 55u);
                if (!sub || scnt == 0) continue;
                int32_t lastW1 = -1;
                for (size_t j = 0; j < scnt; ++j) {
                    uint32_t const w = sub[j];
                    if (auto const mz = decMovzW(w); mz && mz->rd == 1 && mz->hw == 0 && mz->imm16 >= 0x10u) {
                        lastW1 = static_cast<int32_t>(mz->imm16);
                    } else if (decMovWWzr(w) == 1) {
                        lastW1 = -1;
                    }
                    if (auto const br = decBBl(w, xpc + j * 4u); br && br->isBl && lastW1 >= 0) {
                        auto const [tst, ten] = img.funcBounds(br->target);
                        if (ten > tst && (ten - tst) >= 0x40u) {
                            foundIds.insert(lastW1);
                            break;
                        }
                    }
                }
            }
            if (foundIds.size() != 1u) {
                addErr(
                    std::string("settings OptionID(") + optName + "): expected 1 id, got "
                    + std::to_string(foundIds.size())
                );
                return -1;
            }
            return *foundIds.begin();
        };

        out.optIdViewDistance           = decodeOptId(hitsGfxVd, "gfx_viewdistance");
        out.optIdRayTracingViewDistance = decodeOptId(hitsRtVd, "raytracing_viewdistance");
        out.optIdDeferredViewDistance   = decodeOptId(hitsDfVd, "deferred_viewdistance");

        // 6b) Options::get(OptionID) = slot 2
        if (optSlots.size() > 2u && img.isText(optSlots[2])) {
            out.optionsGetSlot = 2;
            out.optionsGetVa   = optSlots[2];
        } else {
            addErr("Options::get_slot[2] invalid");
        }

        // 6c) Options::getViewDistanceChunks_slot
        if (out.optIdViewDistance >= 0) {
            std::vector<std::tuple<int, uintptr_t, int>> vdCands;
            for (size_t idx = 0; idx < optSlots.size(); ++idx) {
                uintptr_t const fn = optSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 140u);
                if (sz < 0x40u || sz > 0x300u || !insns) continue;
                std::set<int32_t> imms;
                for (size_t j = 0; j < cnt; ++j) {
                    if (auto const mz = decMovzW(insns[j]); mz && mz->hw == 0) {
                        imms.insert(static_cast<int32_t>(mz->imm16));
                    }
                }
                int score = 0;
                if (imms.count(out.optIdViewDistance)) ++score;
                if (out.optIdRayTracingViewDistance >= 0 && imms.count(out.optIdRayTracingViewDistance)) ++score;
                if (out.optIdDeferredViewDistance >= 0 && imms.count(out.optIdDeferredViewDistance)) ++score;
                if (score >= 2) {
                    vdCands.emplace_back(static_cast<int>(idx), fn, score);
                }
            }
            if (vdCands.size() != 1u) {
                addErr("Options::getViewDistanceChunks: expected 1 candidate, got " + std::to_string(vdCands.size()));
            } else {
                out.optionsGetViewDistanceChunksSlot = std::get<0>(vdCands[0]);
                out.optionsGetViewDistanceChunksVa   = std::get<1>(vdCands[0]);
            }
        }

        // 6d) ClientInstance::getOptions_slot, CI::updateChunkRadius_slot, LocalPlayer::requestChunkRadius_va
        if (out.optionsGetViewDistanceChunksSlot >= 0) {
            int32_t const vdVoff = out.optionsGetViewDistanceChunksSlot * 8;
            struct UcrCand {
                int                  ucrSlot;
                uintptr_t            ucrFn;
                int                  getOptSlot;
                std::vector<int32_t> voffs;
            };
            std::vector<UcrCand> ucrCands;
            for (size_t idx = 0; idx < ciSlots.size(); ++idx) {
                uintptr_t const fn = ciSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 160u);
                (void)insns;
                (void)cnt;
                if (sz < 0x40u || sz > 0x300u) continue;
                auto voffs = img.extractBlrVoffs(fn, 160u);
                auto it    = std::find(voffs.begin(), voffs.end(), vdVoff);
                if (it == voffs.end()) continue;
                size_t const pos = static_cast<size_t>(it - voffs.begin());
                if (pos >= 1u) {
                    int const getOptSlot = voffs[pos - 1u] / 8;
                    if (getOptSlot >= 0 && static_cast<size_t>(getOptSlot) < ciSlots.size()
                        && img.isText(ciSlots[static_cast<size_t>(getOptSlot)])) {
                        auto const [gosz, goins, gocnt] = img.getFuncInsns(ciSlots[static_cast<size_t>(getOptSlot)], 16u);
                        (void)goins;
                        (void)gocnt;
                        if (gosz <= 0x40u) {
                            ucrCands.push_back(UcrCand{static_cast<int>(idx), fn, getOptSlot, std::move(voffs)});
                        }
                    }
                }
            }
            if (ucrCands.size() > 1u && out.ciGetLocalPlayerSlot >= 0) {
                int32_t const        lpVoff = out.ciGetLocalPlayerSlot * 8;
                std::vector<UcrCand> filt;
                for (auto const& c : ucrCands) {
                    if (std::find(c.voffs.begin(), c.voffs.end(), lpVoff) != c.voffs.end()) filt.push_back(c);
                }
                if (!filt.empty()) ucrCands = std::move(filt);
            }
            if (ucrCands.size() > 1u) {
                std::vector<UcrCand> filt;
                for (auto const& c : ucrCands) {
                    auto const [usz, uins, ucnt] = img.getFuncInsns(c.ucrFn, 40u);
                    bool hasExtB                 = false;
                    for (size_t j = 0; j < ucnt; ++j) {
                        auto const br = decBBl(uins[j], c.ucrFn + j * 4u);
                        if (br && !br->isBl && !(br->target >= c.ucrFn && br->target < c.ucrFn + usz)) {
                            hasExtB = true;
                            break;
                        }
                    }
                    if (hasExtB) filt.push_back(c);
                }
                if (!filt.empty()) ucrCands = std::move(filt);
            }
            if (ucrCands.size() != 1u) {
                addErr("CI::updateChunkRadius / getOptions: expected 1 candidate, got " + std::to_string(ucrCands.size()));
            } else {
                auto const& c             = ucrCands[0];
                out.ciGetOptionsSlot      = c.getOptSlot;
                out.ciGetOptionsVa        = ciSlots[static_cast<size_t>(c.getOptSlot)];
                out.ciUpdateChunkRadiusSlot = c.ucrSlot;
                out.ciUpdateChunkRadiusVa   = c.ucrFn;

                auto const [usz, uins, ucnt] = img.getFuncInsns(c.ucrFn, 160u);
                int vdInsnIdx                = -1;
                for (size_t j = 0; j < ucnt; ++j) {
                    if (auto const dl = decLdrXUimm(uins[j]); dl && dl->off == vdVoff) {
                        vdInsnIdx = static_cast<int>(j);
                        break;
                    }
                }
                if (vdInsnIdx >= 0) {
                    for (size_t j = static_cast<size_t>(vdInsnIdx) + 1u; j < ucnt; ++j) {
                        auto const br = decBBl(uins[j], c.ucrFn + j * 4u);
                        if (br && !(br->target >= c.ucrFn && br->target < c.ucrFn + usz)) {
                            auto const [tst, ten] = img.funcBounds(br->target);
                            if (ten > tst && (ten - tst) >= 0x40u) {
                                out.lpRequestChunkRadiusVa = br->target;
                                break;
                            }
                        }
                    }
                }
                if (out.lpRequestChunkRadiusVa == 0) {
                    addErr("LocalPlayer::requestChunkRadius not found inside CI::updateChunkRadius");
                }
            }
        }

        // 6e) IntOption::mValue_off, mHasClampValues_off, mValues_off, mMinMax_off, mObserver_off, notifyOptionValueChanged
        if (ioSlots.size() > 3u && img.isText(ioSlots[2]) && img.isText(ioSlots[3])) {
            uintptr_t const ioSave = ioSlots[2];
            uintptr_t const ioLoad = ioSlots[3];
            out.intOptionSaveSlot  = 2;
            out.intOptionSaveVa    = ioSave;
            out.intOptionLoadSlot  = 3;
            out.intOptionLoadVa    = ioLoad;

            auto const [lsz, loadInsns, lcnt] = img.getFuncInsns(ioLoad, 100u);
            (void)lsz;
            int32_t   mvalOff       = -1;
            int32_t   mclampOff     = -1;
            int32_t   mvalsOff      = -1;
            int32_t   minMaxOff     = -1;
            int32_t   obsOff        = -1;
            uintptr_t notifyVa      = 0;
            bool      seenFirstBl   = false;
            bool      seenMvalStore = false;

            for (size_t j = 0; j < lcnt; ++j) {
                uint32_t const  w  = loadInsns[j];
                uintptr_t const pc = ioLoad + j * 4u;
                if (auto const br = decBBl(w, pc); br && br->isBl) {
                    if (!seenFirstBl) {
                        seenFirstBl = true;
                    } else if (seenMvalStore && img.isText(br->target) && notifyVa == 0) {
                        notifyVa = br->target;
                        // Scan back 1..4 instructions for `ldr x0, [x19, #obsOff]`
                        for (size_t back = 1u; back <= 4u && j >= back; ++back) {
                            if (auto const dl = decLdrXUimm(loadInsns[j - back]);
                                dl && dl->rt == 0 && dl->rn == 19 && dl->off >= 0 && dl->off <= 0x40) {
                                obsOff = dl->off;
                                break;
                            }
                        }
                    }
                }
                if (seenFirstBl) {
                    if (mvalOff < 0) {
                        if (auto const dlw = decLdrWUimm(w); dlw && dlw->rn == 19 && dlw->off >= 0x10 && dlw->off <= 0x40) {
                            mvalOff = dlw->off;
                        }
                    } else {
                        if (auto const dsw = decStrWUimm(w); dsw && dsw->rn == 19 && dsw->off == mvalOff) {
                            seenMvalStore = true;
                        }
                        if (mclampOff < 0) {
                            if (auto const dlb = decLdrbUimm(w); dlb && dlb->rn == 19 && dlb->off > mvalOff) {
                                mclampOff = dlb->off;
                            }
                        } else if (mvalsOff < 0) {
                            if (auto const dlp = decLdpXUimm(w); dlp && dlp->rn == 19 && dlp->off > mclampOff) {
                                mvalsOff = dlp->off;
                            }
                        }
                        if (minMaxOff < 0) {
                            if (auto const dlpw = decLdpWUimm(w);
                                dlpw && dlpw->rn == 19 && dlpw->off >= 0x8 && dlpw->off < mvalOff) {
                                minMaxOff = dlpw->off;
                            }
                        }
                    }
                }
            }

            auto const [ssz, saveInsns, scnt] = img.getFuncInsns(ioSave, 30u);
            (void)ssz;
            int32_t saveMval = -1;
            for (size_t j = 0; j < scnt; ++j) {
                if (auto const dlw = decLdrWUimm(saveInsns[j]);
                    dlw && (dlw->rn == 0 || dlw->rn == 19 || dlw->rn == 20) && dlw->off >= 0x10 && dlw->off <= 0x40) {
                    saveMval = dlw->off;
                    break;
                }
            }
            if (mvalOff < 0 || saveMval != mvalOff) {
                addErr("IntOption::mValue mismatch");
            } else {
                out.intOptionValueOff = mvalOff;
            }
            if (mclampOff >= 0) out.intOptionHasClampValuesOff = mclampOff;
            else addErr("IntOption::mHasClampValues_off not found");
            if (mvalsOff >= 0) out.intOptionValuesOff = mvalsOff;
            else addErr("IntOption::mValues_off not found");
            if (minMaxOff >= 0) out.intOptionMinMaxOff = minMaxOff;
            if (obsOff >= 0) out.intOptionObserverOff = obsOff;
            else addErr("IntOption::mObserver_off not found");
            if (notifyVa != 0) out.optionNotifyValueChangedVa = notifyVa;
            else addErr("Option::notifyOptionValueChanged_va not found");
        }
    }

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 7. Wave 2A: input anchors (continuous locomotion via RawMoveInputComponent)
    // =========================================================================
    if (vtables.count("23VanillaMoveInputHandler") && vtables.count("31ClientInputUpdateSystemInternal")) {
        auto const& vmiSlots  = vtables.at("23VanillaMoveInputHandler").slots;
        auto const& ciusSlots = vtables.at("31ClientInputUpdateSystemInternal").slots;

        if (vmiSlots.size() > 2u && img.isText(vmiSlots[2])) {
            uintptr_t const vmiRegVa        = vmiSlots[2];
            out.vmiRegisterInputHandlersVa  = vmiRegVa;
            auto const [vst, ven]           = img.funcBounds(vmiRegVa);
            auto const [vins, vcnt]         = img.getInsns(vst, (ven > vst) ? static_cast<size_t>((ven - vst) / 4u) : 0u);

            // 7a) Find VMI::registerMoveInputButton helper (>= 15 calls, references relro std::function op)
            std::unordered_map<uintptr_t, int> blCounts;
            for (size_t i = 0; i < vcnt; ++i) {
                if (auto const br = decBBl(vins[i], vst + i * 4u); br && br->isBl) {
                    ++blCounts[br->target];
                }
            }
            struct RegBtnCand {
                uintptr_t fn;
                int       cnt;
                uintptr_t downOp;
            };
            std::vector<RegBtnCand> regBtnCands;
            for (auto const& [fnCand, cnt] : blCounts) {
                if (cnt < 15) continue;
                auto const hits = img.findAdrpAddTargetsInFunc(fnCand, 120u);
                for (auto const& h : hits) {
                    if (h.va >= img.relroRange.start && h.va + 0x38u <= img.relroRange.end) {
                        uintptr_t const op = static_cast<uintptr_t>(img.readRelroU64(h.va + 0x30u));
                        if (img.isText(op)) {
                            regBtnCands.push_back(RegBtnCand{fnCand, cnt, op});
                            break;
                        }
                    }
                }
            }
            if (regBtnCands.size() != 1u) {
                addErr("VMI::registerMoveInputButton: expected 1 candidate, got " + std::to_string(regBtnCands.size()));
            } else {
                uintptr_t const regBtnFn        = regBtnCands[0].fn;
                uintptr_t const downOp          = regBtnCands[0].downOp;
                out.vmiRegisterMoveInputButtonVa = regBtnFn;
                out.vmiButtonDownLambdaOpVa      = downOp;

                // Extract locomotion flag indices from VMI::registerInputHandlers
                std::array<bool, 32>                     hasPage{};
                std::array<uintptr_t, 32>                pages{};
                std::string                              lastBtn;
                int32_t                                  lastW2 = -1;
                std::unordered_map<std::string, int32_t> btnFlagMap;
                for (size_t i = 0; i < vcnt; ++i) {
                    uint32_t const  w  = vins[i];
                    uintptr_t const pc = vst + i * 4u;
                    if (auto const ap = decAdrp(w, pc)) {
                        hasPage[ap->rd] = true;
                        pages[ap->rd]   = ap->page;
                        continue;
                    }
                    if (auto const ad = decAddXUimm(w); ad && hasPage[ad->rn]) {
                        uintptr_t const va = pages[ad->rn] + ad->imm;
                        if (auto const s = img.readRodataCstr(va, 48u); s && s->rfind("button.", 0) == 0) {
                            lastBtn = *s;
                        }
                        continue;
                    }
                    if (auto const mz = decMovzW(w); mz && mz->rd == 2 && mz->hw == 0) {
                        lastW2 = static_cast<int32_t>(mz->imm16);
                        continue;
                    }
                    if (decMovWWzr(w) == 2) {
                        lastW2 = 0;
                        continue;
                    }
                    if (auto const br = decBBl(w, pc); br && br->isBl && br->target == regBtnFn) {
                        if (!lastBtn.empty() && lastW2 >= 0 && !btnFlagMap.count(lastBtn)) {
                            btnFlagMap[lastBtn] = lastW2;
                        }
                    }
                }
                auto assignFlag = [&](char const* name, int32_t& dst) {
                    auto it = btnFlagMap.find(name);
                    if (it == btnFlagMap.end()) {
                        addErr(std::string("VMI locomotion flag missing for ") + name);
                    } else {
                        dst = it->second;
                    }
                };
                assignFlag("button.up", out.moveFlagUp);
                assignFlag("button.down", out.moveFlagDown);
                assignFlag("button.left", out.moveFlagLeft);
                assignFlag("button.right", out.moveFlagRight);
                assignFlag("button.jump", out.moveFlagJump);
                assignFlag("button.sneak", out.moveFlagSneak);
                assignFlag("button.sprint", out.moveFlagSprint);

                // Decode RawMoveInputComponent EnTT hash, sizeof, mFlagValues_off, AND EnTT registry/storage offsets
                auto const [dsz, dopInsns, dcnt] = img.getFuncInsns(downOp, 120u);
                (void)dsz;
                uint32_t                  rawHash    = 0;
                int32_t                   rawSizeof  = -1;
                int32_t                   mflagsOff  = -1;
                std::array<bool, 32>      hasWimm{};
                std::array<uint32_t, 32>  wimm{};
                int                       umDest     = -1;
                int                       blrCount   = 0;
                int                       regReg     = -1;
                int                       storageReg = -1;

                for (size_t i = 0; i < dcnt; ++i) {
                    uint32_t const w = dopInsns[i];
                    if (auto const br = decBrBlr(w); br && br->isBlr) {
                        ++blrCount;
                        continue;
                    }
                    if (blrCount >= 2) {
                        // After getLocalPlayer() (2nd BLR):
                        // 1) ldr xReg, [x0, #actorEnttRegistryOff]
                        if (out.actorEnttRegistryOff < 0) {
                            if (auto const dl = decLdrXUimm(w); dl && dl->rn == 0 && dl->off >= 0x8 && dl->off <= 0x30) {
                                out.actorEnttRegistryOff = dl->off;
                                regReg                   = dl->rt;
                            }
                        }
                        // 2) ldr w?, [x0, #actorEnttEntityOff]
                        if (out.actorEnttEntityOff < 0) {
                            if (auto const dlw = decLdrWUimm(w); dlw && dlw->rn == 0 && dlw->off >= 0x8 && dlw->off <= 0x30) {
                                out.actorEnttEntityOff = dlw->off;
                            }
                        }
                        // 3) EnTT registry bucket/node vector offsets from [regReg, #off]
                        if (regReg >= 0) {
                            if (out.enttBucketsEndOff < 0) {
                                if (auto const dlw = decLdrWUimm(w);
                                    dlw && dlw->rn == regReg && dlw->off >= 0x20 && dlw->off <= 0x80) {
                                    out.enttBucketsEndOff = dlw->off;
                                }
                            }
                            if (auto const dl = decLdrXUimm(w); dl && dl->rn == regReg) {
                                if (out.enttBucketsEndOff > 0 && dl->off == out.enttBucketsEndOff - 8
                                    && out.enttBucketsBeginOff < 0) {
                                    out.enttBucketsBeginOff = dl->off;
                                } else if (out.enttBucketsEndOff > 0 && dl->off > out.enttBucketsEndOff
                                           && out.enttNodesBeginOff < 0 && dl->off <= 0xA0) {
                                    out.enttNodesBeginOff = dl->off;
                                } else if (out.enttNodesBeginOff > 0 && dl->off == out.enttNodesBeginOff + 8
                                           && out.enttNodesEndOff < 0) {
                                    out.enttNodesEndOff = dl->off;
                                }
                            }
                        }
                        // 4) Sparse set: ldp x?, x?, [storageReg, #sparsePagesOff] then ldr x?, [storageReg, #densePagesOff]
                        if (out.enttSparsePagesOff < 0 && out.enttNodesEndOff > 0) {
                            if (auto const dlp = decLdpXUimm(w);
                                dlp && dlp->rn != 31 && dlp->off >= 0x8 && dlp->off <= 0x20) {
                                out.enttSparsePagesOff = dlp->off;
                                storageReg             = dlp->rn;
                            }
                        } else if (storageReg >= 0 && out.enttDensePagesOff < 0) {
                            if (auto const dl = decLdrXUimm(w);
                                dl && dl->rn == storageReg && dl->off >= 0x30 && dl->off <= 0x80) {
                                out.enttDensePagesOff = dl->off;
                            }
                        }
                    }

                    if (auto const mz = decMovzW(w)) {
                        hasWimm[mz->rd] = true;
                        wimm[mz->rd]    = static_cast<uint32_t>(mz->imm16) << (mz->hw * 16u);
                        continue;
                    }
                    if (auto const mk = decMovkW(w); mk && hasWimm[mk->rd]) {
                        wimm[mk->rd] |= static_cast<uint32_t>(mk->imm16) << (mk->hw * 16u);
                        if (rawHash == 0 && wimm[mk->rd] > 0x100000u) {
                            rawHash = wimm[mk->rd];
                        }
                        continue;
                    }
                    if (auto const um = decUmaddl(w)) {
                        umDest = um->rd;
                        if (hasWimm[um->rm] && wimm[um->rm] >= 0x20u && wimm[um->rm] <= 0x200u) {
                            rawSizeof = static_cast<int32_t>(wimm[um->rm]);
                        } else if (hasWimm[um->rn] && wimm[um->rn] >= 0x20u && wimm[um->rn] <= 0x200u) {
                            rawSizeof = static_cast<int32_t>(wimm[um->rn]);
                        }
                        continue;
                    }
                    if (umDest >= 0 && mflagsOff < 0) {
                        if (auto const ds = decStrWUimm(w); ds && ds->rn == umDest && ds->off >= 0x4 && ds->off <= 0x40) {
                            mflagsOff = ds->off;
                            continue;
                        }
                        if (auto const ad = decAddXUimm(w);
                            ad && ad->rd == 0 && ad->rn == umDest && ad->imm >= 0x4u && ad->imm <= 0x40u) {
                            mflagsOff = static_cast<int32_t>(ad->imm);
                            continue;
                        }
                    }
                }
                if (rawHash == 0 || rawSizeof < 0 || mflagsOff < 0) {
                    addErr("RawMoveInputComponent buttonDown decode failed");
                } else {
                    out.rawMoveInputEnttHash      = rawHash;
                    out.rawMoveInputSizeof        = rawSizeof;
                    out.rawMoveInputFlagValuesOff = mflagsOff;
                }
            }

            // 7b) Decode RawMoveInputComponent::mAnalogMoveVector_off from VMI::slot[2] GOT stick callback
            std::array<bool, 32>      hasPage{};
            std::array<uintptr_t, 32> pages{};
            std::set<uintptr_t>       seenGotFns;
            struct StickCand {
                uintptr_t fn;
                int32_t   sz;
                int32_t   analogOff;
            };
            std::vector<StickCand> stickCands;
            for (size_t i = 0; i < vcnt; ++i) {
                uint32_t const  w  = vins[i];
                uintptr_t const pc = vst + i * 4u;
                if (auto const ap = decAdrp(w, pc)) {
                    hasPage[ap->rd] = true;
                    pages[ap->rd]   = ap->page;
                    continue;
                }
                if (auto const dl = decLdrXUimm(w); dl && hasPage[dl->rn]) {
                    uintptr_t const gotVa = pages[dl->rn] + static_cast<uintptr_t>(dl->off);
                    uintptr_t const fnVa  = static_cast<uintptr_t>(img.readGotU64(gotVa));
                    if (img.isText(fnVa) && seenGotFns.insert(fnVa).second) {
                        auto const [ssz, sins, scnt] = img.getFuncInsns(fnVa, 120u);
                        (void)ssz;
                        bool                     seenUm    = false;
                        int32_t                  stSizeof  = -1;
                        int32_t                  analogOff = -1;
                        std::array<bool, 32>     hasW{};
                        std::array<int32_t, 32>  wval{};
                        for (size_t j = 0; j < scnt; ++j) {
                            uint32_t const sw = sins[j];
                            if (auto const mz = decMovzW(sw); mz && mz->hw == 0) {
                                hasW[mz->rd] = true;
                                wval[mz->rd] = static_cast<int32_t>(mz->imm16);
                            }
                            if (auto const um = decUmaddl(sw)) {
                                seenUm = true;
                                if (hasW[um->rm]) stSizeof = wval[um->rm];
                            }
                            if (seenUm) {
                                if (auto const stp = decStpS(sw); stp && stp->rn == 8) {
                                    analogOff = stp->off;
                                    break;
                                }
                            }
                        }
                        if (analogOff >= 0) {
                            stickCands.push_back(StickCand{fnVa, stSizeof, analogOff});
                        }
                    }
                }
            }
            if (stickCands.size() != 1u) {
                addErr("RawMoveInputComponent stick callback: expected 1 candidate, got " + std::to_string(stickCands.size()));
            } else {
                out.vmiStickCallbackVa              = stickCands[0].fn;
                out.rawMoveInputAnalogMoveVectorOff = stickCands[0].analogOff;
                if (out.rawMoveInputSizeof > 0 && stickCands[0].sz != out.rawMoveInputSizeof) {
                    addErr("RawMoveInputComponent sizeof mismatch between button and stick");
                }
            }
        }

        // 7c) ClientInputUpdateSystemInternal::slot[6] (tick) + RawMoveInputComponent EnTT storage getter BL
        if (ciusSlots.size() > 6u && img.isText(ciusSlots[6])) {
            uintptr_t const ciusTickVa = ciusSlots[6];
            out.ciusTickSlot           = 6;
            out.ciusTickVa             = ciusTickVa;
            if (out.rawMoveInputEnttHash != 0) {
                uint16_t const wantLo = static_cast<uint16_t>(out.rawMoveInputEnttHash & 0xFFFFu);
                uint16_t const wantHi = static_cast<uint16_t>((out.rawMoveInputEnttHash >> 16) & 0xFFFFu);
                auto const [tsz, tins, tcnt] = img.getFuncInsns(ciusTickVa, 4000u);
                (void)tsz;
                std::set<uintptr_t> storageBls;
                for (size_t i = 0; i < tcnt; ++i) {
                    if (auto const mz = decMovzW(tins[i]); mz && mz->rd == 1 && mz->hw == 0 && mz->imm16 == wantLo) {
                        bool         hasHi = false;
                        size_t const kEnd  = std::min(tcnt, i + 6u);
                        for (size_t k = i + 1u; k < kEnd; ++k) {
                            if (auto const mk = decMovkW(tins[k]);
                                mk && mk->rd == 1 && mk->hw == 1 && mk->imm16 == wantHi) {
                                hasHi = true;
                            }
                            if (hasHi) {
                                if (auto const br = decBBl(tins[k], ciusTickVa + k * 4u); br && br->isBl) {
                                    storageBls.insert(br->target);
                                    break;
                                }
                            }
                        }
                    }
                }
                if (storageBls.size() != 1u) {
                    addErr(
                        "CIUS::tick RawMoveInputComponent storage getter: expected 1, got "
                        + std::to_string(storageBls.size())
                    );
                } else {
                    out.ciusGetRawMoveInputStorageVa = *storageBls.begin();
                }
            }
        }
    }

    // =========================================================================
    // Pre-collect ALL targets for ONE single batch BL-caller scan (Wave 2A 8a/8b/9g)
    // =========================================================================
    std::set<uintptr_t>    apFuncs;
    uintptr_t              gmCtorCand = 0;
    std::set<uintptr_t>    tcCtors;
    std::vector<uintptr_t> allBlTargets;

    if (out.vtableAnimatePacket != 0) {
        if (auto it = xrefMap.find(out.vtableAnimatePacket); it != xrefMap.end()) {
            for (uintptr_t x : it->second) {
                uintptr_t const fst = img.funcBounds(x).first;
                apFuncs.insert(fst);
                auto const [st, en] = img.funcBounds(fst);
                if (en > st && (en - st) <= 0x200u) allBlTargets.push_back(fst);
            }
        }
    }

    if (vtables.count("8GameMode") && vtables.count("12SurvivalMode")) {
        auto const& gmSlots = vtables.at("8GameMode").slots;
        auto const& smSlots = vtables.at("12SurvivalMode").slots;
        std::set<uintptr_t> gmSmVfuncs(gmSlots.begin(), gmSlots.end());
        gmSmVfuncs.insert(smSlots.begin(), smSlots.end());
        std::set<uintptr_t> gmCtors;
        if (auto it = xrefMap.find(out.vtableGameMode); it != xrefMap.end()) {
            for (uintptr_t x : it->second) {
                auto const [stFn, enFn] = img.funcBounds(x);
                if (!gmSmVfuncs.count(stFn) && enFn > stFn && (enFn - stFn) <= 0x300u) {
                    gmCtors.insert(stFn);
                }
            }
        }
        if (gmCtors.size() != 1u) {
            addErr("GameMode::GameMode ctor: expected 1, got " + std::to_string(gmCtors.size()));
        } else {
            gmCtorCand   = *gmCtors.begin();
            out.gmCtorVa = gmCtorCand;
            allBlTargets.push_back(gmCtorCand);
        }
    }

    if (vtables.count("13TextComponent")) {
        auto const&         tcSlots = vtables.at("13TextComponent").slots;
        std::set<uintptr_t> tcSlotSet(tcSlots.begin(), tcSlots.end());
        if (auto it = xrefMap.find(out.vtableTextComponent); it != xrefMap.end()) {
            for (uintptr_t x : it->second) {
                uintptr_t const fst = img.funcBounds(x).first;
                if (!tcSlotSet.count(fst)) {
                    tcCtors.insert(fst);
                    allBlTargets.push_back(fst);
                }
            }
        }
    }

    // Wave 2B BL-caller targets (batched into the same single .text scan)
    auto collectXrefFuncs = [&](uintptr_t vtVa) {
        std::set<uintptr_t> fns;
        if (vtVa != 0) {
            if (auto it = xrefMap.find(vtVa); it != xrefMap.end()) {
                for (uintptr_t pc : it->second) {
                    uintptr_t const fst = img.funcBounds(pc).first;
                    if (img.isText(fst)) fns.insert(fst);
                }
            }
        }
        return fns;
    };
    auto const w2bTextFns = collectXrefFuncs(out.vtableTextPacket);
    auto const w2bCmdFns  = collectXrefFuncs(out.vtableCommandRequestPacket);
    auto const w2bCcFns   = collectXrefFuncs(out.vtableClientCacheStatusPacket);
    auto const w2bBnpFns  = collectXrefFuncs(out.vtableBatchedNetworkPeer);
    auto const w2bPuiFns  = collectXrefFuncs(out.vtablePlayerUIContainer);
    for (uintptr_t fn : w2bTextFns) allBlTargets.push_back(fn);
    for (uintptr_t fn : w2bCmdFns) allBlTargets.push_back(fn);
    for (uintptr_t fn : w2bCcFns) allBlTargets.push_back(fn);
    for (uintptr_t fn : w2bBnpFns) allBlTargets.push_back(fn);
    for (uintptr_t fn : w2bPuiFns) allBlTargets.push_back(fn);

    auto const blCallerMap = img.findBlCallersBatch(allBlTargets);

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 8. Wave 2A: action & button anchors + PlayerInventory::selectSlot
    // =========================================================================
    {
        // 8a) LocalPlayer::swing via 13AnimatePacket vtable xref (0-hop or 1-hop helper BL)
        if (out.vtableAnimatePacket != 0) {
            std::set<uintptr_t> candFuncs = apFuncs;
            for (uintptr_t fn : apFuncs) {
                if (auto it = blCallerMap.find(fn); it != blCallerMap.end()) {
                    for (uintptr_t c : it->second) {
                        candFuncs.insert(img.funcBounds(c).first);
                    }
                }
            }
            std::set<int> swingSlots;
            for (uintptr_t fn : candFuncs) {
                auto it = lpFnToSlot.find(fn);
                if (it != lpFnToSlot.end()) {
                    size_t const slot = static_cast<size_t>(it->second);
                    if (slot < acSlots.size() && slot < plSlots.size() && lpSlots[slot] != plSlots[slot]) {
                        swingSlots.insert(it->second);
                    }
                }
            }
            if (swingSlots.size() != 1u) {
                addErr("LocalPlayer::swing: expected 1 slot, got " + std::to_string(swingSlots.size()));
            } else {
                out.lpSwingSlot = *swingSlots.begin();
                out.lpSwingVa   = lpSlots[static_cast<size_t>(out.lpSwingSlot)];
            }
        }

        // 8b) Player::mGameMode_off via GameMode::GameMode ctor callers
        if (gmCtorCand != 0) {
            std::set<int32_t> gmOffs;
            if (auto it = blCallerMap.find(gmCtorCand); it != blCallerMap.end()) {
                for (uintptr_t c : it->second) {
                    auto const [stFn, enFn] = img.funcBounds(c);
                    if (enFn > stFn && (enFn - stFn) > 0x200u) {
                        auto const [sub, scnt] = img.getInsns(c, 50u);
                        for (size_t j = 0; j < scnt; ++j) {
                            if (auto const ds = decStrXUimm(sub[j]);
                                ds && (ds->rn == 19 || ds->rn == 20) && ds->off >= 0x800 && ds->off <= 0x1200) {
                                gmOffs.insert(ds->off);
                            }
                        }
                    }
                }
            }
            if (gmOffs.size() != 1u) {
                addErr("Player::mGameMode_off: expected 1 offset, got " + std::to_string(gmOffs.size()));
            } else {
                out.playerGameModeOff = *gmOffs.begin();
            }
        }

        // 8c) GameMode & SurvivalMode vtable structural verification
        if (vtables.count("8GameMode") && vtables.count("12SurvivalMode")) {
            auto const& gmSlots = vtables.at("8GameMode").slots;
            auto const& smSlots = vtables.at("12SurvivalMode").slots;
            if (gmSlots.size() != smSlots.size()) {
                addErr("GameMode vs SurvivalMode slot count mismatch");
            } else {
                std::vector<int> overSlots;
                std::vector<int> sameSlots;
                for (size_t i = 0; i < gmSlots.size(); ++i) {
                    if (gmSlots[i] != smSlots[i]) overSlots.push_back(static_cast<int>(i));
                    else sameSlots.push_back(static_cast<int>(i));
                }

                std::vector<std::pair<int, int>> sbbCands;
                for (int i : overSlots) {
                    auto const [sz, insns, cnt] = img.getFuncInsns(gmSlots[static_cast<size_t>(i)], 10u);
                    if (sz <= 0x20u && insns) {
                        bool hasStrWzr = false;
                        int  tailSlot  = -1;
                        for (size_t j = 0; j < cnt; ++j) {
                            uint32_t const w = insns[j];
                            if (auto const dsw = decStrWUimm(w); dsw && dsw->rt == 31 && dsw->rn == 0) {
                                hasStrWzr = true;
                            }
                            if (auto const dl = decLdrXUimm(w);
                                dl && dl->off > 0 && (dl->off % 8) == 0 && j + 1u < cnt) {
                                if (auto const b = decBrBlr(insns[j + 1u]); b && !b->isBlr && b->rn == dl->rt) {
                                    tailSlot = dl->off / 8;
                                }
                            }
                        }
                        if (hasStrWzr && tailSlot >= 0) sbbCands.emplace_back(i, tailSlot);
                    }
                }

                std::vector<int> gprCands;
                for (int i : sameSlots) {
                    auto const [sz, insns, cnt] = img.getFuncInsns(gmSlots[static_cast<size_t>(i)], 20u);
                    (void)sz;
                    std::set<uint32_t> cmps;
                    for (size_t j = 0; j < cnt; ++j) {
                        if (auto const cm = decCmpWImm(insns[j])) cmps.insert(cm->second);
                    }
                    if (cmps.count(1u) && cmps.count(3u)) gprCands.push_back(i);
                }

                std::vector<int> atkCands;
                for (int i : overSlots) {
                    uintptr_t const fn          = gmSlots[static_cast<size_t>(i)];
                    auto const [sz, insns, cnt] = img.getFuncInsns(fn, 4u);
                    if (sz <= 0x10u && insns) {
                        bool hasW2_1 = false;
                        bool hasB    = false;
                        for (size_t j = 0; j < cnt; ++j) {
                            if (auto const mz = decMovzW(insns[j]); mz && mz->rd == 2 && mz->imm16 == 1 && mz->hw == 0) {
                                hasW2_1 = true;
                            }
                            if (auto const br = decBBl(insns[j], fn + j * 4u); br && !br->isBl) {
                                hasB = true;
                            }
                        }
                        if (hasW2_1 && hasB) atkCands.push_back(i);
                    }
                }

                std::vector<int> uioCands;
                if (gprCands.size() == 1u && atkCands.size() == 1u) {
                    int    bestI  = -1;
                    size_t bestSz = 0;
                    for (int i : overSlots) {
                        if (i > gprCands[0] + 1 && i < atkCands[0] - 1) {
                            auto const [st, en] = img.funcBounds(gmSlots[static_cast<size_t>(i)]);
                            size_t const fsz    = (en > st) ? static_cast<size_t>(en - st) : 0u;
                            if (fsz > bestSz) {
                                bestSz = fsz;
                                bestI  = i;
                            }
                        }
                    }
                    if (bestI >= 0 && bestSz >= 0x600u) uioCands.push_back(bestI);
                }

                if (sbbCands.size() != 1u || gprCands.size() != 1u || uioCands.size() != 1u || atkCands.size() != 1u) {
                    addErr("GameMode structural check failed");
                } else {
                    int const sSbb               = sbbCands[0].first;
                    int const sBb                = sbbCands[0].second;
                    int const sGpr               = gprCands[0];
                    int const sUio               = uioCands[0];
                    int const sAtk               = atkCands[0];
                    out.gmStartDestroyBlockSlot    = sSbb - 4;
                    out.gmDestroyBlockSlot         = sSbb - 3;
                    out.gmContinueDestroyBlockSlot = sSbb - 2;
                    out.gmStopDestroyBlockSlot     = sSbb - 1;
                    out.gmStartBuildBlockSlot      = sSbb;
                    out.gmBuildBlockSlot           = sBb;
                    out.gmContinueBuildBlockSlot   = sBb + 1;
                    out.gmStopBuildBlockSlot       = sBb + 2;
                    out.gmTickSlot                 = sGpr - 1;
                    out.gmGetPickRangeSlot         = sGpr;
                    out.gmUseItemSlot              = sGpr + 1;
                    out.gmUseItemOnSlot            = sUio;
                    out.gmInteractSlot             = sAtk - 1;
                    out.gmAttackSlot               = sAtk;
                    out.gmReleaseUsingItemSlot     = sAtk + 1;
                }
            }
        }

        // 8d) MinecraftInputHandler::slot[3] (_registerInputHandlers) + button callbacks + PlayerInventory::selectSlot
        if (vtables.count("21MinecraftInputHandler")) {
            auto const& mihSlots = vtables.at("21MinecraftInputHandler").slots;
            if (mihSlots.size() > 3u && img.isText(mihSlots[3])) {
                uintptr_t const mihReg            = mihSlots[3];
                out.mihRegisterInputHandlersSlot  = 3;
                out.mihRegisterInputHandlersVa    = mihReg;
                auto const [mst, men]             = img.funcBounds(mihReg);
                auto const [mins, mcnt]           = img.getInsns(mst, (men > mst) ? static_cast<size_t>((men - mst) / 4u) : 0u);

                std::unordered_map<uintptr_t, int> regDownBls;
                auto extractButtonOps = [&](std::vector<uintptr_t> const& strVas) -> std::vector<uintptr_t> {
                    std::vector<uintptr_t> ops;
                    std::vector<uintptr_t> xrefs;
                    for (uintptr_t pc : collectXrefs(strVas)) {
                        if (pc >= mst && pc < men) xrefs.push_back(pc);
                    }
                    std::sort(xrefs.begin(), xrefs.end());
                    for (uintptr_t xpc : xrefs) {
                        auto const [sub, scnt] = img.getInsns(xpc, 40u);
                        std::array<bool, 32>      hp{};
                        std::array<uintptr_t, 32> pg{};
                        uintptr_t                 foundOp = 0;
                        for (size_t j = 0; j < scnt; ++j) {
                            uint32_t const  w  = sub[j];
                            uintptr_t const pc = xpc + j * 4u;
                            if (auto const ap = decAdrp(w, pc)) {
                                hp[ap->rd] = true;
                                pg[ap->rd] = ap->page;
                                continue;
                            }
                            if (auto const ad = decAddXUimm(w); ad && hp[ad->rn]) {
                                uintptr_t const va = pg[ad->rn] + ad->imm;
                                if (va >= img.relroRange.start && va + 0x38u <= img.relroRange.end) {
                                    uintptr_t const op = static_cast<uintptr_t>(img.readRelroU64(va + 0x30u));
                                    if (img.isText(op)) foundOp = op;
                                }
                            }
                            if (auto const br = decBBl(w, pc); br && br->isBl && foundOp != 0) {
                                ops.push_back(foundOp);
                                ++regDownBls[br->target];
                                break;
                            }
                        }
                    }
                    return ops;
                };

                for (size_t i = 0; i < kMihTargetButtons.size(); ++i) {
                    auto const ops = extractButtonOps(hitsMihButtons[i]);
                    if (ops.empty()) {
                        addErr(std::string("MIH button callback not found for ") + kMihTargetButtons[i]);
                        continue;
                    }
                    switch (i) {
                    case 0: out.mihBtnTogglePerspectiveVa = ops[0]; break;
                    case 1: out.mihBtnDropVa = ops[0]; break;
                    case 2: out.mihBtnDropAllVa = ops[0]; break;
                    case 3: out.mihBtnInventoryVa = ops[0]; break;
                    case 4: out.mihBtnPauseVa = ops[0]; break;
                    case 5:
                        out.mihBtnAttackDownVa = ops[0];
                        if (ops.size() > 1u) out.mihBtnAttackUpVa = ops[1];
                        break;
                    case 6:
                        out.mihBtnUseDownVa = ops[0];
                        if (ops.size() > 1u) out.mihBtnUseUpVa = ops[1];
                        break;
                    case 7:
                        out.mihBtnPickDownVa = ops[0];
                        if (ops.size() > 1u) out.mihBtnPickUpVa = ops[1];
                        break;
                    default: break;
                    }
                }

                if (!regDownBls.empty()) {
                    uintptr_t bestVa  = 0;
                    int       bestCnt = -1;
                    for (auto const& [va, cnt] : regDownBls) {
                        if (cnt > bestCnt) {
                            bestCnt = cnt;
                            bestVa  = va;
                        }
                    }
                    out.inputHandlerRegisterButtonDownVa = bestVa;
                    size_t const scanN                   = std::min<size_t>(mcnt, 30u);
                    for (size_t j = 0; j < scanN; ++j) {
                        if (auto const dl = decLdrXUimm(mins[j]); dl && dl->rn == 0 && dl->off >= 0x8 && dl->off <= 0x80) {
                            out.mihInputHandlerOff = dl->off;
                            break;
                        }
                    }
                    if (out.mihInputHandlerOff < 0) addErr("MIH::mInputHandler_off not found");
                }

                // Wave 1 fix: resolve PlayerInventory::selectSlot(supplies, slot, containerId=0) via "button.slot1"
                auto const slot1Ops = extractButtonOps(hitsBtnSlot1);
                if (!slot1Ops.empty()) {
                    auto findSelectSlotInFn = [&](uintptr_t fnVa) -> uintptr_t {
                        auto const [fsz, fins, fcnt] = img.getFuncInsns(fnVa, 160u);
                        for (size_t j = 0; j < fcnt; ++j) {
                            auto const br = decBBl(fins[j], fnVa + j * 4u);
                            if (br && img.isText(br->target)
                                && !(br->target >= fnVa && br->target < fnVa + fsz)) {
                                bool hasW2Zero = false;
                                for (size_t back = 1u; back <= 6u && j >= back; ++back) {
                                    uint32_t const pw = fins[j - back];
                                    if (decMovWWzr(pw) == 2 || pw == 0x52800002u) {
                                        hasW2Zero = true;
                                        break;
                                    }
                                }
                                if (hasW2Zero) {
                                    auto const [tst, ten] = img.funcBounds(br->target);
                                    if (ten > tst && (ten - tst) >= 0x40u) {
                                        return br->target;
                                    }
                                }
                            }
                        }
                        return 0;
                    };

                    uintptr_t const opVa = slot1Ops[0];
                    uintptr_t       sel  = findSelectSlotInFn(opVa);
                    if (sel == 0) {
                        auto const [osz, oins, ocnt] = img.getFuncInsns(opVa, 40u);
                        for (size_t j = 0; j < ocnt; ++j) {
                            auto const br = decBBl(oins[j], opVa + j * 4u);
                            if (br && img.isText(br->target) && !(br->target >= opVa && br->target < opVa + osz)) {
                                sel = findSelectSlotInFn(br->target);
                                if (sel != 0) break;
                            }
                        }
                    }
                    if (sel != 0) {
                        out.playerInventorySelectSlotVa = sel;
                    } else {
                        out.notes.emplace_back("PlayerInventory::selectSlot not resolved from button.slot1; using mSelected fallback");
                    }
                }
            }
        }
    }

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 9. Wave 2A: Legacy JSON UI anchors
    // =========================================================================
    if (vtables.count("7UIScene") && vtables.count("N5OreUI5SceneE") && vtables.count("10VisualTree")
        && vtables.count("13TextComponent") && vtables.count("15ButtonComponent") && vtables.count("15SpriteComponent")) {
        auto const& uiSlots = vtables.at("7UIScene").slots;
        auto const& vtSlots = vtables.at("10VisualTree").slots;
        auto const& tcSlots = vtables.at("13TextComponent").slots;
        auto const& bcSlots = vtables.at("15ButtonComponent").slots;
        auto const& scSlots = vtables.at("15SpriteComponent").slots;

        // 9a) CI::getCurrentSceneStack_slot, SceneStack::getTopScene_slot, mScreenStack_off/stride
        {
            std::set<std::pair<int, uintptr_t>> psCiLong;
            for (uintptr_t pc : collectXrefs(hitsPsTail)) {
                auto const [st, en] = img.funcBounds(pc);
                if (en > st && (en - st) > 0x20u) {
                    if (auto it = ciFnToSlot.find(st); it != ciFnToSlot.end()) {
                        psCiLong.emplace(it->second, st);
                    }
                }
            }
            if (psCiLong.size() != 1u) {
                addErr("UI pause_screen long CI caller: expected 1, got " + std::to_string(psCiLong.size()));
            } else {
                auto const voffs = img.extractBlrVoffs(psCiLong.begin()->second, 64u);
                if (voffs.size() < 2u) {
                    addErr("UI pause_screen long CI caller: expected >=2 blr voffs");
                } else {
                    int const sSsTopName = voffs[1] / 8;
                    // Resolve the TRUE CI::getCurrentSceneStack (works on both start_screen and in-game)
                    // from CI::getTopScreenName's first virtual call (slot 240/239/237 across 26.10-26.66).
                    int sCurSs = -1;
                    if (out.isValidCodePtr(out.ciGetTopScreenNameVa)) {
                        auto const tsVoffs = img.extractBlrVoffs(out.ciGetTopScreenNameVa, 32u);
                        if (!tsVoffs.empty() && (tsVoffs[0] % 8) == 0) {
                            sCurSs = tsVoffs[0] / 8;
                        }
                    }
                    if (sCurSs < 0) {
                        sCurSs = voffs[0] / 8;
                    }
                    if (sCurSs >= 0 && static_cast<size_t>(sCurSs) < ciSlots.size()) {
                        out.ciGetCurrentSceneStackSlot = sCurSs;
                        out.ciGetCurrentSceneStackVa   = ciSlots[static_cast<size_t>(sCurSs)];
                    }
                    // Also record client scene stack offset from voffs[0] as diagnostic metadata.
                    if (voffs[0] >= 0 && static_cast<size_t>(voffs[0] / 8) < ciSlots.size()) {
                        uintptr_t const clientSsVa             = ciSlots[static_cast<size_t>(voffs[0] / 8)];
                        auto const [cssSz, cssInsns, cssCnt]   = img.getFuncInsns(clientSsVa, 16u);
                        (void)cssSz;
                        for (size_t j = 0; j < cssCnt; ++j) {
                            if (auto const dl = decLdrXUimm(cssInsns[j]); dl && dl->rn == 0 && dl->off >= 0x100) {
                                out.ciSceneStackOff = dl->off;
                                break;
                            }
                        }
                    }
                    if (sSsTopName >= 0 && static_cast<size_t>(sSsTopName) < ssSlots.size()) {
                        out.sceneStackGetTopScreenNameSlot = sSsTopName;
                        out.sceneStackGetTopScreenNameVa   = ssSlots[static_cast<size_t>(sSsTopName)];

                        auto const [snsz, snInsns, sncnt] = img.getFuncInsns(out.sceneStackGetTopScreenNameVa, 16u);
                        (void)snsz;
                        for (size_t j = 0; j < sncnt; ++j) {
                            uint32_t const w = snInsns[j];
                            if (out.sceneStackScreenStackOff < 0) {
                                if (auto const dlp = decLdpXUimm(w); dlp && dlp->rn == 0) {
                                    out.sceneStackScreenStackOff = dlp->off;
                                }
                            }
                            if (out.sceneStackScreenStackStride < 0) {
                                if (auto const lu = decLdurX(w); lu && lu->off < 0) {
                                    out.sceneStackScreenStackStride = -lu->off;
                                }
                            }
                            if (out.abstractSceneGetScreenNameSlot < 0) {
                                if (auto const dl = decLdrXUimm(w);
                                    dl && dl->off > 0 && (dl->off % 8) == 0 && j + 1u < sncnt) {
                                    if (auto const br = decBrBlr(snInsns[j + 1u]); br && !br->isBlr && br->rn == dl->rt) {
                                        out.abstractSceneGetScreenNameSlot = dl->off / 8;
                                    }
                                }
                            }
                        }
                        if (out.sceneStackScreenStackOff < 0) addErr("SceneStack::mScreenStack_off not found");
                        if (out.sceneStackScreenStackStride < 0) addErr("SceneStack::mScreenStack_stride not found");
                        if (out.abstractSceneGetScreenNameSlot < 0) addErr("AbstractScene::getScreenName_slot not found");

                        if (out.sceneStackScreenStackOff >= 0 && out.sceneStackScreenStackStride > 0) {
                            std::vector<int> topSceneSlots;
                            for (size_t idx = 0; idx < ssSlots.size(); ++idx) {
                                uintptr_t const fn = ssSlots[idx];
                                if (!img.isText(fn)) continue;
                                auto const [sz, tins, tcnt] = img.getFuncInsns(fn, 12u);
                                if (sz > 0x28u || !tins) continue;
                                bool hasLdp  = false;
                                bool hasLdur = false;
                                bool hasBr   = false;
                                for (size_t j = 0; j < tcnt; ++j) {
                                    uint32_t const w = tins[j];
                                    if (auto const d = decLdpXUimm(w);
                                        d && d->rn == 0 && d->off == out.sceneStackScreenStackOff) {
                                        hasLdp = true;
                                    }
                                    if (auto const u = decLdurX(w);
                                        u && u->rt == 0 && u->off == -out.sceneStackScreenStackStride) {
                                        hasLdur = true;
                                    }
                                    if (decBrBlr(w).has_value()) hasBr = true;
                                }
                                if (hasLdp && hasLdur && !hasBr) {
                                    topSceneSlots.push_back(static_cast<int>(idx));
                                }
                            }
                            if (topSceneSlots.empty()) {
                                addErr("SceneStack::getTopScene_slot not found in SceneStack vtable");
                            } else {
                                out.sceneStackGetTopSceneSlot = topSceneSlots[0];
                                out.sceneStackGetTopSceneVa   = ssSlots[static_cast<size_t>(topSceneSlots[0])];
                                if (topSceneSlots.size() > 1u) {
                                    out.sceneStackGetTopSceneConstSlot = topSceneSlots[1];
                                }
                            }
                        }
                    }
                }
            }
        }

        // 9c) UIScene::mScreenView_off & ScreenView::mSize_off via getWidth/getHeight (`fcvtzs w0, s0; ret`)
        {
            std::vector<std::tuple<int, int32_t, int32_t>> fcvtSlots;
            for (size_t idx = 0; idx < uiSlots.size(); ++idx) {
                uintptr_t const fn = uiSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 8u);
                if (sz > 0x20u || !insns || cnt < 4u) continue;
                auto const d0 = decLdrXUimm(insns[0]);
                auto const d1 = decLdrSUimm(insns[1]);
                auto const d2 = decFcvtzsWS(insns[2]);
                if (d0 && d0->rn == 0 && d1 && d1->rn == d0->rt && d2 && d2->dst == 0 && d2->src == d1->rt
                    && insns[3] == kInsnRet) {
                    fcvtSlots.emplace_back(static_cast<int>(idx), d0->off, d1->off);
                }
            }
            if (fcvtSlots.size() != 2u || std::get<1>(fcvtSlots[0]) != std::get<1>(fcvtSlots[1])
                || std::get<2>(fcvtSlots[1]) != std::get<2>(fcvtSlots[0]) + 4) {
                addErr("UIScene getWidth/getHeight fcvtzs slots not found");
            } else {
                out.uiSceneGetWidthSlot  = std::get<0>(fcvtSlots[0]);
                out.uiSceneGetHeightSlot = std::get<0>(fcvtSlots[1]);
                out.uiSceneScreenViewOff = std::get<1>(fcvtSlots[0]);
                out.screenViewSizeOff    = std::get<2>(fcvtSlots[0]);

                // 9d) ScreenView::mVisualTree_off & VisualTree::mRootControl_off via UIScene::slot[4] -> ScreenView::tick
                if (uiSlots.size() > 4u && img.isText(uiSlots[4])) {
                    uintptr_t const fnU4         = uiSlots[4];
                    auto const [sz4, ins4, cnt4] = img.getFuncInsns(fnU4, 4u);
                    (void)sz4;
                    uintptr_t svTickVa = 0;
                    if (ins4 && cnt4 >= 2u) {
                        auto const d0  = decLdrXUimm(ins4[0]);
                        auto const br1 = decBBl(ins4[1], fnU4 + 4u);
                        if (d0 && d0->rt == 0 && d0->rn == 0 && d0->off == out.uiSceneScreenViewOff && br1 && !br1->isBl) {
                            svTickVa = br1->target;
                        }
                    }
                    if (svTickVa == 0) {
                        addErr("UIScene[4] did not tail-forward mScreenView to ScreenView::tick");
                    } else {
                        out.screenViewTickVa = svTickVa;
                        auto const [svsz, svtInsns, svcnt] = img.getFuncInsns(svTickVa, 25u);
                        (void)svsz;
                        for (size_t j = 0; j < svcnt; ++j) {
                            auto const dl = decLdrXUimm(svtInsns[j]);
                            if (dl && dl->rn == 0 && dl->off >= 0x20 && dl->off <= 0x100) {
                                out.screenViewVisualTreeOff = dl->off;
                                if (j + 1u < svcnt) {
                                    uint32_t const nw = svtInsns[j + 1u];
                                    if (auto const dlp = decLdpXUimm(nw);
                                        dlp && dlp->rn == dl->rt && dlp->off >= 0x8 && dlp->off <= 0x40) {
                                        out.visualTreeRootControlOff = dlp->off;
                                    } else if (auto const br = decBBl(nw, svTickVa + (j + 1u) * 4u); br && br->isBl) {
                                        auto const [rsz, rIns, rcnt] = img.getFuncInsns(br->target, 16u);
                                        (void)rsz;
                                        for (size_t k = 0; k < rcnt; ++k) {
                                            if (auto const rdlp = decLdpXUimm(rIns[k]);
                                                rdlp && rdlp->rn == 0 && rdlp->off >= 0x8 && rdlp->off <= 0x40) {
                                                out.visualTreeRootControlOff = rdlp->off;
                                                break;
                                            }
                                        }
                                    }
                                }
                                break;
                            }
                        }
                        if (out.screenViewVisualTreeOff < 0) addErr("ScreenView::mVisualTree_off not found");
                        if (out.visualTreeRootControlOff < 0) addErr("VisualTree::mRootControl_off not found");
                    }
                }
            }
        }

        // 9e) VisualTree::getControlByName -> UIControl::mName_off & mChildren_off
        {
            for (size_t idx = 0; idx < vtSlots.size(); ++idx) {
                uintptr_t const fn = vtSlots[idx];
                if (!img.isText(fn)) continue;
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 4u);
                if (sz == 8u && cnt == 2u && decMovWWzr(insns[0]) == 2) {
                    if (auto const br = decBBl(insns[1], fn + 4u); br && !br->isBl) {
                        out.visualTreeGetControlByNameSlot = static_cast<int>(idx);
                        out.visualTreeGetControlByNameVa   = br->target;
                        break;
                    }
                }
            }
            if (out.visualTreeGetControlByNameVa == 0) {
                addErr("VisualTree::getControlByName wrapper slot not found");
            } else {
                auto const targets = img.findAdrpAddTargetsInFunc(out.visualTreeGetControlByNameVa, 40u);
                uintptr_t  predOp  = 0;
                for (auto const& h : targets) {
                    if (h.va >= img.relroRange.start && h.va + 0x38u <= img.relroRange.end) {
                        uintptr_t const op = static_cast<uintptr_t>(img.readRelroU64(h.va + 0x30u));
                        if (img.isText(op)) {
                            predOp = op;
                            break;
                        }
                    }
                }
                auto const [gsz, gins, gcnt] = img.getFuncInsns(out.visualTreeGetControlByNameVa, 40u);
                (void)gsz;
                uintptr_t travFn = 0;
                for (size_t j = 0; j < gcnt; ++j) {
                    if (auto const br = decBBl(gins[j], out.visualTreeGetControlByNameVa + j * 4u); br && br->isBl) {
                        travFn = br->target;
                        break;
                    }
                }

                if (predOp == 0) {
                    addErr("VisualTree getControlByName predicate lambda not found");
                } else {
                    auto const [psz, pins, pcnt] = img.getFuncInsns(predOp, 30u);
                    (void)psz;
                    for (size_t j = 0; j < pcnt; ++j) {
                        uint32_t const w = pins[j];
                        if (auto const dlb = decLdrbUimm(w); dlb && dlb->rn == 1 && dlb->off >= 0x10 && dlb->off <= 0x60) {
                            out.uiControlNameOff = dlb->off;
                            break;
                        }
                        if (auto const ad = decAddXUimm(w); ad && ad->rn == 1 && ad->imm >= 0x10u && ad->imm <= 0x60u) {
                            out.uiControlNameOff = static_cast<int32_t>(ad->imm);
                            break;
                        }
                    }
                    if (out.uiControlNameOff < 0) addErr("UIControl::mName_off not found");
                }

                if (travFn == 0) {
                    addErr("VisualTree traverse helper not found");
                } else {
                    out.visualTreeTraverseVa = travFn;
                    auto const [trsz, trins, trcnt] = img.getFuncInsns(travFn, 140u);
                    (void)trsz;
                    for (size_t j = 0; j < trcnt; ++j) {
                        if (auto const dlp = decLdpXUimm(trins[j]); dlp && dlp->off >= 0x70 && dlp->off <= 0x100) {
                            out.uiControlChildrenOff = dlp->off;
                            break;
                        }
                    }
                    if (out.uiControlChildrenOff < 0) addErr("UIControl::mChildren_off not found");
                }
            }
        }

        // 9f) UIControl::mRenderableComponents_off via VisualTree::slot[6] lambda op()
        if (vtSlots.size() > 6u && img.isText(vtSlots[6])) {
            auto const targets = img.findAdrpAddTargetsInFunc(vtSlots[6], 50u);
            uintptr_t  vt6Op   = 0;
            for (auto const& h : targets) {
                if (h.va >= img.relroRange.start && h.va + 0x38u <= img.relroRange.end) {
                    uintptr_t const op = static_cast<uintptr_t>(img.readRelroU64(h.va + 0x30u));
                    if (img.isText(op)) {
                        vt6Op = op;
                        break;
                    }
                }
            }
            if (vt6Op == 0) {
                addErr("VisualTree[6] lambda op not found");
            } else {
                auto const [v6sz, v6ins, v6cnt] = img.getFuncInsns(vt6Op, 25u);
                (void)v6sz;
                for (size_t j = 0; j < v6cnt; ++j) {
                    if (auto const dlp = decLdpXUimm(v6ins[j]); dlp && dlp->rn == 1 && dlp->off >= 0xA0 && dlp->off <= 0x120) {
                        out.uiControlRenderableComponentsOff = dlp->off;
                        break;
                    }
                }
                if (out.uiControlRenderableComponentsOff < 0) addErr("UIControl::mRenderableComponents_off not found");
            }
        }

        // 9g) UIControl::mComponents_off & mComponentMask_off via non-clone caller of TextComponent ctor
        if (tcSlots.size() > 2u) {
            for (uintptr_t ctor : tcCtors) {
                auto it = blCallerMap.find(ctor);
                if (it == blCallerMap.end()) continue;
                for (uintptr_t c : it->second) {
                    uintptr_t const stC = img.funcBounds(c).first;
                    if (stC == tcSlots[2]) continue;
                    auto const [sub, scnt] = img.getInsns(c, 80u);
                    for (size_t j = 0; j + 1u < scnt; ++j) {
                        auto const pre = decLdrXPre(sub[j]);
                        if (pre && pre->off >= 0x98 && pre->off <= 0x110) {
                            auto const lu = decLdurX(sub[j + 1u]);
                            if (lu && lu->rn == pre->rn && lu->off == -8) {
                                out.uiControlComponentsOff    = pre->off;
                                out.uiControlComponentMaskOff = pre->off - 8;
                                break;
                            }
                        }
                    }
                    if (out.uiControlComponentsOff >= 0) break;
                }
                if (out.uiControlComponentsOff >= 0) break;
            }
            if (out.uiControlComponentsOff < 0) addErr("UIControl::mComponents_off not found");
        }

        // 9h) UIComponent::mOwner_off, UIControl::mFlags_off, interactive_flags_mask via ButtonComponent::slot[4]
        if (bcSlots.size() > 4u && img.isText(bcSlots[4])) {
            auto const [b4sz, bc4Ins, bc4Cnt] = img.getFuncInsns(bcSlots[4], 15u);
            (void)b4sz;
            uintptr_t bc4Callee = 0;
            for (size_t j = 0; j < bc4Cnt; ++j) {
                if (auto const br = decBBl(bc4Ins[j], bcSlots[4] + j * 4u); br && br->isBl) {
                    bc4Callee = br->target;
                    break;
                }
            }
            auto scanOwnerFlags = [&](uintptr_t fnVa, int32_t& oOff, int32_t& fOff, uint32_t& maskVal) {
                oOff    = -1;
                fOff    = -1;
                maskVal = 0;
                auto const [fsz, fins, fcnt] = img.getFuncInsns(fnVa, 25u);
                (void)fsz;
                std::array<bool, 32>     hasW{};
                std::array<uint32_t, 32> wimm{};
                for (size_t j = 0; j < fcnt; ++j) {
                    uint32_t const w = fins[j];
                    if (auto const mz = decMovzW(w); mz && mz->hw == 0) {
                        hasW[mz->rd] = true;
                        wimm[mz->rd] = mz->imm16;
                    }
                    if (oOff < 0) {
                        if (auto const dl = decLdrXUimm(w); dl && dl->rn == 0 && dl->off >= 0x8 && dl->off <= 0x20) {
                            oOff = dl->off;
                        }
                    }
                    if (fOff < 0) {
                        if (auto const dlh = decLdrhUimm(w); dlh && dlh->off >= 0x10 && dlh->off <= 0x40) {
                            fOff = dlh->off;
                        }
                    }
                    if (auto const bc = decBicsWzr(w); bc && hasW[bc->first]) {
                        maskVal = wimm[bc->first];
                    }
                }
                if (oOff >= 0 && maskVal == 0) {
                    int32_t  subFl      = -1;
                    uint32_t aggMask    = 0;
                    bool     consistent = true;
                    for (size_t j = 0; j < fcnt; ++j) {
                        auto const br = decBBl(fins[j], fnVa + j * 4u);
                        if (!br || !br->isBl || !img.isText(br->target)) continue;
                        auto const [lsz, lins, lcnt] = img.getFuncInsns(br->target, 16u);
                        if (lsz == 0u || lsz > 0x20u || !lins) continue;
                        int32_t  leafFl  = -1;
                        uint8_t  leafReg = 32u;
                        uint32_t leafMsk = 0;
                        for (size_t k = 0; k < lcnt; ++k) {
                            uint32_t const lw = lins[k];
                            if (auto const dlh = decLdrhUimm(lw);
                                dlh && dlh->rn == 0 && dlh->off >= 0x10 && dlh->off <= 0x40) {
                                leafFl  = dlh->off;
                                leafReg = dlh->rt;
                            } else if (leafFl >= 0) {
                                if (auto const ub = decUbfxW(lw); ub && ub->rd == 0 && ub->rn == leafReg
                                                                  && ub->width >= 1u
                                                                  && static_cast<uint32_t>(ub->lsb + ub->width) <= 16u) {
                                    leafMsk = ((1u << ub->width) - 1u) << ub->lsb;
                                    break;
                                }
                            }
                        }
                        if (leafFl >= 0 && leafMsk != 0) {
                            if (subFl < 0) {
                                subFl = leafFl;
                            } else if (subFl != leafFl) {
                                consistent = false;
                                break;
                            }
                            aggMask |= leafMsk;
                        }
                    }
                    if (consistent && subFl >= 0 && aggMask != 0) {
                        if (fOff < 0) fOff = subFl;
                        maskVal = aggMask;
                    }
                }
            };
            int32_t  ownerOff  = -1;
            int32_t  flagsOff  = -1;
            uint32_t interMask = 0;
            if (bc4Callee != 0) {
                scanOwnerFlags(bc4Callee, ownerOff, flagsOff, interMask);
                if (ownerOff < 0 || interMask == 0) {
                    auto const [csz, cIns, ccnt] = img.getFuncInsns(bc4Callee, 20u);
                    (void)csz;
                    for (size_t j = 0; j < ccnt; ++j) {
                        if (auto const br = decBBl(cIns[j], bc4Callee + j * 4u); br && br->isBl) {
                            scanOwnerFlags(br->target, ownerOff, flagsOff, interMask);
                            if (ownerOff >= 0 && interMask != 0) break;
                        }
                    }
                }
            }
            if (ownerOff >= 0 && interMask != 0) {
                out.uiComponentOwnerOff           = ownerOff;
                out.uiControlInteractiveFlagsMask = interMask;
                if (flagsOff >= 0) out.uiControlFlagsOff = flagsOff;
            } else {
                addErr("UIComponent::mOwner_off / interactive_flags_mask not found");
            }
            if (out.uiControlFlagsOff < 0) addErr("UIControl::mFlags_off not found");
        }

        // 9i) UIControl::mCachedPosition_off, mPosition_off, mSize_off, dirty bit, visible bits
        if (out.uiControlChildrenOff >= 0 && out.uiControlFlagsOff >= 0 && out.visualTreeTraverseVa != 0
            && !img.ehStarts.empty()) {
            int32_t const   chOff  = out.uiControlChildrenOff;
            int32_t const   flOff  = out.uiControlFlagsOff;
            uintptr_t const center = out.visualTreeTraverseVa;
            uintptr_t const loAddr = (center > 0x40000u) ? (center - 0x40000u) : 0u;
            uintptr_t const hiAddr = center + 0x40000u;
            size_t const    loI    = static_cast<size_t>(
                std::lower_bound(img.ehStarts.begin(), img.ehStarts.end(), loAddr) - img.ehStarts.begin()
            );
            size_t const hiI = static_cast<size_t>(
                std::upper_bound(img.ehStarts.begin(), img.ehStarts.end(), hiAddr) - img.ehStarts.begin()
            );

            std::vector<std::pair<size_t, uintptr_t>> dirtyCands;
            for (size_t idx = loI; idx < hiI; ++idx) {
                uintptr_t const fn          = img.ehStarts[idx];
                auto const [sz, insns, cnt] = img.getFuncInsns(fn, 24u);
                if (sz >= 0x40u && sz <= 0x60u && insns) {
                    bool hasCh   = false;
                    bool hasFl   = false;
                    bool hasOrr1 = false;
                    for (size_t j = 0; j < cnt; ++j) {
                        uint32_t const w = insns[j];
                        if (auto const d = decLdpXUimm(w); d && d->rn == 0 && d->off == chOff) hasCh = true;
                        if (auto const h = decLdrhUimm(w); h && h->rn == 0 && h->off == flOff) hasFl = true;
                        if ((w & 0xFFFFFC00u) == 0x32000000u) hasOrr1 = true;
                    }
                    if (hasCh && hasFl && hasOrr1) dirtyCands.emplace_back(idx, fn);
                }
            }
            if (dirtyCands.size() != 1u) {
                addErr("UIControl::_setCachedPositionDirty: expected 1 candidate, got " + std::to_string(dirtyCands.size()));
            } else {
                size_t const didx               = dirtyCands[0].first;
                out.uiControlSetCachedPosDirtyVa = dirtyCands[0].second;

                // 9i-1) _updateCachedPosition (0xd0..0x130 fn within didx-5..didx-1)
                for (size_t back = 1u; back <= 5u && didx >= back; ++back) {
                    uintptr_t const fn          = img.ehStarts[didx - back];
                    auto const [sz, insns, cnt] = img.getFuncInsns(fn, 80u);
                    if (sz >= 0xD0u && sz <= 0x130u && insns) {
                        std::vector<size_t> faddIdxs;
                        for (size_t j = 0; j < cnt; ++j) {
                            uint32_t const m = insns[j] & 0xFFE0FC00u;
                            if (m == 0x0E20D400u || m == 0x1E202800u) faddIdxs.push_back(j);
                        }
                        if (!faddIdxs.empty()) {
                            out.uiControlUpdateCachedPosVa = fn;
                            size_t const firstFadd         = faddIdxs.front();
                            size_t const lastFadd          = faddIdxs.back();
                            size_t const jStart            = (firstFadd > 6u) ? (firstFadd - 6u) : 0u;
                            for (size_t j = jStart; j < firstFadd; ++j) {
                                uint32_t const w = insns[j];
                                if (auto const ld = decLdrDUimm(w); ld && ld->rn == 19 && ld->off >= 0x20 && ld->off <= 0x60) {
                                    out.uiControlPosOff = ld->off;
                                }
                                if (auto const lp = decLdpS(w); lp && lp->rn == 19 && lp->off >= 0x20 && lp->off <= 0x60) {
                                    out.uiControlPosOff = lp->off;
                                }
                            }
                            size_t const jEnd = std::min(cnt, lastFadd + 6u);
                            for (size_t j = lastFadd + 1u; j < jEnd; ++j) {
                                uint32_t const w = insns[j];
                                if (auto const sd = decStrDUimm(w); sd && sd->rn == 19 && sd->off >= 0x8 && sd->off <= 0x40) {
                                    out.uiControlCachedPosOff = sd->off;
                                }
                                if (auto const sp = decStpS(w); sp && sp->rn == 19 && sp->off >= 0x8 && sp->off <= 0x40) {
                                    out.uiControlCachedPosOff = sp->off;
                                }
                            }
                            for (size_t j = 0; j + 1u < cnt; ++j) {
                                if (auto const lh = decLdrhUimm(insns[j]); lh && lh->off == flOff) {
                                    if (auto const tb = decTbzTbnz(insns[j + 1u]); tb && tb->rt == lh->rt) {
                                        out.uiControlCachedPosDirtyBit = static_cast<int32_t>(tb->bit);
                                        break;
                                    }
                                }
                            }
                            break;
                        }
                    }
                }

                // 9i-2) UIControl::clone (sz >= 0x800 within didx-20..didx-1)
                if (out.uiControlPosOff >= 0) {
                    int32_t const posOff = out.uiControlPosOff;
                    for (size_t back = 1u; back <= 20u && didx >= back; ++back) {
                        uintptr_t const fn          = img.ehStarts[didx - back];
                        auto const [sz, insns, cnt] = img.getFuncInsns(fn, 180u);
                        if (sz >= 0x800u && insns) {
                            std::vector<std::pair<uint8_t, int32_t>> sLoads;
                            for (size_t j = 0; j < cnt; ++j) {
                                if (auto const ls = decLdrSUimm(insns[j])) sLoads.emplace_back(ls->rn, ls->off);
                            }
                            for (size_t k = 0; k + 3u < sLoads.size(); ++k) {
                                auto const [b0, o0] = sLoads[k];
                                if (o0 == posOff && sLoads[k + 1u] == std::make_pair(b0, posOff + 4)
                                    && sLoads[k + 2u] == std::make_pair(b0, posOff + 8)
                                    && sLoads[k + 3u] == std::make_pair(b0, posOff + 12)) {
                                    out.uiControlSizeOff = posOff + 8;
                                    break;
                                }
                            }
                            if (out.uiControlSizeOff >= 0) break;
                        }
                    }
                }

                // 9i-3) UIControl::setVisible (first fn >= 0x200 within didx+1..didx+24)
                for (size_t fwd = 1u; fwd <= 24u && didx + fwd < img.ehStarts.size(); ++fwd) {
                    uintptr_t const fn          = img.ehStarts[didx + fwd];
                    auto const [sz, insns, cnt] = img.getFuncInsns(fn, 30u);
                    if (sz >= 0x200u && insns) {
                        int flReg = -1;
                        for (size_t j = 0; j < cnt; ++j) {
                            uint32_t const w = insns[j];
                            if (auto const lh = decLdrhUimm(w); lh && lh->rn == 0 && lh->off == flOff) {
                                flReg = lh->rt;
                                continue;
                            }
                            if (flReg >= 0) {
                                if (auto const ub = decUbfxW(w); ub && ub->rn == flReg && ub->width >= 1u) {
                                    out.uiControlVisibleBitsLsb  = static_cast<int32_t>(ub->lsb);
                                    out.uiControlVisibleBitsMask = ((1u << ub->width) - 1u) << ub->lsb;
                                    out.uiControlSetVisibleVa    = fn;
                                    break;
                                }
                            }
                        }
                        if (out.uiControlVisibleBitsMask != 0) break;
                    }
                }
            }
            if (out.uiControlCachedPosOff < 0 || out.uiControlPosOff < 0 || out.uiControlSizeOff < 0) {
                addErr("UIControl position/size decode failed");
            }
            if (out.uiControlVisibleBitsLsb < 0 || out.uiControlVisibleBitsMask == 0) {
                addErr("UIControl::mVisible_bits not found");
            }
        }

        // 9j) TextComponent::getText_slot & mText_off, cross-checked with SpriteComponent == ""
        {
            std::vector<std::pair<int, int32_t>> tcTextCands;
            size_t const                         minN = std::min(tcSlots.size(), scSlots.size());
            for (size_t idx = 0; idx < minN; ++idx) {
                uintptr_t const tfn = tcSlots[idx];
                uintptr_t const sfn = scSlots[idx];
                if (!img.isText(tfn) || !img.isText(sfn)) continue;
                auto const [tsz, tins, tcnt] = img.getFuncInsns(tfn, 3u);
                auto const [ssz, sins, scnt] = img.getFuncInsns(sfn, 4u);
                if (tsz == 8u && tcnt == 2u && tins[1] == kInsnRet) {
                    if (auto const ad = decAddXUimm(tins[0]);
                        ad && ad->rd == 0 && ad->rn == 0 && ad->imm >= 0x100u && ad->imm <= 0x400u) {
                        if (ssz == 0xCu && scnt == 3u && sins[2] == kInsnRet) {
                            auto const ap  = decAdrp(sins[0], sfn);
                            auto const sad = decAddXUimm(sins[1]);
                            if (ap && sad && sad->rd == 0 && sad->rn == ap->rd) {
                                auto const sval = img.readRodataCstr(ap->page + sad->imm, 8u);
                                if (sval.has_value() && sval->empty()) {
                                    tcTextCands.emplace_back(static_cast<int>(idx), static_cast<int32_t>(ad->imm));
                                }
                            }
                        }
                    }
                }
            }
            if (tcTextCands.size() != 1u) {
                addErr("TextComponent::getText / mText_off: expected 1 candidate, got " + std::to_string(tcTextCands.size()));
            } else {
                out.textComponentGetTextSlot = tcTextCands[0].first;
                out.textComponentGetTextVa   = tcSlots[static_cast<size_t>(tcTextCands[0].first)];
                out.textComponentTextOff     = tcTextCands[0].second;
            }
        }
    }

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 10. Wave 2B-1: send & tap anchors
    // =========================================================================
    {
        // 10a) LocalPlayer::sendNetworkPacket & LocalPlayer::mPacketSender_off
        {
            struct LpSendCand {
                int       slot;
                uintptr_t fn;
                int32_t   psOff;
            };
            std::vector<LpSendCand> cands;
            size_t const            lim = std::min(lpSlots.size(), plSlots.size());
            for (size_t i = 0; i < lim; ++i) {
                uintptr_t const lfn = lpSlots[i];
                uintptr_t const pfn = plSlots[i];
                if (lfn == pfn || !img.isText(lfn) || !img.isText(pfn)) continue;
                auto const [psz, pins, pcnt] = img.getFuncInsns(pfn, 2u);
                if (psz != 4u || !pins || pcnt < 1u || pins[0] != kInsnRet) continue;
                auto const [lsz, lins, lcnt] = img.getFuncInsns(lfn, 6u);
                if (lsz != 0x10u || !lins || lcnt < 4u) continue;
                auto const d0 = decLdrXUimm(lins[0]);
                auto const d1 = decLdrXUimm(lins[1]);
                auto const d2 = decLdrXUimm(lins[2]);
                auto const d3 = decBrBlr(lins[3]);
                if (d0 && d0->rt == 0 && d0->rn == 0 && d1 && d1->rn == 0 && d1->off == 0 && d2 && d2->rn == d1->rt
                    && d2->off == 0x18 && d3 && !d3->isBlr && d3->rn == d2->rt) {
                    cands.push_back(LpSendCand{static_cast<int>(i), lfn, d0->off});
                }
            }
            if (cands.size() != 1u) {
                addErr("LocalPlayer::sendNetworkPacket: expected 1 candidate, got " + std::to_string(cands.size()));
            } else {
                out.lpSendNetworkPacketSlot = cands[0].slot;
                out.lpSendNetworkPacketVa   = cands[0].fn;
                out.lpPacketSenderOff       = cands[0].psOff;
            }
        }

        // 10b) ClientInstance::getPacketSender & ClientInstance::mPacketSender_off
        if (!w2bTextFns.empty()) {
            auto writesX0 = [](uint32_t w) noexcept -> bool {
                if (auto const d = decLdrXUimm(w); d && d->rt == 0) return true;
                if (auto const d = decLdrWUimm(w); d && d->rt == 0) return true;
                if (auto const d = decLdrbUimm(w); d && d->rt == 0) return true;
                if (auto const d = decLdrhUimm(w); d && d->rt == 0) return true;
                if (auto const d = decLdrXPre(w); d && d->rt == 0) return true;
                if (auto const d = decLdrXPost(w); d && d->rt == 0) return true;
                if (auto const d = decLdurX(w); d && d->rt == 0) return true;
                if (auto const d = decLdpXUimm(w); d && (d->rt1 == 0 || d->rt2 == 0)) return true;
                if (auto const d = decLdpWUimm(w); d && (d->rt1 == 0 || d->rt2 == 0)) return true;
                if (auto const d = decAdrp(w, 0); d && d->rd == 0) return true;
                if (auto const d = decAdr(w, 0); d && d->rd == 0) return true;
                if (auto const d = decAddXUimm(w); d && d->rd == 0) return true;
                if (auto const d = decMovXReg(w); d && d->dst == 0) return true;
                if (auto const d = decMovWReg(w); d && d->dst == 0) return true;
                if (auto const d = decMovzW(w); d && d->rd == 0) return true;
                if (auto const d = decMovkW(w); d && d->rd == 0) return true;
                if (auto const d = decMovWWzr(w); d && *d == 0) return true;
                if (auto const d = decUbfxW(w); d && d->rd == 0) return true;
                if ((w & 0x1F800000u) == 0x12800000u && (w & 0x1Fu) == 0u) return true;
                if ((w & 0x7F800000u) == 0x51000000u && (w & 0x1Fu) == 0u) return true;
                if ((w & 0xFF800000u) == 0x11000000u && (w & 0x1Fu) == 0u) return true;
                if ((w & 0x7F200000u) == 0x2A000000u && (w & 0x1Fu) == 0u) return true;
                if ((w & 0x1F000000u) == 0x0B000000u && (w & 0x1Fu) == 0u) return true;
                if ((w & 0x1FE00000u) == 0x1A800000u && (w & 0x1Fu) == 0u) return true;
                if ((w & 0x3F000000u) == 0x18000000u && (w & 0x1Fu) == 0u) return true;
                return false;
            };
            std::set<std::tuple<int, uintptr_t, int32_t>> ciPsCands;
            for (uintptr_t fn : w2bTextFns) {
                auto const [fnSz, fnIns, fnCnt] = img.getFuncInsns(fn, 200u);
                (void)fnSz;
                if (!fnIns) continue;
                for (size_t j = 0; j < fnCnt; ++j) {
                    auto const br1 = decBrBlr(fnIns[j]);
                    if (!br1 || !br1->isBlr) continue;
                    int32_t      voff1 = -1;
                    size_t const bMin  = (j > 6u) ? (j - 6u) : 0u;
                    for (size_t k = j; k-- > bMin;) {
                        if (decBBl(fnIns[k], fn + k * 4u) || decBrBlr(fnIns[k])) break;
                        if (auto const dl = decLdrXUimm(fnIns[k]); dl && dl->rt == br1->rn) {
                            if (dl->off >= 0x500 && (dl->off % 8) == 0
                                && static_cast<size_t>(dl->off / 8) < ciSlots.size()) {
                                voff1 = dl->off;
                            }
                            break;
                        }
                    }
                    if (voff1 < 0) continue;

                    int          vt2     = -1;
                    int          fn2     = -1;
                    bool         matched = false;
                    size_t const fMax    = std::min<size_t>(fnCnt, j + 10u);
                    for (size_t k = j + 1u; k < fMax; ++k) {
                        uint32_t const wk = fnIns[k];
                        if (decBBl(wk, fn + k * 4u)) break;
                        if (auto const br2 = decBrBlr(wk)) {
                            if (br2->isBlr && fn2 >= 0 && br2->rn == fn2) {
                                matched = true;
                            }
                            break;
                        }
                        if (vt2 < 0) {
                            if (auto const dl = decLdrXUimm(wk); dl && dl->rn == 0 && dl->off == 0) {
                                vt2 = dl->rt;
                                continue;
                            }
                            if (writesX0(wk)) break;
                        } else if (fn2 < 0) {
                            if (auto const dl = decLdrXUimm(wk); dl) {
                                if (dl->rn == vt2 && dl->off == 0x18) {
                                    fn2 = dl->rt;
                                    continue;
                                }
                                if (dl->rt == vt2) break;
                            }
                        } else {
                            if (auto const dl = decLdrXUimm(wk); dl && dl->rt == fn2) break;
                        }
                    }
                    if (matched) {
                        int const       sl  = voff1 / 8;
                        uintptr_t const sva = ciSlots[static_cast<size_t>(sl)];
                        if (img.isText(sva)) {
                            auto const [sz, ins, cnt] = img.getFuncInsns(sva, 4u);
                            if (sz == 8u && ins && cnt >= 2u && ins[1] == kInsnRet) {
                                if (auto const dl = decLdrXUimm(ins[0]); dl && dl->rt == 0 && dl->rn == 0) {
                                    ciPsCands.emplace(sl, sva, dl->off);
                                }
                            }
                        }
                    }
                }
            }
            if (ciPsCands.size() != 1u) {
                addErr("ClientInstance::getPacketSender: expected 1 candidate, got " + std::to_string(ciPsCands.size()));
            } else {
                auto const [sl, sva, moff] = *ciPsCands.begin();
                out.ciGetPacketSenderSlot  = sl;
                out.ciGetPacketSenderVa    = sva;
                out.ciPacketSenderOff      = moff;
            }
        }

        // 10c) Packet virtual slots (6Packet, 10TextPacket, 20CommandRequestPacket, 23ClientCacheStatusPacket)
        if (vtables.count("6Packet") && vtables.count("10TextPacket") && vtables.count("20CommandRequestPacket")
            && vtables.count("23ClientCacheStatusPacket")) {
            auto const& pktSlots = vtables.at("6Packet").slots;
            auto const& txtSlots = vtables.at("10TextPacket").slots;
            auto const& cmdSlots = vtables.at("20CommandRequestPacket").slots;
            auto const& ccSlots  = vtables.at("23ClientCacheStatusPacket").slots;

            std::vector<int> pktPv;
            std::set<int>    pktPvSet;
            for (size_t i = 0; i < pktSlots.size(); ++i) {
                if (img.isPureVirtual(pktSlots[i])) {
                    pktPv.push_back(static_cast<int>(i));
                    pktPvSet.insert(static_cast<int>(i));
                }
            }

            size_t const     minSub = std::min({txtSlots.size(), cmdSlots.size(), ccSlots.size()});
            std::vector<int> getIdSlots;
            std::vector<int> getNameSlots;
            for (int i : pktPv) {
                size_t const ui = static_cast<size_t>(i);
                if (ui >= minSub) continue;
                auto const idT  = decodeRetImmW0(img, txtSlots[ui]);
                auto const idC  = decodeRetImmW0(img, cmdSlots[ui]);
                auto const idCc = decodeRetImmW0(img, ccSlots[ui]);
                if (idT && *idT == 9u && idC && *idC == 77u && idCc && *idCc == 129u) {
                    getIdSlots.push_back(i);
                }
                auto const sT  = findFuncStrings(img, txtSlots[ui], 12u);
                auto const sC  = findFuncStrings(img, cmdSlots[ui], 12u);
                auto const sCc = findFuncStrings(img, ccSlots[ui], 12u);
                auto hasExact  = [](std::vector<std::string> const& v, char const* needle) {
                    return std::find(v.begin(), v.end(), needle) != v.end();
                };
                if (hasExact(sT, "TextPacket") && hasExact(sC, "CommandRequestPacket")
                    && hasExact(sCc, "ClientCacheStatusPacket")) {
                    getNameSlots.push_back(i);
                }
            }

            std::vector<int> getMaxSizeSlots;
            for (size_t i = 0; i < pktSlots.size(); ++i) {
                auto const mP = decodeRetImmW0(img, pktSlots[i]);
                if (mP && *mP == 10485760u && i < cmdSlots.size()) {
                    auto const mC = decodeRetImmW0(img, cmdSlots[i]);
                    if (mC && *mC == 550u) getMaxSizeSlots.push_back(static_cast<int>(i));
                }
            }

            int writeCtxSlot   = -1;
            int writeModeSlot  = -1;
            int writePlainSlot = -1;
            for (size_t i = 0; i < pktSlots.size(); ++i) {
                auto const thP = decodeVcallTailThunk(img, pktSlots[i]);
                auto const thT = (i < txtSlots.size()) ? decodeVcallTailThunk(img, txtSlots[i]) : std::nullopt;
                if (thP && thT && thT->second == 3) {
                    int const targetPlain = thP->first / 8;
                    int const targetMode  = thT->first / 8;
                    if (pktPvSet.count(targetPlain) && targetMode >= 0
                        && static_cast<size_t>(targetMode) < pktSlots.size()) {
                        auto const thPm = decodeVcallTailThunk(img, pktSlots[static_cast<size_t>(targetMode)]);
                        if (thPm && thPm->first / 8 == static_cast<int>(i)) {
                            writeCtxSlot   = static_cast<int>(i);
                            writeModeSlot  = targetMode;
                            writePlainSlot = targetPlain;
                            break;
                        }
                    }
                }
            }

            int readCtxSlot        = -1;
            int readPlainSlot      = -1;
            int readModeSlot       = -1;
            int readInnerPlainSlot = -1;
            for (size_t i = 0; i < pktSlots.size(); ++i) {
                int const ii = static_cast<int>(i);
                if (ii == writeModeSlot || ii == writeCtxSlot) continue;
                auto const thP = decodeVcallTailThunk(img, pktSlots[i]);
                if (!thP) continue;
                int const tgt = thP->first / 8;
                if (tgt >= 0 && static_cast<size_t>(tgt) < pktSlots.size() && !pktPvSet.count(tgt)
                    && static_cast<size_t>(tgt) < txtSlots.size()
                    && txtSlots[static_cast<size_t>(tgt)] == pktSlots[static_cast<size_t>(tgt)]) {
                    auto const voffsTgt = img.extractBlrVoffs(pktSlots[static_cast<size_t>(tgt)], 200u);
                    int        pvCalled = -1;
                    for (int32_t v : voffsTgt) {
                        if (pktPvSet.count(v / 8)) {
                            pvCalled = v / 8;
                            break;
                        }
                    }
                    if (pvCalled >= 0) {
                        readCtxSlot        = ii;
                        readPlainSlot      = tgt;
                        readInnerPlainSlot = pvCalled;
                        for (size_t m = 0; m < pktSlots.size(); ++m) {
                            int const mm = static_cast<int>(m);
                            if (mm == readCtxSlot || mm == writeModeSlot || mm == writeCtxSlot) continue;
                            auto const thm = decodeVcallTailThunk(img, pktSlots[m]);
                            if (thm && thm->first / 8 == readInnerPlainSlot) {
                                readModeSlot = mm;
                                break;
                            }
                        }
                        break;
                    }
                }
            }

            bool readCtxCallsMode   = false;
            bool cerealOnlyStrFound = false;
            if (readCtxSlot >= 0 && readModeSlot >= 0 && static_cast<size_t>(readCtxSlot) < txtSlots.size()) {
                auto const voffsTr = img.extractBlrVoffs(txtSlots[static_cast<size_t>(readCtxSlot)], 200u);
                readCtxCallsMode =
                    std::find(voffsTr.begin(), voffsTr.end(), readModeSlot * 8) != voffsTr.end();
            }
            if (readModeSlot >= 0 && static_cast<size_t>(readModeSlot) < txtSlots.size()) {
                for (auto const& s : findFuncStrings(img, txtSlots[static_cast<size_t>(readModeSlot)], 500u)) {
                    if (s.find("CerealOnly") != std::string::npos) {
                        cerealOnlyStrFound = true;
                        break;
                    }
                }
            }

            if (getIdSlots.size() != 1u) {
                addErr("Packet::getId: expected 1 slot, got " + std::to_string(getIdSlots.size()));
            } else {
                out.pktGetIdSlot = getIdSlots[0];
            }
            if (getNameSlots.size() != 1u) {
                addErr("Packet::getName: expected 1 slot, got " + std::to_string(getNameSlots.size()));
            } else {
                out.pktGetNameSlot = getNameSlots[0];
            }
            if (getMaxSizeSlots.size() != 1u) {
                addErr("Packet::getMaxSize: expected 1 slot, got " + std::to_string(getMaxSizeSlots.size()));
            }
            if (writeModeSlot < 0 || writeCtxSlot < 0 || writePlainSlot < 0) {
                addErr("Packet::write slots incomplete");
            } else {
                out.pktWriteModeSlot  = writeModeSlot;
                out.pktWriteCtxSlot   = writeCtxSlot;
                out.pktWritePlainSlot = writePlainSlot;
            }
            if (readCtxSlot < 0 || readPlainSlot < 0 || readModeSlot < 0 || readInnerPlainSlot < 0
                || !readCtxCallsMode || !cerealOnlyStrFound) {
                addErr("Packet::read slots incomplete or failed cross-check");
            } else {
                out.pktReadCtxSlot   = readCtxSlot;
                out.pktReadPlainSlot = readPlainSlot;
            }

            // 10i) ClientCacheStatusPacket::mEnabled_off
            if (out.pktWriteModeSlot >= 0 && static_cast<size_t>(out.pktWriteModeSlot) < ccSlots.size()) {
                auto const [csz, fiCc, fcnt] = img.getFuncInsns(ccSlots[static_cast<size_t>(out.pktWriteModeSlot)], 80u);
                (void)csz;
                int32_t ccEnOff = -1;
                for (size_t j = 0; j < fcnt; ++j) {
                    uint32_t const wi = fiCc[j];
                    if (auto const dp = decLdrXPost(wi); dp && dp->off >= 0x20 && dp->off <= 0x60) {
                        ccEnOff = dp->off;
                        break;
                    }
                    if (auto const dlb = decLdrbUimm(wi); dlb && dlb->off >= 0x20 && dlb->off <= 0x60) {
                        ccEnOff = dlb->off;
                        break;
                    }
                }
                if (ccEnOff < 0) {
                    addErr("ClientCacheStatusPacket::mEnabled_off not found");
                } else {
                    out.ccStatusEnabledOff = ccEnOff;
                }
            }
        }

        // 10d) MinecraftPackets::createPacket(MinecraftPacketIds)
        if (!w2bCmdFns.empty() && !w2bCcFns.empty()) {
            auto expandBlFacs = [&](std::set<uintptr_t> const& base) {
                std::set<uintptr_t> facs = base;
                for (uintptr_t f : base) {
                    if (auto it = blCallerMap.find(f); it != blCallerMap.end()) {
                        for (uintptr_t pc : it->second) {
                            uintptr_t const fst = img.funcBounds(pc).first;
                            if (img.isText(fst)) facs.insert(fst);
                        }
                    }
                }
                return facs;
            };

            auto const cFacs  = expandBlFacs(w2bCmdFns);
            auto const ccFacs = expandBlFacs(w2bCcFns);
            auto const tFacs  = expandBlFacs(w2bTextFns);

            std::set<uintptr_t> cpCands;
            for (uintptr_t f : cFacs) {
                if (ccFacs.count(f)) cpCands.insert(f);
            }
            if (cpCands.empty()) {
                std::vector<uintptr_t> bTargets;
                bTargets.reserve(cFacs.size() + ccFacs.size());
                for (uintptr_t f : cFacs) bTargets.push_back(f);
                for (uintptr_t f : ccFacs) bTargets.push_back(f);
                auto const          bCallerMap = img.findBCallersBatch(bTargets);
                std::set<uintptr_t> cB;
                std::set<uintptr_t> ccB;
                for (uintptr_t f : cFacs) {
                    if (auto it = bCallerMap.find(f); it != bCallerMap.end()) {
                        for (uintptr_t pc : it->second) cB.insert(img.funcBounds(pc).first);
                    }
                }
                for (uintptr_t f : ccFacs) {
                    if (auto it = bCallerMap.find(f); it != bCallerMap.end()) {
                        for (uintptr_t pc : it->second) ccB.insert(img.funcBounds(pc).first);
                    }
                }
                for (uintptr_t f : cB) {
                    if (ccB.count(f)) cpCands.insert(f);
                }
            }

            if (cpCands.size() != 1u) {
                addErr("MinecraftPackets::createPacket: expected 1 candidate, got " + std::to_string(cpCands.size()));
            } else {
                uintptr_t const cpVa           = *cpCands.begin();
                auto const [cpSz, cpIns, cpCnt] = img.getFuncInsns(cpVa, 24u);
                (void)cpSz;
                int32_t                   maxId   = -1;
                uintptr_t                 tblVa   = 0;
                uintptr_t                 basePc  = 0;
                size_t                    entrySz = 0;
                std::array<bool, 32>      hasPg{};
                std::array<uintptr_t, 32> pages{};

                for (size_t i = 0; i < cpCnt; ++i) {
                    uint32_t const  wi = cpIns[i];
                    uintptr_t const pc = cpVa + i * 4u;
                    if (maxId < 0) {
                        if (auto const cm = decCmpWUimm(wi); cm && cm->first == 0) {
                            maxId = static_cast<int32_t>(cm->second);
                        }
                    }
                    if (auto const ap = decAdrp(wi, pc)) {
                        hasPg[ap->rd] = true;
                        pages[ap->rd] = ap->page;
                    }
                    if (tblVa == 0) {
                        if (auto const ad = decAddXUimm(wi); ad && hasPg[ad->rn]) {
                            tblVa = pages[ad->rn] + ad->imm;
                        }
                    }
                    if (basePc == 0) {
                        if (auto const adr = decAdr(wi, pc)) {
                            basePc = adr->page;
                        }
                    }
                    if ((wi & 0xFFE0FC00u) == 0x78607800u) {
                        entrySz = 2u;
                    } else if ((wi & 0xFFE0FC00u) == 0x38606800u) {
                        entrySz = 1u;
                    } else if ((wi & 0xFFE0FC00u) == 0xB8607800u) {
                        entrySz = 4u;
                    }
                }

                if (maxId < 0 || tblVa == 0 || basePc == 0 || entrySz == 0) {
                    addErr("MinecraftPackets::createPacket jump table decode failed");
                } else {
                    auto verifyCase = [&](uint32_t pid, std::set<uintptr_t> const& expected) -> bool {
                        auto const rawOff = img.readRodataUInt(tblVa + static_cast<uintptr_t>(pid) * entrySz, entrySz);
                        if (!rawOff) return false;
                        uintptr_t const casePc      = basePc + static_cast<uintptr_t>(*rawOff) * 4u;
                        auto const [ciIns, ciCnt]   = img.getInsns(casePc, 4u);
                        for (size_t k = 0; k < ciCnt; ++k) {
                            if (auto const br = decBBl(ciIns[k], casePc + k * 4u); br && !br->isBl) {
                                return expected.count(br->target) != 0;
                            }
                        }
                        return false;
                    };
                    bool const okT  = verifyCase(9u, tFacs);
                    bool const okC  = verifyCase(77u, cFacs);
                    bool const okCc = verifyCase(129u, ccFacs);
                    if (!okT || !okC || !okCc) {
                        addErr("MinecraftPackets::createPacket jump table verification failed");
                    } else {
                        out.mcCreatePacketVa = cpVa;
                        out.mcMaxPacketId    = maxId;
                    }
                }
            }
        }

        // 10e) LoopbackPacketSender (12 real slots) + NetworkSystem::send target
        uintptr_t lpsNsSendVa                 = 0;
        bool      checkLps8InlinedSendInternal = false;
        if (vtables.count("20LoopbackPacketSender")) {
            auto const& lpsSlots = vtables.at("20LoopbackPacketSender").slots;
            if (lpsSlots.size() != 12u) {
                addErr("LoopbackPacketSender: expected 12 real slots, got " + std::to_string(lpsSlots.size()));
            } else {
                auto const [sz2, i2, c2] = img.getFuncInsns(lpsSlots[2], 8u);
                (void)i2;
                (void)c2;
                auto const [sz5, fi5, c5] = img.getFuncInsns(lpsSlots[5], 40u);
                (void)sz5;
                int32_t subOff    = -1;
                int32_t pktSubOff = -1;
                int32_t tagOff    = -1;
                int32_t netPtrOff = -1;
                for (size_t j = 0; j < c5; ++j) {
                    uint32_t const wi = fi5[j];
                    if (subOff < 0) {
                        if (auto const d = decLdrbUimm(wi); d && d->rn == 0) subOff = d->off;
                    }
                    if (pktSubOff < 0) {
                        if (auto const d = decStrbUimm(wi); d && d->rn == 1) pktSubOff = d->off;
                    }
                    if (tagOff < 0) {
                        if (auto const d = decLdrWUimm(wi); d && d->rn == 0) tagOff = d->off;
                    }
                    if (netPtrOff < 0 && tagOff >= 8) {
                        if (auto const d = decLdrXUimm(wi); d && d->rn == 0 && d->off == tagOff - 8) {
                            netPtrOff = d->off;
                        }
                    }
                }

                auto const [sz6, fi6, c6] = img.getFuncInsns(lpsSlots[6], 20u);
                (void)sz6;
                bool hasCbzX1 = false;
                for (size_t j = 0; j < c6; ++j) {
                    if (auto const cb = decCbzX(fi6[j]); cb && cb->first == 1) {
                        hasCbzX1 = true;
                        break;
                    }
                }
                uintptr_t const t6 = findExternalTailBranch(img, lpsSlots[6], 80u);

                auto const [sz7, fi7, c7] = img.getFuncInsns(lpsSlots[7], 64u);
                (void)sz7;
                uintptr_t const   t7 = findExternalTailBranch(img, lpsSlots[7], 64u);
                std::set<uint8_t> s7ThisRegs{0};
                size_t const      s7Pref = std::min<size_t>(c7, 20u);
                for (size_t j = 0; j < s7Pref; ++j) {
                    if (auto const mv = decMovXReg(fi7[j]); mv && mv->src == 0) {
                        s7ThisRegs.insert(mv->dst);
                    }
                }
                if (netPtrOff < 0 && tagOff >= 8) {
                    for (size_t j = 0; j < c7; ++j) {
                        if (auto const dl = decLdrXUimm(fi7[j]);
                            dl && s7ThisRegs.count(dl->rn) && dl->off == tagOff - 8) {
                            netPtrOff = dl->off;
                            break;
                        }
                    }
                }
                if (netPtrOff < 0) {
                    for (size_t j = 0; j < c7; ++j) {
                        if (auto const dl = decLdrXUimm(fi7[j]);
                            dl && s7ThisRegs.count(dl->rn) && dl->off >= 0x18 && dl->off <= 0x40) {
                            netPtrOff = dl->off;
                            break;
                        }
                    }
                }

                uintptr_t const t8 = findExternalTailBranch(img, lpsSlots[8], 64u);

                if (sz2 > 0x18u) addErr("LPS[2] isInitialized unexpected size");
                if (subOff < 0 || pktSubOff < 0 || tagOff < 0 || netPtrOff < 0) {
                    addErr("LPS[5]/[7] offset decode failed");
                }
                if (!hasCbzX1 || t6 == 0 || t7 == 0 || t6 != t7) {
                    addErr("LPS[6]/[7] sendToClient tail-branch mismatch");
                }
                if (t8 != 0) {
                    if (t8 == t7) addErr("LPS[8] sendToClients tail-branch invalid");
                } else {
                    checkLps8InlinedSendInternal = true;
                }

                out.lpsSubClientIdOff          = subOff;
                out.pktSenderSubIdOff          = pktSubOff;
                out.lpsNetworkPtrOff           = netPtrOff;
                out.lpsNetworkTagOff           = tagOff;
                out.lpsSendSlot                = 3;
                out.lpsSendToSlot              = 4;
                out.lpsSendToServerSlot        = 5;
                out.lpsSendToClientUserSlot    = 6;
                out.lpsSendToClientIdSlot      = 7;
                out.lpsSendToClientsSlot       = 8;
                out.lpsSendBroadcastSlot       = 9;
                out.lpsSendBroadcastExceptSlot = 10;
                out.lpsSendVa                  = lpsSlots[3];
                out.lpsSendToVa                = lpsSlots[4];
                out.lpsSendToServerVa          = lpsSlots[5];
                out.lpsSendToClientUserVa      = lpsSlots[6];
                out.lpsSendToClientIdVa        = lpsSlots[7];
                out.lpsSendToClientsVa         = lpsSlots[8];
                out.lpsSendBroadcastVa         = lpsSlots[9];
                out.lpsSendBroadcastExceptVa   = lpsSlots[10];
                lpsNsSendVa                    = t7;
            }
        }

        // 10f) ClientNetworkSystem & NetworkSystem
        if (vtables.count("19ClientNetworkSystem") && vtables.count("13NetworkSystem")) {
            auto const& cnsSub  = subvtables.at("19ClientNetworkSystem");
            auto const& nsSlots = vtables.at("13NetworkSystem").slots;

            std::vector<int32_t> cnsNsOffs;
            for (auto const& sv : cnsSub) {
                if (sv.slots.size() == nsSlots.size() && sv.offToTop < 0) {
                    cnsNsOffs.push_back(static_cast<int32_t>(-sv.offToTop));
                }
            }
            if (cnsNsOffs.size() != 1u) {
                addErr("ClientNetworkSystem -> NetworkSystem sub-vtable not found");
            } else {
                out.cnsToNsOff = cnsNsOffs[0];
            }

            if (lpsNsSendVa != 0) {
                out.nsSendVa = lpsNsSendVa;
            } else {
                addErr("NetworkSystem::send not resolved");
            }

            if (out.nsSendVa != 0 && out.pktWriteModeSlot >= 0) {
                auto const [szS, fins, fcnt] = img.getFuncInsns(out.nsSendVa, 300u);
                (void)szS;
                int          thisReg = -1;
                size_t const pref    = std::min<size_t>(fcnt, 20u);
                for (size_t j = 0; j < pref; ++j) {
                    if (auto const mv = decMovXReg(fins[j]); mv && mv->src == 0 && mv->dst >= 19) {
                        thisReg = mv->dst;
                        break;
                    }
                }
                int32_t const wantVoff = out.pktWriteModeSlot * 8;
                for (size_t j = 0; j < fcnt; ++j) {
                    auto const br = decBrBlr(fins[j]);
                    if (!br || !br->isBlr) continue;
                    int32_t      voff  = -1;
                    int          x2Src = -1;
                    size_t const kMin  = (j > 8u) ? (j - 8u) : 0u;
                    for (size_t k = kMin; k < j; ++k) {
                        uint32_t const wi = fins[k];
                        if (auto const dl = decLdrXUimm(wi); dl && dl->rt == br->rn && dl->off == wantVoff) {
                            voff = dl->off;
                        }
                        if (auto const mv = decMovXReg(wi); mv && mv->dst == 2) {
                            x2Src = mv->src;
                        }
                    }
                    if (voff == wantVoff && x2Src >= 0 && thisReg >= 0) {
                        size_t const backMin = (j > 50u) ? (j - 50u) : 0u;
                        for (size_t k = j; k-- > backMin;) {
                            uint32_t const wi = fins[k];
                            if (auto const lpd = decLdpXUimm(wi);
                                lpd && lpd->rn == thisReg && (lpd->rt1 == x2Src || lpd->rt2 == x2Src)) {
                                out.nsReflectionCtxOff = lpd->off + (lpd->rt2 == x2Src ? 8 : 0);
                                break;
                            }
                            if (auto const ldd = decLdrXUimm(wi); ldd && ldd->rn == thisReg && ldd->rt == x2Src) {
                                out.nsReflectionCtxOff = ldd->off;
                                break;
                            }
                        }
                        size_t const connMax = std::min(fcnt, j + 12u);
                        for (size_t k = j + 1u; k < connMax; ++k) {
                            if (auto const lpd = decLdpXUimm(fins[k]);
                                lpd && lpd->rn == thisReg && lpd->off >= 0x40 && lpd->off <= 0x140) {
                                out.nsConnectionsOff = lpd->off;
                                break;
                            }
                        }
                        size_t const siMax = std::min(fcnt, j + 60u);
                        for (size_t k = j + 1u; k < siMax; ++k) {
                            auto const b2 = decBBl(fins[k], out.nsSendVa + k * 4u);
                            if (b2 && b2->isBl) {
                                bool   has0 = false, has1 = false, has2 = false;
                                size_t mMin = (k > 6u) ? std::max(j + 1u, k - 6u) : (j + 1u);
                                for (size_t m = mMin; m < k; ++m) {
                                    if (auto const mv = decMovXReg(fins[m])) {
                                        if (mv->dst == 0) has0 = true;
                                        if (mv->dst == 1) has1 = true;
                                        if (mv->dst == 2) has2 = true;
                                    }
                                }
                                if (has0 && has1 && has2) {
                                    out.nsSendInternalVa = b2->target;
                                    break;
                                }
                            }
                        }
                        break;
                    }
                }
            }
            if (out.nsSendInternalVa == 0) addErr("NetworkSystem::_sendInternal not resolved");
            if (out.nsReflectionCtxOff < 0) addErr("NetworkSystem::mReflectionCtx_off not resolved");
            if (checkLps8InlinedSendInternal) {
                bool hasDirectSendInternal = false;
                if (out.nsSendInternalVa != 0 && vtables.count("20LoopbackPacketSender")) {
                    auto const& lpsSlots = vtables.at("20LoopbackPacketSender").slots;
                    if (lpsSlots.size() == 12u) {
                        auto const [sz8, fi8, c8] = img.getFuncInsns(lpsSlots[8], 256u);
                        (void)sz8;
                        for (size_t j = 0; j < c8; ++j) {
                            if (auto const br = decBBl(fi8[j], lpsSlots[8] + j * 4u);
                                br && br->isBl && br->target == out.nsSendInternalVa) {
                                hasDirectSendInternal = true;
                                break;
                            }
                        }
                    }
                }
                if (!hasDirectSendInternal) {
                    addErr("LPS[8] sendToClients tail-branch invalid");
                }
                checkLps8InlinedSendInternal = false;
            }

            // NetworkSystem::runEvents (from pre-batched relro refs to "void NetworkSystem::runEvents(bool)")
            for (uintptr_t base : runEventsRelroBases) {
                if (auto it = xrefMap.find(base); it != xrefMap.end() && !it->second.empty()) {
                    out.nsRunEventsVa = img.funcBounds(it->second[0]).first;
                    break;
                }
            }
            if (out.nsRunEventsVa == 0) {
                addErr("NetworkSystem::runEvents not resolved");
            } else {
                // NetworkSystem::mConnectionsMutex_off (+ confirm mConnections_off) from runEvents worker
                auto const [reSz, reIns, reCnt] = img.getFuncInsns(out.nsRunEventsVa, 220u);
                (void)reSz;
                std::set<uintptr_t> seenTargets;
                int32_t             mutexOffFound = -1;
                int32_t             connsOffFound = -1;
                for (size_t i = 0; i < reCnt && mutexOffFound < 0; ++i) {
                    auto const br = decBBl(reIns[i], out.nsRunEventsVa + i * 4u);
                    if (!br || !br->isBl || !img.isText(br->target) || !seenTargets.insert(br->target).second) {
                        continue;
                    }
                    auto const [candSz, candIns, candCnt] = img.getFuncInsns(br->target, 320u);
                    if (candSz < 0x400u || !candIns || candCnt < 2u) continue;
                    size_t const kLim = std::min<size_t>(30u, candCnt - 1u);
                    for (size_t k = 0; k < kLim; ++k) {
                        auto const ad = decAddXUimm(candIns[k]);
                        if (!ad || ad->rd != 0 || ad->rn < 19 || ad->imm == 0) continue;
                        auto const bl = decBBl(candIns[k + 1u], br->target + (k + 1u) * 4u);
                        if (!bl || !bl->isBl) continue;
                        auto const sym = img.resolvePltSymbolName(bl->target);
                        bool const isMutexLock =
                            (sym.find("mutex") != std::string::npos && sym.find("lock") != std::string::npos);
                        bool const matchesKnownConns =
                            (!isMutexLock && out.nsConnectionsOff >= 0x28
                             && static_cast<int32_t>(ad->imm) == out.nsConnectionsOff - 0x28);
                        if (isMutexLock || matchesKnownConns) {
                            int32_t const candMutex = static_cast<int32_t>(ad->imm);
                            int32_t       candConns = -1;
                            size_t const  wLim      = std::min<size_t>(45u, candCnt);
                            for (size_t m = 0; m < wLim; ++m) {
                                if (auto const lp = decLdpXUimm(candIns[m]);
                                    lp && lp->rn == ad->rn && lp->off > candMutex) {
                                    candConns = lp->off;
                                    break;
                                }
                            }
                            if (candConns >= 0 && (candConns - candMutex) == 0x28) {
                                mutexOffFound = candMutex;
                                connsOffFound = candConns;
                                break;
                            }
                        }
                    }
                }
                if (mutexOffFound >= 0) {
                    out.nsConnectionsMutexOff = mutexOffFound;
                    if (out.nsConnectionsOff < 0) out.nsConnectionsOff = connsOffFound;
                } else {
                    addErr("NetworkSystem::mConnectionsMutex_off not resolved");
                }
            }

            // NetworkSystem::onConnectionClosed (unique 7-arg signature x1,w2,x3,x4,w5,x6)
            std::vector<std::pair<int, uintptr_t>> occCands;
            for (size_t i = 2u; i < nsSlots.size(); ++i) {
                uintptr_t const fn = nsSlots[i];
                if (!img.isText(fn)) continue;
                auto const [sz, ins, cnt] = img.getFuncInsns(fn, 28u);
                (void)sz;
                uint32_t savedX = 0;
                uint32_t savedW = 0;
                for (size_t j = 0; j < cnt; ++j) {
                    uint32_t const wi = ins[j];
                    if (auto const mvx = decMovXReg(wi); mvx && mvx->dst >= 19 && mvx->src >= 1 && mvx->src <= 6) {
                        savedX |= (1u << mvx->src);
                    }
                    if (auto const mvw = decMovWReg(wi); mvw && mvw->dst >= 19 && mvw->src >= 1 && mvw->src <= 6) {
                        savedW |= (1u << mvw->src);
                    }
                }
                constexpr uint32_t kNeedX = (1u << 1) | (1u << 3) | (1u << 4) | (1u << 6);
                constexpr uint32_t kNeedW = (1u << 2) | (1u << 5);
                if ((savedX & kNeedX) == kNeedX && (savedW & kNeedW) == kNeedW) {
                    occCands.emplace_back(static_cast<int>(i), fn);
                }
            }
            if (occCands.size() != 1u) {
                addErr("NetworkSystem::onConnectionClosed: expected 1 slot, got " + std::to_string(occCands.size()));
            } else {
                out.nsOnConnectionClosedSlot = occCands[0].first;
                out.nsOnConnectionClosedVa   = occCands[0].second;
            }
        }

        // 10g) NetworkConnection::mType_off & mBatchedPeer_off (via BatchedNetworkPeer ctor -> NetworkConnection::ctor)
        if (!w2bBnpFns.empty()) {
            uintptr_t ncCtorVa  = 0;
            uintptr_t bnpCallPc = 0;
            for (uintptr_t fn : w2bBnpFns) {
                if (auto it = blCallerMap.find(fn); it != blCallerMap.end()) {
                    for (uintptr_t c : it->second) {
                        auto const [cfn, cend] = img.funcBounds(c);
                        if (cend > cfn && (cend - cfn) > 0x200u) {
                            ncCtorVa  = cfn;
                            bnpCallPc = c;
                            break;
                        }
                    }
                }
                if (ncCtorVa != 0) break;
            }
            if (ncCtorVa == 0 || bnpCallPc < ncCtorVa) {
                addErr("NetworkConnection::ctor not resolved from BatchedNetworkPeer");
            } else {
                auto const [ncSz, ncIns, ncCnt] = img.getFuncInsns(ncCtorVa, 400u);
                (void)ncSz;
                for (size_t i = 0; i + 3u < ncCnt; ++i) {
                    auto const sw = decStrWUimm(ncIns[i]);
                    if (sw && sw->rt == 31 && sw->rn >= 19 && sw->off >= 0x80 && sw->off <= 0x100) {
                        auto const tb           = decTbzTbnz(ncIns[i + 1u]);
                        auto const cb           = decCbzW(ncIns[i + 1u]);
                        bool const isZeroBranch = (tb && !tb->isTbnz && tb->bit == 0) || cb.has_value();
                        auto const mz           = decMovzW(ncIns[i + 2u]);
                        auto const sw2          = decStrWUimm(ncIns[i + 3u]);
                        if (isZeroBranch && mz && mz->hw == 0 && mz->imm16 == 1u && sw2 && sw2->rt == mz->rd
                            && sw2->rn == sw->rn && sw2->off == sw->off) {
                            out.netConnTypeOff = sw->off;
                            break;
                        }
                    }
                }
                size_t const callIdx = static_cast<size_t>((bnpCallPc - ncCtorVa) / 4u);
                size_t const endIdx  = std::min(callIdx + 35u, ncCnt);
                for (size_t i = callIdx + 1u; i < endIdx; ++i) {
                    if (auto const st = decStpXUimm(ncIns[i]); st && st->rn == 19 && st->off >= 0xD0) {
                        out.netConnBatchedPeerOff = st->off;
                        break;
                    }
                }
                if (out.netConnTypeOff < 0) addErr("NetworkConnection::mType_off not resolved");
                if (out.netConnBatchedPeerOff < 0) addErr("NetworkConnection::mBatchedPeer_off not resolved");
            }
        }

        // 10h) BatchedNetworkPeer::_receivePacket
        if (vtables.count("18BatchedNetworkPeer") && vtables.count("11NetworkPeer")) {
            auto const&      bnpSlots = vtables.at("18BatchedNetworkPeer").slots;
            auto const&      npSlots  = vtables.at("11NetworkPeer").slots;
            std::vector<int> npPv;
            for (size_t i = 0; i < npSlots.size(); ++i) {
                if (img.isPureVirtual(npSlots[i])) npPv.push_back(static_cast<int>(i));
            }
            if (npPv.size() != 3u || bnpSlots.size() != npSlots.size() || npSlots.size() <= 5u) {
                addErr("BatchedNetworkPeer/NetworkPeer layout unexpected");
            } else {
                int const  getStatusSlot = npPv[1];
                int const  recvPktSlot   = npPv[2];
                auto const delStatus     = decodePeerDelegateThunk(img, bnpSlots[static_cast<size_t>(getStatusSlot)]);
                auto const recvVoffs     = img.extractBlrVoffs(bnpSlots[static_cast<size_t>(recvPktSlot)], 200u);
                bool const recvCallsInner =
                    std::find(recvVoffs.begin(), recvVoffs.end(), recvPktSlot * 8) != recvVoffs.end();
                auto const delUpd   = decodePeerDelegateThunk(img, npSlots[4]);
                auto const delFlush = decodePeerDelegateThunk(img, npSlots[5]);
                if (!delStatus || delStatus->second != getStatusSlot * 8 || !recvCallsInner || !delUpd
                    || delUpd->second != 4 * 8 || !delFlush || delFlush->second != 5 * 8) {
                    addErr("BatchedNetworkPeer::_receivePacket delegate cross-check failed");
                } else {
                    out.bnpReceivePacketSlot = recvPktSlot;
                    out.bnpReceivePacketVa   = bnpSlots[static_cast<size_t>(recvPktSlot)];
                }
            }
        }
    }

    if (cancelled && cancelled->load()) return {};
    // =========================================================================
    // 11. Wave 2B-2: stack anchors (ItemStackRequest + Inventory view + Resync)
    // =========================================================================
    {
        // 11a) ClientNetworkHandler::handle(ItemStackResponsePacket const&) & ItemStackResponsePacket::mResponses
        if (vtables.count("31PacketHandlerDispatcherInstanceI23ItemStackResponsePacketLb0EE")
            && vtables.count("20ClientNetworkHandler") && vtables.count("26LegacyClientNetworkHandler")
            && vtables.count("16NetEventCallback")) {
            auto const& dispSlots =
                vtables.at("31PacketHandlerDispatcherInstanceI23ItemStackResponsePacketLb0EE").slots;
            auto const& cnhSlots  = vtables.at("20ClientNetworkHandler").slots;
            auto const& lcnhSlots = vtables.at("26LegacyClientNetworkHandler").slots;
            auto const& necSlots  = vtables.at("16NetEventCallback").slots;

            std::vector<int> dispHandleSlots;
            for (size_t si = 0; si < dispSlots.size(); ++si) {
                uintptr_t const fn = dispSlots[si];
                if (!img.isText(fn)) continue;
                auto const [sz, ins, cnt] = img.getFuncInsns(fn, 12u);
                if (sz > 0x30u || !ins) continue;
                for (size_t j = 0; j + 1u < cnt; ++j) {
                    if (auto const dl = decLdrXUimm(ins[j]); dl && dl->off >= 0x40 && (dl->off % 8) == 0) {
                        if (auto const br = decBrBlr(ins[j + 1u]); br && !br->isBlr && br->rn == dl->rt) {
                            dispHandleSlots.push_back(dl->off / 8);
                        }
                    }
                }
            }
            if (dispHandleSlots.size() != 1u) {
                addErr("PacketHandlerDispatcher<ItemStackResponsePacket>::handle: expected 1 slot, got "
                       + std::to_string(dispHandleSlots.size()));
            } else {
                int const    hSlot = dispHandleSlots[0];
                size_t const uh    = static_cast<size_t>(hSlot);
                if (uh >= cnhSlots.size() || uh >= lcnhSlots.size() || uh >= necSlots.size()
                    || cnhSlots[uh] != lcnhSlots[uh] || cnhSlots[uh] == necSlots[uh]) {
                    addErr("CNH::handle(ItemStackResponsePacket) slot mismatch");
                } else {
                    uintptr_t const cnhHfn             = cnhSlots[uh];
                    out.cnhHandleItemStackResponseSlot = hSlot;
                    out.cnhHandleItemStackResponseVa   = cnhHfn;

                    auto const [hsz, hins, hcnt] = img.getFuncInsns(cnhHfn, 80u);
                    (void)hsz;
                    std::set<uint8_t> pktRegs{2};
                    std::set<int32_t> respOffs;
                    for (size_t j = 0; j < hcnt; ++j) {
                        uint32_t const w = hins[j];
                        if (auto const mv = decMovXReg(w); mv && pktRegs.count(mv->src) && mv->dst >= 19) {
                            pktRegs.insert(mv->dst);
                        }
                        if (auto const ad = decAddXUimm(w);
                            ad && ad->rd == 1 && pktRegs.count(ad->rn) && ad->imm >= 0x20u && ad->imm <= 0x60u) {
                            respOffs.insert(static_cast<int32_t>(ad->imm));
                        }
                    }
                    if (respOffs.size() != 1u) {
                        addErr("ItemStackResponsePacket::mResponses: expected 1 offset, got "
                               + std::to_string(respOffs.size()));
                    } else {
                        out.isrResponsesOff = *respOffs.begin();
                    }
                }
            }
        }

        // 11b) Player::Player -> PlayerInventory::mInventory_off & Player::mPlayerUIContainer_off
        {
            std::vector<uintptr_t> ctorPiXrefs;
            if (auto it = xrefMap.find(piVt); it != xrefMap.end()) {
                for (uintptr_t pc : it->second) {
                    auto const [st, en] = img.funcBounds(pc);
                    if (en > st && (en - st) > 0x500u) ctorPiXrefs.push_back(pc);
                }
            }
            uintptr_t playerCtor = 0;
            if (ctorPiXrefs.size() != 1u) {
                addErr("Player::Player (PI::_ZTV xref): expected 1, got " + std::to_string(ctorPiXrefs.size()));
            } else {
                uintptr_t const pcPi = ctorPiXrefs[0];
                playerCtor           = img.funcBounds(pcPi).first;

                if (out.vtableInventory != 0 && pcPi >= img.textRange.start + 0x80u) {
                    std::vector<uintptr_t> invXrefs;
                    if (auto it = xrefMap.find(out.vtableInventory); it != xrefMap.end()) {
                        invXrefs = it->second;
                    }
                    std::set<uintptr_t> invCtorFns;
                    for (uintptr_t ix : invXrefs) {
                        uintptr_t const fn = img.funcBounds(ix).first;
                        if (fn != playerCtor) invCtorFns.insert(fn);
                    }
                    int                        invReg      = -1;
                    uintptr_t const            backStart   = pcPi - 0x80u;
                    auto const [backIns, bcnt]             = img.getInsns(backStart, 32u);
                    for (size_t j = 0; j < bcnt; ++j) {
                        uint32_t const  w     = backIns[j];
                        uintptr_t const curPc = backStart + j * 4u;
                        bool            nearInvXref = false;
                        for (uintptr_t ix : invXrefs) {
                            if (img.funcBounds(ix).first == playerCtor && curPc >= ix && (curPc - ix) <= 12u) {
                                nearInvXref = true;
                                break;
                            }
                        }
                        if (nearInvXref) {
                            if (auto const ds = decStrXUimm(w); ds && ds->off == 0 && ds->rn >= 19) {
                                invReg = ds->rn;
                            }
                        }
                        if (auto const br = decBBl(w, curPc); br && br->isBl && invCtorFns.count(br->target)) {
                            size_t const kMin = (j > 4u) ? (j - 4u) : 0u;
                            for (size_t k = kMin; k < j; ++k) {
                                if (auto const mv = decMovXReg(backIns[k]); mv && mv->src == 0 && mv->dst >= 19) {
                                    invReg = mv->dst;
                                }
                            }
                        }
                    }

                    auto const [fwdIns, fcnt] = img.getInsns(pcPi, 36u);
                    std::set<uint8_t> piRegs;
                    size_t const      bStart = (bcnt > 16u) ? (bcnt - 16u) : 0u;
                    for (size_t k = bStart; k < bcnt; ++k) {
                        if (auto const mv = decMovXReg(backIns[k]); mv && mv->src == 0 && mv->dst >= 19) {
                            piRegs.insert(mv->dst);
                        }
                    }
                    size_t const fPref = std::min<size_t>(fcnt, 8u);
                    for (size_t k = 0; k < fPref; ++k) {
                        if (auto const mv = decMovXReg(fwdIns[k]); mv && mv->src == 0 && mv->dst >= 19) {
                            piRegs.insert(mv->dst);
                        }
                    }

                    std::map<std::pair<uint8_t, int32_t>, size_t> loadedX0;
                    int                                           piRegConfirmed = -1;
                    for (size_t j = 0; j < fcnt; ++j) {
                        uint32_t const w = fwdIns[j];
                        if (auto const dl = decLdrXUimm(w); dl && dl->rt == 0 && dl->rn >= 19 && dl->off >= 0x200) {
                            loadedX0[{dl->rn, dl->off}] = j;
                        }
                        if (auto const ds = decStrXUimm(w); ds && ds->rt >= 19) {
                            auto it = loadedX0.find({ds->rn, ds->off});
                            if (it != loadedX0.end() && j > it->second && (j - it->second) <= 6u) {
                                piRegConfirmed = ds->rt;
                                break;
                            }
                        }
                    }

                    std::set<uint8_t> targetPi;
                    if (piRegConfirmed >= 0) {
                        targetPi.insert(static_cast<uint8_t>(piRegConfirmed));
                    } else {
                        targetPi = piRegs;
                    }
                    std::set<int32_t> mInvCands;
                    size_t const      invLim = std::min<size_t>(fcnt, 24u);
                    for (size_t j = 0; j < invLim; ++j) {
                        if (auto const ds = decStrXUimm(fwdIns[j]);
                            ds && targetPi.count(ds->rn) && ds->rt != 31 && ds->rt >= 19 && ds->off >= 0x80
                            && ds->off <= 0xE0) {
                            if (invReg < 0 || ds->rt == invReg) {
                                mInvCands.insert(ds->off);
                            }
                        }
                    }
                    if (mInvCands.size() != 1u) {
                        addErr("PlayerInventory::mInventory_off: expected 1 candidate, got "
                               + std::to_string(mInvCands.size()));
                    } else {
                        out.playerInventoryInventoryOff = *mInvCands.begin();
                    }
                }

                // Player::mPlayerUIContainer_off
                if (out.vtablePlayerUIContainer != 0) {
                    std::set<int32_t> puiOffCands;
                    if (auto it = xrefMap.find(out.vtablePlayerUIContainer); it != xrefMap.end()) {
                        for (uintptr_t xpc : it->second) {
                            uintptr_t const xfn = img.funcBounds(xpc).first;
                            if (xfn == playerCtor) {
                                auto const [aft, acnt] = img.getInsns(xpc, 6u);
                                int dstReg             = -1;
                                for (size_t j = 0; j < acnt; ++j) {
                                    if (auto const ds = decStrXUimm(aft[j]); ds && ds->off == 0 && ds->rn != 31) {
                                        dstReg = ds->rn;
                                        break;
                                    }
                                }
                                if (xpc >= img.textRange.start + 0x70u) {
                                    auto const [sub, scnt] = img.getInsns(xpc - 0x70u, 28u);
                                    int32_t spillOff       = -1;
                                    if (dstReg >= 0) {
                                        for (size_t j = scnt; j-- > 0;) {
                                            if (auto const dl = decLdrXUimm(sub[j]);
                                                dl && dl->rt == dstReg && dl->rn == 31) {
                                                spillOff = dl->off;
                                                break;
                                            }
                                            if (auto const ad = decAddXUimm(sub[j]);
                                                ad && ad->rd == dstReg && ad->rn >= 19 && ad->imm >= 0x500u
                                                && ad->imm <= 0x1000u) {
                                                puiOffCands.insert(static_cast<int32_t>(ad->imm));
                                                break;
                                            }
                                        }
                                    }
                                    if (spillOff >= 0) {
                                        int srcReg = -1;
                                        for (size_t j = scnt; j-- > 0;) {
                                            uint32_t const w = sub[j];
                                            if (srcReg < 0) {
                                                if (auto const ds = decStrXUimm(w); ds && ds->rn == 31 && ds->off == spillOff) {
                                                    srcReg = ds->rt;
                                                }
                                            } else {
                                                if (auto const ad = decAddXUimm(w);
                                                    ad && ad->rd == srcReg && ad->rn >= 19 && ad->imm >= 0x500u
                                                    && ad->imm <= 0x1000u) {
                                                    puiOffCands.insert(static_cast<int32_t>(ad->imm));
                                                    break;
                                                }
                                            }
                                        }
                                    }
                                }
                            } else if (auto bit = blCallerMap.find(xfn); bit != blCallerMap.end()) {
                                for (uintptr_t cpc : bit->second) {
                                    if (img.funcBounds(cpc).first == playerCtor && cpc >= img.textRange.start + 0x18u) {
                                        auto const [sub, scnt] = img.getInsns(cpc - 0x18u, 6u);
                                        for (size_t j = 0; j < scnt; ++j) {
                                            if (auto const ad = decAddXUimm(sub[j]);
                                                ad && ad->rd == 0 && ad->rn >= 19 && ad->imm >= 0x500u
                                                && ad->imm <= 0x1000u) {
                                                puiOffCands.insert(static_cast<int32_t>(ad->imm));
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (puiOffCands.size() != 1u) {
                        addErr("Player::mPlayerUIContainer_off: expected 1 candidate, got "
                               + std::to_string(puiOffCands.size()));
                    } else {
                        out.playerUiContainerOff = *puiOffCands.begin();
                    }
                }
            }
        }

        // 11c) Player::mContainerManager_off (via Player::deleteContainerManager with 0xC0DE sentinel)
        {
            std::vector<int32_t> dcmOffs;
            for (size_t si = 0; si < plSlots.size(); ++si) {
                uintptr_t const fn = plSlots[si];
                if (!img.isText(fn)) continue;
                auto const [sz, ins, cnt] = img.getFuncInsns(fn, 140u);
                if (sz > 0x240u || !ins) continue;
                bool hasC0de = false;
                for (size_t j = 0; j < cnt; ++j) {
                    if (auto const mv = decMovzW(ins[j]); mv && mv->imm16 == 0xC0DEu) {
                        hasC0de = true;
                        break;
                    }
                }
                if (!hasC0de) continue;
                std::set<int32_t> addOffs;
                std::set<int32_t> ldrOffs;
                size_t const      lim = std::min<size_t>(cnt, 20u);
                for (size_t j = 0; j < lim; ++j) {
                    if (auto const ad = decAddXUimm(ins[j]); ad && ad->rn == 0 && ad->imm >= 0x300u && ad->imm <= 0xC00u) {
                        addOffs.insert(static_cast<int32_t>(ad->imm));
                    }
                    if (auto const dl = decLdrXUimm(ins[j]); dl && dl->rn == 0 && dl->off >= 0x300 && dl->off <= 0xC00) {
                        ldrOffs.insert(dl->off);
                    }
                }
                std::vector<int32_t> paired;
                for (int32_t o : addOffs) {
                    if (ldrOffs.count(o + 8)) paired.push_back(o);
                }
                if (paired.size() == 1u) dcmOffs.push_back(paired[0]);
            }
            if (dcmOffs.size() != 1u) {
                addErr("Player::mContainerManager_off: expected 1 candidate, got " + std::to_string(dcmOffs.size()));
            } else {
                out.playerContainerManagerOff = dcmOffs[0];
            }
        }

        // 11d) 21ContainerManagerModel virtual slots & field offsets
        if (vtables.count("21ContainerManagerModel") && vtables.count("24HudContainerManagerModel")) {
            auto const& cmmSlots = vtables.at("21ContainerManagerModel").slots;
            auto const& hudSlots = vtables.at("24HudContainerManagerModel").slots;

            std::vector<std::pair<int, int32_t>> byteGetters;
            std::vector<std::pair<int, int32_t>> byteSetters;
            size_t const                         lim = std::min<size_t>(cmmSlots.size(), 10u);
            for (size_t si = 0; si < lim; ++si) {
                uintptr_t const fn = cmmSlots[si];
                if (!img.isText(fn)) continue;
                auto const [ins2, cnt2] = img.getInsns(fn, 2u);
                if (cnt2 == 2u && ins2[1] == kInsnRet) {
                    if (auto const dlb = decLdrbUimm(ins2[0]); dlb && dlb->rt == 0 && dlb->rn == 0) {
                        byteGetters.emplace_back(static_cast<int>(si), dlb->off);
                    }
                    if (auto const dsb = decStrbUimm(ins2[0]); dsb && dsb->rt == 1 && dsb->rn == 0) {
                        byteSetters.emplace_back(static_cast<int>(si), dsb->off);
                    }
                }
            }

            std::vector<std::pair<int, int32_t>> gidCands;
            std::vector<std::pair<int, int32_t>> gtypeCands;
            for (auto const& [si, off] : byteGetters) {
                bool hasSetter = false;
                for (auto const& [sSi, sOff] : byteSetters) {
                    if (sSi == si + 1 && sOff == off) {
                        hasSetter = true;
                        break;
                    }
                }
                if (hasSetter) {
                    gidCands.emplace_back(si, off);
                    for (auto const& [ti, toff] : byteGetters) {
                        if (ti == si + 2 && toff == off + 1) {
                            gtypeCands.emplace_back(ti, toff);
                        }
                    }
                }
            }

            std::set<int> pureSlots;
            for (size_t i = 0; i < cmmSlots.size(); ++i) {
                if (!img.isText(cmmSlots[i])) pureSlots.insert(static_cast<int>(i));
            }
            std::vector<int> gicCands;
            for (int si : pureSlots) {
                if (static_cast<size_t>(si + 3) >= hudSlots.size()) continue;
                if (!pureSlots.count(si + 1) || !pureSlots.count(si + 2) || !pureSlots.count(si + 3)) continue;
                uintptr_t const fn0 = hudSlots[static_cast<size_t>(si)];
                uintptr_t const fn3 = hudSlots[static_cast<size_t>(si + 3)];
                if (!img.isText(fn0) || !img.isText(fn3)) continue;
                auto const [ins0, cnt0] = img.getInsns(fn0, 3u);
                auto const [ins3, cnt3] = img.getInsns(fn3, 1u);
                if (cnt0 == 3u && ins0[2] == kInsnRet && cnt3 == 1u && ins3[0] == kInsnRet) {
                    auto const stp0 = decStpXUimm(ins0[0]);
                    auto const str1 = decStrXUimm(ins0[1]);
                    if (stp0 && stp0->rt1 == 31 && stp0->rt2 == 31 && stp0->rn == 8 && stp0->off == 0 && str1
                        && str1->rt == 31 && str1->rn == 8 && str1->off == 0x10) {
                        gicCands.push_back(si);
                    }
                }
            }

            if (gidCands.size() != 1u || gtypeCands.size() != 1u || gicCands.size() != 1u) {
                addErr("ContainerManagerModel slots failed");
            } else {
                out.cmmGetContainerIdSlot   = gidCands[0].first;
                out.cmmContainerIdOff       = gidCands[0].second;
                out.cmmGetContainerTypeSlot = gtypeCands[0].first;
                out.cmmContainerTypeOff     = gtypeCands[0].second;
                out.cmmGetItemCopiesSlot    = gicCands[0];
                out.cmmGetSlotSlot          = gicCands[0] + 2;
            }
        }

        // 11e) 9Container / 9Inventory / 17PlayerUIContainer virtual slots & ItemStack stride/EMPTY_ITEM
        if (vtables.count("9Container") && vtables.count("9Inventory") && vtables.count("17PlayerUIContainer")) {
            auto const& contSlots = vtables.at("9Container").slots;
            auto const& invSlots  = vtables.at("9Inventory").slots;
            auto const& puiSlots  = vtables.at("17PlayerUIContainer").slots;

            struct GetItemCand {
                int       slot;
                int32_t   itemsOff;
                int32_t   sizeofIs;
                uintptr_t emptyVa;
            };
            std::vector<GetItemCand> getItemCands;
            std::vector<int>         getSizeCands;

            for (size_t si = 0; si < contSlots.size(); ++si) {
                if (img.isText(contSlots[si])) continue; // pure virtual only
                if (si >= invSlots.size() || si >= puiSlots.size()) continue;
                uintptr_t const ifn = invSlots[si];
                uintptr_t const pfn = puiSlots[si];
                if (!img.isText(ifn) || !img.isText(pfn)) continue;
                auto const [isz, iins, icnt] = img.getFuncInsns(ifn, 24u);
                auto const [psz, pins, pcnt] = img.getFuncInsns(pfn, 8u);

                // getItem(int)
                if (isz <= 0x60u && iins && icnt >= 10u) {
                    bool hasTbnz31 = false;
                    for (size_t j = 0; j < std::min<size_t>(3u, icnt); ++j) {
                        if (auto const tb = decTbzTbnz(iins[j]); tb && tb->isTbnz && tb->rt == 1 && tb->bit == 31) {
                            hasTbnz31 = true;
                            break;
                        }
                    }
                    int32_t ldpItemsOff = -1;
                    for (size_t j = 0; j < std::min<size_t>(6u, icnt); ++j) {
                        if (auto const d = decLdpXUimm(iins[j]); d && d->rn == 0 && d->off >= 0x100) {
                            ldpItemsOff = d->off;
                            break;
                        }
                    }
                    std::optional<UmaddlOp> um;
                    for (size_t j = 0; j < icnt; ++j) {
                        if (auto const u = decUmaddl(iins[j]); u && u->rd == 0 && u->rn == 1) {
                            um = u;
                            break;
                        }
                    }
                    if (hasTbnz31 && ldpItemsOff >= 0 && um) {
                        int32_t strideVal = -1;
                        for (size_t j = 0; j < icnt; ++j) {
                            if (auto const mv = decMovzW(iins[j]); mv && mv->rd == um->rm && mv->hw == 0) {
                                strideVal = static_cast<int32_t>(mv->imm16);
                            }
                        }
                        uintptr_t emptyVa = 0;
                        for (auto const& hit : img.findAdrpAddTargetsInFunc(ifn, 24u)) {
                            if (hit.rd == 0) emptyVa = hit.va;
                        }
                        getItemCands.push_back(GetItemCand{static_cast<int>(si), ldpItemsOff, strideVal, emptyVa});
                    }
                }

                // getContainerSize()
                if (psz == 8u && pins && pcnt >= 2u && pins[1] == kInsnRet) {
                    if (auto const dlw = decLdrWUimm(pins[0]); dlw && dlw->rt == 0 && dlw->rn == 0 && dlw->off >= 0x100) {
                        bool hasInvLdp = false;
                        for (size_t j = 0; j < std::min<size_t>(4u, icnt); ++j) {
                            if (auto const d = decLdpXUimm(iins[j]); d && d->rn == 0 && d->off >= 0x100) {
                                hasInvLdp = true;
                                break;
                            }
                        }
                        if (hasInvLdp && si + 1u < puiSlots.size()) {
                            auto const [nxtIns, nxtCnt] = img.getInsns(puiSlots[si + 1u], 2u);
                            if (nxtCnt == 2u && nxtIns[1] == kInsnRet) {
                                if (auto const mz = decMovzW(nxtIns[0]); mz && mz->rd == 0 && mz->imm16 == 64u && mz->hw == 0) {
                                    getSizeCands.push_back(static_cast<int>(si));
                                }
                            }
                        }
                    }
                }
            }

            if (getItemCands.size() != 1u || getSizeCands.size() != 1u) {
                addErr("Container::getItem / getContainerSize failed");
            } else {
                out.containerGetItemSlot = getItemCands[0].slot;
                out.containerItemsOff    = getItemCands[0].itemsOff;
                out.sizeofItemStack      = getItemCands[0].sizeofIs;
                out.emptyItemVa          = getItemCands[0].emptyVa;
                out.containerGetSizeSlot = getSizeCands[0];
            }
        }

        // 11f) ItemStackBase / ItemStack / Item field offsets
        if (vtables.count("13ItemStackBase") && vtables.count("9ItemStack") && vtables.count("4Item")) {
            auto const& isbSlots  = vtables.at("13ItemStackBase").slots;
            auto const& isSlots   = vtables.at("9ItemStack").slots;
            auto const& itemSlots = vtables.at("4Item").slots;

            struct DebugCand {
                int                                      slot;
                uintptr_t                                fn;
                std::unordered_map<std::string, uintptr_t> strPcs;
            };
            std::vector<DebugCand> debugCands;
            for (size_t si = 0; si < isbSlots.size(); ++si) {
                uintptr_t const fn = isbSlots[si];
                if (!img.isText(fn)) continue;
                std::unordered_map<std::string, uintptr_t> strPcs;
                for (auto const& hit : img.findAdrpAddTargetsInFunc(fn, 600u)) {
                    auto const s = img.readRodataCstr(hit.va, 32u);
                    if (!s) continue;
                    if (*s == "mItem = " || *s == ", id = " || *s == ", mCount = " || *s == ", mAuxValue = ") {
                        strPcs.try_emplace(*s, hit.pc);
                    }
                }
                if (strPcs.count("mItem = ") && strPcs.count(", id = ") && strPcs.count(", mCount = ")
                    && strPcs.count(", mAuxValue = ")) {
                    debugCands.push_back(DebugCand{static_cast<int>(si), fn, std::move(strPcs)});
                }
            }

            if (debugCands.size() != 1u) {
                addErr("ItemStackBase::toDebugString: expected 1 candidate, got " + std::to_string(debugCands.size()));
            } else {
                auto const& spcs = debugCands[0].strPcs;

                int32_t mValidOff = -1;
                int32_t mItemOff  = -1;
                {
                    uintptr_t const base     = spcs.at(", id = ");
                    auto const [subId, scnt] = img.getInsns(base, 16u);
                    for (size_t k = 0; k < scnt; ++k) {
                        uint32_t const w = subId[k];
                        if (mValidOff < 0) {
                            if (auto const dlb = decLdrbUimm(w); dlb && dlb->rn >= 19 && dlb->off >= 0x10 && dlb->off <= 0x40) {
                                mValidOff = dlb->off;
                            }
                        }
                        if (mItemOff < 0) {
                            if (auto const dlx = decLdrXUimm(w); dlx && dlx->rn >= 19 && dlx->off >= 0x8 && dlx->off <= 0x20) {
                                mItemOff = dlx->off;
                            }
                        }
                    }
                }

                int32_t mCountOff = -1;
                {
                    auto const [subCnt, scnt] = img.getInsns(spcs.at(", mCount = "), 10u);
                    for (size_t k = 0; k < scnt; ++k) {
                        if (auto const dlb = decLdrbUimm(subCnt[k]);
                            dlb && dlb->rt == 0 && dlb->rn >= 19 && dlb->off >= 0x10 && dlb->off <= 0x40) {
                            mCountOff = dlb->off;
                            break;
                        }
                    }
                }

                uintptr_t getNameFn = 0;
                {
                    uintptr_t const          base    = spcs.at("mItem = ");
                    auto const [subMi, scnt]         = img.getInsns(base, 16u);
                    std::vector<uintptr_t>   blsMi;
                    for (size_t k = 0; k < scnt; ++k) {
                        if (auto const br = decBBl(subMi[k], base + k * 4u); br && br->isBl) {
                            blsMi.push_back(br->target);
                        }
                    }
                    if (blsMi.size() >= 2u) getNameFn = blsMi[1];
                }

                int32_t mNetIdOff = -1;
                if (isbSlots.size() > 5u && isSlots.size() > 5u) {
                    uintptr_t const isbSetNull      = isbSlots[5];
                    uintptr_t const isSetNull       = isSlots[5];
                    auto const [isz, isnIns, iscnt] = img.getFuncInsns(isSetNull, 80u);
                    (void)isz;
                    bool seenIsbCall = false;
                    for (size_t k = 0; k < iscnt; ++k) {
                        uint32_t const w = isnIns[k];
                        if (auto const br = decBBl(w, isSetNull + k * 4u); br && br->isBl && br->target == isbSetNull) {
                            seenIsbCall = true;
                            continue;
                        }
                        if (seenIsbCall) {
                            if (auto const ad = decAddXUimm(w); ad && ad->rn >= 19 && ad->imm >= 0x70u && ad->imm <= 0x90u) {
                                mNetIdOff = static_cast<int32_t>(ad->imm);
                                break;
                            }
                        }
                    }
                }

                if (mNetIdOff < 0) addErr("ItemStack net ID variant not resolved");
                if (mItemOff < 0 || mCountOff < 0 || mValidOff < 0 || getNameFn == 0) {
                    addErr("ItemStackBase / ItemStack field decode incomplete");
                } else {
                    out.itemStackItemOff         = mItemOff;
                    out.itemStackCountOff        = mCountOff;
                    out.itemStackValidOff        = mValidOff;
                    out.itemStackNetIdVariantOff = mNetIdOff;

                    // Trace ItemStackBase::getName -> Item::buildDescriptionName (3rd blr) -> Item::buildDescriptionId (1st blr)
                    auto const gnVoffs = img.extractBlrVoffs(getNameFn, 100u);
                    if (gnVoffs.size() < 3u) {
                        addErr("ItemStackBase::getName expected >=3 blr voffs");
                    } else {
                        size_t const sBuildDescName = static_cast<size_t>(gnVoffs[2] / 8);
                        if (sBuildDescName >= itemSlots.size()) {
                            addErr("Item::buildDescriptionName slot out of range");
                        } else {
                            auto const bdnVoffs = img.extractBlrVoffs(itemSlots[sBuildDescName], 120u);
                            if (bdnVoffs.empty() || static_cast<size_t>(bdnVoffs[0] / 8) >= itemSlots.size()) {
                                addErr("Item::buildDescriptionId slot not found");
                            } else {
                                uintptr_t const bdiFn           = itemSlots[static_cast<size_t>(bdnVoffs[0] / 8)];
                                auto const [bsz, bdiIns, bdicnt] = img.getFuncInsns(bdiFn, 24u);
                                (void)bsz;
                                int32_t      descOff = -1;
                                size_t const dLim    = std::min<size_t>(12u, bdicnt);
                                for (size_t k = 0; k + 1u < dLim; ++k) {
                                    if (auto const dlb = decLdrbUimm(bdiIns[k]);
                                        dlb && dlb->rn == 0 && dlb->off >= 0x70 && dlb->off <= 0x120) {
                                        if (auto const dlx = decLdrXUimm(bdiIns[k + 1u]);
                                            dlx && dlx->rn == 0 && dlx->off == dlb->off + 8) {
                                            descOff = dlb->off;
                                            break;
                                        }
                                    }
                                }

                                // Decode Item::mNamespace & Item::mFullName from Item::Item ctor (largest xref to 4Item)
                                uintptr_t itemCtorFn = 0;
                                size_t    itemCtorSz = 0;
                                if (auto it = xrefMap.find(out.vtableItem); it != xrefMap.end()) {
                                    for (uintptr_t x : it->second) {
                                        auto const [st, en] = img.funcBounds(x);
                                        if (en > st && static_cast<size_t>(en - st) > itemCtorSz) {
                                            itemCtorSz = static_cast<size_t>(en - st);
                                            itemCtorFn = st;
                                        }
                                    }
                                }
                                int32_t nsOff   = -1;
                                int32_t fullOff = -1;
                                if (itemCtorFn != 0 && descOff >= 0) {
                                    auto const [csz, cIns, ccnt] = img.getFuncInsns(itemCtorFn, 160u);
                                    (void)csz;
                                    for (size_t k = 0; k < ccnt; ++k) {
                                        uint32_t const w = cIns[k];
                                        if (auto const sq = decStrQPre(w);
                                            sq && sq->off > descOff && sq->off >= 0xC0 && sq->off <= 0x110) {
                                            fullOff = sq->off;
                                        }
                                        if (auto const sx = decStrXPre(w); sx && sx->off == descOff + 0x41) {
                                            nsOff = descOff + 0x40;
                                        }
                                        if (auto const dlb = decLdrbUimm(w);
                                            dlb && dlb->rn >= 19 && dlb->off == descOff + 0x40) {
                                            nsOff = dlb->off;
                                        }
                                    }
                                }

                                if (descOff < 0 || nsOff < 0 || (nsOff - (descOff + 0x18)) != 0x28) {
                                    addErr("Item string field decode failed");
                                } else {
                                    out.itemRawNameIdOff = descOff + 0x18;
                                    out.itemFullNameOff  = (fullOff >= 0) ? fullOff : (nsOff + 0x18);
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 10B. Cereal ItemStackRequestPacket in-memory layout (1.26.40+)
    // -------------------------------------------------------------------------
    out.isrIsCereal = !hitsIsrPayload.empty();
    if (out.isrIsCereal) {
        if (out.vtableItemStackRequestPacket == 0) {
            addErr("Cereal ItemStackRequestPacket vtable missing");
        } else {
            auto const decodeBlTgt = [](uint32_t w, uintptr_t pc) noexcept -> uintptr_t {
                if ((w & 0xFC000000u) != 0x94000000u) return 0;
                return static_cast<uintptr_t>(static_cast<int64_t>(pc) + signExt(w & 0x03FFFFFFu, 26) * 4);
            };
            auto const readRodataStr = [&img](uintptr_t va) -> std::string_view {
                if (!img.isRodata(va)) return {};
                auto const* p = reinterpret_cast<char const*>(va);
                size_t      n = 0;
                while (n < 32u && img.isRodata(va + n) && p[n] != '\0') {
                    auto const c = static_cast<unsigned char>(p[n]);
                    if (c < 32u || c >= 127u) return {};
                    ++n;
                }
                if (n == 0 || n >= 32u || !img.isRodata(va + n) || p[n] != '\0') return {};
                return std::string_view(p, n);
            };

            uintptr_t const dtor0 = static_cast<uintptr_t>(img.readRelroU64(out.vtableItemStackRequestPacket));
            uintptr_t       elemDtor = 0;
            if (img.isText(dtor0)) {
                auto const [ins, cnt] = img.getInsns(dtor0, 32u);
                for (size_t i = 0; i < cnt; ++i) {
                    uint32_t const w = ins[i];
                    if (out.isrRequestsOff < 0) {
                        if (auto const dl = decLdrXUimm(w); dl && dl->rn == 0 && dl->off >= 0x20 && dl->off <= 0x80) {
                            out.isrRequestsOff = dl->off;
                        }
                    }
                    if (out.isrRequestStride < 0 && (w & 0xFFC00000u) == 0xD1000000u) {
                        uint8_t const  rd  = static_cast<uint8_t>(w & 0x1Fu);
                        uint8_t const  rn  = static_cast<uint8_t>((w >> 5) & 0x1Fu);
                        int32_t const  imm = static_cast<int32_t>((w >> 10) & 0xFFFu);
                        if (rd == rn && rd != 31u && imm >= 0x20 && imm <= 0x200) {
                            out.isrRequestStride = imm;
                        }
                    }
                    if (out.isrRequestStride > 0 && elemDtor == 0) {
                        uintptr_t const tgt = decodeBlTgt(w, dtor0 + i * 4u);
                        if (img.isText(tgt)) elemDtor = tgt;
                    }
                }
            }

            if (img.isText(elemDtor)) {
                auto const [ins, cnt] = img.getInsns(elemDtor, 96u);
                size_t cmnIdx         = cnt;
                for (size_t i = 0; i < cnt; ++i) {
                    if (ins[i] == 0x3100051Fu) { // cmn w8, #1
                        cmnIdx = i;
                        break;
                    }
                }
                if (cmnIdx < cnt && cmnIdx >= 2u) {
                    int32_t idxSimm = 0;
                    uint32_t const prev = ins[cmnIdx - 1u];
                    if ((prev & 0xFFE00C00u) == 0xB8400000u) { // ldur w?, [x?, #simm9]
                        idxSimm = static_cast<int32_t>(signExt((prev >> 12) & 0x1FFu, 9));
                    }
                    for (size_t k = cmnIdx; k-- > 0;) {
                        uint32_t const w = ins[k];
                        if (out.isrActionVariantStride < 0 && (w & 0xFFC00000u) == 0xD1000000u) {
                            int32_t const imm = static_cast<int32_t>((w >> 10) & 0xFFFu);
                            if (imm >= 0x30 && imm <= 0x200) {
                                out.isrActionVariantStride = imm;
                            }
                        }
                        if (out.isrDataActionsOff < 0 && k + 1u < cmnIdx) {
                            if (auto const dl = decLdrXUimm(w); dl && dl->rn == 19 && dl->off >= 0x08 && dl->off < 0x28) {
                                if (auto const cbz = decCbzX(ins[k + 1u]); cbz && cbz->first == dl->rt) {
                                    out.isrDataActionsOff = dl->off;
                                }
                            }
                        }
                        if (out.isrActionVariantStride > 0 && out.isrDataActionsOff >= 0) break;
                    }
                    if (out.isrActionVariantStride > 0 && idxSimm < 0) {
                        out.isrActionVariantIndexOff = out.isrActionVariantStride + idxSimm;
                    }
                    for (size_t i = cmnIdx; i + 1u < cnt && i < cmnIdx + 24u; ++i) {
                        if (ins[i] == 0xAA1303E0u) { // mov x0, x19
                            uintptr_t const cidDtor = decodeBlTgt(ins[i + 1u], elemDtor + (i + 1u) * 4u);
                            if (img.isText(cidDtor)) {
                                auto const [cins, ccnt] = img.getInsns(cidDtor, 16u);
                                for (size_t j = 0; j < ccnt; ++j) {
                                    if ((cins[j] & 0xFFC003FFu) == 0xB900001Fu) { // str wzr, [x0, #imm]
                                        out.isrDataClientIdOff = static_cast<int32_t>(((cins[j] >> 10) & 0xFFFu) * 4u);
                                        break;
                                    }
                                }
                            }
                            break;
                        }
                    }
                }
            }

            // Decode Take/Place/Swap/Drop/Destroy/Consume Source & Destination offsets + SlotInfoData::mNetIdVariant
            for (size_t idx = 0; idx < 6; ++idx) {
                auto const pcs = collectXrefs(hitsIsrActions[idx]);
                if (pcs.empty()) continue;
                uintptr_t const startVa = pcs.front();
                auto const [ins, cnt]   = img.getInsns(startVa, 800u);
                for (size_t i = 0; i + 1u < cnt; ++i) {
                    auto const ap = decAdrp(ins[i], startVa + i * 4u);
                    if (!ap) continue;
                    uint32_t const w2 = ins[i + 1u];
                    if ((w2 & 0xFF800000u) != 0x91000000u || ((w2 >> 5) & 0x1Fu) != ap->rd) continue;
                    uint32_t imm12 = (w2 >> 10) & 0xFFFu;
                    if (((w2 >> 22) & 1u) != 0u) imm12 <<= 12;
                    std::string_view const s = readRodataStr(ap->page + imm12);
                    bool const isSrc = (s == "Source");
                    bool const isDst = (s == "Destination");
                    if (!isSrc && !isDst) continue;
                    if (isSrc && out.isrActionSrcOff[idx] >= 0) continue;
                    if (isDst && out.isrActionDstOff[idx] >= 0) continue;

                    std::vector<uintptr_t> adrTargets;
                    for (size_t k = i + 16u; k < cnt && k < i + 44u; ++k) {
                        if (auto const a = decAdr(ins[k], startVa + k * 4u)) {
                            if (img.isText(a->page)) adrTargets.push_back(a->page);
                        }
                    }
                    int32_t fieldOff = -1;
                    size_t const scanBegin = (adrTargets.size() > 2u) ? (adrTargets.size() - 2u) : 0u;
                    for (size_t ti = adrTargets.size(); ti-- > scanBegin;) {
                        uintptr_t const tgt = adrTargets[ti];
                        auto const [gins, gcnt] = img.getInsns(tgt, 144u);
                        for (size_t g = 0; g < gcnt; ++g) {
                            uint32_t const gi = gins[g];
                            if (fieldOff < 0) {
                                // Getter: add x11, x0, #imm12 followed within 5 insns by str x11, [x8]
                                if ((gi & 0xFFC003FFu) == 0x9100000Bu) {
                                    bool hasStr = false;
                                    for (size_t n = 1; n <= 5u && g + n < gcnt; ++n) {
                                        if (gins[g + n] == 0xF900010Bu) {
                                            hasStr = true;
                                            break;
                                        }
                                    }
                                    if (hasStr) {
                                        fieldOff = static_cast<int32_t>((gi >> 10) & 0xFFFu);
                                    }
                                } else if (gi == 0xF9000100u) { // str x0, [x8] (offset 0)
                                    fieldOff = 0;
                                }
                            }
                            // Setter: add x0, x20, #sum; add x1, x19, #netOff; str x8, [x20, #fOff]
                            if (g + 2u < gcnt && (gi & 0xFFC003FFu) == 0x91000280u) {
                                uint32_t const i2 = gins[g + 1u];
                                uint32_t const i3 = gins[g + 2u];
                                if ((i2 & 0xFFC003FFu) == 0x91000261u && (i3 & 0xFFC003FFu) == 0xF9000288u) {
                                    int32_t const fOff   = static_cast<int32_t>(((i3 >> 10) & 0xFFFu) * 8u);
                                    int32_t const netOff = static_cast<int32_t>((i2 >> 10) & 0xFFFu);
                                    int32_t const sumOff = static_cast<int32_t>((gi >> 10) & 0xFFFu);
                                    if (sumOff == fOff + netOff) {
                                        if (fieldOff < 0) fieldOff = fOff;
                                        if (out.isrSlotNetIdVariantOff < 0) out.isrSlotNetIdVariantOff = netOff;
                                    }
                                }
                            }
                            if (fieldOff >= 0 && out.isrSlotNetIdVariantOff >= 0) break;
                        }
                        if (fieldOff >= 0 && out.isrSlotNetIdVariantOff >= 0) break;
                    }
                    if (fieldOff >= 0) {
                        if (isSrc) out.isrActionSrcOff[idx] = fieldOff;
                        else out.isrActionDstOff[idx] = fieldOff;
                    }
                }
            }

            if (out.isrRequestsOff < 0 || out.isrRequestStride <= 0 || out.isrDataClientIdOff < 0
                || out.isrDataActionsOff < 0 || out.isrActionVariantStride <= 0 || out.isrActionVariantIndexOff < 0
                || out.isrSlotNetIdVariantOff < 0 || out.isrActionSrcOff[0] < 0 || out.isrActionDstOff[0] < 0
                || out.isrActionSrcOff[1] < 0 || out.isrActionDstOff[1] < 0 || out.isrActionSrcOff[2] < 0
                || out.isrActionDstOff[2] < 0 || out.isrActionSrcOff[3] < 0 || out.isrActionSrcOff[4] < 0
                || out.isrActionSrcOff[5] < 0) {
                addErr("Cereal ItemStackRequestPacket layout decode incomplete");
            }
        }
    }

    // =========================================================================
    // Final strict bounds validation & per-feature availability flags
    // =========================================================================
    out.canHookUpdate = out.isValidCodePtr(out.ciUpdateVa);

    out.canWorld = out.canHookUpdate && out.isValidCodePtr(out.ciGetLocalPlayerVa)
                && out.isValidCodePtr(out.ciGetTopScreenNameVa) && out.isValidCodePtr(out.ciIsInGameVa)
                && out.isValidCodePtr(out.ciIsShowingMenuVa) && out.isValidCodePtr(out.ciGetCurrentInputModeVa)
                && GameAnchors::isValidFieldOff(out.ciMinecraftGameOff)
                && GameAnchors::isValidFieldOff(out.mgMouseGrabbedOff)
                && GameAnchors::isValidFieldOff(out.actorStateVectorOff)
                && GameAnchors::isValidFieldOff(out.actorRotationOff)
                && GameAnchors::isValidFieldOff(out.playerSuppliesOff)
                && GameAnchors::isValidFieldOff(out.playerInventorySelectedOff);

    bool const hasSource = out.canWorld && out.vtableBlockSource && out.isValidCodePtr(out.actorGetDimensionBlockSourceVa);
    out.levelTick = hasSource && out.isValidCodePtr(out.blockSourceGetLevelVa)
                 && out.isValidCodePtr(out.levelGetCurrentTickVa) && out.levelGetCurrentTickSlot >= 0
                 && out.levelGetLevelDataVoff > 0 && GameAnchors::isValidFieldOff(out.levelDataCurrentTickOff);
    out.dimension = hasSource && out.isValidCodePtr(out.blockSourceGetDimensionIdVa)
                 && GameAnchors::isValidFieldOff(out.blockSourceDimensionOff);
    if (!out.levelTick) out.notes.emplace_back("world.levelTick: incomplete Level or BlockSource anchors");
    if (!out.dimension) out.notes.emplace_back("world.dimension: incomplete BlockSource or Dimension anchors");
    out.hasHitResult = out.canWorld && validHitStorage(out);
    out.hasBlockInspect = hasSource && out.blockSourceGetBlockSlot >= 0 && out.isValidCodePtr(out.blockSourceGetBlockVa)
                       && GameAnchors::isValidFieldOff(out.blockBlockTypeOff)
                       && GameAnchors::isValidFieldOff(out.blockTypeNameOff)
                       && (out.isValidCodePtr(out.blockIsAirVa) || out.isValidCodePtr(out.blockTypeIsAirVa)
                           || out.blockAirHash == kAirHash);
    out.hasWorldTarget = out.hasHitResult;
    out.hasDigVerify   = out.hasHitResult && out.hasBlockInspect;
    if (!out.hasHitResult) out.notes.emplace_back("world.target: incomplete HitResultComponent anchors");
    if (!out.hasBlockInspect) out.notes.emplace_back("world.target: incomplete ScriptBlock or BlockSource anchors");

    out.canSlot = out.canHookUpdate && out.isValidCodePtr(out.ciGetLocalPlayerVa)
               && GameAnchors::isValidFieldOff(out.playerSuppliesOff)
               && GameAnchors::isValidFieldOff(out.playerInventorySelectedOff);

    out.canLook = out.canHookUpdate && out.isValidCodePtr(out.ciGetLocalPlayerVa)
               && GameAnchors::isValidFieldOff(out.actorRotationOff)
               && out.isValidCodePtr(out.lpLocalPlayerTurnVa)
               && out.isValidCodePtr(out.lpApplyTurnDeltaVa);

    out.canTimeScale = out.canHookUpdate && GameAnchors::isValidFieldOff(out.ciMinecraftOff)
                    && GameAnchors::isValidFieldOff(out.mcSimTimerOff)
                    && GameAnchors::isValidFieldOff(out.timerTimeScaleOff)
                    && GameAnchors::isValidFieldOff(out.timerTicksPerSecondOff)
                    && out.isValidCodePtr(out.mcSetSimTimePauseVa)
                    && out.isValidCodePtr(out.mcGetSimPausedVa);

    out.canJoin = out.canHookUpdate && out.isValidCodePtr(out.ciRequestLeaveGameVa)
               && out.isValidCodePtr(out.ciIsLeaveGameDoneVa)
               && out.isValidCodePtr(out.ciConnectToThirdPartyVa)
               && out.isValidCodePtr(out.ciGetTopScreenNameVa)
               && out.isValidCodePtr(out.ciIsInGameVa);

    out.canSettings = out.canHookUpdate && out.isValidCodePtr(out.ciGetOptionsVa)
                   && out.isValidCodePtr(out.optionsGetVa)
                   && out.isValidCodePtr(out.optionsGetViewDistanceChunksVa)
                   && out.isValidCodePtr(out.ciUpdateChunkRadiusVa)
                   && out.isValidCodePtr(out.optionNotifyValueChangedVa)
                   && GameAnchors::isValidFieldOff(out.intOptionValueOff)
                   && GameAnchors::isValidFieldOff(out.intOptionHasClampValuesOff)
                   && GameAnchors::isValidFieldOff(out.intOptionValuesOff)
                   && GameAnchors::isValidFieldOff(out.intOptionObserverOff)
                   && out.optIdViewDistance >= 0;

    out.canInput = out.canHookUpdate && out.isValidCodePtr(out.ciGetLocalPlayerVa)
                && out.isValidCodePtr(out.ciIsInGameVa) && out.isValidCodePtr(out.ciIsShowingMenuVa)
                && out.isValidCodePtr(out.ciusTickVa) && out.rawMoveInputEnttHash != 0
                && out.rawMoveInputSizeof > 0 && GameAnchors::isValidFieldOff(out.rawMoveInputFlagValuesOff)
                && GameAnchors::isValidFieldOff(out.rawMoveInputAnalogMoveVectorOff)
                && GameAnchors::isValidFieldOff(out.actorEnttRegistryOff)
                && GameAnchors::isValidFieldOff(out.actorEnttEntityOff)
                && GameAnchors::isValidFieldOff(out.enttBucketsBeginOff)
                && GameAnchors::isValidFieldOff(out.enttBucketsEndOff)
                && GameAnchors::isValidFieldOff(out.enttNodesBeginOff)
                && GameAnchors::isValidFieldOff(out.enttNodesEndOff)
                && GameAnchors::isValidFieldOff(out.enttSparsePagesOff)
                && GameAnchors::isValidFieldOff(out.enttDensePagesOff)
                && out.moveFlagUp >= 0 && out.moveFlagDown >= 0 && out.moveFlagLeft >= 0 && out.moveFlagRight >= 0
                && out.moveFlagJump >= 0 && out.moveFlagSneak >= 0 && out.moveFlagSprint >= 0;

    out.canAction = out.canHookUpdate && out.isValidCodePtr(out.ciGetLocalPlayerVa)
                 && out.isValidCodePtr(out.lpSwingVa) && out.isValidCodePtr(out.mihBtnTogglePerspectiveVa)
                 && out.isValidCodePtr(out.mihBtnDropVa) && out.isValidCodePtr(out.mihBtnDropAllVa)
                 && out.isValidCodePtr(out.mihBtnInventoryVa) && out.isValidCodePtr(out.mihBtnPauseVa);

    out.canButton = out.canHookUpdate && out.isValidCodePtr(out.ciGetLocalPlayerVa)
                 && out.isValidCodePtr(out.mihBtnAttackDownVa) && out.isValidCodePtr(out.mihBtnUseDownVa)
                 && out.isValidCodePtr(out.mihBtnPickDownVa);

    out.canJsonUi = out.canHookUpdate && out.isValidCodePtr(out.ciGetCurrentSceneStackVa)
                 && out.isValidCodePtr(out.sceneStackGetTopSceneVa) && out.vtableUIScene != 0
                 && out.vtableOreUIScene != 0 && GameAnchors::isValidFieldOff(out.uiSceneScreenViewOff)
                 && GameAnchors::isValidFieldOff(out.screenViewSizeOff)
                 && GameAnchors::isValidFieldOff(out.screenViewVisualTreeOff)
                 && GameAnchors::isValidFieldOff(out.visualTreeRootControlOff)
                 && GameAnchors::isValidFieldOff(out.uiControlNameOff)
                 && GameAnchors::isValidFieldOff(out.uiControlChildrenOff)
                 && GameAnchors::isValidFieldOff(out.uiControlComponentsOff)
                 && GameAnchors::isValidFieldOff(out.uiControlFlagsOff)
                 && GameAnchors::isValidFieldOff(out.uiControlCachedPosOff)
                 && GameAnchors::isValidFieldOff(out.uiControlPosOff)
                 && GameAnchors::isValidFieldOff(out.uiControlSizeOff)
                 && out.uiControlVisibleBitsLsb >= 0 && out.uiControlVisibleBitsMask != 0
                 && GameAnchors::isValidFieldOff(out.textComponentTextOff) && out.vtableTextComponent != 0;

    out.canSend = out.canHookUpdate && out.isValidCodePtr(out.ciGetLocalPlayerVa)
               && out.isValidCodePtr(out.lpSendNetworkPacketVa) && out.isValidCodePtr(out.mcCreatePacketVa)
               && out.vtableReadOnlyBinaryStream != 0 && out.vtableBinaryStream != 0 && out.pktGetIdSlot >= 0
               && out.pktGetNameSlot >= 0 && out.pktReadPlainSlot >= 0 && out.pktWritePlainSlot >= 0;

    out.canTap = out.canHookUpdate && out.isValidCodePtr(out.ciGetPacketSenderVa)
              && out.isValidCodePtr(out.nsSendVa) && out.isValidCodePtr(out.nsSendInternalVa)
              && out.isValidCodePtr(out.nsRunEventsVa) && out.isValidCodePtr(out.nsOnConnectionClosedVa)
              && out.isValidCodePtr(out.bnpReceivePacketVa) && out.isValidCodePtr(out.lpsSendVa)
              && out.isValidCodePtr(out.lpsSendToVa) && out.isValidCodePtr(out.lpsSendToServerVa)
              && out.isValidCodePtr(out.lpsSendToClientUserVa) && out.isValidCodePtr(out.lpsSendToClientIdVa)
              && out.isValidCodePtr(out.lpsSendToClientsVa) && out.isValidCodePtr(out.lpsSendBroadcastVa)
              && out.isValidCodePtr(out.lpsSendBroadcastExceptVa)
              && GameAnchors::isValidFieldOff(out.ciPacketSenderOff)
              && GameAnchors::isValidFieldOff(out.lpsNetworkPtrOff)
              && GameAnchors::isValidFieldOff(out.lpsNetworkTagOff)
              && GameAnchors::isValidFieldOff(out.cnsToNsOff)
              && GameAnchors::isValidFieldOff(out.nsReflectionCtxOff)
              && GameAnchors::isValidFieldOff(out.nsConnectionsMutexOff)
              && GameAnchors::isValidFieldOff(out.nsConnectionsOff)
              && GameAnchors::isValidFieldOff(out.netConnTypeOff)
              && GameAnchors::isValidFieldOff(out.netConnBatchedPeerOff)
              && out.vtableBinaryStream != 0 && out.vtableReadOnlyBinaryStream != 0 && out.pktGetIdSlot >= 0
              && out.pktGetNameSlot >= 0 && out.pktWritePlainSlot >= 0 && out.pktReadPlainSlot >= 0;

    bool const isrCerealOk = !out.isrIsCereal
                          || (GameAnchors::isValidFieldOff(out.isrRequestsOff) && out.isrRequestStride > 0
                              && GameAnchors::isValidFieldOff(out.isrDataClientIdOff)
                              && GameAnchors::isValidFieldOff(out.isrDataActionsOff) && out.isrActionVariantStride > 0
                              && GameAnchors::isValidFieldOff(out.isrActionVariantIndexOff)
                              && GameAnchors::isValidFieldOff(out.isrSlotNetIdVariantOff)
                              && out.isrActionSrcOff[0] >= 0 && out.isrActionDstOff[0] >= 0
                              && out.isrActionSrcOff[1] >= 0 && out.isrActionDstOff[1] >= 0
                              && out.isrActionSrcOff[2] >= 0 && out.isrActionDstOff[2] >= 0
                              && out.isrActionSrcOff[3] >= 0 && out.isrActionSrcOff[4] >= 0
                              && out.isrActionSrcOff[5] >= 0);

    auto stackField = [&](int off, int size) {
        return GameAnchors::isValidFieldOff(off) && off + size <= out.sizeofItemStack;
    };
    out.hasHeldItem = out.canSlot && out.vtableInventory && out.containerGetItemSlot >= 0 && out.containerGetSizeSlot >= 0
                   && GameAnchors::isValidFieldOff(out.playerInventoryInventoryOff)
                   && GameAnchors::isValidFieldOff(out.itemRawNameIdOff)
                   && stackField(out.itemStackItemOff, 8) && stackField(out.itemStackValidOff, 1)
                   && stackField(out.itemStackCountOff, 1)
                   && (out.itemStackNetIdVariantOff < 0 || stackField(out.itemStackNetIdVariantOff, 20));
    if (!out.hasHeldItem) out.notes.emplace_back("world.heldItem: incomplete inventory read anchors");

    out.canStack = out.canSend && isrCerealOk && out.isValidCodePtr(out.cnhHandleItemStackResponseVa)
                && GameAnchors::isValidFieldOff(out.isrResponsesOff)
                && GameAnchors::isValidFieldOff(out.playerSuppliesOff)
                && GameAnchors::isValidFieldOff(out.playerInventoryInventoryOff)
                && GameAnchors::isValidFieldOff(out.playerUiContainerOff)
                && GameAnchors::isValidFieldOff(out.playerContainerManagerOff)
                && out.cmmGetContainerIdSlot >= 0 && out.cmmGetContainerTypeSlot >= 0
                && out.cmmGetItemCopiesSlot >= 0 && out.cmmGetSlotSlot >= 0
                && GameAnchors::isValidFieldOff(out.cmmContainerIdOff)
                && GameAnchors::isValidFieldOff(out.cmmContainerTypeOff)
                && out.containerGetItemSlot >= 0 && out.containerGetSizeSlot >= 0
                && GameAnchors::isValidFieldOff(out.containerItemsOff) && out.sizeofItemStack > 0
                && out.emptyItemVa != 0 && GameAnchors::isValidFieldOff(out.itemStackItemOff)
                && GameAnchors::isValidFieldOff(out.itemStackCountOff)
                && GameAnchors::isValidFieldOff(out.itemStackValidOff)
                && GameAnchors::isValidFieldOff(out.itemStackNetIdVariantOff)
                && GameAnchors::isValidFieldOff(out.itemRawNameIdOff)
                && GameAnchors::isValidFieldOff(out.itemFullNameOff);

    out.resolveMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    return out;
}

} // namespace

#ifndef BEDD_OFFLINE_ELF_LOADER

GameAnchors resolveGameAnchors(std::atomic<bool> const* cancelled) {
    auto const t0 = std::chrono::steady_clock::now();

    RuntimeImage img;
    img.cxaPureVirtual    = reinterpret_cast<uintptr_t>(::dlsym(RTLD_DEFAULT, "__cxa_pure_virtual"));
    img.cxaDeletedVirtual = reinterpret_cast<uintptr_t>(::dlsym(RTLD_DEFAULT, "__cxa_deleted_virtual"));
    ::dl_iterate_phdr(&phdrCallback, &img);

    if (!img.found) {
        GameAnchors out;
        out.notes.emplace_back("libminecraftpe.so not loaded in process");
        out.resolveMs =
            std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        return out;
    }

    return resolveGameAnchorsFromImage(img, t0, cancelled);
}

#else

GameAnchors resolveGameAnchors(std::atomic<bool> const*) {
    GameAnchors out;
    out.notes.emplace_back("resolveGameAnchors() unavailable in BEDD_OFFLINE_ELF_LOADER build");
    return out;
}

GameAnchors resolveGameAnchorsFromFile(std::string const& elfPath) {
    auto const     t0 = std::chrono::steady_clock::now();
    MappedElfImage mapped;
    RuntimeImage   img;
    std::string    err;
    if (!loadOfflineElf64(elfPath, mapped, img, err)) {
        GameAnchors out;
        out.mcpePath = elfPath;
        out.errors.push_back(std::move(err));
        out.resolveMs =
            std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        return out;
    }
    return resolveGameAnchorsFromImage(img, t0);
}

#endif

bool GameAnchors::probeHitResult(void const* player, AndroidHitResult& hit) const noexcept {
    if (!hasHitResult || !validHitStorage(*this)) return false;
    auto sane = [](uintptr_t p) { return (p & 0x00ffffffffffffffULL) >= 0x10000 && !(p & 7); };
    auto read = []<class T = uintptr_t>(uintptr_t p, size_t off, T = {}) {
        T value;
        std::memcpy(&value, reinterpret_cast<void const*>(p + off), sizeof(value));
        return value;
    };
    auto count = [&](uintptr_t begin, uintptr_t end, size_t stride, size_t limit) -> size_t {
        if (!sane(begin) || end <= begin || (end - begin) % stride || (end - begin) / stride > limit) return 0;
        return (end - begin) / stride;
    };
    auto const lp = reinterpret_cast<uintptr_t>(player);
    if (!sane(lp)) return false;
    auto const reg = read(lp, actorEnttRegistryOff);
    if (!sane(reg)) return false;
    auto const entity = read(lp, actorEnttEntityOff, 0u);
    auto const buckets = read(reg, enttBucketsBeginOff), nodes = read(reg, enttNodesBeginOff);
    auto const nb = count(buckets, read(reg, enttBucketsEndOff), 8, 1u << 20);
    auto const nn = count(nodes, read(reg, enttNodesEndOff), 32, 1u << 20);
    if (!nn || !nb || (nb & (nb - 1))) return false;
    auto index = read(buckets, (hitResultEnttHash & (nb - 1)) * 8);
    uintptr_t storage = 0;
    for (int hop = 0; hop < 64 && index < nn; ++hop) {
        auto const node = nodes + index * 32;
        if (read(node, 8, 0u) == hitResultEnttHash) {
            storage = read(node, 16);
            break;
        }
        index = read(node, 0);
    }
    if (!sane(storage)) return false;
    auto page = [&](int off, uint32_t idx, size_t max) -> uintptr_t {
        auto const pages = read(storage, off);
        if (idx >= count(pages, read(storage, off + 8), 8, max)) return 0;
        return read(pages, idx * 8);
    };
    auto const sparse = page(enttSparsePagesOff, (entity >> 11) & 127, 128);
    if (!sane(sparse)) return false;
    auto const packed = read(sparse, (entity & 2047) * 4, 0u);
    if ((packed ^ (entity & 0xfffc0000u)) > 0x3fffeu) return false;
    auto const dense = page(enttDensePagesOff, (packed >> 7) & 2047, 2048);
    if (!sane(dense)) return false;
    auto const result = read(dense, (packed & 127) * hitResultComponentSize, AndroidHitResult{});
    if (result.mType < 0 || result.mType > 3 || (!result.mType && result.mFacing > 5)) return false;
    hit = result;
    return true;
}

nlohmann::json GameAnchors::toFeaturesJson() const {
    return nlohmann::json{
        {"canHookUpdate", canHookUpdate                 },
        {"canWorld",      canWorld                      },
        {"levelTick",     levelTick                     },
        {"dimension",     dimension                     },
        {"hasHeldItem",     hasHeldItem                 },
        {"hasHitResult",    hasHitResult                },
        {"hasWorldTarget",  hasWorldTarget              },
        {"hasBlockInspect", hasBlockInspect             },
        {"hasDigVerify",    hasDigVerify                },
        {"canSlot",       canSlot                       },
        {"canLook",       canLook                       },
        {"canTimeScale",  canTimeScale                  },
        {"canJoin",       canJoin                       },
        {"canSettings",   canSettings                   },
        {"canInput",      canInput                      },
        {"canAction",     canAction                     },
        {"canButton",     canButton                     },
        {"canJsonUi",     canJsonUi                     },
        {"canSend",       canSend                       },
        {"canTap",        canTap                        },
        {"canStack",      canStack                      },
    };
}

nlohmann::json GameAnchors::toSummaryJson() const {
    auto summary = nlohmann::json{
        {"mcpeFound",     mcpeFound                     },
        {"resolveMs",     resolveMs                     },
        {"features",      toFeaturesJson()              },
        {"errorCount",    errors.size()                 },
        {"errors",        errors                        },
        {"notes",         notes                         },
    };
    // Preserve the original flat state/anchors fields.
    summary.update(summary.at("features"));
    if (isValidCodePtr(levelGetCurrentTickVa)) {
        summary["levelGetCurrentTick_rva"] = formatHexRva(levelGetCurrentTickVa, loadBias);
    }
    return summary;
}

nlohmann::json GameAnchors::toJson() const {
    auto rva = [this](uintptr_t va) -> nlohmann::json {
        if (va == 0 || va < loadBias) return nullptr;
        return formatHexRva(va, loadBias);
    };
    auto off = [](int32_t o) -> nlohmann::json {
        if (o < 0) return nullptr;
        return formatHexOff(o);
    };

    return nlohmann::json{
        {"mcpeFound", mcpeFound                                        },
        {"mcpePath",  mcpePath                                         },
        {"loadBias",  mcpeFound ? nlohmann::json(formatHexPtr(loadBias)) : nlohmann::json(nullptr)},
        {"resolveMs", resolveMs                                        },
        {"features",  toFeaturesJson()                                 },
        {"vtables",
         {
             {"ClientInstance",               rva(vtableClientInstance)         },
             {"LocalPlayer",                  rva(vtableLocalPlayer)            },
             {"Player",                       rva(vtablePlayer)                 },
             {"Actor",                        rva(vtableActor)                  },
             {"Minecraft",                    rva(vtableMinecraft)              },
             {"MinecraftGame",                rva(vtableMinecraftGame)          },
             {"Level",                        rva(vtableLevel)                  },
             {"BlockSource",                  rva(vtableBlockSource)            },
             {"HitResultContainer::LocalPlayerContainer", rva(vtableHitResultLocalPlayer)},
             {"SceneStack",                   rva(vtableSceneStack)             },
             {"PlayerInventory",              rva(vtablePlayerInventory)        },
             {"Options",                      rva(vtableOptions)                },
             {"optionsRttiClass",             optionsRttiClass                  },
             {"IntOption",                    rva(vtableIntOption)              },
             {"Option",                       rva(vtableOption)                 },
             {"ClientInputUpdateSystem",      rva(vtableClientInputUpdateSystem)},
             {"VanillaMoveInputHandler",      rva(vtableVanillaMoveInputHandler)},
             {"GameMode",                     rva(vtableGameMode)               },
             {"SurvivalMode",                 rva(vtableSurvivalMode)           },
             {"MinecraftInputHandler",        rva(vtableMinecraftInputHandler)  },
             {"AnimatePacket",                rva(vtableAnimatePacket)          },
             {"UIScene",                      rva(vtableUIScene)                },
             {"OreUIScene",                   rva(vtableOreUIScene)             },
             {"VisualTree",                   rva(vtableVisualTree)             },
             {"TextComponent",                rva(vtableTextComponent)          },
             {"ButtonComponent",              rva(vtableButtonComponent)        },
             {"SpriteComponent",              rva(vtableSpriteComponent)        },
             {"LayoutComponent",              rva(vtableLayoutComponent)        },
             {"ToggleComponent",              rva(vtableToggleComponent)        },
             {"FocusComponent",               rva(vtableFocusComponent)         },
             {"CustomRenderComponent",        rva(vtableCustomRenderComponent)  },
             {"TextEditComponent",            rva(vtableTextEditComponent)      },
             {"SliderComponent",              rva(vtableSliderComponent)        },
             {"ScrollViewComponent",          rva(vtableScrollViewComponent)    },
             {"Packet",                       rva(vtablePacket)                 },
             {"TextPacket",                   rva(vtableTextPacket)             },
             {"CommandRequestPacket",         rva(vtableCommandRequestPacket)   },
             {"ClientCacheStatusPacket",      rva(vtableClientCacheStatusPacket)},
             {"ReadOnlyBinaryStream",         rva(vtableReadOnlyBinaryStream)   },
             {"BinaryStream",                 rva(vtableBinaryStream)           },
             {"ClientNetworkSystem",          rva(vtableClientNetworkSystem)    },
             {"NetworkSystem",                rva(vtableNetworkSystem)          },
             {"LoopbackPacketSender",         rva(vtableLoopbackPacketSender)   },
             {"BatchedNetworkPeer",           rva(vtableBatchedNetworkPeer)     },
             {"NetworkPeer",                  rva(vtableNetworkPeer)            },
             {"ItemStackRequestPacket",       rva(vtableItemStackRequestPacket) },
             {"ItemStackResponsePacket",      rva(vtableItemStackResponsePacket)},
             {"InventoryTransactionPacket",   rva(vtableInventoryTransactionPacket)},
             {"ClientNetworkHandler",         rva(vtableClientNetworkHandler)   },
             {"LegacyClientNetworkHandler",   rva(vtableLegacyClientNetworkHandler)},
             {"PlayerUIContainer",            rva(vtablePlayerUIContainer)      },
             {"ContainerManagerModel",        rva(vtableContainerManagerModel)  },
             {"HudContainerManagerModel",     rva(vtableHudContainerManagerModel)},
             {"Inventory",                    rva(vtableInventory)              },
             {"Container",                    rva(vtableContainer)              },
             {"ItemStackBase",                rva(vtableItemStackBase)          },
             {"ItemStack",                    rva(vtableItemStack)              },
             {"Item",                         rva(vtableItem)                   },
         }                                                             },
        {"timescale",
         {
             {"setSimTimePause_slot", mcSetSimTimePauseSlot    },
             {"setSimTimePause_rva",  rva(mcSetSimTimePauseVa) },
             {"setSimTimeScale_slot", mcSetSimTimeScaleSlot    },
             {"setSimTimeScale_rva",  rva(mcSetSimTimeScaleVa) },
             {"getSimPaused_slot",    mcGetSimPausedSlot       },
             {"getSimPaused_rva",     rva(mcGetSimPausedVa)    },
             {"mSimTimer_off",        off(mcSimTimerOff)       },
             {"timerInlined",         timerInlined             },
             {"getTimeScale_rva",     rva(timerGetTimeScaleVa) },
             {"setTimeScale_rva",     rva(timerSetTimeScaleVa) },
             {"mTimeScale_off",       off(timerTimeScaleOff)   },
             {"mTicksPerSecond_off",  off(timerTicksPerSecondOff)},
             {"mcUpdate_rva",         rva(mcUpdateVa)          },
         }                                                             },
        {"join",
         {
             {"requestLeaveGameAsync_slot",    ciRequestLeaveGameAsyncSlot   },
             {"requestLeaveGameAsync_rva",     rva(ciRequestLeaveGameAsyncVa)},
             {"requestLeaveGame_slot",         ciRequestLeaveGameSlot        },
             {"requestLeaveGame_rva",          rva(ciRequestLeaveGameVa)     },
             {"levelIsLeaveGameDone_slot",     levelIsLeaveGameDoneSlot      },
             {"isLeaveGameDone_slot",          ciIsLeaveGameDoneSlot         },
             {"isLeaveGameDone_rva",           rva(ciIsLeaveGameDoneVa)      },
             {"isLeaveGameDone_form",          ciIsLeaveGameDoneForm         },
             {"mMinecraft_off",                off(ciMinecraftOff)           },
             {"startExternalNetWorld_slot",    ciStartExternalNetWorldSlot   },
             {"startExternalNetWorld_rva",     rva(ciStartExternalNetWorldVa)},
             {"connectToThirdPartyServer_slot", ciConnectToThirdPartySlot    },
             {"connectToThirdPartyServer_rva", rva(ciConnectToThirdPartyVa)  },
         }                                                             },
        {"world_slot",
         {
             {"ciUpdate_slot",               ciUpdateSlot                    },
             {"ciUpdate_rva",                rva(ciUpdateVa)                 },
             {"getLocalPlayer_slot",         ciGetLocalPlayerSlot            },
             {"getLocalPlayer_rva",          rva(ciGetLocalPlayerVa)         },
             {"actorGetDimensionBlockSource_rva", rva(actorGetDimensionBlockSourceVa)},
             {"blockSourceGetLevel_rva",      rva(blockSourceGetLevelVa)      },
             {"blockSourceGetBlock_slot",     blockSourceGetBlockSlot          },
             {"blockSourceGetBlock_rva",      rva(blockSourceGetBlockVa)       },
             {"blockBlockType_off",           off(blockBlockTypeOff)           },
             {"blockTypeName_off",            off(blockTypeNameOff)            },
             {"blockIsAir_rva",               rva(blockIsAirVa)                },
             {"blockTypeIsAir_rva",           rva(blockTypeIsAirVa)            },
             {"blockAirHash",                 formatHexPtr(blockAirHash)       },
             {"hitResultEnttHash",            formatHexPtr(hitResultEnttHash)  },
             {"hitResultComponentSize",       off(hitResultComponentSize)      },
             {"blockSourceGetDimensionId_rva", rva(blockSourceGetDimensionIdVa)},
             {"blockSourceDimension_off",     off(blockSourceDimensionOff)    },
             {"levelGetCurrentTick_slot",     levelGetCurrentTickSlot         },
             {"levelGetCurrentTick_rva",      rva(levelGetCurrentTickVa)      },
             {"levelGetLevelData_voff",       off(levelGetLevelDataVoff)      },
             {"levelDataCurrentTick_off",     off(levelDataCurrentTickOff)    },
             {"sceneStackTopScreen_slot",    sceneStackGetTopScreenSlot      },
             {"getTopScreenName_slot",       ciGetTopScreenNameSlot          },
             {"getTopScreenName_rva",        rva(ciGetTopScreenNameVa)       },
             {"isShowingMenu_slot",          ciIsShowingMenuSlot             },
             {"isShowingMenu_rva",           rva(ciIsShowingMenuVa)          },
             {"isInGame_slot",               ciIsInGameSlot                  },
             {"isInGame_rva",                rva(ciIsInGameVa)               },
             {"getCurrentInputMode_slot",    ciGetCurrentInputModeSlot       },
             {"getCurrentInputMode_rva",     rva(ciGetCurrentInputModeVa)    },
             {"getInput_slot",               ciGetInputSlot                  },
             {"getInput_rva",                rva(ciGetInputVa)               },
             {"mMinecraftGame_off",          off(ciMinecraftGameOff)         },
             {"getMouseGrabbed_slot",        mgGetMouseGrabbedSlot           },
             {"getMouseGrabbed_rva",         rva(mgGetMouseGrabbedVa)        },
             {"mMouseGrabbed_off",           off(mgMouseGrabbedOff)          },
             {"actorGetPosition_slot",       actorGetPositionSlot            },
             {"mStateVectorComponent_off",   off(actorStateVectorOff)        },
             {"actorGetYawLeaf_slot",        actorGetYawLeafSlot             },
             {"mActorRotationComponent_off", off(actorRotationOff)           },
             {"actorGetInterpRot_slot",      actorGetInterpRotSlot           },
             {"actorGetInterpRot_rva",       rva(actorGetInterpRotVa)        },
             {"mSupplies_off",               off(playerSuppliesOff)          },
             {"mSelected_off",               off(playerInventorySelectedOff) },
             {"selectSlot_rva",              rva(playerInventorySelectSlotVa)},
         }                                                             },
        {"look",
         {
             {"localPlayerTurn_rva", rva(lpLocalPlayerTurnVa)},
             {"applyTurnDelta_rva",  rva(lpApplyTurnDeltaVa) },
         }                                                             },
        {"settings",
         {
             {"optionsRttiClass",           optionsRttiClass                    },
             {"optIdViewDistance",          optIdViewDistance                   },
             {"optIdRayTracingViewDistance", optIdRayTracingViewDistance        },
             {"optIdDeferredViewDistance",  optIdDeferredViewDistance           },
             {"optionsGet_slot",            optionsGetSlot                      },
             {"optionsGet_rva",             rva(optionsGetVa)                   },
             {"getViewDistanceChunks_slot", optionsGetViewDistanceChunksSlot    },
             {"getViewDistanceChunks_rva",  rva(optionsGetViewDistanceChunksVa) },
             {"ciGetOptions_slot",          ciGetOptionsSlot                    },
             {"ciGetOptions_rva",           rva(ciGetOptionsVa)                 },
             {"ciUpdateChunkRadius_slot",   ciUpdateChunkRadiusSlot             },
             {"ciUpdateChunkRadius_rva",    rva(ciUpdateChunkRadiusVa)          },
             {"lpRequestChunkRadius_rva",   rva(lpRequestChunkRadiusVa)         },
             {"intOptionSave_rva",          rva(intOptionSaveVa)                },
             {"intOptionLoad_rva",          rva(intOptionLoadVa)                },
             {"intOptionValue_off",         off(intOptionValueOff)              },
             {"intOptionHasClampValues_off", off(intOptionHasClampValuesOff)    },
             {"intOptionValues_off",        off(intOptionValuesOff)             },
             {"intOptionMinMax_off",        off(intOptionMinMaxOff)             },
             {"intOptionObserver_off",      off(intOptionObserverOff)           },
             {"optionNotifyValueChanged_rva", rva(optionNotifyValueChangedVa)   },
         }                                                             },
        {"input",
         {
             {"vmiRegisterInputHandlers_rva",   rva(vmiRegisterInputHandlersVa)   },
             {"vmiRegisterMoveInputButton_rva", rva(vmiRegisterMoveInputButtonVa) },
             {"vmiButtonDownLambdaOp_rva",      rva(vmiButtonDownLambdaOpVa)      },
             {"vmiStickCallback_rva",           rva(vmiStickCallbackVa)           },
             {"flags",
              {
                  {"up",     moveFlagUp    },
                  {"down",   moveFlagDown  },
                  {"left",   moveFlagLeft  },
                  {"right",  moveFlagRight },
                  {"jump",   moveFlagJump  },
                  {"sneak",  moveFlagSneak },
                  {"sprint", moveFlagSprint},
              }                                                                   },
             {"rawMoveInputEnttHash",           rawMoveInputEnttHash              },
             {"rawMoveInputSizeof",             off(rawMoveInputSizeof)           },
             {"rawMoveInputFlagValues_off",     off(rawMoveInputFlagValuesOff)    },
             {"rawMoveInputAnalogMoveVector_off", off(rawMoveInputAnalogMoveVectorOff)},
             {"actorEnttRegistry_off",          off(actorEnttRegistryOff)         },
             {"actorEnttEntity_off",            off(actorEnttEntityOff)           },
             {"enttBucketsBegin_off",           off(enttBucketsBeginOff)          },
             {"enttBucketsEnd_off",             off(enttBucketsEndOff)            },
             {"enttNodesBegin_off",             off(enttNodesBeginOff)            },
             {"enttNodesEnd_off",               off(enttNodesEndOff)              },
             {"enttSparsePages_off",            off(enttSparsePagesOff)           },
             {"enttDensePages_off",             off(enttDensePagesOff)            },
             {"ciusTick_slot",                  ciusTickSlot                      },
             {"ciusTick_rva",                   rva(ciusTickVa)                   },
             {"ciusGetRawMoveInputStorage_rva", rva(ciusGetRawMoveInputStorageVa) },
         }                                                             },
        {"action",
         {
             {"lpSwing_slot",                    lpSwingSlot                      },
             {"lpSwing_rva",                     rva(lpSwingVa)                   },
             {"gmCtor_rva",                      rva(gmCtorVa)                    },
             {"playerGameMode_off",              off(playerGameModeOff)           },
             {"gmSlots",
              {
                  {"startDestroyBlock",    gmStartDestroyBlockSlot   },
                  {"destroyBlock",         gmDestroyBlockSlot        },
                  {"continueDestroyBlock", gmContinueDestroyBlockSlot},
                  {"stopDestroyBlock",     gmStopDestroyBlockSlot    },
                  {"startBuildBlock",      gmStartBuildBlockSlot     },
                  {"buildBlock",           gmBuildBlockSlot          },
                  {"continueBuildBlock",   gmContinueBuildBlockSlot  },
                  {"stopBuildBlock",       gmStopBuildBlockSlot      },
                  {"tick",                 gmTickSlot                },
                  {"getPickRange",         gmGetPickRangeSlot        },
                  {"useItem",              gmUseItemSlot             },
                  {"useItemOn",            gmUseItemOnSlot           },
                  {"interact",             gmInteractSlot            },
                  {"attack",               gmAttackSlot              },
                  {"releaseUsingItem",     gmReleaseUsingItemSlot    },
              }                                                                   },
             {"mihRegisterInputHandlers_rva",    rva(mihRegisterInputHandlersVa)  },
             {"mihInputHandler_off",             off(mihInputHandlerOff)          },
             {"inputHandlerRegisterButtonDown_rva", rva(inputHandlerRegisterButtonDownVa)},
             {"mihButtons",
              {
                  {"toggle_perspective", rva(mihBtnTogglePerspectiveVa)},
                  {"drop",               rva(mihBtnDropVa)             },
                  {"dropAll",            rva(mihBtnDropAllVa)          },
                  {"inventory",          rva(mihBtnInventoryVa)        },
                  {"pause",              rva(mihBtnPauseVa)            },
                  {"attackDown",         rva(mihBtnAttackDownVa)       },
                  {"attackUp",           rva(mihBtnAttackUpVa)         },
                  {"useDown",            rva(mihBtnUseDownVa)          },
                  {"useUp",              rva(mihBtnUseUpVa)            },
                  {"pickDown",           rva(mihBtnPickDownVa)         },
                  {"pickUp",             rva(mihBtnPickUpVa)           },
              }                                                                   },
         }                                                             },
        {"ui",
         {
             {"ciGetCurrentSceneStack_slot",     ciGetCurrentSceneStackSlot       },
             {"ciGetCurrentSceneStack_rva",      rva(ciGetCurrentSceneStackVa)    },
             {"ciSceneStack_off",                off(ciSceneStackOff)             },
             {"sceneStackGetTopScreenName_slot", sceneStackGetTopScreenNameSlot   },
             {"sceneStackGetTopScreenName_rva",  rva(sceneStackGetTopScreenNameVa)},
             {"sceneStackScreenStack_off",       off(sceneStackScreenStackOff)    },
             {"sceneStackScreenStack_stride",    off(sceneStackScreenStackStride) },
             {"abstractSceneGetScreenName_slot", abstractSceneGetScreenNameSlot   },
             {"sceneStackGetTopScene_slot",      sceneStackGetTopSceneSlot        },
             {"sceneStackGetTopScene_rva",       rva(sceneStackGetTopSceneVa)     },
             {"uiSceneGetWidth_slot",            uiSceneGetWidthSlot              },
             {"uiSceneGetHeight_slot",           uiSceneGetHeightSlot             },
             {"uiSceneScreenView_off",           off(uiSceneScreenViewOff)        },
             {"screenViewSize_off",              off(screenViewSizeOff)           },
             {"screenViewTick_rva",              rva(screenViewTickVa)            },
             {"screenViewVisualTree_off",        off(screenViewVisualTreeOff)     },
             {"visualTreeRootControl_off",       off(visualTreeRootControlOff)    },
             {"visualTreeGetControlByName_slot", visualTreeGetControlByNameSlot   },
             {"visualTreeGetControlByName_rva",  rva(visualTreeGetControlByNameVa)},
             {"visualTreeTraverse_rva",          rva(visualTreeTraverseVa)        },
             {"uiControlName_off",               off(uiControlNameOff)            },
             {"uiControlChildren_off",           off(uiControlChildrenOff)        },
             {"uiControlRenderableComponents_off", off(uiControlRenderableComponentsOff)},
             {"uiControlComponentMask_off",      off(uiControlComponentMaskOff)   },
             {"uiControlComponents_off",         off(uiControlComponentsOff)      },
             {"uiComponentOwner_off",            off(uiComponentOwnerOff)         },
             {"uiControlFlags_off",              off(uiControlFlagsOff)           },
             {"uiControlInteractiveFlagsMask",   uiControlInteractiveFlagsMask    },
             {"uiControlCachedPos_off",          off(uiControlCachedPosOff)       },
             {"uiControlPos_off",                off(uiControlPosOff)             },
             {"uiControlSize_off",               off(uiControlSizeOff)            },
             {"uiControlCachedPosDirtyBit",      uiControlCachedPosDirtyBit       },
             {"uiControlVisibleBitsLsb",         uiControlVisibleBitsLsb          },
             {"uiControlVisibleBitsMask",        uiControlVisibleBitsMask         },
             {"textComponentGetText_slot",       textComponentGetTextSlot         },
             {"textComponentGetText_rva",        rva(textComponentGetTextVa)      },
             {"textComponentText_off",           off(textComponentTextOff)        },
         }                                                             },
        {"send",
         {
             {"lpSendNetworkPacket_slot", lpSendNetworkPacketSlot       },
             {"lpSendNetworkPacket_rva",  rva(lpSendNetworkPacketVa)    },
             {"lpPacketSender_off",       off(lpPacketSenderOff)        },
             {"ciGetPacketSender_slot",   ciGetPacketSenderSlot         },
             {"ciGetPacketSender_rva",    rva(ciGetPacketSenderVa)      },
             {"ciPacketSender_off",       off(ciPacketSenderOff)        },
             {"pktGetId_slot",            pktGetIdSlot                  },
             {"pktGetName_slot",          pktGetNameSlot                },
             {"pktWriteMode_slot",        pktWriteModeSlot              },
             {"pktWriteCtx_slot",         pktWriteCtxSlot               },
             {"pktWritePlain_slot",       pktWritePlainSlot             },
             {"pktReadCtx_slot",          pktReadCtxSlot                },
             {"pktReadPlain_slot",        pktReadPlainSlot              },
             {"pktSenderSubId_off",       off(pktSenderSubIdOff)        },
             {"mcCreatePacket_rva",       rva(mcCreatePacketVa)         },
             {"mcMaxPacketId",            mcMaxPacketId                 },
             {"ccStatusEnabled_off",      off(ccStatusEnabledOff)       },
         }                                                             },
        {"tap",
         {
             {"cnsToNs_off",                  off(cnsToNsOff)                 },
             {"nsReflectionCtx_off",          off(nsReflectionCtxOff)         },
             {"nsConnectionsMutex_off",       off(nsConnectionsMutexOff)      },
             {"nsConnections_off",            off(nsConnectionsOff)           },
             {"nsSend_rva",                   rva(nsSendVa)                   },
             {"nsSendInternal_rva",           rva(nsSendInternalVa)           },
             {"nsRunEvents_rva",              rva(nsRunEventsVa)              },
             {"nsOnConnectionClosed_slot",    nsOnConnectionClosedSlot        },
             {"nsOnConnectionClosed_rva",     rva(nsOnConnectionClosedVa)     },
             {"lpsSubClientId_off",           off(lpsSubClientIdOff)          },
             {"lpsNetworkPtr_off",            off(lpsNetworkPtrOff)           },
             {"lpsNetworkTag_off",            off(lpsNetworkTagOff)           },
             {"lpsSend_slot",                 lpsSendSlot                     },
             {"lpsSend_rva",                  rva(lpsSendVa)                  },
             {"lpsSendTo_slot",               lpsSendToSlot                   },
             {"lpsSendTo_rva",                rva(lpsSendToVa)                },
             {"lpsSendToServer_slot",         lpsSendToServerSlot             },
             {"lpsSendToServer_rva",          rva(lpsSendToServerVa)          },
             {"lpsSendToClientUser_slot",     lpsSendToClientUserSlot         },
             {"lpsSendToClientUser_rva",      rva(lpsSendToClientUserVa)      },
             {"lpsSendToClientId_slot",       lpsSendToClientIdSlot           },
             {"lpsSendToClientId_rva",        rva(lpsSendToClientIdVa)        },
             {"lpsSendToClients_slot",        lpsSendToClientsSlot            },
             {"lpsSendToClients_rva",         rva(lpsSendToClientsVa)         },
             {"lpsSendBroadcast_slot",        lpsSendBroadcastSlot            },
             {"lpsSendBroadcast_rva",         rva(lpsSendBroadcastVa)         },
             {"lpsSendBroadcastExcept_slot",  lpsSendBroadcastExceptSlot      },
             {"lpsSendBroadcastExcept_rva",   rva(lpsSendBroadcastExceptVa)   },
             {"netConnType_off",              off(netConnTypeOff)             },
             {"netConnBatchedPeer_off",       off(netConnBatchedPeerOff)      },
             {"bnpReceivePacket_slot",        bnpReceivePacketSlot            },
             {"bnpReceivePacket_rva",         rva(bnpReceivePacketVa)         },
         }                                                             },
        {"stack",
         {
             {"cnhHandleItemStackResponse_slot", cnhHandleItemStackResponseSlot    },
             {"cnhHandleItemStackResponse_rva",  rva(cnhHandleItemStackResponseVa) },
             {"isrResponses_off",                off(isrResponsesOff)              },
             {"playerInventoryInventory_off",    off(playerInventoryInventoryOff)  },
             {"playerUiContainer_off",           off(playerUiContainerOff)         },
             {"playerContainerManager_off",      off(playerContainerManagerOff)    },
             {"cmmGetContainerId_slot",          cmmGetContainerIdSlot             },
             {"cmmGetContainerType_slot",        cmmGetContainerTypeSlot           },
             {"cmmGetItemCopies_slot",           cmmGetItemCopiesSlot              },
             {"cmmGetSlot_slot",                 cmmGetSlotSlot                    },
             {"cmmContainerId_off",              off(cmmContainerIdOff)            },
             {"cmmContainerType_off",            off(cmmContainerTypeOff)          },
             {"containerGetItem_slot",           containerGetItemSlot              },
             {"containerGetSize_slot",           containerGetSizeSlot              },
             {"containerItems_off",              off(containerItemsOff)            },
             {"sizeofItemStack",                 sizeofItemStack                   },
             {"emptyItem_rva",                   rva(emptyItemVa)                  },
             {"itemStackItem_off",               off(itemStackItemOff)             },
             {"itemStackCount_off",              off(itemStackCountOff)            },
             {"itemStackValid_off",              off(itemStackValidOff)            },
             {"itemStackNetIdVariant_off",       off(itemStackNetIdVariantOff)     },
             {"itemRawNameId_off",               off(itemRawNameIdOff)             },
             {"itemFullName_off",                off(itemFullNameOff)              },
             {"isrIsCereal",                     isrIsCereal                       },
             {"isrRequests_off",                 off(isrRequestsOff)               },
             {"isrRequestStride",                isrRequestStride                  },
             {"isrDataClientId_off",             off(isrDataClientIdOff)           },
             {"isrDataActions_off",              off(isrDataActionsOff)            },
             {"isrActionVariantStride",          isrActionVariantStride            },
             {"isrActionVariantIndex_off",       off(isrActionVariantIndexOff)     },
             {"isrSlotNetIdVariant_off",         off(isrSlotNetIdVariantOff)       },
             {"isrActionSrc_off",                isrActionSrcOff                   },
             {"isrActionDst_off",                isrActionDstOff                   },
         }                                                             },
        {"errors",    errors                                           },
        {"notes",     notes                                            },
    };
}

} // namespace bedd::android
