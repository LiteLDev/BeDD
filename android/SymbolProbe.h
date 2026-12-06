#pragma once

#include <nlohmann/json.hpp>

namespace bedd::android {

/// Uses dl_iterate_phdr to inspect target shared libraries and parse libminecraftpe.so's
/// in-memory dynamic symbol table (DT_SYMTAB / DT_STRTAB / DT_GNU_HASH or DT_HASH).
[[nodiscard]] nlohmann::json probeLoadedSymbols();

} // namespace bedd::android
