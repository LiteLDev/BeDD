#include "BeddRpc.h"
#include "MiniPng.h"
#include "SymbolProbe.h"

#include <poll.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>

#ifdef __ANDROID__
#include <android/log.h>
#endif

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <ctime>
#include <fstream>
#include <vector>

#include <nlohmann/json.hpp>

namespace bedd::android {

// The message callback runs on the socket reader. Peek without consuming the next frame
// so a waiting operation can also see a peer close before the read loop resumes.
static bool clientClosed(ws::Connection const& conn) {
    if (conn.closed()) return true;
    pollfd fd{conn.fd(), POLLIN | POLLRDHUP, 0};
    if (::poll(&fd, 1, 0) <= 0) return false;
    if (fd.revents & (POLLERR | POLLHUP | POLLRDHUP | POLLNVAL)) return true;
    uint8_t first = 0;
    auto const n = ::recv(fd.fd, &first, 1, MSG_PEEK | MSG_DONTWAIT);
    return n == 0 || (n == 1 && (first & 0x0f) == 8);
}

std::string formatIso8601UtcNow() {
    auto        now = std::chrono::system_clock::now();
    std::time_t tt  = std::chrono::system_clock::to_time_t(now);
    std::tm     utc{};
    ::gmtime_r(&tt, &utc);
    char buf[32]{};
    std::snprintf(
        buf,
        sizeof(buf),
        "%04d-%02d-%02dT%02d:%02d:%02dZ",
        utc.tm_year + 1900,
        utc.tm_mon + 1,
        utc.tm_mday,
        utc.tm_hour,
        utc.tm_min,
        utc.tm_sec
    );
    return std::string(buf);
}

void announceEndpointLogcat(
    int              port,
    std::string_view token,
    std::string_view startedAtIso,
    std::string_view runtime
) {
    nlohmann::json j = {
        {"protocol",   kProtocolVersion                                },
        {"kind",       "client"                                        },
        {"platform",   "android"                                       },
        {"runtime",    std::string(runtime)                            },
        {"pid",        static_cast<int64_t>(::getpid())                },
        {"port",       port                                            },
        {"url",        "ws://127.0.0.1:" + std::to_string(port) + "/v1"},
        {"token",      std::string(token)                              },
        {"modVersion", std::string(kModVersion)                        },
        {"startedAt",  std::string(startedAtIso)                       },
    };
    std::string const line = j.dump();
#ifdef __ANDROID__
    __android_log_print(ANDROID_LOG_INFO, "BeDD", "BEDD_ENDPOINT %s", line.c_str());
#else
    (void)line;
#endif
}

void announceEndpointClosedLogcat(int port) {
    nlohmann::json j = {
        {"pid",  static_cast<int64_t>(::getpid())},
        {"port", port                            },
    };
    std::string const line = j.dump();
#ifdef __ANDROID__
    __android_log_print(ANDROID_LOG_INFO, "BeDD", "BEDD_ENDPOINT_CLOSED %s", line.c_str());
#else
    (void)line;
#endif
}

bool writeRunFile(
    std::filesystem::path const& path,
    int                          port,
    std::string_view             token,
    std::string_view             startedAtIso,
    std::string*                 errorOut
) {
    try {
        std::error_code ec;
        if (path.has_parent_path()) {
            std::filesystem::create_directories(path.parent_path(), ec);
            if (ec) {
                if (errorOut) *errorOut = "create_directories failed: " + ec.message();
                return false;
            }
        }

        nlohmann::json j = {
            {"protocol",   kProtocolVersion                                },
            {"kind",       "client"                                        },
            {"platform",   "android"                                       },
            {"pid",        static_cast<int64_t>(::getpid())                },
            {"port",       port                                            },
            {"url",        "ws://127.0.0.1:" + std::to_string(port) + "/v1"},
            {"token",      std::string(token)                              },
            {"modVersion", std::string(kModVersion)                        },
            {"startedAt",  std::string(startedAtIso)                       },
        };

        auto tmpPath = path;
        tmpPath += ".tmp";
        {
            std::ofstream ofs(tmpPath, std::ios::binary | std::ios::trunc);
            if (!ofs) {
                if (errorOut) *errorOut = "failed to open temp run file: " + tmpPath.string();
                return false;
            }
            std::string body = j.dump(2) + "\n";
            ofs.write(body.data(), static_cast<std::streamsize>(body.size()));
            ofs.flush();
            if (!ofs) {
                if (errorOut) *errorOut = "failed to write temp run file: " + tmpPath.string();
                return false;
            }
        }
        (void)::chmod(tmpPath.c_str(), 0600);

        std::filesystem::rename(tmpPath, path, ec);
        if (ec) {
            std::filesystem::remove(tmpPath, ec);
            if (errorOut) *errorOut = "failed to rename run file: " + ec.message();
            return false;
        }
        (void)::chmod(path.c_str(), 0600);
        return true;
    } catch (std::exception const& e) {
        if (errorOut) *errorOut = e.what();
        return false;
    }
}

ws::Handlers makeRpcHandlers(std::shared_ptr<RuntimeState> state) {
    ws::Handlers handlers;
    handlers.closed = [state](std::shared_ptr<ws::Connection> const& conn, bool /*stopping*/) {
        if (conn && state && state->callbacks.onClientClosed) {
            state->callbacks.onClientClosed(conn->id());
        }
    };
    handlers.message = [state = std::move(state)](
                           std::shared_ptr<ws::Connection> const& conn,
                           uint8_t                                opcode,
                           std::string&&                          data
                       ) {
        if (opcode != ws::kText) {
            nlohmann::json err = {
                {"ok",    false                          },
                {"error", "expected text JSON RPC frame" },
                {"code",  "bad_request"                  },
            };
            conn->sendText(err.dump());
            return;
        }

        nlohmann::json req;
        try {
            req = nlohmann::json::parse(data);
        } catch (std::exception const&) {
            nlohmann::json err = {
                {"ok",    false         },
                {"error", "invalid JSON"},
                {"code",  "bad_request" },
            };
            conn->sendText(err.dump());
            return;
        }

        if (!req.is_object()) {
            nlohmann::json err = {
                {"ok",    false                      },
                {"error", "request must be an object"},
                {"code",  "bad_request"              },
            };
            conn->sendText(err.dump());
            return;
        }

        nlohmann::json resp = nlohmann::json::object();
        if (req.contains("id")) {
            resp["id"] = req["id"];
        }

        if (!req.contains("op") || !req["op"].is_string()) {
            resp["ok"]    = false;
            resp["error"] = "missing string op";
            resp["code"]  = "bad_request";
            conn->sendText(resp.dump());
            return;
        }

        auto getSize = [&state]() -> ClientSize {
            if (state->callbacks.getClientSize) return state->callbacks.getClientSize();
            return ClientSize{};
        };
        auto getOreUiStatus = [&state]() -> OreUiStatus {
            if (state->callbacks.getOreUiStatus) return state->callbacks.getOreUiStatus();
            OreUiStatus st;
            st.reason = "oreui status callback is not configured";
            return st;
        };
        auto getGameOpsStatus = [&state]() -> GameOpsStatus {
            if (state->callbacks.getGameOpsStatus) return state->callbacks.getGameOpsStatus();
            GameOpsStatus st;
            st.reason = "game ops status callback is not configured";
            return st;
        };
        auto dispatchGameOp = [&](auto const& fn, char const* opName, auto const&... args) {
            if (!fn) {
                resp["ok"]    = false;
                resp["code"]  = "unavailable";
                resp["error"] = std::string(opName) + " callback is not configured";
                conn->sendText(resp.dump());
                return;
            }
            nlohmann::json result = fn(req, args...);
            if (result.is_object()) {
                for (auto& [k, v] : result.items()) {
                    resp[k] = std::move(v);
                }
            } else {
                resp["ok"]    = false;
                resp["code"]  = "internal_error";
                resp["error"] = std::string(opName) + " callback returned invalid response";
            }
            conn->sendText(resp.dump());
        };

        std::string const op = req["op"].get<std::string>();

        if (op == "ping") {
            ClientSize const sz = getSize();
            resp["ok"]          = true;
            resp["protocol"]    = kProtocolVersion;
            resp["kind"]        = "client";
            resp["platform"]    = "android";
            resp["arch"]        = "arm64-v8a";
            resp["modVersion"]  = std::string(kModVersion);
            resp["pid"]         = static_cast<int64_t>(::getpid());
            resp["port"]        = state->getPort ? state->getPort() : 0;
            resp["defaultMode"] = "input";
            resp["features"]    = nlohmann::json::object();
            if (state->callbacks.getAnchorsSummary) {
                auto const anchors = state->callbacks.getAnchorsSummary();
                if (auto it = anchors.find("features"); it != anchors.end() && it->is_object()) {
                    resp["features"] = *it;
                }
            }
            auto const status = getGameOpsStatus();
            resp["features"]["worldTarget"] = status.worldTarget && state->callbacks.runWorld;
            resp["features"]["inputUntil"]  = status.inputUntil && state->callbacks.runInput;
            resp["features"]["dig"]         = status.dig && state->callbacks.runDig;
            resp["client"]      = {
                {"w",      sz.width },
                {"h",      sz.height},
                {"width",  sz.width },
                {"height", sz.height},
            };
            resp["modes"] = {
                {"bedboo",
                 nlohmann::json::array(
                     {"world", "look", "input", "slot", "action", "button", "settings", "send", "stack", "timescale", "join", "tap"}
                 )                                                                     },
                {"input",  nlohmann::json::array({"release", "flush", "window", "screenshot"})},
                {"ui",     nlohmann::json::array({"ui", "oreui"})                      },
            };
            resp["ops"] = nlohmann::json::array({
                "ping",
                "state",
                "window",
                "flush",
                "screenshot",
                "ui",
                "oreui",
                "world",
                "slot",
                "look",
                "timescale",
                "join",
                "settings",
                "input",
                "action",
                "button",
                "send",
                "stack",
                "tap",
                "manager",
                "release",
                "symbols",
                "close",
            });
            if (resp["features"]["dig"] == true) {
                resp["ops"].push_back("dig");
                resp["modes"]["bedboo"].push_back("dig");
            }
            conn->sendText(resp.dump());
            return;
        }

        if (op == "state") {
            auto const elapsedMs = std::chrono::duration_cast<std::chrono::milliseconds>(
                                       std::chrono::steady_clock::now() - state->startedAt
                                   )
                                       .count();
            ClientSize const    sz            = getSize();
            double const        fps           = state->callbacks.getFps ? state->callbacks.getFps() : 0.0;
            bool const          eglHookActive = state->eglHooked ? state->eglHooked->load(std::memory_order_acquire) : false;
            bool const          inputHookActive =
                state->inputHooked ? state->inputHooked->load(std::memory_order_acquire) : false;
            OreUiStatus const   oreStatus     = getOreUiStatus();
            GameOpsStatus const gameOpsStatus = getGameOpsStatus();

            resp["ok"]              = true;
            resp["pid"]             = static_cast<int64_t>(::getpid());
            resp["port"]            = state->getPort ? state->getPort() : 0;
            resp["runtime"]         = state->runtime;
            resp["uptimeMs"]        = static_cast<int64_t>(elapsedMs);
            resp["eglFrames"]       = state->eglFrames ? state->eglFrames->load(std::memory_order_relaxed) : 0ULL;
            resp["fps"]             = fps;
            resp["clientWidth"]     = sz.width;
            resp["clientHeight"]    = sz.height;
            resp["touchCount"]      = state->touchCount ? state->touchCount->load(std::memory_order_relaxed) : 0ULL;
            resp["keyCount"]        = state->keyCount ? state->keyCount->load(std::memory_order_relaxed) : 0ULL;
            resp["hooks"]           = {
                {"eglSwapBuffers",       eglHookActive               },
                {"input",                inputHookActive             },
                {"oreui",                oreStatus.available         },
                {"v8FunctionCall",              oreStatus.hookedFunctionCall},
                {"v8ObjectCall",                oreStatus.hookedObjectCall  },
                {"clientInstanceUpdate",        gameOpsStatus.updateHooked  },
                {"clientInputUpdateSystemTick", gameOpsStatus.inputHooked   },
            };
            resp["v8Version"]       = oreStatus.v8Version;
            resp["gamefaceVersion"] = oreStatus.gamefaceVersion;
            resp["v8Calls"]         = oreStatus.v8Calls;
            resp["oreuiLastUrl"]    = oreStatus.lastUrl;
            if (!oreStatus.available && !oreStatus.reason.empty()) {
                resp["oreuiReason"] = oreStatus.reason;
            }
            resp["gameOps"] = {
                {"initialized",  gameOpsStatus.initialized },
                {"updateHooked", gameOpsStatus.updateHooked},
                {"inputHooked",  gameOpsStatus.inputHooked },
                {"hasClient",    gameOpsStatus.hasClient   },
                {"updateTicks",  gameOpsStatus.updateTicks },
                {"inputTicks",   gameOpsStatus.inputTicks  },
                {"reason",       gameOpsStatus.reason      },
            };
            if (state->callbacks.getAnchorsSummary) {
                resp["anchors"] = state->callbacks.getAnchorsSummary();
            }
            if (state->callbacks.getNetOpsStatus) {
                resp["netOps"] = state->callbacks.getNetOpsStatus();
            }
            resp["managerAttached"] = state->managerAttached.load(std::memory_order_acquire);
            resp["audioMuted"]      = state->audioMuted.load(std::memory_order_acquire);
            conn->sendText(resp.dump());
            return;
        }

        if (op == "window") {
            ClientSize const sz = getSize();
            resp["ok"]          = true;
            resp["clientWidth"] = sz.width;
            resp["clientHeight"] = sz.height;
            resp["eglFrames"]   = state->eglFrames ? state->eglFrames->load(std::memory_order_relaxed) : 0ULL;
            conn->sendText(resp.dump());
            return;
        }

        if (op == "flush") {
            int timeoutMs = 1000;
            if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
                timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 1, 30000);
            }

            FrameWaitResult waitRes;
            if (state->callbacks.waitNextFrame) {
                waitRes = state->callbacks.waitNextFrame(timeoutMs);
            } else {
                waitRes.ok           = true;
                waitRes.waitedFrames = 0;
                waitRes.eglFrames    = state->eglFrames ? state->eglFrames->load(std::memory_order_relaxed) : 0ULL;
                waitRes.timedOut     = false;
            }

            resp["ok"]           = waitRes.ok;
            resp["waitedFrames"] = waitRes.waitedFrames;
            resp["eglFrames"]    = waitRes.eglFrames;
            resp["timedOut"]     = waitRes.timedOut;
            conn->sendText(resp.dump());
            return;
        }

        if (op == "screenshot") {
            int timeoutMs = 2000;
            if (req.contains("timeoutMs") && req["timeoutMs"].is_number_integer()) {
                timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 50, 15000);
            }

            bool        hasRegion = false;
            ImageRegion region{};
            if (req.contains("region") && !req["region"].is_null()) {
                auto const& r = req["region"];
                if (!r.is_object() || !r.contains("x") || !r.contains("y") || !r.contains("width")
                    || !r.contains("height") || !r["x"].is_number_integer() || !r["y"].is_number_integer()
                    || !r["width"].is_number_integer() || !r["height"].is_number_integer()) {
                    resp["ok"]      = false;
                    resp["error"]   = "ERR_INVALID_REGION";
                    resp["message"] = "region must be an object with integer x, y, width, height";
                    conn->sendText(resp.dump());
                    return;
                }
                hasRegion     = true;
                region.x      = r["x"].get<int>();
                region.y      = r["y"].get<int>();
                region.width  = r["width"].get<int>();
                region.height = r["height"].get<int>();
            }

            int maxWidth = 0;
            if (req.contains("maxWidth") && req["maxWidth"].is_number_integer()) {
                maxWidth = req["maxWidth"].get<int>();
            }

            if (!state->callbacks.captureFrame) {
                resp["ok"]      = false;
                resp["error"]   = "ERR_NO_EGL_CONTEXT";
                resp["message"] = "EGL capture callback is not available";
                conn->sendText(resp.dump());
                return;
            }

            std::vector<uint8_t> rgba;
            int                  w = 0;
            int                  h = 0;
            std::string          captureErr;
            if (!state->callbacks.captureFrame(timeoutMs, rgba, w, h, captureErr) || w <= 0 || h <= 0) {
                resp["ok"]      = false;
                resp["error"]   = "ERR_NO_EGL_CONTEXT";
                resp["message"] = captureErr.empty() ? "no active EGL context or frame" : captureErr;
                conn->sendText(resp.dump());
                return;
            }

            int const origW = w;
            int const origH = h;

            if (hasRegion) {
                std::vector<uint8_t> cropped;
                int                  cw = 0;
                int                  ch = 0;
                std::string          cropErr;
                if (!cropRgba(rgba, w, h, region, cropped, cw, ch, &cropErr)) {
                    resp["ok"]      = false;
                    resp["error"]   = "ERR_INVALID_REGION";
                    resp["message"] = cropErr;
                    conn->sendText(resp.dump());
                    return;
                }
                rgba = std::move(cropped);
                w    = cw;
                h    = ch;
            }

            if (maxWidth > 0 && w > maxWidth) {
                std::vector<uint8_t> scaled;
                int                  sw = 0;
                int                  sh = 0;
                downscaleNearestRgba(rgba, w, h, maxWidth, scaled, sw, sh);
                rgba = std::move(scaled);
                w    = sw;
                h    = sh;
            }

            std::vector<uint8_t> png;
            std::string          encodeErr;
            if (!encodePngRgba(rgba.data(), w, h, png, &encodeErr)) {
                resp["ok"]      = false;
                resp["error"]   = "ERR_ENCODE_FAILED";
                resp["message"] = encodeErr;
                conn->sendText(resp.dump());
                return;
            }

            std::string b64    = encodeBase64(png.data(), png.size());
            resp["ok"]         = true;
            resp["format"]     = "png";
            resp["width"]      = w;
            resp["height"]     = h;
            resp["origWidth"]  = origW;
            resp["origHeight"] = origH;
            resp["bytes"]      = static_cast<uint64_t>(png.size());
            resp["data"]       = std::move(b64);
            resp["source"]     = "egl";
            conn->sendText(resp.dump());
            return;
        }

        if (op == "oreui") {
            std::string urlFilter;
            if (req.contains("url") && !req["url"].is_null()) {
                if (!req["url"].is_string()) {
                    resp["ok"]      = false;
                    resp["error"]   = "ERR_BAD_REQUEST";
                    resp["code"]    = "bad_request";
                    resp["message"] = "url must be a string";
                    conn->sendText(resp.dump());
                    return;
                }
                urlFilter = req["url"].get<std::string>();
            }

            int timeoutMs = 2500;
            if (req.contains("timeoutMs") && !req["timeoutMs"].is_null()) {
                if (!req["timeoutMs"].is_number_integer()) {
                    resp["ok"]      = false;
                    resp["error"]   = "ERR_BAD_REQUEST";
                    resp["code"]    = "bad_request";
                    resp["message"] = "timeoutMs must be an integer";
                    conn->sendText(resp.dump());
                    return;
                }
                timeoutMs = std::clamp(req["timeoutMs"].get<int>(), 200, 15000);
            }

            int maxNodes = 2000;
            if (req.contains("maxNodes") && !req["maxNodes"].is_null()) {
                if (!req["maxNodes"].is_number_integer()) {
                    resp["ok"]      = false;
                    resp["error"]   = "ERR_BAD_REQUEST";
                    resp["code"]    = "bad_request";
                    resp["message"] = "maxNodes must be an integer";
                    conn->sendText(resp.dump());
                    return;
                }
                maxNodes = std::clamp(req["maxNodes"].get<int>(), 1, 50000);
            }

            int maxText = 200;
            if (req.contains("maxText") && !req["maxText"].is_null()) {
                if (!req["maxText"].is_number_integer()) {
                    resp["ok"]      = false;
                    resp["error"]   = "ERR_BAD_REQUEST";
                    resp["code"]    = "bad_request";
                    resp["message"] = "maxText must be an integer";
                    conn->sendText(resp.dump());
                    return;
                }
                maxText = std::clamp(req["maxText"].get<int>(), 8, 4096);
            }

            if (!state->callbacks.runOreUi) {
                resp["ok"]      = false;
                resp["error"]   = "ERR_OREUI_UNAVAILABLE";
                resp["code"]    = "unsupported";
                resp["message"] = "oreui callback is not available";
                conn->sendText(resp.dump());
                return;
            }

            nlohmann::json result = state->callbacks.runOreUi(urlFilter, timeoutMs, maxNodes, maxText);
            if (result.is_object()) {
                for (auto& [k, v] : result.items()) {
                    resp[k] = std::move(v);
                }
            } else {
                resp["ok"]      = false;
                resp["error"]   = "ERR_OREUI_SCRIPT_ERROR";
                resp["code"]    = "unsupported";
                resp["message"] = "oreui callback returned invalid response";
            }
            conn->sendText(resp.dump());
            return;
        }

        if (op == "manager") {
            std::string action = "status";
            if (req.contains("action")) {
                if (!req["action"].is_string()) {
                    resp["ok"]    = false;
                    resp["error"] = "manager action must be a string";
                    resp["code"]  = "bad_request";
                    conn->sendText(resp.dump());
                    return;
                }
                action = req["action"].get<std::string>();
            }

            if (action == "attach") {
                state->managerAttached.store(true, std::memory_order_release);
                resp["ok"]         = true;
                resp["action"]     = "attach";
                resp["attached"]   = true;
                resp["audioMuted"] = state->audioMuted.load(std::memory_order_acquire);
                resp["pid"]        = static_cast<int64_t>(::getpid());
                conn->sendText(resp.dump());
                return;
            }

            if (action == "detach") {
                state->managerAttached.store(false, std::memory_order_release);
                resp["ok"]         = true;
                resp["action"]     = "detach";
                resp["attached"]   = false;
                resp["audioMuted"] = state->audioMuted.load(std::memory_order_acquire);
                conn->sendText(resp.dump());
                return;
            }

            if (action == "audio") {
                bool muted = true;
                if (req.contains("on")) {
                    if (!req["on"].is_boolean()) {
                        resp["ok"]    = false;
                        resp["error"] = "manager audio on must be a boolean";
                        resp["code"]  = "bad_request";
                        conn->sendText(resp.dump());
                        return;
                    }
                    muted = !req["on"].get<bool>();
                } else if (req.contains("muted")) {
                    if (!req["muted"].is_boolean()) {
                        resp["ok"]    = false;
                        resp["error"] = "manager audio muted must be a boolean";
                        resp["code"]  = "bad_request";
                        conn->sendText(resp.dump());
                        return;
                    }
                    muted = req["muted"].get<bool>();
                }

                AudioMuteResult muteRes;
                if (state->callbacks.setAudioMuted) {
                    muteRes = state->callbacks.setAudioMuted(muted);
                } else {
                    muteRes.muted = muted;
                    muteRes.mode  = "state-only";
                }
                state->audioMuted.store(muteRes.muted, std::memory_order_release);
                {
                    std::lock_guard lock(state->audioModeMutex);
                    state->lastAudioMode = muteRes.mode;
                }

                resp["ok"]              = true;
                resp["action"]          = "audio";
                resp["audio"]           = !muteRes.muted;
                resp["muted"]           = muteRes.muted;
                resp["mode"]            = muteRes.mode;
                resp["fmodLoaded"]      = muteRes.fmodLoaded;
                resp["fmodSymbolFound"] = muteRes.fmodSymbolFound;
                conn->sendText(resp.dump());
                return;
            }

            if (action == "status") {
                std::string mode;
                {
                    std::lock_guard lock(state->audioModeMutex);
                    mode = state->lastAudioMode;
                }
                resp["ok"]         = true;
                resp["action"]     = "status";
                resp["attached"]   = state->managerAttached.load(std::memory_order_acquire);
                resp["audioMuted"] = state->audioMuted.load(std::memory_order_acquire);
                resp["mode"]       = mode;
                conn->sendText(resp.dump());
                return;
            }

            resp["ok"]    = false;
            resp["error"] = "unknown manager action";
            resp["code"]  = "bad_request";
            conn->sendText(resp.dump());
            return;
        }

        if (op == "release") {
            if (state->callbacks.onRelease) {
                state->callbacks.onRelease();
            }
            resp["ok"] = true;
            conn->sendText(resp.dump());
            return;
        }

        if (op == "world") {
            dispatchGameOp(state->callbacks.runWorld, "world");
            return;
        }

        if (op == "slot") {
            dispatchGameOp(state->callbacks.runSlot, "slot");
            return;
        }

        if (op == "look") {
            dispatchGameOp(state->callbacks.runLook, "look");
            return;
        }

        if (op == "timescale") {
            dispatchGameOp(state->callbacks.runTimeScale, "timescale");
            return;
        }

        if (op == "join") {
            dispatchGameOp(state->callbacks.runJoin, "join");
            return;
        }

        if (op == "ui") {
            dispatchGameOp(state->callbacks.runUi, "ui");
            return;
        }

        if (op == "settings") {
            dispatchGameOp(state->callbacks.runSettings, "settings");
            return;
        }

        if (op == "input" || op == "dig") {
            auto const& fn = op == "dig" ? state->callbacks.runDig : state->callbacks.runInput;
            GameOpClient client{conn->id(), [conn] { return clientClosed(*conn); }};
            dispatchGameOp(fn, op.c_str(), client);
            return;
        }

        if (op == "action") {
            dispatchGameOp(state->callbacks.runAction, "action");
            return;
        }

        if (op == "button") {
            dispatchGameOp(state->callbacks.runButton, "button");
            return;
        }

        if (op == "send") {
            dispatchGameOp(state->callbacks.runSend, "send");
            return;
        }

        if (op == "stack") {
            dispatchGameOp(state->callbacks.runStack, "stack");
            return;
        }

        if (op == "tap") {
            if (!state->callbacks.runTap) {
                resp["ok"]    = false;
                resp["code"]  = "unavailable";
                resp["error"] = "tap callback is not configured";
                conn->sendText(resp.dump());
                return;
            }
            std::function<void()> afterReply;
            nlohmann::json        result = state->callbacks.runTap(req, conn, afterReply);
            if (result.is_object()) {
                for (auto& [k, v] : result.items()) {
                    resp[k] = std::move(v);
                }
            } else {
                resp["ok"]    = false;
                resp["code"]  = "internal_error";
                resp["error"] = "tap callback returned invalid response";
            }
            conn->sendText(resp.dump());
            if (afterReply) {
                afterReply();
            }
            return;
        }

        if (op == "symbols") {
            nlohmann::json symInfo =
                state->callbacks.probeSymbols ? state->callbacks.probeSymbols() : probeLoadedSymbols();
            resp["ok"] = true;
            if (symInfo.is_object()) {
                for (auto& [k, v] : symInfo.items()) {
                    resp[k] = std::move(v);
                }
            }
            if (state->callbacks.getAnchorsDetail) {
                resp["anchors"] = state->callbacks.getAnchorsDetail();
            }
            conn->sendText(resp.dump());
            return;
        }

        if (op == "close") {
            resp["ok"] = true;
            conn->sendText(resp.dump());
            if (state->onCloseRequested) {
                state->onCloseRequested();
            }
            return;
        }

        resp["ok"]    = false;
        resp["error"] = "unsupported op on android";
        resp["code"]  = "unsupported";
        conn->sendText(resp.dump());
    };
    return handlers;
}

} // namespace bedd::android
