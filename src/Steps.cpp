// The `steps` op: run known requests in order in one round trip, and optionally read the result
// once at the end. An agent that knows the next few actions (fill a field, press Enter, wait for
// the next screen) sends them together instead of one request (and one model turn) each.
//   * Every step is checked before the first runs: a batch with a step that cannot run runs
//     nothing (bad_args, failedStep).
//   * Each step runs through handleControlLine, exactly as a request of its own: the same
//     validation, ownership of held keys and buttons, and reply. The batch stops at the first step
//     that fails; the reply carries that step's code and error.
//   * The batch holds the input lock for its whole run (it is not a concurrentOp), so no other
//     client's input lands between its steps.
//   * `observe` reads the game once after the last step run (also after a failure): `world` (with
//     its `fields`) and/or `ui` (default `since: "latest"`: only what changed since this
//     connection's last read).
#include "BeDD.h"

#include <algorithm>
#include <chrono>
#include <string>
#include <thread>
#include <unordered_set>

#include <nlohmann/json.hpp>

namespace bedd {

namespace {

using json  = nlohmann::json;
using clock = std::chrono::steady_clock;
using namespace std::chrono_literals;

constexpr size_t  kMaxSteps   = 64;
constexpr int     kMaxDelayMs = 2000;
constexpr auto    kBudget     = std::chrono::seconds(60);

// Dispatch stays on the connection thread, including the key/mouse requests inside UI actions.
// Keep the absolute limit out of the wire protocol and restore it on every exit, including errors.
thread_local auto tDeadline = clock::time_point::max();
struct StepScope {
    clock::time_point previous = tDeadline;
    explicit StepScope(clock::time_point end) { tDeadline = end; }
    ~StepScope() { tDeadline = previous; }
};

// What a step may be: the ops that act on the game, and `wait`. Reads other than through
// `observe`, the tap, the manager link and nested batches are not steps.
std::unordered_set<std::string> const kStepOps{
    "key", "text", "mouse", "raw", "release", "flush", "focus", "ui", "look", "input", "slot", "action", "button", "settings",
    "send", "stack", "timescale", "join", "wait", "dig",
};

// A step's own reply fields worth returning (the rest stays out of a batch's reply).
char const* const kKeep[] = {"code", "error", "outcome", "screen", "target", "ref", "diff", "view", "revision", "slot",
                             "yaw", "pitch", "broken", "block", "reached", "moved", "ticks", "waitedMs", "line", "candidates"};

json failWith(char const* code, std::string const& error) {
    return {
        {"ok",    false},
        {"code",  code },
        {"error", error}
    };
}

// Whether a step could run: an object with a known op (a `ui` step acts: it has an action).
std::string checkStep(json const& step) {
    if (!step.is_object()) return "a step is an object {op, ...}";
    if (!step.contains("op") || !step["op"].is_string()) return "a step needs \"op\"";
    std::string op = step["op"].get<std::string>();
    if (op == "steps") return "steps do not nest";
    if (!kStepOps.count(op)) return "'" + op + "' is not a step (reads go in \"observe\")";
    if (op == "ui" && !step.contains("action")) return "a ui step acts: it needs \"action\" (reads go in \"observe\")";
    if (op == "mouse" && step.value("action", "move") == "move" && !step.contains("x") && !step.contains("rx") && !step.contains("ref")
        && !step.contains("find"))
        return "a mouse move needs a point (x/y, rx/ry, ref or find)";
    return {};
}

json timeout() { return failWith("timeout", "the batch ran out of its 60 s budget"); }

json run(json step, clock::time_point deadline) {
    step.erase("id");
    auto const op = step.at("op").get<std::string>();
    auto const left = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - clock::now());
    if (left < 1ms) return timeout();
    auto limit = left;
    auto dispatchUntil = deadline;
    // Preserve shorter per-op defaults, including those scaled to the current tick rate.
    if (op == "join") {
        limit -= 2s; // Join also waits for the client thread to report completion.
        if (limit < 100ms) return timeout();
    } else if (op == "ui" || (op == "mouse" && (step.contains("ref") || step.contains("find")))) {
        bool const action = step.contains("action") || op == "mouse";
        // Each tree read can wait for the client and the page. Resolving a target can read
        // by text, recheck its ref and fetch a new front screen for a stale ref.
        int const reads = action ? (step.contains("find") ? 3 : 2) : 1;
        if (left < reads * 200ms) return timeout();
        if (action) {
            if (step.contains("observeMs") && !step["observeMs"].is_number_integer())
                return failWith("bad_args", "observeMs must be an integer");
            int const observe = std::clamp(step.value("observeMs", 150), 0, 5000);
            auto const reserve = std::min(std::chrono::milliseconds(observe), left - reads * 200ms);
            step["observeMs"] = reserve.count();
            dispatchUntil -= reserve;
            limit -= reserve;
        }
        limit /= 2 * reads;
        if (!step.contains("timeoutMs")) limit = std::min(limit, 3000ms);
    } else if (op == "slot" || op == "action" || op == "button" || op == "settings" || op == "look") {
        if (op != "look" && left < 50ms) return timeout();
        if (!step.contains("timeoutMs")) limit = std::min(limit, tickScaled(1000ms, 60000ms));
    } else if (op == "send" || op == "stack") {
        if (!step.contains("timeoutMs")) limit = std::min(limit, tickScaled(2000ms, op == "send" ? 10000ms : 60000ms));
    } else if (op == "timescale") {
        if (left < 50ms) return timeout();
        if (!step.contains("timeoutMs")) limit = std::min(limit, 2000ms);
    } else if (op == "dig" || (op == "input" && step.contains("until"))) {
        if (!step.contains("timeoutMs")) limit = std::min(limit, 10000ms);
    } else if (!step.contains("timeoutMs")) {
        limit = std::min(limit, 5000ms);
    }
    if (step.contains("timeoutMs") && !step["timeoutMs"].is_number_integer())
        return failWith("bad_args", "timeoutMs must be an integer");
    if (!step.contains("timeoutMs") || step["timeoutMs"] > limit.count()) step["timeoutMs"] = limit.count();
    StepScope scope(dispatchUntil);
    json r = json::parse(handleControlLine(step.dump()), nullptr, false);
    if (clock::now() >= deadline) return timeout();
    if (r.is_discarded() || !r.is_object()) return failWith("internal", "bad reply from " + step.value("op", std::string()));
    r.erase("id");
    return r;
}

json observe(json const& spec, clock::time_point deadline) {
    json o = json::object();
    if (spec.contains("world")) {
        json w = spec["world"].is_object() ? spec["world"] : json::object();
        w["op"] = "world";
        o["world"] = run(std::move(w), deadline);
        o["world"].erase("ok");
    }
    if (spec.contains("ui")) {
        json u = spec["ui"].is_object() ? spec["ui"] : json::object();
        u.erase("action");
        if (!u.contains("since") && !u.contains("ref") && !u.contains("find") && !u.contains("format")) u["since"] = "latest";
        u["op"] = "ui";
        o["ui"] = run(std::move(u), deadline);
        o["ui"].erase("ok");
    }
    return o;
}

} // namespace

std::chrono::steady_clock::time_point stepDeadline() { return tDeadline; }

json stepsOp(json const& req) {
    auto const start    = clock::now();
    auto const deadline = start + kBudget;
    if (!req.contains("steps") || !req["steps"].is_array() || req["steps"].empty())
        return failWith("bad_args", "steps needs \"steps\": [{op, ...}, ...]");
    json const& steps = req["steps"];
    if (steps.size() > kMaxSteps) return failWith("bad_args", "at most " + std::to_string(kMaxSteps) + " steps in one batch");
    int delayMs = 0;
    if (req.contains("delayMs")) {
        if (!req["delayMs"].is_number_integer() || req["delayMs"].get<int>() < 0 || req["delayMs"].get<int>() > kMaxDelayMs)
            return failWith("bad_args", "delayMs must be 0.." + std::to_string(kMaxDelayMs));
        delayMs = req["delayMs"].get<int>();
    }
    if (req.contains("observe") && !req["observe"].is_object()) return failWith("bad_args", "observe must be {world?: {fields}, ui?: {since, ...}}");
    for (size_t i = 0; i < steps.size(); ++i) {
        if (std::string why = checkStep(steps[i]); !why.empty()) {
            json e          = failWith("bad_args", "step " + std::to_string(i) + ": " + why + "; nothing ran");
            e["failedStep"] = i;
            e["executed"]   = 0;
            return e;
        }
    }
    bool const verbose = req.value("verbose", false);
    json       results = json::array();
    json       failed  = nullptr;
    size_t     i       = 0;
    for (; i < steps.size(); ++i) {
        if (i > 0 && delayMs > 0) std::this_thread::sleep_until(std::min(deadline, clock::now() + std::chrono::milliseconds(delayMs)));
        if (deadline - clock::now() < 1ms) {
            failed               = failWith("timeout", "the batch ran out of its 60 s before step " + std::to_string(i));
            failed["failedStep"] = i;
            break;
        }
        json r  = run(steps[i], deadline);
        bool ok = r.value("ok", false);
        json kept{
            {"ok", ok}
        };
        if (verbose) kept = r;
        else
            for (char const* k : kKeep)
                if (r.contains(k)) kept[k] = r[k];
        results.push_back(std::move(kept));
        if (!ok) {
            std::string op = steps[i].value("op", std::string());
            // The step's own code when it has one (the Windows mod gives some errors none).
            failed = failWith("failed", "step " + std::to_string(i) + " (" + op + ") failed: " + r.value("error", std::string("no reason given")));
            if (r.contains("code") && r["code"].is_string()) failed["code"] = r["code"];
            failed["failedStep"] = i;
            ++i;
            break;
        }
    }
    json observation;
    if (req.contains("observe") && clock::now() < deadline) observation = observe(req["observe"], deadline);
    if (failed.is_null() && clock::now() >= deadline) failed = timeout();
    json reply = failed.is_null() ? json{{"ok", true}} : std::move(failed);
    reply["executed"] = i;
    reply["results"]  = std::move(results);
    reply["ms"]       = std::chrono::duration_cast<std::chrono::milliseconds>(clock::now() - start).count();
    if (!observation.is_null()) reply["observation"] = std::move(observation);
    return reply;
}

} // namespace bedd
