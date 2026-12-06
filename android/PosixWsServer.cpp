#include "PosixWsServer.h"

#include <arpa/inet.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <sys/socket.h>
#include <sys/uio.h>
#include <unistd.h>

#include <algorithm>
#include <array>
#include <cctype>
#include <cerrno>
#include <chrono>
#include <cstring>
#include <stdexcept>
#include <unordered_map>

namespace bedd::ws {

namespace {

using namespace std::chrono_literals;
using Clock = std::chrono::steady_clock;

constexpr int    kPollMs         = 100;
constexpr size_t kMaxRequest     = 16 << 10;
constexpr auto   kHandshakeLimit = 10s;
constexpr auto   kSendStall      = 30s;
constexpr int    kExtraThreads   = 8;

enum : uint8_t { kContinuation = 0x0, kClose = 0x8, kPing = 0x9, kPong = 0xA };

std::string lower(std::string_view s) {
    std::string r(s);
    for (auto& c : r) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return r;
}

std::string_view trim(std::string_view s) {
    while (!s.empty() && (s.front() == ' ' || s.front() == '\t')) s.remove_prefix(1);
    while (!s.empty() && (s.back() == ' ' || s.back() == '\t')) s.remove_suffix(1);
    return s;
}

bool hasToken(std::string_view value, std::string_view token) {
    std::string v = lower(value);
    std::string t = lower(token);
    size_t      start = 0;
    while (start <= v.size()) {
        size_t end = v.find(',', start);
        if (end == std::string::npos) end = v.size();
        if (trim(std::string_view(v).substr(start, end - start)) == t) return true;
        start = end + 1;
    }
    return false;
}

bool constantTimeEqual(std::string_view a, std::string_view b) {
    if (a.size() != b.size()) return false;
    volatile unsigned char diff = 0;
    for (size_t i = 0; i < a.size(); ++i) {
        diff = static_cast<unsigned char>(diff | static_cast<unsigned char>(a[i] ^ b[i]));
    }
    return diff == 0;
}

// ---------------------------------------------------------------------------------------------
// Self-contained RFC 3174 SHA-1 + Base64
// ---------------------------------------------------------------------------------------------
inline uint32_t rol32(uint32_t v, unsigned bits) {
    return (v << bits) | (v >> (32u - bits));
}

std::array<uint8_t, 20> sha1(uint8_t const* data, size_t len) {
    uint32_t h0 = 0x67452301u;
    uint32_t h1 = 0xEFCDAB89u;
    uint32_t h2 = 0x98BADCFEu;
    uint32_t h3 = 0x10325476u;
    uint32_t h4 = 0xC3D2E1F0u;

    uint64_t const bitLen = static_cast<uint64_t>(len) * 8u;
    size_t const   paddedLen = ((len + 9u + 63u) / 64u) * 64u;
    std::vector<uint8_t> buf(paddedLen, 0);
    if (len > 0) std::memcpy(buf.data(), data, len);
    buf[len] = 0x80u;
    for (int i = 0; i < 8; ++i) {
        buf[paddedLen - 8 + static_cast<size_t>(i)] = static_cast<uint8_t>((bitLen >> ((7 - i) * 8)) & 0xFFu);
    }

    uint32_t w[80];
    for (size_t offset = 0; offset < paddedLen; offset += 64) {
        for (int i = 0; i < 16; ++i) {
            size_t const p = offset + static_cast<size_t>(i) * 4u;
            w[i] = (static_cast<uint32_t>(buf[p]) << 24)
                 | (static_cast<uint32_t>(buf[p + 1]) << 16)
                 | (static_cast<uint32_t>(buf[p + 2]) << 8)
                 | static_cast<uint32_t>(buf[p + 3]);
        }
        for (int i = 16; i < 80; ++i) {
            w[i] = rol32(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
        }

        uint32_t a = h0;
        uint32_t b = h1;
        uint32_t c = h2;
        uint32_t d = h3;
        uint32_t e = h4;

        for (int i = 0; i < 80; ++i) {
            uint32_t f = 0;
            uint32_t k = 0;
            if (i < 20) {
                f = (b & c) | ((~b) & d);
                k = 0x5A827999u;
            } else if (i < 40) {
                f = b ^ c ^ d;
                k = 0x6ED9EBA1u;
            } else if (i < 60) {
                f = (b & c) | (b & d) | (c & d);
                k = 0x8F1BBCDCu;
            } else {
                f = b ^ c ^ d;
                k = 0xCA62C1D6u;
            }
            uint32_t temp = rol32(a, 5) + f + e + k + w[i];
            e = d;
            d = c;
            c = rol32(b, 30);
            b = a;
            a = temp;
        }

        h0 += a;
        h1 += b;
        h2 += c;
        h3 += d;
        h4 += e;
    }

    std::array<uint8_t, 20> digest{};
    uint32_t const hs[5] = {h0, h1, h2, h3, h4};
    for (int i = 0; i < 5; ++i) {
        digest[static_cast<size_t>(i * 4 + 0)] = static_cast<uint8_t>((hs[i] >> 24) & 0xFFu);
        digest[static_cast<size_t>(i * 4 + 1)] = static_cast<uint8_t>((hs[i] >> 16) & 0xFFu);
        digest[static_cast<size_t>(i * 4 + 2)] = static_cast<uint8_t>((hs[i] >> 8) & 0xFFu);
        digest[static_cast<size_t>(i * 4 + 3)] = static_cast<uint8_t>(hs[i] & 0xFFu);
    }
    return digest;
}

std::string base64Encode(uint8_t const* data, size_t size) {
    static char const kChars[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string       out;
    out.reserve(((size + 2) / 3) * 4);
    for (size_t i = 0; i < size; i += 3) {
        uint32_t v = static_cast<uint32_t>(data[i]) << 16;
        if (i + 1 < size) v |= static_cast<uint32_t>(data[i + 1]) << 8;
        if (i + 2 < size) v |= data[i + 2];
        out += kChars[(v >> 18) & 63];
        out += kChars[(v >> 12) & 63];
        out += (i + 1 < size) ? kChars[(v >> 6) & 63] : '=';
        out += (i + 2 < size) ? kChars[v & 63] : '=';
    }
    return out;
}

bool validUtf8(std::string_view s) {
    size_t i = 0;
    while (i < s.size()) {
        auto c = static_cast<unsigned char>(s[i]);
        if (c < 0x80) {
            ++i;
            continue;
        }
        int n = c >= 0xF8 ? -1 : c >= 0xF0 ? 3 : c >= 0xE0 ? 2 : c >= 0xC0 ? 1 : -1;
        if (n < 0 || i + static_cast<size_t>(n) >= s.size()) return false;
        uint32_t cp = n == 3 ? (c & 0x07u) : n == 2 ? (c & 0x0Fu) : (c & 0x1Fu);
        for (int k = 1; k <= n; ++k) {
            auto cc = static_cast<unsigned char>(s[i + static_cast<size_t>(k)]);
            if ((cc & 0xC0) != 0x80) return false;
            cp = (cp << 6) | (cc & 0x3Fu);
        }
        if ((n == 1 && cp < 0x80) || (n == 2 && cp < 0x800) || (n == 3 && cp < 0x10000) || cp > 0x10FFFF
            || (cp >= 0xD800 && cp <= 0xDFFF)) {
            return false;
        }
        i += static_cast<size_t>(n) + 1;
    }
    return true;
}

bool setNonBlocking(int fd) {
    int flags = ::fcntl(fd, F_GETFL, 0);
    if (flags < 0) return false;
    return ::fcntl(fd, F_SETFL, flags | O_NONBLOCK) == 0;
}

void setCloExec(int fd) {
    int flags = ::fcntl(fd, F_GETFD, 0);
    if (flags >= 0) ::fcntl(fd, F_SETFD, flags | FD_CLOEXEC);
}

enum class Wait { Ready, Timeout, Stop };

Wait waitFor(int fd, short events, std::atomic<bool> const* serverStopping, std::atomic<bool> const* abort) {
    pollfd pfd{fd, events, 0};
    int    r = ::poll(&pfd, 1, kPollMs);
    if ((serverStopping && serverStopping->load(std::memory_order_acquire))
        || (abort && abort->load(std::memory_order_acquire))) {
        return Wait::Stop;
    }
    if (r < 0) {
        if (errno == EINTR) return Wait::Timeout;
        return Wait::Stop;
    }
    return r == 0 ? Wait::Timeout : Wait::Ready;
}

enum class SendIovResult { Sent, Dropped, Failed };

SendIovResult sendAllIov(
    int                      fd,
    iovec*                   iov,
    int                      iovcnt,
    std::atomic<bool> const* serverStopping,
    std::chrono::milliseconds stallLimit,
    bool                     ignoreStop,
    bool                     dropIfImmediateWouldBlock
) {
    int  idx        = 0;
    bool anyWritten = false;
    auto lastProgress = Clock::now();

    while (idx < iovcnt) {
        if (iov[idx].iov_len == 0) {
            ++idx;
            continue;
        }

        msghdr msg{};
        msg.msg_iov    = iov + idx;
        msg.msg_iovlen = static_cast<decltype(msg.msg_iovlen)>(iovcnt - idx);

        ssize_t n = ::sendmsg(fd, &msg, MSG_NOSIGNAL);
        if (n > 0) {
            anyWritten   = true;
            lastProgress = Clock::now();
            size_t rem   = static_cast<size_t>(n);
            while (idx < iovcnt && rem > 0) {
                if (rem >= iov[idx].iov_len) {
                    rem -= iov[idx].iov_len;
                    iov[idx].iov_len = 0;
                    ++idx;
                } else {
                    iov[idx].iov_base = static_cast<char*>(iov[idx].iov_base) + rem;
                    iov[idx].iov_len -= rem;
                    rem = 0;
                }
            }
            continue;
        }
        if (n < 0 && errno == EINTR) continue;
        if (n < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) {
            if (dropIfImmediateWouldBlock && !anyWritten) {
                return SendIovResult::Dropped;
            }
            auto const elapsed = Clock::now() - lastProgress;
            if (elapsed > stallLimit) {
                return SendIovResult::Failed;
            }
            auto const remainingMs =
                std::chrono::duration_cast<std::chrono::milliseconds>(stallLimit - elapsed).count();
            int const waitMs = static_cast<int>(std::clamp<int64_t>(remainingMs, 1, kPollMs));
            pollfd    pfd{fd, POLLOUT, 0};
            int       pr = ::poll(&pfd, 1, waitMs);
            if (pr < 0 && errno != EINTR) return SendIovResult::Failed;
            if (!ignoreStop && serverStopping && serverStopping->load(std::memory_order_acquire)) {
                return SendIovResult::Failed;
            }
            continue;
        }
        return SendIovResult::Failed;
    }
    return SendIovResult::Sent;
}

bool sendAll(int fd, std::string_view data, std::atomic<bool> const* serverStopping, bool ignoreStop = false) {
    if (data.empty()) return true;
    iovec iov{};
    iov.iov_base = const_cast<char*>(data.data());
    iov.iov_len  = data.size();
    return sendAllIov(
               fd,
               &iov,
               1,
               serverStopping,
               ignoreStop ? std::chrono::milliseconds(1000)
                          : std::chrono::duration_cast<std::chrono::milliseconds>(kSendStall),
               ignoreStop,
               false
           )
        == SendIovResult::Sent;
}

size_t encodeWsFrameHeader(uint8_t opcode, uint64_t len, uint8_t head[10]) {
    size_t pos  = 0;
    head[pos++] = static_cast<uint8_t>(0x80u | opcode);
    if (len < 126u) {
        head[pos++] = static_cast<uint8_t>(len);
    } else if (len <= 0xFFFFu) {
        head[pos++] = 126u;
        head[pos++] = static_cast<uint8_t>((len >> 8) & 0xFFu);
        head[pos++] = static_cast<uint8_t>(len & 0xFFu);
    } else {
        head[pos++] = 127u;
        for (int i = 7; i >= 0; --i) {
            head[pos++] = static_cast<uint8_t>((len >> (i * 8)) & 0xFFu);
        }
    }
    return pos;
}

void rejectHttp(int fd, int status, char const* reason, std::string_view extra = {}) {
    std::string body = std::string(reason) + "\n";
    std::string resp = "HTTP/1.1 " + std::to_string(status) + " " + reason
                     + "\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: "
                     + std::to_string(body.size())
                     + "\r\nConnection: close\r\n";
    resp.append(extra);
    resp += "\r\n";
    resp += body;
    sendAll(fd, resp, nullptr, true);
}

struct Request {
    std::string                                  method;
    std::string                                  target;
    std::unordered_map<std::string, std::string> headers;
};

bool parseRequest(std::string_view head, Request& req) {
    size_t eol = head.find("\r\n");
    if (eol == std::string_view::npos) return false;
    std::string_view line = head.substr(0, eol);
    size_t           sp1  = line.find(' ');
    size_t           sp2  = line.rfind(' ');
    if (sp1 == std::string_view::npos || sp2 == sp1) return false;
    req.method = std::string(line.substr(0, sp1));
    req.target = std::string(line.substr(sp1 + 1, sp2 - sp1 - 1));
    if (!line.substr(sp2 + 1).starts_with("HTTP/1.")) return false;
    size_t pos = eol + 2;
    while (pos < head.size()) {
        size_t end = head.find("\r\n", pos);
        if (end == std::string_view::npos) end = head.size();
        std::string_view h     = head.substr(pos, end - pos);
        size_t           colon = h.find(':');
        if (colon != std::string_view::npos) {
            std::string name  = lower(trim(h.substr(0, colon)));
            std::string value = std::string(trim(h.substr(colon + 1)));
            auto [it, fresh]  = req.headers.try_emplace(name, value);
            if (!fresh) it->second += ", " + value;
        }
        pos = end + 2;
    }
    return true;
}

std::string getHeader(Request const& req, char const* name) {
    auto it = req.headers.find(name);
    return it == req.headers.end() ? std::string() : it->second;
}

std::string queryToken(std::string_view query) {
    size_t start = 0;
    while (start < query.size()) {
        size_t           end = query.find('&', start);
        std::string_view kv  = query.substr(start, end == std::string_view::npos ? std::string_view::npos : end - start);
        if (kv.starts_with("token=")) return std::string(kv.substr(6));
        if (end == std::string_view::npos) break;
        start = end + 1;
    }
    return {};
}

} // namespace

struct Reader {
    int                      fd;
    std::atomic<bool> const* serverStopping = nullptr;
    std::atomic<bool> const* abort          = nullptr;
    std::string              buf;
    size_t                   pos = 0;

    bool fill(Clock::time_point deadline = Clock::time_point::max()) {
        for (;;) {
            char    chunk[16384];
            ssize_t n = ::recv(fd, chunk, sizeof(chunk), 0);
            if (n > 0) {
                if (pos > 0 && pos == buf.size()) {
                    buf.clear();
                    pos = 0;
                }
                buf.append(chunk, static_cast<size_t>(n));
                return true;
            }
            if (n == 0) return false;
            if (errno == EINTR) continue;
            if (errno != EAGAIN && errno != EWOULDBLOCK) return false;
            if (waitFor(fd, POLLIN, serverStopping, abort) == Wait::Stop) return false;
            if (Clock::now() > deadline) return false;
        }
    }

    bool read(void* out, size_t n) {
        while (buf.size() - pos < n) {
            if (!fill()) return false;
        }
        std::memcpy(out, buf.data() + pos, n);
        pos += n;
        if (pos == buf.size()) {
            buf.clear();
            pos = 0;
        }
        return true;
    }

    bool read(std::string& out, size_t n) {
        out.resize(n);
        return n == 0 || read(out.data(), n);
    }
};

// ---------------------------------------------------------------------------------------------
// Connection
// ---------------------------------------------------------------------------------------------
Connection::Connection(int fd, uint64_t id, std::atomic<bool> const* serverStopping)
    : mFd(fd), mId(id), mServerStopping(serverStopping) {}

Connection::~Connection() {
    if (mFd >= 0) {
        ::close(mFd);
        mFd = -1;
    }
}

bool Connection::sendFrame(uint8_t opcode, std::initializer_list<std::string_view> parts) {
    uint64_t len = 0;
    for (auto p : parts) len += p.size();

    uint8_t      head[10]{};
    size_t const headLen = encodeWsFrameHeader(opcode, len, head);
    bool const   closing = (opcode == kClose);
    auto const   stall   = closing ? std::chrono::milliseconds(1000)
                                   : std::chrono::duration_cast<std::chrono::milliseconds>(kSendStall);

    constexpr size_t kStackIovCap = 16u;
    iovec            stackIov[kStackIovCap];
    std::vector<iovec> heapIov;
    iovec*           iov = stackIov;
    if (1u + parts.size() > kStackIovCap) {
        heapIov.resize(1u + parts.size());
        iov = heapIov.data();
    }

    int count           = 0;
    iov[count].iov_base = head;
    iov[count].iov_len  = headLen;
    ++count;
    for (auto p : parts) {
        if (!p.empty()) {
            iov[count].iov_base = const_cast<char*>(p.data());
            iov[count].iov_len  = p.size();
            ++count;
        }
    }

    return sendAllIov(mFd, iov, count, mServerStopping, stall, closing, false) == SendIovResult::Sent;
}

bool Connection::send(uint8_t opcode, std::initializer_list<std::string_view> parts) {
    std::lock_guard lock(mSendMutex);
    if (mClosed.load(std::memory_order_acquire) || mCloseSent) return false;
    if (sendFrame(opcode, parts)) return true;
    mCloseSent = true;
    mClosed.store(true, std::memory_order_release);
    return false;
}

bool Connection::sendBinaryStream(std::string_view data, int maxStallMs, bool* droppedOut) {
    if (droppedOut) *droppedOut = false;

    std::unique_lock lock(mSendMutex, std::try_to_lock);
    if (!lock.owns_lock()) {
        if (droppedOut) *droppedOut = true;
        return !mClosed.load(std::memory_order_acquire);
    }
    if (mClosed.load(std::memory_order_acquire) || mCloseSent) return false;

    uint8_t      head[10]{};
    size_t const headLen = encodeWsFrameHeader(kBinary, data.size(), head);

    iovec iov[2]{};
    int   count         = 0;
    iov[count].iov_base = head;
    iov[count].iov_len  = headLen;
    ++count;
    if (!data.empty()) {
        iov[count].iov_base = const_cast<char*>(data.data());
        iov[count].iov_len  = data.size();
        ++count;
    }

    auto const          stall = std::chrono::milliseconds(std::max(1, maxStallMs));
    SendIovResult const res   = sendAllIov(mFd, iov, count, mServerStopping, stall, false, true);
    if (res == SendIovResult::Sent) {
        return true;
    }
    if (res == SendIovResult::Dropped) {
        if (droppedOut) *droppedOut = true;
        return true;
    }
    mCloseSent = true;
    mClosed.store(true, std::memory_order_release);
    return false;
}

void Connection::close(uint16_t code, std::string_view reason) {
    std::lock_guard lock(mSendMutex);
    mClosed.store(true, std::memory_order_release);
    if (mCloseSent) return;
    mCloseSent = true;
    std::string body;
    body.reserve(2 + std::min<size_t>(reason.size(), 123));
    body += static_cast<char>((code >> 8) & 0xFFu);
    body += static_cast<char>(code & 0xFFu);
    body.append(reason.substr(0, 123));
    sendFrame(kClose, {body});
}

// ---------------------------------------------------------------------------------------------
// Server
// ---------------------------------------------------------------------------------------------
Server::~Server() { stop(); }

bool Server::handshake(int fd, Reader& in, std::string& who) {
    auto   deadline = Clock::now() + kHandshakeLimit;
    size_t end      = std::string::npos;
    while ((end = in.buf.find("\r\n\r\n")) == std::string::npos) {
        if (in.buf.size() > kMaxRequest) {
            rejectHttp(fd, 431, "Request Header Fields Too Large");
            return false;
        }
        if (!in.fill(deadline)) return false;
    }

    Request req;
    if (!parseRequest(std::string_view(in.buf).substr(0, end + 2), req)) {
        rejectHttp(fd, 400, "Bad Request");
        return false;
    }
    in.pos = end + 4;
    if (in.pos == in.buf.size()) {
        in.buf.clear();
        in.pos = 0;
    }

    std::string_view target(req.target);
    size_t           q     = target.find('?');
    std::string_view path  = target.substr(0, q);
    std::string_view query = (q == std::string_view::npos) ? std::string_view() : target.substr(q + 1);
    if (path != "/v1") {
        rejectHttp(fd, 404, "Not Found");
        return false;
    }

    if (auto origin = req.headers.find("origin"); origin != req.headers.end()) {
        bool allowed = std::any_of(mConfig.allowOrigins.begin(), mConfig.allowOrigins.end(), [&](std::string const& o) {
            return lower(o) == lower(origin->second);
        });
        if (!allowed) {
            rejectHttp(fd, 403, "Forbidden");
            return false;
        }
    }

    std::string token = queryToken(query);
    if (std::string auth = getHeader(req, "authorization"); !auth.empty()) {
        std::string_view a(auth);
        if (a.size() > 7 && lower(a.substr(0, 7)) == "bearer ") {
            token = std::string(trim(a.substr(7)));
        }
    }
    if (!constantTimeEqual(token, mConfig.token)) {
        rejectHttp(fd, 401, "Unauthorized", "WWW-Authenticate: Bearer\r\n");
        return false;
    }

    if (req.method != "GET") {
        rejectHttp(fd, 405, "Method Not Allowed", "Allow: GET\r\n");
        return false;
    }
    if (!hasToken(getHeader(req, "upgrade"), "websocket") || !hasToken(getHeader(req, "connection"), "upgrade")) {
        rejectHttp(fd, 426, "Upgrade Required", "Upgrade: websocket\r\nSec-WebSocket-Version: 13\r\n");
        return false;
    }
    if (getHeader(req, "sec-websocket-version") != "13") {
        rejectHttp(fd, 426, "Upgrade Required", "Sec-WebSocket-Version: 13\r\n");
        return false;
    }
    std::string key = getHeader(req, "sec-websocket-key");
    if (key.empty()) {
        rejectHttp(fd, 400, "Bad Request");
        return false;
    }

    if (mUpgraded.fetch_add(1, std::memory_order_acq_rel) >= mConfig.maxClients) {
        mUpgraded.fetch_sub(1, std::memory_order_acq_rel);
        rejectHttp(fd, 503, "Service Unavailable");
        return false;
    }

    std::string resp = "HTTP/1.1 101 Switching Protocols\r\n"
                       "Upgrade: websocket\r\n"
                       "Connection: Upgrade\r\n"
                       "Sec-WebSocket-Accept: "
                     + computeAcceptKey(key) + "\r\n\r\n";
    if (!sendAll(fd, resp, &mStopping)) {
        mUpgraded.fetch_sub(1, std::memory_order_acq_rel);
        return false;
    }
    who = getHeader(req, "user-agent");
    return true;
}

void Server::serveSocket(Slot& slot, int fd, uint64_t id) {
    Reader      in{fd, &mStopping, nullptr, {}, 0};
    std::string who;
    if (!handshake(fd, in, who)) {
        ::shutdown(fd, SHUT_WR);
        ::close(fd);
        return;
    }

    auto conn = std::make_shared<Connection>(fd, id, &mStopping);
    {
        std::lock_guard lock(mSlotsMutex);
        slot.conn = conn;
    }
    in.abort = conn->closedFlag();

    uint16_t closeCode = 0;
    try {
        if (mHandlers.open) mHandlers.open(conn);

        std::string message;
        uint8_t     messageOpcode = 0;
        std::string payload;
        for (;;) {
            if (conn->closed()) {
                closeCode = 0;
                break;
            }
            uint8_t h[2]{};
            if (!in.read(h, 2)) {
                closeCode = 0;
                break;
            }
            bool const    fin    = (h[0] & 0x80u) != 0;
            uint8_t const opcode = h[0] & 0x0Fu;
            if ((h[0] & 0x70u) != 0 || (h[1] & 0x80u) == 0) {
                closeCode = 1002;
                break;
            }
            uint64_t len = h[1] & 0x7Fu;
            if (len == 126) {
                uint8_t b[2]{};
                if (!in.read(b, 2)) {
                    closeCode = 0;
                    break;
                }
                len = (static_cast<uint64_t>(b[0]) << 8) | b[1];
            } else if (len == 127) {
                uint8_t b[8]{};
                if (!in.read(b, 8)) {
                    closeCode = 0;
                    break;
                }
                if ((b[0] & 0x80u) != 0) {
                    closeCode = 1002;
                    break;
                }
                len = 0;
                for (uint8_t x : b) len = (len << 8) | x;
            }

            bool const control = (opcode & 0x08u) != 0;
            if (control && (!fin || len > 125)) {
                closeCode = 1002;
                break;
            }
            if (!control && (len > kMaxMessage || message.size() + len > kMaxMessage)) {
                closeCode = 1009;
                break;
            }

            uint8_t mask[4]{};
            if (!in.read(mask, 4) || !in.read(payload, static_cast<size_t>(len))) {
                closeCode = 0;
                break;
            }
            for (size_t i = 0; i < payload.size(); ++i) {
                payload[i] = static_cast<char>(static_cast<uint8_t>(payload[i]) ^ mask[i & 3]);
            }

            if (opcode == kClose) {
                uint16_t code = 1000;
                if (payload.size() >= 2) {
                    code = static_cast<uint16_t>((static_cast<uint8_t>(payload[0]) << 8) | static_cast<uint8_t>(payload[1]));
                } else if (payload.size() == 1) {
                    closeCode = 1002;
                    break;
                }
                bool valid = (code >= 1000 && code <= 1003) || (code >= 1007 && code <= 1011) || (code >= 3000 && code <= 4999);
                closeCode  = valid ? code : 1002;
                break;
            }
            if (opcode == kPing) {
                conn->send(kPong, {payload});
                continue;
            }
            if (opcode == kPong) {
                continue;
            }
            if (opcode == kContinuation) {
                if (!messageOpcode) {
                    closeCode = 1002;
                    break;
                }
                message += payload;
            } else if (opcode == kText || opcode == kBinary) {
                if (messageOpcode) {
                    closeCode = 1002;
                    break;
                }
                messageOpcode = opcode;
                message       = std::move(payload);
                payload.clear();
            } else {
                closeCode = 1002;
                break;
            }

            if (!fin) continue;
            if (messageOpcode == kText && !validUtf8(message)) {
                closeCode = 1007;
                break;
            }
            uint8_t const op = messageOpcode;
            messageOpcode    = 0;
            if (mHandlers.message) mHandlers.message(conn, op, std::move(message));
            message.clear();
        }
    } catch (...) {
        closeCode = 1011;
    }

    if (closeCode) {
        char const* reason = closeCode == 1009 ? "message too big"
                           : closeCode == 1002 ? "protocol error"
                           : closeCode == 1007 ? "invalid UTF-8"
                                               : "";
        conn->close(closeCode, reason);
    } else {
        conn->close(1000, "");
    }
    conn->markClosed();
    mUpgraded.fetch_sub(1, std::memory_order_acq_rel);

    ::shutdown(fd, SHUT_WR);
    auto until = Clock::now() + (mStopping.load(std::memory_order_acquire) ? 200ms : 500ms);
    for (char sink[4096]; Clock::now() < until;) {
        ssize_t n = ::recv(fd, sink, sizeof(sink), 0);
        if (n == 0) break;
        if (n < 0 && errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR) break;
        if (n < 0) {
            pollfd pfd{fd, POLLIN, 0};
            ::poll(&pfd, 1, 50);
        }
    }

    try {
        if (mHandlers.closed) mHandlers.closed(conn, mStopping.load(std::memory_order_acquire));
    } catch (...) {
    }
}

void Server::runSlot(Slot& slot, int fd, uint64_t id) {
    try {
        serveSocket(slot, fd, id);
    } catch (...) {
    }
    std::lock_guard lock(mSlotsMutex);
    slot.conn.reset();
    slot.done.store(true, std::memory_order_release);
}

void Server::reapLocked() {
    for (auto it = mSlots.begin(); it != mSlots.end();) {
        if ((*it)->done.load(std::memory_order_acquire)) {
            if ((*it)->thread.joinable()) (*it)->thread.join();
            it = mSlots.erase(it);
        } else {
            ++it;
        }
    }
}

void Server::acceptLoop() {
    while (!mStopping.load(std::memory_order_acquire)) {
        pollfd pfd{mListenFd, POLLIN, 0};
        int    r = ::poll(&pfd, 1, 200);
        {
            std::lock_guard lock(mSlotsMutex);
            reapLocked();
        }
        if (mStopping.load(std::memory_order_acquire)) break;
        if (r <= 0) continue;

        int clientFd = ::accept(mListenFd, nullptr, nullptr);
        if (clientFd < 0) continue;
        setCloExec(clientFd);
        setNonBlocking(clientFd);
        int noDelay = 1;
        ::setsockopt(clientFd, IPPROTO_TCP, TCP_NODELAY, &noDelay, sizeof(noDelay));
        int sndBuf = 256 * 1024;
        ::setsockopt(clientFd, SOL_SOCKET, SO_SNDBUF, &sndBuf, sizeof(sndBuf));

        bool full = false;
        {
            std::lock_guard lock(mSlotsMutex);
            full = static_cast<int>(mSlots.size()) >= mConfig.maxClients + kExtraThreads;
            if (!full) {
                auto& slot   = mSlots.emplace_back(std::make_unique<Slot>());
                uint64_t id  = ++mNextId;
                slot->thread = std::thread([this, p = slot.get(), clientFd, id] { runSlot(*p, clientFd, id); });
            }
        }
        if (full) {
            rejectHttp(clientFd, 503, "Service Unavailable");
            ::close(clientFd);
        }
    }
}

int Server::start(Config config, Handlers handlers) {
    if (mRunning.load(std::memory_order_acquire) || mAcceptor.joinable()) return 0;

    mConfig            = std::move(config);
    mConfig.maxClients = std::max(1, mConfig.maxClients);
    if (mConfig.token.empty()) mConfig.token = newToken();
    mHandlers = std::move(handlers);
    mStopping.store(false, std::memory_order_release);

    int fd = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (fd < 0) return 0;
    setCloExec(fd);

    int reuse = 1;
    ::setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof(reuse));

    sockaddr_in addr{};
    addr.sin_family      = AF_INET;
    addr.sin_port        = htons(static_cast<uint16_t>(std::clamp(mConfig.port, 0, 65535)));
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);

    if (::bind(fd, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0 || ::listen(fd, SOMAXCONN) != 0) {
        ::close(fd);
        return 0;
    }

    if (!setNonBlocking(fd)) {
        ::close(fd);
        return 0;
    }

    socklen_t len = sizeof(addr);
    if (::getsockname(fd, reinterpret_cast<sockaddr*>(&addr), &len) != 0) {
        ::close(fd);
        return 0;
    }

    mListenFd = fd;
    int bound = static_cast<int>(ntohs(addr.sin_port));
    mBoundPort.store(bound, std::memory_order_release);
    mRunning.store(true, std::memory_order_release);
    mAcceptor = std::thread([this] { acceptLoop(); });
    return bound;
}

void Server::stop() {
    mStopping.store(true, std::memory_order_release);
    if (mAcceptor.joinable()) {
        mAcceptor.join();
    }
    if (mListenFd >= 0) {
        ::close(mListenFd);
        mListenFd = -1;
    }

    std::list<std::unique_ptr<Slot>>         slots;
    std::vector<std::shared_ptr<Connection>> open;
    {
        std::lock_guard lock(mSlotsMutex);
        slots.swap(mSlots);
        for (auto& slot : slots) {
            if (slot->conn) open.push_back(slot->conn);
        }
    }
    for (auto& conn : open) {
        conn->close(1001, "BeDD is unloading");
    }
    open.clear();

    for (auto& slot : slots) {
        if (slot->thread.joinable()) slot->thread.join();
    }

    mHandlers = {};
    mBoundPort.store(0, std::memory_order_release);
    mRunning.store(false, std::memory_order_release);
}

std::string newToken() {
    uint8_t bytes[32]{};
    int     fd = ::open("/dev/urandom", O_RDONLY | O_CLOEXEC);
    if (fd < 0) {
        throw std::runtime_error("failed to open /dev/urandom");
    }
    size_t got = 0;
    while (got < sizeof(bytes)) {
        ssize_t n = ::read(fd, bytes + got, sizeof(bytes) - got);
        if (n > 0) {
            got += static_cast<size_t>(n);
        } else if (n < 0 && errno == EINTR) {
            continue;
        } else {
            ::close(fd);
            throw std::runtime_error("failed to read /dev/urandom");
        }
    }
    ::close(fd);

    static char const kHex[] = "0123456789abcdef";
    std::string       out;
    out.reserve(64);
    for (uint8_t b : bytes) {
        out += kHex[b >> 4];
        out += kHex[b & 0x0Fu];
    }
    return out;
}

std::string computeAcceptKey(std::string_view key) {
    static constexpr std::string_view kGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    std::string                       input;
    input.reserve(key.size() + kGuid.size());
    input.append(key);
    input.append(kGuid);
    auto digest = sha1(reinterpret_cast<uint8_t const*>(input.data()), input.size());
    return base64Encode(digest.data(), digest.size());
}

} // namespace bedd::ws
