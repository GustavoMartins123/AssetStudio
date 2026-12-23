#include "simd_dispatch.h"
#include <atomic>

struct SimdCaps {
    SimdLevel level;
    bool has_f16c;
};

#if T2D_SIMD_X86

static inline void t2d_cpuid(int info[4], int leaf, int subleaf = 0) noexcept {
#if defined(_MSC_VER)
    __cpuidex(info, leaf, subleaf);
#elif defined(__GNUC__) || defined(__clang__)
    uint32_t a = 0, b = 0, c = 0, d = 0;
    __cpuid_count(leaf, subleaf, a, b, c, d);
    info[0] = static_cast<int>(a);
    info[1] = static_cast<int>(b);
    info[2] = static_cast<int>(c);
    info[3] = static_cast<int>(d);
#else
    (void)leaf;
    (void)subleaf;
    info[0] = info[1] = info[2] = info[3] = 0;
#endif
}

static inline uint64_t t2d_xgetbv(uint32_t xcr) noexcept {
#if defined(_MSC_VER)
    return _xgetbv(xcr);
#elif defined(__GNUC__) || defined(__clang__)
    uint32_t eax = 0, edx = 0;
    __asm__ __volatile__("xgetbv" : "=a"(eax), "=d"(edx) : "c"(xcr));
    return (static_cast<uint64_t>(edx) << 32) | eax;
#else
    (void)xcr;
    return 0;
#endif
}

static SimdCaps detect_simd_caps() noexcept {
    int info[4] = {};
    t2d_cpuid(info, 0, 0);
    const int max_leaf = info[0];
    if (max_leaf < 1) {
        return { SimdLevel::Scalar, false };
    }

    t2d_cpuid(info, 1, 0);
    const uint32_t ecx = static_cast<uint32_t>(info[2]);
    const uint32_t edx = static_cast<uint32_t>(info[3]);

    const bool has_sse2 = (edx & (1u << 26)) != 0;
    if (!has_sse2) {
        return { SimdLevel::Scalar, false };
    }

    const bool has_ssse3 = (ecx & (1u << 9)) != 0;
    const bool has_sse41 = (ecx & (1u << 19)) != 0;
    if (!has_ssse3 || !has_sse41) {
        return { SimdLevel::SSE2, false };
    }

    const bool has_osxsave = (ecx & (1u << 27)) != 0;
    const bool has_avx = (ecx & (1u << 28)) != 0;
    if (has_osxsave && has_avx && max_leaf >= 7) {
        const uint64_t xcr0 = t2d_xgetbv(0);
        if ((xcr0 & 0x6u) == 0x6u) {
            const bool has_f16c = (ecx & (1u << 29)) != 0;
            int info7[4] = {};
            t2d_cpuid(info7, 7, 0);
            const uint32_t ebx7 = static_cast<uint32_t>(info7[1]);
            const bool has_avx2 = (ebx7 & (1u << 5)) != 0;
            if (has_avx2) {
                const bool has_avx512f = (ebx7 & (1u << 16)) != 0;
                const bool has_avx512bw = (ebx7 & (1u << 30)) != 0;
                const bool has_avx512vl = (ebx7 & (1u << 31)) != 0;
                if ((xcr0 & 0xE6u) == 0xE6u && has_avx512f && has_avx512bw && has_avx512vl) {
                    return { SimdLevel::AVX512, has_f16c };
                }
                return { SimdLevel::AVX2, has_f16c };
            }
        }
    }

    return { SimdLevel::SSE41, false };
}

#elif T2D_SIMD_NEON

static SimdCaps detect_simd_caps() noexcept {
    return { SimdLevel::NEON, false };
}

#else

static SimdCaps detect_simd_caps() noexcept {
    return { SimdLevel::Scalar, false };
}

#endif

static const SimdCaps& get_hw_caps() noexcept {
    static const SimdCaps s_caps = detect_simd_caps();
    return s_caps;
}

static std::atomic<int32_t> g_active_level{-1};

static SimdLevel clamp_simd_level(int32_t requested, SimdLevel hw) noexcept {
    if (requested <= 0) {
        return SimdLevel::Scalar;
    }
    if (hw == SimdLevel::NEON) {
        return SimdLevel::NEON;
    }
    if (requested >= static_cast<int32_t>(SimdLevel::NEON) || requested > static_cast<int32_t>(hw)) {
        return hw;
    }
    return static_cast<SimdLevel>(requested);
}

SimdLevel t2d_get_simd_level() noexcept {
    const int32_t level = g_active_level.load(std::memory_order_relaxed);
    if (level >= 0) {
        return static_cast<SimdLevel>(level);
    }
    const SimdLevel hw = get_hw_caps().level;
    int32_t expected = -1;
    g_active_level.compare_exchange_strong(expected, static_cast<int32_t>(hw), std::memory_order_relaxed);
    return static_cast<SimdLevel>(g_active_level.load(std::memory_order_relaxed));
}

void t2d_set_simd_level_override(int32_t level) noexcept {
    const SimdLevel hw = get_hw_caps().level;
    if (level < 0) {
        g_active_level.store(static_cast<int32_t>(hw), std::memory_order_relaxed);
        return;
    }
    g_active_level.store(static_cast<int32_t>(clamp_simd_level(level, hw)), std::memory_order_relaxed);
}

bool t2d_has_f16c() noexcept {
    if (!get_hw_caps().has_f16c) {
        return false;
    }
    const SimdLevel active = t2d_get_simd_level();
    return active >= SimdLevel::AVX2 && active <= SimdLevel::AVX512;
}
