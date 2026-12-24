/*
 * tModLoader PS5 - Native CoreCLR + RADV Vulkan + SDL3/FNA3D Host (PPSA99420)
 */
#include <ps5platform/context.h>
#include <ps5platform/fp.h>
#include <ps5platform/heap.h>
#include <ps5platform/kernel.h>
#include <ps5platform/klog.h>

#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdarg.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <unistd.h>

extern int sceSystemServiceHideSplashScreen(void);
extern int sceSystemServiceLoadExec(const char *path, const char *const *argv);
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

/* PS5 Direct-Memory VM allocator (compiled into CoreCLR minipal) */
extern void *ps5_vmem_alloc(void *preferred_addr, size_t size, int posix_prot, uintptr_t near_anchor);
extern void *ps5_vmem_reserve_in_range(uintptr_t range_start, uintptr_t range_end, size_t size);
extern bool  ps5_vmem_commit(void *addr, size_t size, int posix_prot);
extern bool  ps5_vmem_protect(void *addr, size_t size, int posix_prot);
extern bool  ps5_vmem_release(void *addr, size_t size);

void *tml_ps5_alloc_rwx(size_t size) {
    /* Allocate near main/CoreCLR code so x86-64 rel32 jumps/calls always reach */
    return ps5_vmem_alloc(NULL, size, 7 /* PROT_READ|PROT_WRITE|PROT_EXEC */, (uintptr_t)&tml_ps5_alloc_rwx);
}

void *tml_ps5_alloc_rwx_in_range(uintptr_t low, uintptr_t high, size_t size) {
    void *base = ps5_vmem_reserve_in_range(low, high, size);
    if (!base) return NULL;
    if (!ps5_vmem_commit(base, size, 7 /* PROT_READ|PROT_WRITE|PROT_EXEC */)) {
        ps5_vmem_release(base, size);
        return NULL;
    }
    return base;
}

void tml_ps5_free_rwx(void *addr, size_t size) {
    if (addr && size) ps5_vmem_release(addr, size);
}

uint8_t tml_ps5_patch_data(void *target, const void *data, size_t len, uint8_t is_exec, void *backup) {
    if (!target || !data || len == 0) return 1;
    if (backup) memcpy(backup, target, len);
    int prot = is_exec ? 7 : 3; /* RWX or RW */
    (void)ps5_vmem_protect(target, len, prot);
    memcpy(target, data, len);
    return 1;
}

size_t tml_ps5_readable_size(void *start, size_t guess) {
    if (!start || (uintptr_t)start < 0x10000ULL || guess == 0) return 0;
    void *qstart = NULL;
    void *qend = NULL;
    uint32_t qprot = 0;
    if (sceKernelQueryMemoryProtection(start, &qstart, &qend, &qprot) == 0 && qend > start) {
        size_t avail = (uintptr_t)qend - (uintptr_t)start;
        return avail < guess ? avail : guess;
    }
    return guess;
}

extern void *pal_ps5_lookup_static_module(const char *name);

void *ps5_pinvoke_mmap(void *addr, size_t len, int prot, int flags, int fd, int64_t off) {
    (void)flags; (void)off;
    if (fd != -1) return (void *)(intptr_t)-1;
    uintptr_t anchor = (prot & 4 /* PROT_EXEC */) ? (uintptr_t)&ps5_pinvoke_mmap : 0;
    void *p = ps5_vmem_alloc(addr, len, prot, anchor);
    return p ? p : (void *)(intptr_t)-1;
}

int ps5_pinvoke_mprotect(void *addr, size_t len, int prot) {
    return ps5_vmem_protect(addr, len, prot) ? 0 : -1;
}

int ps5_pinvoke_munmap(void *addr, size_t len) {
    return ps5_vmem_release(addr, len) ? 0 : -1;
}

int ps5_pinvoke_getpagesize(void) {
    return 16384;
}

long ps5_pinvoke_sysconf(int name) {
    if (name == _SC_PAGESIZE) return 16384;
    if (name == _SC_NPROCESSORS_ONLN || name == _SC_NPROCESSORS_CONF) return 16;
    return sysconf(name);
}

void *ps5_pinvoke_dlopen(const char *path, int flags) {
    (void)flags;
    return pal_ps5_lookup_static_module(path);
}

int ps5_pinvoke_dlclose(void *handle) {
    (void)handle;
    return 0;
}

int tml_trim_native_memory(void) {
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

extern void _start(void);

static void write_str_fd(int fd, const char *s) {
    size_t n = 0;
    while (s[n]) n++;
    (void)write(fd, s, n);
}

static void write_hex_fd(int fd, uint64_t v) {
    static const char kHex[] = "0123456789abcdef";
    char buf[19];
    buf[0] = '0'; buf[1] = 'x';
    for (int i = 0; i < 16; i++) {
        buf[2 + i] = kHex[(v >> ((15 - i) * 4)) & 0xF];
    }
    buf[18] = '\0';
    write_str_fd(fd, buf);
}

static void ps5_crash_handler(int sig, siginfo_t *info, void *uctx) {
    int fd = open("/app0/crash_rip.txt", O_WRONLY | O_CREAT | O_TRUNC, 0666);
    if (fd >= 0) {
        uintptr_t base = (uintptr_t)&_start & ~(uintptr_t)0x3FFFULL;
        ucontext_t *uc = (ucontext_t *)uctx;
        uint64_t rip = uc ? (uint64_t)uc->uc_mcontext.mc_rip : 0;
        uint64_t rsp = uc ? (uint64_t)uc->uc_mcontext.mc_rsp : 0;
        uint64_t rbp = uc ? (uint64_t)uc->uc_mcontext.mc_rbp : 0;
        uint64_t rdi = uc ? (uint64_t)uc->uc_mcontext.mc_rdi : 0;
        uint64_t rsi = uc ? (uint64_t)uc->uc_mcontext.mc_rsi : 0;
        uint64_t rax = uc ? (uint64_t)uc->uc_mcontext.mc_rax : 0;
        uint64_t faddr = info ? (uint64_t)(uintptr_t)info->si_addr : 0;
        write_str_fd(fd, "SIG="); write_hex_fd(fd, (uint64_t)sig);
        write_str_fd(fd, "\nBASE="); write_hex_fd(fd, (uint64_t)base);
        write_str_fd(fd, "\nRIP="); write_hex_fd(fd, rip);
        write_str_fd(fd, "\nRIP_OFF="); write_hex_fd(fd, rip >= base ? rip - base : 0);
        write_str_fd(fd, "\nFAULT="); write_hex_fd(fd, faddr);
        write_str_fd(fd, "\nRSP="); write_hex_fd(fd, rsp);
        write_str_fd(fd, "\nRBP="); write_hex_fd(fd, rbp);
        write_str_fd(fd, "\nRAX="); write_hex_fd(fd, rax);
        write_str_fd(fd, "\nRDI="); write_hex_fd(fd, rdi);
        write_str_fd(fd, "\nRSI="); write_hex_fd(fd, rsi);
        write_str_fd(fd, "\nBT:\n");
        uint64_t *fp = (uint64_t *)(uintptr_t)rbp;
        for (int i = 0; i < 12 && fp && (uintptr_t)fp > 0x10000ULL; i++) {
            uint64_t ret = fp[1];
            write_hex_fd(fd, ret);
            write_str_fd(fd, " (off ");
            write_hex_fd(fd, ret >= base ? ret - base : 0);
            write_str_fd(fd, ")\n");
            uint64_t *next = (uint64_t *)(uintptr_t)fp[0];
            if (next <= fp || (uintptr_t)next - (uintptr_t)fp > 0x100000ULL) break;
            fp = next;
        }
        close(fd);
    }
    _exit(128 + (sig & 0x7f));
}

static void install_crash_handlers(void) {
    struct sigaction sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_sigaction = ps5_crash_handler;
    sa.sa_flags = SA_SIGINFO;
    sigemptyset(&sa.sa_mask);
    int sigs[] = { SIGSEGV, SIGBUS, SIGILL, SIGABRT, SIGFPE, SIGTRAP };
    for (size_t i = 0; i < sizeof(sigs)/sizeof(sigs[0]); i++) {
        sigaction(sigs[i], &sa, NULL);
    }
}

int main(int argc, char **argv) {
    (void)argc;
    (void)argv;

    ps5_fp_ieee();
    install_crash_handlers();
    ps5_klog_capture_stderr("[TML_PS5] ");
    sceSystemServiceHideSplashScreen();

    mkdir_p("/app0/tmp");
    mkdir_p("/data/tmodloader/Terraria/Content");
    mkdir_p("/data/tmodloader/tModLoader");
    mkdir_p("/data/tmodloader/Players");
    mkdir_p("/data/tmodloader/Worlds");
    mkdir_p("/data/tmodloader/Mods");
    mkdir_p("/data/tmodloader/radv-shader-cache");

    g_log_fp = fopen("/app0/tml_ps5.log", "w");
    if (g_log_fp) chmod("/app0/tml_ps5.log", 0666);

    /* Redirect stdout/stderr into /app0/clr_stderr.txt so CoreCLR PAL/EE diagnostics are visible */
    int err_fd = open("/app0/clr_stderr.txt", O_WRONLY | O_CREAT | O_TRUNC, 0666);
    if (err_fd >= 0) {
        dup2(err_fd, STDOUT_FILENO);
        dup2(err_fd, STDERR_FILENO);
        close(err_fd);
        setvbuf(stdout, NULL, _IONBF, 0);
        setvbuf(stderr, NULL, _IONBF, 0);
    }

    logf("=== tModLoader PS5 Native Host Boot ===");
    logf("DMEM=%d MiB", tml_get_available_memory_mb());

    /* Raise open-file-descriptor soft limit as high as PS5 allows for large modpacks */
    struct rlimit nofile_before = {0, 0};
    if (getrlimit(RLIMIT_NOFILE, &nofile_before) == 0) {
        const rlim_t targets[] = { 4096, 2048, 1024, nofile_before.rlim_max };
        for (size_t i = 0; i < sizeof(targets) / sizeof(targets[0]); i++) {
            rlim_t want = targets[i];
            if (want == RLIM_INFINITY || want <= nofile_before.rlim_cur) continue;
            struct rlimit req = {
                .rlim_cur = want,
                .rlim_max = (nofile_before.rlim_max != RLIM_INFINITY && want > nofile_before.rlim_max)
                                ? want
                                : nofile_before.rlim_max
            };
            if (setrlimit(RLIMIT_NOFILE, &req) == 0) break;
        }
        struct rlimit nofile_after = {0, 0};
        (void)getrlimit(RLIMIT_NOFILE, &nofile_after);
        logf("NOFILE: cur=%lu->%lu max=%lu->%lu",
             (unsigned long)nofile_before.rlim_cur, (unsigned long)nofile_after.rlim_cur,
             (unsigned long)nofile_before.rlim_max, (unsigned long)nofile_after.rlim_max);
    } else {
        logf("NOFILE: getrlimit failed errno=%d", errno);
    }

    /* Load libSceNet.sprx dynamically so it is not a hard DT_NEEDED dependency */
    void *net_mod = dlopen("libSceNet.sprx", RTLD_NOW | RTLD_LOCAL);
    if (net_mod) {
        typedef int (*net_init_fn)(void);
        typedef int (*net_pool_fn)(const char *, int, int);
        net_init_fn pNetInit = (net_init_fn)dlsym(net_mod, "sceNetInit");
        net_pool_fn pNetPoolCreate = (net_pool_fn)dlsym(net_mod, "sceNetPoolCreate");
        if (pNetInit && pNetPoolCreate) {
            int net_rc = pNetInit();
            int pool_id = pNetPoolCreate("tml_net", 256 * 1024, 0);
            logf("NET: sceNetInit=0x%x pool=%d", (unsigned)net_rc, pool_id);
        } else {
            logf("NET: libSceNet.sprx symbols missing (init=%p pool=%p)", (void *)pNetInit, (void *)pNetPoolCreate);
        }
    } else {
        logf("NET: dlopen(libSceNet.sprx) unavailable; relying on libkernel sockets");
    }

    /* Configure runtime & rendering environment */
    setenv("HOME", "/data/tmodloader", 1);
    setenv("XDG_DATA_HOME", "/data/tmodloader", 1);
    setenv("TMPDIR", "/app0/tmp", 1);
    setenv("SSL_CERT_FILE", "/app0/certs/ca-bundle.crt", 1);
    setenv("DOTNET_EnableWriteXorExecute", "0", 1);
    setenv("DOTNET_EnableDiagnostics", "0", 1);
    /* Compile directly at full Tier-1 RyuJIT once: prevents Tiered Compilation from
     * promoting methods after 30 calls and silently overwriting MonoMod detours/ILHooks. */
    setenv("DOTNET_TieredCompilation", "0", 1);
    setenv("DOTNET_TC_QuickJit", "0", 1);
    setenv("DOTNET_TC_QuickJitForLoops", "0", 1);
    setenv("DOTNET_ReadyToRun", "0", 1);
    setenv("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "1", 1);
    setenv("DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY", "0", 1);
    setenv("DOTNET_UseGCWriteBarrierCopy", "0", 1);
    setenv("DOTNET_GCWriteBarrier", "3", 1);
    setenv("DOTNET_EnableCrashReport", "0", 1);
    setenv("DOTNET_gcConcurrent", "1", 1); /* Background Gen2 GC eliminates 300-600ms mid-fight stutters */
    setenv("DOTNET_GCDynamicAdaptationMode", "0", 1);
    setenv("DOTNET_GCHeapHardLimit", "0x180000000", 1); /* 6 GiB GC cap inside 11.4 GiB DMEM */
    setenv("SDL_VIDEO_DRIVER", "ps5", 1);
    setenv("SDL_AUDIO_DRIVER", "ps5", 1);
    setenv("FNA3D_FORCE_DRIVER", "SDL", 1);
    setenv("SDL_GPU_DRIVER", "vulkan", 1);
    setenv("MESA_SHADER_CACHE_DIR", "/data/tmodloader/radv-shader-cache", 1);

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
        "System.Globalization.PredefinedCulturesOnly",
        "System.Diagnostics.Tracing.EventSource.IsSupported",
        "System.Diagnostics.Metrics.Meter.IsSupported",
        "System.Diagnostics.Debugger.IsSupported",
        "System.Net.Http.SocketsHttpHandler.Http3Support",
    };
    const char *vals[] = {
        tpa,
        "/app0/dotnet:/data/tmodloader/tModLoader",
        "/app0/dotnet:/app0",
        "true",
        "false",
        "false",
        "false",
        "false",
        "false",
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

    logf("Calling ManagedPs5Host.Ps5Entry.RunMain...");
    int rc = entry("/data/tmodloader", "/app0", (void *)&tml_ps5_log);
    logf("ManagedPs5Host.Ps5Entry.RunMain returned %d", rc);

    int latched = 0;
    coreclr_shutdown_2(host_handle, domain_id, &latched);
    return rc;
}
