#include "MiniPng.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <limits>
#include <zlib.h>

namespace bedd::android {

namespace {

constexpr std::array<uint32_t, 256> makeCrcTable() {
    std::array<uint32_t, 256> table{};
    for (uint32_t i = 0; i < 256; ++i) {
        uint32_t c = i;
        for (int k = 0; k < 8; ++k) {
            c = (c & 1u) ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
        }
        table[i] = c;
    }
    return table;
}

constexpr std::array<uint32_t, 256> kCrcTable = makeCrcTable();

uint32_t crc32Update(uint32_t crc, uint8_t const* data, size_t len) {
    uint32_t c = crc;
    for (size_t i = 0; i < len; ++i) {
        c = kCrcTable[(c ^ data[i]) & 0xFFu] ^ (c >> 8);
    }
    return c;
}

uint32_t adler32Update(uint32_t adler, uint8_t const* data, size_t len) {
    constexpr uint32_t kModAdler = 65521u;
    constexpr size_t   kNMax     = 5552u;
    uint32_t           s1        = adler & 0xFFFFu;
    uint32_t           s2        = (adler >> 16) & 0xFFFFu;

    size_t offset = 0;
    while (offset < len) {
        size_t const chunk = std::min(kNMax, len - offset);
        for (size_t i = 0; i < chunk; ++i) {
            s1 += data[offset + i];
            s2 += s1;
        }
        s1 %= kModAdler;
        s2 %= kModAdler;
        offset += chunk;
    }
    return (s2 << 16) | s1;
}

void appendBe32(std::vector<uint8_t>& out, uint32_t v) {
    out.push_back(static_cast<uint8_t>((v >> 24) & 0xFFu));
    out.push_back(static_cast<uint8_t>((v >> 16) & 0xFFu));
    out.push_back(static_cast<uint8_t>((v >> 8) & 0xFFu));
    out.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void appendLe16(std::vector<uint8_t>& out, uint16_t v) {
    out.push_back(static_cast<uint8_t>(v & 0xFFu));
    out.push_back(static_cast<uint8_t>((v >> 8) & 0xFFu));
}

void appendChunk(std::vector<uint8_t>& out, char const type[4], uint8_t const* data, size_t len) {
    appendBe32(out, static_cast<uint32_t>(len));
    size_t const typePos = out.size();
    out.insert(out.end(), reinterpret_cast<uint8_t const*>(type), reinterpret_cast<uint8_t const*>(type) + 4);
    if (len > 0 && data != nullptr) {
        out.insert(out.end(), data, data + len);
    }
    uint32_t crc = 0xFFFFFFFFu;
    crc          = crc32Update(crc, out.data() + typePos, 4 + len);
    crc ^= 0xFFFFFFFFu;
    appendBe32(out, crc);
}

std::vector<uint8_t> buildStoredZlibStream(std::vector<uint8_t> const& raw) {
    uint32_t const       adler       = adler32Update(1u, raw.data(), raw.size());
    constexpr size_t     kMaxBlock   = 65535u;
    size_t const         numBlocks   = std::max<size_t>(1u, (raw.size() + kMaxBlock - 1u) / kMaxBlock);
    size_t const         zlibEstSize = 2u + raw.size() + numBlocks * 5u + 4u;
    std::vector<uint8_t> zlib;
    zlib.reserve(zlibEstSize);
    zlib.push_back(0x78u); // CMF: CM=8 (DEFLATE), CINFO=7 (32K window)
    zlib.push_back(0x01u); // FLG: FLEVEL=0, FDICT=0, FCHECK=1 ((0x78*256+0x01)%31 == 0)

    size_t offset = 0;
    do {
        size_t const   blockLen = std::min(kMaxBlock, raw.size() - offset);
        bool const     isFinal  = (offset + blockLen == raw.size());
        uint16_t const len16    = static_cast<uint16_t>(blockLen);
        uint16_t const nlen16   = static_cast<uint16_t>(~len16);

        zlib.push_back(isFinal ? 0x01u : 0x00u); // BFINAL + BTYPE=00 (stored)
        appendLe16(zlib, len16);
        appendLe16(zlib, nlen16);
        if (blockLen > 0) {
            zlib.insert(zlib.end(), raw.data() + offset, raw.data() + offset + blockLen);
        }
        offset += blockLen;
    } while (offset < raw.size());
    appendBe32(zlib, adler);
    return zlib;
}

} // namespace

bool cropRgba(
    std::vector<uint8_t> const& src,
    int                         srcWidth,
    int                         srcHeight,
    ImageRegion const&          region,
    std::vector<uint8_t>&       dst,
    int&                        dstWidth,
    int&                        dstHeight,
    std::string*                errorOut
) {
    if (srcWidth <= 0 || srcHeight <= 0) {
        if (errorOut) *errorOut = "invalid source dimensions";
        return false;
    }
    size_t const expectedBytes = static_cast<size_t>(srcWidth) * static_cast<size_t>(srcHeight) * 4u;
    if (src.size() < expectedBytes) {
        if (errorOut) *errorOut = "source RGBA buffer truncated";
        return false;
    }
    if (region.width <= 0 || region.height <= 0) {
        if (errorOut) *errorOut = "region width and height must be positive";
        return false;
    }

    int const x1 = std::clamp(region.x, 0, srcWidth);
    int const y1 = std::clamp(region.y, 0, srcHeight);
    int const x2 = std::clamp(region.x + region.width, 0, srcWidth);
    int const y2 = std::clamp(region.y + region.height, 0, srcHeight);

    if (x2 <= x1 || y2 <= y1) {
        if (errorOut) *errorOut = "region is outside image bounds";
        return false;
    }

    dstWidth  = x2 - x1;
    dstHeight = y2 - y1;
    dst.resize(static_cast<size_t>(dstWidth) * static_cast<size_t>(dstHeight) * 4u);

    size_t const srcStride = static_cast<size_t>(srcWidth) * 4u;
    size_t const dstStride = static_cast<size_t>(dstWidth) * 4u;
    size_t const xOffset   = static_cast<size_t>(x1) * 4u;
    for (int row = 0; row < dstHeight; ++row) {
        uint8_t const* srcRow = src.data() + static_cast<size_t>(y1 + row) * srcStride + xOffset;
        uint8_t*       dstRow = dst.data() + static_cast<size_t>(row) * dstStride;
        std::memcpy(dstRow, srcRow, dstStride);
    }
    return true;
}

void downscaleNearestRgba(
    std::vector<uint8_t> const& src,
    int                         srcWidth,
    int                         srcHeight,
    int                         maxWidth,
    std::vector<uint8_t>&       dst,
    int&                        dstWidth,
    int&                        dstHeight
) {
    if (maxWidth <= 0 || srcWidth <= maxWidth || srcWidth <= 0 || srcHeight <= 0) {
        dst       = src;
        dstWidth  = srcWidth;
        dstHeight = srcHeight;
        return;
    }

    dstWidth  = maxWidth;
    dstHeight = std::max(
        1,
        static_cast<int>(std::llround(static_cast<double>(srcHeight) * static_cast<double>(dstWidth) / srcWidth))
    );
    dst.resize(static_cast<size_t>(dstWidth) * static_cast<size_t>(dstHeight) * 4u);

    size_t const srcStride = static_cast<size_t>(srcWidth) * 4u;
    for (int dy = 0; dy < dstHeight; ++dy) {
        int const      sy     = static_cast<int>((static_cast<int64_t>(dy) * srcHeight) / dstHeight);
        uint8_t const* srcRow = src.data() + static_cast<size_t>(sy) * srcStride;
        uint8_t*       dstRow = dst.data() + static_cast<size_t>(dy) * static_cast<size_t>(dstWidth) * 4u;
        for (int dx = 0; dx < dstWidth; ++dx) {
            int const sx         = static_cast<int>((static_cast<int64_t>(dx) * srcWidth) / dstWidth);
            uint8_t const* sPix  = srcRow + static_cast<size_t>(sx) * 4u;
            uint8_t*       dPix  = dstRow + static_cast<size_t>(dx) * 4u;
            dPix[0]              = sPix[0];
            dPix[1]              = sPix[1];
            dPix[2]              = sPix[2];
            dPix[3]              = sPix[3];
        }
    }
}

bool encodePngRgba(
    uint8_t const*        rgba,
    int                   width,
    int                   height,
    std::vector<uint8_t>& outPng,
    std::string*          errorOut
) {
    if (rgba == nullptr || width <= 0 || height <= 0) {
        if (errorOut) *errorOut = "invalid RGBA image parameters";
        return false;
    }

    size_t const rowBytes  = static_cast<size_t>(width) * 3u;
    size_t const rawStride = 1u + rowBytes;
    size_t const rawTotal  = rawStride * static_cast<size_t>(height);

    // Build Sub-filtered 24-bit RGB scanlines (filter byte 0x01 + Sub-filtered RGB row).
    std::vector<uint8_t> raw(rawTotal);
    size_t const         srcRowBytes = static_cast<size_t>(width) * 4u;
    for (int y = 0; y < height; ++y) {
        uint8_t const* srcRow = rgba + static_cast<size_t>(y) * srcRowBytes;
        uint8_t*       dstRow = raw.data() + static_cast<size_t>(y) * rawStride;
        dstRow[0]             = 0x01u; // Filter type 1 (Sub)
        uint8_t* dstRgb       = dstRow + 1;
        dstRgb[0]             = srcRow[0];
        dstRgb[1]             = srcRow[1];
        dstRgb[2]             = srcRow[2];
        for (int x = 1; x < width; ++x) {
            uint8_t const* cur   = srcRow + static_cast<size_t>(x) * 4u;
            uint8_t const* prev  = cur - 4;
            uint8_t*       outPx = dstRgb + static_cast<size_t>(x) * 3u;
            outPx[0]             = static_cast<uint8_t>(cur[0] - prev[0]);
            outPx[1]             = static_cast<uint8_t>(cur[1] - prev[1]);
            outPx[2]             = static_cast<uint8_t>(cur[2] - prev[2]);
        }
    }

    std::vector<uint8_t> zlib;
    bool                 compressedOk = false;
    if (raw.size() <= static_cast<size_t>(std::numeric_limits<uLong>::max())) {
        uLong const srcLen  = static_cast<uLong>(raw.size());
        uLongf      compLen = compressBound(srcLen);
        zlib.resize(static_cast<size_t>(compLen));
        if (compress2(zlib.data(), &compLen, raw.data(), srcLen, Z_BEST_SPEED) == Z_OK) {
            zlib.resize(static_cast<size_t>(compLen));
            compressedOk = true;
        }
    }
    if (!compressedOk) {
        zlib = buildStoredZlibStream(raw);
    }

    outPng.clear();
    outPng.reserve(8u + 25u + zlib.size() + 12u + 12u);

    // PNG signature
    static constexpr uint8_t kSig[8] = {0x89u, 0x50u, 0x4Eu, 0x47u, 0x0Du, 0x0Au, 0x1Au, 0x0Au};
    outPng.insert(outPng.end(), kSig, kSig + sizeof(kSig));

    // IHDR chunk
    std::vector<uint8_t> ihdr;
    ihdr.reserve(13);
    appendBe32(ihdr, static_cast<uint32_t>(width));
    appendBe32(ihdr, static_cast<uint32_t>(height));
    ihdr.push_back(8u); // bit depth = 8
    ihdr.push_back(2u); // color type = 2 (RGB)
    ihdr.push_back(0u); // compression = deflate
    ihdr.push_back(0u); // filter = adaptive
    ihdr.push_back(0u); // interlace = none
    appendChunk(outPng, "IHDR", ihdr.data(), ihdr.size());

    // IDAT chunk
    appendChunk(outPng, "IDAT", zlib.data(), zlib.size());

    // IEND chunk
    appendChunk(outPng, "IEND", nullptr, 0);
    return true;
}

std::string encodeBase64(uint8_t const* data, size_t size) {
    static constexpr char kTable[] =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    std::string out;
    out.reserve(((size + 2u) / 3u) * 4u);

    size_t i = 0;
    while (i + 3u <= size) {
        uint32_t const v = (static_cast<uint32_t>(data[i]) << 16)
                         | (static_cast<uint32_t>(data[i + 1]) << 8)
                         | static_cast<uint32_t>(data[i + 2]);
        out.push_back(kTable[(v >> 18) & 0x3Fu]);
        out.push_back(kTable[(v >> 12) & 0x3Fu]);
        out.push_back(kTable[(v >> 6) & 0x3Fu]);
        out.push_back(kTable[v & 0x3Fu]);
        i += 3u;
    }

    size_t const rem = size - i;
    if (rem == 1u) {
        uint32_t const v = static_cast<uint32_t>(data[i]) << 16;
        out.push_back(kTable[(v >> 18) & 0x3Fu]);
        out.push_back(kTable[(v >> 12) & 0x3Fu]);
        out.push_back('=');
        out.push_back('=');
    } else if (rem == 2u) {
        uint32_t const v = (static_cast<uint32_t>(data[i]) << 16)
                         | (static_cast<uint32_t>(data[i + 1]) << 8);
        out.push_back(kTable[(v >> 18) & 0x3Fu]);
        out.push_back(kTable[(v >> 12) & 0x3Fu]);
        out.push_back(kTable[(v >> 6) & 0x3Fu]);
        out.push_back('=');
    }

    return out;
}

} // namespace bedd::android
