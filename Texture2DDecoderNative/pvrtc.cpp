#include "pvrtc.h"
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "color.h"
#include "endianness.h"
#include "simd_dispatch.h"

static const int8_t PVRTC1_STANDARD_WEIGHT[4] = {0, 3, 5, 8};
static const int8_t PVRTC1_PUNCHTHROUGH_WEIGHT[4] = {0, 4, 4, 8};

static void build_morton_tables(long num_blocks_x, long num_blocks_y, size_t* mx, size_t* my) noexcept {
    const long min_dim = num_blocks_x <= num_blocks_y ? num_blocks_x : num_blocks_y;
    long shift = 0;
    for (long mask = 1; mask < min_dim; mask <<= 1, shift++) {
    }
    for (long x = 0; x < num_blocks_x; x++) {
        size_t off = 0;
        long s = 0;
        for (long mask = 1; mask < min_dim; mask <<= 1, s++) {
            off |= static_cast<size_t>((x & mask) << 1) << s;
        }
        off |= static_cast<size_t>(x >> shift) << (shift * 2);
        mx[x] = off;
    }
    for (long y = 0; y < num_blocks_y; y++) {
        size_t off = 0;
        long s = 0;
        for (long mask = 1; mask < min_dim; mask <<= 1, s++) {
            off |= static_cast<size_t>(y & mask) << s;
        }
        off |= static_cast<size_t>(y >> shift) << (shift * 2);
        my[y] = off;
    }
}

static inline void get_texel_colors(const uint8_t *data, PVRTCTexelInfo *info) noexcept {
    const uint16_t ca = t2d_load_u16_le(data + 4);
    const uint16_t cb = t2d_load_u16_le(data + 6);
    if (ca & 0x8000u) {
        info->a.r = static_cast<uint8_t>((ca >> 10) & 0x1fu);
        info->a.g = static_cast<uint8_t>((ca >> 5) & 0x1fu);
        info->a.b = static_cast<uint8_t>((ca & 0x1eu) | ((ca >> 4) & 1u));
        info->a.a = 0xfu;
    } else {
        info->a.r = static_cast<uint8_t>(((ca >> 7) & 0x1eu) | ((ca >> 11) & 1u));
        info->a.g = static_cast<uint8_t>(((ca >> 3) & 0x1eu) | ((ca >> 7) & 1u));
        info->a.b = static_cast<uint8_t>(((ca << 1) & 0x1cu) | ((ca >> 2) & 3u));
        info->a.a = static_cast<uint8_t>((ca >> 11) & 0xeu);
    }
    if (cb & 0x8000u) {
        info->b.r = static_cast<uint8_t>((cb >> 10) & 0x1fu);
        info->b.g = static_cast<uint8_t>((cb >> 5) & 0x1fu);
        info->b.b = static_cast<uint8_t>(cb & 0x1fu);
        info->b.a = 0xfu;
    } else {
        info->b.r = static_cast<uint8_t>(((cb >> 7) & 0x1eu) | ((cb >> 11) & 1u));
        info->b.g = static_cast<uint8_t>(((cb >> 3) & 0x1eu) | ((cb >> 7) & 1u));
        info->b.b = static_cast<uint8_t>(((cb << 1) & 0x1eu) | ((cb >> 3) & 1u));
        info->b.a = static_cast<uint8_t>((cb >> 11) & 0xeu);
    }
}

static inline void get_texel_weights_4bpp(const uint8_t *data, PVRTCTexelInfo *info) noexcept {
    info->punch_through_flag = 0;

    const int mod_mode = data[4] & 1;
    uint32_t mod_bits = t2d_load_u32_le(data);

    if (mod_mode) {
        for (int i = 0; i < 16; i++, mod_bits >>= 2) {
            const uint32_t sel = mod_bits & 3u;
            info->weight[i] = PVRTC1_PUNCHTHROUGH_WEIGHT[sel];
            if (sel == 2u) {
                info->punch_through_flag |= (1u << i);
            }
        }
    } else {
        for (int i = 0; i < 16; i++, mod_bits >>= 2) {
            info->weight[i] = PVRTC1_STANDARD_WEIGHT[mod_bits & 3u];
        }
    }
}

static inline void get_texel_weights_2bpp(const uint8_t *data, PVRTCTexelInfo *info) noexcept {
    info->punch_through_flag = 0;

    const int mod_mode = data[4] & 1;
    uint32_t mod_bits = t2d_load_u32_le(data);

    if (mod_mode) {
        const int8_t fillflag = static_cast<int8_t>((data[0] & 1) ? ((data[2] & 0x10) ? -1 : -2) : -3);
        for (int y = 0, i = 1; y < 4; (++y & 1) ? --i : ++i) {
            for (int x = 0; x < 4; x++, i += 2) {
                info->weight[i] = fillflag;
            }
        }
        for (int y = 0, i = 0; y < 4; (++y & 1) ? ++i : --i) {
            for (int x = 0; x < 4; x++, i += 2, mod_bits >>= 2) {
                info->weight[i] = PVRTC1_STANDARD_WEIGHT[mod_bits & 3u];
            }
        }
        info->weight[0] = static_cast<int8_t>((info->weight[0] + 3) & 8);
        if (data[0] & 1) {
            info->weight[20] = static_cast<int8_t>((info->weight[20] + 3) & 8);
        }
    } else {
        for (int i = 0; i < 32; i++, mod_bits >>= 1) {
            info->weight[i] = (mod_bits & 1u) ? 8 : 0;
        }
    }
}

static void load_pvrtc_row(
    const uint8_t *data,
    long num_blocks_x,
    const size_t *mx,
    size_t row_my,
    int is2bpp,
    PVRTCTexelInfo *dst_row) noexcept {
    if (is2bpp) {
        for (long bx = 0; bx < num_blocks_x; bx++) {
            const uint8_t *d = data + (mx[bx] | row_my) * 8u;
            get_texel_colors(d, &dst_row[bx]);
            get_texel_weights_2bpp(d, &dst_row[bx]);
        }
    } else {
        for (long bx = 0; bx < num_blocks_x; bx++) {
            const uint8_t *d = data + (mx[bx] | row_my) * 8u;
            get_texel_colors(d, &dst_row[bx]);
            get_texel_weights_4bpp(d, &dst_row[bx]);
        }
    }
}

static inline int resolve_weight_2bpp(const PVRTCTexelInfo *const info[9], int x, int y, int i) noexcept {
    static const int POSYA[4][2] = {{1, 24}, {4, -8}, {4, -8}, {4, -8}};
    static const int POSYB[4][2] = {{4, 8}, {4, 8}, {4, 8}, {7, -24}};
    static const int POSXL[8][2] = {{3, 7}, {4, -1}, {4, -1}, {4, -1}, {4, -1}, {4, -1}, {4, -1}, {4, -1}};
    static const int POSXR[8][2] = {{4, 1}, {4, 1}, {4, 1}, {4, 1}, {4, 1}, {4, 1}, {4, 1}, {5, -7}};
    const int w = info[4]->weight[i];
    if (w >= 0) {
        return w;
    }
    if (w == -1) {
        return (info[POSYA[y][0]]->weight[i + POSYA[y][1]] + info[POSYB[y][0]]->weight[i + POSYB[y][1]] + 1) >> 1;
    }
    if (w == -2) {
        return (info[POSXL[x][0]]->weight[i + POSXL[x][1]] + info[POSXR[x][0]]->weight[i + POSXR[x][1]] + 1) >> 1;
    }
    return (info[POSYA[y][0]]->weight[i + POSYA[y][1]] + info[POSYB[y][0]]->weight[i + POSYB[y][1]]
            + info[POSXL[x][0]]->weight[i + POSXL[x][1]] + info[POSXR[x][0]]->weight[i + POSXR[x][1]] + 2) >> 2;
}

static inline void gather_neighbors(
    const PVRTCTexelInfo *const row_prev,
    const PVRTCTexelInfo *const row_cur,
    const PVRTCTexelInfo *const row_next,
    long bx,
    long num_blocks_x,
    const PVRTCTexelInfo *local_info[9]) noexcept {
    const long x0 = bx == 0 ? num_blocks_x - 1 : bx - 1;
    const long x1 = bx;
    const long x2 = bx == num_blocks_x - 1 ? 0 : bx + 1;
    local_info[0] = &row_prev[x0];
    local_info[1] = &row_prev[x1];
    local_info[2] = &row_prev[x2];
    local_info[3] = &row_cur[x0];
    local_info[4] = &row_cur[x1];
    local_info[5] = &row_cur[x2];
    local_info[6] = &row_next[x0];
    local_info[7] = &row_next[x1];
    local_info[8] = &row_next[x2];
}

static void applicate_color_4bpp_scalar(const PVRTCTexelInfo *const info[9], uint32_t *dst, long stride) noexcept {
    static const int INTERP_WEIGHT[4][3] = {{2, 2, 0}, {1, 3, 0}, {0, 4, 0}, {0, 3, 1}};
    const PVRTCTexelInfo *self_info = info[4];
    uint32_t punch_through_flag = self_info->punch_through_flag;

    for (int y = 0, i = 0; y < 4; y++) {
        const int iy0 = INTERP_WEIGHT[y][0];
        const int iy1 = INTERP_WEIGHT[y][1];
        const int iy2 = INTERP_WEIGHT[y][2];
        int ca_col[3][4], cb_col[3][4];
        for (int c = 0; c < 3; c++) {
            const PVRTCTexelInfo *n0 = info[c];
            const PVRTCTexelInfo *n1 = info[3 + c];
            const PVRTCTexelInfo *n2 = info[6 + c];
            ca_col[c][0] = n0->a.r * iy0 + n1->a.r * iy1 + n2->a.r * iy2;
            ca_col[c][1] = n0->a.g * iy0 + n1->a.g * iy1 + n2->a.g * iy2;
            ca_col[c][2] = n0->a.b * iy0 + n1->a.b * iy1 + n2->a.b * iy2;
            ca_col[c][3] = n0->a.a * iy0 + n1->a.a * iy1 + n2->a.a * iy2;
            cb_col[c][0] = n0->b.r * iy0 + n1->b.r * iy1 + n2->b.r * iy2;
            cb_col[c][1] = n0->b.g * iy0 + n1->b.g * iy1 + n2->b.g * iy2;
            cb_col[c][2] = n0->b.b * iy0 + n1->b.b * iy1 + n2->b.b * iy2;
            cb_col[c][3] = n0->b.a * iy0 + n1->b.a * iy1 + n2->b.a * iy2;
        }
        uint32_t *out_row = dst + y * stride;
        for (int x = 0; x < 4; x++, i++, punch_through_flag >>= 1) {
            const int ix0 = INTERP_WEIGHT[x][0];
            const int ix1 = INTERP_WEIGHT[x][1];
            const int ix2 = INTERP_WEIGHT[x][2];
            int ar = ca_col[0][0] * ix0 + ca_col[1][0] * ix1 + ca_col[2][0] * ix2;
            int ag = ca_col[0][1] * ix0 + ca_col[1][1] * ix1 + ca_col[2][1] * ix2;
            int ab = ca_col[0][2] * ix0 + ca_col[1][2] * ix1 + ca_col[2][2] * ix2;
            int aa = ca_col[0][3] * ix0 + ca_col[1][3] * ix1 + ca_col[2][3] * ix2;
            int br = cb_col[0][0] * ix0 + cb_col[1][0] * ix1 + cb_col[2][0] * ix2;
            int bg = cb_col[0][1] * ix0 + cb_col[1][1] * ix1 + cb_col[2][1] * ix2;
            int bb = cb_col[0][2] * ix0 + cb_col[1][2] * ix1 + cb_col[2][2] * ix2;
            int ba = cb_col[0][3] * ix0 + cb_col[1][3] * ix1 + cb_col[2][3] * ix2;

            ar = (ar >> 1) + (ar >> 6);
            ag = (ag >> 1) + (ag >> 6);
            ab = (ab >> 1) + (ab >> 6);
            aa = aa + (aa >> 4);
            br = (br >> 1) + (br >> 6);
            bg = (bg >> 1) + (bg >> 6);
            bb = (bb >> 1) + (bb >> 6);
            ba = ba + (ba >> 4);

            const int w = self_info->weight[i];
            const int iw = 8 - w;
            const uint8_t r = static_cast<uint8_t>((ar * iw + br * w) >> 3);
            const uint8_t g = static_cast<uint8_t>((ag * iw + bg * w) >> 3);
            const uint8_t b = static_cast<uint8_t>((ab * iw + bb * w) >> 3);
            const uint8_t a = (punch_through_flag & 1u) ? 0 : static_cast<uint8_t>((aa * iw + ba * w) >> 3);
            out_row[x] = static_cast<uint32_t>(color(r, g, b, a));
        }
    }
}

static void applicate_color_2bpp_scalar(const PVRTCTexelInfo *const info[9], uint32_t *dst, long stride) noexcept {
    static const int INTERP_WEIGHT_X[8][3] = {{4, 4, 0}, {3, 5, 0}, {2, 6, 0}, {1, 7, 0},
                                              {0, 8, 0}, {0, 7, 1}, {0, 6, 2}, {0, 5, 3}};
    static const int INTERP_WEIGHT_Y[4][3] = {{2, 2, 0}, {1, 3, 0}, {0, 4, 0}, {0, 3, 1}};
    const PVRTCTexelInfo *self_info = info[4];
    uint32_t punch_through_flag = self_info->punch_through_flag;

    for (int y = 0, i = 0; y < 4; y++) {
        const int iy0 = INTERP_WEIGHT_Y[y][0];
        const int iy1 = INTERP_WEIGHT_Y[y][1];
        const int iy2 = INTERP_WEIGHT_Y[y][2];
        int ca_col[3][4], cb_col[3][4];
        for (int c = 0; c < 3; c++) {
            const PVRTCTexelInfo *n0 = info[c];
            const PVRTCTexelInfo *n1 = info[3 + c];
            const PVRTCTexelInfo *n2 = info[6 + c];
            ca_col[c][0] = n0->a.r * iy0 + n1->a.r * iy1 + n2->a.r * iy2;
            ca_col[c][1] = n0->a.g * iy0 + n1->a.g * iy1 + n2->a.g * iy2;
            ca_col[c][2] = n0->a.b * iy0 + n1->a.b * iy1 + n2->a.b * iy2;
            ca_col[c][3] = n0->a.a * iy0 + n1->a.a * iy1 + n2->a.a * iy2;
            cb_col[c][0] = n0->b.r * iy0 + n1->b.r * iy1 + n2->b.r * iy2;
            cb_col[c][1] = n0->b.g * iy0 + n1->b.g * iy1 + n2->b.g * iy2;
            cb_col[c][2] = n0->b.b * iy0 + n1->b.b * iy1 + n2->b.b * iy2;
            cb_col[c][3] = n0->b.a * iy0 + n1->b.a * iy1 + n2->b.a * iy2;
        }
        uint32_t *out_row = dst + y * stride;
        for (int x = 0; x < 8; x++, i++, punch_through_flag >>= 1) {
            const int ix0 = INTERP_WEIGHT_X[x][0];
            const int ix1 = INTERP_WEIGHT_X[x][1];
            const int ix2 = INTERP_WEIGHT_X[x][2];
            int ar = ca_col[0][0] * ix0 + ca_col[1][0] * ix1 + ca_col[2][0] * ix2;
            int ag = ca_col[0][1] * ix0 + ca_col[1][1] * ix1 + ca_col[2][1] * ix2;
            int ab = ca_col[0][2] * ix0 + ca_col[1][2] * ix1 + ca_col[2][2] * ix2;
            int aa = ca_col[0][3] * ix0 + ca_col[1][3] * ix1 + ca_col[2][3] * ix2;
            int br = cb_col[0][0] * ix0 + cb_col[1][0] * ix1 + cb_col[2][0] * ix2;
            int bg = cb_col[0][1] * ix0 + cb_col[1][1] * ix1 + cb_col[2][1] * ix2;
            int bb = cb_col[0][2] * ix0 + cb_col[1][2] * ix1 + cb_col[2][2] * ix2;
            int ba = cb_col[0][3] * ix0 + cb_col[1][3] * ix1 + cb_col[2][3] * ix2;

            ar = (ar >> 2) + (ar >> 7);
            ag = (ag >> 2) + (ag >> 7);
            ab = (ab >> 2) + (ab >> 7);
            aa = (aa >> 1) + (aa >> 5);
            br = (br >> 2) + (br >> 7);
            bg = (bg >> 2) + (bg >> 7);
            bb = (bb >> 2) + (bb >> 7);
            ba = (ba >> 1) + (ba >> 5);

            const int w = resolve_weight_2bpp(info, x, y, i);
            const int iw = 8 - w;
            const uint8_t r = static_cast<uint8_t>((ar * iw + br * w) >> 3);
            const uint8_t g = static_cast<uint8_t>((ag * iw + bg * w) >> 3);
            const uint8_t b = static_cast<uint8_t>((ab * iw + bb * w) >> 3);
            const uint8_t a = (punch_through_flag & 1u) ? 0 : static_cast<uint8_t>((aa * iw + ba * w) >> 3);
            out_row[x] = static_cast<uint32_t>(color(r, g, b, a));
        }
    }
}

#if T2D_SIMD_X86

T2D_TARGET_SSE2
static inline __m128i pvrtc_pack_ab_sse2(const PVRTCTexelInfo *info) noexcept {
    return _mm_setr_epi16(
        info->a.b, info->a.g, info->a.r, info->a.a,
        info->b.b, info->b.g, info->b.r, info->b.a);
}

T2D_NOINLINE T2D_TARGET_SSE2
static void decode_pvrtc_sse2(
    const uint8_t *data, long w, long h, uint32_t *image, int is2bpp,
    const size_t *mx, const size_t *my,
    PVRTCTexelInfo *row0, PVRTCTexelInfo *r0, PVRTCTexelInfo *r1, PVRTCTexelInfo *r2) noexcept {
    static const int16_t INTERP_WX_4[4][3] = {{2, 2, 0}, {1, 3, 0}, {0, 4, 0}, {0, 3, 1}};
    static const int16_t INTERP_WX_2[8][3] = {{4, 4, 0}, {3, 5, 0}, {2, 6, 0}, {1, 7, 0},
                                              {0, 8, 0}, {0, 7, 1}, {0, 6, 2}, {0, 5, 3}};
    static const int16_t INTERP_WY[4][3] = {{2, 2, 0}, {1, 3, 0}, {0, 4, 0}, {0, 3, 1}};

    const long bw = is2bpp ? 8 : 4;
    const long nx = is2bpp ? (w + 7) / 8 : (w + 3) / 4;
    const long ny = (h + 3) / 4;
    const long full_x = w / bw;
    const long full_y = h / 4;
    const __m128i alpha_lane_mask = _mm_setr_epi16(0, 0, 0, -1, 0, 0, 0, -1);
    const PVRTCTexelInfo *local_info[9];
    uint32_t buffer[32];

    load_pvrtc_row(data, nx, mx, my[0], is2bpp, row0);
    if (ny >= 2) load_pvrtc_row(data, nx, mx, my[ny - 1], is2bpp, r0);
    if (ny >= 3) load_pvrtc_row(data, nx, mx, my[1], is2bpp, r1);

    PVRTCTexelInfo *prev = row0;
    PVRTCTexelInfo *cur = row0;
    PVRTCTexelInfo *next = row0;
    PVRTCTexelInfo *spare = r0;

    for (long by = 0; by < ny; by++) {
        if (ny == 1) {
            prev = cur = next = row0;
        } else if (ny == 2) {
            if (by == 0) { prev = r0; cur = row0; next = r0; }
            else         { prev = row0; cur = r0; next = row0; }
        } else if (by == 0) {
            prev = r0; cur = row0; next = r1;
        } else if (by == ny - 1) {
            next = row0;
        } else if (ny > 3) {
            load_pvrtc_row(data, nx, mx, my[by + 1], is2bpp, next);
        }

        const bool full_row = by < full_y;
        const long y0 = by * 4;

        for (long bx = 0; bx < nx; bx++) {
            gather_neighbors(prev, cur, next, bx, nx, local_info);
            __m128i nb[9];
            for (int k = 0; k < 9; k++) nb[k] = pvrtc_pack_ab_sse2(local_info[k]);

            const bool interior = full_row && bx < full_x;
            uint32_t *dst = interior ? image + static_cast<size_t>(y0) * static_cast<size_t>(w) + static_cast<size_t>(bx * bw) : buffer;
            const long stride = interior ? w : bw;
            const PVRTCTexelInfo *self_info = local_info[4];
            uint32_t pt = self_info->punch_through_flag;

            for (int y = 0, i = 0; y < 4; y++) {
                const __m128i iy0 = _mm_set1_epi16(INTERP_WY[y][0]);
                const __m128i iy1 = _mm_set1_epi16(INTERP_WY[y][1]);
                const __m128i iy2 = _mm_set1_epi16(INTERP_WY[y][2]);
                __m128i col[3];
                for (int c = 0; c < 3; c++) {
                    col[c] = _mm_add_epi16(
                        _mm_add_epi16(_mm_mullo_epi16(nb[c], iy0), _mm_mullo_epi16(nb[3 + c], iy1)),
                        _mm_mullo_epi16(nb[6 + c], iy2));
                }
                uint32_t *out_row = dst + y * stride;
                for (int x = 0; x < bw; x++, i++, pt >>= 1) {
                    const int16_t *wx = is2bpp ? INTERP_WX_2[x] : INTERP_WX_4[x];
                    const __m128i sum = _mm_add_epi16(
                        _mm_add_epi16(_mm_mullo_epi16(col[0], _mm_set1_epi16(wx[0])), _mm_mullo_epi16(col[1], _mm_set1_epi16(wx[1]))),
                        _mm_mullo_epi16(col[2], _mm_set1_epi16(wx[2])));
                    __m128i rgb, alp;
                    if (is2bpp) {
                        rgb = _mm_add_epi16(_mm_srli_epi16(sum, 2), _mm_srli_epi16(sum, 7));
                        alp = _mm_add_epi16(_mm_srli_epi16(sum, 1), _mm_srli_epi16(sum, 5));
                    } else {
                        rgb = _mm_add_epi16(_mm_srli_epi16(sum, 1), _mm_srli_epi16(sum, 6));
                        alp = _mm_add_epi16(sum, _mm_srli_epi16(sum, 4));
                    }
                    const __m128i clr = _mm_or_si128(_mm_andnot_si128(alpha_lane_mask, rgb), _mm_and_si128(alpha_lane_mask, alp));
                    const __m128i cb = _mm_srli_si128(clr, 8);
                    const int wt = is2bpp ? resolve_weight_2bpp(local_info, x, y, i) : self_info->weight[i];
                    const __m128i mix = _mm_srli_epi16(
                        _mm_add_epi16(_mm_mullo_epi16(clr, _mm_set1_epi16(static_cast<int16_t>(8 - wt))),
                                      _mm_mullo_epi16(cb, _mm_set1_epi16(static_cast<int16_t>(wt)))),
                        3);
                    uint32_t px = static_cast<uint32_t>(_mm_cvtsi128_si32(_mm_packus_epi16(mix, mix)));
                    if (pt & 1u) px &= 0x00FFFFFFu;
                    out_row[x] = px;
                }
            }
            if (!interior) {
                copy_block_buffer(bx, by, w, h, bw, 4, buffer, image);
            }
        }

        if (ny == 3) {
            if (by == 0) { prev = row0; cur = r1; next = r0; }
            else if (by == 1) { prev = r1; cur = r0; }
        } else if (ny >= 4) {
            if (by == 0) {
                prev = row0; cur = r1; next = r2; spare = r0;
            } else if (by == 1) {
                prev = cur; cur = next; next = spare;
            } else if (by < ny - 2) {
                PVRTCTexelInfo *tmp = prev;
                prev = cur; cur = next; next = tmp;
            } else if (by == ny - 2) {
                prev = cur; cur = next;
            }
        }
    }
}

T2D_NOINLINE T2D_TARGET_AVX2
static void decode_pvrtc_avx2(
    const uint8_t *data, long w, long h, uint32_t *image, int is2bpp,
    const size_t *mx, const size_t *my,
    PVRTCTexelInfo *row0, PVRTCTexelInfo *r0, PVRTCTexelInfo *r1, PVRTCTexelInfo *r2) noexcept {
    static const int16_t INTERP_WX_4[4][3] = {{2, 2, 0}, {1, 3, 0}, {0, 4, 0}, {0, 3, 1}};
    static const int16_t INTERP_WX_2[8][3] = {{4, 4, 0}, {3, 5, 0}, {2, 6, 0}, {1, 7, 0},
                                              {0, 8, 0}, {0, 7, 1}, {0, 6, 2}, {0, 5, 3}};
    static const int16_t INTERP_WY[4][3] = {{2, 2, 0}, {1, 3, 0}, {0, 4, 0}, {0, 3, 1}};

    const long bw = is2bpp ? 8 : 4;
    const long nx = is2bpp ? (w + 7) / 8 : (w + 3) / 4;
    const long ny = (h + 3) / 4;
    const long full_x = w / bw;
    const long full_y = h / 4;
    const __m256i alpha_lane_mask = _mm256_setr_epi16(0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1, 0, 0, 0, -1);
    const PVRTCTexelInfo *local_info[9];
    uint32_t buffer[32];

    load_pvrtc_row(data, nx, mx, my[0], is2bpp, row0);
    if (ny >= 2) load_pvrtc_row(data, nx, mx, my[ny - 1], is2bpp, r0);
    if (ny >= 3) load_pvrtc_row(data, nx, mx, my[1], is2bpp, r1);

    PVRTCTexelInfo *prev = row0;
    PVRTCTexelInfo *cur = row0;
    PVRTCTexelInfo *next = row0;
    PVRTCTexelInfo *spare = r0;

    for (long by = 0; by < ny; by++) {
        if (ny == 1) {
            prev = cur = next = row0;
        } else if (ny == 2) {
            if (by == 0) { prev = r0; cur = row0; next = r0; }
            else         { prev = row0; cur = r0; next = row0; }
        } else if (by == 0) {
            prev = r0; cur = row0; next = r1;
        } else if (by == ny - 1) {
            next = row0;
        } else if (ny > 3) {
            load_pvrtc_row(data, nx, mx, my[by + 1], is2bpp, next);
        }

        const bool full_row = by < full_y;
        const long y0 = by * 4;

        for (long bx = 0; bx < nx; bx++) {
            gather_neighbors(prev, cur, next, bx, nx, local_info);
            __m128i nb[9];
            for (int k = 0; k < 9; k++) nb[k] = pvrtc_pack_ab_sse2(local_info[k]);

            const bool interior = full_row && bx < full_x;
            uint32_t *dst = interior ? image + static_cast<size_t>(y0) * static_cast<size_t>(w) + static_cast<size_t>(bx * bw) : buffer;
            const long stride = interior ? w : bw;
            const PVRTCTexelInfo *self_info = local_info[4];
            uint32_t pt = self_info->punch_through_flag;

            for (int y = 0, i = 0; y < 4; y++) {
                const __m128i iy0 = _mm_set1_epi16(INTERP_WY[y][0]);
                const __m128i iy1 = _mm_set1_epi16(INTERP_WY[y][1]);
                const __m128i iy2 = _mm_set1_epi16(INTERP_WY[y][2]);
                __m256i col[3];
                for (int c = 0; c < 3; c++) {
                    const __m128i v = _mm_add_epi16(
                        _mm_add_epi16(_mm_mullo_epi16(nb[c], iy0), _mm_mullo_epi16(nb[3 + c], iy1)),
                        _mm_mullo_epi16(nb[6 + c], iy2));
                    col[c] = _mm256_broadcastsi128_si256(v);
                }
                uint32_t *out_row = dst + y * stride;
                for (int x = 0; x < bw; x += 2, i += 2, pt >>= 2) {
                    const int16_t *w0 = is2bpp ? INTERP_WX_2[x] : INTERP_WX_4[x];
                    const int16_t *w1 = is2bpp ? INTERP_WX_2[x + 1] : INTERP_WX_4[x + 1];
                    const __m256i vx0 = _mm256_inserti128_si256(_mm256_castsi128_si256(_mm_set1_epi16(w0[0])), _mm_set1_epi16(w1[0]), 1);
                    const __m256i vx1 = _mm256_inserti128_si256(_mm256_castsi128_si256(_mm_set1_epi16(w0[1])), _mm_set1_epi16(w1[1]), 1);
                    const __m256i vx2 = _mm256_inserti128_si256(_mm256_castsi128_si256(_mm_set1_epi16(w0[2])), _mm_set1_epi16(w1[2]), 1);
                    const __m256i sum = _mm256_add_epi16(
                        _mm256_add_epi16(_mm256_mullo_epi16(col[0], vx0), _mm256_mullo_epi16(col[1], vx1)),
                        _mm256_mullo_epi16(col[2], vx2));
                    __m256i rgb, alp;
                    if (is2bpp) {
                        rgb = _mm256_add_epi16(_mm256_srli_epi16(sum, 2), _mm256_srli_epi16(sum, 7));
                        alp = _mm256_add_epi16(_mm256_srli_epi16(sum, 1), _mm256_srli_epi16(sum, 5));
                    } else {
                        rgb = _mm256_add_epi16(_mm256_srli_epi16(sum, 1), _mm256_srli_epi16(sum, 6));
                        alp = _mm256_add_epi16(sum, _mm256_srli_epi16(sum, 4));
                    }
                    const __m256i clr = _mm256_or_si256(_mm256_andnot_si256(alpha_lane_mask, rgb), _mm256_and_si256(alpha_lane_mask, alp));
                    const __m256i cb = _mm256_srli_si256(clr, 8);
                    const int16_t wt0 = static_cast<int16_t>(is2bpp ? resolve_weight_2bpp(local_info, x, y, i) : self_info->weight[i]);
                    const int16_t wt1 = static_cast<int16_t>(is2bpp ? resolve_weight_2bpp(local_info, x + 1, y, i + 1) : self_info->weight[i + 1]);
                    const __m256i vwt = _mm256_inserti128_si256(_mm256_castsi128_si256(_mm_set1_epi16(wt0)), _mm_set1_epi16(wt1), 1);
                    const __m256i viw = _mm256_sub_epi16(_mm256_set1_epi16(8), vwt);
                    const __m256i mix = _mm256_srli_epi16(
                        _mm256_add_epi16(_mm256_mullo_epi16(clr, viw), _mm256_mullo_epi16(cb, vwt)), 3);
                    const __m256i packed = _mm256_packus_epi16(mix, mix);
                    uint32_t px0 = static_cast<uint32_t>(_mm_cvtsi128_si32(_mm256_castsi256_si128(packed)));
                    uint32_t px1 = static_cast<uint32_t>(_mm_cvtsi128_si32(_mm256_extracti128_si256(packed, 1)));
                    if (pt & 1u) px0 &= 0x00FFFFFFu;
                    if (pt & 2u) px1 &= 0x00FFFFFFu;
                    out_row[x] = px0;
                    out_row[x + 1] = px1;
                }
            }
            if (!interior) {
                copy_block_buffer(bx, by, w, h, bw, 4, buffer, image);
            }
        }

        if (ny == 3) {
            if (by == 0) { prev = row0; cur = r1; next = r0; }
            else if (by == 1) { prev = r1; cur = r0; }
        } else if (ny >= 4) {
            if (by == 0) {
                prev = row0; cur = r1; next = r2; spare = r0;
            } else if (by == 1) {
                prev = cur; cur = next; next = spare;
            } else if (by < ny - 2) {
                PVRTCTexelInfo *tmp = prev;
                prev = cur; cur = next; next = tmp;
            } else if (by == ny - 2) {
                prev = cur; cur = next;
            }
        }
    }
}

#elif T2D_SIMD_NEON

T2D_NOINLINE
static void decode_pvrtc_neon(
    const uint8_t *data, long w, long h, uint32_t *image, int is2bpp,
    const size_t *mx, const size_t *my,
    PVRTCTexelInfo *row0, PVRTCTexelInfo *r0, PVRTCTexelInfo *r1, PVRTCTexelInfo *r2) noexcept {
    static const int16_t INTERP_WX_4[4][3] = {{2, 2, 0}, {1, 3, 0}, {0, 4, 0}, {0, 3, 1}};
    static const int16_t INTERP_WX_2[8][3] = {{4, 4, 0}, {3, 5, 0}, {2, 6, 0}, {1, 7, 0},
                                              {0, 8, 0}, {0, 7, 1}, {0, 6, 2}, {0, 5, 3}};
    static const int16_t INTERP_WY[4][3] = {{2, 2, 0}, {1, 3, 0}, {0, 4, 0}, {0, 3, 1}};

    const long bw = is2bpp ? 8 : 4;
    const long nx = is2bpp ? (w + 7) / 8 : (w + 3) / 4;
    const long ny = (h + 3) / 4;
    const long full_x = w / bw;
    const long full_y = h / 4;
    const uint16_t mask_data[8] = {0, 0, 0, 0xFFFFu, 0, 0, 0, 0xFFFFu};
    const uint16x8_t alpha_lane_mask = vld1q_u16(mask_data);
    const PVRTCTexelInfo *local_info[9];
    uint32_t buffer[32];

    load_pvrtc_row(data, nx, mx, my[0], is2bpp, row0);
    if (ny >= 2) load_pvrtc_row(data, nx, mx, my[ny - 1], is2bpp, r0);
    if (ny >= 3) load_pvrtc_row(data, nx, mx, my[1], is2bpp, r1);

    PVRTCTexelInfo *prev = row0;
    PVRTCTexelInfo *cur = row0;
    PVRTCTexelInfo *next = row0;
    PVRTCTexelInfo *spare = r0;

    for (long by = 0; by < ny; by++) {
        if (ny == 1) {
            prev = cur = next = row0;
        } else if (ny == 2) {
            if (by == 0) { prev = r0; cur = row0; next = r0; }
            else         { prev = row0; cur = r0; next = row0; }
        } else if (by == 0) {
            prev = r0; cur = row0; next = r1;
        } else if (by == ny - 1) {
            next = row0;
        } else if (ny > 3) {
            load_pvrtc_row(data, nx, mx, my[by + 1], is2bpp, next);
        }

        const bool full_row = by < full_y;
        const long y0 = by * 4;

        for (long bx = 0; bx < nx; bx++) {
            gather_neighbors(prev, cur, next, bx, nx, local_info);
            int16x8_t nb[9];
            for (int k = 0; k < 9; k++) {
                const int16_t vals[8] = {
                    local_info[k]->a.b, local_info[k]->a.g, local_info[k]->a.r, local_info[k]->a.a,
                    local_info[k]->b.b, local_info[k]->b.g, local_info[k]->b.r, local_info[k]->b.a
                };
                nb[k] = vld1q_s16(vals);
            }

            const bool interior = full_row && bx < full_x;
            uint32_t *dst = interior ? image + static_cast<size_t>(y0) * static_cast<size_t>(w) + static_cast<size_t>(bx * bw) : buffer;
            const long stride = interior ? w : bw;
            const PVRTCTexelInfo *self_info = local_info[4];
            uint32_t pt = self_info->punch_through_flag;

            for (int y = 0, i = 0; y < 4; y++) {
                int16x8_t col[3];
                for (int c = 0; c < 3; c++) {
                    col[c] = vmlaq_n_s16(vmulq_n_s16(nb[c], INTERP_WY[y][0]), nb[3 + c], INTERP_WY[y][1]);
                    col[c] = vmlaq_n_s16(col[c], nb[6 + c], INTERP_WY[y][2]);
                }
                uint32_t *out_row = dst + y * stride;
                for (int x = 0; x < bw; x++, i++, pt >>= 1) {
                    const int16_t *wx = is2bpp ? INTERP_WX_2[x] : INTERP_WX_4[x];
                    int16x8_t sum = vmlaq_n_s16(vmulq_n_s16(col[0], wx[0]), col[1], wx[1]);
                    sum = vmlaq_n_s16(sum, col[2], wx[2]);
                    int16x8_t rgb, alp;
                    if (is2bpp) {
                        rgb = vaddq_s16(vshrq_n_s16(sum, 2), vshrq_n_s16(sum, 7));
                        alp = vaddq_s16(vshrq_n_s16(sum, 1), vshrq_n_s16(sum, 5));
                    } else {
                        rgb = vaddq_s16(vshrq_n_s16(sum, 1), vshrq_n_s16(sum, 6));
                        alp = vaddq_s16(sum, vshrq_n_s16(sum, 4));
                    }
                    const int16x8_t clr = vbslq_s16(alpha_lane_mask, alp, rgb);
                    const int16_t wt = static_cast<int16_t>(is2bpp ? resolve_weight_2bpp(local_info, x, y, i) : self_info->weight[i]);
                    const int16x4_t mix = vshr_n_s16(
                        vadd_s16(vmul_n_s16(vget_low_s16(clr), static_cast<int16_t>(8 - wt)),
                                 vmul_n_s16(vget_high_s16(clr), wt)),
                        3);
                    const uint8x8_t packed = vqmovun_s16(vcombine_s16(mix, mix));
                    uint32_t px = vget_lane_u32(vreinterpret_u32_u8(packed), 0);
                    if (pt & 1u) px &= 0x00FFFFFFu;
                    out_row[x] = px;
                }
            }
            if (!interior) {
                copy_block_buffer(bx, by, w, h, bw, 4, buffer, image);
            }
        }

        if (ny == 3) {
            if (by == 0) { prev = row0; cur = r1; next = r0; }
            else if (by == 1) { prev = r1; cur = r0; }
        } else if (ny >= 4) {
            if (by == 0) {
                prev = row0; cur = r1; next = r2; spare = r0;
            } else if (by == 1) {
                prev = cur; cur = next; next = spare;
            } else if (by < ny - 2) {
                PVRTCTexelInfo *tmp = prev;
                prev = cur; cur = next; next = tmp;
            } else if (by == ny - 2) {
                prev = cur; cur = next;
            }
        }
    }
}

#endif

int decode_pvrtc(const uint8_t *data, const long w, const long h, uint32_t *image, const int is2bpp) {
    if (data == nullptr || image == nullptr || w <= 0 || h <= 0) {
        return 0;
    }

    const long bw = is2bpp ? 8 : 4;
    const long num_blocks_x = is2bpp ? (w + 7) / 8 : (w + 3) / 4;
    const long num_blocks_y = (h + 3) / 4;
    if (num_blocks_x <= 0 || num_blocks_y <= 0 ||
        (num_blocks_x & (num_blocks_x - 1)) != 0 ||
        (num_blocks_y & (num_blocks_y - 1)) != 0) {
        return 0;
    }

    const size_t nx = static_cast<size_t>(num_blocks_x);
    const size_t ny = static_cast<size_t>(num_blocks_y);
    const size_t row_count = ny < 4u ? ny : 4u;
    if (nx > SIZE_MAX / row_count || (nx * row_count) > SIZE_MAX / sizeof(PVRTCTexelInfo)) {
        return 0;
    }
    if (nx > SIZE_MAX - ny || (nx + ny) > SIZE_MAX / sizeof(size_t)) {
        return 0;
    }

    PVRTCTexelInfo *window = static_cast<PVRTCTexelInfo *>(malloc(sizeof(PVRTCTexelInfo) * nx * row_count));
    if (window == nullptr) {
        return 0;
    }
    size_t *morton_tables = static_cast<size_t *>(malloc(sizeof(size_t) * (nx + ny)));
    if (morton_tables == nullptr) {
        free(window);
        return 0;
    }

    size_t *mx = morton_tables;
    size_t *my = morton_tables + nx;
    build_morton_tables(num_blocks_x, num_blocks_y, mx, my);

    PVRTCTexelInfo *row0 = window;
    PVRTCTexelInfo *r0 = row_count >= 2u ? window + nx : row0;
    PVRTCTexelInfo *r1 = row_count >= 3u ? window + nx * 2u : r0;
    PVRTCTexelInfo *r2 = row_count >= 4u ? window + nx * 3u : r0;

    const SimdLevel simd = t2d_get_simd_level();
#if T2D_SIMD_X86
    if (simd >= SimdLevel::AVX2) {
        decode_pvrtc_avx2(data, w, h, image, is2bpp, mx, my, row0, r0, r1, r2);
        free(morton_tables);
        free(window);
        return 1;
    }
    if (simd >= SimdLevel::SSE2) {
        decode_pvrtc_sse2(data, w, h, image, is2bpp, mx, my, row0, r0, r1, r2);
        free(morton_tables);
        free(window);
        return 1;
    }
#elif T2D_SIMD_NEON
    if (simd == SimdLevel::NEON) {
        decode_pvrtc_neon(data, w, h, image, is2bpp, mx, my, row0, r0, r1, r2);
        free(morton_tables);
        free(window);
        return 1;
    }
#else
    (void)simd;
#endif

    const long full_x = w / bw;
    const long full_y = h / 4;
    uint32_t buffer[32];
    const PVRTCTexelInfo *local_info[9];

    load_pvrtc_row(data, num_blocks_x, mx, my[0], is2bpp, row0);
    if (num_blocks_y >= 2) load_pvrtc_row(data, num_blocks_x, mx, my[num_blocks_y - 1], is2bpp, r0);
    if (num_blocks_y >= 3) load_pvrtc_row(data, num_blocks_x, mx, my[1], is2bpp, r1);

    PVRTCTexelInfo *prev = row0;
    PVRTCTexelInfo *cur = row0;
    PVRTCTexelInfo *next = row0;
    PVRTCTexelInfo *spare = r0;

    for (long by = 0; by < num_blocks_y; by++) {
        if (num_blocks_y == 1) {
            prev = cur = next = row0;
        } else if (num_blocks_y == 2) {
            if (by == 0) { prev = r0; cur = row0; next = r0; }
            else         { prev = row0; cur = r0; next = row0; }
        } else if (by == 0) {
            prev = r0; cur = row0; next = r1;
        } else if (by == num_blocks_y - 1) {
            next = row0;
        } else if (num_blocks_y > 3) {
            load_pvrtc_row(data, num_blocks_x, mx, my[by + 1], is2bpp, next);
        }

        const bool full_row = by < full_y;
        const long y0 = by * 4;
        for (long bx = 0; bx < num_blocks_x; bx++) {
            gather_neighbors(prev, cur, next, bx, num_blocks_x, local_info);
            const bool interior = full_row && bx < full_x;
            uint32_t *dst = interior ? image + static_cast<size_t>(y0) * static_cast<size_t>(w) + static_cast<size_t>(bx * bw) : buffer;
            const long stride = interior ? w : bw;
            if (is2bpp) {
                applicate_color_2bpp_scalar(local_info, dst, stride);
            } else {
                applicate_color_4bpp_scalar(local_info, dst, stride);
            }
            if (!interior) {
                copy_block_buffer(bx, by, w, h, bw, 4, buffer, image);
            }
        }

        if (num_blocks_y == 3) {
            if (by == 0) { prev = row0; cur = r1; next = r0; }
            else if (by == 1) { prev = r1; cur = r0; }
        } else if (num_blocks_y >= 4) {
            if (by == 0) {
                prev = row0; cur = r1; next = r2; spare = r0;
            } else if (by == 1) {
                prev = cur; cur = next; next = spare;
            } else if (by < num_blocks_y - 2) {
                PVRTCTexelInfo *tmp = prev;
                prev = cur; cur = next; next = tmp;
            } else if (by == num_blocks_y - 2) {
                prev = cur; cur = next;
            }
        }
    }

    free(morton_tables);
    free(window);
    return 1;
}
