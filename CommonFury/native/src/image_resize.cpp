#include "boundary.h"
#include "stb_memory.h"
#include "stb_image_resize2.h"
#include <climits>

using namespace commonfury::texture;

int CFTEX_CALL cftex_image_resize(const uint8_t* pixels, size_t length, int width,
    int height, int new_width, int new_height, int filter, int srgb,
    int float_channels, cftex_buffer* output) noexcept {
    return write_output(output, [&] {
        const surface_extent source(width, height);
        const surface_extent destination(new_width, new_height);
        if (filter < 0 || filter > 5) throw std::invalid_argument("Unsupported image resize filter.");
        if (float_channels < 0 || float_channels > 4 || (srgb && (srgb != 1 || float_channels)))
            throw std::invalid_argument("Invalid channel count or color space for resize.");
        const int units = float_channels ? float_channels : 1;
        const auto input_bytes = checked_product(source.rgba_bytes, units);
        const auto output_bytes = checked_product(destination.rgba_bytes, units);
        if (input_bytes > INT_MAX || output_bytes > INT_MAX)
            throw std::invalid_argument("Resize exceeds the native 2 GiB byte limit.");
        require_input(pixels, length, input_bytes);
        if (width == new_width && height == new_height) return copy_buffer(pixels, length);
        owned_buffer result(output_bytes);
        stb_memory::scope allocations;
        STBIR_RESIZE resize;
        constexpr stbir_pixel_layout layouts[] = {STBIR_RGBA, STBIR_1CHANNEL, STBIR_2CHANNEL, STBIR_RGB, STBIR_RGBA};
        const auto type = float_channels ? STBIR_TYPE_FLOAT : (srgb ? STBIR_TYPE_UINT8_SRGB : STBIR_TYPE_UINT8);
        stbir_resize_init(&resize, pixels, width, height, 0, result.data(), new_width, new_height, 0,
            layouts[float_channels], type);
        const auto selected_filter = static_cast<stbir_filter>(filter + 1);
        // Non-interpolating kernels would blend adjacent samples even at unit scale.
        stbir_set_filters(&resize, width == new_width ? STBIR_FILTER_POINT_SAMPLE : selected_filter,
            height == new_height ? STBIR_FILTER_POINT_SAMPLE : selected_filter);
        if (!stbir_resize_extended(&resize)) throw std::runtime_error("Image resize failed.");
        return result;
    });
}
