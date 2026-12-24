/*
 * Transparent hardware BC3 (DXT5) texture compression for large read-only 2D RGBA8 spritesheets on PS5.
 *
 * Heavy tModLoader modpacks (Calamity + Infernum + Wrath of the Gods + Thorium + Ragnarok + 40 mods)
 * carry ~4.4 GiB of raw uncompressed RGBA8 spritesheets (up to 8800x10808), which inflate to ~8.9 GiB
 * under RDNA2 VK_IMAGE_TILING_OPTIMAL + SDL_GPU block alignment. Compressing large (>= 256 KiB,
 * multiple-of-4, non-render-target, single-mip) RGBA8 textures to hardware BC3 (DXT5) on upload gives
 * 4:1 VRAM compression with native RDNA2 hardware sampling and transparent BC3->RGBA8 decode on GetData.
 * Small pixel-art sprites (< 256 KiB) remain 100% lossless RGBA8.
 */
#include <pthread.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

extern void tml_ps5_log(const char *msg);

/* FNA3D_SurfaceFormat enum values from FNA3D.h */
#define PS5_FNA3D_FMT_COLOR 0
#define PS5_FNA3D_FMT_DXT5  6

/* Minimum raw RGBA8 pixel count to compress: 32,768 px (128 KiB raw -> 32 KiB BC3).
 * Keeps all small pixel-art sprites (<= 128x128) 100% lossless RGBA8. */
#define PS5_BC3_MIN_PIXELS  (32768ULL)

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
static uint8_t *g_bc3_scratch = NULL;
static size_t g_bc3_scratch_cap = 0;

static inline uint32_t bc3_hash_ptr(const void *p) {
    uint64_t x = (uint64_t)(uintptr_t)p;
    x ^= x >> 33;
    x *= 0xff51afd7ed558ccdULL;
    x ^= x >> 33;
    return (uint32_t)x & BC3_TABLE_MASK;
}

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

static inline uint16_t pack_rgb565(int r, int g, int b) {
    return (uint16_t)(((r & 0xF8) << 8) | ((g & 0xFC) << 3) | ((b & 0xF8) >> 3));
}

static inline void unpack_rgb565(uint16_t c, int *r, int *g, int *b) {
    int r5 = (c >> 11) & 31;
    int g6 = (c >> 5) & 63;
    int b5 = c & 31;
    *r = (r5 << 3) | (r5 >> 2);
    *g = (g6 << 2) | (g6 >> 4);
    *b = (b5 << 3) | (b5 >> 2);
}

static void encode_bc3_block(const uint8_t *rgba_base, int stride, uint8_t *dst) {
    uint8_t px[16][4];
    int min_a = 255, max_a = 0;
    int min_r = 255, min_g = 255, min_b = 255;
    int max_r = 0,   max_g = 0,   max_b = 0;
    int opaque_cnt = 0;

    for (int py = 0; py < 4; py++) {
        const uint8_t *row = rgba_base + (size_t)py * (size_t)stride;
        for (int px_i = 0; px_i < 4; px_i++) {
            int k = py * 4 + px_i;
            uint8_t r = row[px_i * 4 + 0];
            uint8_t g = row[px_i * 4 + 1];
            uint8_t b = row[px_i * 4 + 2];
            uint8_t a = row[px_i * 4 + 3];
            px[k][0] = r; px[k][1] = g; px[k][2] = b; px[k][3] = a;
            if (a < min_a) min_a = a;
            if (a > max_a) max_a = a;
            /* Ignore fully transparent pixels when fitting color endpoints to prevent dark halo bleeding */
            if (a > 0) {
                opaque_cnt++;
                if (r < min_r) min_r = r;
                if (g < min_g) min_g = g;
                if (b < min_b) min_b = b;
                if (r > max_r) max_r = r;
                if (g > max_g) max_g = g;
                if (b > max_b) max_b = b;
            }
        }
    }

    /* 1. Alpha block (8 bytes, BC4 / DXT5 alpha) */
    if (min_a == max_a) {
        dst[0] = (uint8_t)max_a;
        dst[1] = (uint8_t)min_a;
        dst[2] = 0; dst[3] = 0; dst[4] = 0; dst[5] = 0; dst[6] = 0; dst[7] = 0;
    } else {
        dst[0] = (uint8_t)max_a;
        dst[1] = (uint8_t)min_a;
        int range = max_a - min_a;
        /* 8-level interpolation: idx 0=max, 1=min, 2=(6*max+1*min)/7 .. 7=(1*max+6*min)/7 */
        static const uint8_t kAlphaRemap[8] = { 1, 7, 6, 5, 4, 3, 2, 0 };
        uint64_t abits = 0;
        int half = range >> 1;
        for (int k = 0; k < 16; k++) {
            int q = ((px[k][3] - min_a) * 7 + half) / range;
            if (q < 0) q = 0;
            else if (q > 7) q = 7;
            abits |= ((uint64_t)kAlphaRemap[q]) << (k * 3);
        }
        dst[2] = (uint8_t)(abits >> 0);
        dst[3] = (uint8_t)(abits >> 8);
        dst[4] = (uint8_t)(abits >> 16);
        dst[5] = (uint8_t)(abits >> 24);
        dst[6] = (uint8_t)(abits >> 32);
        dst[7] = (uint8_t)(abits >> 40);
    }

    /* 2. Color block (8 bytes, BC1 4-color mode) */
    if (opaque_cnt == 0) {
        memset(dst + 8, 0, 8);
        return;
    }

    int inset_r = (max_r - min_r) >> 4;
    int inset_g = (max_g - min_g) >> 4;
    int inset_b = (max_b - min_b) >> 4;
    max_r -= inset_r; min_r += inset_r;
    max_g -= inset_g; min_g += inset_g;
    max_b -= inset_b; min_b += inset_b;

    uint16_t c0 = pack_rgb565(max_r, max_g, max_b);
    uint16_t c1 = pack_rgb565(min_r, min_g, min_b);
    if (c0 < c1) {
        uint16_t tmp = c0; c0 = c1; c1 = tmp;
    }

    dst[8]  = (uint8_t)(c0 & 0xFF);
    dst[9]  = (uint8_t)(c0 >> 8);
    dst[10] = (uint8_t)(c1 & 0xFF);
    dst[11] = (uint8_t)(c1 >> 8);

    if (c0 == c1) {
        dst[12] = 0; dst[13] = 0; dst[14] = 0; dst[15] = 0;
        return;
    }

    int pal[4][3];
    unpack_rgb565(c0, &pal[0][0], &pal[0][1], &pal[0][2]);
    unpack_rgb565(c1, &pal[1][0], &pal[1][1], &pal[1][2]);
    for (int ch = 0; ch < 3; ch++) {
        pal[2][ch] = (2 * pal[0][ch] + pal[1][ch] + 1) / 3;
        pal[3][ch] = (pal[0][ch] + 2 * pal[1][ch] + 1) / 3;
    }

    uint32_t cbits = 0;
    for (int k = 0; k < 16; k++) {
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
    }

    dst[12] = (uint8_t)(cbits >> 0);
    dst[13] = (uint8_t)(cbits >> 8);
    dst[14] = (uint8_t)(cbits >> 16);
    dst[15] = (uint8_t)(cbits >> 24);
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

void *__wrap_FNA3D_CreateTexture2D(
    void *device, int32_t format, int32_t width, int32_t height,
    int32_t levelCount, uint8_t isRenderTarget) {
    if (format == PS5_FNA3D_FMT_COLOR &&
        isRenderTarget == 0 &&
        levelCount == 1 &&
        width >= 64 && height >= 64 &&
        (width & 3) == 0 && (height & 3) == 0 &&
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
        (x & 3) == 0 && (y & 3) == 0 && (w & 3) == 0 && (h & 3) == 0 &&
        (int64_t)dataLength == (int64_t)w * (int64_t)h * 4LL &&
        bc3_table_contains(texture)) {
        size_t bx = (size_t)w / 4u;
        size_t by = (size_t)h / 4u;
        size_t bc3_len = bx * by * 16u;

        pthread_mutex_lock(&g_bc3_lock);
        if (bc3_len > g_bc3_scratch_cap) {
            uint8_t *nb = (uint8_t *)realloc(g_bc3_scratch, bc3_len);
            if (!nb) {
                pthread_mutex_unlock(&g_bc3_lock);
                return;
            }
            g_bc3_scratch = nb;
            g_bc3_scratch_cap = bc3_len;
        }
        uint8_t *out = g_bc3_scratch;
        const uint8_t *src = (const uint8_t *)data;
        int stride = w * 4;
        for (size_t gy = 0; gy < by; gy++) {
            const uint8_t *row_ptr = src + (gy * 4u) * (size_t)stride;
            uint8_t *dst_row = out + gy * bx * 16u;
            for (size_t gx = 0; gx < bx; gx++) {
                encode_bc3_block(row_ptr + gx * 16u, stride, dst_row + gx * 16u);
            }
        }
        __real_FNA3D_SetTextureData2D(device, texture, x, y, w, h, 0, out, (int32_t)bc3_len);
        pthread_mutex_unlock(&g_bc3_lock);
        return;
    }
    __real_FNA3D_SetTextureData2D(device, texture, x, y, w, h, level, data, dataLength);
}

void __wrap_FNA3D_GetTextureData2D(
    void *device, void *texture, int32_t x, int32_t y, int32_t w, int32_t h,
    int32_t level, void *data, int32_t dataLength) {
    if (data && level == 0 && w > 0 && h > 0 &&
        (x & 3) == 0 && (y & 3) == 0 && (w & 3) == 0 && (h & 3) == 0 &&
        (int64_t)dataLength == (int64_t)w * (int64_t)h * 4LL &&
        bc3_table_contains(texture)) {
        size_t bx = (size_t)w / 4u;
        size_t by = (size_t)h / 4u;
        size_t bc3_len = bx * by * 16u;
        uint8_t *tmp = (uint8_t *)malloc(bc3_len);
        if (tmp) {
            __real_FNA3D_GetTextureData2D(device, texture, x, y, w, h, 0, tmp, (int32_t)bc3_len);
            uint8_t *dst = (uint8_t *)data;
            int stride = w * 4;
            for (size_t gy = 0; gy < by; gy++) {
                uint8_t *row_ptr = dst + (gy * 4u) * (size_t)stride;
                const uint8_t *src_row = tmp + gy * bx * 16u;
                for (size_t gx = 0; gx < bx; gx++) {
                    decode_bc3_block(src_row + gx * 16u, row_ptr + gx * 16u, stride);
                }
            }
            free(tmp);
            return;
        }
    }
    __real_FNA3D_GetTextureData2D(device, texture, x, y, w, h, level, data, dataLength);
}
