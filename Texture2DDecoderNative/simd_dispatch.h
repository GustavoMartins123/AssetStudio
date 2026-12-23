#pragma once
#include <stdint.h>
#include <string.h>
#include "endianness.h"

#if defined(_MSC_VER)
#include <intrin.h>
#define T2D_NOINLINE __declspec(noinline)
#elif defined(__GNUC__) || defined(__clang__)
#define T2D_NOINLINE __attribute__((noinline))
#else
#define T2D_NOINLINE
#endif

#if defined(_M_X64) || defined(_M_IX86) || defined(__x86_64__) || defined(__i386__)
#define T2D_ARCH_X86 1
#else
#define T2D_ARCH_X86 0
#endif

#if defined(__aarch64__) || defined(_M_ARM64)
#define T2D_ARCH_ARM64 1
#else
#define T2D_ARCH_ARM64 0
#endif

#if T2D_ARCH_X86 && defined(__LITTLE_ENDIAN__)
#define T2D_SIMD_X86 1
#if defined(_MSC_VER)
#include <immintrin.h>
#define T2D_TARGET_SSE2
#define T2D_TARGET_SSE41
#define T2D_TARGET_AVX2
#define T2D_TARGET_F16C
#define T2D_TARGET_AVX512
#elif defined(__GNUC__) || defined(__clang__)
#include <cpuid.h>
#include <immintrin.h>
#define T2D_TARGET_SSE2   __attribute__((target("sse2")))
#define T2D_TARGET_SSE41  __attribute__((target("ssse3,sse4.1")))
#define T2D_TARGET_AVX2   __attribute__((target("ssse3,sse4.1,avx,avx2")))
#define T2D_TARGET_F16C   __attribute__((target("ssse3,sse4.1,avx,avx2,f16c")))
#define T2D_TARGET_AVX512 __attribute__((target("ssse3,sse4.1,avx,avx2,avx512f,avx512bw,avx512vl")))
#else
#define T2D_SIMD_X86 0
#define T2D_TARGET_SSE2
#define T2D_TARGET_SSE41
#define T2D_TARGET_AVX2
#define T2D_TARGET_F16C
#define T2D_TARGET_AVX512
#endif
#else
#define T2D_SIMD_X86 0
#define T2D_TARGET_SSE2
#define T2D_TARGET_SSE41
#define T2D_TARGET_AVX2
#define T2D_TARGET_F16C
#define T2D_TARGET_AVX512
#endif

#if T2D_ARCH_ARM64 && defined(__LITTLE_ENDIAN__)
#define T2D_SIMD_NEON 1
#include <arm_neon.h>
#else
#define T2D_SIMD_NEON 0
#endif

enum class SimdLevel : int32_t {
    Scalar = 0,
    SSE2 = 1,
    SSE41 = 2,
    AVX2 = 3,
    AVX512 = 4,
    NEON = 5
};

SimdLevel t2d_get_simd_level() noexcept;
void t2d_set_simd_level_override(int32_t level) noexcept;
bool t2d_has_f16c() noexcept;

static inline int t2d_ctz32(uint32_t v) noexcept {
#if defined(_MSC_VER)
    unsigned long idx = 0;
    _BitScanForward(&idx, v);
    return static_cast<int>(idx);
#elif defined(__GNUC__) || defined(__clang__)
    return __builtin_ctz(v);
#else
    int n = 0;
    while ((v & 1u) == 0u) {
        v >>= 1;
        ++n;
    }
    return n;
#endif
}

static inline uint16_t t2d_load_u16_le(const uint8_t* p) noexcept {
    uint16_t v;
    memcpy(&v, p, sizeof(v));
    return lton16(v);
}

static inline uint32_t t2d_load_u32_le(const uint8_t* p) noexcept {
    uint32_t v;
    memcpy(&v, p, sizeof(v));
    return lton32(v);
}

static inline uint64_t t2d_load_u64_le(const uint8_t* p) noexcept {
    uint64_t v;
    memcpy(&v, p, sizeof(v));
    return lton64(v);
}

static inline uint64_t t2d_load_u64_be(const uint8_t* p) noexcept {
    uint64_t v;
    memcpy(&v, p, sizeof(v));
    return bton64(v);
}

static inline void t2d_copy_block_interior(uint32_t* dst, long stride, const uint32_t* buffer) noexcept {
    memcpy(dst, buffer, 16);
    memcpy(dst + stride, buffer + 4, 16);
    memcpy(dst + stride * 2, buffer + 8, 16);
    memcpy(dst + stride * 3, buffer + 12, 16);
}

static inline void t2d_copy_block_4x4(long bx, long by, long w, long h, const uint32_t* buffer, uint32_t* image) noexcept {
    const long x = bx * 4;
    const long y = by * 4;
    if (x + 4 <= w && y + 4 <= h) {
        uint32_t* dst = image + static_cast<size_t>(y) * static_cast<size_t>(w) + static_cast<size_t>(x);
        t2d_copy_block_interior(dst, w, buffer);
    } else {
        const size_t xl = static_cast<size_t>(w - x < 4 ? w - x : 4) * 4u;
        const uint32_t* buffer_end = buffer + 16;
        for (long yy = y; buffer < buffer_end && yy < h; buffer += 4, yy++) {
            memcpy(image + static_cast<size_t>(yy) * static_cast<size_t>(w) + static_cast<size_t>(x), buffer, xl);
        }
    }
}

static inline void t2d_copy_block_4x4_partial(long x, long y, long w, long h, const uint32_t* buffer, uint32_t* image) noexcept {
    const size_t xl = static_cast<size_t>(w - x < 4 ? w - x : 4) * 4u;
    const uint32_t* buffer_end = buffer + 16;
    for (long yy = y; buffer < buffer_end && yy < h; buffer += 4, yy++) {
        memcpy(image + static_cast<size_t>(yy) * static_cast<size_t>(w) + static_cast<size_t>(x), buffer, xl);
    }
}
