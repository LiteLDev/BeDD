#pragma once

#include <atomic>
#include <cstdint>
#include <functional>
#include <initializer_list>
#include <list>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace bedd::ws {

constexpr uint8_t kText       = 0x1;
constexpr uint8_t kBinary     = 0x2;
constexpr size_t  kMaxMessage = 16u << 20;

class Connection {
public:
    Connection(int fd, uint64_t id, std::atomic<bool> const* serverStopping);
    ~Connection();
    Connection(Connection const&)            = delete;
    Connection& operator=(Connection const&) = delete;

    [[nodiscard]] uint64_t id() const noexcept { return mId; }
    bool                   send(uint8_t opcode, std::initializer_list<std::string_view> parts);
    bool                   sendText(std::string_view text) { return send(kText, {text}); }
    bool                   sendBinary(std::string_view data) { return send(kBinary, {data}); }
    /// Non-stalling binary frame send for high-rate video streams.
    /// Drops cleanly (returns true, *droppedOut = true) when mSendMutex is busy or socket
    /// is backpressured before any byte of the frame is written. Closes the connection and
    /// returns false if a partial frame stalls past maxStallMs or the socket errors.
    bool                   sendBinaryStream(std::string_view data, int maxStallMs = 300, bool* droppedOut = nullptr);
    void                   close(uint16_t code, std::string_view reason);
    [[nodiscard]] bool     closed() const noexcept { return mClosed.load(std::memory_order_acquire); }

    bool                           sendFrame(uint8_t opcode, std::initializer_list<std::string_view> parts);
    void                           markClosed() noexcept { mClosed.store(true, std::memory_order_release); }
    [[nodiscard]] int              fd() const noexcept { return mFd; }
    [[nodiscard]] std::atomic<bool> const* closedFlag() const noexcept { return &mClosed; }

private:
    int                      mFd;
    uint64_t                 mId;
    std::atomic<bool> const* mServerStopping;
    std::mutex               mSendMutex;
    std::atomic<bool>        mClosed{false};
    bool                     mCloseSent = false; // guarded by mSendMutex
};

struct Handlers {
    std::function<void(std::shared_ptr<Connection> const&)>                                    open;
    std::function<void(std::shared_ptr<Connection> const&, uint8_t opcode, std::string&& data)> message;
    std::function<void(std::shared_ptr<Connection> const&, bool stopping)>                     closed;
};

struct Config {
    int                      port       = 0; // 0 = ephemeral port
    int                      maxClients = 8;
    std::string              token; // 64 hex chars
    std::vector<std::string> allowOrigins;
};

class Server {
public:
    Server() = default;
    ~Server();
    Server(Server const&)            = delete;
    Server& operator=(Server const&) = delete;

    /// Binds 127.0.0.1:<port> and starts accepting. Returns bound port, or 0 on failure.
    int  start(Config config, Handlers handlers);
    /// Closes listener and active connections and joins all threads.
    void stop();

    [[nodiscard]] int  port() const noexcept { return mBoundPort.load(std::memory_order_acquire); }
    [[nodiscard]] int  connections() const noexcept { return mUpgraded.load(std::memory_order_acquire); }
    [[nodiscard]] bool isRunning() const noexcept { return mRunning.load(std::memory_order_acquire); }

private:
    struct Slot {
        std::shared_ptr<Connection> conn;
        std::thread                 thread;
        std::atomic<bool>           done{false};
    };

    void acceptLoop();
    void runSlot(Slot& slot, int fd, uint64_t id);
    void serveSocket(Slot& slot, int fd, uint64_t id);
    bool handshake(int fd, struct Reader& in, std::string& who);
    void reapLocked();

    std::atomic<bool>                mStopping{false};
    std::atomic<bool>                mRunning{false};
    std::atomic<int>                 mBoundPort{0};
    std::atomic<int>                 mUpgraded{0};
    Config                           mConfig;
    Handlers                         mHandlers;
    int                              mListenFd = -1;
    std::thread                      mAcceptor;
    std::mutex                       mSlotsMutex;
    std::list<std::unique_ptr<Slot>> mSlots;
    uint64_t                         mNextId = 0;
};

/// 32 random bytes from /dev/urandom encoded as 64 lowercase hex characters.
[[nodiscard]] std::string newToken();

/// Computes RFC 6455 Sec-WebSocket-Accept for a client Sec-WebSocket-Key.
[[nodiscard]] std::string computeAcceptKey(std::string_view key);

} // namespace bedd::ws
