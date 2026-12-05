#include "MiniJpeg.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace bedd {

namespace {

// Zigzag index mapping: zigzag position k -> natural 8x8 row-major index (r * 8 + c)
constexpr std::array<uint8_t, 64> kZigZag = {
     0,  1,  8, 16,  9,  2,  3, 10,
    17, 24, 32, 25, 18, 11,  4,  5,
    12, 19, 26, 33, 40, 48, 41, 34,
    27, 20, 13,  6,  7, 14, 21, 28,
    35, 42, 49, 56, 57, 50, 43, 36,
    29, 22, 15, 23, 30, 37, 44, 51,
    58, 59, 52, 45, 38, 31, 39, 46,
    53, 60, 61, 54, 47, 55, 62, 63,
};

// ITU-T T.81 Annex K Table K.1 (Luminance quantization table, natural row-major order)
constexpr std::array<uint8_t, 64> kStdLumaQuant = {
    16, 11, 10, 16,  24,  40,  51,  61,
    12, 12, 14, 19,  26,  58,  60,  55,
    14, 13, 16, 24,  40,  57,  69,  56,
    14, 17, 22, 29,  51,  87,  80,  62,
    18, 22, 37, 56,  68, 109, 103,  77,
    24, 35, 55, 64,  81, 104, 113,  92,
    49, 64, 78, 87, 103, 121, 120, 101,
    72, 92, 95, 98, 112, 100, 103,  99,
};

// ITU-T T.81 Annex K Table K.2 (Chrominance quantization table, natural row-major order)
constexpr std::array<uint8_t, 64> kStdChromaQuant = {
    17, 18, 24, 47, 99, 99, 99, 99,
    18, 21, 26, 66, 99, 99, 99, 99,
    24, 26, 56, 99, 99, 99, 99, 99,
    47, 66, 99, 99, 99, 99, 99, 99,
    99, 99, 99, 99, 99, 99, 99, 99,
    99, 99, 99, 99, 99, 99, 99, 99,
    99, 99, 99, 99, 99, 99, 99, 99,
    99, 99, 99, 99, 99, 99, 99, 99,
};

// AAN DCT scaling factors: aasf[0] = 1, aasf[k] = sqrt(2) * cos(k * pi / 16)
constexpr std::array<float, 8> kAanScale = {
    1.000000000f,
    1.387039845f,
    1.306562965f,
    1.175875602f,
    1.000000000f,
    0.785694958f,
    0.541196100f,
    0.275899379f,
};

// ITU-T T.81 Annex K Table K.3 (Luminance DC Huffman specification)
constexpr std::array<uint8_t, 16> kDcLumaBits = {
    0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0,
};
constexpr std::array<uint8_t, 12> kDcLumaVals = {
    0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11,
};

// ITU-T T.81 Annex K Table K.4 (Chrominance DC Huffman specification)
constexpr std::array<uint8_t, 16> kDcChromaBits = {
    0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0,
};
constexpr std::array<uint8_t, 12> kDcChromaVals = {
    0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11,
};

// ITU-T T.81 Annex K Table K.5 (Luminance AC Huffman specification)
constexpr std::array<uint8_t, 16> kAcLumaBits = {
    0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d,
};
constexpr std::array<uint8_t, 162> kAcLumaVals = {
    0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12,
    0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
    0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
    0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0,
    0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16,
    0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
    0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39,
    0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
    0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
    0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
    0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79,
    0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
    0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98,
    0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7,
    0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
    0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5,
    0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4,
    0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
    0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea,
    0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
    0xf9, 0xfa,
};

// ITU-T T.81 Annex K Table K.6 (Chrominance AC Huffman specification)
constexpr std::array<uint8_t, 16> kAcChromaBits = {
    0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77,
};
constexpr std::array<uint8_t, 162> kAcChromaVals = {
    0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21,
    0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
    0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
    0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0,
    0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34,
    0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
    0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38,
    0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
    0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
    0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
    0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78,
    0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
    0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96,
    0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5,
    0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
    0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3,
    0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2,
    0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
    0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9,
    0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
    0xf9, 0xfa,
};

struct HuffCode {
    uint16_t code = 0;
    uint8_t  len  = 0;
};

template <size_t N>
constexpr std::array<HuffCode, 256> buildHuffTable(
    std::array<uint8_t, 16> const& bits,
    std::array<uint8_t, N> const&  vals
) {
    std::array<HuffCode, 256> table{};
    uint16_t                  code = 0;
    size_t                    idx  = 0;
    for (int len = 1; len <= 16; ++len) {
        for (int i = 0; i < bits[static_cast<size_t>(len - 1)]; ++i) {
            if (idx < N) {
                uint8_t const sym = vals[idx++];
                table[sym]        = HuffCode{code, static_cast<uint8_t>(len)};
            }
            ++code;
        }
        code = static_cast<uint16_t>(code << 1);
    }
    return table;
}

constexpr std::array<HuffCode, 256> kDcLumaHuff   = buildHuffTable(kDcLumaBits, kDcLumaVals);
constexpr std::array<HuffCode, 256> kDcChromaHuff = buildHuffTable(kDcChromaBits, kDcChromaVals);
constexpr std::array<HuffCode, 256> kAcLumaHuff   = buildHuffTable(kAcLumaBits, kAcLumaVals);
constexpr std::array<HuffCode, 256> kAcChromaHuff = buildHuffTable(kAcChromaBits, kAcChromaVals);

class BitWriter {
public:
    explicit BitWriter(std::vector<uint8_t>& out) : mOut(out) {}

    void writeBits(uint32_t value, int nbits) {
        if (nbits <= 0) return;
        uint32_t const mask = (1u << nbits) - 1u;
        mBitBuf             = (mBitBuf << nbits) | static_cast<uint64_t>(value & mask);
        mBitCount += nbits;
        if (mBitCount >= 8) {
            if (mBufPos > sizeof(mBuf) - 16u) {
                flushBuf();
            }
            do {
                mBitCount -= 8;
                uint8_t const byte = static_cast<uint8_t>((mBitBuf >> mBitCount) & 0xFFu);
                mBuf[mBufPos++]    = byte;
                if (byte == 0xFFu) {
                    mBuf[mBufPos++] = 0x00u;
                }
            } while (mBitCount >= 8);
        }
    }

    void writeHuff(HuffCode const& hc) { writeBits(hc.code, hc.len); }

    void flush() {
        if (mBitCount > 0) {
            int const padBits = 8 - mBitCount;
            writeBits((1u << padBits) - 1u, padBits);
        }
        flushBuf();
    }

private:
    void flushBuf() {
        if (mBufPos > 0u) {
            mOut.insert(mOut.end(), mBuf, mBuf + mBufPos);
            mBufPos = 0u;
        }
    }

    std::vector<uint8_t>& mOut;
    uint64_t              mBitBuf   = 0;
    int                   mBitCount = 0;
    uint8_t               mBuf[512]{};
    size_t                mBufPos = 0u;
};

inline int bitCategory(int absVal) {
#if defined(__GNUC__) || defined(__clang__)
    return absVal > 0 ? (32 - __builtin_clz(static_cast<unsigned int>(absVal))) : 0;
#else
    int bits = 0;
    while (absVal > 0) {
        ++bits;
        absVal >>= 1;
    }
    return bits;
#endif
}

struct QuantTables {
    int                     quality = -1;
    std::array<uint8_t, 64> lumaQuant{};
    std::array<uint8_t, 64> chromaQuant{};
    std::array<float, 64>   lumaFdctQuant{};
    std::array<float, 64>   chromaFdctQuant{};
};

QuantTables const& getQuantTables(int q) {
    thread_local QuantTables cache;
    if (cache.quality == q) {
        return cache;
    }

    int const scale = (q < 50) ? (5000 / q) : (200 - q * 2);
    for (int r = 0; r < 8; ++r) {
        for (int c = 0; c < 8; ++c) {
            size_t const idx = static_cast<size_t>(r * 8 + c);
            int const    ql  = std::clamp((static_cast<int>(kStdLumaQuant[idx]) * scale + 50) / 100, 1, 255);
            int const    qc  = std::clamp((static_cast<int>(kStdChromaQuant[idx]) * scale + 50) / 100, 1, 255);
            cache.lumaQuant[idx]   = static_cast<uint8_t>(ql);
            cache.chromaQuant[idx] = static_cast<uint8_t>(qc);

            float const aanFactor      = 8.0f * kAanScale[static_cast<size_t>(r)] * kAanScale[static_cast<size_t>(c)];
            cache.lumaFdctQuant[idx]   = 1.0f / (aanFactor * static_cast<float>(ql));
            cache.chromaFdctQuant[idx] = 1.0f / (aanFactor * static_cast<float>(qc));
        }
    }
    cache.quality = q;
    return cache;
}

inline void convertQuad(
    uint8_t const* p00,
    uint8_t const* p01,
    uint8_t const* p10,
    uint8_t const* p11,
    float&         y00,
    float&         y01,
    float&         y10,
    float&         y11,
    float&         cb,
    float&         cr
) {
    int const r00 = p00[0], g00 = p00[1], b00 = p00[2];
    int const r01 = p01[0], g01 = p01[1], b01 = p01[2];
    int const r10 = p10[0], g10 = p10[1], b10 = p10[2];
    int const r11 = p11[0], g11 = p11[1], b11 = p11[2];

    // Full-range BT.601 centered in [-128, 127] with exact fixed-point bounds (no clamp needed)
    y00 = static_cast<float>(((19595 * r00 + 38470 * g00 + 7471 * b00 + 32768) >> 16) - 128);
    y01 = static_cast<float>(((19595 * r01 + 38470 * g01 + 7471 * b01 + 32768) >> 16) - 128);
    y10 = static_cast<float>(((19595 * r10 + 38470 * g10 + 7471 * b10 + 32768) >> 16) - 128);
    y11 = static_cast<float>(((19595 * r11 + 38470 * g11 + 7471 * b11 + 32768) >> 16) - 128);

    int const rSum = r00 + r01 + r10 + r11;
    int const gSum = g00 + g01 + g10 + g11;
    int const bSum = b00 + b01 + b10 + b11;

    cb = static_cast<float>((-11058 * rSum - 21710 * gSum + 32768 * bSum + 131071) >> 18);
    cr = static_cast<float>((32768 * rSum - 27439 * gSum - 5329 * bSum + 131071) >> 18);
}

inline uint32_t amplitudeBits(int val, int nbits) {
    if (val >= 0) {
        return static_cast<uint32_t>(val);
    }
    return static_cast<uint32_t>(val + (1 << nbits) - 1);
}

inline int fastRound(float v) {
    return (v >= 0.0f) ? static_cast<int>(v + 0.5f) : static_cast<int>(v - 0.5f);
}

void fdct8x8Aan(float block[64]) {
    // Pass 1: process rows
    for (int r = 0; r < 8; ++r) {
        float* row = block + r * 8;
        float const tmp0 = row[0] + row[7];
        float const tmp7 = row[0] - row[7];
        float const tmp1 = row[1] + row[6];
        float const tmp6 = row[1] - row[6];
        float const tmp2 = row[2] + row[5];
        float const tmp5 = row[2] - row[5];
        float const tmp3 = row[3] + row[4];
        float const tmp4 = row[3] - row[4];

        float const tmp10 = tmp0 + tmp3;
        float const tmp13 = tmp0 - tmp3;
        float const tmp11 = tmp1 + tmp2;
        float const tmp12 = tmp1 - tmp2;

        row[0] = tmp10 + tmp11;
        row[4] = tmp10 - tmp11;

        float const z1 = (tmp12 + tmp13) * 0.707106781f;
        row[2]         = tmp13 + z1;
        row[6]         = tmp13 - z1;

        float const o10 = tmp4 + tmp5;
        float const o11 = tmp5 + tmp6;
        float const o12 = tmp6 + tmp7;

        float const z5  = (o10 - o12) * 0.382683433f;
        float const z2  = 0.541196100f * o10 + z5;
        float const z4  = 1.306562965f * o12 + z5;
        float const z3  = o11 * 0.707106781f;

        float const z11 = tmp7 + z3;
        float const z13 = tmp7 - z3;

        row[5] = z13 + z2;
        row[3] = z13 - z2;
        row[1] = z11 + z4;
        row[7] = z11 - z4;
    }

    // Pass 2: process columns
    for (int c = 0; c < 8; ++c) {
        float const tmp0 = block[0 * 8 + c] + block[7 * 8 + c];
        float const tmp7 = block[0 * 8 + c] - block[7 * 8 + c];
        float const tmp1 = block[1 * 8 + c] + block[6 * 8 + c];
        float const tmp6 = block[1 * 8 + c] - block[6 * 8 + c];
        float const tmp2 = block[2 * 8 + c] + block[5 * 8 + c];
        float const tmp5 = block[2 * 8 + c] - block[5 * 8 + c];
        float const tmp3 = block[3 * 8 + c] + block[4 * 8 + c];
        float const tmp4 = block[3 * 8 + c] - block[4 * 8 + c];

        float const tmp10 = tmp0 + tmp3;
        float const tmp13 = tmp0 - tmp3;
        float const tmp11 = tmp1 + tmp2;
        float const tmp12 = tmp1 - tmp2;

        block[0 * 8 + c] = tmp10 + tmp11;
        block[4 * 8 + c] = tmp10 - tmp11;

        float const z1   = (tmp12 + tmp13) * 0.707106781f;
        block[2 * 8 + c] = tmp13 + z1;
        block[6 * 8 + c] = tmp13 - z1;

        float const o10 = tmp4 + tmp5;
        float const o11 = tmp5 + tmp6;
        float const o12 = tmp6 + tmp7;

        float const z5  = (o10 - o12) * 0.382683433f;
        float const z2  = 0.541196100f * o10 + z5;
        float const z4  = 1.306562965f * o12 + z5;
        float const z3  = o11 * 0.707106781f;

        float const z11 = tmp7 + z3;
        float const z13 = tmp7 - z3;

        block[5 * 8 + c] = z13 + z2;
        block[3 * 8 + c] = z13 - z2;
        block[1 * 8 + c] = z11 + z4;
        block[7 * 8 + c] = z11 - z4;
    }
}

void encodeBlock(
    float                             block[64],
    std::array<float, 64> const&      fdctQuant,
    std::array<HuffCode, 256> const&  dcHuff,
    std::array<HuffCode, 256> const&  acHuff,
    int&                              prevDc,
    BitWriter&                        bw
) {
    fdct8x8Aan(block);

    int zz[64];
    for (int k = 0; k < 64; ++k) {
        int const nat = kZigZag[static_cast<size_t>(k)];
        zz[k]         = fastRound(block[nat] * fdctQuant[static_cast<size_t>(nat)]);
    }

    // DC differential coding (clamped to baseline 11-bit category range [-2047, 2047])
    int const dc     = zz[0];
    int const dcDiff = std::clamp(dc - prevDc, -2047, 2047);
    prevDc           = prevDc + dcDiff;

    if (dcDiff == 0) {
        bw.writeHuff(dcHuff[0]);
    } else {
        int const absDiff = dcDiff < 0 ? -dcDiff : dcDiff;
        int const cat     = bitCategory(absDiff);
        bw.writeHuff(dcHuff[static_cast<size_t>(cat)]);
        bw.writeBits(amplitudeBits(dcDiff, cat), cat);
    }

    // Find last non-zero AC coefficient
    int lastNonZero = 63;
    while (lastNonZero > 0 && zz[lastNonZero] == 0) {
        --lastNonZero;
    }

    if (lastNonZero == 0) {
        bw.writeHuff(acHuff[0x00]); // EOB
        return;
    }

    // AC run-length coding
    int zeroRun = 0;
    for (int k = 1; k <= lastNonZero; ++k) {
        int const val = std::clamp(zz[k], -1023, 1023);
        if (val == 0) {
            ++zeroRun;
            if (zeroRun == 16) {
                bw.writeHuff(acHuff[0xF0]); // ZRL (16 zeros)
                zeroRun = 0;
            }
            continue;
        }
        int const absVal = val < 0 ? -val : val;
        int const cat    = bitCategory(absVal);
        uint8_t const sym = static_cast<uint8_t>((zeroRun << 4) | cat);
        bw.writeHuff(acHuff[sym]);
        bw.writeBits(amplitudeBits(val, cat), cat);
        zeroRun = 0;
    }

    if (lastNonZero < 63) {
        bw.writeHuff(acHuff[0x00]); // EOB
    }
}

void writeBe16(std::vector<uint8_t>& out, uint16_t v) {
    out.push_back(static_cast<uint8_t>((v >> 8) & 0xFFu));
    out.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void writeDqt(std::vector<uint8_t>& out, uint8_t tableId, std::array<uint8_t, 64> const& qNat) {
    out.push_back(0xFFu);
    out.push_back(0xDBu);
    writeBe16(out, 67u); // 2 + 1 + 64
    out.push_back(tableId); // Pq=0 (8-bit), Tq=tableId
    for (int k = 0; k < 64; ++k) {
        out.push_back(qNat[kZigZag[static_cast<size_t>(k)]]);
    }
}

template <size_t N>
void writeDht(
    std::vector<uint8_t>&          out,
    uint8_t                        tcTh,
    std::array<uint8_t, 16> const& bits,
    std::array<uint8_t, N> const&  vals
) {
    out.push_back(0xFFu);
    out.push_back(0xC4u);
    writeBe16(out, static_cast<uint16_t>(2u + 1u + 16u + N));
    out.push_back(tcTh);
    out.insert(out.end(), bits.begin(), bits.end());
    out.insert(out.end(), vals.begin(), vals.end());
}

} // namespace

bool encodeJpegRgbaInto(
    uint8_t const*        rgba,
    int                   width,
    int                   height,
    int                   quality,
    bool                  flipVertical,
    std::vector<uint8_t>& out
) {
    if (!rgba || width <= 0 || height <= 0 || width > 65535 || height > 65535) {
        return false;
    }

    int const          q  = std::clamp(quality, 1, 100);
    QuantTables const& qt = getQuantTables(q);

    out.reserve(out.size() + static_cast<size_t>(width) * static_cast<size_t>(height) / 3u + 1024u);

    // SOI
    out.push_back(0xFFu);
    out.push_back(0xD8u);

    // APP0 (JFIF 1.01)
    static constexpr uint8_t kApp0[18] = {
        0xFFu, 0xE0u, 0x00u, 0x10u,
        'J',   'F',   'I',   'F',   0x00u,
        0x01u, 0x01u, 0x00u,
        0x00u, 0x01u, 0x00u, 0x01u,
        0x00u, 0x00u,
    };
    out.insert(out.end(), kApp0, kApp0 + sizeof(kApp0));

    // DQT (0 = Luminance, 1 = Chrominance)
    writeDqt(out, 0x00u, qt.lumaQuant);
    writeDqt(out, 0x01u, qt.chromaQuant);

    // SOF0 (Baseline DCT, 8-bit, 3 components, 4:2:0)
    out.push_back(0xFFu);
    out.push_back(0xC0u);
    writeBe16(out, 17u);
    out.push_back(8u); // sample precision
    writeBe16(out, static_cast<uint16_t>(height));
    writeBe16(out, static_cast<uint16_t>(width));
    out.push_back(3u); // 3 components
    // Y: id=1, H=2 V=2, qtable=0
    out.push_back(1u);
    out.push_back(0x22u);
    out.push_back(0u);
    // Cb: id=2, H=1 V=1, qtable=1
    out.push_back(2u);
    out.push_back(0x11u);
    out.push_back(1u);
    // Cr: id=3, H=1 V=1, qtable=1
    out.push_back(3u);
    out.push_back(0x11u);
    out.push_back(1u);

    // DHT x4
    writeDht(out, 0x00u, kDcLumaBits, kDcLumaVals);
    writeDht(out, 0x10u, kAcLumaBits, kAcLumaVals);
    writeDht(out, 0x01u, kDcChromaBits, kDcChromaVals);
    writeDht(out, 0x11u, kAcChromaBits, kAcChromaVals);

    // SOS
    static constexpr uint8_t kSos[14] = {
        0xFFu, 0xDAu, 0x00u, 0x0Cu,
        0x03u,
        0x01u, 0x00u, // Y:  DC 0, AC 0
        0x02u, 0x11u, // Cb: DC 1, AC 1
        0x03u, 0x11u, // Cr: DC 1, AC 1
        0x00u, 0x3Fu, 0x00u,
    };
    out.insert(out.end(), kSos, kSos + sizeof(kSos));

    // Entropy-coded MCU loop (16x16 macroblocks, 4:2:0 subsampling)
    BitWriter bw(out);
    int       prevDcY  = 0;
    int       prevDcCb = 0;
    int       prevDcCr = 0;

    size_t const rowStride = static_cast<size_t>(width) * 4u;
    float        yBlocks[4][64];
    float        cbBlock[64];
    float        crBlock[64];

    for (int mcuY = 0; mcuY < height; mcuY += 16) {
        // Precompute source row pointers for this 16-row strip
        uint8_t const* rowPtrs[16];
        if (mcuY + 16 <= height) {
            for (int dy = 0; dy < 16; ++dy) {
                int const y    = mcuY + dy;
                int const srcY = flipVertical ? (height - 1 - y) : y;
                rowPtrs[dy]    = rgba + static_cast<size_t>(srcY) * rowStride;
            }
        } else {
            for (int dy = 0; dy < 16; ++dy) {
                int const y    = std::min(mcuY + dy, height - 1);
                int const srcY = flipVertical ? (height - 1 - y) : y;
                rowPtrs[dy]    = rgba + static_cast<size_t>(srcY) * rowStride;
            }
        }

        for (int mcuX = 0; mcuX < width; mcuX += 16) {
            if (mcuX + 16 <= width) {
                // Fast interior path: no horizontal bounds clamping or offset table lookup
                size_t const xBase = static_cast<size_t>(mcuX) * 4u;
                for (int by = 0; by < 8; ++by) {
                    uint8_t const* p0      = rowPtrs[by * 2] + xBase;
                    uint8_t const* p1      = rowPtrs[by * 2 + 1] + xBase;
                    int const      yBlkRow = (by >> 2) * 2;
                    int const      yLocal0 = (by & 3) * 2;
                    float*         yL0     = yBlocks[yBlkRow] + yLocal0 * 8;
                    float*         yL1     = yL0 + 8;
                    float*         yR0     = yBlocks[yBlkRow + 1] + yLocal0 * 8;
                    float*         yR1     = yR0 + 8;
                    float*         cbRow   = cbBlock + by * 8;
                    float*         crRow   = crBlock + by * 8;

                    for (int bx = 0; bx < 4; ++bx) {
                        convertQuad(
                            p0,
                            p0 + 4,
                            p1,
                            p1 + 4,
                            yL0[bx * 2],
                            yL0[bx * 2 + 1],
                            yL1[bx * 2],
                            yL1[bx * 2 + 1],
                            cbRow[bx],
                            crRow[bx]
                        );
                        p0 += 8;
                        p1 += 8;
                    }
                    for (int bx = 0; bx < 4; ++bx) {
                        convertQuad(
                            p0,
                            p0 + 4,
                            p1,
                            p1 + 4,
                            yR0[bx * 2],
                            yR0[bx * 2 + 1],
                            yR1[bx * 2],
                            yR1[bx * 2 + 1],
                            cbRow[bx + 4],
                            crRow[bx + 4]
                        );
                        p0 += 8;
                        p1 += 8;
                    }
                }
            } else {
                // Partial right-border MCU: clamp x offsets to width - 1
                size_t xOffs[16];
                for (int dx = 0; dx < 16; ++dx) {
                    int const x = std::min(mcuX + dx, width - 1);
                    xOffs[dx]   = static_cast<size_t>(x) * 4u;
                }

                for (int by = 0; by < 8; ++by) {
                    uint8_t const* row0    = rowPtrs[by * 2];
                    uint8_t const* row1    = rowPtrs[by * 2 + 1];
                    int const      yBlkRow = (by >> 2) * 2;
                    int const      yLocal0 = (by & 3) * 2;
                    float*         yL0     = yBlocks[yBlkRow] + yLocal0 * 8;
                    float*         yL1     = yL0 + 8;
                    float*         yR0     = yBlocks[yBlkRow + 1] + yLocal0 * 8;
                    float*         yR1     = yR0 + 8;
                    float*         cbRow   = cbBlock + by * 8;
                    float*         crRow   = crBlock + by * 8;

                    for (int bx = 0; bx < 4; ++bx) {
                        size_t const ox0 = xOffs[bx * 2];
                        size_t const ox1 = xOffs[bx * 2 + 1];
                        convertQuad(
                            row0 + ox0,
                            row0 + ox1,
                            row1 + ox0,
                            row1 + ox1,
                            yL0[bx * 2],
                            yL0[bx * 2 + 1],
                            yL1[bx * 2],
                            yL1[bx * 2 + 1],
                            cbRow[bx],
                            crRow[bx]
                        );
                    }
                    for (int bx = 0; bx < 4; ++bx) {
                        size_t const ox0 = xOffs[(bx + 4) * 2];
                        size_t const ox1 = xOffs[(bx + 4) * 2 + 1];
                        convertQuad(
                            row0 + ox0,
                            row0 + ox1,
                            row1 + ox0,
                            row1 + ox1,
                            yR0[bx * 2],
                            yR0[bx * 2 + 1],
                            yR1[bx * 2],
                            yR1[bx * 2 + 1],
                            cbRow[bx + 4],
                            crRow[bx + 4]
                        );
                    }
                }
            }

            encodeBlock(yBlocks[0], qt.lumaFdctQuant, kDcLumaHuff, kAcLumaHuff, prevDcY, bw);
            encodeBlock(yBlocks[1], qt.lumaFdctQuant, kDcLumaHuff, kAcLumaHuff, prevDcY, bw);
            encodeBlock(yBlocks[2], qt.lumaFdctQuant, kDcLumaHuff, kAcLumaHuff, prevDcY, bw);
            encodeBlock(yBlocks[3], qt.lumaFdctQuant, kDcLumaHuff, kAcLumaHuff, prevDcY, bw);
            encodeBlock(cbBlock, qt.chromaFdctQuant, kDcChromaHuff, kAcChromaHuff, prevDcCb, bw);
            encodeBlock(crBlock, qt.chromaFdctQuant, kDcChromaHuff, kAcChromaHuff, prevDcCr, bw);
        }
    }

    bw.flush();

    // EOI
    out.push_back(0xFFu);
    out.push_back(0xD9u);
    return true;
}

std::vector<uint8_t> encodeJpegRgba(
    uint8_t const* rgba,
    int            width,
    int            height,
    int            quality,
    bool           flipVertical
) {
    std::vector<uint8_t> out;
    if (!encodeJpegRgbaInto(rgba, width, height, quality, flipVertical, out)) {
        return {};
    }
    return out;
}

} // namespace bedd
