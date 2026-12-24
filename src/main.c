/*
 * tModLoader PS5 - Native CoreCLR + RADV Vulkan + SDL3/FNA3D Host (PPSA99420)
 */
#include <ps5platform/context.h>
#include <ps5platform/fp.h>
#include <ps5platform/heap.h>
#include <ps5platform/kernel.h>
#include <ps5platform/klog.h>

#include <dirent.h>
#include <errno.h>
#include <stdarg.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

extern int sceSystemServiceHideSplashScreen(void);
extern int sceSystemServiceLoadExec(const char *path, const char *const *argv);
extern int sceNetInit(void);
extern int sceNetPoolCreate(const char *name, int size, int flags);
extern int sceKernelUsleep(uint32_t usec);

/* CoreCLR static host entry points (from libcoreclr_static.a) */
typedef void (*coreclr_error_writer_cb)(const char *message);
extern int coreclr_set_error_writer(coreclr_error_writer_cb error_writer);
extern int coreclr_initialize(
    const char *exePath,
    const char *appDomainFriendlyName,
    int propertyCount,
    const char **propertyKeys,
    const char **propertyValues,
    void **hostHandle,
    unsigned int *domainId
);
extern int coreclr_create_delegate(
    void *hostHandle,
    unsigned int domainId,
    const char *entryPointAssemblyName,
    const char *entryPointTypeName,
    const char *entryPointMethodName,
    void **delegate
);
extern int coreclr_shutdown_2(void *hostHandle, unsigned int domainId, int *latchedExitCode);

/* Forward RADV ICD entry point as standard vkGetInstanceProcAddr for any callers */
extern void *vk_icdGetInstanceProcAddr(void *instance, const char *pName);
void *vkGetInstanceProcAddr(void *instance, const char *pName) {
    return vk_icdGetInstanceProcAddr(instance, pName);
}

static FILE *g_log_fp = NULL;

void tml_ps5_log(const char *msg) {
    if (!msg) return;
    sceKernelDebugOutText(0, "[TML_PS5] ");
    sceKernelDebugOutText(0, msg);
    sceKernelDebugOutText(0, "\n");
    if (g_log_fp) {
        fprintf(g_log_fp, "%s\n", msg);
        fflush(g_log_fp);
    }
}

static void logf(const char *fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    tml_ps5_log(buf);
}

static void clr_err_writer(const char *msg) {
    logf("[CLR ERR] %s", msg ? msg : "(null)");
}

void tml_get_native_screen_pixels(int *w, int *h, float *scale) {
    if (w) *w = 1920;
    if (h) *h = 1080;
    if (scale) *scale = 1.0f;
}

int tml_get_available_memory_mb(void) {
    size_t dmem = (size_t)sceKernelGetDirectMemorySize();
    return (int)(dmem / (1024ULL * 1024ULL));
}

int tml_trim_native_memory(void) {
    ps5_heap_trim();
    return tml_get_available_memory_mb();
}

static void mkdir_p(const char *path) {
    char tmp[512];
    snprintf(tmp, sizeof(tmp), "%s", path);
    for (char *p = tmp + 1; *p; p++) {
        if (*p == '/') {
            *p = '\0';
            mkdir(tmp, 0777);
            chmod(tmp, 0777);
            *p = '/';
        }
    }
    mkdir(tmp, 0777);
    chmod(tmp, 0777);
}

static char *build_tpa_list(const char *dotnet_dir, int *out_count) {
    size_t cap = 65536;
    size_t len = 0;
    char *buf = (char *)malloc(cap);
    if (!buf) return NULL;
    buf[0] = '\0';
    int count = 0;

    DIR *d = opendir(dotnet_dir);
    if (!d) {
        logf("ERROR: opendir(%s) failed errno=%d", dotnet_dir, errno);
        free(buf);
        return NULL;
    }
    struct dirent *ent;
    while ((ent = readdir(d)) != NULL) {
        size_t nlen = strlen(ent->d_name);
        if (nlen < 5 || strcasecmp(ent->d_name + nlen - 4, ".dll") != 0) continue;
        char full[512];
        int flen = snprintf(full, sizeof(full), "%s/%s", dotnet_dir, ent->d_name);
        if (flen <= 0) continue;
        if (len + (size_t)flen + 2 >= cap) {
            cap *= 2;
            char *nb = (char *)realloc(buf, cap);
            if (!nb) { closedir(d); free(buf); return NULL; }
            buf = nb;
        }
        if (len > 0) buf[len++] = ':';
        memcpy(buf + len, full, (size_t)flen);
        len += (size_t)flen;
        buf[len] = '\0';
        count++;
    }
    closedir(d);
    if (out_count) *out_count = count;
    return buf;
}

void catchReturnFromMain(int status) {
    logf("Exiting cleanly (status=%d)...", status);
    fflush(NULL);
    if (g_log_fp) {
        fclose(g_log_fp);
        g_log_fp = NULL;
    }
    chmod("/app0/tml_ps5.log", 0666);
    (void)sceSystemServiceLoadExec("exit", NULL);
    for (;;) {
        sceKernelUsleep(100000);
    }
}

typedef int (*managed_ps5_main_fn)(const char *data_dir, const char *app_dir, void *log_cb);

int main(int argc, char **argv) {
    (void)argc;
    (void)argv;

    ps5_fp_ieee();
    ps5_klog_capture_stderr("[TML_PS5] ");
    sceSystemServiceHideSplashScreen();

    mkdir_p("/app0/tmp");
    mkdir_p("/data/tmodloader/Terraria/Content");
    mkdir_p("/data/tmodloader/tModLoader");
    mkdir_p("/data/tmodloader/Players");
    mkdir_p("/data/tmodloader/Worlds");
    mkdir_p("/data/tmodloader/Mods");

    g_log_fp = fopen("/app0/tml_ps5.log", "w");
    if (g_log_fp) chmod("/app0/tml_ps5.log", 0666);

    logf("=== tModLoader PS5 Native Host Boot ===");
    logf("DMEM=%d MiB", tml_get_available_memory_mb());

    int net_rc = sceNetInit();
    int pool_id = sceNetPoolCreate("tml_net", 256 * 1024, 0);
    logf("NET: sceNetInit=0x%x pool=%d", (unsigned)net_rc, pool_id);

    /* Configure runtime & rendering environment */
    setenv("HOME", "/data/tmodloader", 1);
    setenv("XDG_DATA_HOME", "/data/tmodloader", 1);
    setenv("TMPDIR", "/app0/tmp", 1);
    setenv("SSL_CERT_FILE", "/app0/certs/ca-bundle.crt", 1);
    setenv("DOTNET_EnableWriteXorExecute", "0", 1);
    setenv("DOTNET_EnableDiagnostics", "0", 1);
    setenv("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "1", 1);
    setenv("DOTNET_GCHeapHardLimit", "0x200000000", 1); /* 8 GiB GC cap inside 11.4 GiB DMEM */
    setenv("SDL_VIDEO_DRIVER", "ps5", 1);
    setenv("SDL_AUDIO_DRIVER", "ps5", 1);
    setenv("FNA3D_FORCE_DRIVER", "SDL", 1);
    setenv("SDL_GPU_DRIVER", "vulkan", 1);
    setenv("MESA_SHADER_CACHE_DIR", "/app0/radv-shader-cache", 1);

    int tpa_count = 0;
    char *tpa = build_tpa_list("/app0/dotnet", &tpa_count);
    if (!tpa || tpa_count == 0) {
        logf("FATAL: No .NET assemblies found in /app0/dotnet!");
        return 1;
    }
    logf("TPA: %d assemblies discovered in /app0/dotnet", tpa_count);

    coreclr_set_error_writer(clr_err_writer);

    const char *keys[] = {
        "TRUSTED_PLATFORM_ASSEMBLIES",
        "APP_PATHS",
        "NATIVE_DLL_SEARCH_DIRECTORIES",
        "System.Globalization.Invariant",
    };
    const char *vals[] = {
        tpa,
        "/app0/dotnet:/data/tmodloader/tModLoader",
        "/app0/dotnet:/app0",
        "true",
    };

    void *host_handle = NULL;
    unsigned int domain_id = 0;
    logf("Calling coreclr_initialize...");
    int hr = coreclr_initialize(
        "/app0/eboot.bin",
        "tModLoaderPS5",
        (int)(sizeof(keys) / sizeof(keys[0])),
        keys,
        vals,
        &host_handle,
        &domain_id
    );
    free(tpa);
    logf("coreclr_initialize returned hr=0x%08x domain=%u", (unsigned)hr, domain_id);
    if (hr < 0 || !host_handle) {
        logf("FATAL: CoreCLR failed to initialize.");
        return 2;
    }

    managed_ps5_main_fn entry = NULL;
    hr = coreclr_create_delegate(
        host_handle,
        domain_id,
        "ManagedPs5Host",
        "ManagedPs5Host.Ps5Entry",
        "RunMain",
        (void **)&entry
    );
    logf("coreclr_create_delegate returned hr=0x%08x entry=%p", (unsigned)hr, (void *)entry);
    if (hr < 0 || !entry) {
        logf("FATAL: Could not bind ManagedPs5Host.Ps5Entry.RunMain.");
        return 3;
    }

    int rc = entry("/data/tmodloader", "/app0", (void *)&tml_ps5_log);
    logf("ManagedPs5Host.Ps5Entry.RunMain returned %d", rc);

    int latched = 0;
    coreclr_shutdown_2(host_handle, domain_id, &latched);
    return rc;
}
