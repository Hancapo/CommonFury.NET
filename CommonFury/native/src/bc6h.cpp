#include "block_surface.h"
#include <algorithm>
#include <cassert>
#include <cmath>
#include <BC.h>

namespace commonfury::texture {

void encode_bc6h(const uint8_t* rgb, const surface_extent& extent, bool is_signed, uint8_t* output) {
    const auto encode = is_signed ? DirectX::D3DXEncodeBC6HS : DirectX::D3DXEncodeBC6HU;
    const float minimum = is_signed ? -65504.f : 0.f;
    float samples[16][3];
    DirectX::XMVECTOR pixels[16];
    for (size_t index = 0; index < extent.blocks_x * extent.blocks_y; ++index) {
        read_pixel_block(rgb, extent, index, reinterpret_cast<uint8_t*>(samples), sizeof(samples[0]));
        for (size_t i = 0; i < 16; ++i) {
            for (auto& value : samples[i])
                value = std::isnan(value) ? 0.f : std::clamp(value, minimum, 65504.f);
            pixels[i] = DirectX::XMVectorSet(samples[i][0], samples[i][1], samples[i][2], 1.f);
        }
        encode(output + index * 16, pixels, DirectX::BC_FLAGS_NONE);
    }
}

}
