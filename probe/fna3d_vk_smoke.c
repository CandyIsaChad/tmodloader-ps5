/*
 * Live PS5 14.00 smoke test for SDL3 + FNA3D (SDL_GPU Vulkan on RADV) + FAudio + USB KBM.
 */
#define VK_NO_PROTOTYPES
#include <SDL3/SDL.h>
#include <SDL3/SDL_vulkan.h>
#include <vulkan/vulkan.h>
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
extern VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL vk_icdGetInstanceProcAddr(VkInstance instance, const char *pName);
VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL vkGetInstanceProcAddr(VkInstance instance, const char *pName) {
    return vk_icdGetInstanceProcAddr(instance, pName);
}

static FILE *g_fp = NULL;
static void slog(const char *msg) {
    sceKernelDebugOutText(0, "[FNA3D_SMOKE] ");
    sceKernelDebugOutText(0, msg);
    sceKernelDebugOutText(0, "\n");
    if (g_fp) { fprintf(g_fp, "%s\n", msg); fflush(g_fp); }
}

static void fna_log_info(const char *msg)  { char b[512]; snprintf(b, sizeof(b), "[FNA3D INFO] %s", msg ? msg : ""); slog(b); }
static void fna_log_warn(const char *msg)  { char b[512]; snprintf(b, sizeof(b), "[FNA3D WARN] %s", msg ? msg : ""); slog(b); }
static void fna_log_err(const char *msg)   { char b[512]; snprintf(b, sizeof(b), "[FNA3D ERR ] %s", msg ? msg : ""); slog(b); }
static void sdl_log_cb(void *ud, int cat, SDL_LogPriority pri, const char *msg) {
    (void)ud;
    char b[512];
    snprintf(b, sizeof(b), "[SDL %d/%d] %s", cat, (int)pri, msg ? msg : "");
    slog(b);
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

    SDL_SetLogPriorities(SDL_LOG_PRIORITY_VERBOSE);
    SDL_SetLogOutputFunction(sdl_log_cb, NULL);
    FNA3D_HookLogFunctions(fna_log_info, fna_log_warn, fna_log_err);

    slog("=== FNA3D + SDL3 + RADV Vulkan Smoke Test ===");
    if (!SDL_Init(SDL_INIT_VIDEO | SDL_INIT_AUDIO | SDL_INIT_GAMEPAD)) {
        char buf[256];
        snprintf(buf, sizeof(buf), "FAIL: SDL_Init: %s", SDL_GetError());
        slog(buf);
        return 1;
    }
    slog("SDL_Init(VIDEO|AUDIO|GAMEPAD): PASS");

    /* Direct RADV Vulkan suitability diagnostic */
    {
        PFN_vkCreateInstance pCreateInst = (PFN_vkCreateInstance)vk_icdGetInstanceProcAddr(VK_NULL_HANDLE, "vkCreateInstance");
        const char *iexts[] = { "VK_KHR_surface", "VK_KHR_display" };
        VkApplicationInfo app = { .sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .apiVersion = VK_API_VERSION_1_2 };
        VkInstanceCreateInfo ici = { .sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &app, .enabledExtensionCount = 2, .ppEnabledExtensionNames = iexts };
        VkInstance inst = VK_NULL_HANDLE;
        VkResult r = pCreateInst ? pCreateInst(&ici, NULL, &inst) : -99;
        char b[256];
        snprintf(b, sizeof(b), "VK diag: createInst=%d inst=%p", (int)r, (void*)inst);
        slog(b);
        if (r == VK_SUCCESS && inst) {
            PFN_vkEnumeratePhysicalDevices pEnum = (PFN_vkEnumeratePhysicalDevices)vk_icdGetInstanceProcAddr(inst, "vkEnumeratePhysicalDevices");
            PFN_vkGetPhysicalDeviceProperties pProps = (PFN_vkGetPhysicalDeviceProperties)vk_icdGetInstanceProcAddr(inst, "vkGetPhysicalDeviceProperties");
            PFN_vkGetPhysicalDeviceFeatures pFeats = (PFN_vkGetPhysicalDeviceFeatures)vk_icdGetInstanceProcAddr(inst, "vkGetPhysicalDeviceFeatures");
            PFN_vkEnumerateDeviceExtensionProperties pExts = (PFN_vkEnumerateDeviceExtensionProperties)vk_icdGetInstanceProcAddr(inst, "vkEnumerateDeviceExtensionProperties");
            PFN_vkGetPhysicalDeviceQueueFamilyProperties pQ = (PFN_vkGetPhysicalDeviceQueueFamilyProperties)vk_icdGetInstanceProcAddr(inst, "vkGetPhysicalDeviceQueueFamilyProperties");
            PFN_vkDestroyInstance pDestroy = (PFN_vkDestroyInstance)vk_icdGetInstanceProcAddr(inst, "vkDestroyInstance");
            uint32_t pc = 1; VkPhysicalDevice pd = VK_NULL_HANDLE;
            VkResult er = pEnum(inst, &pc, &pd);
            snprintf(b, sizeof(b), "VK diag: enumPhys=%d count=%u pd=%p", (int)er, pc, (void*)pd);
            slog(b);
            if (pc > 0 && pd) {
                VkPhysicalDeviceProperties dp; memset(&dp, 0, sizeof(dp)); pProps(pd, &dp);
                VkPhysicalDeviceFeatures df; memset(&df, 0, sizeof(df)); pFeats(pd, &df);
                snprintf(b, sizeof(b), "VK diag: GPU='%s' api=0x%x indBlend=%u cubeArr=%u depthClamp=%u clipDist=%u drawInd=%u sampleShade=%u aniso=%u",
                         dp.deviceName, dp.apiVersion, df.independentBlend, df.imageCubeArray, df.depthClamp,
                         df.shaderClipDistance, df.drawIndirectFirstInstance, df.sampleRateShading, df.samplerAnisotropy);
                slog(b);
                uint32_t ec = 0; pExts(pd, NULL, &ec, NULL);
                VkExtensionProperties *ep = (VkExtensionProperties*)calloc(ec, sizeof(*ep));
                pExts(pd, NULL, &ec, ep);
                int hasSwap = 0, hasMaint1 = 0;
                for (uint32_t i = 0; i < ec; i++) {
                    if (strcmp(ep[i].extensionName, "VK_KHR_swapchain") == 0) hasSwap = 1;
                    if (strcmp(ep[i].extensionName, "VK_KHR_maintenance1") == 0) hasMaint1 = 1;
                }
                free(ep);
                uint32_t qc = 0; pQ(pd, &qc, NULL);
                VkQueueFamilyProperties qp[8]; memset(qp, 0, sizeof(qp)); if (qc > 8) qc = 8; pQ(pd, &qc, qp);
                snprintf(b, sizeof(b), "VK diag: exts=%u KHR_swapchain=%d KHR_maintenance1=%d queues=%u q0flags=0x%x",
                         ec, hasSwap, hasMaint1, qc, qc ? qp[0].queueFlags : 0u);
                slog(b);
            }
            if (pDestroy) pDestroy(inst, NULL);
        }
    }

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
