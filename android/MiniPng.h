#pragma once

#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace bedd::android {

struct ImageRegion {
    int x      = 0;
    int y      = 0;
    int width  = 0;
    int height = 0;
};

[[nodiscard]] bool cropRgba(
    std::vector<uint8_t> const& src,
    int                         srcWidth,
    int                         srcHeight,
    ImageRegion const&          region,
    std::vector<uint8_t>&       dst,
    int&                        dstWidth,
    int&                        dstHeight,
    std::string*                errorOut = nullptr
);

void downscaleNearestRgba(
    std::vector<uint8_t> const& src,
    int                         srcWidth,
    int                         srcHeight,
    int                         maxWidth,
    std::vector<uint8_t>&       dst,
    int&                        dstWidth,
    int&                        dstHeight
);

/// Encodes top-down RGBA8 pixel buffer into a valid 24-bit RGB PNG.
[[nodiscard]] bool encodePngRgba(
    uint8_t const*        rgba,
    int                   width,
    int                   height,
    std::vector<uint8_t>& outPng,
    std::string*          errorOut = nullptr
);

/// Standard RFC 4648 base64 encoder.
[[nodiscard]] std::string encodeBase64(uint8_t const* data, size_t size);

} // namespace bedd::android
