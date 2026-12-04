#include "SymbolProbe.h"

#include <elf.h>
#include <link.h>

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

namespace bedd::android {

namespace {

constexpr std::array<std::string_view, 5> kTargetLibraries = {
    "libminecraftpe.so",
    "libv8.so",
    "libcohtml.so",
    "libfmod.so",
    "libpreloader.so",
};

constexpr std::array<std::string_view, 11> kMatchSubstrings = {
    "ClientInstance",
    "LocalPlayer",
    "ScreenView",
    "UIControl",
    "OreUI",
    "NetworkSystem",
    "MinecraftPackets",
    "ItemStackRequest",
    "Timer",
    "v8",
    "cohtml",
};

constexpr size_t   kMaxSamples        = 20;
constexpr size_t   kMaxDynSymSanity   = 2'000'000;
constexpr uint32_t kMaxChainWalkSteps = 2'000'000;

struct LoadSegment {
    uintptr_t start      = 0;
    uintptr_t end        = 0;
    uintptr_t vaddrStart = 0;
    uintptr_t vaddrEnd   = 0;
};

struct FoundLibrary {
    std::string name;
    bool        found            = false;
    bool        exactMatch       = false;
    uintptr_t   baseAddr         = 0;
    std::string path;
    uint32_t    segmentCount     = 0;
    uint32_t    loadSegmentCount = 0;
};

struct MinecraftPeReport {
    bool                                         found               = false;
    std::string                                  path;
    uintptr_t                                    baseAddr            = 0;
    std::string                                  hashTable           = "none";
    uint64_t                                     totalDynamicSymbols = 0;
    uint64_t                                     exportedSymbols     = 0;
    uint64_t                                     importedSymbols     = 0;
    std::array<uint64_t, kMatchSubstrings.size()> matchCounts{};
    std::vector<std::string>                     samples;
    std::string                                  note;
};

struct ProbeContext {
    std::array<FoundLibrary, kTargetLibraries.size()> libs;
    MinecraftPeReport                                 mcpe;
};

std::string formatHexPtr(uintptr_t addr) {
    char buf[32]{};
    std::snprintf(buf, sizeof(buf), "0x%llx", static_cast<unsigned long long>(addr));
    return std::string(buf);
}

std::string_view baseName(std::string_view path) {
    size_t const slash = path.find_last_of('/');
    if (slash == std::string_view::npos) return path;
    return path.substr(slash + 1);
}

bool endsWith(std::string_view str, std::string_view suffix) {
    return str.size() >= suffix.size() && str.substr(str.size() - suffix.size()) == suffix;
}

bool startsWith(std::string_view str, std::string_view prefix) {
    return str.size() >= prefix.size() && str.substr(0, prefix.size()) == prefix;
}

bool isRangeMapped(uintptr_t addr, size_t len, std::vector<LoadSegment> const& segs) {
    if (addr == 0 || len == 0) return false;
    if (addr > UINTPTR_MAX - len) return false;
    uintptr_t const end = addr + len;
    for (auto const& seg : segs) {
        if (addr >= seg.start && end <= seg.end) return true;
    }
    return false;
}

size_t mappedBytesFrom(uintptr_t addr, std::vector<LoadSegment> const& segs) {
    for (auto const& seg : segs) {
        if (addr >= seg.start && addr < seg.end) {
            return static_cast<size_t>(seg.end - addr);
        }
    }
    return 0;
}

uintptr_t resolveDynPtr(ElfW(Addr) raw, uintptr_t bias, std::vector<LoadSegment> const& segs) {
    if (raw == 0) return 0;
    uintptr_t const asAbs = static_cast<uintptr_t>(raw);
    for (auto const& seg : segs) {
        if (asAbs >= seg.start && asAbs < seg.end) return asAbs;
    }
    for (auto const& seg : segs) {
        if (asAbs >= seg.vaddrStart && asAbs < seg.vaddrEnd) {
            return bias + asAbs;
        }
    }
    return 0;
}

void inspectMinecraftPeDynamicTable(
    struct dl_phdr_info const*      info,
    std::vector<LoadSegment> const& segs,
    MinecraftPeReport&              report
) {
    report.found    = true;
    report.path     = info->dlpi_name ? info->dlpi_name : "";
    report.baseAddr = static_cast<uintptr_t>(info->dlpi_addr);

    uintptr_t dynAddr  = 0;
    size_t    dynBytes = 0;
    for (ElfW(Half) i = 0; i < info->dlpi_phnum; ++i) {
        auto const& ph = info->dlpi_phdr[i];
        if (ph.p_type == PT_DYNAMIC) {
            dynAddr  = static_cast<uintptr_t>(info->dlpi_addr) + static_cast<uintptr_t>(ph.p_vaddr);
            dynBytes = static_cast<size_t>(ph.p_memsz);
            break;
        }
    }

    if (dynAddr == 0 || dynBytes < sizeof(ElfW(Dyn)) || !isRangeMapped(dynAddr, dynBytes, segs)) {
        report.note = "PT_DYNAMIC missing or unmapped";
        return;
    }

    ElfW(Addr) rawSymTab  = 0;
    ElfW(Addr) rawStrTab  = 0;
    ElfW(Addr) rawHash    = 0;
    ElfW(Addr) rawGnuHash = 0;
    size_t     strSz      = 0;
    size_t     symEnt     = sizeof(ElfW(Sym));

    auto const*  dyn      = reinterpret_cast<ElfW(Dyn) const*>(dynAddr);
    size_t const maxDyns  = dynBytes / sizeof(ElfW(Dyn));
    for (size_t i = 0; i < maxDyns; ++i) {
        if (dyn[i].d_tag == DT_NULL) break;
        switch (dyn[i].d_tag) {
            case DT_SYMTAB:
                rawSymTab = dyn[i].d_un.d_ptr;
                break;
            case DT_STRTAB:
                rawStrTab = dyn[i].d_un.d_ptr;
                break;
            case DT_STRSZ:
                strSz = static_cast<size_t>(dyn[i].d_un.d_val);
                break;
            case DT_SYMENT:
                symEnt = static_cast<size_t>(dyn[i].d_un.d_val);
                break;
            case DT_HASH:
                rawHash = dyn[i].d_un.d_ptr;
                break;
            case DT_GNU_HASH:
                rawGnuHash = dyn[i].d_un.d_ptr;
                break;
            default:
                break;
        }
    }

    if (symEnt != sizeof(ElfW(Sym))) {
        report.note = "unexpected DT_SYMENT size";
        return;
    }

    uintptr_t const bias    = static_cast<uintptr_t>(info->dlpi_addr);
    uintptr_t const symAddr = resolveDynPtr(rawSymTab, bias, segs);
    uintptr_t const strAddr = resolveDynPtr(rawStrTab, bias, segs);
    if (symAddr == 0 || strAddr == 0) {
        report.note = "DT_SYMTAB or DT_STRTAB unavailable";
        return;
    }

    size_t const maxStrMapped = mappedBytesFrom(strAddr, segs);
    if (maxStrMapped == 0) {
        report.note = "DT_STRTAB unmapped";
        return;
    }
    if (strSz == 0 || strSz > maxStrMapped) {
        strSz = maxStrMapped;
    }

    // Determine dynamic symbol count via DT_HASH or DT_GNU_HASH.
    size_t numSyms = 0;

    if (rawHash != 0) {
        uintptr_t const hashAddr = resolveDynPtr(rawHash, bias, segs);
        if (hashAddr != 0 && isRangeMapped(hashAddr, 2 * sizeof(uint32_t), segs)) {
            auto const* hashHdr = reinterpret_cast<uint32_t const*>(hashAddr);
            numSyms             = static_cast<size_t>(hashHdr[1]); // nchain
            report.hashTable    = "DT_HASH";
        }
    }

    if (numSyms == 0 && rawGnuHash != 0) {
        uintptr_t const gnuAddr = resolveDynPtr(rawGnuHash, bias, segs);
        if (gnuAddr != 0 && isRangeMapped(gnuAddr, 4 * sizeof(uint32_t), segs)) {
            auto const*    hdr        = reinterpret_cast<uint32_t const*>(gnuAddr);
            uint32_t const nbuckets   = hdr[0];
            uint32_t const symoffset  = hdr[1];
            uint32_t const bloomSize  = hdr[2];
            // hdr[3] is bloom_shift

            uintptr_t const bloomAddr = gnuAddr + 4u * sizeof(uint32_t);
            size_t const    bloomBytes = static_cast<size_t>(bloomSize) * sizeof(ElfW(Addr));
            uintptr_t const bucketsAddr = bloomAddr + bloomBytes;
            size_t const    bucketsBytes = static_cast<size_t>(nbuckets) * sizeof(uint32_t);
            uintptr_t const chainsAddr = bucketsAddr + bucketsBytes;

            if (nbuckets > 0 && bloomSize > 0 && bloomSize < 1'000'000u && nbuckets < 2'000'000u
                && isRangeMapped(bloomAddr, bloomBytes, segs) && isRangeMapped(bucketsAddr, bucketsBytes, segs)) {
                auto const* buckets   = reinterpret_cast<uint32_t const*>(bucketsAddr);
                uint32_t    maxSymIdx = 0;
                for (uint32_t i = 0; i < nbuckets; ++i) {
                    if (buckets[i] > maxSymIdx) maxSymIdx = buckets[i];
                }

                if (maxSymIdx < symoffset) {
                    numSyms          = symoffset;
                    report.hashTable = "DT_GNU_HASH";
                } else {
                    uint32_t idx   = maxSymIdx;
                    uint32_t steps = 0;
                    while (steps < kMaxChainWalkSteps) {
                        size_t const    chainIndex = static_cast<size_t>(idx - symoffset);
                        uintptr_t const entryAddr  = chainsAddr + chainIndex * sizeof(uint32_t);
                        if (!isRangeMapped(entryAddr, sizeof(uint32_t), segs)) {
                            break;
                        }
                        uint32_t const val = *reinterpret_cast<uint32_t const*>(entryAddr);
                        if ((val & 1u) != 0u) {
                            numSyms          = static_cast<size_t>(idx) + 1u;
                            report.hashTable = "DT_GNU_HASH";
                            break;
                        }
                        ++idx;
                        ++steps;
                    }
                }
            }
        }
    }

    size_t const maxSymsMapped = mappedBytesFrom(symAddr, segs) / sizeof(ElfW(Sym));
    if (numSyms == 0) {
        report.note = "unable to determine DT_SYMTAB size from DT_HASH/DT_GNU_HASH";
        return;
    }
    numSyms = std::min({numSyms, maxSymsMapped, kMaxDynSymSanity});

    auto const* symTab = reinterpret_cast<ElfW(Sym) const*>(symAddr);
    auto const* strTab = reinterpret_cast<char const*>(strAddr);

    report.totalDynamicSymbols = static_cast<uint64_t>(numSyms);

    // Collect balanced samples across matched categories (up to 2 per category first, then backfill up to 20).
    std::array<std::vector<std::string>, kMatchSubstrings.size()> perCategorySamples;
    std::vector<std::string>                                      overflowSamples;
    overflowSamples.reserve(kMaxSamples);

    for (size_t i = 0; i < numSyms; ++i) {
        auto const& sym = symTab[i];
        if (sym.st_name == 0 || static_cast<size_t>(sym.st_name) >= strSz) {
            continue;
        }
        if (sym.st_shndx == SHN_UNDEF) {
            ++report.importedSymbols;
            continue;
        }

        unsigned char const bind = ELF64_ST_BIND(sym.st_info);
        if (bind != STB_GLOBAL && bind != STB_WEAK) {
            continue;
        }
        ++report.exportedSymbols;

        char const* const namePtr = strTab + sym.st_name;
        size_t const      maxLen  = strSz - static_cast<size_t>(sym.st_name);
        size_t const      nameLen = ::strnlen(namePtr, maxLen);
        if (nameLen == 0) continue;

        std::string_view const name(namePtr, nameLen);
        bool                   matchedAny = false;
        size_t                 firstCat   = 0;
        for (size_t c = 0; c < kMatchSubstrings.size(); ++c) {
            if (name.find(kMatchSubstrings[c]) != std::string_view::npos) {
                ++report.matchCounts[c];
                if (!matchedAny) {
                    matchedAny = true;
                    firstCat   = c;
                }
            }
        }

        if (matchedAny) {
            if (perCategorySamples[firstCat].size() < 2) {
                perCategorySamples[firstCat].emplace_back(name);
            } else if (overflowSamples.size() < kMaxSamples) {
                overflowSamples.emplace_back(name);
            }
        }
    }

    report.samples.reserve(kMaxSamples);
    // Round-robin across categories so every matching category gets visibility.
    for (size_t round = 0; round < 2 && report.samples.size() < kMaxSamples; ++round) {
        for (size_t c = 0; c < kMatchSubstrings.size() && report.samples.size() < kMaxSamples; ++c) {
            if (round < perCategorySamples[c].size()) {
                report.samples.push_back(std::move(perCategorySamples[c][round]));
            }
        }
    }
    for (auto& extra : overflowSamples) {
        if (report.samples.size() >= kMaxSamples) break;
        report.samples.push_back(std::move(extra));
    }
}

int iteratePhdrCallback(struct dl_phdr_info* info, size_t /*size*/, void* data) {
    auto* ctx = static_cast<ProbeContext*>(data);
    if (!info || !info->dlpi_name || info->dlpi_name[0] == '\0') {
        return 0;
    }

    std::string_view const fullPath(info->dlpi_name);
    std::string_view const file = baseName(fullPath);

    std::vector<LoadSegment> loadSegs;
    loadSegs.reserve(info->dlpi_phnum);
    for (ElfW(Half) i = 0; i < info->dlpi_phnum; ++i) {
        auto const& ph = info->dlpi_phdr[i];
        if (ph.p_type == PT_LOAD && ph.p_memsz > 0) {
            LoadSegment seg;
            seg.vaddrStart = static_cast<uintptr_t>(ph.p_vaddr);
            seg.vaddrEnd   = seg.vaddrStart + static_cast<uintptr_t>(ph.p_memsz);
            seg.start      = static_cast<uintptr_t>(info->dlpi_addr) + seg.vaddrStart;
            seg.end        = static_cast<uintptr_t>(info->dlpi_addr) + seg.vaddrEnd;
            loadSegs.push_back(seg);
        }
    }

    for (size_t idx = 0; idx < kTargetLibraries.size(); ++idx) {
        std::string_view const target = kTargetLibraries[idx];
        bool const             exact  = (file == target);
        // Also allow prefix fallback like libcohtml.Android.so if exact libcohtml.so isn't present.
        std::string_view const stem   = target.substr(0, target.size() - 3); // strip ".so"
        bool const             prefix = !exact && startsWith(file, stem) && endsWith(file, ".so");

        if (exact || (prefix && !ctx->libs[idx].exactMatch)) {
            auto& entry            = ctx->libs[idx];
            entry.found            = true;
            entry.exactMatch       = exact;
            entry.baseAddr         = static_cast<uintptr_t>(info->dlpi_addr);
            entry.path             = std::string(fullPath);
            entry.segmentCount     = static_cast<uint32_t>(info->dlpi_phnum);
            entry.loadSegmentCount = static_cast<uint32_t>(loadSegs.size());

            if (idx == 0 && !ctx->mcpe.found) {
                inspectMinecraftPeDynamicTable(info, loadSegs, ctx->mcpe);
            }
        }
    }

    return 0;
}

} // namespace

nlohmann::json probeLoadedSymbols() {
    ProbeContext ctx;
    for (size_t i = 0; i < kTargetLibraries.size(); ++i) {
        ctx.libs[i].name = std::string(kTargetLibraries[i]);
    }

    ::dl_iterate_phdr(&iteratePhdrCallback, &ctx);

    nlohmann::json libsJson = nlohmann::json::array();
    for (auto const& lib : ctx.libs) {
        libsJson.push_back({
            {"name",             lib.name                    },
            {"found",            lib.found                   },
            {"baseAddr",         lib.found ? formatHexPtr(lib.baseAddr) : std::string()},
            {"path",             lib.path                    },
            {"segmentCount",     lib.segmentCount            },
            {"loadSegmentCount", lib.loadSegmentCount        },
        });
    }

    nlohmann::json matchCountsJson = nlohmann::json::object();
    for (size_t i = 0; i < kMatchSubstrings.size(); ++i) {
        matchCountsJson[std::string(kMatchSubstrings[i])] = ctx.mcpe.matchCounts[i];
    }

    nlohmann::json mcpeJson = {
        {"found",               ctx.mcpe.found                     },
        {"path",                ctx.mcpe.path                      },
        {"baseAddr",            ctx.mcpe.found ? formatHexPtr(ctx.mcpe.baseAddr) : std::string()},
        {"hashTable",           ctx.mcpe.hashTable                 },
        {"totalDynamicSymbols", ctx.mcpe.totalDynamicSymbols       },
        {"exportedSymbols",     ctx.mcpe.exportedSymbols           },
        {"importedSymbols",     ctx.mcpe.importedSymbols           },
        {"matchCounts",         std::move(matchCountsJson)         },
        {"samples",             ctx.mcpe.samples                   },
    };
    if (!ctx.mcpe.note.empty()) {
        mcpeJson["note"] = ctx.mcpe.note;
    }

    return nlohmann::json{
        {"libraries",   std::move(libsJson)},
        {"minecraftpe", std::move(mcpeJson)},
    };
}

} // namespace bedd::android
