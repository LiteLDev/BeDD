#pragma once

#include <cstdint>
#include <vector>

namespace bedd {

/// Appends a baseline DCT YCbCr 4:2:0 JPEG encoded from an RGBA8 pixel buffer onto `out`.
/// When flipVertical is true, reads rows bottom-to-top (for OpenGL glReadPixels buffers)
/// without needing an extra flip copy. Returns false on invalid inputs without modifying `out`.
[[nodiscard]] bool encodeJpegRgbaInto(
    uint8_t const*        rgba,
    int                   width,
    int                   height,
    int                   quality,
    bool                  flipVertical,
    std::vector<uint8_t>& out
);

/// Encodes an RGBA8 pixel buffer into a baseline DCT YCbCr 4:2:0 JPEG.
/// When flipVertical is true, reads rows bottom-to-top (for OpenGL glReadPixels buffers)
/// without needing an extra flip copy.
[[nodiscard]] std::vector<uint8_t> encodeJpegRgba(
    uint8_t const* rgba,
    int            width,
    int            height,
    int            quality      = 75,
    bool           flipVertical = true
);

} // namespace bedd
