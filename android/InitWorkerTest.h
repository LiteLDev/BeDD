#pragma once

#include "InitWorker.h"

#include <chrono>
#include <string_view>

namespace bedd::android {

inline bool testInitWorker() {
    using namespace std::chrono_literals;
    InitWorker worker;
    auto wait = [](auto done) {
        auto until = std::chrono::steady_clock::now() + 3s;
        while (!done()) {
            if (std::chrono::steady_clock::now() >= until) return false;
            std::this_thread::sleep_for(1ms);
        }
        return true;
    };
    for (int cycle = 0; cycle < 32; ++cycle) {
        std::atomic<bool> entered{false};
        if (!worker.start([&](auto const& cancelled) {
                entered.store(true);
                while (!cancelled.load()) std::this_thread::yield();
            })) return false;
        bool running = wait([&] { return entered.load(); });
        bool duplicate = worker.start([](auto const&) {});
        worker.stop();
        worker.stop();
        if (!running || duplicate || std::string_view(worker.reason()) != "stopping") return false;
    }
    if (!worker.start([](auto const&) { throw 1; })) return false;
    if (!wait([&] {
            auto reason = worker.reason();
            return reason && std::string_view(reason) == "initialization_failed";
        })) return false;
    if (worker.start([](auto const&) {})) return false;
    worker.stop();
    if (!worker.start([&](auto const&) { worker.stop(); })) return false;
    if (!wait([&] {
            auto reason = worker.reason();
            return reason && std::string_view(reason) == "stopping";
        })) return false;
    worker.stop();
    if (!worker.start([](auto const&) {})) return false;
    return wait([&] { return worker.reason() == nullptr; });
}

} // namespace bedd::android
