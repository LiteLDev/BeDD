add_rules("mode.debug", "mode.release")

add_repositories("levimc-repo https://github.com/LiteLDev/xmake-repo.git")

option("target_type")
    set_default("client")
    set_showmenu(true)
    set_values("client", "server")
option_end()

-- Game version line to build against. Default ("26.60") uses the committed xmake-requires.lock.
-- Other lines (and explicit --ll_version overrides) resolve levilamina without touching the lock.
option("mc_version")
    set_default("26.60")
    set_showmenu(true)
    set_values("26.10", "26.20", "26.32", "26.40", "26.51", "26.60")
option_end()

option("ll_version")
    set_default("")
    set_showmenu(true)
    set_description("Override the LeviLamina package version (e.g. 26.60.10)")
option_end()

local mc_ll_versions = {
    ["26.10"] = "26.10.14",
    ["26.20"] = "26.20.7",
    ["26.32"] = "26.32.2",
    ["26.40"] = "26.40.5",
    ["26.51"] = "26.51.9",
    ["26.60"] = "26.60.7",
}

local mc_version = get_config("mc_version") or "26.60"
local ll_override = get_config("ll_version") or ""
local ll_version = (ll_override ~= "") and ll_override or (mc_ll_versions[mc_version] or "26.60.7")
local is_default_pin = (mc_version == "26.60" and ll_override == "")

set_policy("package.requires_lock", is_default_pin)

if is_default_pin then
    add_requires("levilamina 26.60.7", {configs = {target_type = get_config("target_type")}})
else
    add_requires("levilamina " .. ll_version, {configs = {target_type = get_config("target_type")}})
end
add_requires("levibuildscript")
add_requires("nlohmann_json v3.12.0")

if not has_config("vs_runtime") then
    set_runtimes("MD")
end

-- Stage each build into bin/versions/1.<mc_version>/<target> after modpacker runs, copying the
-- freshly linked binary directly from target:targetfile() so it can never lag behind bin/<target>.
rule("bedd_stage")
    add_deps("@levibuildscript/modpacker", {order = true})
    after_build(function(target)
        local mc = get_config("mc_version") or "26.60"
        local name = target:name()
        local src_dir = path.join(os.projectdir(), "bin", name)
        local dst_dir = path.join(os.projectdir(), "bin", "versions", "1." .. mc, name)
        os.mkdir(dst_dir)
        local target_file = target:targetfile()
        if target_file and os.isfile(target_file) then
            os.cp(target_file, path.join(dst_dir, path.filename(target_file)))
        end
        local sym_file = target:symbolfile()
        if sym_file and os.isfile(sym_file) then
            os.cp(sym_file, path.join(dst_dir, path.filename(sym_file)))
        end
        local manifest = path.join(src_dir, "manifest.json")
        if os.isfile(manifest) then
            os.cp(manifest, path.join(dst_dir, "manifest.json"))
        end
    end)
rule_end()

-- The mod packer names the mod and its bin\ folder after the target.
target(is_config("target_type", "server") and "BeDD-server" or "BeDD")
    add_rules("@levibuildscript/linkrule")
    add_rules("@levibuildscript/modpacker")
    add_rules("bedd_stage")
    set_kind("shared")
    set_languages("c++20")
    if mc_version ~= "26.10" then
        set_toolchains("clang-cl")
    end
    set_symbols("debug")
    set_exceptions("none") -- To avoid conflicts with /EHa.
    add_defines("NOMINMAX", "UNICODE", "WIN32_LEAN_AND_MEAN")
    on_load(function(target)
        local mc = get_config("mc_version") or "26.60"
        local maj, min = mc:match("^(%d+)%.(%d+)$")
        maj = tonumber(maj) or 26
        min = tonumber(min) or 60
        local ver_num = maj * 100 + min
        if ver_num >= 2620 then
            target:add("defines", "_HAS_CXX23=1")
        end
        target:add("defines",
            "BEDD_MC_MAJOR=" .. maj,
            "BEDD_MC_MINOR=" .. min,
            "BEDD_MC_VERSION_NUM=" .. ver_num,
            'BEDD_GAME_VERSION="1.' .. mc .. '"'
        )
    end)
    add_cxflags("/utf-8", "/W4", "/EHa")
    add_cxflags("/EHs", {tools = {"clang_cl"}})
    add_cxflags(
        "-Wno-microsoft-cast",
        "-Wno-invalid-offsetof",
        "-Wno-c++2b-extensions",
        "-Wno-microsoft-include",
        "-Wno-overloaded-virtual",
        "-Wno-ignored-qualifiers",
        "-Wno-missing-field-initializers",
        "-Wno-potentially-evaluated-expression",
        "-Wno-pragma-system-header-outside-header",
        {tools = {"clang_cl"}}
    )
    add_packages("levilamina", "nlohmann_json")
    add_syslinks("user32", "gdi32", "ws2_32", "ole32", "oleaut32", "uuid", "windowscodecs", "bcrypt")
    add_includedirs("src")
    add_headerfiles("src/**.h")
    if is_config("target_type", "server") then
        -- No game window, input, audio, tap or manager on a server: the WebSocket server, the loopback-only
        -- network (no firewall prompts) and the server units only.
        add_files("src/Mod.cpp", "src/Pipe.cpp", "src/WsServer.cpp", "src/Discovery.cpp", "src/MemoryOperators.cpp", "src/NetHooks.cpp", "src/HookPause.cpp", "src/ServerTimeScale.cpp")
    else
        add_files("src/**.cpp")
        remove_files("src/ServerTimeScale.cpp")
    end
