#include "bcn.h"
#include "atc.h"
#include "color.h"
#include "simd_dispatch.h"

static inline uint8_t expand_quantized(uint8_t v, int bits) noexcept {
	v = static_cast<uint8_t>(v << (8 - bits));
	return static_cast<uint8_t>(v | (v >> bits));
}

static inline void decode_atc_colors(const uint8_t* _src, uint32_t c[4], uint8_t alpha) noexcept {
	const uint16_t c0 = t2d_load_u16_le(_src);
	const uint16_t c1 = t2d_load_u16_le(_src + 2);
	const uint8_t r1 = expand_quantized(static_cast<uint8_t>((c1 >> 11) & 0x1fu), 5);
	const uint8_t g1 = expand_quantized(static_cast<uint8_t>((c1 >> 5) & 0x3fu), 6);
	const uint8_t b1 = expand_quantized(static_cast<uint8_t>(c1 & 0x1fu), 5);

	if ((c0 & 0x8000u) == 0) {
		const uint8_t r0 = expand_quantized(static_cast<uint8_t>((c0 >> 10) & 0x1fu), 5);
		const uint8_t g0 = expand_quantized(static_cast<uint8_t>((c0 >> 5) & 0x1fu), 5);
		const uint8_t b0 = expand_quantized(static_cast<uint8_t>(c0 & 0x1fu), 5);

		c[0] = static_cast<uint32_t>(color(r0, g0, b0, alpha));
		c[1] = static_cast<uint32_t>(color(
			static_cast<uint8_t>((5u * r0 + 3u * r1) >> 3),
			static_cast<uint8_t>((5u * g0 + 3u * g1) >> 3),
			static_cast<uint8_t>((5u * b0 + 3u * b1) >> 3),
			alpha));
		c[2] = static_cast<uint32_t>(color(
			static_cast<uint8_t>((3u * r0 + 5u * r1) >> 3),
			static_cast<uint8_t>((3u * g0 + 5u * g1) >> 3),
			static_cast<uint8_t>((3u * b0 + 5u * b1) >> 3),
			alpha));
		c[3] = static_cast<uint32_t>(color(r1, g1, b1, alpha));
	} else {
		const uint8_t r0 = expand_quantized(static_cast<uint8_t>((c0 >> 10) & 0x1fu), 5);
		const uint8_t g0 = expand_quantized(static_cast<uint8_t>((c0 >> 5) & 0x1fu), 5);
		const uint8_t b0 = expand_quantized(static_cast<uint8_t>(c0 & 0x1fu), 5);
		const uint32_t r1q = static_cast<uint32_t>(r1) >> 2;
		const uint32_t g1q = static_cast<uint32_t>(g1) >> 2;
		const uint32_t b1q = static_cast<uint32_t>(b1) >> 2;

		c[0] = static_cast<uint32_t>(color(0, 0, 0, alpha));
		c[1] = static_cast<uint32_t>(color(
			r0 > r1q ? static_cast<uint8_t>(r0 - r1q) : 0,
			g0 > g1q ? static_cast<uint8_t>(g0 - g1q) : 0,
			b0 > b1q ? static_cast<uint8_t>(b0 - b1q) : 0,
			alpha));
		c[2] = static_cast<uint32_t>(color(r0, g0, b0, alpha));
		c[3] = static_cast<uint32_t>(color(r1, g1, b1, alpha));
	}
}

static inline void decode_atc_block_strided(const uint8_t* _src, uint32_t* _dst, long stride) noexcept {
	uint32_t c[4];
	decode_atc_colors(_src, c, 255);
	uint32_t sel = t2d_load_u32_le(_src + 4);
	for (long r = 0; r < 4; r++) {
		uint32_t* row = _dst + r * stride;
		row[0] = c[sel & 3u]; sel >>= 2;
		row[1] = c[sel & 3u]; sel >>= 2;
		row[2] = c[sel & 3u]; sel >>= 2;
		row[3] = c[sel & 3u]; sel >>= 2;
	}
}

static inline void decode_atc_rgba8_block_strided(const uint8_t* _src, uint32_t* _dst, long stride) noexcept {
	uint32_t c[4];
	uint8_t a[8];
	decode_atc_colors(_src + 8, c, 0);
	t2d_build_bc3_alpha_lut(_src, a);
	uint32_t sel = t2d_load_u32_le(_src + 12);
	uint64_t ad = t2d_load_u64_le(_src) >> 16;
	for (long r = 0; r < 4; r++) {
		uint32_t* row = _dst + r * stride;
		for (long x = 0; x < 4; x++, sel >>= 2, ad >>= 3) {
			const uint32_t a8 = a[ad & 7u];
#ifdef __LITTLE_ENDIAN__
			row[x] = c[sel & 3u] | (a8 << 24);
#else
			row[x] = c[sel & 3u] | a8;
#endif
		}
	}
}

#if T2D_SIMD_X86

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_atc_rgb4_sse2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m128i k1 = _mm_set1_epi32(1);
	const __m128i k2 = _mm_set1_epi32(2);
	alignas(16) uint32_t buffer[16];
	uint32_t c[4];

	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 8) {
			decode_atc_colors(data, c, 255);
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
					static_cast<int>(sel & 3u),
					static_cast<int>((sel >> 2) & 3u),
					static_cast<int>((sel >> 4) & 3u),
					static_cast<int>((sel >> 6) & 3u));
				const __m128i m0 = _mm_cmpeq_epi32(_mm_and_si128(idx, k1), k1);
				const __m128i m1 = _mm_cmpeq_epi32(_mm_and_si128(idx, k2), k2);
				const __m128i lo = _mm_or_si128(_mm_and_si128(m0, p1), _mm_andnot_si128(m0, p0));
				const __m128i hi = _mm_or_si128(_mm_and_si128(m0, p3), _mm_andnot_si128(m0, p2));
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(_mm_and_si128(m1, hi), _mm_andnot_si128(m1, lo)));
			}
			if (!interior) {
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_atc_rgb4_sse41(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m128i mult = _mm_setr_epi32(1 << 6, 1 << 4, 1 << 2, 1);
	const __m128i mask_c = _mm_set1_epi32(0x0C);
	const __m128i rep_byte = _mm_set1_epi32(0x01010101);
	const __m128i byte_offs = _mm_set1_epi32(0x03020100);
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];

	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 8) {
			decode_atc_colors(data, c, 255);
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
			if (!interior) {
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_atc_rgb4_avx2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m256i shifts01 = _mm256_setr_epi32(0, 2, 4, 6, 8, 10, 12, 14);
	const __m256i shifts23 = _mm256_setr_epi32(16, 18, 20, 22, 24, 26, 28, 30);
	const __m256i mask3 = _mm256_set1_epi32(3);
	alignas(32) uint32_t buffer[16];
	alignas(16) uint32_t c[4];

	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 8) {
			decode_atc_colors(data, c, 255);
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

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_atc_rgba8_sse2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m128i k1 = _mm_set1_epi32(1);
	const __m128i k2 = _mm_set1_epi32(2);
	alignas(16) uint32_t buffer[16];
	uint32_t c[4];
	uint8_t a[8];

	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 16) {
			decode_atc_colors(data + 8, c, 0);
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
					static_cast<int>(sel & 3u),
					static_cast<int>((sel >> 2) & 3u),
					static_cast<int>((sel >> 4) & 3u),
					static_cast<int>((sel >> 6) & 3u));
				const __m128i m0 = _mm_cmpeq_epi32(_mm_and_si128(idx, k1), k1);
				const __m128i m1 = _mm_cmpeq_epi32(_mm_and_si128(idx, k2), k2);
				const __m128i lo = _mm_or_si128(_mm_and_si128(m0, p1), _mm_andnot_si128(m0, p0));
				const __m128i hi = _mm_or_si128(_mm_and_si128(m0, p3), _mm_andnot_si128(m0, p2));
				const __m128i col = _mm_or_si128(_mm_and_si128(m1, hi), _mm_andnot_si128(m1, lo));
				const uint32_t a12 = static_cast<uint32_t>(ad & 0xFFFu);
				const __m128i alpha = _mm_slli_epi32(_mm_setr_epi32(
					a[a12 & 7u],
					a[(a12 >> 3) & 7u],
					a[(a12 >> 6) & 7u],
					a[(a12 >> 9) & 7u]), 24);
				_mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(col, alpha));
			}
			if (!interior) {
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_atc_rgba8_sse41(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m128i mult_c = _mm_setr_epi32(1 << 6, 1 << 4, 1 << 2, 1);
	const __m128i mask_c = _mm_set1_epi32(0x0C);
	const __m128i rep_byte = _mm_set1_epi32(0x01010101);
	const __m128i byte_offs = _mm_set1_epi32(0x03020100);
	const __m128i mult_a = _mm_setr_epi32(1 << 9, 1 << 6, 1 << 3, 1);
	const __m128i mask7 = _mm_set1_epi32(7);
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	alignas(8) uint8_t a[8];

	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 16) {
			decode_atc_colors(data + 8, c, 0);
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
			if (!interior) {
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_atc_rgba8_avx2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	const __m256i shifts01 = _mm256_setr_epi32(0, 2, 4, 6, 8, 10, 12, 14);
	const __m256i shifts23 = _mm256_setr_epi32(16, 18, 20, 22, 24, 26, 28, 30);
	const __m256i mask3 = _mm256_set1_epi32(3);
	const __m256i shifts3 = _mm256_setr_epi32(0, 3, 6, 9, 12, 15, 18, 21);
	const __m256i mask7 = _mm256_set1_epi32(7);
	alignas(32) uint32_t buffer[16];
	alignas(16) uint32_t c[4];
	alignas(8) uint8_t a[8];

	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 16) {
			decode_atc_colors(data + 8, c, 0);
			t2d_build_bc3_alpha_lut(data, a);
			const __m256i pal256 = _mm256_broadcastsi128_si256(_mm_load_si128(reinterpret_cast<const __m128i*>(c)));
			const __m256i alut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(a)));
			const __m256i vd = _mm256_set1_epi32(static_cast<int>(t2d_load_u32_le(data + 12)));
			const __m256i col01 = _mm256_permutevar8x32_epi32(pal256, _mm256_and_si256(_mm256_srlv_epi32(vd, shifts01), mask3));
			const __m256i col23 = _mm256_permutevar8x32_epi32(pal256, _mm256_and_si256(_mm256_srlv_epi32(vd, shifts23), mask3));
			const uint64_t idx48 = t2d_load_u64_le(data) >> 16;
			const __m256i ai01 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>(idx48 & 0xFFFFFFu)), shifts3), mask7);
			const __m256i ai23 = _mm256_and_si256(_mm256_srlv_epi32(_mm256_set1_epi32(static_cast<int>((idx48 >> 24) & 0xFFFFFFu)), shifts3), mask7);
			const __m256i alpha01 = _mm256_slli_epi32(_mm256_shuffle_epi8(alut256, ai01), 24);
			const __m256i alpha23 = _mm256_slli_epi32(_mm256_shuffle_epi8(alut256, ai23), 24);
			const __m256i out01 = _mm256_or_si256(col01, alpha01);
			const __m256i out23 = _mm256_or_si256(col23, alpha23);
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

#elif T2D_SIMD_NEON

T2D_NOINLINE
static void decode_atc_rgb4_neon(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	static constexpr int32_t shifts[4] = { 0, -2, -4, -6 };
	const int32x4_t vshifts = vld1q_s32(shifts);
	const uint32x4_t mask_c = vdupq_n_u32(0x0Cu);
	const uint32x4_t rep_byte = vdupq_n_u32(0x01010101u);
	const uint32x4_t byte_offs = vdupq_n_u32(0x03020100u);
	alignas(16) uint32_t buffer[16];
	alignas(16) uint32_t c[4];

	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 8) {
			decode_atc_colors(data, c, 255);
			const uint8x16_t pal = vld1q_u8(reinterpret_cast<const uint8_t*>(c));
			uint32_t sel = t2d_load_u32_le(data + 4);
			const bool interior = full_row && bx < full_x;
			uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
			const long stride = interior ? w : 4;
			for (long r = 0; r < 4; r++, sel >>= 8) {
				const uint32x4_t idx4 = vandq_u32(vshlq_u32(vshlq_n_u32(vdupq_n_u32(sel), 2), vshifts), mask_c);
				const uint8x16_t shuf = vaddq_u8(vreinterpretq_u8_u32(vmulq_u32(idx4, rep_byte)), vreinterpretq_u8_u32(byte_offs));
				vst1q_u32(dst + r * stride, vreinterpretq_u32_u8(vqtbl1q_u8(pal, shuf)));
			}
			if (!interior) {
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

T2D_NOINLINE
static void decode_atc_rgba8_neon(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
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

	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 16) {
			decode_atc_colors(data + 8, c, 0);
			t2d_build_bc3_alpha_lut(data, a);
			const uint8x16_t pal = vld1q_u8(reinterpret_cast<const uint8_t*>(c));
			const uint8x8_t alut = vld1_u8(a);
			uint32_t sel = t2d_load_u32_le(data + 12);
			uint64_t ad = t2d_load_u64_le(data) >> 16;
			const bool interior = full_row && bx < full_x;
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
			if (!interior) {
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
}

#endif

int decode_atc_rgb4(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) {
	if (data == nullptr || image == nullptr || m_width == 0 || m_height == 0) {
		return 0;
	}
	const long w = static_cast<long>(m_width);
	const long h = static_cast<long>(m_height);
	const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX2) {
		decode_atc_rgb4_avx2(data, w, h, image);
		return 1;
	}
	if (simd >= SimdLevel::SSE41) {
		decode_atc_rgb4_sse41(data, w, h, image);
		return 1;
	}
	if (simd >= SimdLevel::SSE2) {
		decode_atc_rgb4_sse2(data, w, h, image);
		return 1;
	}
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON) {
		decode_atc_rgb4_neon(data, w, h, image);
		return 1;
	}
#else
	(void)simd;
#endif
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	uint32_t buffer[16];
	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 8) {
			if (full_row && bx < full_x) {
				decode_atc_block_strided(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
			} else {
				decode_atc_block_strided(data, buffer, 4);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
	return 1;
}

int decode_atc_rgba8(const uint8_t* data, uint32_t m_width, uint32_t m_height, uint32_t* image) {
	if (data == nullptr || image == nullptr || m_width == 0 || m_height == 0) {
		return 0;
	}
	const long w = static_cast<long>(m_width);
	const long h = static_cast<long>(m_height);
	const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
	if (simd >= SimdLevel::AVX2) {
		decode_atc_rgba8_avx2(data, w, h, image);
		return 1;
	}
	if (simd >= SimdLevel::SSE41) {
		decode_atc_rgba8_sse41(data, w, h, image);
		return 1;
	}
	if (simd >= SimdLevel::SSE2) {
		decode_atc_rgba8_sse2(data, w, h, image);
		return 1;
	}
#elif T2D_SIMD_NEON
	if (simd == SimdLevel::NEON) {
		decode_atc_rgba8_neon(data, w, h, image);
		return 1;
	}
#else
	(void)simd;
#endif
	const long blocks_x = (w + 3) / 4;
	const long blocks_y = (h + 3) / 4;
	const long full_x = w / 4;
	const long full_y = h / 4;
	uint32_t buffer[16];
	for (long by = 0; by < blocks_y; by++) {
		const bool full_row = by < full_y;
		const long y = by * 4;
		for (long bx = 0; bx < blocks_x; bx++, data += 16) {
			if (full_row && bx < full_x) {
				decode_atc_rgba8_block_strided(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
			} else {
				decode_atc_rgba8_block_strided(data, buffer, 4);
				t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
			}
		}
	}
	return 1;
}