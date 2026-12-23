#pragma once
#include <stdint.h>

struct color_bgra
{
	uint8_t b;
	uint8_t g;
	uint8_t r;
	uint8_t a;
};

const color_bgra g_black_color{ 0, 0, 0, 255 };

static inline void t2d_build_bc3_alpha_lut(const uint8_t* data, uint8_t a[8]) noexcept
{
	const uint32_t a0 = data[0];
	const uint32_t a1 = data[1];
	a[0] = static_cast<uint8_t>(a0);
	a[1] = static_cast<uint8_t>(a1);
	if (a0 > a1)
	{
		a[2] = static_cast<uint8_t>(((a0 * 6 + a1) * 9363) >> 16);
		a[3] = static_cast<uint8_t>(((a0 * 5 + a1 * 2) * 9363) >> 16);
		a[4] = static_cast<uint8_t>(((a0 * 4 + a1 * 3) * 9363) >> 16);
		a[5] = static_cast<uint8_t>(((a0 * 3 + a1 * 4) * 9363) >> 16);
		a[6] = static_cast<uint8_t>(((a0 * 2 + a1 * 5) * 9363) >> 16);
		a[7] = static_cast<uint8_t>(((a0 + a1 * 6) * 9363) >> 16);
	}
	else
	{
		a[2] = static_cast<uint8_t>(((a0 * 4 + a1) * 13108) >> 16);
		a[3] = static_cast<uint8_t>(((a0 * 3 + a1 * 2) * 13108) >> 16);
		a[4] = static_cast<uint8_t>(((a0 * 2 + a1 * 3) * 13108) >> 16);
		a[5] = static_cast<uint8_t>(((a0 + a1 * 4) * 13108) >> 16);
		a[6] = 0;
		a[7] = 255;
	}
}

int decode_bc1(const uint8_t* data, const long w, const long h, uint32_t* image);
int decode_bc2(const uint8_t* data, const long w, const long h, uint32_t* image);
void decode_bc3_alpha(const uint8_t* data, uint32_t* outbuf, int channel);
int decode_bc3(const uint8_t* data, const long w, const long h, uint32_t* image);
int decode_bc4(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image);
int decode_bc5(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image);
int decode_bc6(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image);
int decode_bc6_float(const uint8_t* data, long w, long h, float* rgba_out, bool is_signed);
int decode_bc7(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image);
