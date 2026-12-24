/*
 * Transparent hardware BC3 (DXT5) texture compression for large static mod spritesheets on PS5.
 *
 * Heavy tModLoader modpacks (44+ mods: Calamity + Infernum + Wrath of the Gods + Thorium + Ragnarok)
 * carry ~5.5 GiB of raw uncompressed RGBA8 spritesheets (up to 8800x10808), which inflate to ~9.5+ GiB
 * under RDNA2 VK_IMAGE_TILING_OPTIMAL — saturating PS5's 11.7 GiB shared Direct Memory.
 *
 * Design:
 * - Gated by a thread-local scope (`ps5_bc3_set_static_scope`) entered only by static art readers
 *   (RawImgReader, PngReader, Texture2D.FromStream). All dynamic textures (fonts, lightmaps, minimaps,
 *   render targets, shaders, vanilla XNB UI) stay 100% untouched lossless RGBA8.
 * - Small pixel-art sprites (< 32,768 px, e.g. <= 128x128) stay 100% lossless RGBA8.
 * - Large static spritesheets (>= 32,768 px, multiple-of-4 dimensions) are encoded to hardware BC3 (DXT5)
 *   using:
 *     1. Exact 1-color & 2-color pixel-art fast path (zero hue distortion on crisp pixel art).
 *     2. Principal Component Analysis (PCA) + 2-pass Least-Squares endpoint refinement (stb_dxt math)
 *        across opaque pixels (a > 0) for 3+ color blocks — eliminating fake AABB endpoint hues.
 *     3. Smart dual-mode BC4/DXT5 alpha encoder: chooses 6-level + exact {0, 255} mode when crisp
 *        opaque/transparent cutouts mix with anti-aliasing, or 8-level interpolation for smooth alpha.
 *     4. Lock-free thread-local scratch buffer so encoding never blocks other threads.
 */
#include <math.h>
#include <pthread.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifndef PS5_BC3_UNIT_TEST
extern void tml_ps5_log(const char *msg);
extern void *__real_FNA3D_CreateTexture2D(
    void *device, int32_t format, int32_t width, int32_t height,
    int32_t levelCount, uint8_t isRenderTarget);
extern void __real_FNA3D_AddDisposeTexture(void *device, void *texture);
extern void __real_FNA3D_SetTextureData2D(
    void *device, void *texture, int32_t x, int32_t y, int32_t w, int32_t h,
    int32_t level, void *data, int32_t dataLength);
extern void __real_FNA3D_GetTextureData2D(
    void *device, void *texture, int32_t x, int32_t y, int32_t w, int32_t h,
    int32_t level, void *data, int32_t dataLength);
#endif

/* FNA3D_SurfaceFormat enum values from FNA3D.h */
#define PS5_FNA3D_FMT_COLOR 0
#define PS5_FNA3D_FMT_DXT5  6

/* Minimum raw RGBA8 pixel count to compress: 4,096 px (64x64 = 16 KiB raw -> 4 KiB BC3).
 * Keeps tiny inventory icons/items (< 64x64) 100% lossless RGBA8 while compressing all
 * medium-to-giant static mod spritesheets (including non-multiple-of-4 dimensions) 4:1
 * so 44+ modpacks + painted TilePaintSystemV2 render targets stay far below PS5's 11.7 GiB DMEM. */
#define PS5_BC3_MIN_PIXELS  (4096ULL)

/* Thread-local scope counter: > 0 only inside static art loaders (RawImg/Png/Texture2D.FromStream). */
static _Thread_local int g_bc3_static_scope = 0;

void ps5_bc3_set_static_scope(int delta) {
    g_bc3_static_scope += delta;
    if (g_bc3_static_scope < 0) g_bc3_static_scope = 0;
}

/* Open-addressed hash table tracking BC3-promoted FNA3D_Texture* pointers */
#define BC3_TABLE_SIZE 65536u
#define BC3_TABLE_MASK (BC3_TABLE_SIZE - 1u)
#define BC3_TOMBSTONE  ((void *)(uintptr_t)1)

typedef struct {
    void *tex;
    int32_t w;
    int32_t h;
} bc3_entry_t;

static pthread_mutex_t g_bc3_lock = PTHREAD_MUTEX_INITIALIZER;
static bc3_entry_t g_bc3_table[BC3_TABLE_SIZE];
static uint64_t g_bc3_count = 0;
static uint64_t g_bc3_saved_bytes = 0;
static uint64_t g_bc3_next_log = 512ULL * 1024 * 1024;

/* Lock-free per-thread encoding scratch buffer */
static _Thread_local uint8_t *tls_bc3_scratch = NULL;
static _Thread_local size_t tls_bc3_scratch_cap = 0;

static inline uint32_t bc3_hash_ptr(const void *p) {
    uint64_t x = (uint64_t)(uintptr_t)p;
    x ^= x >> 33;
    x *= 0xff51afd7ed558ccdULL;
    x ^= x >> 33;
    return (uint32_t)x & BC3_TABLE_MASK;
}

#ifndef PS5_BC3_UNIT_TEST
static void bc3_table_insert(void *tex, int32_t w, int32_t h) {
    pthread_mutex_lock(&g_bc3_lock);
    uint32_t idx = bc3_hash_ptr(tex);
    uint32_t first_tomb = BC3_TABLE_SIZE;
    for (uint32_t step = 0; step < BC3_TABLE_SIZE; step++) {
        void *cur = g_bc3_table[idx].tex;
        if (cur == NULL) {
            uint32_t dst = (first_tomb < BC3_TABLE_SIZE) ? first_tomb : idx;
            g_bc3_table[dst].tex = tex;
            g_bc3_table[dst].w = w;
            g_bc3_table[dst].h = h;
            break;
        }
        if (cur == tex) {
            g_bc3_table[idx].w = w;
            g_bc3_table[idx].h = h;
            break;
        }
        if (cur == BC3_TOMBSTONE && first_tomb == BC3_TABLE_SIZE) {
            first_tomb = idx;
        }
        idx = (idx + 1u) & BC3_TABLE_MASK;
    }
    g_bc3_count++;
    uint64_t saved = (uint64_t)w * (uint64_t)h * 3ULL; /* 4 BPP -> 1 BPP saves 3 BPP */
    g_bc3_saved_bytes += saved;
    if (g_bc3_saved_bytes >= g_bc3_next_log) {
        g_bc3_next_log = g_bc3_saved_bytes + (512ULL * 1024 * 1024);
        char buf[160];
        snprintf(buf, sizeof(buf), "[BC3] compressed=%llu textures, saved=%llu MiB raw VRAM",
                 (unsigned long long)g_bc3_count,
                 (unsigned long long)(g_bc3_saved_bytes >> 20));
        tml_ps5_log(buf);
    }
    pthread_mutex_unlock(&g_bc3_lock);
}

static bool bc3_table_contains(const void *tex) {
    if (!tex) return false;
    pthread_mutex_lock(&g_bc3_lock);
    uint32_t idx = bc3_hash_ptr(tex);
    bool found = false;
    for (uint32_t step = 0; step < BC3_TABLE_SIZE; step++) {
        void *cur = g_bc3_table[idx].tex;
        if (cur == NULL) break;
        if (cur == tex) {
            found = true;
            break;
        }
        idx = (idx + 1u) & BC3_TABLE_MASK;
    }
    pthread_mutex_unlock(&g_bc3_lock);
    return found;
}

static void bc3_table_remove(const void *tex) {
    if (!tex) return;
    pthread_mutex_lock(&g_bc3_lock);
    uint32_t idx = bc3_hash_ptr(tex);
    for (uint32_t step = 0; step < BC3_TABLE_SIZE; step++) {
        void *cur = g_bc3_table[idx].tex;
        if (cur == NULL) break;
        if (cur == tex) {
            g_bc3_table[idx].tex = BC3_TOMBSTONE;
            break;
        }
        idx = (idx + 1u) & BC3_TABLE_MASK;
    }
    pthread_mutex_unlock(&g_bc3_lock);
}
#endif

static inline int clamp_u8(int v) {
    return v < 0 ? 0 : (v > 255 ? 255 : v);
}

static inline uint16_t pack_rgb565_round(int r, int g, int b) {
    int r5 = (clamp_u8(r) * 31 + 127) / 255;
    int g6 = (clamp_u8(g) * 63 + 127) / 255;
    int b5 = (clamp_u8(b) * 31 + 127) / 255;
    return (uint16_t)((r5 << 11) | (g6 << 5) | b5);
}

static inline void unpack_rgb565(uint16_t c, int *r, int *g, int *b) {
    int r5 = (c >> 11) & 31;
    int g6 = (c >> 5) & 63;
    int b5 = c & 31;
    *r = (r5 << 3) | (r5 >> 2);
    *g = (g6 << 2) | (g6 >> 4);
    *b = (b5 << 3) | (b5 >> 2);
}

/* Encode BC4/DXT5 alpha block with automatic 8-level vs 6-level+{0,255} selection */
static inline void encode_bc3_alpha(const uint8_t px[16][4], uint8_t *dst) {
    int min_a = 255, max_a = 0;
    int min_mid = 255, max_mid = 0;
    int has_zero = 0, has_full = 0, has_mid = 0;

    for (int k = 0; k < 16; k++) {
        int a = px[k][3];
        if (a < min_a) min_a = a;
        if (a > max_a) max_a = a;
        if (a == 0) has_zero = 1;
        else if (a == 255) has_full = 1;
        else {
            has_mid = 1;
            if (a < min_mid) min_mid = a;
            if (a > max_mid) max_mid = a;
        }
    }

    /* Constant alpha */
    if (min_a == max_a) {
        dst[0] = (uint8_t)max_a;
        dst[1] = (uint8_t)min_a;
        memset(dst + 2, 0, 6);
        return;
    }

    /* Crisp binary cutout (only 0 and 255): 6-level mode gives exact 0 and 255 with zero work */
    if (!has_mid) {
        dst[0] = 255;
        dst[1] = 0;
        uint64_t abits = 0;
        for (int k = 0; k < 16; k++) {
            uint64_t code = (px[k][3] == 255) ? 0ULL : 1ULL;
            abits |= code << (k * 3);
        }
        dst[2] = (uint8_t)(abits >> 0);
        dst[3] = (uint8_t)(abits >> 8);
        dst[4] = (uint8_t)(abits >> 16);
        dst[5] = (uint8_t)(abits >> 24);
        dst[6] = (uint8_t)(abits >> 32);
        dst[7] = (uint8_t)(abits >> 40);
        return;
    }

    /* 8-level interpolation candidate: a0 > a1 */
    uint8_t p8[8];
    p8[0] = (uint8_t)max_a;
    p8[1] = (uint8_t)min_a;
    p8[2] = (uint8_t)((6 * max_a + 1 * min_a + 3) / 7);
    p8[3] = (uint8_t)((5 * max_a + 2 * min_a + 3) / 7);
    p8[4] = (uint8_t)((4 * max_a + 3 * min_a + 3) / 7);
    p8[5] = (uint8_t)((3 * max_a + 4 * min_a + 3) / 7);
    p8[6] = (uint8_t)((2 * max_a + 5 * min_a + 3) / 7);
    p8[7] = (uint8_t)((1 * max_a + 6 * min_a + 3) / 7);

    int err8 = 0;
    uint64_t bits8 = 0;
    for (int k = 0; k < 16; k++) {
        int a = px[k][3];
        int best_i = 0, best_d = 999999;
        for (int i = 0; i < 8; i++) {
            int d = a - (int)p8[i];
            d = d * d;
            if (d < best_d) { best_d = d; best_i = i; }
        }
        err8 += best_d;
        bits8 |= ((uint64_t)best_i) << (k * 3);
    }

    /* If we have extreme 0 or 255 mixed with mid values, also test 6-level + {0,255} mode (a0 <= a1) */
    if ((has_zero || has_full) && err8 > 0) {
        uint8_t p6[8];
        p6[0] = (uint8_t)min_mid;
        p6[1] = (uint8_t)max_mid;
        p6[2] = (uint8_t)((4 * min_mid + 1 * max_mid + 2) / 5);
        p6[3] = (uint8_t)((3 * min_mid + 2 * max_mid + 2) / 5);
        p6[4] = (uint8_t)((2 * min_mid + 3 * max_mid + 2) / 5);
        p6[5] = (uint8_t)((1 * min_mid + 4 * max_mid + 2) / 5);
        p6[6] = 0;
        p6[7] = 255;

        int err6 = 0;
        uint64_t bits6 = 0;
        for (int k = 0; k < 16; k++) {
            int a = px[k][3];
            int best_i = 0, best_d = 999999;
            for (int i = 0; i < 8; i++) {
                int d = a - (int)p6[i];
                d = d * d;
                if (d < best_d) { best_d = d; best_i = i; }
            }
            err6 += best_d;
            bits6 |= ((uint64_t)best_i) << (k * 3);
        }
        if (err6 < err8) {
            dst[0] = p6[0];
            dst[1] = p6[1];
            dst[2] = (uint8_t)(bits6 >> 0);
            dst[3] = (uint8_t)(bits6 >> 8);
            dst[4] = (uint8_t)(bits6 >> 16);
            dst[5] = (uint8_t)(bits6 >> 24);
            dst[6] = (uint8_t)(bits6 >> 32);
            dst[7] = (uint8_t)(bits6 >> 40);
            return;
        }
    }

    dst[0] = p8[0];
    dst[1] = p8[1];
    dst[2] = (uint8_t)(bits8 >> 0);
    dst[3] = (uint8_t)(bits8 >> 8);
    dst[4] = (uint8_t)(bits8 >> 16);
    dst[5] = (uint8_t)(bits8 >> 24);
    dst[6] = (uint8_t)(bits8 >> 32);
    dst[7] = (uint8_t)(bits8 >> 40);
}

static inline uint32_t match_bc1_colors(
    const uint8_t px[16][4], uint16_t c0, uint16_t c1, uint32_t *out_err) {
    int pal[4][3];
    unpack_rgb565(c0, &pal[0][0], &pal[0][1], &pal[0][2]);
    unpack_rgb565(c1, &pal[1][0], &pal[1][1], &pal[1][2]);
    for (int ch = 0; ch < 3; ch++) {
        pal[2][ch] = (2 * pal[0][ch] + pal[1][ch] + 1) / 3;
        pal[3][ch] = (pal[0][ch] + 2 * pal[1][ch] + 1) / 3;
    }

    uint32_t cbits = 0;
    uint32_t err = 0;
    for (int k = 0; k < 16; k++) {
        if (px[k][3] == 0) {
            /* Transparent pixel: color doesn't matter visually, leave index 0 */
            continue;
        }
        int r = px[k][0], g = px[k][1], b = px[k][2];
        int best = 0;
        int best_d = 0x7FFFFFFF;
        for (int p = 0; p < 4; p++) {
            int dr = r - pal[p][0];
            int dg = g - pal[p][1];
            int db = b - pal[p][2];
            int d = dr * dr + dg * dg + db * db;
            if (d < best_d) {
                best_d = d;
                best = p;
            }
        }
        cbits |= ((uint32_t)best) << (k * 2);
        err += (uint32_t)best_d;
    }
    if (out_err) *out_err = err;
    return cbits;
}

/* Least-squares refinement of BC1 endpoints given current 2-bit index mask (stb_dxt math) */
static inline bool refine_bc1_endpoints(
    const uint8_t px[16][4], uint32_t mask, uint16_t *pmax16, uint16_t *pmin16) {
    static const int w1Tab[4] = { 3, 0, 2, 1 };
    int akku_aa = 0, akku_bb = 0, akku_ab = 0;
    int at1_r = 0, at1_g = 0, at1_b = 0;
    int at2_r = 0, at2_g = 0, at2_b = 0;

    for (int k = 0; k < 16; k++) {
        if (px[k][3] == 0) continue;
        int idx = (int)((mask >> (k * 2)) & 3u);
        int w1 = w1Tab[idx];
        int w2 = 3 - w1;
        akku_aa += w1 * w1;
        akku_bb += w2 * w2;
        akku_ab += w1 * w2;
        at1_r += w1 * px[k][0];
        at1_g += w1 * px[k][1];
        at1_b += w1 * px[k][2];
        at2_r += w2 * px[k][0];
        at2_g += w2 * px[k][1];
        at2_b += w2 * px[k][2];
    }

    int det = akku_aa * akku_bb - akku_ab * akku_ab;
    if (det == 0) return false;

    float inv = 3.0f / (float)det;
    int r0 = (int)lrintf((float)(akku_bb * at1_r - akku_ab * at2_r) * inv);
    int g0 = (int)lrintf((float)(akku_bb * at1_g - akku_ab * at2_g) * inv);
    int b0 = (int)lrintf((float)(akku_bb * at1_b - akku_ab * at2_b) * inv);
    int r1 = (int)lrintf((float)(akku_aa * at2_r - akku_ab * at1_r) * inv);
    int g1 = (int)lrintf((float)(akku_aa * at2_g - akku_ab * at1_g) * inv);
    int b1 = (int)lrintf((float)(akku_aa * at2_b - akku_ab * at1_b) * inv);

    uint16_t c0 = pack_rgb565_round(r0, g0, b0);
    uint16_t c1 = pack_rgb565_round(r1, g1, b1);
    if (c0 < c1) {
        uint16_t tmp = c0; c0 = c1; c1 = tmp;
    }
    if (c0 == *pmax16 && c1 == *pmin16) return false;
    *pmax16 = c0;
    *pmin16 = c1;
    return true;
}

static void encode_bc3_block_pixels(const uint8_t px[16][4], uint8_t *dst) {
    int op_idx[16];
    int op_cnt = 0;
    for (int k = 0; k < 16; k++) {
        if (px[k][3] > 0) {
            op_idx[op_cnt++] = k;
        }
    }

    /* 1. Alpha block */
    encode_bc3_alpha(px, dst);

    /* 2. Color block */
    if (op_cnt == 0) {
        memset(dst + 8, 0, 8);
        return;
    }

    /* Fast exact 1-color & 2-color pixel-art detector (common in Terraria sprites) */
    uint32_t uniq[3];
    int uniq_n = 0;
    for (int i = 0; i < op_cnt; i++) {
        int k = op_idx[i];
        uint32_t rgb = ((uint32_t)px[k][0] << 16) | ((uint32_t)px[k][1] << 8) | (uint32_t)px[k][2];
        int seen = 0;
        for (int u = 0; u < uniq_n; u++) {
            if (uniq[u] == rgb) { seen = 1; break; }
        }
        if (!seen) {
            if (uniq_n < 3) uniq[uniq_n] = rgb;
            uniq_n++;
            if (uniq_n > 2) break;
        }
    }

    if (uniq_n == 1) {
        uint16_t c0 = pack_rgb565_round(
            (int)((uniq[0] >> 16) & 0xFF),
            (int)((uniq[0] >> 8) & 0xFF),
            (int)(uniq[0] & 0xFF));
        dst[8]  = (uint8_t)(c0 & 0xFF);
        dst[9]  = (uint8_t)(c0 >> 8);
        dst[10] = dst[8];
        dst[11] = dst[9];
        dst[12] = 0; dst[13] = 0; dst[14] = 0; dst[15] = 0;
        return;
    }

    uint16_t c0, c1;
    if (uniq_n == 2) {
        /* Exact 2-color block: use those exact two colors as endpoints -> zero hue error! */
        c0 = pack_rgb565_round(
            (int)((uniq[0] >> 16) & 0xFF),
            (int)((uniq[0] >> 8) & 0xFF),
            (int)(uniq[0] & 0xFF));
        c1 = pack_rgb565_round(
            (int)((uniq[1] >> 16) & 0xFF),
            (int)((uniq[1] >> 8) & 0xFF),
            (int)(uniq[1] & 0xFF));
        if (c0 < c1) { uint16_t t = c0; c0 = c1; c1 = t; }
        uint32_t cbits = match_bc1_colors(px, c0, c1, NULL);
        dst[8]  = (uint8_t)(c0 & 0xFF);
        dst[9]  = (uint8_t)(c0 >> 8);
        dst[10] = (uint8_t)(c1 & 0xFF);
        dst[11] = (uint8_t)(c1 >> 8);
        dst[12] = (uint8_t)(cbits >> 0);
        dst[13] = (uint8_t)(cbits >> 8);
        dst[14] = (uint8_t)(cbits >> 16);
        dst[15] = (uint8_t)(cbits >> 24);
        return;
    }

    /* 3+ color block: PCA principal axis via covariance power iteration across opaque pixels */
    int sum_r = 0, sum_g = 0, sum_b = 0;
    for (int i = 0; i < op_cnt; i++) {
        int k = op_idx[i];
        sum_r += px[k][0];
        sum_g += px[k][1];
        sum_b += px[k][2];
    }
    float inv_n = 1.0f / (float)op_cnt;
    float mr = (float)sum_r * inv_n;
    float mg = (float)sum_g * inv_n;
    float mb = (float)sum_b * inv_n;

    float cov_rr = 0.0f, cov_rg = 0.0f, cov_rb = 0.0f;
    float cov_gg = 0.0f, cov_gb = 0.0f, cov_bb = 0.0f;
    for (int i = 0; i < op_cnt; i++) {
        int k = op_idx[i];
        float dr = (float)px[k][0] - mr;
        float dg = (float)px[k][1] - mg;
        float db = (float)px[k][2] - mb;
        cov_rr += dr * dr;
        cov_rg += dr * dg;
        cov_rb += dr * db;
        cov_gg += dg * dg;
        cov_gb += dg * db;
        cov_bb += db * db;
    }

    /* Seed power iteration with diagonal / highest-variance axis */
    float vr = 1.0f, vg = 1.0f, vb = 1.0f;
    if (cov_rr >= cov_gg && cov_rr >= cov_bb) { vr = 1.0f; vg = 0.5f; vb = 0.5f; }
    else if (cov_gg >= cov_bb)                { vr = 0.5f; vg = 1.0f; vb = 0.5f; }
    else                                      { vr = 0.5f; vg = 0.5f; vb = 1.0f; }

    for (int it = 0; it < 4; it++) {
        float nr = cov_rr * vr + cov_rg * vg + cov_rb * vb;
        float ng = cov_rg * vr + cov_gg * vg + cov_gb * vb;
        float nb = cov_rb * vr + cov_gb * vg + cov_bb * vb;
        float norm = sqrtf(nr * nr + ng * ng + nb * nb);
        if (norm < 1e-6f) break;
        float inv_norm = 1.0f / norm;
        vr = nr * inv_norm;
        vg = ng * inv_norm;
        vb = nb * inv_norm;
    }

    /* Project actual opaque pixels onto principal axis to pick real extreme pixels (never fake AABB corners!) */
    float min_p = 1e30f, max_p = -1e30f;
    int min_k = op_idx[0], max_k = op_idx[0];
    for (int i = 0; i < op_cnt; i++) {
        int k = op_idx[i];
        float proj = ((float)px[k][0] - mr) * vr +
                     ((float)px[k][1] - mg) * vg +
                     ((float)px[k][2] - mb) * vb;
        if (proj < min_p) { min_p = proj; min_k = k; }
        if (proj > max_p) { max_p = proj; max_k = k; }
    }

    c0 = pack_rgb565_round(px[max_k][0], px[max_k][1], px[max_k][2]);
    c1 = pack_rgb565_round(px[min_k][0], px[min_k][1], px[min_k][2]);
    if (c0 < c1) { uint16_t t = c0; c0 = c1; c1 = t; }

    uint32_t best_err = 0;
    uint32_t cbits = match_bc1_colors(px, c0, c1, &best_err);

    /* Up to 2 least-squares refinement passes; only accept if error strictly improves */
    for (int pass = 0; pass < 2 && best_err > 0; pass++) {
        uint16_t rc0 = c0, rc1 = c1;
        if (!refine_bc1_endpoints(px, cbits, &rc0, &rc1)) break;
        uint32_t rerr = 0;
        uint32_t rbits = match_bc1_colors(px, rc0, rc1, &rerr);
        if (rerr < best_err) {
            c0 = rc0;
            c1 = rc1;
            cbits = rbits;
            best_err = rerr;
        } else {
            break;
        }
    }

    if (c0 == c1) cbits = 0;

    dst[8]  = (uint8_t)(c0 & 0xFF);
    dst[9]  = (uint8_t)(c0 >> 8);
    dst[10] = (uint8_t)(c1 & 0xFF);
    dst[11] = (uint8_t)(c1 >> 8);
    dst[12] = (uint8_t)(cbits >> 0);
    dst[13] = (uint8_t)(cbits >> 8);
    dst[14] = (uint8_t)(cbits >> 16);
    dst[15] = (uint8_t)(cbits >> 24);
}

static inline void encode_bc3_block(const uint8_t *rgba_base, int stride, uint8_t *dst) {
    uint8_t px[16][4];
    for (int py = 0; py < 4; py++) {
        const uint8_t *row = rgba_base + (size_t)py * (size_t)stride;
        for (int px_i = 0; px_i < 4; px_i++) {
            int k = py * 4 + px_i;
            px[k][0] = row[px_i * 4 + 0];
            px[k][1] = row[px_i * 4 + 1];
            px[k][2] = row[px_i * 4 + 2];
            px[k][3] = row[px_i * 4 + 3];
        }
    }
    encode_bc3_block_pixels(px, dst);
}

static void encode_bc3_block_clamped(
    const uint8_t *src, int stride, int w, int h, int bx, int by, uint8_t *dst) {
    uint8_t px[16][4];
    for (int py = 0; py < 4; py++) {
        int sy = by + py;
        if (sy >= h) sy = h - 1;
        const uint8_t *row = src + (size_t)sy * (size_t)stride;
        for (int px_i = 0; px_i < 4; px_i++) {
            int sx = bx + px_i;
            if (sx >= w) sx = w - 1;
            int k = py * 4 + px_i;
            px[k][0] = row[sx * 4 + 0];
            px[k][1] = row[sx * 4 + 1];
            px[k][2] = row[sx * 4 + 2];
            px[k][3] = row[sx * 4 + 3];
        }
    }
    encode_bc3_block_pixels(px, dst);
}

static void decode_bc3_block(const uint8_t *src, uint8_t *rgba_base, int stride) {
    uint8_t a[8];
    a[0] = src[0];
    a[1] = src[1];
    if (a[0] > a[1]) {
        a[2] = (uint8_t)((6 * a[0] + 1 * a[1] + 3) / 7);
        a[3] = (uint8_t)((5 * a[0] + 2 * a[1] + 3) / 7);
        a[4] = (uint8_t)((4 * a[0] + 3 * a[1] + 3) / 7);
        a[5] = (uint8_t)((3 * a[0] + 4 * a[1] + 3) / 7);
        a[6] = (uint8_t)((2 * a[0] + 5 * a[1] + 3) / 7);
        a[7] = (uint8_t)((1 * a[0] + 6 * a[1] + 3) / 7);
    } else {
        a[2] = (uint8_t)((4 * a[0] + 1 * a[1] + 2) / 5);
        a[3] = (uint8_t)((3 * a[0] + 2 * a[1] + 2) / 5);
        a[4] = (uint8_t)((2 * a[0] + 3 * a[1] + 2) / 5);
        a[5] = (uint8_t)((1 * a[0] + 4 * a[1] + 2) / 5);
        a[6] = 0;
        a[7] = 255;
    }

    uint64_t abits =
        ((uint64_t)src[2] << 0)  | ((uint64_t)src[3] << 8)  |
        ((uint64_t)src[4] << 16) | ((uint64_t)src[5] << 24) |
        ((uint64_t)src[6] << 32) | ((uint64_t)src[7] << 40);

    uint16_t c0 = (uint16_t)(src[8] | ((uint16_t)src[9] << 8));
    uint16_t c1 = (uint16_t)(src[10] | ((uint16_t)src[11] << 8));
    int pal[4][3];
    unpack_rgb565(c0, &pal[0][0], &pal[0][1], &pal[0][2]);
    unpack_rgb565(c1, &pal[1][0], &pal[1][1], &pal[1][2]);
    if (c0 > c1) {
        for (int ch = 0; ch < 3; ch++) {
            pal[2][ch] = (2 * pal[0][ch] + pal[1][ch] + 1) / 3;
            pal[3][ch] = (pal[0][ch] + 2 * pal[1][ch] + 1) / 3;
        }
    } else {
        for (int ch = 0; ch < 3; ch++) {
            pal[2][ch] = (pal[0][ch] + pal[1][ch]) >> 1;
            pal[3][ch] = 0;
        }
    }

    uint32_t cbits =
        ((uint32_t)src[12] << 0)  | ((uint32_t)src[13] << 8)  |
        ((uint32_t)src[14] << 16) | ((uint32_t)src[15] << 24);

    for (int py = 0; py < 4; py++) {
        uint8_t *row = rgba_base + (size_t)py * (size_t)stride;
        for (int px_i = 0; px_i < 4; px_i++) {
            int k = py * 4 + px_i;
            int ci = (int)((cbits >> (k * 2)) & 3u);
            int ai = (int)((abits >> (k * 3)) & 7u);
            row[px_i * 4 + 0] = (uint8_t)pal[ci][0];
            row[px_i * 4 + 1] = (uint8_t)pal[ci][1];
            row[px_i * 4 + 2] = (uint8_t)pal[ci][2];
            row[px_i * 4 + 3] = a[ai];
        }
    }
}

static void decode_bc3_block_clamped(
    const uint8_t *src, uint8_t *dst, int stride, int w, int h, int bx, int by) {
    uint8_t tmp[64];
    decode_bc3_block(src, tmp, 16);
    for (int py = 0; py < 4; py++) {
        int dy = by + py;
        if (dy >= h) break;
        uint8_t *row = dst + (size_t)dy * (size_t)stride;
        for (int px_i = 0; px_i < 4; px_i++) {
            int dx = bx + px_i;
            if (dx >= w) break;
            const uint8_t *sp = tmp + (py * 4 + px_i) * 4;
            row[dx * 4 + 0] = sp[0];
            row[dx * 4 + 1] = sp[1];
            row[dx * 4 + 2] = sp[2];
            row[dx * 4 + 3] = sp[3];
        }
    }
}

#ifndef PS5_BC3_UNIT_TEST
void *__wrap_FNA3D_CreateTexture2D(
    void *device, int32_t format, int32_t width, int32_t height,
    int32_t levelCount, uint8_t isRenderTarget) {
    if (g_bc3_static_scope > 0 &&
        format == PS5_FNA3D_FMT_COLOR &&
        isRenderTarget == 0 &&
        levelCount == 1 &&
        width >= 16 && height >= 16 &&
        (uint64_t)width * (uint64_t)height >= PS5_BC3_MIN_PIXELS) {
        void *tex = __real_FNA3D_CreateTexture2D(
            device, PS5_FNA3D_FMT_DXT5, width, height, levelCount, 0);
        if (tex != NULL) {
            bc3_table_insert(tex, width, height);
            return tex;
        }
    }
    return __real_FNA3D_CreateTexture2D(device, format, width, height, levelCount, isRenderTarget);
}

void __wrap_FNA3D_AddDisposeTexture(void *device, void *texture) {
    bc3_table_remove(texture);
    __real_FNA3D_AddDisposeTexture(device, texture);
}

void __wrap_FNA3D_SetTextureData2D(
    void *device, void *texture, int32_t x, int32_t y, int32_t w, int32_t h,
    int32_t level, void *data, int32_t dataLength) {
    if (data && level == 0 && w > 0 && h > 0 &&
        (x & 3) == 0 && (y & 3) == 0 &&
        (int64_t)dataLength >= (int64_t)w * (int64_t)h * 4LL &&
        bc3_table_contains(texture)) {
        size_t bx = ((size_t)w + 3u) / 4u;
        size_t by = ((size_t)h + 3u) / 4u;
        size_t full_bx = (size_t)w / 4u;
        size_t full_by = (size_t)h / 4u;
        size_t bc3_len = bx * by * 16u;

        if (bc3_len > tls_bc3_scratch_cap) {
            uint8_t *nb = (uint8_t *)realloc(tls_bc3_scratch, bc3_len);
            if (!nb) return;
            tls_bc3_scratch = nb;
            tls_bc3_scratch_cap = bc3_len;
        }
        uint8_t *out = tls_bc3_scratch;
        const uint8_t *src = (const uint8_t *)data;
        int stride = w * 4;
        for (size_t gy = 0; gy < full_by; gy++) {
            const uint8_t *row_ptr = src + (gy * 4u) * (size_t)stride;
            uint8_t *dst_row = out + gy * bx * 16u;
            for (size_t gx = 0; gx < full_bx; gx++) {
                encode_bc3_block(row_ptr + gx * 16u, stride, dst_row + gx * 16u);
            }
            if (full_bx < bx) {
                encode_bc3_block_clamped(src, stride, w, h, (int)(full_bx * 4u), (int)(gy * 4u), dst_row + full_bx * 16u);
            }
        }
        if (full_by < by) {
            uint8_t *dst_row = out + full_by * bx * 16u;
            for (size_t gx = 0; gx < bx; gx++) {
                encode_bc3_block_clamped(src, stride, w, h, (int)(gx * 4u), (int)(full_by * 4u), dst_row + gx * 16u);
            }
        }
        __real_FNA3D_SetTextureData2D(device, texture, x, y, w, h, 0, out, (int32_t)bc3_len);
        return;
    }
    __real_FNA3D_SetTextureData2D(device, texture, x, y, w, h, level, data, dataLength);
}

void __wrap_FNA3D_GetTextureData2D(
    void *device, void *texture, int32_t x, int32_t y, int32_t w, int32_t h,
    int32_t level, void *data, int32_t dataLength) {
    if (data && level == 0 && w > 0 && h > 0 &&
        (x & 3) == 0 && (y & 3) == 0 &&
        (int64_t)dataLength >= (int64_t)w * (int64_t)h * 4LL &&
        bc3_table_contains(texture)) {
        size_t bx = ((size_t)w + 3u) / 4u;
        size_t by = ((size_t)h + 3u) / 4u;
        size_t full_bx = (size_t)w / 4u;
        size_t full_by = (size_t)h / 4u;
        size_t bc3_len = bx * by * 16u;
        uint8_t *tmp = (uint8_t *)malloc(bc3_len);
        if (tmp) {
            __real_FNA3D_GetTextureData2D(device, texture, x, y, w, h, 0, tmp, (int32_t)bc3_len);
            uint8_t *dst = (uint8_t *)data;
            int stride = w * 4;
            for (size_t gy = 0; gy < full_by; gy++) {
                uint8_t *row_ptr = dst + (gy * 4u) * (size_t)stride;
                const uint8_t *src_row = tmp + gy * bx * 16u;
                for (size_t gx = 0; gx < full_bx; gx++) {
                    decode_bc3_block(src_row + gx * 16u, row_ptr + gx * 16u, stride);
                }
                if (full_bx < bx) {
                    decode_bc3_block_clamped(src_row + full_bx * 16u, dst, stride, w, h, (int)(full_bx * 4u), (int)(gy * 4u));
                }
            }
            if (full_by < by) {
                const uint8_t *src_row = tmp + full_by * bx * 16u;
                for (size_t gx = 0; gx < bx; gx++) {
                    decode_bc3_block_clamped(src_row + gx * 16u, dst, stride, w, h, (int)(gx * 4u), (int)(full_by * 4u));
                }
            }
            free(tmp);
            return;
        }
    }
    __real_FNA3D_GetTextureData2D(device, texture, x, y, w, h, level, data, dataLength);
}
#endif
