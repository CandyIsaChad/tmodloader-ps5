/*
 * Live PS5 14.00 smoke test for SDL3 + FNA3D (SDL_GPU Vulkan on RADV) + FAudio + USB KBM.
 */
#include <SDL3/SDL.h>
#include <FNA3D.h>
#include <ps5platform/fp.h>
#include <ps5platform/klog.h>

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>

extern int sceSystemServiceHideSplashScreen(void);
extern int sceSystemServiceLoadExec(const char *path, const char *const *argv);
extern int sceKernelUsleep(unsigned int usec);
extern void *vk_icdGetInstanceProcAddr(void *instance, const char *pName);
void *vkGetInstanceProcAddr(void *instance, const char *pName) {
    return vk_icdGetInstanceProcAddr(instance, pName);
}

static FILE *g_fp = NULL;
static void slog(const char *msg) {
    sceKernelDebugOutText(0, "[FNA3D_SMOKE] ");
    sceKernelDebugOutText(0, msg);
    sceKernelDebugOutText(0, "\n");
    if (g_fp) { fprintf(g_fp, "%s\n", msg); fflush(g_fp); }
}

void catchReturnFromMain(int status) {
    (void)status;
    fflush(NULL);
    if (g_fp) { fclose(g_fp); g_fp = NULL; }
    chmod("/app0/fna3d_smoke.txt", 0666);
    (void)sceSystemServiceLoadExec("exit", NULL);
    for (;;) sceKernelUsleep(100000);
}

int main(int argc, char **argv) {
    (void)argc; (void)argv;
    ps5_fp_ieee();
    ps5_klog_capture_stderr("[FNA3D_SMOKE] ");
    sceSystemServiceHideSplashScreen();

    g_fp = fopen("/app0/fna3d_smoke.txt", "w");
    if (g_fp) chmod("/app0/fna3d_smoke.txt", 0666);

    setenv("SDL_VIDEO_DRIVER", "ps5", 1);
    setenv("SDL_AUDIO_DRIVER", "ps5", 1);
    setenv("FNA3D_FORCE_DRIVER", "SDL", 1);
    setenv("SDL_GPU_DRIVER", "vulkan", 1);
    setenv("MESA_SHADER_CACHE_DIR", "/app0/radv-shader-cache", 1);

    slog("=== FNA3D + SDL3 + RADV Vulkan Smoke Test ===");
    if (!SDL_Init(SDL_INIT_VIDEO | SDL_INIT_AUDIO | SDL_INIT_GAMEPAD)) {
        char buf[256];
        snprintf(buf, sizeof(buf), "FAIL: SDL_Init: %s", SDL_GetError());
        slog(buf);
        return 1;
    }
    slog("SDL_Init(VIDEO|AUDIO|GAMEPAD): PASS");

    Uint32 flags = FNA3D_PrepareWindowAttributes();
    SDL_Window *win = SDL_CreateWindow("tModLoader PS5", 1920, 1080, flags | SDL_WINDOW_VULKAN);
    if (!win) {
        char buf[256];
        snprintf(buf, sizeof(buf), "FAIL: SDL_CreateWindow: %s", SDL_GetError());
        slog(buf);
        return 2;
    }
    slog("SDL_CreateWindow(1920x1080): PASS");

    FNA3D_PresentationParameters pp;
    memset(&pp, 0, sizeof(pp));
    pp.backBufferWidth = 1920;
    pp.backBufferHeight = 1080;
    pp.backBufferFormat = FNA3D_SURFACEFORMAT_COLOR;
    pp.deviceWindowHandle = win;
    pp.isFullScreen = 1;
    pp.depthStencilFormat = FNA3D_DEPTHFORMAT_D24S8;
    pp.presentationInterval = FNA3D_PRESENTINTERVAL_ONE;

    FNA3D_Device *dev = FNA3D_CreateDevice(&pp, 0);
    if (!dev) {
        char buf[256];
        snprintf(buf, sizeof(buf), "FAIL: FNA3D_CreateDevice: %s", SDL_GetError());
        slog(buf);
        return 3;
    }
    char info[256];
    snprintf(info, sizeof(info), "FNA3D_CreateDevice(SDL_GPU Vulkan on RADV): PASS (dev=%p)", (void *)dev);
    slog(info);

    for (int f = 0; f < 45; f++) {
        SDL_Event ev;
        while (SDL_PollEvent(&ev)) {
            if (ev.type == SDL_EVENT_KEY_DOWN || ev.type == SDL_EVENT_MOUSE_MOTION || ev.type == SDL_EVENT_MOUSE_BUTTON_DOWN) {
                char eb[128];
                snprintf(eb, sizeof(eb), "INPUT event type=0x%x", ev.type);
                slog(eb);
            }
        }
        FNA3D_Vec4 col = { 0.27f, 0.57f, 0.92f, 1.0f }; /* Terraria sky blue */
        FNA3D_Clear(dev, FNA3D_CLEAROPTIONS_TARGET, &col, 1.0f, 0);
        FNA3D_SwapBuffers(dev, NULL, NULL, win);
    }
    slog("Presented 45 Vulkan frames via FNA3D -> SDL_GPU -> RADV: PASS!");

    FNA3D_DestroyDevice(dev);
    SDL_DestroyWindow(win);
    SDL_Quit();
    slog("=== FNA3D SMOKE COMPLETE ===");
    return 0;
}
