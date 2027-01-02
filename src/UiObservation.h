#pragma once

#include <algorithm>
#include <chrono>
#include <string>
#include <utility>
#include <vector>

namespace bedd::ui {

struct ObservationBudget {
    using Clock = std::chrono::steady_clock;
    using Time  = Clock::time_point;

    Time end = Time::max(); // ordinary reads have only their own timeout

    bool limited() const { return end != Time::max(); }

    Time until(int capMs, Time now = Clock::now()) const {
        return std::min(end, now + std::chrono::milliseconds(capMs));
    }

    int remainingMs(int capMs, Time now = Clock::now()) const {
        if (now >= end) return 0;
        return static_cast<int>(std::chrono::duration_cast<std::chrono::milliseconds>(until(capMs, now) - now).count());
    }

    bool canRead(Time now = Clock::now()) const { return remainingMs(1, now) != 0; }

};

template <class Read, class Changed, class Now, class SleepUntil>
auto observe(ObservationBudget budget, Read read, Changed changed, Now now, SleepUntil sleepUntil) {
    decltype(read(budget)) last{};
    std::string            outcome = "unverified";
    while (budget.canRead(now())) {
        auto next = read(budget);
        if (!next) break;
        last = std::move(next);
        if (last->nodes.empty()) {
            outcome = "closed";
            break;
        }
        if (changed(*last)) {
            // Labels and newly opened screens can fill in one frame later.
            if (budget.canRead(now())) {
                if (auto settled = read(budget)) last = std::move(settled);
            }
            outcome = last->nodes.empty() ? "closed" : "changed";
            break;
        }
        outcome = "unchanged";
        auto at = now();
        if (!budget.canRead(at)) break;
        sleepUntil(budget.until(30, at));
    }
    return std::pair{std::move(last), std::move(outcome)};
}

inline std::string joinLines(std::vector<std::string> const& lines, size_t count = std::string::npos) {
    std::string text;
    for (size_t i = 0; i < std::min(count, lines.size()); ++i) text += lines[i] + "\n";
    return text;
}

template <class Reply>
void addActionDiff(Reply& reply, std::vector<std::string> const& diff, std::vector<std::string> const& lines) {
    constexpr size_t limit = 40;
    if (diff.empty()) return;
    reply["diff"] = joinLines(diff, limit);
    if (diff.size() > limit) {
        reply["truncated"] = true;
        reply["full"]      = true;
        reply["view"]      = joinLines(lines);
    }
}

} // namespace bedd::ui
