#pragma once

#include <cstdint>
#include <vector>

namespace bedd {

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
