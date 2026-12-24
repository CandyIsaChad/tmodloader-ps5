/*
 * tModLoader PS5 - Hardware & CoreCLR Readiness Probe (PPSA99420)
 * Verifies: Direct/Flex memory, RWX JIT (ps5_exec_alloc + PS5_EXEC_NEAR),
 * GC 2 GiB reserve+commit, SIGSEGV ucontext_t recovery, SIGUSR1 pthread_kill,
 * IEEE MXCSR on main & worker threads, USB Keyboard/Mouse (libSceKeyboard/Mouse),
 * DualSense (libScePad), AudioOut, sandbox file paths, and BSD sockets/DNS.
 */
#include <ps5platform/context.h>
#include <ps5platform/exec.h>
#include <ps5platform/fp.h>
#include <ps5platform/heap.h>
#include <ps5platform/kernel.h>
#include <ps5platform/klog.h>

#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netdb.h>
#include <netinet/in.h>
#include <pthread.h>
#include <signal.h>
#include <stdarg.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <unistd.h>

int sceSystemServiceHideSplashScreen(void);
int sceSystemServiceLoadExec(const char *path, const char *const *argv);
int sceUserServiceInitialize(const void *params);
int sceUserServiceGetInitialUser(int32_t *user_id);
int sceSysmoduleLoadModule(uint16_t id);
int scePadInit(void);
int scePadOpen(int32_t user_id, int32_t port_type, int32_t index, const void *params);
int scePadClose(int32_t handle);
int sceKeyboardInit(void);
int sceKeyboardOpen(int32_t user_id, int32_t type, int32_t index, const void *params);
int sceKeyboardRead(int32_t handle, void *packets, int32_t count);
int sceKeyboardClose(int32_t handle);
int sceMouseInit(void);
int sceMouseOpen(int32_t user_id, int32_t type, int32_t index, const void *params);
int sceMouseRead(int32_t handle, void *packets, int32_t count);
int sceMouseClose(int32_t handle);
int32_t sceAudioOutInit(void);
int32_t sceAudioOutOpen(int32_t user, int32_t type, int32_t index, uint32_t grain, uint32_t rate, uint32_t format);
int32_t sceAudioOutClose(int32_t handle);
int32_t sceNetInit(void);
int32_t sceKernelUsleep(uint32_t usec);

static FILE *g_log = NULL;

static void plog(const char *fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    sceKernelDebugOutText(0, "[TML_PROBE] ");
    sceKernelDebugOutText(0, buf);
    sceKernelDebugOutText(0, "\n");
    if (g_log) {
        fprintf(g_log, "%s\n", buf);
        fflush(g_log);
    }
}

static uint32_t read_mxcsr(void) {
    uint32_t mxcsr = 0;
    __asm__ volatile("stmxcsr %0" : "=m"(mxcsr));
    return mxcsr;
}

/* ---- Test: SIGSEGV ucontext_t recovery ---- */
static volatile int g_segv_caught = 0;
static volatile uintptr_t g_segv_rip = 0;
static volatile uintptr_t g_segv_expected_rip = 0;
static volatile uintptr_t g_segv_resume_rip = 0;

static void segv_handler(int sig, siginfo_t *info, void *uctx) {
    (void)sig;
    (void)info;
    ucontext_t *uc = (ucontext_t *)uctx;
    g_segv_rip = (uintptr_t)uc->uc_mcontext.mc_rip;
    g_segv_caught = 1;
    uc->uc_mcontext.mc_rip = (register_t)g_segv_resume_rip;
}

__attribute__((noinline))
static int test_sigsegv_recovery(void) {
    struct sigaction sa, old_sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_sigaction = segv_handler;
    sa.sa_flags = SA_SIGINFO;
    sigemptyset(&sa.sa_mask);
    if (sigaction(SIGSEGV, &sa, &old_sa) != 0) {
        plog("SIGSEGV: sigaction failed errno=%d", errno);
        return -1;
    }
    g_segv_caught = 0;
    g_segv_rip = 0;

    __asm__ volatile(
        "lea 1f(%%rip), %%rax\n\t"
        "mov %%rax, %0\n\t"
        "lea 2f(%%rip), %%rax\n\t"
        "mov %%rax, %1\n\t"
        "xor %%rcx, %%rcx\n\t"
        "1:\n\t"
        "movl (%%rcx), %%eax\n\t"
        "2:\n\t"
        : "=m"(g_segv_expected_rip), "=m"(g_segv_resume_rip)
        :
        : "rax", "rcx", "memory"
    );

    sigaction(SIGSEGV, &old_sa, NULL);
    int match = (g_segv_caught == 1 && g_segv_rip == g_segv_expected_rip);
    plog("SIGSEGV: caught=%d rip=0x%llx expected=0x%llx match=%s",
         g_segv_caught,
         (unsigned long long)g_segv_rip,
         (unsigned long long)g_segv_expected_rip,
         match ? "PASS" : "FAIL");
    return match ? 0 : -1;
}

/* ---- Test: SIGUSR1 pthread_kill + worker thread MXCSR ---- */
static volatile int g_usr1_caught = 0;
static volatile uintptr_t g_usr1_rip = 0;
static volatile int g_worker_ready = 0;
static volatile int g_worker_stop = 0;
static volatile uint32_t g_worker_mxcsr = 0;

static void usr1_handler(int sig, siginfo_t *info, void *uctx) {
    (void)sig;
    (void)info;
    ucontext_t *uc = (ucontext_t *)uctx;
    g_usr1_rip = (uintptr_t)uc->uc_mcontext.mc_rip;
    g_usr1_caught = 1;
}

static void *worker_fn(void *arg) {
    (void)arg;
    g_worker_mxcsr = read_mxcsr();
    g_worker_ready = 1;
    while (!g_worker_stop) {
        sceKernelUsleep(1000);
    }
    return NULL;
}

static void test_threads_and_usr1(void) {
    struct sigaction sa, old_sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_sigaction = usr1_handler;
    sa.sa_flags = SA_SIGINFO;
    sigemptyset(&sa.sa_mask);
    int sa_rc = sigaction(SIGUSR1, &sa, &old_sa);

    pthread_t th;
    int rc = pthread_create(&th, NULL, worker_fn, NULL);
    if (rc != 0) {
        plog("THREADS: pthread_create failed rc=%d", rc);
        return;
    }
    for (int i = 0; i < 500 && !g_worker_ready; i++) {
        sceKernelUsleep(1000);
    }
    int kill_rc = pthread_kill(th, SIGUSR1);
    for (int i = 0; i < 500 && !g_usr1_caught; i++) {
        sceKernelUsleep(1000);
    }
    g_worker_stop = 1;
    pthread_join(th, NULL);
    if (sa_rc == 0) {
        sigaction(SIGUSR1, &old_sa, NULL);
    }
    plog("THREADS: worker_mxcsr=0x%x (ieee=0x1f80) sigaction=%d pthread_kill=%d usr1_caught=%d usr1_rip=0x%llx %s",
         g_worker_mxcsr, sa_rc, kill_rc, g_usr1_caught,
         (unsigned long long)g_usr1_rip,
         (g_usr1_caught && g_usr1_rip != 0) ? "PASS" : "FAIL");
}

/* ---- Test: RWX JIT via ps5_exec_alloc + PS5_EXEC_NEAR ---- */
static void test_jit_rwx(void) {
    struct ps5_exec_request req;
    struct ps5_exec_region reg;
    memset(&req, 0, sizeof(req));
    req.bytes = 256 * 1024;
    req.anchor = (uintptr_t)&test_jit_rwx;
    req.flags = PS5_EXEC_NEAR; /* RWX by default, within +/- 2 GiB of anchor */

    int rc = ps5_exec_alloc(&req, &reg);
    if (rc != 0) {
        plog("JIT_RWX: ps5_exec_alloc(NEAR) failed rc=0x%x", (unsigned)rc);
        return;
    }
    intptr_t delta = (intptr_t)reg.base - (intptr_t)&test_jit_rwx;
    bool near_ok = (delta > -(intptr_t)0x7FFFFFFFLL && delta < (intptr_t)0x7FFFFFFFLL);

    /* x86-64: mov eax, edi; imul eax, eax, 3; add eax, 7; ret */
    static const uint8_t code1[] = { 0x89, 0xf8, 0x6b, 0xc0, 0x03, 0x83, 0xc0, 0x07, 0xc3 };
    memcpy(reg.base, code1, sizeof(code1));
    typedef int (*jit_fn_t)(int);
    jit_fn_t fn = (jit_fn_t)reg.base;
    int r1 = fn(13); /* expect 46 */

    /* Patch immediate 7 -> 100 in-place without mprotect */
    ((uint8_t *)reg.base)[7] = 100;
    int r2 = fn(13); /* expect 139 */

    plog("JIT_RWX: base=%p bytes=%zu delta=%lldMB near=%s r1=%d(exp 46) r2=%d(exp 139) %s",
         reg.base, reg.bytes, (long long)(delta / (1024 * 1024)),
         near_ok ? "YES" : "NO", r1, r2,
         (r1 == 46 && r2 == 139) ? "PASS" : "FAIL");
    ps5_exec_free(&reg);
}

/* ---- Test: CoreCLR GC 2 GiB reserve + 16 MiB direct-memory commit ---- */
static void test_gc_reserve_commit(void) {
    const size_t reserve_sz = 2ULL * 1024 * 1024 * 1024;
    const size_t commit_off = 64ULL * 1024 * 1024;
    const size_t commit_sz  = 16ULL * 1024 * 1024;

    void *base = (void *)0x2000000000ULL; /* outside GPU window */
    int32_t r1 = sceKernelReserveVirtualRange(&base, reserve_sz, 0, 64 * 1024);
    if (r1 != 0) {
        plog("GC_MEM: ReserveVirtualRange(2GiB) failed rc=0x%x", (unsigned)r1);
        return;
    }
    int64_t phys = -1;
    int32_t r2 = sceKernelAllocateDirectMemory(0, sceKernelGetDirectMemorySize(), commit_sz, 64 * 1024, 3 /* WB_ONION */, &phys);
    if (r2 != 0) {
        plog("GC_MEM: AllocateDirectMemory(16MiB) failed rc=0x%x", (unsigned)r2);
        sceKernelMunmap(base, reserve_sz);
        return;
    }
    void *commit_addr = (char *)base + commit_off;
    int32_t r3 = sceKernelMapDirectMemory(&commit_addr, commit_sz,
                                          PS5_KERNEL_PROT_CPU_READ | PS5_KERNEL_PROT_CPU_WRITE,
                                          PS5_KERNEL_MAP_FIXED, phys, 64 * 1024);
    if (r3 != 0) {
        plog("GC_MEM: MapDirectMemory(FIXED) failed rc=0x%x", (unsigned)r3);
        sceKernelReleaseDirectMemory(phys, commit_sz);
        sceKernelMunmap(base, reserve_sz);
        return;
    }
    uint32_t *p = (uint32_t *)commit_addr;
    p[0] = 0xCAFEBABE;
    p[(commit_sz / 4) - 1] = 0xDEADBEEF;
    bool rw_ok = (p[0] == 0xCAFEBABE && p[(commit_sz / 4) - 1] == 0xDEADBEEF);

    /* Test RWX on committed GC/JIT sub-range */
    int32_t r4 = sceKernelMprotect(commit_addr, 64 * 1024,
                                   PS5_KERNEL_PROT_CPU_READ | PS5_KERNEL_PROT_CPU_WRITE | PS5_KERNEL_PROT_CPU_EXEC);
    int r5 = -1;
    if (r4 == 0) {
        static const uint8_t ret42[] = { 0xb8, 0x2a, 0x00, 0x00, 0x00, 0xc3 }; /* mov eax, 42; ret */
        memcpy(commit_addr, ret42, sizeof(ret42));
        r5 = ((int (*)(void))commit_addr)();
    }

    plog("GC_MEM: reserve=%p commit=%p rw=%s mprotect_rwx=0x%x exec=%d(exp 42) %s",
         base, commit_addr, rw_ok ? "OK" : "FAIL", (unsigned)r4, r5,
         (rw_ok && r4 == 0 && r5 == 42) ? "PASS" : "FAIL");

    sceKernelMunmap(commit_addr, commit_sz);
    sceKernelReleaseDirectMemory(phys, commit_sz);
    sceKernelMunmap(base, reserve_sz);
}

/* ---- Test: USB Keyboard, USB Mouse, DualSense, AudioOut ---- */
static void test_input_and_audio(void) {
    int us_rc = sceUserServiceInitialize(NULL);
    int32_t user_id = -1;
    int uid_rc = sceUserServiceGetInitialUser(&user_id);
    plog("USER: init=0x%x getInitialUser=0x%x user_id=%d", (unsigned)us_rc, (unsigned)uid_rc, user_id);

    int pad_init = scePadInit();
    int pad_h = (user_id >= 0) ? scePadOpen(user_id, 0, 0, NULL) : -1;
    plog("PAD: init=0x%x handle=%d", (unsigned)pad_init, pad_h);
    if (pad_h >= 0) scePadClose(pad_h);

    int kb_mod = sceSysmoduleLoadModule(0x0106);
    int kb_init = sceKeyboardInit();
    uint64_t param = 0;
    int kb_h = (user_id >= 0) ? sceKeyboardOpen(user_id, 0, 0, &param) : -1;
    plog("KEYBOARD: sysmod=0x%x init=0x%x handle=0x%x", (unsigned)kb_mod, (unsigned)kb_init, (unsigned)kb_h);
    if (kb_h >= 0) {
        uint8_t pkts[96 * 4];
        memset(pkts, 0, sizeof(pkts));
        int n = sceKeyboardRead(kb_h, pkts, 4);
        plog("KEYBOARD: read=%d connected=%u", n, (unsigned)pkts[16]);
        sceKeyboardClose(kb_h);
    }

    int ms_mod = sceSysmoduleLoadModule(0x00a9);
    int ms_init = sceMouseInit();
    int ms_h = (user_id >= 0) ? sceMouseOpen(user_id, 0, 0, &param) : -1;
    plog("MOUSE: sysmod=0x%x init=0x%x handle=0x%x", (unsigned)ms_mod, (unsigned)ms_init, (unsigned)ms_h);
    if (ms_h >= 0) {
        uint8_t pkts[40 * 4];
        memset(pkts, 0, sizeof(pkts));
        int n = sceMouseRead(ms_h, pkts, 4);
        plog("MOUSE: read=%d connected=%u", n, (unsigned)pkts[8]);
        sceMouseClose(ms_h);
    }

    int32_t ao_init = sceAudioOutInit();
    int32_t ao_h = sceAudioOutOpen(0xff, 0, 0, 256, 48000, 1);
    plog("AUDIO: init=0x%x handle=%d", (unsigned)ao_init, ao_h);
    if (ao_h >= 0) sceAudioOutClose(ao_h);
}

/* ---- Test: Sandbox paths & Network/DNS ---- */
static void test_fs_and_net(void) {
    const char *paths[] = {
        "/app0",
        "/data",
        "/data/homebrew",
        "/user/homebrew/etc/ca-bundle.crt",
        "/user/homebrew/lib/libvulkan.so.1",
        "/tmp",
    };
    for (size_t i = 0; i < sizeof(paths) / sizeof(paths[0]); i++) {
        struct stat st;
        int rc = stat(paths[i], &st);
        plog("FS: %-36s -> %s (errno=%d)", paths[i], rc == 0 ? "OK" : "NO", rc == 0 ? 0 : errno);
    }

    int net_rc = sceNetInit();
    struct addrinfo hints, *res = NULL;
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = AF_INET;
    hints.ai_socktype = SOCK_STREAM;
    int gai = getaddrinfo("api.github.com", "443", &hints, &res);
    char ipbuf[64] = "(none)";
    if (gai == 0 && res) {
        struct sockaddr_in *sin = (struct sockaddr_in *)res->ai_addr;
        inet_ntop(AF_INET, &sin->sin_addr, ipbuf, sizeof(ipbuf));
        freeaddrinfo(res);
    }
    int sock = socket(AF_INET, SOCK_STREAM, 0);
    if (sock >= 0) close(sock);
    plog("NET: sceNetInit=0x%x socket=%s dns(api.github.com)=%s (gai=%d)",
         (unsigned)net_rc, sock >= 0 ? "OK" : "FAIL", ipbuf, gai);
}

void catchReturnFromMain(int status) {
    (void)status;
    fflush(NULL);
    if (g_log) {
        fclose(g_log);
        g_log = NULL;
    }
    chmod("/app0/probe_result.txt", 0666);
    (void)sceSystemServiceLoadExec("exit", NULL);
    for (;;) {
        sceKernelUsleep(100000);
    }
}

int main(int argc, char **argv) {
    (void)argc;
    (void)argv;
    ps5_fp_ieee();
    ps5_klog_capture_stderr("[TML_PROBE] ");
    sceSystemServiceHideSplashScreen();

    g_log = fopen("/app0/probe_result.txt", "w");
    if (g_log) {
        chmod("/app0/probe_result.txt", 0666);
    }

    plog("=== tModLoader PS5 14.00 Readiness Probe ===");
    plog("MXCSR(main after ps5_fp_ieee)=0x%x", read_mxcsr());
    plog("PAGESIZE=%ld NPROCS=%ld", sysconf(_SC_PAGESIZE), sysconf(_SC_NPROCESSORS_ONLN));
    plog("DMEM: total=%llu MiB", (unsigned long long)(sceKernelGetDirectMemorySize() / (1024ULL * 1024ULL)));

    size_t fmem_avail = 0;
    if (sceKernelAvailableFlexibleMemorySize(&fmem_avail) == 0) {
        plog("FMEM: avail=%zu MiB", fmem_avail / (1024 * 1024));
    }

    test_jit_rwx();
    test_gc_reserve_commit();
    test_sigsegv_recovery();
    test_threads_and_usr1();
    test_input_and_audio();
    test_fs_and_net();

    plog("=== PROBE COMPLETE ===");
    return 0;
}
