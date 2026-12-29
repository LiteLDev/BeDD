#pragma once

#include <atomic>
#include <thread>
#include <utility>

namespace bedd::android {

// The owner serializes start and join. Queries and cancellation never wait on the owner.
class InitWorker {
    enum class Phase { Initializing, Ready, Failed, Stopping };
    std::atomic<Phase> phase{Phase::Initializing};
    std::atomic<bool>  cancelled{false};
    std::thread        thread;
    inline static thread_local InitWorker* current = nullptr;

public:
    ~InitWorker() { stop(); }

    void prepare() { phase.store(Phase::Initializing, std::memory_order_release); }
    bool onWorker() const { return current == this; }
    char const* reason() const {
        switch (phase.load(std::memory_order_acquire)) {
        case Phase::Ready: return nullptr;
        case Phase::Failed: return "initialization_failed";
        case Phase::Stopping: return "stopping";
        default: return "initializing";
        }
    }

    template <typename Work>
    bool start(Work work) {
        if (thread.joinable()) return false;
        cancelled.store(false, std::memory_order_release);
        phase.store(Phase::Initializing, std::memory_order_release);
        try {
            thread = std::thread([this, work = std::move(work)]() mutable {
                current = this;
                Phase result = Phase::Ready;
                try {
                    if (!cancelled.load(std::memory_order_acquire)) work(std::as_const(cancelled));
                } catch (...) {
                    result = Phase::Failed;
                }
                // Cancellation wins even if it raced with the last initialization step.
                auto expected = Phase::Initializing;
                phase.compare_exchange_strong(expected, result, std::memory_order_release);
                current = nullptr;
            });
        } catch (...) {
            phase.store(Phase::Failed, std::memory_order_release);
            return false;
        }
        return true;
    }

    void cancel() {
        cancelled.store(true, std::memory_order_release);
        phase.store(Phase::Stopping, std::memory_order_release);
    }

    void stop() {
        cancel();
        if (!onWorker() && thread.joinable()) thread.join();
    }
};

} // namespace bedd::android
