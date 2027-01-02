#ifdef NDEBUG
#undef NDEBUG
#endif

#include "../src/UiObservation.h"

#include <cassert>
#include <map>
#include <memory>
#include <variant>

using namespace std::chrono_literals;
using namespace bedd::ui;

namespace {

using Time = ObservationBudget::Time;
struct Sample {
    std::vector<int> nodes;
};

void deadlines() {
    Time t{};
    ObservationBudget budget{t + 150ms};
    assert(budget.until(3000, t) == t + 150ms);
    assert(budget.until(100, t) == t + 100ms);
    // The client frame used 43 ms. Reading the page has only the remainder.
    t += 43ms;
    assert(budget.remainingMs(3000, t) == 107);
    assert(budget.remainingMs(100, t) == 100);
    t += 7ms;
    assert(budget.remainingMs(3000, t) == 100);
    t += 1us;
    assert(budget.remainingMs(3000, t) == 99);
    assert(budget.until(3000, t) == budget.end);
    assert(budget.remainingMs(3000, budget.end - 1us) == 0);
    assert(budget.remainingMs(3000, budget.end + 1ms) == 0);
}

void observations() {
    Time t{};
    auto now = [&] { return t; };
    auto sleep = [&](Time until) { t = until; };
    auto changed = [](Sample const& s) { return s.nodes.front() != 1; };
    auto first = std::make_shared<Sample>(Sample{{1}});
    std::vector<int> waits;
    auto read = [&](ObservationBudget budget) {
        int ms = budget.remainingMs(3000, t);
        waits.push_back(ms);
        t += std::chrono::milliseconds(std::min(10, ms));
        return waits.size() == 1 ? first : nullptr;
    };

    auto zero = observe({t}, read, changed, now, sleep);
    assert(!zero.first && zero.second == "unverified" && waits.empty() && t == Time{});

    auto shortPoll = observe({t + 19ms}, read, changed, now, sleep);
    assert(shortPoll.first == first && shortPoll.second == "unchanged");
    assert(t == Time{} + 19ms && waits == std::vector<int>{19});

    waits.clear();
    auto retry = observe({t + 45ms}, read, changed, now, sleep);
    assert(retry.first == first && retry.second == "unchanged");
    assert((waits == std::vector<int>{45, 5}));

    waits.clear();
    first->nodes = {2};
    auto settle = observe({t + 13ms}, read, changed, now, sleep);
    assert(settle.first == first && settle.second == "changed");
    assert((waits == std::vector<int>{13, 3}));

    waits.clear();
    auto noSettle = observe({t + 10ms}, read, changed, now, sleep);
    assert(noSettle.first == first && noSettle.second == "changed" && waits.size() == 1);

    waits.clear();
    first->nodes.clear();
    ObservationBudget budget{t + 14ms};
    auto closed = observe(budget, read, changed, now, sleep);
    assert(closed.second == "closed" && waits.size() == 1);
    assert(budget.remainingMs(3000, t) == 4); // front screen
}

void truncation() {
    using Reply = std::map<std::string, std::variant<bool, std::string>>;
    std::vector<std::string> diff, lines;
    std::string expectedView, expectedDiff;
    for (int i = 0; i < 125; ++i) {
        lines.push_back("line " + std::to_string(i));
        expectedView += lines.back() + "\n";
        if (i < 40) {
            diff.push_back("+ " + lines.back());
            expectedDiff += diff.back() + "\n";
        }
    }
    Reply reply;
    addActionDiff(reply, {}, lines);
    assert(reply.empty());
    addActionDiff(reply, diff, lines);
    assert(reply.size() == 1 && std::get<std::string>(reply.at("diff")) == expectedDiff);
    reply.clear();
    diff.push_back("- gone");
    addActionDiff(reply, diff, lines);
    assert(reply.size() == 4);
    assert(std::get<bool>(reply.at("truncated")) && std::get<bool>(reply.at("full")));
    assert(std::get<std::string>(reply.at("diff")) == expectedDiff);
    assert(std::get<std::string>(reply.at("view")) == expectedView);
}

} // namespace

int main() {
    deadlines();
    observations();
    truncation();
}
