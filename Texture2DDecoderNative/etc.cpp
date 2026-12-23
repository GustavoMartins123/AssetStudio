#include "etc.h"
#include <stdint.h>
#include <string.h>
#include "color.h"
#include "simd_dispatch.h"

static const uint_fast8_t WriteOrderTable[16] = {0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15};
static const uint_fast8_t WriteOrderTableRev[16] = {15, 11, 7, 3, 14, 10, 6, 2, 13, 9, 5, 1, 12, 8, 4, 0};
static const uint_fast8_t Etc1ModifierTable[8][2] = {{2, 8},   {5, 17},  {9, 29},   {13, 42},
                                              {18, 60}, {24, 80}, {33, 106}, {47, 183}};
static const uint_fast8_t Etc2aModifierTable[2][8][2] = {
  {{0, 8}, {0, 17}, {0, 29}, {0, 42}, {0, 60}, {0, 80}, {0, 106}, {0, 183}},
  {{2, 8}, {5, 17}, {9, 29}, {13, 42}, {18, 60}, {24, 80}, {33, 106}, {47, 183}}};
static const uint_fast8_t Etc1SubblockTable[2][16] = {{0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1},
                                               {0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1}};
static const uint_fast8_t Etc2DistanceTable[8] = {3, 6, 11, 16, 23, 32, 41, 64};
static const int_fast8_t Etc2AlphaModTable[16][8] = {
  {-3, -6, -9, -15, 2, 5, 8, 14}, {-3, -7, -10, -13, 2, 6, 9, 12}, {-2, -5, -8, -13, 1, 4, 7, 12},
  {-2, -4, -6, -13, 1, 3, 5, 12}, {-3, -6, -8, -12, 2, 5, 7, 11},  {-3, -7, -9, -11, 2, 6, 8, 10},
  {-4, -7, -8, -11, 3, 6, 7, 10}, {-3, -5, -8, -11, 2, 4, 7, 10},  {-2, -6, -8, -10, 1, 5, 7, 9},
  {-2, -5, -8, -10, 1, 4, 7, 9},  {-2, -4, -8, -10, 1, 3, 7, 9},   {-2, -5, -7, -10, 1, 4, 6, 9},
  {-3, -4, -7, -10, 2, 3, 6, 9},  {-1, -2, -3, -10, 0, 1, 2, 9},   {-4, -6, -8, -9, 3, 5, 7, 8},
  {-3, -5, -7, -9, 2, 4, 6, 8}};

static inline uint_fast8_t clamp(const int n) noexcept {
    return static_cast<uint_fast8_t>(n < 0 ? 0 : n > 255 ? 255 : n);
}

static inline uint_fast8_t to_u8(const int n) noexcept {
    return static_cast<uint_fast8_t>(n);
}

static inline uint32_t applicate_color(const uint_fast8_t c[3], int_fast16_t m) noexcept {
    return static_cast<uint32_t>(color(clamp(c[0] + m), clamp(c[1] + m), clamp(c[2] + m), 255));
}

static inline uint32_t applicate_color_alpha(const uint_fast8_t c[3], int_fast16_t m, int transparent) noexcept {
    return static_cast<uint32_t>(color(clamp(c[0] + m), clamp(c[1] + m), clamp(c[2] + m), transparent ? 0 : 255));
}

static inline uint32_t applicate_color_raw(const uint_fast8_t c[3]) noexcept {
    return static_cast<uint32_t>(color(c[0], c[1], c[2], 255));
}

static inline void build_etc1_subblock_palettes_scalar(const uint_fast8_t c[2][3], const uint_fast8_t code[2], uint32_t pal[2][4]) noexcept {
    for (int s = 0; s < 2; s++) {
        const int_fast16_t m0 = Etc1ModifierTable[code[s]][0];
        const int_fast16_t m1 = Etc1ModifierTable[code[s]][1];
        pal[s][0] = applicate_color(c[s], m0);
        pal[s][1] = applicate_color(c[s], m1);
        pal[s][2] = applicate_color(c[s], -m0);
        pal[s][3] = applicate_color(c[s], -m1);
    }
}

static inline void write_etc1_subblocks_strided(const uint32_t pal[2][4], const uint_fast8_t* table, uint_fast16_t j, uint_fast32_t k, uint32_t* outbuf, long stride) noexcept {
    k <<= 1;
    for (int i = 0; i < 16; i++, j >>= 1, k >>= 1) {
        const uint_fast8_t pos = WriteOrderTable[i];
        outbuf[(pos >> 2) * stride + (pos & 3)] = pal[table[i]][(k & 2) | (j & 1)];
    }
}

static inline void write_etc2_palette_strided(const uint32_t color_set[4], uint_fast16_t j, uint_fast32_t k, uint32_t* outbuf, long stride) noexcept {
    k <<= 1;
    for (int i = 0; i < 16; i++, j >>= 1, k >>= 1) {
        const uint_fast8_t pos = WriteOrderTable[i];
        outbuf[(pos >> 2) * stride + (pos & 3)] = color_set[(k & 2) | (j & 1)];
    }
}

static inline void decode_etc2_planar_scalar(const uint_fast8_t c[3][3], uint32_t* outbuf, long stride) noexcept {
    for (int y = 0; y < 4; y++) {
        uint32_t* row = outbuf + y * stride;
        for (int x = 0; x < 4; x++) {
            const uint8_t r = clamp((x * (c[1][0] - c[0][0]) + y * (c[2][0] - c[0][0]) + 4 * c[0][0] + 2) >> 2);
            const uint8_t g = clamp((x * (c[1][1] - c[0][1]) + y * (c[2][1] - c[0][1]) + 4 * c[0][1] + 2) >> 2);
            const uint8_t b = clamp((x * (c[1][2] - c[0][2]) + y * (c[2][2] - c[0][2]) + 4 * c[0][2] + 2) >> 2);
            row[x] = static_cast<uint32_t>(color(r, g, b, 255));
        }
    }
}

static inline void build_etc2a8_lut(const uint8_t* data, uint8_t alut[8]) noexcept {
    const int multiplier = data[1] >> 4;
    const int_fast8_t* table = Etc2AlphaModTable[data[1] & 0xf];
    const int base = data[0];
    for (int idx = 0; idx < 8; idx++) {
        alut[idx] = clamp(base + multiplier * table[idx]);
    }
}

static inline void build_eac_lut(const uint8_t* data, uint8_t lut[8], bool is_signed) noexcept {
    int multiplier = (data[1] >> 1) & 0x78;
    if (multiplier == 0) {
        multiplier = 1;
    }
    const int_fast8_t* table = Etc2AlphaModTable[data[1] & 0xf];
    const int base8 = is_signed ? (static_cast<int8_t>(data[0]) * 8 + 1023) : (data[0] * 8 + 4);
    for (int idx = 0; idx < 8; idx++) {
        const int val = base8 + multiplier * table[idx];
        lut[idx] = static_cast<uint8_t>(val < 0 ? 0 : val >= 2048 ? 0xff : (val >> 3));
    }
}

static inline void apply_etc2a8_scalar(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    if (data[1] & 0xf0) {
        uint8_t alut[8];
        build_etc2a8_lut(data, alut);
        uint64_t l = t2d_load_u64_be(data);
        for (int i = 0; i < 16; i++, l >>= 3) {
            const uint_fast8_t pos = WriteOrderTableRev[i];
            uint32_t* px = outbuf + (pos >> 2) * stride + (pos & 3);
#ifdef __LITTLE_ENDIAN__
            *px = (*px & 0x00FFFFFFu) | (static_cast<uint32_t>(alut[l & 7u]) << 24);
#else
            *px = (*px & 0xFFFFFF00u) | static_cast<uint32_t>(alut[l & 7u]);
#endif
        }
    } else {
        const uint32_t a0 = data[0];
        for (long y = 0; y < 4; y++) {
            uint32_t* row = outbuf + y * stride;
            for (long x = 0; x < 4; x++) {
#ifdef __LITTLE_ENDIAN__
                row[x] = (row[x] & 0x00FFFFFFu) | (a0 << 24);
#else
                row[x] = (row[x] & 0xFFFFFF00u) | a0;
#endif
            }
        }
    }
}

static inline void write_eacr_scalar(const uint8_t* data, bool is_signed, uint32_t* outbuf, long stride) noexcept {
    uint8_t lut[8];
    build_eac_lut(data, lut, is_signed);
    uint64_t l = t2d_load_u64_be(data);
    for (int i = 0; i < 16; i++, l >>= 3) {
        const uint_fast8_t pos = WriteOrderTableRev[i];
        outbuf[(pos >> 2) * stride + (pos & 3)] = static_cast<uint32_t>(color(lut[l & 7u], 0, 0, 255));
    }
}

static inline void write_eacrg_scalar(const uint8_t* data, bool is_signed, uint32_t* outbuf, long stride) noexcept {
    uint8_t rlut[8];
    uint8_t glut[8];
    build_eac_lut(data, rlut, is_signed);
    build_eac_lut(data + 8, glut, is_signed);
    uint64_t lr = t2d_load_u64_be(data);
    uint64_t lg = t2d_load_u64_be(data + 8);
    for (int i = 0; i < 16; i++, lr >>= 3, lg >>= 3) {
        const uint_fast8_t pos = WriteOrderTableRev[i];
        outbuf[(pos >> 2) * stride + (pos & 3)] = static_cast<uint32_t>(color(rlut[lr & 7u], glut[lg & 7u], 0, 255));
    }
}

static inline void decode_etc1_endpoints(const uint8_t* data, uint_fast8_t c[2][3]) noexcept {
    if (data[3] & 2) {
        c[0][0] = data[0] & 0xf8;
        c[0][1] = data[1] & 0xf8;
        c[0][2] = data[2] & 0xf8;
        c[1][0] = static_cast<uint8_t>(c[0][0] + (data[0] << 3 & 0x18) - (data[0] << 3 & 0x20));
        c[1][1] = static_cast<uint8_t>(c[0][1] + (data[1] << 3 & 0x18) - (data[1] << 3 & 0x20));
        c[1][2] = static_cast<uint8_t>(c[0][2] + (data[2] << 3 & 0x18) - (data[2] << 3 & 0x20));
        c[0][0] |= c[0][0] >> 5;
        c[0][1] |= c[0][1] >> 5;
        c[0][2] |= c[0][2] >> 5;
        c[1][0] |= c[1][0] >> 5;
        c[1][1] |= c[1][1] >> 5;
        c[1][2] |= c[1][2] >> 5;
    } else {
        c[0][0] = (data[0] & 0xf0) | (data[0] >> 4);
        c[1][0] = static_cast<uint8_t>((data[0] & 0x0f) | (data[0] << 4));
        c[0][1] = (data[1] & 0xf0) | (data[1] >> 4);
        c[1][1] = static_cast<uint8_t>((data[1] & 0x0f) | (data[1] << 4));
        c[0][2] = (data[2] & 0xf0) | (data[2] >> 4);
        c[1][2] = static_cast<uint8_t>((data[2] & 0x0f) | (data[2] << 4));
    }
}

static inline void decode_etc2_planar_endpoints(const uint8_t* data, uint_fast8_t c[3][3]) noexcept {
    c[0][0] = (data[0] << 1 & 0xfc) | (data[0] >> 5 & 3);
    c[0][1] = (data[0] << 7 & 0x80) | (data[1] & 0x7e) | (data[0] & 1);
    c[0][2] = (data[1] << 7 & 0x80) | (data[2] << 2 & 0x60) | (data[2] << 3 & 0x18) | (data[3] >> 5 & 4);
    c[0][2] |= c[0][2] >> 6;
    c[1][0] = (data[3] << 1 & 0xf8) | (data[3] << 2 & 4) | (data[3] >> 5 & 3);
    c[1][1] = (data[4] & 0xfe) | data[4] >> 7;
    c[1][2] = (data[4] << 7 & 0x80) | (data[5] >> 1 & 0x7c);
    c[1][2] |= c[1][2] >> 6;
    c[2][0] = (data[5] << 5 & 0xe0) | (data[6] >> 3 & 0x1c) | (data[5] >> 1 & 3);
    c[2][1] = (data[6] << 3 & 0xf8) | (data[7] >> 5 & 0x6) | (data[6] >> 4 & 1);
    c[2][2] = data[7] << 2 | (data[7] >> 4 & 3);
}

static inline void decode_etc2_t_palette(const uint8_t* data, uint32_t color_set[4]) noexcept {
    uint_fast8_t c[2][3];
    c[0][0] = (data[0] << 3 & 0xc0) | (data[0] << 4 & 0x30) | (data[0] >> 1 & 0xc) | (data[0] & 3);
    c[0][1] = (data[1] & 0xf0) | data[1] >> 4;
    c[0][2] = (data[1] & 0x0f) | data[1] << 4;
    c[1][0] = (data[2] & 0xf0) | data[2] >> 4;
    c[1][1] = (data[2] & 0x0f) | data[2] << 4;
    c[1][2] = (data[3] & 0xf0) | data[3] >> 4;
    const uint_fast8_t d = Etc2DistanceTable[(data[3] >> 1 & 6) | (data[3] & 1)];
    color_set[0] = applicate_color_raw(c[0]);
    color_set[1] = applicate_color(c[1], d);
    color_set[2] = applicate_color_raw(c[1]);
    color_set[3] = applicate_color(c[1], -d);
}

static inline void decode_etc2_h_palette(const uint8_t* data, uint32_t color_set[4]) noexcept {
    uint_fast8_t c[2][3];
    c[0][0] = (data[0] << 1 & 0xf0) | (data[0] >> 3 & 0xf);
    c[0][1] = (data[0] << 5 & 0xe0) | (data[1] & 0x10);
    c[0][1] |= c[0][1] >> 4;
    c[0][2] = (data[1] & 8) | (data[1] << 1 & 6) | data[2] >> 7;
    c[0][2] |= c[0][2] << 4;
    c[1][0] = (data[2] << 1 & 0xf0) | (data[2] >> 3 & 0xf);
    c[1][1] = (data[2] << 5 & 0xe0) | (data[3] >> 3 & 0x10);
    c[1][1] |= c[1][1] >> 4;
    c[1][2] = (data[3] << 1 & 0xf0) | (data[3] >> 3 & 0xf);
    uint_fast8_t d = (data[3] & 4) | (data[3] << 1 & 2);
    if (c[0][0] > c[1][0] ||
        (c[0][0] == c[1][0] && (c[0][1] > c[1][1] || (c[0][1] == c[1][1] && c[0][2] >= c[1][2])))) {
        ++d;
    }
    d = Etc2DistanceTable[d];
    color_set[0] = applicate_color(c[0], d);
    color_set[1] = applicate_color(c[0], -d);
    color_set[2] = applicate_color(c[1], d);
    color_set[3] = applicate_color(c[1], -d);
}

#if T2D_SIMD_X86

T2D_TARGET_SSE2
static inline void build_etc1_subblock_palettes_sse2(const uint_fast8_t c[2][3], const uint_fast8_t code[2], uint32_t pal[2][4]) noexcept {
    for (int s = 0; s < 2; s++) {
        const uint32_t base = static_cast<uint32_t>(color(c[s][0], c[s][1], c[s][2], 255));
        const int m0 = static_cast<int>(Etc1ModifierTable[code[s]][0]) * 0x00010101;
        const int m1 = static_cast<int>(Etc1ModifierTable[code[s]][1]) * 0x00010101;
        const __m128i vbase = _mm_set1_epi32(static_cast<int>(base));
        const __m128i vadd = _mm_setr_epi32(m0, m1, 0, 0);
        const __m128i vsub = _mm_setr_epi32(0, 0, m0, m1);
        _mm_storeu_si128(reinterpret_cast<__m128i*>(pal[s]), _mm_subs_epu8(_mm_adds_epu8(vbase, vadd), vsub));
    }
}

T2D_TARGET_SSE2
static inline void decode_etc2_planar_sse2(const uint_fast8_t c[3][3], uint32_t* outbuf, long stride) noexcept {
    const int c0r = c[0][0], c0g = c[0][1], c0b = c[0][2];
    const int dxr = c[1][0] - c0r, dxg = c[1][1] - c0g, dxb = c[1][2] - c0b;
    const int dyr = c[2][0] - c0r, dyg = c[2][1] - c0g, dyb = c[2][2] - c0b;

    const __m128i vx = _mm_setr_epi16(0, 1, 2, 3, 0, 0, 0, 0);
    const __m128i v_rx = _mm_add_epi16(_mm_mullo_epi16(vx, _mm_set1_epi16(static_cast<short>(dxr))), _mm_set1_epi16(static_cast<short>(4 * c0r + 2)));
    const __m128i v_gx = _mm_add_epi16(_mm_mullo_epi16(vx, _mm_set1_epi16(static_cast<short>(dxg))), _mm_set1_epi16(static_cast<short>(4 * c0g + 2)));
    const __m128i v_bx = _mm_add_epi16(_mm_mullo_epi16(vx, _mm_set1_epi16(static_cast<short>(dxb))), _mm_set1_epi16(static_cast<short>(4 * c0b + 2)));
    const __m128i v_ff = _mm_set1_epi16(255);

    for (long y = 0; y < 4; y++) {
        const __m128i vr = _mm_srai_epi16(_mm_add_epi16(v_rx, _mm_set1_epi16(static_cast<short>(y * dyr))), 2);
        const __m128i vg = _mm_srai_epi16(_mm_add_epi16(v_gx, _mm_set1_epi16(static_cast<short>(y * dyg))), 2);
        const __m128i vb = _mm_srai_epi16(_mm_add_epi16(v_bx, _mm_set1_epi16(static_cast<short>(y * dyb))), 2);

        const __m128i b_g = _mm_packus_epi16(vb, vg);
        const __m128i r_a = _mm_packus_epi16(vr, v_ff);
        const __m128i bg = _mm_unpacklo_epi8(b_g, _mm_srli_si128(b_g, 8));
        const __m128i ra = _mm_unpacklo_epi8(r_a, _mm_srli_si128(r_a, 8));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + y * stride), _mm_unpacklo_epi16(bg, ra));
    }
}

T2D_TARGET_AVX2
static inline void write_etc1_subblocks_avx2(const uint32_t pal[2][4], int flip, uint_fast16_t j, uint_fast32_t k, uint32_t* outbuf, long stride) noexcept {
    const __m256i pal256 = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(pal));
    const __m256i sh01 = _mm256_setr_epi32(0, 4, 8, 12, 1, 5, 9, 13);
    const __m256i sh23 = _mm256_setr_epi32(2, 6, 10, 14, 3, 7, 11, 15);
    const __m256i mask1 = _mm256_set1_epi32(1);
    const __m256i mask2 = _mm256_set1_epi32(2);
    const __m256i vj = _mm256_set1_epi32(static_cast<int>(j));
    const __m256i vk = _mm256_set1_epi32(static_cast<int>(k << 1));
    const __m256i t01 = flip ? _mm256_setzero_si256() : _mm256_setr_epi32(0, 0, 4, 4, 0, 0, 4, 4);
    const __m256i t23 = flip ? _mm256_set1_epi32(4) : _mm256_setr_epi32(0, 0, 4, 4, 0, 0, 4, 4);
    const __m256i idx01 = _mm256_or_si256(t01, _mm256_or_si256(_mm256_and_si256(_mm256_srlv_epi32(vk, sh01), mask2), _mm256_and_si256(_mm256_srlv_epi32(vj, sh01), mask1)));
    const __m256i idx23 = _mm256_or_si256(t23, _mm256_or_si256(_mm256_and_si256(_mm256_srlv_epi32(vk, sh23), mask2), _mm256_and_si256(_mm256_srlv_epi32(vj, sh23), mask1)));
    const __m256i out01 = _mm256_permutevar8x32_epi32(pal256, idx01);
    const __m256i out23 = _mm256_permutevar8x32_epi32(pal256, idx23);
    _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf), _mm256_castsi256_si128(out01));
    _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride), _mm256_extracti128_si256(out01, 1));
    _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride * 2), _mm256_castsi256_si128(out23));
    _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride * 3), _mm256_extracti128_si256(out23, 1));
}

T2D_TARGET_AVX2
static inline void write_etc2_palette_avx2(const uint32_t color_set[4], uint_fast16_t j, uint_fast32_t k, uint32_t* outbuf, long stride) noexcept {
    const __m256i pal256 = _mm256_broadcastsi128_si256(_mm_loadu_si128(reinterpret_cast<const __m128i*>(color_set)));
    const __m256i sh01 = _mm256_setr_epi32(0, 4, 8, 12, 1, 5, 9, 13);
    const __m256i sh23 = _mm256_setr_epi32(2, 6, 10, 14, 3, 7, 11, 15);
    const __m256i mask1 = _mm256_set1_epi32(1);
    const __m256i mask2 = _mm256_set1_epi32(2);
    const __m256i vj = _mm256_set1_epi32(static_cast<int>(j));
    const __m256i vk = _mm256_set1_epi32(static_cast<int>(k << 1));
    const __m256i idx01 = _mm256_or_si256(_mm256_and_si256(_mm256_srlv_epi32(vk, sh01), mask2), _mm256_and_si256(_mm256_srlv_epi32(vj, sh01), mask1));
    const __m256i idx23 = _mm256_or_si256(_mm256_and_si256(_mm256_srlv_epi32(vk, sh23), mask2), _mm256_and_si256(_mm256_srlv_epi32(vj, sh23), mask1));
    const __m256i out01 = _mm256_permutevar8x32_epi32(pal256, idx01);
    const __m256i out23 = _mm256_permutevar8x32_epi32(pal256, idx23);
    _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf), _mm256_castsi256_si128(out01));
    _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride), _mm256_extracti128_si256(out01, 1));
    _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride * 2), _mm256_castsi256_si128(out23));
    _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride * 3), _mm256_extracti128_si256(out23, 1));
}

T2D_TARGET_AVX2
static inline void apply_etc2a8_avx2(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const __m256i rgb_mask = _mm256_set1_epi32(0x00FFFFFF);
    if (data[1] & 0xf0) {
        alignas(8) uint8_t alut[8];
        build_etc2a8_lut(data, alut);
        const __m256i lut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(alut)));
        const uint64_t l = t2d_load_u64_be(data);
        const int lo = static_cast<int>(l);
        const int hi = static_cast<int>(l >> 21);
        const __m256i vsrc = _mm256_setr_epi32(hi, hi, lo, lo, hi, hi, lo, lo);
        const __m256i sh01 = _mm256_setr_epi32(24, 12, 21, 9, 21, 9, 18, 6);
        const __m256i sh23 = _mm256_setr_epi32(18, 6, 15, 3, 15, 3, 12, 0);
        const __m256i mask7 = _mm256_set1_epi32(7);
        const __m256i ai01 = _mm256_and_si256(_mm256_srlv_epi32(vsrc, sh01), mask7);
        const __m256i ai23 = _mm256_and_si256(_mm256_srlv_epi32(vsrc, sh23), mask7);
        const __m256i a01 = _mm256_slli_epi32(_mm256_shuffle_epi8(lut256, ai01), 24);
        const __m256i a23 = _mm256_slli_epi32(_mm256_shuffle_epi8(lut256, ai23), 24);
        const __m256i rgb01 = _mm256_and_si256(_mm256_inserti128_si256(_mm256_castsi128_si256(_mm_loadu_si128(reinterpret_cast<const __m128i*>(outbuf))), _mm_loadu_si128(reinterpret_cast<const __m128i*>(outbuf + stride)), 1), rgb_mask);
        const __m256i rgb23 = _mm256_and_si256(_mm256_inserti128_si256(_mm256_castsi128_si256(_mm_loadu_si128(reinterpret_cast<const __m128i*>(outbuf + stride * 2))), _mm_loadu_si128(reinterpret_cast<const __m128i*>(outbuf + stride * 3)), 1), rgb_mask);
        const __m256i out01 = _mm256_or_si256(rgb01, a01);
        const __m256i out23 = _mm256_or_si256(rgb23, a23);
        _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf), _mm256_castsi256_si128(out01));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride), _mm256_extracti128_si256(out01, 1));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride * 2), _mm256_castsi256_si128(out23));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(outbuf + stride * 3), _mm256_extracti128_si256(out23, 1));
    } else {
        const __m128i rm = _mm_set1_epi32(0x00FFFFFF);
        const __m128i a0 = _mm_set1_epi32(static_cast<int>(static_cast<uint32_t>(data[0]) << 24));
        for (long y = 0; y < 4; y++) {
            uint32_t* row = outbuf + y * stride;
            const __m128i px = _mm_or_si128(_mm_and_si128(_mm_loadu_si128(reinterpret_cast<const __m128i*>(row)), rm), a0);
            _mm_storeu_si128(reinterpret_cast<__m128i*>(row), px);
        }
    }
}

T2D_TARGET_SSE41
static inline void apply_etc2a8_sse41(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const __m128i rgb_mask = _mm_set1_epi32(0x00FFFFFF);
    if (data[1] & 0xf0) {
        alignas(8) uint8_t alut[8];
        build_etc2a8_lut(data, alut);
        const __m128i lut = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(alut));
        const uint64_t l = t2d_load_u64_be(data);
        const uint32_t lo = static_cast<uint32_t>(l);
        const uint32_t hi = static_cast<uint32_t>(l >> 21);
        for (long r = 0; r < 4; r++) {
            const __m128i ai = _mm_setr_epi32(
                static_cast<int>((hi >> (24 - 3 * r)) & 7u),
                static_cast<int>((hi >> (12 - 3 * r)) & 7u),
                static_cast<int>((lo >> (21 - 3 * r)) & 7u),
                static_cast<int>((lo >> (9 - 3 * r)) & 7u));
            const __m128i alpha = _mm_slli_epi32(_mm_shuffle_epi8(lut, ai), 24);
            uint32_t* row = outbuf + r * stride;
            const __m128i px = _mm_or_si128(_mm_and_si128(_mm_loadu_si128(reinterpret_cast<const __m128i*>(row)), rgb_mask), alpha);
            _mm_storeu_si128(reinterpret_cast<__m128i*>(row), px);
        }
    } else {
        const __m128i a0 = _mm_set1_epi32(static_cast<int>(static_cast<uint32_t>(data[0]) << 24));
        for (long r = 0; r < 4; r++) {
            uint32_t* row = outbuf + r * stride;
            const __m128i px = _mm_or_si128(_mm_and_si128(_mm_loadu_si128(reinterpret_cast<const __m128i*>(row)), rgb_mask), a0);
            _mm_storeu_si128(reinterpret_cast<__m128i*>(row), px);
        }
    }
}

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_etc1_sse2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4;
    const long ny = (h + 3) / 4;
    const long fx = w / 4;
    const long fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
            const uint_fast8_t* table = Etc1SubblockTable[data[3] & 1];
            uint_fast8_t c[2][3];
            decode_etc1_endpoints(data, c);
            alignas(16) uint32_t pal[2][4];
            build_etc1_subblock_palettes_sse2(c, code, pal);
            const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
            const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
            if (full_row && bx < fx) {
                write_etc1_subblocks_strided(pal, table, j, k, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            } else {
                write_etc1_subblocks_strided(pal, table, j, k, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_etc1_avx2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4;
    const long ny = (h + 3) / 4;
    const long fx = w / 4;
    const long fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
            uint_fast8_t c[2][3];
            decode_etc1_endpoints(data, c);
            alignas(32) uint32_t pal[2][4];
            build_etc1_subblock_palettes_sse2(c, code, pal);
            const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
            const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
            if (full_row && bx < fx) {
                write_etc1_subblocks_avx2(pal, data[3] & 1, j, k, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            } else {
                write_etc1_subblocks_avx2(pal, data[3] & 1, j, k, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_TARGET_SSE2
static inline void decode_etc2_block_sse2(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
    const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
    if (data[3] & 2) {
        const uint_fast8_t r = data[0] & 0xf8;
        const int_fast16_t dr = (data[0] << 3 & 0x18) - (data[0] << 3 & 0x20);
        const uint_fast8_t g = data[1] & 0xf8;
        const int_fast16_t dg = (data[1] << 3 & 0x18) - (data[1] << 3 & 0x20);
        const uint_fast8_t b = data[2] & 0xf8;
        const int_fast16_t db = (data[2] << 3 & 0x18) - (data[2] << 3 & 0x20);
        if (r + dr < 0 || r + dr > 255) {
            uint32_t color_set[4];
            decode_etc2_t_palette(data, color_set);
            write_etc2_palette_strided(color_set, j, k, outbuf, stride);
        } else if (g + dg < 0 || g + dg > 255) {
            uint32_t color_set[4];
            decode_etc2_h_palette(data, color_set);
            write_etc2_palette_strided(color_set, j, k, outbuf, stride);
        } else if (b + db < 0 || b + db > 255) {
            uint_fast8_t c[3][3];
            decode_etc2_planar_endpoints(data, c);
            decode_etc2_planar_sse2(c, outbuf, stride);
        } else {
            const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
            uint_fast8_t cd[2][3];
            cd[0][0] = r | r >> 5; cd[0][1] = g | g >> 5; cd[0][2] = b | b >> 5;
            cd[1][0] = static_cast<uint_fast8_t>(r + dr); cd[1][1] = static_cast<uint_fast8_t>(g + dg); cd[1][2] = static_cast<uint_fast8_t>(b + db);
            cd[1][0] |= cd[1][0] >> 5; cd[1][1] |= cd[1][1] >> 5; cd[1][2] |= cd[1][2] >> 5;
            alignas(16) uint32_t pal[2][4];
            build_etc1_subblock_palettes_sse2(cd, code, pal);
            write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, outbuf, stride);
        }
    } else {
        const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
        uint_fast8_t ci[2][3];
        decode_etc1_endpoints(data, ci);
        alignas(16) uint32_t pal[2][4];
        build_etc1_subblock_palettes_sse2(ci, code, pal);
        write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, outbuf, stride);
    }
}

T2D_TARGET_AVX2
static inline void decode_etc2_block_avx2(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
    const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
    if (data[3] & 2) {
        const uint_fast8_t r = data[0] & 0xf8;
        const int_fast16_t dr = (data[0] << 3 & 0x18) - (data[0] << 3 & 0x20);
        const uint_fast8_t g = data[1] & 0xf8;
        const int_fast16_t dg = (data[1] << 3 & 0x18) - (data[1] << 3 & 0x20);
        const uint_fast8_t b = data[2] & 0xf8;
        const int_fast16_t db = (data[2] << 3 & 0x18) - (data[2] << 3 & 0x20);
        if (r + dr < 0 || r + dr > 255) {
            alignas(16) uint32_t color_set[4];
            decode_etc2_t_palette(data, color_set);
            write_etc2_palette_avx2(color_set, j, k, outbuf, stride);
        } else if (g + dg < 0 || g + dg > 255) {
            alignas(16) uint32_t color_set[4];
            decode_etc2_h_palette(data, color_set);
            write_etc2_palette_avx2(color_set, j, k, outbuf, stride);
        } else if (b + db < 0 || b + db > 255) {
            uint_fast8_t c[3][3];
            decode_etc2_planar_endpoints(data, c);
            decode_etc2_planar_sse2(c, outbuf, stride);
        } else {
            const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
            uint_fast8_t cd[2][3];
            cd[0][0] = r | r >> 5; cd[0][1] = g | g >> 5; cd[0][2] = b | b >> 5;
            cd[1][0] = static_cast<uint_fast8_t>(r + dr); cd[1][1] = static_cast<uint_fast8_t>(g + dg); cd[1][2] = static_cast<uint_fast8_t>(b + db);
            cd[1][0] |= cd[1][0] >> 5; cd[1][1] |= cd[1][1] >> 5; cd[1][2] |= cd[1][2] >> 5;
            alignas(32) uint32_t pal[2][4];
            build_etc1_subblock_palettes_sse2(cd, code, pal);
            write_etc1_subblocks_avx2(pal, data[3] & 1, j, k, outbuf, stride);
        }
    } else {
        const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
        uint_fast8_t ci[2][3];
        decode_etc1_endpoints(data, ci);
        alignas(32) uint32_t pal[2][4];
        build_etc1_subblock_palettes_sse2(ci, code, pal);
        write_etc1_subblocks_avx2(pal, data[3] & 1, j, k, outbuf, stride);
    }
}

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_etc2_sse2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            if (full_row && bx < fx) {
                decode_etc2_block_sse2(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            } else {
                decode_etc2_block_sse2(data, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_etc2_avx2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            if (full_row && bx < fx) {
                decode_etc2_block_avx2(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            } else {
                decode_etc2_block_avx2(data, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_etc2a1_avx2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            const bool interior = full_row && bx < fx;
            uint32_t* outbuf = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
            const long stride = interior ? w : 4;
            const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
            const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
            const int obaq = (data[3] >> 1) & 1;
            const uint_fast8_t r = data[0] & 0xf8;
            const int_fast16_t dr = (data[0] << 3 & 0x18) - (data[0] << 3 & 0x20);
            const uint_fast8_t g = data[1] & 0xf8;
            const int_fast16_t dg = (data[1] << 3 & 0x18) - (data[1] << 3 & 0x20);
            const uint_fast8_t b = data[2] & 0xf8;
            const int_fast16_t db = (data[2] << 3 & 0x18) - (data[2] << 3 & 0x20);
            if (r + dr < 0 || r + dr > 255) {
                alignas(16) uint32_t color_set[4];
                decode_etc2_t_palette(data, color_set);
                if (!obaq) color_set[2] &= TRANSPARENT_MASK;
                write_etc2_palette_avx2(color_set, j, k, outbuf, stride);
            } else if (g + dg < 0 || g + dg > 255) {
                alignas(16) uint32_t color_set[4];
                decode_etc2_h_palette(data, color_set);
                if (!obaq) color_set[2] &= TRANSPARENT_MASK;
                write_etc2_palette_avx2(color_set, j, k, outbuf, stride);
            } else if (b + db < 0 || b + db > 255) {
                uint_fast8_t c[3][3];
                decode_etc2_planar_endpoints(data, c);
                decode_etc2_planar_sse2(c, outbuf, stride);
            } else {
                const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
                uint_fast8_t c[2][3];
                c[0][0] = r | r >> 5; c[0][1] = g | g >> 5; c[0][2] = b | b >> 5;
                c[1][0] = static_cast<uint_fast8_t>(r + dr); c[1][1] = static_cast<uint_fast8_t>(g + dg); c[1][2] = static_cast<uint_fast8_t>(b + db);
                c[1][0] |= c[1][0] >> 5; c[1][1] |= c[1][1] >> 5; c[1][2] |= c[1][2] >> 5;
                alignas(32) uint32_t pal[2][4];
                for (int s = 0; s < 2; s++) {
                    const int_fast16_t m0 = Etc2aModifierTable[obaq][code[s]][0];
                    const int_fast16_t m1 = Etc2aModifierTable[obaq][code[s]][1];
                    pal[s][0] = applicate_color_alpha(c[s], m0, 0);
                    pal[s][1] = applicate_color_alpha(c[s], m1, 0);
                    pal[s][2] = applicate_color_alpha(c[s], -m0, !obaq);
                    pal[s][3] = applicate_color_alpha(c[s], -m1, 0);
                }
                write_etc1_subblocks_avx2(pal, data[3] & 1, j, k, outbuf, stride);
            }
            if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
        }
    }
}

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_etc2a8_sse2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            if (full_row && bx < fx) {
                uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
                decode_etc2_block_sse2(data + 8, dst, w);
                apply_etc2a8_scalar(data, dst, w);
            } else {
                decode_etc2_block_sse2(data + 8, buffer, 4);
                apply_etc2a8_scalar(data, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_etc2a8_sse41(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            if (full_row && bx < fx) {
                uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
                decode_etc2_block_sse2(data + 8, dst, w);
                apply_etc2a8_sse41(data, dst, w);
            } else {
                decode_etc2_block_sse2(data + 8, buffer, 4);
                apply_etc2a8_sse41(data, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_etc2a8_avx2(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            if (full_row && bx < fx) {
                uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
                decode_etc2_block_avx2(data + 8, dst, w);
                apply_etc2a8_avx2(data, dst, w);
            } else {
                decode_etc2_block_avx2(data + 8, buffer, 4);
                apply_etc2a8_avx2(data, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_eacr_sse41(const uint8_t* data, long w, long h, uint32_t* image, bool is_signed) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    const __m128i mask_ff = _mm_set1_epi32(0xFF);
    const __m128i alpha_ff = _mm_set1_epi32(static_cast<int>(0xFF000000u));
    alignas(16) uint32_t buffer[16];
    alignas(8) uint8_t lut_bytes[8];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            build_eac_lut(data, lut_bytes, is_signed);
            const __m128i lut = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(lut_bytes));
            const uint64_t l = t2d_load_u64_be(data);
            const uint32_t lo = static_cast<uint32_t>(l);
            const uint32_t hi = static_cast<uint32_t>(l >> 21);
            const bool interior = full_row && bx < fx;
            uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
            const long stride = interior ? w : 4;
            for (long r = 0; r < 4; r++) {
                const __m128i ai = _mm_setr_epi32(
                    static_cast<int>((hi >> (24 - 3 * r)) & 7u),
                    static_cast<int>((hi >> (12 - 3 * r)) & 7u),
                    static_cast<int>((lo >> (21 - 3 * r)) & 7u),
                    static_cast<int>((lo >> (9 - 3 * r)) & 7u));
                const __m128i red = _mm_slli_epi32(_mm_and_si128(_mm_shuffle_epi8(lut, ai), mask_ff), 16);
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(red, alpha_ff));
            }
            if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
        }
    }
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_eacr_avx2(const uint8_t* data, long w, long h, uint32_t* image, bool is_signed) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    const __m256i sh01 = _mm256_setr_epi32(24, 12, 21, 9, 21, 9, 18, 6);
    const __m256i sh23 = _mm256_setr_epi32(18, 6, 15, 3, 15, 3, 12, 0);
    const __m256i mask7 = _mm256_set1_epi32(7);
    const __m256i mask_ff = _mm256_set1_epi32(0xFF);
    const __m256i alpha_ff = _mm256_set1_epi32(static_cast<int>(0xFF000000u));
    alignas(16) uint32_t buffer[16];
    alignas(8) uint8_t lut_bytes[8];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            build_eac_lut(data, lut_bytes, is_signed);
            const __m256i lut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(lut_bytes)));
            const uint64_t l = t2d_load_u64_be(data);
            const int lo = static_cast<int>(l);
            const int hi = static_cast<int>(l >> 21);
            const __m256i vsrc = _mm256_setr_epi32(hi, hi, lo, lo, hi, hi, lo, lo);
            const __m256i out01 = _mm256_or_si256(_mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(lut256, _mm256_and_si256(_mm256_srlv_epi32(vsrc, sh01), mask7)), mask_ff), 16), alpha_ff);
            const __m256i out23 = _mm256_or_si256(_mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(lut256, _mm256_and_si256(_mm256_srlv_epi32(vsrc, sh23), mask7)), mask_ff), 16), alpha_ff);
            if (full_row && bx < fx) {
                uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(out01));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm256_extracti128_si256(out01, 1));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm256_castsi256_si128(out23));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm256_extracti128_si256(out23, 1));
            } else {
                _mm256_storeu_si256(reinterpret_cast<__m256i*>(buffer), out01);
                _mm256_storeu_si256(reinterpret_cast<__m256i*>(buffer + 8), out23);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_NOINLINE T2D_TARGET_SSE41
static void decode_eacrg_sse41(const uint8_t* data, long w, long h, uint32_t* image, bool is_signed) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    const __m128i mask_ff = _mm_set1_epi32(0xFF);
    const __m128i alpha_ff = _mm_set1_epi32(static_cast<int>(0xFF000000u));
    alignas(16) uint32_t buffer[16];
    alignas(8) uint8_t rl[8], gl[8];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            build_eac_lut(data, rl, is_signed);
            build_eac_lut(data + 8, gl, is_signed);
            const __m128i rlut = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(rl));
            const __m128i glut = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(gl));
            const uint64_t lr = t2d_load_u64_be(data), lg = t2d_load_u64_be(data + 8);
            const uint32_t lor = static_cast<uint32_t>(lr), hir = static_cast<uint32_t>(lr >> 21);
            const uint32_t log = static_cast<uint32_t>(lg), hig = static_cast<uint32_t>(lg >> 21);
            const bool interior = full_row && bx < fx;
            uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
            const long stride = interior ? w : 4;
            for (long r = 0; r < 4; r++) {
                const __m128i ri = _mm_setr_epi32(
                    static_cast<int>((hir >> (24 - 3 * r)) & 7u), static_cast<int>((hir >> (12 - 3 * r)) & 7u),
                    static_cast<int>((lor >> (21 - 3 * r)) & 7u), static_cast<int>((lor >> (9 - 3 * r)) & 7u));
                const __m128i gi = _mm_setr_epi32(
                    static_cast<int>((hig >> (24 - 3 * r)) & 7u), static_cast<int>((hig >> (12 - 3 * r)) & 7u),
                    static_cast<int>((log >> (21 - 3 * r)) & 7u), static_cast<int>((log >> (9 - 3 * r)) & 7u));
                const __m128i red = _mm_slli_epi32(_mm_and_si128(_mm_shuffle_epi8(rlut, ri), mask_ff), 16);
                const __m128i grn = _mm_slli_epi32(_mm_and_si128(_mm_shuffle_epi8(glut, gi), mask_ff), 8);
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + r * stride), _mm_or_si128(_mm_or_si128(red, grn), alpha_ff));
            }
            if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
        }
    }
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_eacrg_avx2(const uint8_t* data, long w, long h, uint32_t* image, bool is_signed) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    const __m256i sh01 = _mm256_setr_epi32(24, 12, 21, 9, 21, 9, 18, 6);
    const __m256i sh23 = _mm256_setr_epi32(18, 6, 15, 3, 15, 3, 12, 0);
    const __m256i mask7 = _mm256_set1_epi32(7);
    const __m256i mask_ff = _mm256_set1_epi32(0xFF);
    const __m256i alpha_ff = _mm256_set1_epi32(static_cast<int>(0xFF000000u));
    alignas(16) uint32_t buffer[16];
    alignas(8) uint8_t rl[8], gl[8];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            build_eac_lut(data, rl, is_signed);
            build_eac_lut(data + 8, gl, is_signed);
            const __m256i rlut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(rl)));
            const __m256i glut256 = _mm256_broadcastsi128_si256(_mm_loadl_epi64(reinterpret_cast<const __m128i*>(gl)));
            const uint64_t lr = t2d_load_u64_be(data), lg = t2d_load_u64_be(data + 8);
            const int lor = static_cast<int>(lr), hir = static_cast<int>(lr >> 21);
            const int log = static_cast<int>(lg), hig = static_cast<int>(lg >> 21);
            const __m256i vr = _mm256_setr_epi32(hir, hir, lor, lor, hir, hir, lor, lor);
            const __m256i vg = _mm256_setr_epi32(hig, hig, log, log, hig, hig, log, log);
            const __m256i r01 = _mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(rlut256, _mm256_and_si256(_mm256_srlv_epi32(vr, sh01), mask7)), mask_ff), 16);
            const __m256i r23 = _mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(rlut256, _mm256_and_si256(_mm256_srlv_epi32(vr, sh23), mask7)), mask_ff), 16);
            const __m256i g01 = _mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(glut256, _mm256_and_si256(_mm256_srlv_epi32(vg, sh01), mask7)), mask_ff), 8);
            const __m256i g23 = _mm256_slli_epi32(_mm256_and_si256(_mm256_shuffle_epi8(glut256, _mm256_and_si256(_mm256_srlv_epi32(vg, sh23), mask7)), mask_ff), 8);
            const __m256i out01 = _mm256_or_si256(_mm256_or_si256(r01, g01), alpha_ff);
            const __m256i out23 = _mm256_or_si256(_mm256_or_si256(r23, g23), alpha_ff);
            if (full_row && bx < fx) {
                uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst), _mm256_castsi256_si128(out01));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w), _mm256_extracti128_si256(out01, 1));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 2), _mm256_castsi256_si128(out23));
                _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + w * 3), _mm256_extracti128_si256(out23, 1));
            } else {
                _mm256_storeu_si256(reinterpret_cast<__m256i*>(buffer), out01);
                _mm256_storeu_si256(reinterpret_cast<__m256i*>(buffer + 8), out23);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

#elif T2D_SIMD_NEON

static inline void build_etc1_subblock_palettes_neon(const uint_fast8_t c[2][3], const uint_fast8_t code[2], uint32_t pal[2][4]) noexcept {
    for (int s = 0; s < 2; s++) {
        const uint32_t base = static_cast<uint32_t>(color(c[s][0], c[s][1], c[s][2], 255));
        const uint32_t m0 = static_cast<uint32_t>(Etc1ModifierTable[code[s]][0]) * 0x00010101u;
        const uint32_t m1 = static_cast<uint32_t>(Etc1ModifierTable[code[s]][1]) * 0x00010101u;
        const uint32_t add_arr[4] = { m0, m1, 0u, 0u };
        const uint32_t sub_arr[4] = { 0u, 0u, m0, m1 };
        const uint8x16_t vbase = vreinterpretq_u8_u32(vdupq_n_u32(base));
        const uint8x16_t vpal = vqsubq_u8(vqaddq_u8(vbase, vreinterpretq_u8_u32(vld1q_u32(add_arr))), vreinterpretq_u8_u32(vld1q_u32(sub_arr)));
        vst1q_u32(pal[s], vreinterpretq_u32_u8(vpal));
    }
}

static inline void decode_etc2_planar_neon(const uint_fast8_t c[3][3], uint32_t* outbuf, long stride) noexcept {
    const int16_t c0r = c[0][0], c0g = c[0][1], c0b = c[0][2];
    const int16_t dxr = c[1][0] - c0r, dxg = c[1][1] - c0g, dxb = c[1][2] - c0b;
    const int16_t dyr = c[2][0] - c0r, dyg = c[2][1] - c0g, dyb = c[2][2] - c0b;
    const int16_t x_vals[8] = {0, 1, 2, 3, 0, 1, 2, 3};
    const int16_t y_vals[8] = {0, 0, 0, 0, 1, 1, 1, 1};
    const int16x8_t vx = vld1q_s16(x_vals);
    const int16x8_t vy = vld1q_s16(y_vals);
    const uint8x8_t vff = vdup_n_u8(255);
    for (int pair = 0; pair < 2; pair++) {
        const int16x8_t py = vaddq_s16(vy, vdupq_n_s16(static_cast<int16_t>(pair * 2)));
        const int16x8_t vr = vshrq_n_s16(vaddq_s16(vaddq_s16(vmulq_n_s16(vx, dxr), vmulq_n_s16(py, dyr)), vdupq_n_s16(static_cast<int16_t>(4 * c0r + 2))), 2);
        const int16x8_t vg = vshrq_n_s16(vaddq_s16(vaddq_s16(vmulq_n_s16(vx, dxg), vmulq_n_s16(py, dyg)), vdupq_n_s16(static_cast<int16_t>(4 * c0g + 2))), 2);
        const int16x8_t vb = vshrq_n_s16(vaddq_s16(vaddq_s16(vmulq_n_s16(vx, dxb), vmulq_n_s16(py, dyb)), vdupq_n_s16(static_cast<int16_t>(4 * c0b + 2))), 2);
        uint8x8x4_t bgra;
        bgra.val[0] = vqmovun_s16(vb);
        bgra.val[1] = vqmovun_s16(vg);
        bgra.val[2] = vqmovun_s16(vr);
        bgra.val[3] = vff;
        uint32_t tmp[8];
        vst4_u8(reinterpret_cast<uint8_t*>(tmp), bgra);
        memcpy(outbuf + (pair * 2) * stride, tmp, 16);
        memcpy(outbuf + (pair * 2 + 1) * stride, tmp + 4, 16);
    }
}

static inline void apply_etc2a8_neon(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const uint32x4_t rgb_mask = vdupq_n_u32(0x00FFFFFFu);
    if (data[1] & 0xf0) {
        uint8_t alut_bytes[8];
        build_etc2a8_lut(data, alut_bytes);
        const uint8x8_t alut = vld1_u8(alut_bytes);
        const uint64_t l = t2d_load_u64_be(data);
        const uint32_t lo = static_cast<uint32_t>(l);
        const uint32_t hi = static_cast<uint32_t>(l >> 21);
        for (long r = 0; r < 4; r++) {
            const uint8_t idx_bytes[8] = {
                static_cast<uint8_t>((hi >> (24 - 3 * r)) & 7u),
                static_cast<uint8_t>((hi >> (12 - 3 * r)) & 7u),
                static_cast<uint8_t>((lo >> (21 - 3 * r)) & 7u),
                static_cast<uint8_t>((lo >> (9 - 3 * r)) & 7u),
                0, 0, 0, 0
            };
            const uint8x8_t a8 = vtbl1_u8(alut, vld1_u8(idx_bytes));
            const uint32x4_t alpha = vshlq_n_u32(vmovl_u16(vget_low_u16(vmovl_u8(a8))), 24);
            uint32_t* row = outbuf + r * stride;
            vst1q_u32(row, vorrq_u32(vandq_u32(vld1q_u32(row), rgb_mask), alpha));
        }
    } else {
        const uint32x4_t a0 = vdupq_n_u32(static_cast<uint32_t>(data[0]) << 24);
        for (long r = 0; r < 4; r++) {
            uint32_t* row = outbuf + r * stride;
            vst1q_u32(row, vorrq_u32(vandq_u32(vld1q_u32(row), rgb_mask), a0));
        }
    }
}

T2D_NOINLINE
static void decode_etc1_neon(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
            uint_fast8_t c[2][3];
            decode_etc1_endpoints(data, c);
            alignas(16) uint32_t pal[2][4];
            build_etc1_subblock_palettes_neon(c, code, pal);
            const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
            const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
            if (full_row && bx < fx) {
                write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            } else {
                write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

static inline void decode_etc2_block_neon(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
    const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
    if (data[3] & 2) {
        const uint_fast8_t r = data[0] & 0xf8;
        const int_fast16_t dr = (data[0] << 3 & 0x18) - (data[0] << 3 & 0x20);
        const uint_fast8_t g = data[1] & 0xf8;
        const int_fast16_t dg = (data[1] << 3 & 0x18) - (data[1] << 3 & 0x20);
        const uint_fast8_t b = data[2] & 0xf8;
        const int_fast16_t db = (data[2] << 3 & 0x18) - (data[2] << 3 & 0x20);
        if (r + dr < 0 || r + dr > 255) {
            uint32_t color_set[4];
            decode_etc2_t_palette(data, color_set);
            write_etc2_palette_strided(color_set, j, k, outbuf, stride);
        } else if (g + dg < 0 || g + dg > 255) {
            uint32_t color_set[4];
            decode_etc2_h_palette(data, color_set);
            write_etc2_palette_strided(color_set, j, k, outbuf, stride);
        } else if (b + db < 0 || b + db > 255) {
            uint_fast8_t c[3][3];
            decode_etc2_planar_endpoints(data, c);
            decode_etc2_planar_neon(c, outbuf, stride);
        } else {
            const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
            uint_fast8_t cd[2][3];
            cd[0][0] = r | r >> 5; cd[0][1] = g | g >> 5; cd[0][2] = b | b >> 5;
            cd[1][0] = static_cast<uint_fast8_t>(r + dr); cd[1][1] = static_cast<uint_fast8_t>(g + dg); cd[1][2] = static_cast<uint_fast8_t>(b + db);
            cd[1][0] |= cd[1][0] >> 5; cd[1][1] |= cd[1][1] >> 5; cd[1][2] |= cd[1][2] >> 5;
            alignas(16) uint32_t pal[2][4];
            build_etc1_subblock_palettes_neon(cd, code, pal);
            write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, outbuf, stride);
        }
    } else {
        const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
        uint_fast8_t ci[2][3];
        decode_etc1_endpoints(data, ci);
        alignas(16) uint32_t pal[2][4];
        build_etc1_subblock_palettes_neon(ci, code, pal);
        write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, outbuf, stride);
    }
}

T2D_NOINLINE
static void decode_etc2_neon(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            if (full_row && bx < fx) decode_etc2_block_neon(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            else { decode_etc2_block_neon(data, buffer, 4); t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image); }
        }
    }
}

T2D_NOINLINE
static void decode_etc2a8_neon(const uint8_t* data, long w, long h, uint32_t* image) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    alignas(16) uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            if (full_row && bx < fx) {
                uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
                decode_etc2_block_neon(data + 8, dst, w);
                apply_etc2a8_neon(data, dst, w);
            } else {
                decode_etc2_block_neon(data + 8, buffer, 4);
                apply_etc2a8_neon(data, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
}

T2D_NOINLINE
static void decode_eacr_neon(const uint8_t* data, long w, long h, uint32_t* image, bool is_signed) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    const uint32x4_t alpha_ff = vdupq_n_u32(0xFF000000u);
    alignas(16) uint32_t buffer[16];
    uint8_t lut_bytes[8];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            build_eac_lut(data, lut_bytes, is_signed);
            const uint8x8_t lut = vld1_u8(lut_bytes);
            const uint64_t l = t2d_load_u64_be(data);
            const uint32_t lo = static_cast<uint32_t>(l), hi = static_cast<uint32_t>(l >> 21);
            const bool interior = full_row && bx < fx;
            uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
            const long stride = interior ? w : 4;
            for (long r = 0; r < 4; r++) {
                const uint8_t idx_bytes[8] = {
                    static_cast<uint8_t>((hi >> (24 - 3 * r)) & 7u), static_cast<uint8_t>((hi >> (12 - 3 * r)) & 7u),
                    static_cast<uint8_t>((lo >> (21 - 3 * r)) & 7u), static_cast<uint8_t>((lo >> (9 - 3 * r)) & 7u), 0, 0, 0, 0
                };
                const uint8x8_t v = vtbl1_u8(lut, vld1_u8(idx_bytes));
                const uint32x4_t red = vshlq_n_u32(vmovl_u16(vget_low_u16(vmovl_u8(v))), 16);
                vst1q_u32(dst + r * stride, vorrq_u32(red, alpha_ff));
            }
            if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
        }
    }
}

T2D_NOINLINE
static void decode_eacrg_neon(const uint8_t* data, long w, long h, uint32_t* image, bool is_signed) noexcept {
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    const uint32x4_t alpha_ff = vdupq_n_u32(0xFF000000u);
    alignas(16) uint32_t buffer[16];
    uint8_t rl[8], gl[8];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            build_eac_lut(data, rl, is_signed);
            build_eac_lut(data + 8, gl, is_signed);
            const uint8x8_t rlut = vld1_u8(rl), glut = vld1_u8(gl);
            const uint64_t lr = t2d_load_u64_be(data), lg = t2d_load_u64_be(data + 8);
            const uint32_t lor = static_cast<uint32_t>(lr), hir = static_cast<uint32_t>(lr >> 21);
            const uint32_t log = static_cast<uint32_t>(lg), hig = static_cast<uint32_t>(lg >> 21);
            const bool interior = full_row && bx < fx;
            uint32_t* dst = interior ? image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4) : buffer;
            const long stride = interior ? w : 4;
            for (long r = 0; r < 4; r++) {
                const uint8_t ri[8] = {
                    static_cast<uint8_t>((hir >> (24 - 3 * r)) & 7u), static_cast<uint8_t>((hir >> (12 - 3 * r)) & 7u),
                    static_cast<uint8_t>((lor >> (21 - 3 * r)) & 7u), static_cast<uint8_t>((lor >> (9 - 3 * r)) & 7u), 0, 0, 0, 0
                };
                const uint8_t gi[8] = {
                    static_cast<uint8_t>((hig >> (24 - 3 * r)) & 7u), static_cast<uint8_t>((hig >> (12 - 3 * r)) & 7u),
                    static_cast<uint8_t>((log >> (21 - 3 * r)) & 7u), static_cast<uint8_t>((log >> (9 - 3 * r)) & 7u), 0, 0, 0, 0
                };
                const uint32x4_t red = vshlq_n_u32(vmovl_u16(vget_low_u16(vmovl_u8(vtbl1_u8(rlut, vld1_u8(ri))))), 16);
                const uint32x4_t grn = vshlq_n_u32(vmovl_u16(vget_low_u16(vmovl_u8(vtbl1_u8(glut, vld1_u8(gi))))), 8);
                vst1q_u32(dst + r * stride, vorrq_u32(vorrq_u32(red, grn), alpha_ff));
            }
            if (!interior) t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
        }
    }
}

#endif

static void decode_etc1_block_scalar(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
    uint_fast8_t c[2][3];
    decode_etc1_endpoints(data, c);
    uint32_t pal[2][4];
    build_etc1_subblock_palettes_scalar(c, code, pal);
    write_etc1_subblocks_strided(
        pal, Etc1SubblockTable[data[3] & 1],
        static_cast<uint_fast16_t>((data[6] << 8) | data[7]),
        static_cast<uint_fast32_t>((data[4] << 8) | data[5]),
        outbuf, stride);
}

static void decode_etc2_block_scalar(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
    const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
    if (data[3] & 2) {
        const uint_fast8_t r = data[0] & 0xf8;
        const int_fast16_t dr = (data[0] << 3 & 0x18) - (data[0] << 3 & 0x20);
        const uint_fast8_t g = data[1] & 0xf8;
        const int_fast16_t dg = (data[1] << 3 & 0x18) - (data[1] << 3 & 0x20);
        const uint_fast8_t b = data[2] & 0xf8;
        const int_fast16_t db = (data[2] << 3 & 0x18) - (data[2] << 3 & 0x20);
        if (r + dr < 0 || r + dr > 255) {
            uint32_t color_set[4];
            decode_etc2_t_palette(data, color_set);
            write_etc2_palette_strided(color_set, j, k, outbuf, stride);
        } else if (g + dg < 0 || g + dg > 255) {
            uint32_t color_set[4];
            decode_etc2_h_palette(data, color_set);
            write_etc2_palette_strided(color_set, j, k, outbuf, stride);
        } else if (b + db < 0 || b + db > 255) {
            uint_fast8_t c[3][3];
            decode_etc2_planar_endpoints(data, c);
            decode_etc2_planar_scalar(c, outbuf, stride);
        } else {
            const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
            uint_fast8_t cd[2][3];
            cd[0][0] = r | r >> 5; cd[0][1] = g | g >> 5; cd[0][2] = b | b >> 5;
            cd[1][0] = static_cast<uint_fast8_t>(r + dr); cd[1][1] = static_cast<uint_fast8_t>(g + dg); cd[1][2] = static_cast<uint_fast8_t>(b + db);
            cd[1][0] |= cd[1][0] >> 5; cd[1][1] |= cd[1][1] >> 5; cd[1][2] |= cd[1][2] >> 5;
            uint32_t pal[2][4];
            build_etc1_subblock_palettes_scalar(cd, code, pal);
            write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, outbuf, stride);
        }
    } else {
        const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
        uint_fast8_t ci[2][3];
        decode_etc1_endpoints(data, ci);
        uint32_t pal[2][4];
        build_etc1_subblock_palettes_scalar(ci, code, pal);
        write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, outbuf, stride);
    }
}

static void decode_etc2a1_block_scalar(const uint8_t* data, uint32_t* outbuf, long stride) noexcept {
    const uint_fast16_t j = static_cast<uint_fast16_t>((data[6] << 8) | data[7]);
    const uint_fast32_t k = static_cast<uint_fast32_t>((data[4] << 8) | data[5]);
    const int obaq = (data[3] >> 1) & 1;
    const uint_fast8_t r = data[0] & 0xf8;
    const int_fast16_t dr = (data[0] << 3 & 0x18) - (data[0] << 3 & 0x20);
    const uint_fast8_t g = data[1] & 0xf8;
    const int_fast16_t dg = (data[1] << 3 & 0x18) - (data[1] << 3 & 0x20);
    const uint_fast8_t b = data[2] & 0xf8;
    const int_fast16_t db = (data[2] << 3 & 0x18) - (data[2] << 3 & 0x20);
    if (r + dr < 0 || r + dr > 255) {
        uint32_t color_set[4];
        decode_etc2_t_palette(data, color_set);
        if (!obaq) color_set[2] &= TRANSPARENT_MASK;
        write_etc2_palette_strided(color_set, j, k, outbuf, stride);
    } else if (g + dg < 0 || g + dg > 255) {
        uint32_t color_set[4];
        decode_etc2_h_palette(data, color_set);
        if (!obaq) color_set[2] &= TRANSPARENT_MASK;
        write_etc2_palette_strided(color_set, j, k, outbuf, stride);
    } else if (b + db < 0 || b + db > 255) {
        uint_fast8_t c[3][3];
        decode_etc2_planar_endpoints(data, c);
        decode_etc2_planar_scalar(c, outbuf, stride);
    } else {
        const uint_fast8_t code[2] = {to_u8(data[3] >> 5), to_u8(data[3] >> 2 & 7)};
        uint_fast8_t c[2][3];
        c[0][0] = r | r >> 5; c[0][1] = g | g >> 5; c[0][2] = b | b >> 5;
        c[1][0] = static_cast<uint_fast8_t>(r + dr); c[1][1] = static_cast<uint_fast8_t>(g + dg); c[1][2] = static_cast<uint_fast8_t>(b + db);
        c[1][0] |= c[1][0] >> 5; c[1][1] |= c[1][1] >> 5; c[1][2] |= c[1][2] >> 5;
        uint32_t pal[2][4];
        for (int s = 0; s < 2; s++) {
            const int_fast16_t m0 = Etc2aModifierTable[obaq][code[s]][0];
            const int_fast16_t m1 = Etc2aModifierTable[obaq][code[s]][1];
            pal[s][0] = applicate_color_alpha(c[s], m0, 0);
            pal[s][1] = applicate_color_alpha(c[s], m1, 0);
            pal[s][2] = applicate_color_alpha(c[s], -m0, !obaq);
            pal[s][3] = applicate_color_alpha(c[s], -m1, 0);
        }
        write_etc1_subblocks_strided(pal, Etc1SubblockTable[data[3] & 1], j, k, outbuf, stride);
    }
}

int decode_etc1(const uint8_t* data, const long w, const long h, uint32_t* image) {
    if (data == nullptr || image == nullptr || w <= 0 || h <= 0) return 0;
    const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
    if (simd >= SimdLevel::AVX2) { decode_etc1_avx2(data, w, h, image); return 1; }
    if (simd >= SimdLevel::SSE2) { decode_etc1_sse2(data, w, h, image); return 1; }
#elif T2D_SIMD_NEON
    if (simd == SimdLevel::NEON) { decode_etc1_neon(data, w, h, image); return 1; }
#else
    (void)simd;
#endif
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            if (full_row && bx < fx) decode_etc1_block_scalar(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            else { decode_etc1_block_scalar(data, buffer, 4); t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image); }
        }
    }
    return 1;
}

int decode_etc2(const uint8_t* data, const long w, const long h, uint32_t* image) {
    if (data == nullptr || image == nullptr || w <= 0 || h <= 0) return 0;
    const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
    if (simd >= SimdLevel::AVX2) { decode_etc2_avx2(data, w, h, image); return 1; }
    if (simd >= SimdLevel::SSE2) { decode_etc2_sse2(data, w, h, image); return 1; }
#elif T2D_SIMD_NEON
    if (simd == SimdLevel::NEON) { decode_etc2_neon(data, w, h, image); return 1; }
#else
    (void)simd;
#endif
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            if (full_row && bx < fx) decode_etc2_block_scalar(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            else { decode_etc2_block_scalar(data, buffer, 4); t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image); }
        }
    }
    return 1;
}

int decode_etc2a1(const uint8_t* data, const long w, const long h, uint32_t* image) {
    if (data == nullptr || image == nullptr || w <= 0 || h <= 0) return 0;
    const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
    if (simd >= SimdLevel::AVX2) { decode_etc2a1_avx2(data, w, h, image); return 1; }
#else
    (void)simd;
#endif
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            if (full_row && bx < fx) decode_etc2a1_block_scalar(data, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            else { decode_etc2a1_block_scalar(data, buffer, 4); t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image); }
        }
    }
    return 1;
}

int decode_etc2a8(const uint8_t* data, const long w, const long h, uint32_t* image) {
    if (data == nullptr || image == nullptr || w <= 0 || h <= 0) return 0;
    const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
    if (simd >= SimdLevel::AVX2) { decode_etc2a8_avx2(data, w, h, image); return 1; }
    if (simd >= SimdLevel::SSE41) { decode_etc2a8_sse41(data, w, h, image); return 1; }
    if (simd >= SimdLevel::SSE2) { decode_etc2a8_sse2(data, w, h, image); return 1; }
#elif T2D_SIMD_NEON
    if (simd == SimdLevel::NEON) { decode_etc2a8_neon(data, w, h, image); return 1; }
#else
    (void)simd;
#endif
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            if (full_row && bx < fx) {
                uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4);
                decode_etc2_block_scalar(data + 8, dst, w);
                apply_etc2a8_scalar(data, dst, w);
            } else {
                decode_etc2_block_scalar(data + 8, buffer, 4);
                apply_etc2a8_scalar(data, buffer, 4);
                t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image);
            }
        }
    }
    return 1;
}

static int decode_eacr_impl(const uint8_t* data, const long w, const long h, uint32_t* image, bool is_signed) {
    if (data == nullptr || image == nullptr || w <= 0 || h <= 0) return 0;
    const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
    if (simd >= SimdLevel::AVX2) { decode_eacr_avx2(data, w, h, image, is_signed); return 1; }
    if (simd >= SimdLevel::SSE41) { decode_eacr_sse41(data, w, h, image, is_signed); return 1; }
#elif T2D_SIMD_NEON
    if (simd == SimdLevel::NEON) { decode_eacr_neon(data, w, h, image, is_signed); return 1; }
#else
    (void)simd;
#endif
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 8) {
            if (full_row && bx < fx) write_eacr_scalar(data, is_signed, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            else { write_eacr_scalar(data, is_signed, buffer, 4); t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image); }
        }
    }
    return 1;
}

static int decode_eacrg_impl(const uint8_t* data, const long w, const long h, uint32_t* image, bool is_signed) {
    if (data == nullptr || image == nullptr || w <= 0 || h <= 0) return 0;
    const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
    if (simd >= SimdLevel::AVX2) { decode_eacrg_avx2(data, w, h, image, is_signed); return 1; }
    if (simd >= SimdLevel::SSE41) { decode_eacrg_sse41(data, w, h, image, is_signed); return 1; }
#elif T2D_SIMD_NEON
    if (simd == SimdLevel::NEON) { decode_eacrg_neon(data, w, h, image, is_signed); return 1; }
#else
    (void)simd;
#endif
    const long nx = (w + 3) / 4, ny = (h + 3) / 4, fx = w / 4, fy = h / 4;
    uint32_t buffer[16];
    for (long by = 0; by < ny; by++) {
        const bool full_row = by < fy;
        const long y = by * 4;
        for (long bx = 0; bx < nx; bx++, data += 16) {
            if (full_row && bx < fx) write_eacrg_scalar(data, is_signed, image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(bx * 4), w);
            else { write_eacrg_scalar(data, is_signed, buffer, 4); t2d_copy_block_4x4_partial(bx * 4, y, w, h, buffer, image); }
        }
    }
    return 1;
}

int decode_eacr(const uint8_t* data, const long w, const long h, uint32_t* image) {
    return decode_eacr_impl(data, w, h, image, false);
}

int decode_eacr_signed(const uint8_t* data, const long w, const long h, uint32_t* image) {
    return decode_eacr_impl(data, w, h, image, true);
}

int decode_eacrg(const uint8_t* data, const long w, const long h, uint32_t* image) {
    return decode_eacrg_impl(data, w, h, image, false);
}

int decode_eacrg_signed(const uint8_t* data, const long w, const long h, uint32_t* image) {
    return decode_eacrg_impl(data, w, h, image, true);
}
