#include "bcn.h"
#include <stdint.h>
#include <assert.h>
#include <math.h>
#include <string.h>
#include <algorithm>
#include <utility>
#include "color.h"
#include "fp16.h"
#include "simd_dispatch.h"

static inline void decode_bc1_colors(const uint8_t* data, uint32_t c[4], uint8_t alpha) noexcept {
	uint8_t r0, g0, b0, r1, g1, b1;
	const uint16_t q0 = t2d_load_u16_le(data);
	const uint16_t q1 = t2d_load_u16_le(data + 2);
	rgb565_le(q0, &r0, &g0, &b0);
	rgb565_le(q1, &r1, &g1, &b1);
	c[0] = static_cast<uint32_t>(color(r0, g0, b0, alpha));
	c[1] = static_cast<uint32_t>(color(r1, g1, b1, alpha));
	if (q0 > q1) {
		c[2] = static_cast<uint32_t>(color(((r0 * 2 + r1) * 21846) >> 16, ((g0 * 2 + g1) * 21846) >> 16, ((b0 * 2 + b1) * 21846) >> 16, alpha));
		c[3] = static_cast<uint32_t>(color(((r0 + r1 * 2) * 21846) >> 16, ((g0 + g1 * 2) * 21846) >> 16, ((b0 + b1 * 2) * 21846) >> 16, alpha));
	} else {
		c[2] = static_cast<uint32_t>(color((r0 + r1) >> 1, (g0 + g1) >> 1, (b0 + b1) >> 1, alpha));
		c[3] = static_cast<uint32_t>(color(0, 0, 0, alpha));
	}
}

static inline void decode_bc2_colors(const uint8_t* data, uint32_t c[4]) noexcept {
	uint8_t r0, g0, b0, r1, g1, b1;
	const uint16_t q0 = t2d_load_u16_le(data);
	const uint16_t q1 = t2d_load_u16_le(data + 2);
	rgb565_le(q0, &r0, &g0, &b0);
	rgb565_le(q1, &r1, &g1, &b1);
	c[0] = static_cast<uint32_t>(color(r0, g0, b0, 0));
	c[1] = static_cast<uint32_t>(color(r1, g1, b1, 0));
	c[2] = static_cast<uint32_t>(color(((r0 * 2 + r1) * 21846) >> 16, ((g0 * 2 + g1) * 21846) >> 16, ((b0 * 2 + b1) * 21846) >> 16, 0));
	c[3] = static_cast<uint32_t>(color(((r0 + r1 * 2) * 21846) >> 16, ((g0 + g1 * 2) * 21846) >> 16, ((b0 + b1 * 2) * 21846) >> 16, 0));
}

static inline void decode_bc1_block_strided(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
	uint32_t c[4];
	decode_bc1_colors(data, c, 255);
	uint32_t d = t2d_load_u32_le(data + 4);
	for (long r = 0; r < 4; r++) {
		uint32_t* row = outbuf + r * stride;
		row[0] = c[d & 3u]; d >>= 2;
		row[1] = c[d & 3u]; d >>= 2;
		row[2] = c[d & 3u]; d >>= 2;
		row[3] = c[d & 3u]; d >>= 2;
	}
}

static inline void decode_bc2_block_strided(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
	uint32_t c[4];
	decode_bc2_colors(data + 8, c);
	uint64_t alpha_data = t2d_load_u64_le(data);
	uint32_t d = t2d_load_u32_le(data + 12);
	for (long r = 0; r < 4; r++) {
		uint32_t* row = outbuf + r * stride;
		for (long x = 0; x < 4; x++, d >>= 2, alpha_data >>= 4) {
			const uint32_t a4 = static_cast<uint32_t>(alpha_data & 0x0Fu);
			const uint32_t a8 = (a4 << 4) | a4;
#ifdef __LITTLE_ENDIAN__
			row[x] = c[d & 3u] | (a8 << 24);
#else
			row[x] = c[d & 3u] | a8;
#endif
		}
	}
}

void decode_bc3_alpha(const uint8_t* data, uint32_t* outbuf, int channel) {
	uint8_t a[8];
	t2d_build_bc3_alpha_lut(data, a);
	uint8_t* dst = reinterpret_cast<uint8_t*>(outbuf);
	uint64_t d = t2d_load_u64_le(data) >> 16;
	for (int i = 0; i < 16; i++, d >>= 3) {
		dst[i * 4 + channel] = a[d & 7u];
	}
}

static inline void decode_bc3_block_strided(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
	uint32_t c[4];
	uint8_t a[8];
	decode_bc1_colors(data + 8, c, 0);
	t2d_build_bc3_alpha_lut(data, a);
	uint32_t d = t2d_load_u32_le(data + 12);
	uint64_t ad = t2d_load_u64_le(data) >> 16;
	for (long r = 0; r < 4; r++) {
		uint32_t* row = outbuf + r * stride;
		for (long x = 0; x < 4; x++, d >>= 2, ad >>= 3) {
			const uint32_t a8 = a[ad & 7u];
#ifdef __LITTLE_ENDIAN__
			row[x] = c[d & 3u] | (a8 << 24);
#else
			row[x] = c[d & 3u] | a8;
#endif
		}
	}
}

static inline void decode_bc4_block_strided(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
	uint8_t a[8];
	t2d_build_bc3_alpha_lut(data, a);
	uint64_t ad = t2d_load_u64_le(data) >> 16;
	for (long r = 0; r < 4; r++) {
		uint32_t* row = outbuf + r * stride;
		for (long x = 0; x < 4; x++, ad >>= 3) {
			row[x] = static_cast<uint32_t>(color(a[ad & 7u], 0, 0, 255));
		}
	}
}

static inline void decode_bc5_block_strided(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
	uint8_t ar[8];
	uint8_t ag[8];
	t2d_build_bc3_alpha_lut(data, ar);
	t2d_build_bc3_alpha_lut(data + 8, ag);
	uint64_t adr = t2d_load_u64_le(data) >> 16;
	uint64_t adg = t2d_load_u64_le(data + 8) >> 16;
	for (long r = 0; r < 4; r++) {
		uint32_t* row = outbuf + r * stride;
		for (long x = 0; x < 4; x++, adr >>= 3, adg >>= 3) {
			row[x] = static_cast<uint32_t>(color(ar[adr & 7u], ag[adg & 7u], 0, 255));
		}
	}
}

#if T2D_SIMD_X86

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_bc1_sse2(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m128i k1 = _mm_set1_epi32(1);
	const __m128i k2 = _mm_set1_epi32(2);
	alignas(16) uint32_t buffer[16];
	uint32_t c[4];
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 8) {
			decode_bc1_colors(data, c, 255);
			const __m128i p0 = _mm_set1_epi32(static_cast<int>(c[0]));
			const __m128i p1 = _mm_set1_epi32(static_cast<int>(c[1]));
			const __m128i p2 = _mm_set1_epi32(static_cast<int>(c[2]));
			const __m128i p3 = _mm_set1_epi32(static_cast<int>(c[3]));
			uint32_t sel = t2d_load_u32_le(data + 4);
			const bool interior = full_row && bx < full_x;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, sel >>= 8) {
				const __m128i idx = _mm_setr_epi32(
					static_cast<int>(sel & 3u), static_cast<int>((sel >> 2) & 3u),
					static_cast<int>((sel >> 4) & 3u), static_cast<int>((sel >> 6) & 3u));
				const __m128i m0 = _mm_cmpeq_epi32(_mm_and_si128(idx, k1), k1);
				const __m128i m1 = _mm_cmpeq_epi32(_mm_and_si128(idx, k2), k2);
				const __m128i lo = _mm_or_si128(_mm_and_si128(m0, p1), _mm_andnot_si128(m0, p0));
				const __m128i hi = _mm_or_si128(_mm_and_si128(m0, p3), _mm_andnot_si128(m0, p2));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(_mm_and_si128(m1, hi), _mm_andnot_si128(m1, lo)));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_bc1_sse41(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	const __m128i mult = _mm_setr_epi32(1 << 6, 1 << 4, 1 << 2, 1);
	const __m128i mask_c = _mm_set1_epi32(0x0C);
	const __m128i rep_byte = _mm_set1_epi32(0x01010101);
	const __m128i byte_offs = _mm_set1_epi32(0x03020100);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 8) {
			decode_bc1_colors(data, c, 255);
			const __m128i pal = _mm_load_si128(reinterpret_cast<const __m128i*>(c));
			const bool interior = full_row && bx < full_x;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++) {
				const __m128i vb = _mm_set1_epi32(data[4 + r]);
				const __m128i idx4 = _mm_and_si128(_mm_srli_epi32(_mm_mullo_epi32(vb, mult), 4), mask_c);
				const __m128i shuf = _mm_add_epi8(_mm_mullo_epi32(idx4, rep_byte), byte_offs);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_shuffle_epi8(pal, shuf));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_bc1_avx2(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(32) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	const __m256i shifts01 = _mm256_setr_epi32(0, 2, 4, 6, 8, 10, 12, 14);
	const __m256i shifts23 = _mm256_setr_epi32(16, 18, 20, 22, 24, 26, 28, 30);
	const __m256i mask3 = _mm256_set1_epi32(3);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 8) {
			decode_bc1_colors(data, c, 255);
			const __m256i pal256 = _mm256_broadcastsi128_si256(_mm_load_si128(reinterpret_cast<const __m128i*>(c)));
			const __m256i vd = _mm256_set1_epi32(static_cast<int>(t2d_load_u32_le(data + 4)));
			const __m256i out01 = _mm256_permutevar8x32_epi32(pal256, _mm256_and_si256(_mm256_srlv_epi32(vd, shifts01), mask3));
			const __m256i out23 = _mm256_permutevar8x32_epi32(pal256, _mm256_and_si256(_mm256_srlv_epi32(vd, shifts23), mask3));
			if (full_row && bx < full_x) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(out01));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm256_extracti128_si256(out01, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm256_castsi256_si128(out23));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm256_extracti128_si256(out23, 1));
			} else {
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 0), out01);
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 8), out23);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX512
static void decode_bc1_avx512(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(64) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	const __m512i shifts = _mm512_setr_epi32(0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
	const __m512i mask3 = _mm512_set1_epi32(3);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 8) {
			decode_bc1_colors(data, c, 255);
			const __m512i pal512 = _mm512_broadcast_i32x4(_mm_load_si128(reinterpret_cast<const __m128i*>(c)));
			const __m512i vd = _mm512_set1_epi32(static_cast<int>(t2d_load_u32_le(data + 4)));
			const __m512i out16 = _mm512_permutexvar_epi32(_mm512_and_si512(_mm512_srlv_epi32(vd, shifts), mask3), pal512);
			if (full_row && bx < full_x) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm512_castsi512_si128(out16));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm512_extracti32x4_epi32(out16, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm512_extracti32x4_epi32(out16, 2));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm512_extracti32x4_epi32(out16, 3));
			} else {
				_mm512_storeu_si512(buffer, out16);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_bc2_sse2(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m128i k1 = _mm_set1_epi32(1);
	const __m128i k2 = _mm_set1_epi32(2);
	alignas(16) uint32_t buffer[16];
	uint32_t c[4];
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			decode_bc2_colors(data + 8, c);
			const __m128i p0 = _mm_set1_epi32(static_cast<int>(c[0]));
			const __m128i p1 = _mm_set1_epi32(static_cast<int>(c[1]));
			const __m128i p2 = _mm_set1_epi32(static_cast<int>(c[2]));
			const __m128i p3 = _mm_set1_epi32(static_cast<int>(c[3]));
			uint32_t sel = t2d_load_u32_le(data + 12);
			const bool interior = full_row && bx < full_x;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, sel >>= 8) {
				const __m128i idx = _mm_setr_epi32(
					static_cast<int>(sel & 3u), static_cast<int>((sel >> 2) & 3u),
					static_cast<int>((sel >> 4) & 3u), static_cast<int>((sel >> 6) & 3u));
				const __m128i m0 = _mm_cmpeq_epi32(_mm_and_si128(idx, k1), k1);
				const __m128i m1 = _mm_cmpeq_epi32(_mm_and_si128(idx, k2), k2);
				const __m128i lo = _mm_or_si128(_mm_and_si128(m0, p1), _mm_andnot_si128(m0, p0));
				const __m128i hi = _mm_or_si128(_mm_and_si128(m0, p3), _mm_andnot_si128(m0, p2));
				const __m128i col = _mm_or_si128(_mm_and_si128(m1, hi), _mm_andnot_si128(m1, lo));
				const uint16_t a16 = t2d_load_u16_le(data + r * 2);
				const __m128i nib = _mm_setr_epi32(a16 & 0xF, (a16 >> 4) & 0xF, (a16 >> 8) & 0xF, (a16 >> 12) & 0xF);
				const __m128i alpha = _mm_or_si128(_mm_slli_epi32(nib, 28), _mm_slli_epi32(nib, 24));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(col, alpha));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_bc2_sse41(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	const __m128i mult_c = _mm_setr_epi32(1 << 6, 1 << 4, 1 << 2, 1);
	const __m128i mask_c = _mm_set1_epi32(0x0C);
	const __m128i rep_byte = _mm_set1_epi32(0x01010101);
	const __m128i byte_offs = _mm_set1_epi32(0x03020100);
	const __m128i mult_a = _mm_setr_epi32(1 << 12, 1 << 8, 1 << 4, 1);
	const __m128i mask_a = _mm_set1_epi32(0x0F);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			decode_bc2_colors(data + 8, c);
			const __m128i pal = _mm_load_si128(reinterpret_cast<const __m128i*>(c));
			const bool interior = full_row && bx < full_x;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++) {
				const __m128i vb = _mm_set1_epi32(data[12 + r]);
				const __m128i idx4 = _mm_and_si128(_mm_srli_epi32(_mm_mullo_epi32(vb, mult_c), 4), mask_c);
				const __m128i shuf = _mm_add_epi8(_mm_mullo_epi32(idx4, rep_byte), byte_offs);
				const __m128i col = _mm_shuffle_epi8(pal, shuf);
				const uint16_t a16 = t2d_load_u16_le(data + r * 2);
				const __m128i nib = _mm_and_si128(_mm_srli_epi32(_mm_mullo_epi32(_mm_set1_epi32(a16), mult_a), 12), mask_a);
				const __m128i alpha = _mm_or_si128(_mm_slli_epi32(nib, 28), _mm_slli_epi32(nib, 24));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(col, alpha));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_bc2_avx2(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(32) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	const __m256i shifts01 = _mm256_setr_epi32(0, 2, 4, 6, 8, 10, 12, 14);
	const __m256i shifts23 = _mm256_setr_epi32(16, 18, 20, 22, 24, 26, 28, 30);
	const __m256i mask3 = _mm256_set1_epi32(3);
	const __m256i ashifts = _mm256_setr_epi32(0, 4, 8, 12, 16, 20, 24, 28);
	const __m256i mask15 = _mm256_set1_epi32(0x0F);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			decode_bc2_colors(data + 8, c);
			const __m256i pal256 = _mm256_broadcastsi128_si256(_mm_load_si128(reinterpret_cast<const __m128i*>(c)));
			const __m256i vd = _mm256_set1_epi32(static_cast<int>(t2d_load_u32_le(data + 12)));
			const __m256i col01 = _mm256_permutevar8x32_epi32(pal256, _mm256_and_si256(_mm256_srlv_epi32(vd, shifts01), mask3));
			const __m256i col23 = _mm256_permutevar8x32_epi32(pal256, _mm256_and_si256(_mm256_srlv_epi32(vd, shifts23), mask3));
			const __m256i nib01 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>(t2d_load_u32_le(data))), ashifts), mask15);
			const __m256i nib23 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>(t2d_load_u32_le(data + 4))), ashifts), mask15);
			const __m256i out01 = _mm256_or_si256(col01, _mm256_or_si256(_mm256_slli_epi32(nib01, 28), _mm256_slli_epi32(nib01, 24)));
			const __m256i out23 = _mm256_or_si256(col23, _mm256_or_si256(_mm256_slli_epi32(nib23, 28), _mm256_slli_epi32(nib23, 24)));
			if (full_row && bx < full_x) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(out01));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm256_extracti128_si256(out01, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm256_castsi256_si128(out23));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm256_extracti128_si256(out23, 1));
			} else {
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 0), out01);
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 8), out23);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX512
static void decode_bc2_avx512(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(64) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	const __m512i shifts = _mm512_setr_epi32(0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
	const __m512i ashifts = _mm512_setr_epi32(0, 4, 8, 12, 16, 20, 24, 28, 0, 4, 8, 12, 16, 20, 24, 28);
	const __m512i mask3 = _mm512_set1_epi32(3);
	const __m512i mask15 = _mm512_set1_epi32(0x0F);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			decode_bc2_colors(data + 8, c);
			const __m512i pal512 = _mm512_broadcast_i32x4(_mm_load_si128(reinterpret_cast<const __m128i*>(c)));
			const __m512i vd = _mm512_set1_epi32(static_cast<int>(t2d_load_u32_le(data + 12)));
			const __m512i col = _mm512_permutexvar_epi32(_mm512_and_si512(_mm512_srlv_epi32(vd, shifts), mask3), pal512);
			const int a_lo = static_cast<int>(t2d_load_u32_le(data));
			const int a_hi = static_cast<int>(t2d_load_u32_le(data + 4));
			const __m512i va = _mm512_set_epi32(a_hi, a_hi, a_hi, a_hi, a_hi, a_hi, a_hi, a_hi, a_lo, a_lo, a_lo, a_lo, a_lo, a_lo, a_lo, a_lo);
			const __m512i nib = _mm512_and_si512(_mm512_srlv_epi32(va, ashifts), mask15);
			const __m512i out16 = _mm512_or_si512(col, _mm512_or_si512(_mm512_slli_epi32(nib, 28), _mm512_slli_epi32(nib, 24)));
			if (full_row && bx < full_x) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm512_castsi512_si128(out16));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm512_extracti32x4_epi32(out16, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm512_extracti32x4_epi32(out16, 2));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm512_extracti32x4_epi32(out16, 3));
			} else {
				_mm512_storeu_si512(buffer, out16);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_bc3_sse2(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m128i k1 = _mm_set1_epi32(1);
	const __m128i k2 = _mm_set1_epi32(2);
	alignas(16) uint32_t buffer[16];
	uint32_t c[4];
	uint8_t a[8];
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			decode_bc1_colors(data + 8, c, 0);
			t2d_build_bc3_alpha_lut(data, a);
			const __m128i p0 = _mm_set1_epi32(static_cast<int>(c[0]));
			const __m128i p1 = _mm_set1_epi32(static_cast<int>(c[1]));
			const __m128i p2 = _mm_set1_epi32(static_cast<int>(c[2]));
			const __m128i p3 = _mm_set1_epi32(static_cast<int>(c[3]));
			uint32_t sel = t2d_load_u32_le(data + 12);
			uint64_t ad = t2d_load_u64_le(data) >> 16;
			const bool interior = full_row && bx < full_x;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, sel >>= 8, ad >>= 12) {
				const __m128i idx = _mm_setr_epi32(
					static_cast<int>(sel & 3u), static_cast<int>((sel >> 2) & 3u),
					static_cast<int>((sel >> 4) & 3u), static_cast<int>((sel >> 6) & 3u));
				const __m128i m0 = _mm_cmpeq_epi32(_mm_and_si128(idx, k1), k1);
				const __m128i m1 = _mm_cmpeq_epi32(_mm_and_si128(idx, k2), k2);
				const __m128i lo = _mm_or_si128(_mm_and_si128(m0, p1), _mm_andnot_si128(m0, p0));
				const __m128i hi = _mm_or_si128(_mm_and_si128(m0, p3), _mm_andnot_si128(m0, p2));
				const __m128i col = _mm_or_si128(_mm_and_si128(m1, hi), _mm_andnot_si128(m1, lo));
				const uint32_t a12 = static_cast<uint32_t>(ad & 0xFFFu);
				const __m128i alpha = _mm_slli_epi32(_mm_setr_epi32(a[a12 & 7u], a[(a12 >> 3) & 7u], a[(a12 >> 6) & 7u], a[(a12 >> 9) & 7u]), 24);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(col, alpha));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_bc3_sse41(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	alignas(8) uint8_t a[8];
	const __m128i mult_c = _mm_setr_epi32(1 << 6, 1 << 4, 1 << 2, 1);
	const __m128i mask_c = _mm_set1_epi32(0x0C);
	const __m128i rep_byte = _mm_set1_epi32(0x01010101);
	const __m128i byte_offs = _mm_set1_epi32(0x03020100);
	const __m128i mult_a = _mm_setr_epi32(1 << 9, 1 << 6, 1 << 3, 1);
	const __m128i mask7 = _mm_set1_epi32(7);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			decode_bc1_colors(data + 8, c, 0);
			t2d_build_bc3_alpha_lut(data, a);
			const __m128i pal = _mm_load_si128(reinterpret_cast<const __m128i*>(c));
			const __m128i alut = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(a));
			const uint64_t idx48 = t2d_load_u64_le(data) >> 16;
			const bool interior = full_row && bx < full_x;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++) {
				const __m128i vb = _mm_set1_epi32(data[12 + r]);
				const __m128i idx4 = _mm_and_si128(_mm_srli_epi32(_mm_mullo_epi32(vb, mult_c), 4), mask_c);
				const __m128i shuf = _mm_add_epi8(_mm_mullo_epi32(idx4, rep_byte), byte_offs);
				const __m128i col = _mm_shuffle_epi8(pal, shuf);
				const int a12 = static_cast<int>((idx48 >> (r * 12)) & 0xFFFu);
				const __m128i aidx = _mm_and_si128(_mm_srli_epi32(_mm_mullo_epi32(_mm_set1_epi32(a12), mult_a), 9), mask7);
				const __m128i alpha = _mm_slli_epi32(_mm_shuffle_epi8(alut, aidx), 24);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(col, alpha));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_bc3_avx2(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(32) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	alignas(8) uint8_t a[8];
	const __m256i shifts01 = _mm256_setr_epi32(0, 2, 4, 6, 8, 10, 12, 14);
	const __m256i shifts23 = _mm256_setr_epi32(16, 18, 20, 22, 24, 26, 28, 30);
	const __m256i mask3 = _mm256_set1_epi32(3);
	const __m256i shifts3 = _mm256_setr_epi32(0, 3, 6, 9, 12, 15, 18, 21);
	const __m256i mask7 = _mm256_set1_epi32(7);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			decode_bc1_colors(data + 8, c, 0);
			t2d_build_bc3_alpha_lut(data, a);
			const __m256i pal256 = _mm256_broadcastsi128_si256(_mm_load_si128(reinterpret_cast<const __m128i*>(c)));
			const __m256i alut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(a)));
			const __m256i vd = _mm256_set1_epi32(static_cast<int>(t2d_load_u32_le(data + 12)));
			const __m256i col01 = _mm256_permutevar8x32_epi32(pal256, _mm256_and_si256(_mm256_srlv_epi32(vd, shifts01), mask3));
			const __m256i col23 = _mm256_permutevar8x32_epi32(pal256, _mm256_and_si256(_mm256_srlv_epi32(vd, shifts23), mask3));
			const uint64_t idx48 = t2d_load_u64_le(data) >> 16;
			const __m256i ai01 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>(idx48 & 0xFFFFFFu)), shifts3), mask7);
			const __m256i ai23 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>((idx48 >> 24) & 0xFFFFFFu)), shifts3), mask7);
			const __m256i out01 = _mm256_or_si256(col01, _mm256_slli_epi32(_mm256_shuffle_epi8(alut256, ai01), 24));
			const __m256i out23 = _mm256_or_si256(col23, _mm256_slli_epi32(_mm256_shuffle_epi8(alut256, ai23), 24));
			if (full_row && bx < full_x) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(out01));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm256_extracti128_si256(out01, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm256_castsi256_si128(out23));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm256_extracti128_si256(out23, 1));
			} else {
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 0), out01);
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 8), out23);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX512
static void decode_bc3_avx512(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	alignas(64) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	alignas(8) uint8_t a[8];
	const __m512i shifts = _mm512_setr_epi32(0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30);
	const __m512i shifts3 = _mm512_setr_epi32(0, 3, 6, 9, 12, 15, 18, 21, 0, 3, 6, 9, 12, 15, 18, 21);
	const __m512i mask3 = _mm512_set1_epi32(3);
	const __m512i mask7 = _mm512_set1_epi32(7);
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			decode_bc1_colors(data + 8, c, 0);
			t2d_build_bc3_alpha_lut(data, a);
			const __m512i pal512 = _mm512_broadcast_i32x4(_mm_load_si128(reinterpret_cast<const __m128i*>(c)));
			const __m512i alut512 = _mm512_broadcast_i32x4(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(a)));
			const __m512i vd = _mm512_set1_epi32(static_cast<int>(t2d_load_u32_le(data + 12)));
			const __m512i col = _mm512_permutexvar_epi32(_mm512_and_si512(_mm512_srlv_epi32(vd, shifts), mask3), pal512);
			const uint64_t idx48 = t2d_load_u64_le(data) >> 16;
			const int lo24 = static_cast<int>(idx48 & 0xFFFFFFu);
			const int hi24 = static_cast<int>((idx48 >> 24) & 0xFFFFFFu);
			const __m512i va = _mm512_set_epi32(hi24, hi24, hi24, hi24, hi24, hi24, hi24, hi24, lo24, lo24, lo24, lo24, lo24, lo24, lo24, lo24);
			const __m512i ai = _mm512_and_si512(_mm512_srlv_epi32(va, shifts3), mask7);
			const __m512i out16 = _mm512_or_si512(col, _mm512_slli_epi32(_mm512_shuffle_epi8(alut512, ai), 24));
			if (full_row && bx < full_x) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm512_castsi512_si128(out16));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm512_extracti32x4_epi32(out16, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm512_extracti32x4_epi32(out16, 2));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm512_extracti32x4_epi32(out16, 3));
			} else {
				_mm512_storeu_si512(buffer, out16);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_bc4_sse2(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	const __m128i alpha_mask_v = _mm_set1_epi32(static_cast<int>(0xFF000000u));
	alignas(16) uint32_t buffer[16];
	uint8_t a[8];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 8) {
			t2d_build_bc3_alpha_lut(data, a);
			uint64_t ad = t2d_load_u64_le(data) >> 16;
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, ad >>= 12) {
				const uint32_t a12 = static_cast<uint32_t>(ad & 0xFFFu);
				const __m128i red = _mm_slli_epi32(_mm_setr_epi32(a[a12 & 7u], a[(a12 >> 3) & 7u], a[(a12 >> 6) & 7u], a[(a12 >> 9) & 7u]), 16);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(red, alpha_mask_v));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_bc4_sse41(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	alignas(16) uint32_t buffer[16];
	alignas(8) uint8_t a[8];
	const __m128i mult_a = _mm_setr_epi32(1 << 9, 1 << 6, 1 << 3, 1);
	const __m128i mask7 = _mm_set1_epi32(7);
	const __m128i mask_ff = _mm_set1_epi32(0xFF);
	const __m128i alpha_mask_v = _mm_set1_epi32(static_cast<int>(0xFF000000u));
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 8) {
			t2d_build_bc3_alpha_lut(data, a);
			const __m128i alut = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(a));
			const uint64_t idx48 = t2d_load_u64_le(data) >> 16;
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++) {
				const int a12 = static_cast<int>((idx48 >> (r * 12)) & 0xFFFu);
				const __m128i aidx = _mm_and_si128(_mm_srli_epi32(_mm_mullo_epi32(_mm_set1_epi32(a12), mult_a), 9), mask7);
				const __m128i red = _mm_slli_epi32(_mm_and_si128(_mm_shuffle_epi8(alut, aidx), mask_ff), 16);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(red, alpha_mask_v));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_bc4_avx2(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	alignas(32) uint32_t buffer[16];
	alignas(8) uint8_t a[8];
	const __m256i shifts3 = _mm256_setr_epi32(0, 3, 6, 9, 12, 15, 18, 21);
	const __m256i mask7 = _mm256_set1_epi32(7);
	const __m256i mask_ff = _mm256_set1_epi32(0xFF);
	const __m256i alpha_mask_v = _mm256_set1_epi32(static_cast<int>(0xFF000000u));
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 8) {
			t2d_build_bc3_alpha_lut(data, a);
			const __m256i alut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(a)));
			const uint64_t idx48 = t2d_load_u64_le(data) >> 16;
			const __m256i ai01 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>(idx48 & 0xFFFFFFu)), shifts3), mask7);
			const __m256i ai23 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>((idx48 >> 24) & 0xFFFFFFu)), shifts3), mask7);
			const __m256i out01 = _mm256_or_si256(_mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(alut256, ai01), mask_ff), 16), alpha_mask_v);
			const __m256i out23 = _mm256_or_si256(_mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(alut256, ai23), mask_ff), 16), alpha_mask_v);
			if (full_row && bx < fx) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(out01));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm256_extracti128_si256(out01, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm256_castsi256_si128(out23));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm256_extracti128_si256(out23, 1));
			} else {
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 0), out01);
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 8), out23);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX512
static void decode_bc4_avx512(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	alignas(64) uint32_t buffer[16];
	alignas(8) uint8_t a[8];
	const __m512i shifts3 = _mm512_setr_epi32(0, 3, 6, 9, 12, 15, 18, 21, 0, 3, 6, 9, 12, 15, 18, 21);
	const __m512i mask7 = _mm512_set1_epi32(7);
	const __m512i mask_ff = _mm512_set1_epi32(0xFF);
	const __m512i alpha_mask_v = _mm512_set1_epi32(static_cast<int>(0xFF000000u));
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 8) {
			t2d_build_bc3_alpha_lut(data, a);
			const __m512i alut512 = _mm512_broadcast_i32x4(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(a)));
			const uint64_t idx48 = t2d_load_u64_le(data) >> 16;
			const int lo24 = static_cast<int>(idx48 & 0xFFFFFFu);
			const int hi24 = static_cast<int>((idx48 >> 24) & 0xFFFFFFu);
			const __m512i va = _mm512_set_epi32(hi24, hi24, hi24, hi24, hi24, hi24, hi24, hi24, lo24, lo24, lo24, lo24, lo24, lo24, lo24, lo24);
			const __m512i ai = _mm512_and_si512(_mm512_srlv_epi32(va, shifts3), mask7);
			const __m512i out16 = _mm512_or_si512(_mm512_slli_epi32(_mm512_and_si512(_mm512_shuffle_epi8(alut512, ai), mask_ff), 16), alpha_mask_v);
			if (full_row && bx < fx) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm512_castsi512_si128(out16));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm512_extracti32x4_epi32(out16, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm512_extracti32x4_epi32(out16, 2));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm512_extracti32x4_epi32(out16, 3));
			} else {
				_mm512_storeu_si512(buffer, out16);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_bc5_sse2(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	const __m128i alpha_mask_v = _mm_set1_epi32(static_cast<int>(0xFF000000u));
	alignas(16) uint32_t buffer[16];
	uint8_t ar[8], ag[8];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			t2d_build_bc3_alpha_lut(data, ar);
			t2d_build_bc3_alpha_lut(data + 8, ag);
			uint64_t adr = t2d_load_u64_le(data) >> 16;
			uint64_t adg = t2d_load_u64_le(data + 8) >> 16;
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, adr >>= 12, adg >>= 12) {
				const uint32_t r12 = static_cast<uint32_t>(adr & 0xFFFu);
				const uint32_t g12 = static_cast<uint32_t>(adg & 0xFFFu);
				const __m128i red = _mm_slli_epi32(_mm_setr_epi32(ar[r12 & 7u], ar[(r12 >> 3) & 7u], ar[(r12 >> 6) & 7u], ar[(r12 >> 9) & 7u]), 16);
				const __m128i grn = _mm_slli_epi32(_mm_setr_epi32(ag[g12 & 7u], ag[(g12 >> 3) & 7u], ag[(g12 >> 6) & 7u], ag[(g12 >> 9) & 7u]), 8);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(_mm_or_si128(red, grn), alpha_mask_v));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_bc5_sse41(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	alignas(16) uint32_t buffer[16];
	alignas(8) uint8_t ar[8], ag[8];
	const __m128i mult_a = _mm_setr_epi32(1 << 9, 1 << 6, 1 << 3, 1);
	const __m128i mask7 = _mm_set1_epi32(7);
	const __m128i mask_ff = _mm_set1_epi32(0xFF);
	const __m128i alpha_mask_v = _mm_set1_epi32(static_cast<int>(0xFF000000u));
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			t2d_build_bc3_alpha_lut(data, ar);
			t2d_build_bc3_alpha_lut(data + 8, ag);
			const __m128i rlut = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(ar));
			const __m128i glut = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(ag));
			const uint64_t idxR48 = t2d_load_u64_le(data) >> 16;
			const uint64_t idxG48 = t2d_load_u64_le(data + 8) >> 16;
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++) {
				const int r12 = static_cast<int>((idxR48 >> (r * 12)) & 0xFFFu);
				const int g12 = static_cast<int>((idxG48 >> (r * 12)) & 0xFFFu);
				const __m128i ridx = _mm_and_si128(_mm_srli_epi32(_mm_mullo_epi32(_mm_set1_epi32(r12), mult_a), 9), mask7);
				const __m128i gidx = _mm_and_si128(_mm_srli_epi32(_mm_mullo_epi32(_mm_set1_epi32(g12), mult_a), 9), mask7);
				const __m128i red = _mm_slli_epi32(_mm_and_si128(_mm_shuffle_epi8(rlut, ridx), mask_ff), 16);
				const __m128i grn = _mm_slli_epi32(_mm_and_si128(_mm_shuffle_epi8(glut, gidx), mask_ff), 8);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(_mm_or_si128(red, grn), alpha_mask_v));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_bc5_avx2(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	alignas(32) uint32_t buffer[16];
	alignas(8) uint8_t ar[8], ag[8];
	const __m256i shifts3 = _mm256_setr_epi32(0, 3, 6, 9, 12, 15, 18, 21);
	const __m256i mask7 = _mm256_set1_epi32(7);
	const __m256i mask_ff = _mm256_set1_epi32(0xFF);
	const __m256i alpha_mask_v = _mm256_set1_epi32(static_cast<int>(0xFF000000u));
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			t2d_build_bc3_alpha_lut(data, ar);
			t2d_build_bc3_alpha_lut(data + 8, ag);
			const __m256i rlut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(ar)));
			const __m256i glut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(ag)));
			const uint64_t idxR48 = t2d_load_u64_le(data) >> 16;
			const uint64_t idxG48 = t2d_load_u64_le(data + 8) >> 16;
			const __m256i ri01 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>(idxR48 & 0xFFFFFFu)), shifts3), mask7);
			const __m256i ri23 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>((idxR48 >> 24) & 0xFFFFFFu)), shifts3), mask7);
			const __m256i gi01 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>(idxG48 & 0xFFFFFFu)), shifts3), mask7);
			const __m256i gi23 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>((idxG48 >> 24) & 0xFFFFFFu)), shifts3), mask7);
			const __m256i red01 = _mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(rlut256, ri01), mask_ff), 16);
			const __m256i red23 = _mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(rlut256, ri23), mask_ff), 16);
			const __m256i grn01 = _mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(glut256, gi01), mask_ff), 8);
			const __m256i grn23 = _mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(glut256, gi23), mask_ff), 8);
			const __m256i out01 = _mm256_or_si256(_mm256_or_si256(red01, grn01), alpha_mask_v);
			const __m256i out23 = _mm256_or_si256(_mm256_or_si256(red23, grn23), alpha_mask_v);
			if (full_row && bx < fx) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(out01));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm256_extracti128_si256(out01, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm256_castsi256_si128(out23));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm256_extracti128_si256(out23, 1));
			} else {
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 0), out01);
				_mm256_store_si256(reinterpret_cast<__m256i*>(buffer + 8), out23);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX512
static void decode_bc5_avx512(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	alignas(64) uint32_t buffer[16];
	alignas(8) uint8_t ar[8], ag[8];
	const __m512i shifts3 = _mm512_setr_epi32(0, 3, 6, 9, 12, 15, 18, 21, 0, 3, 6, 9, 12, 15, 18, 21);
	const __m512i mask7 = _mm512_set1_epi32(7);
	const __m512i mask_ff = _mm512_set1_epi32(0xFF);
	const __m512i alpha_mask_v = _mm512_set1_epi32(static_cast<int>(0xFF000000u));
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			t2d_build_bc3_alpha_lut(data, ar);
			t2d_build_bc3_alpha_lut(data + 8, ag);
			const __m512i rlut512 = _mm512_broadcast_i32x4(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(ar)));
			const __m512i glut512 = _mm512_broadcast_i32x4(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(ag)));
			const uint64_t r48 = t2d_load_u64_le(data) >> 16;
			const uint64_t g48 = t2d_load_u64_le(data + 8) >> 16;
			const int rlo = static_cast<int>(r48 & 0xFFFFFFu), rhi = static_cast<int>((r48 >> 24) & 0xFFFFFFu);
			const int glo = static_cast<int>(g48 & 0xFFFFFFu), ghi = static_cast<int>((g48 >> 24) & 0xFFFFFFu);
			const __m512i vr = _mm512_set_epi32(rhi, rhi, rhi, rhi, rhi, rhi, rhi, rhi, rlo, rlo, rlo, rlo, rlo, rlo, rlo, rlo);
			const __m512i vg = _mm512_set_epi32(ghi, ghi, ghi, ghi, ghi, ghi, ghi, ghi, glo, glo, glo, glo, glo, glo, glo, glo);
			const __m512i red = _mm512_slli_epi32(_mm512_and_si512(_mm512_shuffle_epi8(rlut512, _mm512_and_si512(_mm512_srlv_epi32(vr, shifts3), mask7)), mask_ff), 16);
			const __m512i grn = _mm512_slli_epi32(_mm512_and_si512(_mm512_shuffle_epi8(glut512, _mm512_and_si512(_mm512_srlv_epi32(vg, shifts3), mask7)), mask_ff), 8);
			const __m512i out16 = _mm512_or_si512(_mm512_or_si512(red, grn), alpha_mask_v);
			if (full_row && bx < fx) {
				uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm512_castsi512_si128(out16));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm512_extracti32x4_epi32(out16, 1));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm512_extracti32x4_epi32(out16, 2));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm512_extracti32x4_epi32(out16, 3));
			} else {
				_mm512_storeu_si512(buffer, out16);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

#elif T2D_SIMD_NEON

T2D_NOINLINE
static void decode_bc1_neon(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	static constexpr int32_t shifts_c[4] = { 0, -2, -4, -6 };
	const int32x4_t vshifts_c = vld1q_s32(shifts_c);
	const uint32x4_t mask_c = vdupq_n_u32(0x0Cu);
	const uint32x4_t rep_byte = vdupq_n_u32(0x01010101u);
	const uint32x4_t byte_offs = vdupq_n_u32(0x03020100u);
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 8) {
			decode_bc1_colors(data, c, 255);
			const uint8x16_t pal = vld1q_u8(reinterpret_cast<const uint8_t*>(c));
			uint32_t sel = t2d_load_u32_le(data + 4);
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, sel >>= 8) {
				const uint32x4_t idx4 = vandq_u32(vshlq_u32(vshlq_n_u32(vdupq_n_u32(sel), 2), vshifts_c), mask_c);
				const uint8x16_t shuf = vaddq_u8(vreinterpretq_u8_u32(vmulq_u32(idx4, rep_byte)), vreinterpretq_u8_u32(byte_offs));
				vst1q_u32(dst + r * stride, vreinterpretq_u32_u8(vqtbl1q_u8(pal, shuf)));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE
static void decode_bc2_neon(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	static constexpr int32_t shifts_c[4] = { 0, -2, -4, -6 };
	static constexpr int32_t shifts_a[4] = { 0, -4, -8, -12 };
	const int32x4_t vshifts_c = vld1q_s32(shifts_c);
	const int32x4_t vshifts_a = vld1q_s32(shifts_a);
	const uint32x4_t mask_c = vdupq_n_u32(0x0Cu);
	const uint32x4_t mask15 = vdupq_n_u32(0x0Fu);
	const uint32x4_t rep_byte = vdupq_n_u32(0x01010101u);
	const uint32x4_t byte_offs = vdupq_n_u32(0x03020100u);
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			decode_bc2_colors(data + 8, c);
			const uint8x16_t pal = vld1q_u8(reinterpret_cast<const uint8_t*>(c));
			uint32_t sel = t2d_load_u32_le(data + 12);
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, sel >>= 8) {
				const uint32x4_t idx4 = vandq_u32(vshlq_u32(vshlq_n_u32(vdupq_n_u32(sel), 2), vshifts_c), mask_c);
				const uint8x16_t shuf = vaddq_u8(vreinterpretq_u8_u32(vmulq_u32(idx4, rep_byte)), vreinterpretq_u8_u32(byte_offs));
				const uint32x4_t col = vreinterpretq_u32_u8(vqtbl1q_u8(pal, shuf));
				const uint32_t a16 = t2d_load_u16_le(data + r * 2);
				const uint32x4_t nib = vandq_u32(vshlq_u32(vdupq_n_u32(a16), vshifts_a), mask15);
				const uint32x4_t alpha = vorrq_u32(vshlq_n_u32(nib, 28), vshlq_n_u32(nib, 24));
				vst1q_u32(dst + r * stride, vorrq_u32(col, alpha));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE
static void decode_bc3_neon(const uint8_t* data, const long w, const long h, uint32_t* image) noexcept {
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	static constexpr int32_t shifts_c[4] = { 0, -2, -4, -6 };
	static constexpr int32_t shifts_a[4] = { 0, -3, -6, -9 };
	const int32x4_t vshifts_c = vld1q_s32(shifts_c);
	const int32x4_t vshifts_a = vld1q_s32(shifts_a);
	const uint32x4_t mask_c = vdupq_n_u32(0x0Cu);
	const uint32x4_t mask7 = vdupq_n_u32(7u);
	const uint32x4_t rep_byte = vdupq_n_u32(0x01010101u);
	const uint32x4_t byte_offs = vdupq_n_u32(0x03020100u);
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	uint8_t a[8];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			decode_bc1_colors(data + 8, c, 0);
			t2d_build_bc3_alpha_lut(data, a);
			const uint8x16_t pal = vld1q_u8(reinterpret_cast<const uint8_t*>(c));
			const uint8x8_t alut = vld1_u8(a);
			uint32_t sel = t2d_load_u32_le(data + 12);
			uint64_t ad = t2d_load_u64_le(data) >> 16;
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, sel >>= 8, ad >>= 12) {
				const uint32x4_t idx4 = vandq_u32(vshlq_u32(vshlq_n_u32(vdupq_n_u32(sel), 2), vshifts_c), mask_c);
				const uint8x16_t shuf = vaddq_u8(vreinterpretq_u8_u32(vmulq_u32(idx4, rep_byte)), vreinterpretq_u8_u32(byte_offs));
				const uint32x4_t col = vreinterpretq_u32_u8(vqtbl1q_u8(pal, shuf));
				const uint32x4_t aidx = vandq_u32(vshlq_u32(vdupq_n_u32(static_cast<uint32_t>(ad & 0xFFFu)), vshifts_a), mask7);
				const uint8x8_t a8 = vtbl1_u8(alut, vmovn_u16(vcombine_u16(vmovn_u32(aidx), vdup_n_u16(0))));
				const uint32x4_t alpha = vshlq_n_u32(vmovl_u16(vget_low_u16(vmovl_u8(a8))), 24);
				vst1q_u32(dst + r * stride, vorrq_u32(col, alpha));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE
static void decode_bc4_neon(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	static constexpr int32_t shifts_a[4] = { 0, -3, -6, -9 };
	const int32x4_t vshifts_a = vld1q_s32(shifts_a);
	const uint32x4_t mask7 = vdupq_n_u32(7u);
	const uint32x4_t alpha_ff = vdupq_n_u32(0xFF000000u);
	alignas(16) uint32_t buffer[16];
	uint8_t a[8];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 8) {
			t2d_build_bc3_alpha_lut(data, a);
			const uint8x8_t alut = vld1_u8(a);
			uint64_t ad = t2d_load_u64_le(data) >> 16;
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, ad >>= 12) {
				const uint32x4_t aidx = vandq_u32(vshlq_u32(vdupq_n_u32(static_cast<uint32_t>(ad & 0xFFFu)), vshifts_a), mask7);
				const uint8x8_t a8 = vtbl1_u8(alut, vmovn_u16(vcombine_u16(vmovn_u32(aidx), vdup_n_u16(0))));
				const uint32x4_t red = vshlq_n_u32(vmovl_u16(vget_low_u16(vmovl_u8(a8))), 16);
				vst1q_u32(dst + r * stride, vorrq_u32(red, alpha_ff));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

T2D_NOINLINE
static void decode_bc5_neon(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) noexcept {
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	static constexpr int32_t shifts_a[4] = { 0, -3, -6, -9 };
	const int32x4_t vshifts_a = vld1q_s32(shifts_a);
	const uint32x4_t mask7 = vdupq_n_u32(7u);
	const uint32x4_t alpha_ff = vdupq_n_u32(0xFF000000u);
	alignas(16) uint32_t buffer[16];
	uint8_t ar[8], ag[8];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			t2d_build_bc3_alpha_lut(data, ar);
			t2d_build_bc3_alpha_lut(data + 8, ag);
			const uint8x8_t rlut = vld1_u8(ar), glut = vld1_u8(ag);
			uint64_t adr = t2d_load_u64_le(data) >> 16;
			uint64_t adg = t2d_load_u64_le(data + 8) >> 16;
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, adr >>= 12, adg >>= 12) {
				const uint32x4_t ri = vandq_u32(vshlq_u32(vdupq_n_u32(static_cast<uint32_t>(adr & 0xFFFu)), vshifts_a), mask7);
				const uint32x4_t gi = vandq_u32(vshlq_u32(vdupq_n_u32(static_cast<uint32_t>(adg & 0xFFFu)), vshifts_a), mask7);
				const uint8x8_t r8 = vtbl1_u8(rlut, vmovn_u16(vcombine_u16(vmovn_u32(ri), vdup_n_u16(0))));
				const uint8x8_t g8 = vtbl1_u8(glut, vmovn_u16(vcombine_u16(vmovn_u32(gi), vdup_n_u16(0))));
				const uint32x4_t red = vshlq_n_u32(vmovl_u16(vget_low_u16(vmovl_u8(r8))), 16);
				const uint32x4_t grn = vshlq_n_u32(vmovl_u16(vget_low_u16(vmovl_u8(g8))), 8);
				vst1q_u32(dst + r * stride, vorrq_u32(vorrq_u32(red, grn), alpha_ff));
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
}

#endif

int decode_bc1(const uint8_t* data, const long w, const long h, uint32_t* image) {
	if (data == nullptr || image == nullptr || w <= 0 || h <= 0)
		return 0;
	const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX512) { decode_bc1_avx512(data, w, h, image); return 1; }
	if (simd >= SimdLevel::AVX2)   { decode_bc1_avx2(data, w, h, image); return 1; }
	if (simd >= SimdLevel::SSE41)  { decode_bc1_sse41(data, w, h, image); return 1; }
	if (simd >= SimdLevel::SSE2)   { decode_bc1_sse2(data, w, h, image); return 1; }
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON)   { decode_bc1_neon(data, w, h, image); return 1; }
#else
	(void)simd;
#endif
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	uint32_t buffer[16];
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 8) {
			if (full_row && bx < full_x) {
				decode_bc1_block_strided(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
			} else {
				decode_bc1_block_strided(data, buffer, 4);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
	return 1;
}

int decode_bc2(const uint8_t* data, const long w, const long h, uint32_t* image) {
	if (data == nullptr || image == nullptr || w <= 0 || h <= 0)
		return 0;
	const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX512) { decode_bc2_avx512(data, w, h, image); return 1; }
	if (simd >= SimdLevel::AVX2)   { decode_bc2_avx2(data, w, h, image); return 1; }
	if (simd >= SimdLevel::SSE41)  { decode_bc2_sse41(data, w, h, image); return 1; }
	if (simd >= SimdLevel::SSE2)   { decode_bc2_sse2(data, w, h, image); return 1; }
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON)   { decode_bc2_neon(data, w, h, image); return 1; }
#else
	(void)simd;
#endif
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	uint32_t buffer[16];
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			if (full_row && bx < full_x) {
				decode_bc2_block_strided(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
			} else {
				decode_bc2_block_strided(data, buffer, 4);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
	return 1;
}

int decode_bc3(const uint8_t* data, const long w, const long h, uint32_t* image) {
	if (data == nullptr || image == nullptr || w <= 0 || h <= 0)
		return 0;
	const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX512) { decode_bc3_avx512(data, w, h, image); return 1; }
	if (simd >= SimdLevel::AVX2)   { decode_bc3_avx2(data, w, h, image); return 1; }
	if (simd >= SimdLevel::SSE41)  { decode_bc3_sse41(data, w, h, image); return 1; }
	if (simd >= SimdLevel::SSE2)   { decode_bc3_sse2(data, w, h, image); return 1; }
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON)   { decode_bc3_neon(data, w, h, image); return 1; }
#else
	(void)simd;
#endif
	const long num_blocks_x = (w + 3) / 4;
	const long num_blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	uint32_t buffer[16];
	for (long by = 0; by < num_blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < num_blocks_x; bx++, data += 16) {
			if (full_row && bx < full_x) {
				decode_bc3_block_strided(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
			} else {
				decode_bc3_block_strided(data, buffer, 4);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
	return 1;
}

int decode_bc4(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) {
	if (data == nullptr || image == nullptr || m_width == 0 || m_height == 0)
		return 0;
	const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX512) { decode_bc4_avx512(data, m_width, m_height, image); return 1; }
	if (simd >= SimdLevel::AVX2)   { decode_bc4_avx2(data, m_width, m_height, image); return 1; }
	if (simd >= SimdLevel::SSE41)  { decode_bc4_sse41(data, m_width, m_height, image); return 1; }
	if (simd >= SimdLevel::SSE2)   { decode_bc4_sse2(data, m_width, m_height, image); return 1; }
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON)   { decode_bc4_neon(data, m_width, m_height, image); return 1; }
#else
	(void)simd;
#endif
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	uint32_t buffer[16];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 8) {
			if (full_row && bx < fx) {
				decode_bc4_block_strided(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
			} else {
				decode_bc4_block_strided(data, buffer, 4);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
	return 1;
}

int decode_bc5(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) {
	if (data == nullptr || image == nullptr || m_width == 0 || m_height == 0)
		return 0;
	const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX512) { decode_bc5_avx512(data, m_width, m_height, image); return 1; }
	if (simd >= SimdLevel::AVX2)   { decode_bc5_avx2(data, m_width, m_height, image); return 1; }
	if (simd >= SimdLevel::SSE41)  { decode_bc5_sse41(data, m_width, m_height, image); return 1; }
	if (simd >= SimdLevel::SSE2)   { decode_bc5_sse2(data, m_width, m_height, image); return 1; }
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON)   { decode_bc5_neon(data, m_width, m_height, image); return 1; }
#else
	(void)simd;
#endif
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	uint32_t buffer[16];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			if (full_row && bx < fx) {
				decode_bc5_block_strided(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
			} else {
				decode_bc5_block_strided(data, buffer, 4);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
	return 1;
}

struct BitReader
{
	BitReader(const uint8_t* _data, uint16_t _bitPos = 0) noexcept
		: m_lo(t2d_load_u64_le(_data))
		, m_hi(t2d_load_u64_le(_data + 8))
		, m_bitPos(_bitPos)
	{
	}

	uint16_t extract(uint16_t bitPos, uint8_t numBits) const noexcept
	{
		if (numBits == 0 || bitPos >= 128)
			return 0;
		const uint64_t mask = (1ULL << numBits) - 1ULL;
		if (bitPos >= 64)
			return static_cast<uint16_t>((m_hi >> (bitPos - 64)) & mask);
		const uint64_t shifted = m_lo >> bitPos;
		if (bitPos + numBits <= 64)
			return static_cast<uint16_t>(shifted & mask);
		return static_cast<uint16_t>((shifted | (m_hi << (64 - bitPos))) & mask);
	}

	uint16_t read(uint8_t _numBits) noexcept
	{
		const uint16_t res = extract(m_bitPos, _numBits);
		m_bitPos = static_cast<uint16_t>(m_bitPos + _numBits);
		return res;
	}

	uint16_t peek(uint16_t _offset, uint8_t _numBits) const noexcept
	{
		return static_cast<uint16_t>(extract(static_cast<uint16_t>(m_bitPos + _offset), _numBits));
	}

	uint64_t m_lo;
	uint64_t m_hi;
	uint16_t m_bitPos;
};

static const uint16_t s_bptcP2[] =
{
	0xcccc, 0x8888, 0xeeee, 0xecc8, 0xc880, 0xfeec, 0xfec8, 0xec80,
	0xc800, 0xffec, 0xfe80, 0xe800, 0xffe8, 0xff00, 0xfff0, 0xf000,
	0xf710, 0x008e, 0x7100, 0x08ce, 0x008c, 0x7310, 0x3100, 0x8cce,
	0x088c, 0x3110, 0x6666, 0x366c, 0x17e8, 0x0ff0, 0x718e, 0x399c,
	0xaaaa, 0xf0f0, 0x5a5a, 0x33cc, 0x3c3c, 0x55aa, 0x9696, 0xa55a,
	0x73ce, 0x13c8, 0x324c, 0x3bdc, 0x6996, 0xc33c, 0x9966, 0x0660,
	0x0272, 0x04e4, 0x4e40, 0x2720, 0xc936, 0x936c, 0x39c6, 0x639c,
	0x9336, 0x9cc6, 0x817e, 0xe718, 0xccf0, 0x0fcc, 0x7744, 0xee22,
};

static const uint8_t s_bptcA2[] =
{
	15, 15, 15, 15, 15, 15, 15, 15,
	15, 15, 15, 15, 15, 15, 15, 15,
	15,  2,  8,  2,  2,  8,  8, 15,
	 2,  8,  2,  2,  8,  8,  2,  2,
	15, 15,  6,  8,  2,  8, 15, 15,
	 2,  8,  2,  2,  2, 15, 15,  6,
	 6,  2,  6,  8, 15, 15,  2,  2,
	15, 15, 15, 15, 15,  2,  2, 15,
};

static const uint8_t s_bptcFactors[3][16] =
{
	{  0, 21, 43, 64,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0 },
	{  0,  9, 18, 27, 37, 46, 55, 64,  0,  0,  0,  0,  0,  0,  0,  0 },
	{  0,  4,  9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 },
};

struct Bc6hModeInfo
{
	uint8_t transformed;
	uint8_t partitionBits;
	uint8_t endpointBits;
	uint8_t deltaBits[3];
};

static const Bc6hModeInfo s_bc6hModeInfo[] =
{
	{ 1, 5, 10, {  5,  5,  5 } },
	{ 1, 5,  7, {  6,  6,  6 } },
	{ 1, 5, 11, {  5,  4,  4 } },
	{ 0, 0, 10, { 10, 10, 10 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 1, 5, 11, {  4,  5,  4 } },
	{ 1, 0, 11, {  9,  9,  9 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 1, 5, 11, {  4,  4,  5 } },
	{ 1, 0, 12, {  8,  8,  8 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 1, 5,  9, {  5,  5,  5 } },
	{ 1, 0, 16, {  4,  4,  4 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 1, 5,  8, {  6,  5,  5 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 1, 5,  8, {  5,  6,  5 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 1, 5,  8, {  5,  5,  6 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 0,  0, {  0,  0,  0 } },
	{ 0, 5,  6, {  6,  6,  6 } },
	{ 0, 0,  0, {  0,  0,  0 } },
};

static inline uint16_t sign_extend(uint16_t _value, uint8_t _numBits) noexcept
{
	const uint16_t mask = static_cast<uint16_t>(1u << (_numBits - 1));
	return static_cast<uint16_t>((_value ^ mask) - mask);
}

static inline int32_t unquantize_bc6(uint16_t _value, bool _signed, uint8_t _endpointBits) noexcept
{
	if (_signed) {
		if (_endpointBits >= 16) {
			return static_cast<int16_t>(_value);
		}
		const int32_t maxValue = 1 << (_endpointBits - 1);
		int32_t v = static_cast<int16_t>(_value);
		const bool neg = v < 0;
		if (neg) {
			v = -v;
		}
		int32_t unq;
		if (v == 0) {
			unq = 0;
		} else if (v >= maxValue - 1) {
			unq = 0x7fff;
		} else {
			unq = ((v << 15) + 0x4000) >> (_endpointBits - 1);
		}
		return neg ? -unq : unq;
	}

	if (_endpointBits >= 15) {
		return _value;
	}
	if (_value == 0) {
		return 0;
	}
	if (_value == static_cast<uint16_t>((1u << _endpointBits) - 1u)) {
		return UINT16_MAX;
	}
	return ((static_cast<int32_t>(_value) << 15) + 0x4000) >> (_endpointBits - 1);
}

static inline uint16_t finish_unquantize_bc6(int32_t _value, bool _signed) noexcept
{
	if (_signed) {
		const bool neg = _value < 0;
		int32_t mag = neg ? -_value : _value;
		mag = (mag * 31) >> 5;
		if (mag > 0x7bff) {
			mag = 0x7bff;
		}
		return static_cast<uint16_t>(neg ? (mag | 0x8000) : mag);
	}
	return static_cast<uint16_t>((_value * 31) >> 6);
}

static inline uint8_t f32_to_u8(const float f) noexcept {
	const float c = roundf(f * 255.0f);
	if (c < 0.0f) return 0;
	if (c > 255.0f) return 255;
	return static_cast<uint8_t>(c);
}

struct HalfToU8Lut {
	uint8_t table[0x2800];
	HalfToU8Lut() noexcept {
		for (uint16_t h = 0x1400; h < 0x3C00; ++h) {
			table[h - 0x1400] = f32_to_u8(fp16_ieee_to_fp32_value(h));
		}
	}
};

static const HalfToU8Lut g_half_to_u8_lut;

static inline uint8_t half_to_u8(uint16_t h) noexcept {
	if (h < 0x1400) return 0;
	if (h < 0x3C00) return g_half_to_u8_lut.table[h - 0x1400];
	if (h <= 0x7C00) return 255;
	if (h >= 0x8000 && h <= 0xFC00) return 0;
	return f32_to_u8(fp16_ieee_to_fp32_value(h));
}

static void bc6_finish_halfs_scalar(
	const int32_t r0[16], const int32_t r1[16],
	const int32_t g0[16], const int32_t g1[16],
	const int32_t b0[16], const int32_t b1[16],
	const int32_t fc[16], bool is_signed,
	uint16_t hr[16], uint16_t hg[16], uint16_t hb[16]) noexcept {
	for (int i = 0; i < 16; i++) {
		const int32_t fcb = fc[i];
		const int32_t fca = 64 - fcb;
		hr[i] = finish_unquantize_bc6((r0[i] * fca + r1[i] * fcb + 32) >> 6, is_signed);
		hg[i] = finish_unquantize_bc6((g0[i] * fca + g1[i] * fcb + 32) >> 6, is_signed);
		hb[i] = finish_unquantize_bc6((b0[i] * fca + b1[i] * fcb + 32) >> 6, is_signed);
	}
}

#if T2D_SIMD_X86

T2D_NOINLINE T2D_TARGET_SSE41
static void bc6_finish_halfs_sse41(
	const int32_t r0[16], const int32_t r1[16],
	const int32_t g0[16], const int32_t g1[16],
	const int32_t b0[16], const int32_t b1[16],
	const int32_t fc[16], bool is_signed,
	uint16_t hr[16], uint16_t hg[16], uint16_t hb[16]) noexcept {
	const __m128i c64 = _mm_set1_epi32(64);
	const __m128i c32 = _mm_set1_epi32(32);
	const __m128i c31 = _mm_set1_epi32(31);
	const __m128i c7bff = _mm_set1_epi32(0x7bff);
	const __m128i c8000 = _mm_set1_epi32(0x8000);
	for (int i = 0; i < 16; i += 4) {
		const __m128i vfcb = _mm_load_si128(reinterpret_cast<const __m128i*>(fc + i));
		const __m128i vfca = _mm_sub_epi32(c64, vfcb);
		const __m128i vr = _mm_srai_epi32(_mm_add_epi32(_mm_add_epi32(_mm_mullo_epi32(_mm_load_si128(reinterpret_cast<const __m128i*>(r0 + i)), vfca), _mm_mullo_epi32(_mm_load_si128(reinterpret_cast<const __m128i*>(r1 + i)), vfcb)), c32), 6);
		const __m128i vg = _mm_srai_epi32(_mm_add_epi32(_mm_add_epi32(_mm_mullo_epi32(_mm_load_si128(reinterpret_cast<const __m128i*>(g0 + i)), vfca), _mm_mullo_epi32(_mm_load_si128(reinterpret_cast<const __m128i*>(g1 + i)), vfcb)), c32), 6);
		const __m128i vb = _mm_srai_epi32(_mm_add_epi32(_mm_add_epi32(_mm_mullo_epi32(_mm_load_si128(reinterpret_cast<const __m128i*>(b0 + i)), vfca), _mm_mullo_epi32(_mm_load_si128(reinterpret_cast<const __m128i*>(b1 + i)), vfcb)), c32), 6);
		__m128i out_r, out_g, out_b;
		if (is_signed) {
			out_r = _mm_or_si128(_mm_min_epi32(_mm_srli_epi32(_mm_mullo_epi32(_mm_abs_epi32(vr), c31), 5), c7bff), _mm_and_si128(_mm_srai_epi32(vr, 31), c8000));
			out_g = _mm_or_si128(_mm_min_epi32(_mm_srli_epi32(_mm_mullo_epi32(_mm_abs_epi32(vg), c31), 5), c7bff), _mm_and_si128(_mm_srai_epi32(vg, 31), c8000));
			out_b = _mm_or_si128(_mm_min_epi32(_mm_srli_epi32(_mm_mullo_epi32(_mm_abs_epi32(vb), c31), 5), c7bff), _mm_and_si128(_mm_srai_epi32(vb, 31), c8000));
		} else {
			out_r = _mm_srli_epi32(_mm_mullo_epi32(vr, c31), 6);
			out_g = _mm_srli_epi32(_mm_mullo_epi32(vg, c31), 6);
			out_b = _mm_srli_epi32(_mm_mullo_epi32(vb, c31), 6);
		}
		_mm_storel_epi64(reinterpret_cast<__m128i*>(hr + i), _mm_packus_epi32(out_r, out_r));
		_mm_storel_epi64(reinterpret_cast<__m128i*>(hg + i), _mm_packus_epi32(out_g, out_g));
		_mm_storel_epi64(reinterpret_cast<__m128i*>(hb + i), _mm_packus_epi32(out_b, out_b));
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void bc6_finish_halfs_avx2(
	const int32_t r0[16], const int32_t r1[16],
	const int32_t g0[16], const int32_t g1[16],
	const int32_t b0[16], const int32_t b1[16],
	const int32_t fc[16], bool is_signed,
	uint16_t hr[16], uint16_t hg[16], uint16_t hb[16]) noexcept {
	const __m256i c64 = _mm256_set1_epi32(64);
	const __m256i c32 = _mm256_set1_epi32(32);
	const __m256i c31 = _mm256_set1_epi32(31);
	const __m256i c7bff = _mm256_set1_epi32(0x7bff);
	const __m256i c8000 = _mm256_set1_epi32(0x8000);
	for (int i = 0; i < 16; i += 8) {
		const __m256i vfcb = _mm256_load_si256(reinterpret_cast<const __m256i*>(fc + i));
		const __m256i vfca = _mm256_sub_epi32(c64, vfcb);
		const __m256i vr = _mm256_srai_epi32(_mm256_add_epi32(_mm256_add_epi32(_mm256_mullo_epi32(_mm256_load_si256(reinterpret_cast<const __m256i*>(r0 + i)), vfca), _mm256_mullo_epi32(_mm256_load_si256(reinterpret_cast<const __m256i*>(r1 + i)), vfcb)), c32), 6);
		const __m256i vg = _mm256_srai_epi32(_mm256_add_epi32(_mm256_add_epi32(_mm256_mullo_epi32(_mm256_load_si256(reinterpret_cast<const __m256i*>(g0 + i)), vfca), _mm256_mullo_epi32(_mm256_load_si256(reinterpret_cast<const __m256i*>(g1 + i)), vfcb)), c32), 6);
		const __m256i vb = _mm256_srai_epi32(_mm256_add_epi32(_mm256_add_epi32(_mm256_mullo_epi32(_mm256_load_si256(reinterpret_cast<const __m256i*>(b0 + i)), vfca), _mm256_mullo_epi32(_mm256_load_si256(reinterpret_cast<const __m256i*>(b1 + i)), vfcb)), c32), 6);
		__m256i out_r, out_g, out_b;
		if (is_signed) {
			out_r = _mm256_or_si256(_mm256_min_epi32(_mm256_srli_epi32(_mm256_mullo_epi32(_mm256_abs_epi32(vr), c31), 5), c7bff), _mm256_and_si256(_mm256_srai_epi32(vr, 31), c8000));
			out_g = _mm256_or_si256(_mm256_min_epi32(_mm256_srli_epi32(_mm256_mullo_epi32(_mm256_abs_epi32(vg), c31), 5), c7bff), _mm256_and_si256(_mm256_srai_epi32(vg, 31), c8000));
			out_b = _mm256_or_si256(_mm256_min_epi32(_mm256_srli_epi32(_mm256_mullo_epi32(_mm256_abs_epi32(vb), c31), 5), c7bff), _mm256_and_si256(_mm256_srai_epi32(vb, 31), c8000));
		} else {
			out_r = _mm256_srli_epi32(_mm256_mullo_epi32(vr, c31), 6);
			out_g = _mm256_srli_epi32(_mm256_mullo_epi32(vg, c31), 6);
			out_b = _mm256_srli_epi32(_mm256_mullo_epi32(vb, c31), 6);
		}
		_mm_storeu_si128(reinterpret_cast<__m128i*>(hr + i), _mm256_castsi256_si128(_mm256_permute4x64_epi64(_mm256_packus_epi32(out_r, out_r), 0xD8)));
		_mm_storeu_si128(reinterpret_cast<__m128i*>(hg + i), _mm256_castsi256_si128(_mm256_permute4x64_epi64(_mm256_packus_epi32(out_g, out_g), 0xD8)));
		_mm_storeu_si128(reinterpret_cast<__m128i*>(hb + i), _mm256_castsi256_si128(_mm256_permute4x64_epi64(_mm256_packus_epi32(out_b, out_b), 0xD8)));
	}
}

T2D_NOINLINE T2D_TARGET_F16C
static void bc6_halfs_to_rgba32f_f16c(const uint16_t hr[16], const uint16_t hg[16], const uint16_t hb[16], float* dst, long stride_floats) noexcept {
	for (long r = 0; r < 4; r++) {
		const int base = static_cast<int>(r * 4);
		const __m128i h01 = _mm_setr_epi16(
			static_cast<int16_t>(hr[base + 0]), static_cast<int16_t>(hg[base + 0]), static_cast<int16_t>(hb[base + 0]), 0x3C00,
			static_cast<int16_t>(hr[base + 1]), static_cast<int16_t>(hg[base + 1]), static_cast<int16_t>(hb[base + 1]), 0x3C00);
		const __m128i h23 = _mm_setr_epi16(
			static_cast<int16_t>(hr[base + 2]), static_cast<int16_t>(hg[base + 2]), static_cast<int16_t>(hb[base + 2]), 0x3C00,
			static_cast<int16_t>(hr[base + 3]), static_cast<int16_t>(hg[base + 3]), static_cast<int16_t>(hb[base + 3]), 0x3C00);
		float* row = dst + r * stride_floats;
		_mm256_storeu_ps(row, _mm256_cvtph_ps(h01));
		_mm256_storeu_ps(row + 8, _mm256_cvtph_ps(h23));
	}
}

#elif T2D_SIMD_NEON

T2D_NOINLINE
static void bc6_finish_halfs_neon(
	const int32_t r0[16], const int32_t r1[16],
	const int32_t g0[16], const int32_t g1[16],
	const int32_t b0[16], const int32_t b1[16],
	const int32_t fc[16], bool is_signed,
	uint16_t hr[16], uint16_t hg[16], uint16_t hb[16]) noexcept {
	const int32x4_t c64 = vdupq_n_s32(64);
	const int32x4_t c32 = vdupq_n_s32(32);
	const int32x4_t c31 = vdupq_n_s32(31);
	const int32x4_t c7bff = vdupq_n_s32(0x7bff);
	const uint32x4_t c8000 = vdupq_n_u32(0x8000u);
	for (int i = 0; i < 16; i += 4) {
		const int32x4_t vfcb = vld1q_s32(fc + i);
		const int32x4_t vfca = vsubq_s32(c64, vfcb);
		const int32x4_t vr = vshrq_n_s32(vaddq_s32(vmlaq_s32(vmulq_s32(vld1q_s32(r0 + i), vfca), vld1q_s32(r1 + i), vfcb), c32), 6);
		const int32x4_t vg = vshrq_n_s32(vaddq_s32(vmlaq_s32(vmulq_s32(vld1q_s32(g0 + i), vfca), vld1q_s32(g1 + i), vfcb), c32), 6);
		const int32x4_t vb = vshrq_n_s32(vaddq_s32(vmlaq_s32(vmulq_s32(vld1q_s32(b0 + i), vfca), vld1q_s32(b1 + i), vfcb), c32), 6);
		uint32x4_t out_r, out_g, out_b;
		if (is_signed) {
			out_r = vorrq_u32(vreinterpretq_u32_s32(vminq_s32(vshrq_n_s32(vmulq_s32(vabsq_s32(vr), c31), 5), c7bff)), vandq_u32(vcltq_s32(vr, vdupq_n_s32(0)), c8000));
			out_g = vorrq_u32(vreinterpretq_u32_s32(vminq_s32(vshrq_n_s32(vmulq_s32(vabsq_s32(vg), c31), 5), c7bff)), vandq_u32(vcltq_s32(vg, vdupq_n_s32(0)), c8000));
			out_b = vorrq_u32(vreinterpretq_u32_s32(vminq_s32(vshrq_n_s32(vmulq_s32(vabsq_s32(vb), c31), 5), c7bff)), vandq_u32(vcltq_s32(vb, vdupq_n_s32(0)), c8000));
		} else {
			out_r = vshrq_n_u32(vreinterpretq_u32_s32(vmulq_s32(vr, c31)), 6);
			out_g = vshrq_n_u32(vreinterpretq_u32_s32(vmulq_s32(vg, c31)), 6);
			out_b = vshrq_n_u32(vreinterpretq_u32_s32(vmulq_s32(vb, c31)), 6);
		}
		vst1_u16(hr + i, vmovn_u32(out_r));
		vst1_u16(hg + i, vmovn_u32(out_g));
		vst1_u16(hb + i, vmovn_u32(out_b));
	}
}

#endif

static bool decode_bc6_extract_halfs(
	const uint8_t* _src, bool _signed, SimdLevel simd,
	uint16_t hr[16], uint16_t hg[16], uint16_t hb[16]) noexcept
{
	BitReader bit(_src);
	uint8_t mode = static_cast<uint8_t>(bit.read(2));

	uint16_t epR[4] = {};
	uint16_t epG[4] = {};
	uint16_t epB[4] = {};

	if (mode & 2) {
		mode = static_cast<uint8_t>(mode | (bit.read(3) << 2));
		if (0 == s_bc6hModeInfo[mode].endpointBits) {
			return false;
		}
		switch (mode) {
		case 2:
			epR[0] |= bit.read(10); epG[0] |= bit.read(10); epB[0] |= bit.read(10);
			epR[1] |= bit.read(5);  epR[0] |= bit.read(1) << 10;
			epG[2] |= bit.read(4);  epG[1] |= bit.read(4);  epG[0] |= bit.read(1) << 10;
			epB[3] |= bit.read(1);  epG[3] |= bit.read(4);  epB[1] |= bit.read(4); epB[0] |= bit.read(1) << 10;
			epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(4); epR[2] |= bit.read(5);
			epB[3] |= bit.read(1) << 2; epR[3] |= bit.read(5); epB[3] |= bit.read(1) << 3;
			break;
		case 3:
			epR[0] |= bit.read(10); epG[0] |= bit.read(10); epB[0] |= bit.read(10);
			epR[1] |= bit.read(10); epG[1] |= bit.read(10); epB[1] |= bit.read(10);
			break;
		case 6:
			epR[0] |= bit.read(10); epG[0] |= bit.read(10); epB[0] |= bit.read(10);
			epR[1] |= bit.read(4);  epR[0] |= bit.read(1) << 10; epG[3] |= bit.read(1) << 4;
			epG[2] |= bit.read(4);  epG[1] |= bit.read(5); epG[0] |= bit.read(1) << 10;
			epG[3] |= bit.read(4);  epB[1] |= bit.read(4); epB[0] |= bit.read(1) << 10;
			epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(4); epR[2] |= bit.read(4);
			epB[3] |= bit.read(1);  epB[3] |= bit.read(1) << 2; epR[3] |= bit.read(4);
			epG[2] |= bit.read(1) << 4; epB[3] |= bit.read(1) << 3;
			break;
		case 7:
			epR[0] |= bit.read(10); epG[0] |= bit.read(10); epB[0] |= bit.read(10);
			epR[1] |= bit.read(9);  epR[0] |= bit.read(1) << 10;
			epG[1] |= bit.read(9);  epG[0] |= bit.read(1) << 10;
			epB[1] |= bit.read(9);  epB[0] |= bit.read(1) << 10;
			break;
		case 10:
			epR[0] |= bit.read(10); epG[0] |= bit.read(10); epB[0] |= bit.read(10);
			epR[1] |= bit.read(4);  epR[0] |= bit.read(1) << 10; epB[2] |= bit.read(1) << 4;
			epG[2] |= bit.read(4);  epG[1] |= bit.read(4);  epG[0] |= bit.read(1) << 10;
			epB[3] |= bit.read(1);  epG[3] |= bit.read(4);  epB[1] |= bit.read(5); epB[0] |= bit.read(1) << 10;
			epB[2] |= bit.read(4);  epR[2] |= bit.read(4);  epB[3] |= bit.read(1) << 1;
			epB[3] |= bit.read(1) << 2; epR[3] |= bit.read(4); epB[3] |= bit.read(1) << 4;
			epB[3] |= bit.read(1) << 3;
			break;
		case 11:
			epR[0] |= bit.read(10); epG[0] |= bit.read(10); epB[0] |= bit.read(10);
			epR[1] |= bit.read(8);  epR[0] |= bit.read(1) << 11; epR[0] |= bit.read(1) << 10;
			epG[1] |= bit.read(8);  epG[0] |= bit.read(1) << 11; epG[0] |= bit.read(1) << 10;
			epB[1] |= bit.read(8);  epB[0] |= bit.read(1) << 11; epB[0] |= bit.read(1) << 10;
			break;
		case 14:
			epR[0] |= bit.read(9);  epB[2] |= bit.read(1) << 4;
			epG[0] |= bit.read(9);  epG[2] |= bit.read(1) << 4;
			epB[0] |= bit.read(9);  epB[3] |= bit.read(1) << 4;
			epR[1] |= bit.read(5);  epG[3] |= bit.read(1) << 4; epG[2] |= bit.read(4);
			epG[1] |= bit.read(5);  epB[3] |= bit.read(1);      epG[3] |= bit.read(4);
			epB[1] |= bit.read(5);  epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(4);
			epR[2] |= bit.read(5);  epB[3] |= bit.read(1) << 2; epR[3] |= bit.read(5);
			epB[3] |= bit.read(1) << 3;
			break;
		case 15:
			epR[0] |= bit.read(10); epG[0] |= bit.read(10); epB[0] |= bit.read(10);
			epR[1] |= bit.read(4);
			epR[0] |= bit.read(1) << 15; epR[0] |= bit.read(1) << 14; epR[0] |= bit.read(1) << 13;
			epR[0] |= bit.read(1) << 12; epR[0] |= bit.read(1) << 11; epR[0] |= bit.read(1) << 10;
			epG[1] |= bit.read(4);
			epG[0] |= bit.read(1) << 15; epG[0] |= bit.read(1) << 14; epG[0] |= bit.read(1) << 13;
			epG[0] |= bit.read(1) << 12; epG[0] |= bit.read(1) << 11; epG[0] |= bit.read(1) << 10;
			epB[1] |= bit.read(4);
			epB[0] |= bit.read(1) << 15; epB[0] |= bit.read(1) << 14; epB[0] |= bit.read(1) << 13;
			epB[0] |= bit.read(1) << 12; epB[0] |= bit.read(1) << 11; epB[0] |= bit.read(1) << 10;
			break;
		case 18:
			epR[0] |= bit.read(8);  epG[3] |= bit.read(1) << 4; epB[2] |= bit.read(1) << 4;
			epG[0] |= bit.read(8);  epB[3] |= bit.read(1) << 2; epG[2] |= bit.read(1) << 4;
			epB[0] |= bit.read(8);  epB[3] |= bit.read(1) << 3; epB[3] |= bit.read(1) << 4;
			epR[1] |= bit.read(6);  epG[2] |= bit.read(4);
			epG[1] |= bit.read(5);  epB[3] |= bit.read(1);      epG[3] |= bit.read(4);
			epB[1] |= bit.read(5);  epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(4);
			epR[2] |= bit.read(6);  epR[3] |= bit.read(6);
			break;
		case 22:
			epR[0] |= bit.read(8);  epB[3] |= bit.read(1);      epB[2] |= bit.read(1) << 4;
			epG[0] |= bit.read(8);  epG[2] |= bit.read(1) << 5; epG[2] |= bit.read(1) << 4;
			epB[0] |= bit.read(8);  epG[3] |= bit.read(1) << 5; epB[3] |= bit.read(1) << 4;
			epR[1] |= bit.read(5);  epG[3] |= bit.read(1) << 4; epG[2] |= bit.read(4);
			epG[1] |= bit.read(6);  epG[3] |= bit.read(4);
			epB[1] |= bit.read(5);  epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(4);
			epR[2] |= bit.read(5);  epB[3] |= bit.read(1) << 2; epR[3] |= bit.read(5);
			epB[3] |= bit.read(1) << 3;
			break;
		case 26:
			epR[0] |= bit.read(8);  epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(1) << 4;
			epG[0] |= bit.read(8);  epB[2] |= bit.read(1) << 5; epG[2] |= bit.read(1) << 4;
			epB[0] |= bit.read(8);  epB[3] |= bit.read(1) << 5; epB[3] |= bit.read(1) << 4;
			epR[1] |= bit.read(5);  epG[3] |= bit.read(1) << 4; epG[2] |= bit.read(4);
			epG[1] |= bit.read(5);  epB[3] |= bit.read(1);      epG[3] |= bit.read(4);
			epB[1] |= bit.read(6);  epB[2] |= bit.read(4);
			epR[2] |= bit.read(5);  epB[3] |= bit.read(1) << 2; epR[3] |= bit.read(5);
			epB[3] |= bit.read(1) << 3;
			break;
		case 30:
			epR[0] |= bit.read(6);  epG[3] |= bit.read(1) << 4; epB[3] |= bit.read(1);      epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(1) << 4;
			epG[0] |= bit.read(6);  epG[2] |= bit.read(1) << 5; epB[2] |= bit.read(1) << 5; epB[3] |= bit.read(1) << 2; epG[2] |= bit.read(1) << 4;
			epB[0] |= bit.read(6);  epG[3] |= bit.read(1) << 5; epB[3] |= bit.read(1) << 3; epB[3] |= bit.read(1) << 5; epB[3] |= bit.read(1) << 4;
			epR[1] |= bit.read(6);  epG[2] |= bit.read(4);
			epG[1] |= bit.read(6);  epG[3] |= bit.read(4);
			epB[1] |= bit.read(6);  epB[2] |= bit.read(4);
			epR[2] |= bit.read(6);  epR[3] |= bit.read(6);
			break;
		default:
			break;
		}
	} else {
		switch (mode) {
		case 0:
			epG[2] |= bit.read(1) << 4; epB[2] |= bit.read(1) << 4; epB[3] |= bit.read(1) << 4;
			epR[0] |= bit.read(10); epG[0] |= bit.read(10); epB[0] |= bit.read(10);
			epR[1] |= bit.read(5);  epG[3] |= bit.read(1) << 4; epG[2] |= bit.read(4);
			epG[1] |= bit.read(5);  epB[3] |= bit.read(1);      epG[3] |= bit.read(4);
			epB[1] |= bit.read(5);  epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(4);
			epR[2] |= bit.read(5);  epB[3] |= bit.read(1) << 2; epR[3] |= bit.read(5);
			epB[3] |= bit.read(1) << 3;
			break;
		case 1:
			epG[2] |= bit.read(1) << 5; epG[3] |= bit.read(1) << 4; epG[3] |= bit.read(1) << 5;
			epR[0] |= bit.read(7);  epB[3] |= bit.read(1);      epB[3] |= bit.read(1) << 1; epB[2] |= bit.read(1) << 4;
			epG[0] |= bit.read(7);  epB[2] |= bit.read(1) << 5; epB[3] |= bit.read(1) << 2; epG[2] |= bit.read(1) << 4;
			epB[0] |= bit.read(7);  epB[3] |= bit.read(1) << 3; epB[3] |= bit.read(1) << 5; epB[3] |= bit.read(1) << 4;
			epR[1] |= bit.read(6);  epG[2] |= bit.read(4);
			epG[1] |= bit.read(6);  epG[3] |= bit.read(4);
			epB[1] |= bit.read(6);  epB[2] |= bit.read(4);
			epR[2] |= bit.read(6);  epR[3] |= bit.read(6);
			break;
		default:
			break;
		}
	}

	const Bc6hModeInfo mi = s_bc6hModeInfo[mode];
	if (_signed) {
		epR[0] = sign_extend(epR[0], mi.endpointBits);
		epG[0] = sign_extend(epG[0], mi.endpointBits);
		epB[0] = sign_extend(epB[0], mi.endpointBits);
	}

	const uint8_t numSubsets = static_cast<uint8_t>((mi.partitionBits ? 1 : 0) + 1);
	const uint8_t numEndpoints = static_cast<uint8_t>(numSubsets * 2);

	for (uint8_t ii = 1; ii < numEndpoints; ++ii) {
		if (_signed || mi.transformed) {
			epR[ii] = sign_extend(epR[ii], mi.deltaBits[0]);
			epG[ii] = sign_extend(epG[ii], mi.deltaBits[1]);
			epB[ii] = sign_extend(epB[ii], mi.deltaBits[2]);
		}
		if (mi.transformed) {
			const uint16_t mask = static_cast<uint16_t>((1u << mi.endpointBits) - 1u);
			epR[ii] = static_cast<uint16_t>((epR[ii] + epR[0]) & mask);
			epG[ii] = static_cast<uint16_t>((epG[ii] + epG[0]) & mask);
			epB[ii] = static_cast<uint16_t>((epB[ii] + epB[0]) & mask);
			if (_signed) {
				epR[ii] = sign_extend(epR[ii], mi.endpointBits);
				epG[ii] = sign_extend(epG[ii], mi.endpointBits);
				epB[ii] = sign_extend(epB[ii], mi.endpointBits);
			}
		}
	}

	int32_t uR[4], uG[4], uB[4];
	for (uint8_t ii = 0; ii < numEndpoints; ++ii) {
		uR[ii] = unquantize_bc6(epR[ii], _signed, mi.endpointBits);
		uG[ii] = unquantize_bc6(epG[ii], _signed, mi.endpointBits);
		uB[ii] = unquantize_bc6(epB[ii], _signed, mi.endpointBits);
	}

	const uint8_t partitionSetIdx = static_cast<uint8_t>(mi.partitionBits ? bit.read(5) : 0);
	const uint8_t indexBits = mi.partitionBits ? 3 : 4;
	const uint8_t* factors = s_bptcFactors[indexBits - 2];
	const uint16_t p2Mask = s_bptcP2[partitionSetIdx];
	const uint8_t a2Idx = s_bptcA2[partitionSetIdx];

	alignas(32) int32_t vr0[16], vr1[16], vg0[16], vg1[16], vb0[16], vb1[16], vfc[16];
	if (mi.partitionBits == 0) {
		const int32_t r0v = uR[0], r1v = uR[1], g0v = uG[0], g1v = uG[1], b0v = uB[0], b1v = uB[1];
		for (int idx = 0; idx < 16; ++idx) {
			const uint8_t num = static_cast<uint8_t>(indexBits - (idx == 0));
			vr0[idx] = r0v; vr1[idx] = r1v;
			vg0[idx] = g0v; vg1[idx] = g1v;
			vb0[idx] = b0v; vb1[idx] = b1v;
			vfc[idx] = factors[bit.read(num)];
		}
	} else {
		for (int idx = 0; idx < 16; ++idx) {
			const uint8_t subsetIndex = static_cast<uint8_t>((p2Mask >> idx) & 1u);
			const uint8_t indexAnchor = subsetIndex ? a2Idx : 0;
			const uint8_t num = static_cast<uint8_t>(indexBits - (idx == indexAnchor));
			const int s = subsetIndex * 2;
			vr0[idx] = uR[s]; vr1[idx] = uR[s + 1];
			vg0[idx] = uG[s]; vg1[idx] = uG[s + 1];
			vb0[idx] = uB[s]; vb1[idx] = uB[s + 1];
			vfc[idx] = factors[bit.read(num)];
		}
	}

#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX2) {
		bc6_finish_halfs_avx2(vr0, vr1, vg0, vg1, vb0, vb1, vfc, _signed, hr, hg, hb);
		return true;
	}
	if (simd >= SimdLevel::SSE41) {
		bc6_finish_halfs_sse41(vr0, vr1, vg0, vg1, vb0, vb1, vfc, _signed, hr, hg, hb);
		return true;
	}
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON) {
		bc6_finish_halfs_neon(vr0, vr1, vg0, vg1, vb0, vb1, vfc, _signed, hr, hg, hb);
		return true;
	}
#else
	(void)simd;
#endif
	bc6_finish_halfs_scalar(vr0, vr1, vg0, vg1, vb0, vb1, vfc, _signed, hr, hg, hb);
	return true;
}

int decode_bc6(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) {
	if (data == nullptr || image == nullptr || m_width == 0 || m_height == 0)
		return 0;
	const SimdLevel simd = t2d_get_simd_level();
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	uint16_t hr[16], hg[16], hb[16];
	uint32_t buffer[16];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			const bool interior = full_row && bx < fx;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			if (!decode_bc6_extract_halfs(data, false, simd, hr, hg, hb)) {
				for (long r = 0; r < 4; r++) {
					memset(dst + r * stride, 0, 16);
				}
			} else {
				for (long r = 0; r < 4; r++) {
					const long base = r * 4;
					uint32_t* row = dst + r * stride;
					row[0] = static_cast<uint32_t>(color(half_to_u8(hr[base + 0]), half_to_u8(hg[base + 0]), half_to_u8(hb[base + 0]), 255));
					row[1] = static_cast<uint32_t>(color(half_to_u8(hr[base + 1]), half_to_u8(hg[base + 1]), half_to_u8(hb[base + 1]), 255));
					row[2] = static_cast<uint32_t>(color(half_to_u8(hr[base + 2]), half_to_u8(hg[base + 2]), half_to_u8(hb[base + 2]), 255));
					row[3] = static_cast<uint32_t>(color(half_to_u8(hr[base + 3]), half_to_u8(hg[base + 3]), half_to_u8(hb[base + 3]), 255));
				}
			}
			if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
		}
	}
	return 1;
}

int decode_bc6_float(const uint8_t* data, long w, long h, float* rgba_out, bool is_signed) {
	if (data == nullptr || rgba_out == nullptr || w <= 0 || h <= 0)
		return 0;
	const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
	const bool use_f16c = t2d_has_f16c();
#endif
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	const long row_floats = w * 4;
	uint16_t hr[16], hg[16], hb[16];
	float buffer[64];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			const bool interior = full_row && bx < fx;
			float* dst = interior ? rgba_out + (static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4)) * 4u : buffer;
			const long stride_floats = interior ? row_floats : 16;
			if (!decode_bc6_extract_halfs(data, is_signed, simd, hr, hg, hb)) {
				for (long r = 0; r < 4; r++) {
					float* row = dst + r * stride_floats;
					for (long x = 0; x < 4; x++) {
						row[x * 4 + 0] = 0.0f;
						row[x * 4 + 1] = 0.0f;
						row[x * 4 + 2] = 0.0f;
						row[x * 4 + 3] = 1.0f;
					}
				}
			} else {
#if T2D_SIMD_X86
				if (use_f16c) {
					bc6_halfs_to_rgba32f_f16c(hr, hg, hb, dst, stride_floats);
				} else
#endif
				{
					for (long r = 0; r < 4; r++) {
						const long base = r * 4;
						float* row = dst + r * stride_floats;
						for (long x = 0; x < 4; x++) {
							row[x * 4 + 0] = fp16_ieee_to_fp32_value(hr[base + x]);
							row[x * 4 + 1] = fp16_ieee_to_fp32_value(hg[base + x]);
							row[x * 4 + 2] = fp16_ieee_to_fp32_value(hb[base + x]);
							row[x * 4 + 3] = 1.0f;
						}
					}
				}
			}
			if (!interior) {
				const long x0 = bx * 4;
				const size_t copy_bytes = static_cast<size_t>(w - x0 < 4 ? w - x0 : 4) * 4u * sizeof(float);
				for (long r = 0; r < 4 && y + r < h; r++) {
					memcpy(rgba_out + (static_cast<size_t>(y + r) * static_cast<size_t>(w) + static_cast<size_t>(x0)) * 4u, buffer + r * 16, copy_bytes);
				}
			}
		}
	}
	return 1;
}

static const uint32_t s_bptcP3[] =
{
	0xaa685050, 0x6a5a5040, 0x5a5a4200, 0x5450a0a8, 0xa5a50000, 0xa0a05050, 0x5555a0a0, 0x5a5a5050,
	0xaa550000, 0xaa555500, 0xaaaa5500, 0x90909090, 0x94949494, 0xa4a4a4a4, 0xa9a59450, 0x2a0a4250,
	0xa5945040, 0x0a425054, 0xa5a5a500, 0x55a0a0a0, 0xa8a85454, 0x6a6a4040, 0xa4a45000, 0x1a1a0500,
	0x0050a4a4, 0xaaa59090, 0x14696914, 0x69691400, 0xa08585a0, 0xaa821414, 0x50a4a450, 0x6a5a0200,
	0xa9a58000, 0x5090a0a8, 0xa8a09050, 0x24242424, 0x00aa5500, 0x24924924, 0x24499224, 0x50a50a50,
	0x500aa550, 0xaaaa4444, 0x66660000, 0xa5a0a5a0, 0x50a050a0, 0x69286928, 0x44aaaa44, 0x66666600,
	0xaa444444, 0x54a854a8, 0x95809580, 0x96969600, 0xa85454a8, 0x80959580, 0xaa141414, 0x96960000,
	0xaaaa1414, 0xa05050a0, 0xa0a5a5a0, 0x96000000, 0x40804080, 0xa9a8a9a8, 0xaaaaaa44, 0x2a4a5254,
};

static const uint8_t s_bptcA3[2][64] =
{
	{
		 3,  3, 15, 15,  8,  3, 15, 15,
		 8,  8,  6,  6,  6,  5,  3,  3,
		 3,  3,  8, 15,  3,  3,  6, 10,
		 5,  8,  8,  6,  8,  5, 15, 15,
		 8, 15,  3,  5,  6, 10,  8, 15,
		15,  3, 15,  5, 15, 15, 15, 15,
		 3, 15,  5,  5,  5,  8,  5, 10,
		 5, 10,  8, 13, 15, 12,  3,  3,
	},
	{
		15,  8,  8,  3, 15, 15,  3,  8,
		15, 15, 15, 15, 15, 15, 15,  8,
		15,  8, 15,  3, 15,  8, 15,  8,
		 3, 15,  6, 10, 15, 15, 10,  8,
		15,  3, 15, 10, 10,  8,  9, 10,
		 6, 15,  8, 15,  3,  6,  6,  8,
		15,  3, 15, 15, 15, 15, 15, 15,
		15, 15, 15, 15,  3, 15, 15,  8,
	},
};

struct Bc7ModeInfo
{
	uint8_t numSubsets;
	uint8_t partitionBits;
	uint8_t rotationBits;
	uint8_t indexSelectionBits;
	uint8_t colorBits;
	uint8_t alphaBits;
	uint8_t endpointPBits;
	uint8_t sharedPBits;
	uint8_t indexBits[2];
};

static const Bc7ModeInfo s_bp7ModeInfo[] =
{
	{ 3, 4, 0, 0, 4, 0, 1, 0, { 3, 0 } },
	{ 2, 6, 0, 0, 6, 0, 0, 1, { 3, 0 } },
	{ 3, 6, 0, 0, 5, 0, 0, 0, { 2, 0 } },
	{ 2, 6, 0, 0, 7, 0, 1, 0, { 2, 0 } },
	{ 1, 0, 2, 1, 5, 6, 0, 0, { 2, 3 } },
	{ 1, 0, 2, 0, 7, 8, 0, 0, { 2, 2 } },
	{ 1, 0, 0, 0, 7, 7, 1, 0, { 4, 0 } },
	{ 2, 6, 0, 0, 5, 5, 1, 0, { 2, 0 } },
};

static inline uint8_t expand_quantized(uint8_t v, int bits) noexcept {
	v = static_cast<uint8_t>(v << (8 - bits));
	return static_cast<uint8_t>(v | static_cast<uint8_t>(v >> bits));
}

#if T2D_SIMD_X86

T2D_NOINLINE T2D_TARGET_SSE41
static void bc7_interp_pack_16_sse41(
	const uint8_t r0[16], const uint8_t r1[16],
	const uint8_t g0[16], const uint8_t g1[16],
	const uint8_t b0[16], const uint8_t b1[16],
	const uint8_t a0[16], const uint8_t a1[16],
	const uint8_t fc[16], const uint8_t fa[16],
	uint8_t rotationMode, uint32_t* dst, long stride) noexcept {
	const __m128i c64 = _mm_set1_epi16(64);
	const __m128i c32 = _mm_set1_epi16(32);
	for (int h = 0; h < 2; h++) {
		const int off = h * 8;
		const __m128i vfc = _mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(fc + off)));
		const __m128i vfci = _mm_sub_epi16(c64, vfc);
		const __m128i vfa = _mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(fa + off)));
		const __m128i vfai = _mm_sub_epi16(c64, vfa);

		__m128i rr = _mm_srli_epi16(_mm_add_epi16(_mm_add_epi16(_mm_mullo_epi16(_mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(r0 + off))), vfci), _mm_mullo_epi16(_mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(r1 + off))), vfc)), c32), 6);
		__m128i gg = _mm_srli_epi16(_mm_add_epi16(_mm_add_epi16(_mm_mullo_epi16(_mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(g0 + off))), vfci), _mm_mullo_epi16(_mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(g1 + off))), vfc)), c32), 6);
		__m128i bb = _mm_srli_epi16(_mm_add_epi16(_mm_add_epi16(_mm_mullo_epi16(_mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(b0 + off))), vfci), _mm_mullo_epi16(_mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(b1 + off))), vfc)), c32), 6);
		__m128i aa = _mm_srli_epi16(_mm_add_epi16(_mm_add_epi16(_mm_mullo_epi16(_mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(a0 + off))), vfai), _mm_mullo_epi16(_mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(a1 + off))), vfa)), c32), 6);

		switch (rotationMode) {
		case 1: std::swap(aa, rr); break;
		case 2: std::swap(aa, gg); break;
		case 3: std::swap(aa, bb); break;
		default: break;
		}

		const __m128i bg = _mm_or_si128(bb, _mm_slli_epi16(gg, 8));
		const __m128i ra = _mm_or_si128(rr, _mm_slli_epi16(aa, 8));
		_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + (h * 2) * stride), _mm_unpacklo_epi16(bg, ra));
		_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + (h * 2 + 1) * stride), _mm_unpackhi_epi16(bg, ra));
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void bc7_interp_pack_16_avx2(
	const uint8_t r0[16], const uint8_t r1[16],
	const uint8_t g0[16], const uint8_t g1[16],
	const uint8_t b0[16], const uint8_t b1[16],
	const uint8_t a0[16], const uint8_t a1[16],
	const uint8_t fc[16], const uint8_t fa[16],
	uint8_t rotationMode, uint32_t* dst, long stride) noexcept {
	const __m256i c64 = _mm256_set1_epi16(64);
	const __m256i c32 = _mm256_set1_epi16(32);
	const __m256i vfc = _mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(fc)));
	const __m256i vfci = _mm256_sub_epi16(c64, vfc);
	const __m256i vfa = _mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(fa)));
	const __m256i vfai = _mm256_sub_epi16(c64, vfa);

	__m256i rr = _mm256_srli_epi16(_mm256_add_epi16(_mm256_add_epi16(_mm256_mullo_epi16(_mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(r0))), vfci), _mm256_mullo_epi16(_mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(r1))), vfc)), c32), 6);
	__m256i gg = _mm256_srli_epi16(_mm256_add_epi16(_mm256_add_epi16(_mm256_mullo_epi16(_mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(g0))), vfci), _mm256_mullo_epi16(_mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(g1))), vfc)), c32), 6);
	__m256i bb = _mm256_srli_epi16(_mm256_add_epi16(_mm256_add_epi16(_mm256_mullo_epi16(_mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(b0))), vfci), _mm256_mullo_epi16(_mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(b1))), vfc)), c32), 6);
	__m256i aa = _mm256_srli_epi16(_mm256_add_epi16(_mm256_add_epi16(_mm256_mullo_epi16(_mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(a0))), vfai), _mm256_mullo_epi16(_mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(a1))), vfa)), c32), 6);

	switch (rotationMode) {
	case 1: std::swap(aa, rr); break;
	case 2: std::swap(aa, gg); break;
	case 3: std::swap(aa, bb); break;
	default: break;
	}

	const __m256i bg = _mm256_or_si256(bb, _mm256_slli_epi16(gg, 8));
	const __m256i ra = _mm256_or_si256(rr, _mm256_slli_epi16(aa, 8));
	const __m256i r02 = _mm256_unpacklo_epi16(bg, ra);
	const __m256i r13 = _mm256_unpackhi_epi16(bg, ra);
	_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(r02));
	_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + stride), _mm256_castsi256_si128(r13));
	_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + stride * 2), _mm256_extracti128_si256(r02, 1));
	_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + stride * 3), _mm256_extracti128_si256(r13, 1));
}

T2D_NOINLINE T2D_TARGET_SSE41
static void bc7_interp_mode6_16_sse41(
	uint8_t r0, uint8_t r1, uint8_t g0, uint8_t g1, uint8_t b0, uint8_t b1, uint8_t a0, uint8_t a1,
	const uint8_t fc[16], uint32_t* dst, long stride) noexcept {
	const __m128i c64 = _mm_set1_epi16(64);
	const __m128i c32 = _mm_set1_epi16(32);
	const __m128i vr0 = _mm_set1_epi16(r0), vr1 = _mm_set1_epi16(r1);
	const __m128i vg0 = _mm_set1_epi16(g0), vg1 = _mm_set1_epi16(g1);
	const __m128i vb0 = _mm_set1_epi16(b0), vb1 = _mm_set1_epi16(b1);
	const __m128i va0 = _mm_set1_epi16(a0), va1 = _mm_set1_epi16(a1);
	for (int h = 0; h < 2; h++) {
		const __m128i vfc = _mm_cvtepu8_epi16(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(fc + h * 8)));
		const __m128i vfci = _mm_sub_epi16(c64, vfc);
		const __m128i rr = _mm_srli_epi16(_mm_add_epi16(_mm_add_epi16(_mm_mullo_epi16(vr0, vfci), _mm_mullo_epi16(vr1, vfc)), c32), 6);
		const __m128i gg = _mm_srli_epi16(_mm_add_epi16(_mm_add_epi16(_mm_mullo_epi16(vg0, vfci), _mm_mullo_epi16(vg1, vfc)), c32), 6);
		const __m128i bb = _mm_srli_epi16(_mm_add_epi16(_mm_add_epi16(_mm_mullo_epi16(vb0, vfci), _mm_mullo_epi16(vb1, vfc)), c32), 6);
		const __m128i aa = _mm_srli_epi16(_mm_add_epi16(_mm_add_epi16(_mm_mullo_epi16(va0, vfci), _mm_mullo_epi16(va1, vfc)), c32), 6);
		const __m128i bg = _mm_or_si128(bb, _mm_slli_epi16(gg, 8));
		const __m128i ra = _mm_or_si128(rr, _mm_slli_epi16(aa, 8));
		_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + (h * 2) * stride), _mm_unpacklo_epi16(bg, ra));
		_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + (h * 2 + 1) * stride), _mm_unpackhi_epi16(bg, ra));
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void bc7_interp_mode6_16_avx2(
	uint8_t r0, uint8_t r1, uint8_t g0, uint8_t g1, uint8_t b0, uint8_t b1, uint8_t a0, uint8_t a1,
	const uint8_t fc[16], uint32_t* dst, long stride) noexcept {
	const __m256i c64 = _mm256_set1_epi16(64);
	const __m256i c32 = _mm256_set1_epi16(32);
	const __m256i vfc = _mm256_cvtepu8_epi16(_mm_load_si128(reinterpret_cast<const __m128i*>(fc)));
	const __m256i vfci = _mm256_sub_epi16(c64, vfc);
	const __m256i rr = _mm256_srli_epi16(_mm256_add_epi16(_mm256_add_epi16(_mm256_mullo_epi16(_mm256_set1_epi16(r0), vfci), _mm256_mullo_epi16(_mm256_set1_epi16(r1), vfc)), c32), 6);
	const __m256i gg = _mm256_srli_epi16(_mm256_add_epi16(_mm256_add_epi16(_mm256_mullo_epi16(_mm256_set1_epi16(g0), vfci), _mm256_mullo_epi16(_mm256_set1_epi16(g1), vfc)), c32), 6);
	const __m256i bb = _mm256_srli_epi16(_mm256_add_epi16(_mm256_add_epi16(_mm256_mullo_epi16(_mm256_set1_epi16(b0), vfci), _mm256_mullo_epi16(_mm256_set1_epi16(b1), vfc)), c32), 6);
	const __m256i aa = _mm256_srli_epi16(_mm256_add_epi16(_mm256_add_epi16(_mm256_mullo_epi16(_mm256_set1_epi16(a0), vfci), _mm256_mullo_epi16(_mm256_set1_epi16(a1), vfc)), c32), 6);
	const __m256i bg = _mm256_or_si256(bb, _mm256_slli_epi16(gg, 8));
	const __m256i ra = _mm256_or_si256(rr, _mm256_slli_epi16(aa, 8));
	const __m256i r02 = _mm256_unpacklo_epi16(bg, ra);
	const __m256i r13 = _mm256_unpackhi_epi16(bg, ra);
	_mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(r02));
	_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + stride), _mm256_castsi256_si128(r13));
	_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + stride * 2), _mm256_extracti128_si256(r02, 1));
	_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + stride * 3), _mm256_extracti128_si256(r13, 1));
}

#elif T2D_SIMD_NEON

T2D_NOINLINE
static void bc7_interp_pack_16_neon(
	const uint8_t r0[16], const uint8_t r1[16],
	const uint8_t g0[16], const uint8_t g1[16],
	const uint8_t b0[16], const uint8_t b1[16],
	const uint8_t a0[16], const uint8_t a1[16],
	const uint8_t fc[16], const uint8_t fa[16],
	uint8_t rotationMode, uint32_t* dst, long stride) noexcept {
	const uint16x8_t c64 = vdupq_n_u16(64);
	const uint16x8_t c32 = vdupq_n_u16(32);
	for (int h = 0; h < 2; h++) {
		const int off = h * 8;
		const uint16x8_t vfc = vmovl_u8(vld1_u8(fc + off));
		const uint16x8_t vfci = vsubq_u16(c64, vfc);
		const uint16x8_t vfa = vmovl_u8(vld1_u8(fa + off));
		const uint16x8_t vfai = vsubq_u16(c64, vfa);

		uint8x8_t r8 = vmovn_u16(vshrq_n_u16(vaddq_u16(vmlaq_u16(vmulq_u16(vmovl_u8(vld1_u8(r0 + off)), vfci), vmovl_u8(vld1_u8(r1 + off)), vfc), c32), 6));
		uint8x8_t g8 = vmovn_u16(vshrq_n_u16(vaddq_u16(vmlaq_u16(vmulq_u16(vmovl_u8(vld1_u8(g0 + off)), vfci), vmovl_u8(vld1_u8(g1 + off)), vfc), c32), 6));
		uint8x8_t b8 = vmovn_u16(vshrq_n_u16(vaddq_u16(vmlaq_u16(vmulq_u16(vmovl_u8(vld1_u8(b0 + off)), vfci), vmovl_u8(vld1_u8(b1 + off)), vfc), c32), 6));
		uint8x8_t a8 = vmovn_u16(vshrq_n_u16(vaddq_u16(vmlaq_u16(vmulq_u16(vmovl_u8(vld1_u8(a0 + off)), vfai), vmovl_u8(vld1_u8(a1 + off)), vfa), c32), 6));

		switch (rotationMode) {
		case 1: std::swap(a8, r8); break;
		case 2: std::swap(a8, g8); break;
		case 3: std::swap(a8, b8); break;
		default: break;
		}

		uint8x8x4_t bgra;
		bgra.val[0] = b8;
		bgra.val[1] = g8;
		bgra.val[2] = r8;
		bgra.val[3] = a8;
		uint32_t tmp[8];
		vst4_u8(reinterpret_cast<uint8_t*>(tmp), bgra);
		memcpy(dst + (h * 2) * stride, tmp, 16);
		memcpy(dst + (h * 2 + 1) * stride, tmp + 4, 16);
	}
}

T2D_NOINLINE
static void bc7_interp_mode6_16_neon(
	uint8_t r0, uint8_t r1, uint8_t g0, uint8_t g1, uint8_t b0, uint8_t b1, uint8_t a0, uint8_t a1,
	const uint8_t fc[16], uint32_t* dst, long stride) noexcept {
	const uint16x8_t c64 = vdupq_n_u16(64);
	const uint16x8_t c32 = vdupq_n_u16(32);
	const uint16x8_t vr0 = vdupq_n_u16(r0), vr1 = vdupq_n_u16(r1);
	const uint16x8_t vg0 = vdupq_n_u16(g0), vg1 = vdupq_n_u16(g1);
	const uint16x8_t vb0 = vdupq_n_u16(b0), vb1 = vdupq_n_u16(b1);
	const uint16x8_t va0 = vdupq_n_u16(a0), va1 = vdupq_n_u16(a1);
	for (int h = 0; h < 2; h++) {
		const uint16x8_t vfc = vmovl_u8(vld1_u8(fc + h * 8));
		const uint16x8_t vfci = vsubq_u16(c64, vfc);
		uint8x8x4_t bgra;
		bgra.val[0] = vmovn_u16(vshrq_n_u16(vaddq_u16(vmlaq_u16(vmulq_u16(vb0, vfci), vb1, vfc), c32), 6));
		bgra.val[1] = vmovn_u16(vshrq_n_u16(vaddq_u16(vmlaq_u16(vmulq_u16(vg0, vfci), vg1, vfc), c32), 6));
		bgra.val[2] = vmovn_u16(vshrq_n_u16(vaddq_u16(vmlaq_u16(vmulq_u16(vr0, vfci), vr1, vfc), c32), 6));
		bgra.val[3] = vmovn_u16(vshrq_n_u16(vaddq_u16(vmlaq_u16(vmulq_u16(va0, vfci), va1, vfc), c32), 6));
		uint32_t tmp[8];
		vst4_u8(reinterpret_cast<uint8_t*>(tmp), bgra);
		memcpy(dst + (h * 2) * stride, tmp, 16);
		memcpy(dst + (h * 2 + 1) * stride, tmp + 4, 16);
	}
}

#endif

static void decode_bc7_block_strided(const uint8_t* _src, uint32_t* _dst, long _stride, SimdLevel simd) noexcept
{
	const uint8_t mode = static_cast<uint8_t>(t2d_ctz32(static_cast<uint32_t>(_src[0]) | 0x100u));
	if (mode == 8) {
		for (long r = 0; r < 4; r++) {
			memset(_dst + r * _stride, 0, 16);
		}
		return;
	}

	BitReader bit(_src, static_cast<uint16_t>(mode + 1));

	const Bc7ModeInfo& mi = s_bp7ModeInfo[mode];
	const uint8_t modePBits = 0 != mi.endpointPBits ? mi.endpointPBits : mi.sharedPBits;

	const uint8_t partitionSetIdx = static_cast<uint8_t>(bit.read(mi.partitionBits));
	const uint8_t rotationMode = static_cast<uint8_t>(bit.read(mi.rotationBits));
	const uint8_t indexSelectionMode = static_cast<uint8_t>(bit.read(mi.indexSelectionBits));

	uint8_t epR[6];
	uint8_t epG[6];
	uint8_t epB[6];
	uint8_t epA[6];

	for (uint8_t ii = 0; ii < mi.numSubsets; ++ii) {
		epR[ii * 2 + 0] = static_cast<uint8_t>(bit.read(mi.colorBits) << modePBits);
		epR[ii * 2 + 1] = static_cast<uint8_t>(bit.read(mi.colorBits) << modePBits);
	}
	for (uint8_t ii = 0; ii < mi.numSubsets; ++ii) {
		epG[ii * 2 + 0] = static_cast<uint8_t>(bit.read(mi.colorBits) << modePBits);
		epG[ii * 2 + 1] = static_cast<uint8_t>(bit.read(mi.colorBits) << modePBits);
	}
	for (uint8_t ii = 0; ii < mi.numSubsets; ++ii) {
		epB[ii * 2 + 0] = static_cast<uint8_t>(bit.read(mi.colorBits) << modePBits);
		epB[ii * 2 + 1] = static_cast<uint8_t>(bit.read(mi.colorBits) << modePBits);
	}
	if (mi.alphaBits) {
		for (uint8_t ii = 0; ii < mi.numSubsets; ++ii) {
			epA[ii * 2 + 0] = static_cast<uint8_t>(bit.read(mi.alphaBits) << modePBits);
			epA[ii * 2 + 1] = static_cast<uint8_t>(bit.read(mi.alphaBits) << modePBits);
		}
	} else {
		memset(epA, 0xff, 6);
	}

	if (0 != modePBits) {
		for (uint8_t ii = 0; ii < mi.numSubsets; ++ii) {
			const uint8_t pda = static_cast<uint8_t>(bit.read(modePBits));
			const uint8_t pdb = static_cast<uint8_t>(0 == mi.sharedPBits ? bit.read(modePBits) : pda);
			epR[ii * 2 + 0] |= pda; epR[ii * 2 + 1] |= pdb;
			epG[ii * 2 + 0] |= pda; epG[ii * 2 + 1] |= pdb;
			epB[ii * 2 + 0] |= pda; epB[ii * 2 + 1] |= pdb;
			epA[ii * 2 + 0] |= pda; epA[ii * 2 + 1] |= pdb;
		}
	}

	const uint8_t colorBits = static_cast<uint8_t>(mi.colorBits + modePBits);
	for (uint8_t ii = 0; ii < mi.numSubsets; ++ii) {
		epR[ii * 2 + 0] = expand_quantized(epR[ii * 2 + 0], colorBits);
		epR[ii * 2 + 1] = expand_quantized(epR[ii * 2 + 1], colorBits);
		epG[ii * 2 + 0] = expand_quantized(epG[ii * 2 + 0], colorBits);
		epG[ii * 2 + 1] = expand_quantized(epG[ii * 2 + 1], colorBits);
		epB[ii * 2 + 0] = expand_quantized(epB[ii * 2 + 0], colorBits);
		epB[ii * 2 + 1] = expand_quantized(epB[ii * 2 + 1], colorBits);
	}
	if (mi.alphaBits) {
		const uint8_t alphaBits = static_cast<uint8_t>(mi.alphaBits + modePBits);
		for (uint8_t ii = 0; ii < mi.numSubsets; ++ii) {
			epA[ii * 2 + 0] = expand_quantized(epA[ii * 2 + 0], alphaBits);
			epA[ii * 2 + 1] = expand_quantized(epA[ii * 2 + 1], alphaBits);
		}
	}

	const bool hasIndexBits1 = 0 != mi.indexBits[1];
	const uint8_t* factors[2] = {
		s_bptcFactors[mi.indexBits[0] - 2],
		hasIndexBits1 ? s_bptcFactors[mi.indexBits[1] - 2] : s_bptcFactors[mi.indexBits[0] - 2],
	};

	uint16_t offset[2] = {
		0,
		static_cast<uint16_t>(mi.numSubsets * (16 * mi.indexBits[0] - 1)),
	};

	if (mi.numSubsets == 1 && !hasIndexBits1 && rotationMode == 0) {
		alignas(16) uint8_t vfc[16];
		const uint8_t ib0 = mi.indexBits[0];
		for (uint8_t idx = 0; idx < 16; ++idx) {
			const uint8_t num0 = static_cast<uint8_t>(ib0 - (idx == 0));
			vfc[idx] = factors[0][bit.peek(offset[0], num0)];
			offset[0] = static_cast<uint16_t>(offset[0] + num0);
		}
#if T2D_SIMD_X86
		if (simd >= SimdLevel::AVX2) {
			bc7_interp_mode6_16_avx2(epR[0], epR[1], epG[0], epG[1], epB[0], epB[1], epA[0], epA[1], vfc, _dst, _stride);
			return;
		}
		if (simd >= SimdLevel::SSE41) {
			bc7_interp_mode6_16_sse41(epR[0], epR[1], epG[0], epG[1], epB[0], epB[1], epA[0], epA[1], vfc, _dst, _stride);
			return;
		}
#elif T2D_SIMD_NEON
		if (simd == SimdLevel::NEON) {
			bc7_interp_mode6_16_neon(epR[0], epR[1], epG[0], epG[1], epB[0], epB[1], epA[0], epA[1], vfc, _dst, _stride);
			return;
		}
#else
		(void)simd;
#endif
		const uint16_t r0 = epR[0], r1 = epR[1], g0 = epG[0], g1 = epG[1];
		const uint16_t b0 = epB[0], b1 = epB[1], a0 = epA[0], a1 = epA[1];
		for (long r = 0; r < 4; r++) {
			uint32_t* row = _dst + r * _stride;
			for (long x = 0; x < 4; x++) {
				const uint16_t fcb = vfc[r * 4 + x];
				const uint16_t fca = static_cast<uint16_t>(64 - fcb);
				row[x] = static_cast<uint32_t>(color(
					static_cast<uint8_t>((r0 * fca + r1 * fcb + 32) >> 6),
					static_cast<uint8_t>((g0 * fca + g1 * fcb + 32) >> 6),
					static_cast<uint8_t>((b0 * fca + b1 * fcb + 32) >> 6),
					static_cast<uint8_t>((a0 * fca + a1 * fcb + 32) >> 6)));
			}
		}
		return;
	}

	const uint16_t p2Mask = s_bptcP2[partitionSetIdx];
	const uint8_t a2Idx = s_bptcA2[partitionSetIdx];
	const uint32_t p3Mask = s_bptcP3[partitionSetIdx];

	alignas(16) uint8_t vr0[16], vr1[16], vg0[16], vg1[16], vb0[16], vb1[16], va0[16], va1[16], vfc[16], vfa[16];
	for (uint8_t idx = 0; idx < 16; ++idx) {
		uint8_t subsetIndex = 0;
		uint8_t indexAnchor = 0;
		switch (mi.numSubsets) {
		case 2:
			subsetIndex = static_cast<uint8_t>((p2Mask >> idx) & 1u);
			indexAnchor = subsetIndex ? a2Idx : 0;
			break;
		case 3:
			subsetIndex = static_cast<uint8_t>((p3Mask >> (2 * idx)) & 3u);
			indexAnchor = subsetIndex ? s_bptcA3[subsetIndex - 1][partitionSetIdx] : 0;
			break;
		default:
			break;
		}
		const uint8_t anchor = static_cast<uint8_t>(idx == indexAnchor);
		const uint8_t num0 = static_cast<uint8_t>(mi.indexBits[0] - anchor);
		const uint8_t num1 = static_cast<uint8_t>(hasIndexBits1 ? mi.indexBits[1] - anchor : 0);
		const uint8_t idx0 = static_cast<uint8_t>(bit.peek(offset[0], num0));
		const uint8_t idx1 = hasIndexBits1 ? static_cast<uint8_t>(bit.peek(offset[1], num1)) : idx0;
		const uint8_t index[2] = { idx0, idx1 };
		offset[0] = static_cast<uint16_t>(offset[0] + num0);
		offset[1] = static_cast<uint16_t>(offset[1] + num1);

		const int s = subsetIndex * 2;
		vr0[idx] = epR[s]; vr1[idx] = epR[s + 1];
		vg0[idx] = epG[s]; vg1[idx] = epG[s + 1];
		vb0[idx] = epB[s]; vb1[idx] = epB[s + 1];
		va0[idx] = epA[s]; va1[idx] = epA[s + 1];
		vfc[idx] = factors[indexSelectionMode][index[indexSelectionMode]];
		vfa[idx] = factors[!indexSelectionMode][index[!indexSelectionMode]];
	}

#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX2) {
		bc7_interp_pack_16_avx2(vr0, vr1, vg0, vg1, vb0, vb1, va0, va1, vfc, vfa, rotationMode, _dst, _stride);
		return;
	}
	if (simd >= SimdLevel::SSE41) {
		bc7_interp_pack_16_sse41(vr0, vr1, vg0, vg1, vb0, vb1, va0, va1, vfc, vfa, rotationMode, _dst, _stride);
		return;
	}
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON) {
		bc7_interp_pack_16_neon(vr0, vr1, vg0, vg1, vb0, vb1, va0, va1, vfc, vfa, rotationMode, _dst, _stride);
		return;
	}
#else
	(void)simd;
#endif
	for (long r = 0; r < 4; r++) {
		uint32_t* row = _dst + r * _stride;
		for (long x = 0; x < 4; x++) {
			const int i = static_cast<int>(r * 4 + x);
			const uint16_t fcb = vfc[i], fca = static_cast<uint16_t>(64 - fcb);
			const uint16_t fab = vfa[i], faa = static_cast<uint16_t>(64 - fab);
			uint8_t rr = static_cast<uint8_t>((vr0[i] * fca + vr1[i] * fcb + 32) >> 6);
			uint8_t gg = static_cast<uint8_t>((vg0[i] * fca + vg1[i] * fcb + 32) >> 6);
			uint8_t bb = static_cast<uint8_t>((vb0[i] * fca + vb1[i] * fcb + 32) >> 6);
			uint8_t aa = static_cast<uint8_t>((va0[i] * faa + va1[i] * fab + 32) >> 6);
			switch (rotationMode) {
			case 1: std::swap(aa, rr); break;
			case 2: std::swap(aa, gg); break;
			case 3: std::swap(aa, bb); break;
			default: break;
			}
			row[x] = static_cast<uint32_t>(color(rr, gg, bb, aa));
		}
	}
}

int decode_bc7(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) {
	if (data == nullptr || image == nullptr || m_width == 0 || m_height == 0)
		return 0;
	const SimdLevel simd = t2d_get_simd_level();
	const long w = static_cast<long>(m_width), h = static_cast<long>(m_height);
	const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
	alignas(16) uint32_t buffer[16];
	for (long by = 0; by < ny; by++) {
		const bool full_row = by < fy;
		const long y = by * 4;
		for (long bx = 0; bx < nx; bx++, data += 16) {
			if (full_row && bx < fx) {
				decode_bc7_block_strided(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w, simd);
			} else {
				decode_bc7_block_strided(data, buffer, 4, simd);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
	return 1;
}
