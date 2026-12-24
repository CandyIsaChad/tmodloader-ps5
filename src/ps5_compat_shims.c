/*
 * Clean-room POSIX/BSD compatibility shims for PS5 static linking (SDL3, FNA3D, CoreCLR).
 * Only fills small FreeBSD libc functions absent from PS5 libkernel / libc.prx.
 */
#include <ps5platform/kernel.h>
#include <errno.h>
#include <dirent.h>
#include <semaphore.h>
#include <stddef.h>
#include <stdint.h>
#include <sys/types.h>
#include <time.h>
#include <wchar.h>

/* FreeBSD sem_clockwait_np -> POSIX sem_timedwait (CLOCK_REALTIME) */
int sem_clockwait_np(sem_t *sem, clockid_t clock_id, int flags,
                     const struct timespec *rqtp, struct timespec *rmtp) {
    (void)rmtp;
    if (!sem) {
        errno = EINVAL;
        return -1;
    }
    if (!rqtp) {
        return sem_wait(sem);
    }
    struct timespec rt_now;
    clock_gettime(CLOCK_REALTIME, &rt_now);
    struct timespec target = rt_now;

    if (flags & TIMER_ABSTIME) {
        if (clock_id == CLOCK_REALTIME) {
            target = *rqtp;
        } else {
            struct timespec clk_now;
            clock_gettime(clock_id, &clk_now);
            long dsec = (long)(rqtp->tv_sec - clk_now.tv_sec);
            long dnsec = rqtp->tv_nsec - clk_now.tv_nsec;
            if (dnsec < 0) { dsec--; dnsec += 1000000000L; }
            if (dsec < 0) {
                return sem_trywait(sem);
            }
            target.tv_sec += dsec;
            target.tv_nsec += dnsec;
            if (target.tv_nsec >= 1000000000L) {
                target.tv_sec++;
                target.tv_nsec -= 1000000000L;
            }
        }
    } else {
        target.tv_sec += rqtp->tv_sec;
        target.tv_nsec += rqtp->tv_nsec;
        if (target.tv_nsec >= 1000000000L) {
            target.tv_sec++;
            target.tv_nsec -= 1000000000L;
        }
    }
    return sem_timedwait(sem, &target);
}

/* Standard wide-char string helpers missing from PS5 libc.prx */
size_t wcsnlen(const wchar_t *s, size_t maxlen) {
    size_t n = 0;
    while (n < maxlen && s[n] != L'\0') n++;
    return n;
}

size_t wcslcpy(wchar_t *dst, const wchar_t *src, size_t dsize) {
    size_t srclen = wcslen(src);
    if (dsize > 0) {
        size_t copy = srclen >= dsize ? dsize - 1 : srclen;
        for (size_t i = 0; i < copy; i++) dst[i] = src[i];
        dst[copy] = L'\0';
    }
    return srclen;
}

size_t wcslcat(wchar_t *dst, const wchar_t *src, size_t dsize) {
    size_t dstlen = wcsnlen(dst, dsize);
    size_t srclen = wcslen(src);
    if (dstlen == dsize) return dsize + srclen;
    size_t copy = dsize - dstlen - 1;
    if (srclen < copy) copy = srclen;
    for (size_t i = 0; i < copy; i++) dst[dstlen + i] = src[i];
    dst[dstlen + copy] = L'\0';
    return dstlen + srclen;
}

/* Process UID/GID queries (used by SDL3 GTK capability check) */
int getresuid(uid_t *ruid, uid_t *euid, uid_t *suid) {
    if (ruid) *ruid = 0;
    if (euid) *euid = 0;
    if (suid) *suid = 0;
    return 0;
}

int getresgid(gid_t *rgid, gid_t *egid, gid_t *sgid) {
    if (rgid) *rgid = 0;
    if (egid) *egid = 0;
    if (sgid) *sgid = 0;
    return 0;
}

/* FreeBSD libusbhid stubs (PS5 uses SDL_PS5_JoystickDriver via libScePad) */
void hid_init(const char *file) { (void)file; }
void *hid_get_report_desc(int fd) { (void)fd; return NULL; }
void hid_dispose_report_desc(void *d) { (void)d; }
void *hid_start_parse(void *d, int kindset, int id) { (void)d; (void)kindset; (void)id; return NULL; }
void hid_end_parse(void *s) { (void)s; }
int hid_get_item(void *s, void *h) { (void)s; (void)h; return 0; }
int hid_get_data(const void *p, const void *h) { (void)p; (void)h; return 0; }
int hid_get_report_id(int fd) { (void)fd; return -1; }
int hid_report_size(void *d, int k, int id) { (void)d; (void)k; (void)id; return 0; }

/* Stack protector symbols for CoreCLR objects compiled with -fstack-protector-strong */
uintptr_t __stack_chk_guard = 0x595e9fbd94fda766ULL;
__attribute__((noreturn)) void __stack_chk_fail(void) {
    __builtin_trap();
}

/* Optional FreeBSD syscalls absent from PS5 libkernel */
#include <fcntl.h>
#include <pthread.h>
#include <sys/socket.h>
#include <unistd.h>

int mkfifo(const char *path, mode_t mode) {
    (void)path; (void)mode;
    errno = ENOTSUP;
    return -1;
}

int pipe2(int fds[2], int flags) {
    if (pipe(fds) != 0) return -1;
    if (flags & O_NONBLOCK) {
        fcntl(fds[0], F_SETFL, fcntl(fds[0], F_GETFL, 0) | O_NONBLOCK);
        fcntl(fds[1], F_SETFL, fcntl(fds[1], F_GETFL, 0) | O_NONBLOCK);
    }
    if (flags & O_CLOEXEC) {
        fcntl(fds[0], F_SETFD, fcntl(fds[0], F_GETFD, 0) | FD_CLOEXEC);
        fcntl(fds[1], F_SETFD, fcntl(fds[1], F_GETFD, 0) | FD_CLOEXEC);
    }
    return 0;
}

int accept4(int s, struct sockaddr *addr, socklen_t *addrlen, int flags) {
    int fd = accept(s, addr, addrlen);
    if (fd < 0) return -1;
    if (flags & SOCK_NONBLOCK) {
        fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) | O_NONBLOCK);
    }
    if (flags & SOCK_CLOEXEC) {
        fcntl(fd, F_SETFD, fcntl(fd, F_GETFD, 0) | FD_CLOEXEC);
    }
    return fd;
}

int dl_iterate_phdr(int (*callback)(void *, size_t, void *), void *data) {
    (void)callback; (void)data;
    return 0;
}

void pthread_get_name_np(pthread_t tid, char *name, size_t len) {
    (void)tid;
    if (name && len > 0) name[0] = '\0';
}

/* Additional FreeBSD/POSIX shims needed by static CoreCLR, OpenSSL, System.Native, and SDL3 */
#include <grp.h>
#include <net/if.h>
#include <poll.h>
#include <pwd.h>
#include <signal.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <termios.h>

/* CoreCLR dead-code reference in .rodata (never in execute-only .text!) when native TLS JIT opt is disabled on PS5 */
const uint8_t GetTlsIndexObjectDescOffset[16] = { 0 };

/*
 * XOM-safe replacement for CoreCLR PAL's callsignalhandlerwrapper.S.o.
 * Upstream places SignalHandlerWorkerReturnOffset0/8 (int32_t = 6) inside .text,
 * which triggers an execute-only memory (XOM) SIGSEGV inside ExecuteHandlerOnCustomStack
 * whenever any managed NullReferenceException occurs on PS5. Placing the offset constants
 * in .rodata while keeping CallSignalHandlerWrapper0/8 (and identical DWARF CFI) in .text
 * makes hardware-exception-based managed NullReferenceException handling work cleanly.
 */
__asm__(
    ".section .rodata.ps5_sigwrap,\"a\",@progbits\n"
    ".globl SignalHandlerWorkerReturnOffset0\n"
    ".balign 4\n"
    "SignalHandlerWorkerReturnOffset0:\n"
    "    .long .Lps5_sigwrap_ret0 - CallSignalHandlerWrapper0\n"
    ".globl SignalHandlerWorkerReturnOffset8\n"
    ".balign 4\n"
    "SignalHandlerWorkerReturnOffset8:\n"
    "    .long .Lps5_sigwrap_ret8 - CallSignalHandlerWrapper8\n"
    "\n"
    ".section .text.CallSignalHandlerWrapper0,\"ax\",@progbits\n"
    ".globl CallSignalHandlerWrapper0\n"
    ".type CallSignalHandlerWrapper0, @function\n"
    ".balign 16\n"
    "CallSignalHandlerWrapper0:\n"
    "    .cfi_startproc\n"
    "    .cfi_def_cfa_offset 136\n"
    "    .cfi_offset %rip, -136\n"
    "    pushq %rbp\n"
    "    .cfi_def_cfa_offset 144\n"
    "    .cfi_offset %rbp, -144\n"
    "    call signal_handler_worker\n"
    ".Lps5_sigwrap_ret0:\n"
    "    popq %rbp\n"
    "    ret\n"
    "    .cfi_endproc\n"
    ".size CallSignalHandlerWrapper0, . - CallSignalHandlerWrapper0\n"
    "\n"
    ".section .text.CallSignalHandlerWrapper8,\"ax\",@progbits\n"
    ".globl CallSignalHandlerWrapper8\n"
    ".type CallSignalHandlerWrapper8, @function\n"
    ".balign 16\n"
    "CallSignalHandlerWrapper8:\n"
    "    .cfi_startproc\n"
    "    .cfi_def_cfa_offset 144\n"
    "    .cfi_offset %rip, -144\n"
    "    pushq %rbp\n"
    "    .cfi_def_cfa_offset 152\n"
    "    .cfi_offset %rbp, -152\n"
    "    call signal_handler_worker\n"
    ".Lps5_sigwrap_ret8:\n"
    "    popq %rbp\n"
    "    ret\n"
    "    .cfi_endproc\n"
    ".size CallSignalHandlerWrapper8, . - CallSignalHandlerWrapper8\n"
    ".previous\n"
);

/* SDL2-compat static table entry (iOS-only API, no-op on PS5) */
void SDL_iPhoneSetEventPump(int enabled) {
    (void)enabled;
}

void cfmakeraw(struct termios *t) {
    if (!t) return;
    t->c_iflag &= ~(IGNBRK | BRKINT | PARMRK | ISTRIP | INLCR | IGNCR | ICRNL | IXON);
    t->c_oflag &= ~OPOST;
    t->c_lflag &= ~(ECHO | ECHONL | ICANON | ISIG | IEXTEN);
    t->c_cflag &= ~(CSIZE | PARENB);
    t->c_cflag |= CS8;
    t->c_cc[VMIN] = 1;
    t->c_cc[VTIME] = 0;
}

void cfmakesane(struct termios *t) {
    if (!t) return;
    t->c_cflag |= (CREAD | CS8);
    t->c_iflag |= (BRKINT | ICRNL | IMAXBEL | IXON);
    t->c_oflag |= (OPOST | ONLCR);
    t->c_lflag |= (ICANON | ISIG | IEXTEN | ECHO | ECHOE | ECHOCTL | ECHOKE);
}

int ppoll(struct pollfd fds[], nfds_t nfds, const struct timespec *timeout_ts, const sigset_t *sigmask) {
    sigset_t orig;
    int timeout_ms = -1;
    if (timeout_ts) {
        long ms = (long)(timeout_ts->tv_sec * 1000L + (timeout_ts->tv_nsec + 999999L) / 1000000L);
        timeout_ms = ms > 2147483647L ? 2147483647 : (int)(ms < 0 ? 0 : ms);
    }
    if (sigmask) sigprocmask(SIG_SETMASK, sigmask, &orig);
    int rc = poll(fds, nfds, timeout_ms);
    if (sigmask) {
        int saved = errno;
        sigprocmask(SIG_SETMASK, &orig, NULL);
        errno = saved;
    }
    return rc;
}

time_t timegm(struct tm * const tm) {
    if (!tm) return (time_t)-1;
    /* Howard Hinnant's days_from_civil for exact UTC epoch conversion */
    int64_t y = (int64_t)tm->tm_year + 1900;
    int64_t m = (int64_t)tm->tm_mon + 1;
    int64_t d = (int64_t)tm->tm_mday;
    if (m <= 2) y -= 1;
    int64_t era = (y >= 0 ? y : y - 399) / 400;
    int64_t yoe = y - era * 400;
    int64_t doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
    int64_t doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    int64_t days = era * 146097 + doe - 719468;
    int64_t secs = days * 86400LL + (int64_t)tm->tm_hour * 3600LL + (int64_t)tm->tm_min * 60LL + (int64_t)tm->tm_sec;
    return (time_t)secs;
}

ssize_t sendmmsg(int fd, struct mmsghdr * __restrict msgvec, size_t vlen, int flags) {
    size_t sent = 0;
    for (size_t i = 0; i < vlen; i++) {
        ssize_t n = sendmsg(fd, &msgvec[i].msg_hdr, flags);
        if (n < 0) return sent > 0 ? (ssize_t)sent : -1;
        msgvec[i].msg_len = (unsigned int)n;
        sent++;
    }
    return (ssize_t)sent;
}

ssize_t recvmmsg(int fd, struct mmsghdr * __restrict msgvec, size_t vlen, int flags, const struct timespec * __restrict timeout) {
    (void)timeout;
    size_t recvd = 0;
    for (size_t i = 0; i < vlen; i++) {
        ssize_t n = recvmsg(fd, &msgvec[i].msg_hdr, flags);
        if (n < 0) return recvd > 0 ? (ssize_t)recvd : -1;
        msgvec[i].msg_len = (unsigned int)n;
        recvd++;
    }
    return (ssize_t)recvd;
}

int getpwnam_r(const char *name, struct passwd *pwd, char *buf, size_t buflen, struct passwd **result) {
    (void)name; (void)pwd; (void)buf; (void)buflen;
    if (result) *result = NULL;
    return ENOENT;
}

int setgrent(void) { return 0; }
struct group *getgrent(void) { return NULL; }
void endgrent(void) {}
struct group *getgrgid(gid_t gid) { (void)gid; return NULL; }

int waitid(idtype_t idtype, id_t id, struct __siginfo *infop, int options) {
    (void)idtype; (void)id; (void)infop; (void)options;
    errno = ECHILD;
    return -1;
}

unsigned int if_nametoindex(const char *ifname) {
    (void)ifname;
    return 0;
}

char *if_indextoname(unsigned int ifindex, char *ifname) {
    (void)ifindex; (void)ifname;
    errno = ENXIO;
    return NULL;
}

int mknod(const char *path, mode_t mode, dev_t dev) {
    (void)path; (void)mode; (void)dev;
    errno = ENOTSUP;
    return -1;
}

char *mkdtemp(char *tmpl) {
    if (!tmpl) { errno = EINVAL; return NULL; }
    size_t len = strlen(tmpl);
    if (len < 6 || strcmp(tmpl + len - 6, "XXXXXX") != 0) {
        errno = EINVAL;
        return NULL;
    }
    static uint32_t s_counter = 1;
    static const char kAlpha[] = "abcdefghijklmnopqrstuvwxyz0123456789";
    for (int attempt = 0; attempt < 256; attempt++) {
        uint32_t x = s_counter++ ^ (uint32_t)time(NULL);
        for (int i = 0; i < 6; i++) {
            x = x * 1664525u + 1013904223u;
            tmpl[len - 6 + i] = kAlpha[(x >> 16) % 36];
        }
        if (mkdir(tmpl, 0700) == 0) {
            return tmpl;
        }
        if (errno != EEXIST) {
            return NULL;
        }
    }
    errno = EEXIST;
    return NULL;
}

int posix_madvise(void *addr, size_t len, int advice) {
    (void)addr; (void)len; (void)advice;
    return 0;
}

/* Shims for questionable PRX imports not present in all PS5 retail PRXes */
#include <arpa/inet.h>
#include <ifaddrs.h>
#include <netdb.h>
#include <netinet/in.h>
#include <stdio.h>
#include <sys/mount.h>
#include <sys/ptrace.h>

/*
 * Custom emulated-TLS (__emutls_get_address) override for PS5.
 *
 * LLVM's libclang_rt.builtins-x86_64.a compiles emutls.c with
 * EMUTLS_SKIP_DESTRUCTOR_ROUNDS=0 (only Android/Bionic sets it to 1).
 * On PS5 (PTHREAD_DESTRUCTOR_ITERATIONS=4), emutls_pthread_key is created
 * before __cxa_thread_atexit's destructors_key, so on every exiting thread
 * emutls_key_destructor freed t_runtime_thread_locals, t_CurrentThreadInfo,
 * t_pThreadData (EBR), and tls_destructionMonitor BEFORE ~TlsDestructionMonitor()
 * and ~EbrTlsDestructor() ran — leaving dead threads in ThreadStore with freed/
 * reused gc_alloc_context pointers and dangling EBR nodes.
 *
 * Setting EMUTLS_SKIP_DESTRUCTOR_ROUNDS=2 defers freeing emutls slots until
 * after all C++ thread_local and PAL pthread destructors finish cleanly.
 */
#define PS5_EMUTLS_SKIP_ROUNDS 2

typedef struct ps5_emutls_control {
    size_t size;
    size_t align;
    union {
        uintptr_t index;
        void *address;
    } object;
    void *value;
} ps5_emutls_control;

typedef struct ps5_emutls_array {
    uintptr_t skip_destructor_rounds;
    uintptr_t size;
    void *data[];
} ps5_emutls_array;

static pthread_mutex_t g_emutls_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_once_t  g_emutls_once = PTHREAD_ONCE_INIT;
static pthread_key_t   g_emutls_key;
static uintptr_t       g_emutls_num_objects = 0;

static void ps5_emutls_key_destructor(void *ptr) {
    ps5_emutls_array *arr = (ps5_emutls_array *)ptr;
    if (!arr) return;
    if (arr->skip_destructor_rounds > 0) {
        arr->skip_destructor_rounds--;
        pthread_setspecific(g_emutls_key, (void *)arr);
        return;
    }
    for (uintptr_t i = 0; i < arr->size; i++) {
        void *p = arr->data[i];
        if (p) {
            void *raw = ((void **)p)[-1];
            free(raw);
        }
    }
    free(arr);
}

static void ps5_emutls_init_key(void) {
    if (pthread_key_create(&g_emutls_key, ps5_emutls_key_destructor) != 0) {
        abort();
    }
}

static void *ps5_emutls_alloc_var(ps5_emutls_control *ctrl) {
    size_t align = ctrl->align;
    if (align < sizeof(void *)) align = sizeof(void *);
    if ((align & (align - 1)) != 0) abort();
    size_t size = ctrl->size;
    void *raw = malloc(size + align + sizeof(void *) - 1);
    if (!raw) abort();
    uintptr_t base = ((uintptr_t)raw + sizeof(void *) + align - 1) & ~(uintptr_t)(align - 1);
    ((void **)base)[-1] = raw;
    void *obj = (void *)base;
    if (ctrl->value) {
        memcpy(obj, ctrl->value, size);
    } else {
        memset(obj, 0, size);
    }
    return obj;
}

void *__emutls_get_address(void *vctrl) {
    ps5_emutls_control *ctrl = (ps5_emutls_control *)vctrl;
    uintptr_t idx = __atomic_load_n(&ctrl->object.index, __ATOMIC_ACQUIRE);
    if (idx == 0) {
        pthread_once(&g_emutls_once, ps5_emutls_init_key);
        pthread_mutex_lock(&g_emutls_lock);
        idx = ctrl->object.index;
        if (idx == 0) {
            idx = ++g_emutls_num_objects;
            __atomic_store_n(&ctrl->object.index, idx, __ATOMIC_RELEASE);
        }
        pthread_mutex_unlock(&g_emutls_lock);
    }

    ps5_emutls_array *arr = (ps5_emutls_array *)pthread_getspecific(g_emutls_key);
    if (!arr) {
        uintptr_t new_cap = (idx + 16u + 15u) & ~(uintptr_t)15u;
        size_t bytes = sizeof(ps5_emutls_array) + new_cap * sizeof(void *);
        arr = (ps5_emutls_array *)malloc(bytes);
        if (!arr) abort();
        arr->skip_destructor_rounds = PS5_EMUTLS_SKIP_ROUNDS;
        arr->size = new_cap;
        memset(arr->data, 0, new_cap * sizeof(void *));
        if (pthread_setspecific(g_emutls_key, (void *)arr) != 0) abort();
    } else if (idx > arr->size) {
        uintptr_t old_cap = arr->size;
        uintptr_t new_cap = (idx + 16u + 15u) & ~(uintptr_t)15u;
        size_t bytes = sizeof(ps5_emutls_array) + new_cap * sizeof(void *);
        ps5_emutls_array *narr = (ps5_emutls_array *)realloc(arr, bytes);
        if (!narr) abort();
        memset(narr->data + old_cap, 0, (new_cap - old_cap) * sizeof(void *));
        narr->size = new_cap;
        arr = narr;
        if (pthread_setspecific(g_emutls_key, (void *)arr) != 0) abort();
    }

    void *obj = arr->data[idx - 1];
    if (!obj) {
        obj = ps5_emutls_alloc_var(ctrl);
        arr->data[idx - 1] = obj;
    }
    return obj;
}

/* Dead reference from CoreCLR threadstatics.cpp when FEATURE_EMULATED_TLS is on */
void *__tls_get_addr(void *ti) {
    (void)ti;
    return NULL;
}

/* libkernel_sys.prx shims */
int ptrace(int request, pid_t pid, caddr_t addr, int data) {
    (void)request; (void)pid; (void)addr; (void)data;
    errno = ENOSYS;
    return -1;
}

int fstatfs(int fd, struct statfs *buf) {
    (void)fd;
    if (buf) memset(buf, 0, sizeof(*buf));
    errno = ENOSYS;
    return -1;
}

int link(const char *path1, const char *path2) {
    (void)path1; (void)path2;
    errno = ENOTSUP;
    return -1;
}

int symlink(const char *path1, const char *path2) {
    (void)path1; (void)path2;
    errno = ENOTSUP;
    return -1;
}

long pathconf(const char *path, int name) {
    (void)path;
    switch (name) {
        case _PC_PATH_MAX: return 1024;
        case _PC_NAME_MAX: return 255;
        case _PC_LINK_MAX: return 1;
        case _PC_PIPE_BUF: return 512;
        default: return -1;
    }
}

/* libScePosixForWebKit.prx shims */
int isatty(int fd) {
    (void)fd;
    return 0;
}

const char *gai_strerror(int ecode) {
    switch (ecode) {
        case 0: return "Success";
        case EAI_AGAIN: return "Temporary failure in name resolution";
        case EAI_BADFLAGS: return "Invalid value for ai_flags";
        case EAI_FAIL: return "Non-recoverable failure in name resolution";
        case EAI_FAMILY: return "ai_family not supported";
        case EAI_MEMORY: return "Memory allocation failure";
        case EAI_NONAME: return "Hostname or service not known";
        case EAI_SERVICE: return "Service not supported for ai_socktype";
        case EAI_SOCKTYPE: return "ai_socktype not supported";
        case EAI_SYSTEM: return "System error";
        default: return "Unknown resolver error";
    }
}

int getnameinfo(const struct sockaddr *sa, socklen_t salen,
                char *host, size_t hostlen,
                char *serv, size_t servlen, int flags) {
    (void)salen; (void)flags;
    if (!sa) return EAI_FAIL;
    if (sa->sa_family == AF_INET) {
        const struct sockaddr_in *in = (const struct sockaddr_in *)sa;
        if (host && hostlen > 0) {
            if (!inet_ntop(AF_INET, &in->sin_addr, host, (socklen_t)hostlen)) return EAI_OVERFLOW;
        }
        if (serv && servlen > 0) {
            snprintf(serv, servlen, "%u", (unsigned)ntohs(in->sin_port));
        }
        return 0;
    }
    if (sa->sa_family == AF_INET6) {
        const struct sockaddr_in6 *in6 = (const struct sockaddr_in6 *)sa;
        if (host && hostlen > 0) {
            if (!inet_ntop(AF_INET6, &in6->sin6_addr, host, (socklen_t)hostlen)) return EAI_OVERFLOW;
        }
        if (serv && servlen > 0) {
            snprintf(serv, servlen, "%u", (unsigned)ntohs(in6->sin6_port));
        }
        return 0;
    }
    return EAI_FAMILY;
}

/* Real RFC 1035 UDP DNS resolver for PS5 (libps5platform's ps5_getaddrinfo is a stub returning EAI_FAIL) */
#include <sys/time.h>

static uint16_t ps5_parse_port(const char *service) {
    if (!service || !service[0]) return 0;
    if (strcasecmp(service, "http") == 0) return 80;
    if (strcasecmp(service, "https") == 0) return 443;
    char *end = NULL;
    long v = strtol(service, &end, 10);
    if (end && *end == '\0' && v >= 0 && v <= 65535) return (uint16_t)v;
    return 0;
}

static struct addrinfo *ps5_make_ai_v4(uint32_t addr_be, uint16_t port_host, int socktype, int protocol) {
    struct addrinfo *ai = (struct addrinfo *)calloc(1, sizeof(struct addrinfo) + sizeof(struct sockaddr_in));
    if (!ai) return NULL;
    struct sockaddr_in *sin = (struct sockaddr_in *)(ai + 1);
    sin->sin_len = sizeof(struct sockaddr_in);
    sin->sin_family = AF_INET;
    sin->sin_port = htons(port_host);
    sin->sin_addr.s_addr = addr_be;
    ai->ai_family = AF_INET;
    ai->ai_socktype = socktype ? socktype : SOCK_STREAM;
    ai->ai_protocol = protocol;
    ai->ai_addrlen = sizeof(struct sockaddr_in);
    ai->ai_addr = (struct sockaddr *)sin;
    return ai;
}

static int ps5_dns_skip_name(const uint8_t *pkt, size_t len, size_t off, size_t *next_off) {
    size_t pos = off;
    int jumps = 0;
    while (pos < len) {
        uint8_t c = pkt[pos];
        if (c == 0) {
            if (jumps == 0) *next_off = pos + 1;
            return 0;
        }
        if ((c & 0xC0u) == 0xC0u) {
            if (pos + 1 >= len) return -1;
            if (jumps == 0) *next_off = pos + 2;
            pos = (size_t)(((c & 0x3Fu) << 8) | pkt[pos + 1]);
            if (++jumps > 16) return -1;
        } else {
            pos += 1u + c;
        }
    }
    return -1;
}

static int ps5_dns_query_a(const char *host, uint32_t *out_addrs, int max_addrs) {
    if (!host || !host[0] || max_addrs <= 0) return 0;
    uint8_t q[512];
    memset(q, 0, sizeof(q));
    static uint16_t s_txid = 0x4242;
    uint16_t txid = ++s_txid;
    q[0] = (uint8_t)(txid >> 8);
    q[1] = (uint8_t)(txid & 0xFF);
    q[2] = 0x01; /* RD = 1 */
    q[5] = 0x01; /* QDCOUNT = 1 */
    size_t pos = 12;
    const char *p = host;
    while (*p) {
        const char *dot = strchr(p, '.');
        size_t lab = dot ? (size_t)(dot - p) : strlen(p);
        if (lab == 0) {
            if (dot) { p = dot + 1; continue; }
            break;
        }
        if (lab > 63 || pos + 1 + lab + 5 >= sizeof(q)) return 0;
        q[pos++] = (uint8_t)lab;
        memcpy(q + pos, p, lab);
        pos += lab;
        if (!dot) break;
        p = dot + 1;
    }
    q[pos++] = 0x00;
    q[pos++] = 0x00; q[pos++] = 0x01; /* QTYPE = A */
    q[pos++] = 0x00; q[pos++] = 0x01; /* QCLASS = IN */

    static const char *kServers[] = { "1.1.1.1", "8.8.8.8", "9.9.9.9" };
    for (size_t si = 0; si < sizeof(kServers) / sizeof(kServers[0]); si++) {
        int s = socket(AF_INET, SOCK_DGRAM, 0);
        if (s < 0) continue;
        struct timeval tv;
        tv.tv_sec = 2;
        tv.tv_usec = 500000;
        (void)setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));
        (void)setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, &tv, sizeof(tv));

        struct sockaddr_in dst;
        memset(&dst, 0, sizeof(dst));
        dst.sin_len = sizeof(dst);
        dst.sin_family = AF_INET;
        dst.sin_port = htons(53);
        inet_pton(AF_INET, kServers[si], &dst.sin_addr);

        if (sendto(s, q, pos, 0, (struct sockaddr *)&dst, sizeof(dst)) != (ssize_t)pos) {
            close(s);
            continue;
        }
        uint8_t resp[1500];
        ssize_t n = recvfrom(s, resp, sizeof(resp), 0, NULL, NULL);
        close(s);
        if (n < 12) continue;
        if (resp[0] != q[0] || resp[1] != q[1]) continue;
        uint16_t qdcount = (uint16_t)((resp[4] << 8) | resp[5]);
        uint16_t ancount = (uint16_t)((resp[6] << 8) | resp[7]);
        size_t off = 12;
        int bad = 0;
        for (uint16_t i = 0; i < qdcount; i++) {
            size_t next = 0;
            if (ps5_dns_skip_name(resp, (size_t)n, off, &next) != 0 || next + 4 > (size_t)n) { bad = 1; break; }
            off = next + 4;
        }
        if (bad) continue;
        int found = 0;
        for (uint16_t i = 0; i < ancount && found < max_addrs; i++) {
            size_t next = 0;
            if (ps5_dns_skip_name(resp, (size_t)n, off, &next) != 0 || next + 10 > (size_t)n) break;
            uint16_t rtype = (uint16_t)((resp[next] << 8) | resp[next + 1]);
            uint16_t rclass = (uint16_t)((resp[next + 2] << 8) | resp[next + 3]);
            uint16_t rdlen = (uint16_t)((resp[next + 8] << 8) | resp[next + 9]);
            size_t rdata = next + 10;
            if (rdata + rdlen > (size_t)n) break;
            if (rtype == 1 && rclass == 1 && rdlen == 4) {
                uint32_t ip_be = 0;
                memcpy(&ip_be, resp + rdata, 4);
                out_addrs[found++] = ip_be;
            }
            off = rdata + rdlen;
        }
        if (found > 0) return found;
    }
    return 0;
}

int __wrap_ps5_getaddrinfo(const char *node, const char *service,
                           const struct addrinfo *hints, struct addrinfo **result) {
    if (!result) return EAI_FAIL;
    *result = NULL;
    int fam = hints ? hints->ai_family : AF_UNSPEC;
    int stype = hints ? hints->ai_socktype : 0;
    int proto = hints ? hints->ai_protocol : 0;
    uint16_t port = ps5_parse_port(service);

    if (!node || !node[0]) {
        uint32_t addr = (hints && (hints->ai_flags & AI_PASSIVE)) ? htonl(INADDR_ANY) : htonl(INADDR_LOOPBACK);
        struct addrinfo *ai = ps5_make_ai_v4(addr, port, stype, proto);
        if (!ai) return EAI_MEMORY;
        *result = ai;
        return 0;
    }

    if (fam == AF_INET6) {
        struct in6_addr a6;
        if (inet_pton(AF_INET6, node, &a6) == 1) {
            struct addrinfo *ai = (struct addrinfo *)calloc(1, sizeof(struct addrinfo) + sizeof(struct sockaddr_in6));
            if (!ai) return EAI_MEMORY;
            struct sockaddr_in6 *s6 = (struct sockaddr_in6 *)(ai + 1);
            s6->sin6_len = sizeof(struct sockaddr_in6);
            s6->sin6_family = AF_INET6;
            s6->sin6_port = htons(port);
            s6->sin6_addr = a6;
            ai->ai_family = AF_INET6;
            ai->ai_socktype = stype ? stype : SOCK_STREAM;
            ai->ai_protocol = proto;
            ai->ai_addrlen = sizeof(struct sockaddr_in6);
            ai->ai_addr = (struct sockaddr *)s6;
            *result = ai;
            return 0;
        }
        return EAI_NONAME;
    }

    struct in_addr a4;
    if (inet_pton(AF_INET, node, &a4) == 1) {
        struct addrinfo *ai = ps5_make_ai_v4(a4.s_addr, port, stype, proto);
        if (!ai) return EAI_MEMORY;
        *result = ai;
        return 0;
    }
    if (strcasecmp(node, "localhost") == 0) {
        struct addrinfo *ai = ps5_make_ai_v4(htonl(INADDR_LOOPBACK), port, stype, proto);
        if (!ai) return EAI_MEMORY;
        *result = ai;
        return 0;
    }
    if (hints && (hints->ai_flags & AI_NUMERICHOST)) {
        return EAI_NONAME;
    }

    uint32_t addrs[8];
    int count = ps5_dns_query_a(node, addrs, 8);
    if (count <= 0) {
        return EAI_NONAME;
    }
    struct addrinfo *head = NULL;
    struct addrinfo *tail = NULL;
    for (int i = 0; i < count; i++) {
        struct addrinfo *ai = ps5_make_ai_v4(addrs[i], port, stype, proto);
        if (!ai) break;
        if (!head) head = ai;
        else tail->ai_next = ai;
        tail = ai;
    }
    if (!head) return EAI_MEMORY;
    *result = head;
    return 0;
}

void __wrap_ps5_freeaddrinfo(struct addrinfo *res) {
    while (res) {
        struct addrinfo *next = res->ai_next;
        free(res);
        res = next;
    }
}

struct hostent *gethostbyname(const char *name) {
    static struct hostent s_he;
    static char s_name[256];
    static struct in_addr s_addr;
    static char *s_addr_list[2];
    static char *s_aliases[1] = { NULL };

    if (!name) return NULL;
    struct addrinfo hints;
    memset(&hints, 0, sizeof(hints));
    hints.ai_family = AF_INET;
    hints.ai_socktype = SOCK_STREAM;
    struct addrinfo *res = NULL;
    if (getaddrinfo(name, NULL, &hints, &res) != 0 || !res) {
        return NULL;
    }
    const struct sockaddr_in *in = (const struct sockaddr_in *)res->ai_addr;
    s_addr = in->sin_addr;
    freeaddrinfo(res);

    strncpy(s_name, name, sizeof(s_name) - 1);
    s_name[sizeof(s_name) - 1] = '\0';
    s_addr_list[0] = (char *)&s_addr;
    s_addr_list[1] = NULL;
    s_he.h_name = s_name;
    s_he.h_aliases = s_aliases;
    s_he.h_addrtype = AF_INET;
    s_he.h_length = (int)sizeof(struct in_addr);
    s_he.h_addr_list = s_addr_list;
    return &s_he;
}

/* libSceLibcInternal.prx shims missing from libc.prx */
static uint32_t g_prng_state = 0x12345678u;

void srandom(unsigned long seed) {
    g_prng_state = (uint32_t)seed ? (uint32_t)seed : 0x12345678u;
}

long random(void) {
    uint32_t x = g_prng_state;
    x ^= x << 13;
    x ^= x >> 17;
    x ^= x << 5;
    g_prng_state = x;
    return (long)(x & 0x7FFFFFFFu);
}

int getifaddrs(struct ifaddrs **ifap) {
    if (ifap) *ifap = NULL;
    return 0;
}

void freeifaddrs(struct ifaddrs *ifa) {
    (void)ifa;
}

#include <stdbool.h>
extern void tml_ps5_log(const char *msg);
/* Upgrade legacy PS4-style type 3 (WC_GARLIC, uncached on PS5!) in CoreCLR's
 * ps5_vmem_commit to PS5_KERNEL_DIRECT_TYPE_CPU (12, full L1/L2/L3 WB cached).
 * Gives a ~50x-100x speedup for GC heap reads and RyuJIT code execution. */
extern int32_t __real_sceKernelAllocateDirectMemory(int64_t search_start, int64_t search_end,
                                                    size_t length, size_t alignment,
                                                    int memory_type, int64_t *physical_start);
extern int32_t __real_sceKernelReleaseDirectMemory(int64_t physical_start, size_t length);

static uint64_t g_dmem_live_total = 0;
static uint64_t g_dmem_live_2m = 0;
static uint64_t g_dmem_live_64k = 0;
static uint64_t g_dmem_alloc_cnt = 0;
static uint64_t g_dmem_free_cnt = 0;
static uint64_t g_dmem_free_bytes = 0;
static uint64_t g_dmem_next_log = 512ULL * 1024 * 1024;
static int g_dmem_fail_log_n = 0;

static uint64_t g_gpu_tex_cnt = 0;
static uint64_t g_gpu_tex_raw_bytes = 0;
static uint64_t g_gpu_tex_gt2m_cnt = 0;
static uint32_t g_gpu_tex_max_w = 0, g_gpu_tex_max_h = 0;
static uint64_t g_gpu_tb_cnt = 0, g_gpu_tb_bytes = 0;
static uint64_t g_gpu_buf_cnt = 0, g_gpu_buf_bytes = 0;
static uint64_t g_gpu_wait_cnt = 0;

typedef struct {
    int type;
    int format;
    uint32_t usage;
    uint32_t width;
    uint32_t height;
    uint32_t layer_count_or_depth;
    uint32_t num_levels;
    int sample_count;
    uint32_t props;
} ps5_sdl_tex_info_t;

typedef struct {
    uint32_t usage;
    uint32_t size;
    uint32_t props;
} ps5_sdl_buf_info_t;

extern void *__real_SDL_CreateGPUTexture(void *device, const ps5_sdl_tex_info_t *info);
extern void *__real_SDL_CreateGPUTransferBuffer(void *device, const ps5_sdl_buf_info_t *info);
extern void *__real_SDL_CreateGPUBuffer(void *device, const ps5_sdl_buf_info_t *info);

void *__wrap_SDL_CreateGPUTexture(void *device, const ps5_sdl_tex_info_t *info) {
    if (info) {
        uint64_t raw = (uint64_t)info->width * (uint64_t)info->height * 4ULL *
                       (info->layer_count_or_depth ? info->layer_count_or_depth : 1ULL);
        __sync_add_and_fetch(&g_gpu_tex_cnt, 1);
        __sync_add_and_fetch(&g_gpu_tex_raw_bytes, raw);
        if (raw > 2ULL * 1024 * 1024) __sync_add_and_fetch(&g_gpu_tex_gt2m_cnt, 1);
        if (info->width > g_gpu_tex_max_w) g_gpu_tex_max_w = info->width;
        if (info->height > g_gpu_tex_max_h) g_gpu_tex_max_h = info->height;
    }
    return __real_SDL_CreateGPUTexture(device, info);
}

void *__wrap_SDL_CreateGPUTransferBuffer(void *device, const ps5_sdl_buf_info_t *info) {
    if (info) {
        __sync_add_and_fetch(&g_gpu_tb_cnt, 1);
        __sync_add_and_fetch(&g_gpu_tb_bytes, (uint64_t)info->size);
    }
    return __real_SDL_CreateGPUTransferBuffer(device, info);
}

void *__wrap_SDL_CreateGPUBuffer(void *device, const ps5_sdl_buf_info_t *info) {
    if (info) {
        __sync_add_and_fetch(&g_gpu_buf_cnt, 1);
        __sync_add_and_fetch(&g_gpu_buf_bytes, (uint64_t)info->size);
    }
    return __real_SDL_CreateGPUBuffer(device, info);
}

int32_t __wrap_sceKernelAllocateDirectMemory(int64_t search_start, int64_t search_end,
                                             size_t length, size_t alignment,
                                             int memory_type, int64_t *physical_start) {
    if (memory_type == 3) {
        memory_type = PS5_KERNEL_DIRECT_TYPE_CPU; /* 12 */
    }
    int32_t rc = __real_sceKernelAllocateDirectMemory(search_start, search_end, length, alignment,
                                                      memory_type, physical_start);
    if (rc == 0) {
        uint64_t tot = __sync_add_and_fetch(&g_dmem_live_total, (uint64_t)length);
        __sync_add_and_fetch(&g_dmem_alloc_cnt, 1);
        if (alignment >= 0x200000) {
            __sync_add_and_fetch(&g_dmem_live_2m, (uint64_t)length);
        } else {
            __sync_add_and_fetch(&g_dmem_live_64k, (uint64_t)length);
        }
        if (tot >= g_dmem_next_log) {
            g_dmem_next_log = tot + (1024ULL * 1024 * 1024);
            char buf[320];
            snprintf(buf, sizeof(buf),
                     "[DMEM] live=%lluM (2M=%lluM small=%lluM freed=%lluM) | tex=%llu(raw=%lluM >2M=%llu max=%ux%u) tb=%llu(%lluM) buf=%llu(%lluM) waits=%llu | last=0x%zx/0x%zx",
                     (unsigned long long)(tot >> 20),
                     (unsigned long long)(g_dmem_live_2m >> 20),
                     (unsigned long long)(g_dmem_live_64k >> 20),
                     (unsigned long long)(g_dmem_free_bytes >> 20),
                     (unsigned long long)g_gpu_tex_cnt,
                     (unsigned long long)(g_gpu_tex_raw_bytes >> 20),
                     (unsigned long long)g_gpu_tex_gt2m_cnt,
                     g_gpu_tex_max_w, g_gpu_tex_max_h,
                     (unsigned long long)g_gpu_tb_cnt, (unsigned long long)(g_gpu_tb_bytes >> 20),
                     (unsigned long long)g_gpu_buf_cnt, (unsigned long long)(g_gpu_buf_bytes >> 20),
                     (unsigned long long)g_gpu_wait_cnt,
                     length, alignment);
            tml_ps5_log(buf);
        }
    } else if (g_dmem_fail_log_n < 4) {
        g_dmem_fail_log_n++;
        char buf[320];
        snprintf(buf, sizeof(buf),
                 "[SHIM] AllocDMEM(len=0x%zx align=0x%zx) FAIL rc=0x%x | live=%lluM (2M=%lluM small=%lluM) | tex=%llu(raw=%lluM >2M=%llu max=%ux%u) tb=%llu(%lluM) buf=%llu(%lluM) waits=%llu",
                 length, alignment, (unsigned)rc,
                 (unsigned long long)(g_dmem_live_total >> 20),
                 (unsigned long long)(g_dmem_live_2m >> 20),
                 (unsigned long long)(g_dmem_live_64k >> 20),
                 (unsigned long long)g_gpu_tex_cnt,
                 (unsigned long long)(g_gpu_tex_raw_bytes >> 20),
                 (unsigned long long)g_gpu_tex_gt2m_cnt,
                 g_gpu_tex_max_w, g_gpu_tex_max_h,
                 (unsigned long long)g_gpu_tb_cnt, (unsigned long long)(g_gpu_tb_bytes >> 20),
                 (unsigned long long)g_gpu_buf_cnt, (unsigned long long)(g_gpu_buf_bytes >> 20),
                 (unsigned long long)g_gpu_wait_cnt);
        tml_ps5_log(buf);
    }
    return rc;
}

int32_t __wrap_sceKernelReleaseDirectMemory(int64_t physical_start, size_t length) {
    int32_t rc = __real_sceKernelReleaseDirectMemory(physical_start, length);
    if (rc == 0) {
        __sync_sub_and_fetch(&g_dmem_live_total, (uint64_t)length);
        __sync_add_and_fetch(&g_dmem_free_cnt, 1);
        __sync_add_and_fetch(&g_dmem_free_bytes, (uint64_t)length);
    }
    return rc;
}

/* Recycle SDL_GPU Vulkan upload transfer buffers synchronously ONLY during massive
 * texture-upload bursts (e.g. 25,000+ modded textures during mod load) so FNA3D's 16 MiB
 * staging ring cannot cycle out gigabytes of 64 MiB VkDeviceMemory blocks.
 * Normal gameplay frames (1-5 small dynamic lighting/map uploads per frame) take the
 * non-blocking async path with ZERO GPU stalls! */
typedef struct {
    void *texture;
    uint32_t mip_level;
    uint32_t layer;
    uint32_t x;
    uint32_t y;
    uint32_t z;
    uint32_t w;
    uint32_t h;
    uint32_t d;
} ps5_sdl_tex_region_t;

extern void *__real_SDL_AcquireGPUCommandBuffer(void *device);
extern void  __real_SDL_DestroyGPUDevice(void *device);
extern void  __real_SDL_UploadToGPUTexture(void *copy_pass, const void *src, const ps5_sdl_tex_region_t *dst, bool cycle);
extern bool  __real_SDL_SubmitGPUCommandBuffer(void *cmdbuf);
extern void *SDL_SubmitGPUCommandBufferAndAcquireFence(void *cmdbuf);
extern bool  SDL_WaitForGPUFences(void *device, bool wait_all, void *const *fences, uint32_t num_fences);
extern void  SDL_ReleaseGPUFence(void *device, void *fence);

static void *volatile g_sdl_gpu_device = NULL;
static volatile uint32_t g_gpu_tex_uploads_pending = 0;
static volatile uint64_t g_gpu_upload_bytes_since_wait = 0;

void *__wrap_SDL_AcquireGPUCommandBuffer(void *device) {
    g_sdl_gpu_device = device;
    return __real_SDL_AcquireGPUCommandBuffer(device);
}

void __wrap_SDL_DestroyGPUDevice(void *device) {
    if (g_sdl_gpu_device == device) {
        g_sdl_gpu_device = NULL;
        g_gpu_tex_uploads_pending = 0;
        g_gpu_upload_bytes_since_wait = 0;
    }
    __real_SDL_DestroyGPUDevice(device);
}

void __wrap_SDL_UploadToGPUTexture(void *copy_pass, const void *src, const ps5_sdl_tex_region_t *dst, bool cycle) {
    __sync_add_and_fetch(&g_gpu_tex_uploads_pending, 1);
    uint64_t est = 65536ULL;
    if (dst && dst->w > 0 && dst->h > 0) {
        est = (uint64_t)dst->w * (uint64_t)dst->h * 4ULL;
    }
    __sync_add_and_fetch(&g_gpu_upload_bytes_since_wait, est);
    __real_SDL_UploadToGPUTexture(copy_pass, src, dst, cycle);
}

bool __wrap_SDL_SubmitGPUCommandBuffer(void *cmdbuf) {
    void *dev = g_sdl_gpu_device;
    uint32_t uploads = __sync_lock_test_and_set(&g_gpu_tex_uploads_pending, 0);
    if (uploads > 0 && dev != NULL) {
        uint64_t pending_bytes = __sync_add_and_fetch(&g_gpu_upload_bytes_since_wait, 0);
        if (uploads >= 48 || pending_bytes >= (32ULL * 1024 * 1024)) {
            __sync_lock_test_and_set(&g_gpu_upload_bytes_since_wait, 0);
            void *fence = SDL_SubmitGPUCommandBufferAndAcquireFence(cmdbuf);
            if (fence != NULL) {
                __sync_add_and_fetch(&g_gpu_wait_cnt, 1);
                (void)SDL_WaitForGPUFences(dev, true, &fence, 1);
                SDL_ReleaseGPUFence(dev, fence);
                return true;
            }
            return false;
        }
    }
    return __real_SDL_SubmitGPUCommandBuffer(cmdbuf);
}

/*
 * PS5 USB Keyboard multi-port + launcher-handoff + focus shim.
 * SDL_ps5video.c opens only index 0 and closes it when the launcher calls SDL_Quit().
 * Real USB keyboards on PS5 (especially multi-interface / hub / NKRO keyboards) often
 * appear on index 1..3, and reopening across SDL_Quit/SDL_Init can lose focus.
 * We open all 4 indices (0..3) once, keep them open for the lifetime of the process,
 * poll all open indices in sceKeyboardRead, and ensure SDL3 keyboard focus is active.
 */
typedef struct {
    uint64_t time;
    uint8_t  intercepted;
    uint8_t  reserved0[7];
    uint8_t  connected;
    uint8_t  reserved1[3];
    int32_t  length;
    uint32_t leds;
    uint32_t modifiers;
    uint16_t keys[16];
    uint8_t  reserved2[32];
} ps5_kb_pkt_shim_t;

extern int __real_sceKeyboardOpen(int32_t user_id, int32_t type, int32_t index, const void *params);
extern int __real_sceKeyboardRead(int32_t handle, void *packets, int32_t count);
extern int __real_sceKeyboardClose(int32_t handle);
extern void __real_SDL_SendKeyboardKey(uint64_t timestamp, uint32_t kb_id, int rawcode, int scancode, bool down);
extern void *SDL_GetKeyboardFocus(void);
extern void *SDL_GetMouseFocus(void);
extern void **SDL_GetWindows(int *count);
extern bool SDL_SetKeyboardFocus(void *window);
extern void SDL_free(void *mem);

static pthread_mutex_t g_kb_lock = PTHREAD_MUTEX_INITIALIZER;
static int g_kb_handles[4] = { -1, -1, -1, -1 };
static ps5_kb_pkt_shim_t g_kb_last[4];
static int g_kb_inited = 0;
static int g_kb_pkt_logged = 0;
static int g_kb_key_logged = 0;

static void ps5_ensure_sdl_kb_focus(void) {
    if (SDL_GetKeyboardFocus() != NULL) return;
    void *win = SDL_GetMouseFocus();
    if (!win) {
        int cnt = 0;
        void **wins = SDL_GetWindows(&cnt);
        if (wins) {
            if (cnt > 0) win = wins[0];
            SDL_free(wins);
        }
    }
    if (win) {
        (void)SDL_SetKeyboardFocus(win);
    }
}

int __wrap_sceKeyboardOpen(int32_t user_id, int32_t type, int32_t index, const void *params) {
    pthread_mutex_lock(&g_kb_lock);
    if (!g_kb_inited) {
        g_kb_inited = 1;
        memset(g_kb_last, 0, sizeof(g_kb_last));
        uint64_t zparam = 0;
        const void *p = params ? params : &zparam;
        for (int i = 0; i < 4; i++) {
            int h = __real_sceKeyboardOpen(user_id, type, i, p);
            if (h < 0 && p != NULL) {
                h = __real_sceKeyboardOpen(user_id, type, i, NULL);
            }
            g_kb_handles[i] = h;
        }
        char buf[224];
        snprintf(buf, sizeof(buf),
                 "[KB] sceKeyboardOpen(user=%d type=%d): h0=0x%x h1=0x%x h2=0x%x h3=0x%x",
                 user_id, type,
                 (unsigned)g_kb_handles[0], (unsigned)g_kb_handles[1],
                 (unsigned)g_kb_handles[2], (unsigned)g_kb_handles[3]);
        tml_ps5_log(buf);
    }
    int ret = (index >= 0 && index < 4 && g_kb_handles[index] >= 0) ? g_kb_handles[index] : -1;
    if (ret < 0) {
        for (int i = 0; i < 4; i++) {
            if (g_kb_handles[i] >= 0) { ret = g_kb_handles[i]; break; }
        }
    }
    pthread_mutex_unlock(&g_kb_lock);
    return ret;
}

int __wrap_sceKeyboardClose(int32_t handle) {
    /* Keep handles alive across launcher -> tModLoader SDL_Quit/SDL_Init handoff */
    (void)handle;
    return 0;
}

int __wrap_sceKeyboardRead(int32_t handle, void *packets, int32_t count) {
    if (!packets || count <= 0) return 0;
    if (!g_kb_inited && handle >= 0) {
        return __real_sceKeyboardRead(handle, packets, count);
    }
    ps5_kb_pkt_shim_t *out = (ps5_kb_pkt_shim_t *)packets;
    int any_update = 0;

    /* Poll all open keyboard indices (0..3) and update per-port latest state.
     * Emit ONE merged packet uniting keys/modifiers across all connected ports so
     * an idle secondary HID interface (e.g. a gaming mouse's macro keyboard on h0)
     * never clobbers/releases keys held on the actual USB keyboard (e.g. h1). */
    for (int idx = 0; idx < 4; idx++) {
        int h = g_kb_handles[idx];
        if (h < 0) continue;
        ps5_kb_pkt_shim_t tmp[16];
        int n = __real_sceKeyboardRead(h, tmp, 16);
        if (n <= 0) continue;
        for (int j = 0; j < n; j++) {
            if (g_kb_pkt_logged < 4 && (tmp[j].connected || tmp[j].length > 0 || tmp[j].modifiers != 0)) {
                g_kb_pkt_logged++;
                char buf[256];
                snprintf(buf, sizeof(buf),
                         "[KB] idx=%d pkt: conn=%u int=%u len=%d mods=0x%x leds=0x%x k0=0x%x k1=0x%x",
                         idx, (unsigned)tmp[j].connected, (unsigned)tmp[j].intercepted,
                         tmp[j].length, (unsigned)tmp[j].modifiers, (unsigned)tmp[j].leds,
                         (unsigned)tmp[j].keys[0], (unsigned)tmp[j].keys[1]);
                tml_ps5_log(buf);
            }
            g_kb_last[idx] = tmp[j];
            any_update = 1;
        }
    }
    if (!any_update) return 0;

    ps5_kb_pkt_shim_t merged;
    memset(&merged, 0, sizeof(merged));
    for (int idx = 0; idx < 4; idx++) {
        const ps5_kb_pkt_shim_t *p = &g_kb_last[idx];
        if (!p->connected) continue;
        merged.connected = 1;
        if (p->time > merged.time) merged.time = p->time;
        merged.modifiers |= p->modifiers;
        merged.leds |= p->leds;
        int len = p->length;
        if (len > 16) len = 16;
        for (int k = 0; k < len; k++) {
            uint16_t key = p->keys[k];
            if ((key & 0xFFu) < 4u) continue;
            int dup = 0;
            for (int m = 0; m < merged.length; m++) {
                if (merged.keys[m] == key) { dup = 1; break; }
            }
            if (!dup && merged.length < 16) {
                merged.keys[merged.length++] = key;
            }
        }
    }
    if (!merged.connected) return 0;
    ps5_ensure_sdl_kb_focus();
    out[0] = merged;
    return 1;
}

void __wrap_SDL_SendKeyboardKey(uint64_t timestamp, uint32_t kb_id, int rawcode, int scancode, bool down) {
    ps5_ensure_sdl_kb_focus();
    if (down && g_kb_key_logged < 5) {
        g_kb_key_logged++;
        char buf[160];
        snprintf(buf, sizeof(buf), "[KB] SDL_SendKeyboardKey(sc=%d down=%d focus=%p)",
                 scancode, (int)down, SDL_GetKeyboardFocus());
        tml_ps5_log(buf);
    }
    __real_SDL_SendKeyboardKey(timestamp, kb_id, rawcode, scancode, down);
}

extern int32_t __real_sceKernelMprotect(const void *address, size_t length, int protection);
static int g_kmp_err_log_n = 0;
int32_t __wrap_sceKernelMprotect(const void *address, size_t length, int protection) {
    /* CoreCLR shares 64 KiB direct-memory chunks across 16 KiB executable (JIT/stub)
     * and non-executable (LoaderHeap) pages. When ps5_vmem_commit commits a neighboring
     * RW 16 KiB page in an already-RWX 64 KiB chunk, it calls sceKernelMprotect(chunk, 64K, RW),
     * which would strip CPU_EXEC from live JIT code! Preserve CPU_EXEC if already set. */
    if (protection != 0 && (protection & PS5_KERNEL_PROT_CPU_EXEC) == 0 && address != NULL) {
        uintptr_t cur = (uintptr_t)address;
        uintptr_t end = cur + length;
        while (cur < end) {
            void *qs = NULL;
            void *qe = NULL;
            uint32_t qp = 0;
            if (sceKernelQueryMemoryProtection((void *)cur, &qs, &qe, &qp) != 0 || (uintptr_t)qe <= cur) {
                break;
            }
            if ((qp & PS5_KERNEL_PROT_CPU_EXEC) != 0) {
                protection |= PS5_KERNEL_PROT_CPU_EXEC;
                break;
            }
            cur = (uintptr_t)qe;
        }
    }
    int32_t rc = __real_sceKernelMprotect(address, length, protection);
    if (rc != 0 && g_kmp_err_log_n < 32) {
        g_kmp_err_log_n++;
        void *qstart = NULL;
        void *qend = NULL;
        uint32_t qprot = 0;
        int32_t qrc = sceKernelQueryMemoryProtection((void *)address, &qstart, &qend, &qprot);
        char buf[256];
        snprintf(buf, sizeof(buf),
                 "[SHIM] sceKernelMprotect(addr=%p, len=0x%zx, prot=0x%x) FAILED rc=0x%x (q=%d [%p..%p) qprot=0x%x)",
                 address, length, protection, (unsigned)rc, qrc, qstart, qend, qprot);
        tml_ps5_log(buf);
    }
    return rc;
}

extern void *__real_ps5_vmem_reserve(void *preferred_addr, size_t size, size_t alignment, uintptr_t near_anchor);
extern void *__real_ps5_vmem_reserve_in_range(uintptr_t range_start, uintptr_t range_end, size_t size);
extern bool  __real_ps5_vmem_commit(void *addr, size_t size, int posix_prot);
extern bool  __real_ps5_vmem_decommit(void *addr, size_t size);
extern bool  __real_ps5_vmem_release(void *addr, size_t size);

static pthread_mutex_t g_vmem_shim_lock = PTHREAD_MUTEX_INITIALIZER;

void *__wrap_ps5_vmem_reserve(void *preferred_addr, size_t size, size_t alignment, uintptr_t near_anchor) {
    pthread_mutex_lock(&g_vmem_shim_lock);
    void *p = __real_ps5_vmem_reserve(preferred_addr, size, alignment, near_anchor);
    pthread_mutex_unlock(&g_vmem_shim_lock);
    if (!p) {
        char buf[192];
        snprintf(buf, sizeof(buf), "[SHIM] ps5_vmem_reserve(pref=%p, sz=0x%zx, align=0x%zx, anchor=0x%lx) FAILED errno=%d",
                 preferred_addr, size, alignment, (unsigned long)near_anchor, errno);
        tml_ps5_log(buf);
    }
    return p;
}

void *__wrap_ps5_vmem_reserve_in_range(uintptr_t range_start, uintptr_t range_end, size_t size) {
    pthread_mutex_lock(&g_vmem_shim_lock);
    void *p = __real_ps5_vmem_reserve_in_range(range_start, range_end, size);
    pthread_mutex_unlock(&g_vmem_shim_lock);
    if (!p) {
        char buf[192];
        snprintf(buf, sizeof(buf), "[SHIM] ps5_vmem_reserve_in_range([0x%lx..0x%lx), sz=0x%zx) FAILED errno=%d",
                 (unsigned long)range_start, (unsigned long)range_end, size, errno);
        tml_ps5_log(buf);
    }
    return p;
}

bool __wrap_ps5_vmem_commit(void *addr, size_t size, int posix_prot) {
    pthread_mutex_lock(&g_vmem_shim_lock);
    bool ok = __real_ps5_vmem_commit(addr, size, posix_prot);
    pthread_mutex_unlock(&g_vmem_shim_lock);
    if (!ok) {
        char buf[192];
        snprintf(buf, sizeof(buf), "[SHIM] ps5_vmem_commit(addr=%p, sz=0x%zx, prot=0x%x) FAILED errno=%d",
                 addr, size, posix_prot, errno);
        tml_ps5_log(buf);
    }
    return ok;
}

bool __wrap_ps5_vmem_release(void *addr, size_t size) {
    pthread_mutex_lock(&g_vmem_shim_lock);
    bool ok = __real_ps5_vmem_release(addr, size);
    pthread_mutex_unlock(&g_vmem_shim_lock);
    return ok;
}

/* Reclaim freed GC-heap Direct Memory (>= 0x2000000000ULL) back to PS5 OS under
 * g_vmem_shim_lock so heavy modpacks + large worlds never strand ~2 GiB of dead GC pages.
 * Low-address/JIT reservations (< 0x2000000000ULL) still zero in-place for safety. */
bool __wrap_ps5_vmem_decommit(void *addr, size_t size) {
    if (!addr || size == 0) return true;
    uintptr_t cur = (uintptr_t)addr;
    if (cur >= 0x2000000000ULL && size >= 0x10000ULL) {
        pthread_mutex_lock(&g_vmem_shim_lock);
        bool ok = __real_ps5_vmem_decommit(addr, size);
        pthread_mutex_unlock(&g_vmem_shim_lock);
        return ok;
    }
    uintptr_t end = cur + size;
    while (cur < end) {
        void *qstart = NULL;
        void *qend = NULL;
        uint32_t qprot = 0;
        if (sceKernelQueryMemoryProtection((void *)cur, &qstart, &qend, &qprot) != 0 ||
            (uintptr_t)qend <= cur) {
            cur = (cur + 0x4000ULL) & ~(uintptr_t)0x3FFFULL;
            continue;
        }
        uintptr_t span_end = (uintptr_t)qend < end ? (uintptr_t)qend : end;
        if ((qprot & PS5_KERNEL_PROT_CPU_WRITE) != 0) {
            memset((void *)cur, 0, (size_t)(span_end - cur));
        }
        cur = span_end;
    }
    return true;
}

/* Prevent GCToOSInterface::VirtualReset from calling FreeBSD MADV_FREE on PS5 Direct Memory */
int __wrap_madvise(void *addr, size_t len, int advice) {
    (void)addr; (void)len; (void)advice;
    errno = ENOTSUP;
    return -1;
}

extern int __real_lstat(const char *path, struct stat *buf);
int __wrap_lstat(const char *path, struct stat *buf) {
    int rc = __real_lstat(path, buf);
    if (rc != 0) {
        /* PS5 libkernel blocks lstat() with EPERM; transparently fall back to stat()
         * and preserve stat()'s errno (e.g., ENOENT) when the path does not exist. */
        return stat(path, buf);
    }
    return rc;
}

/* Virtual CWD for PS5: libkernel blocks chdir() with EPERM, so we maintain a
 * thread-safe virtual working directory validated via stat() and served by getcwd().
 * .NET Path.GetFullPath() resolves all managed relative paths via getcwd() before
 * calling open()/stat(), so Directory.SetCurrentDirectory() works seamlessly. */
#include <limits.h>
#ifndef PATH_MAX
#define PATH_MAX 1024
#endif
static pthread_mutex_t g_cwd_lock = PTHREAD_MUTEX_INITIALIZER;
static char g_virtual_cwd[PATH_MAX] = "/app0";

static void ps5_cwd_init_locked(void) {
    if (g_virtual_cwd[0] == '\0') {
        snprintf(g_virtual_cwd, sizeof(g_virtual_cwd), "/app0");
    }
}

static int ps5_normalize_path(const char *base, const char *path, char *out, size_t out_sz) {
    char combined[PATH_MAX * 2];
    if (path[0] == '/') {
        snprintf(combined, sizeof(combined), "%s", path);
    } else {
        snprintf(combined, sizeof(combined), "%s/%s", base, path);
    }
    const char *segs[128];
    size_t lens[128];
    int depth = 0;
    const char *p = combined;
    while (*p) {
        while (*p == '/') p++;
        if (!*p) break;
        const char *start = p;
        while (*p && *p != '/') p++;
        size_t len = (size_t)(p - start);
        if (len == 1 && start[0] == '.') {
            continue;
        }
        if (len == 2 && start[0] == '.' && start[1] == '.') {
            if (depth > 0) depth--;
            continue;
        }
        if (depth >= 128) return -1;
        segs[depth] = start;
        lens[depth] = len;
        depth++;
    }
    if (depth == 0) {
        if (out_sz < 2) return -1;
        out[0] = '/';
        out[1] = '\0';
        return 0;
    }
    size_t pos = 0;
    for (int i = 0; i < depth; i++) {
        if (pos + 1 + lens[i] + 1 > out_sz) return -1;
        out[pos++] = '/';
        memcpy(out + pos, segs[i], lens[i]);
        pos += lens[i];
    }
    out[pos] = '\0';
    return 0;
}

int __wrap_chdir(const char *path) {
    if (!path || path[0] == '\0') {
        errno = ENOENT;
        return -1;
    }
    char resolved[PATH_MAX];
    pthread_mutex_lock(&g_cwd_lock);
    ps5_cwd_init_locked();
    int norm_rc = ps5_normalize_path(g_virtual_cwd, path, resolved, sizeof(resolved));
    pthread_mutex_unlock(&g_cwd_lock);
    if (norm_rc != 0) {
        errno = ENAMETOOLONG;
        return -1;
    }
    struct stat st;
    if (stat(resolved, &st) != 0) {
        return -1;
    }
    if (!S_ISDIR(st.st_mode)) {
        errno = ENOTDIR;
        return -1;
    }
    pthread_mutex_lock(&g_cwd_lock);
    snprintf(g_virtual_cwd, sizeof(g_virtual_cwd), "%s", resolved);
    pthread_mutex_unlock(&g_cwd_lock);
    return 0;
}

char *__wrap_getcwd(char *buf, size_t size) {
    char tmp[PATH_MAX];
    pthread_mutex_lock(&g_cwd_lock);
    ps5_cwd_init_locked();
    size_t len = strlen(g_virtual_cwd);
    memcpy(tmp, g_virtual_cwd, len + 1);
    pthread_mutex_unlock(&g_cwd_lock);

    if (buf == NULL) {
        size_t alloc_sz = (size > len + 1) ? size : (len + 1);
        char *heap = (char *)malloc(alloc_sz);
        if (!heap) {
            errno = ENOMEM;
            return NULL;
        }
        memcpy(heap, tmp, len + 1);
        return heap;
    }
    if (size == 0) {
        errno = EINVAL;
        return NULL;
    }
    if (len + 1 > size) {
        errno = ERANGE;
        return NULL;
    }
    memcpy(buf, tmp, len + 1);
    return buf;
}

extern struct dirent *__real_ps5_readdir(DIR *dirp);
struct dirent *__wrap_ps5_readdir(DIR *dirp) {
    struct dirent *d = __real_ps5_readdir(dirp);
    if (d) {
        size_t n = strnlen(d->d_name, 255);
        d->d_namlen = (uint8_t)n;
        if (d->d_fileno == 0) d->d_fileno = 1;
        if (d->d_reclen == 0) d->d_reclen = (uint16_t)(8u + ((n + 4u) & ~3u));
    }
    return d;
}
struct dirent *__wrap_readdir(DIR *dirp) {
    return __wrap_ps5_readdir(dirp);
}

extern void *__real_mmap(void *addr, size_t len, int prot, int flags, int fd, off_t off);
extern int   __real_mprotect(void *addr, size_t len, int prot);
extern int   __real_sigaltstack(const stack_t *ss, stack_t *oss);

/* Real process-wide memory barrier (FlushProcessWriteBuffers) using mmap + mprotect(PROT_NONE).
 * On FreeBSD/PS5, downgrading a dirty anonymous VM page to PROT_NONE forces pmap_protect ->
 * synchronous cross-core TLB shootdown IPI, draining store buffers on all cores during SuspendEE. */
static pthread_mutex_t g_mb_lock = PTHREAD_MUTEX_INITIALIZER;
static void *g_mb_page = NULL;
static int g_mb_logged = 0;

void __wrap_minipal_memory_barrier_process_wide(void) {
    pthread_mutex_lock(&g_mb_lock);
    if (!g_mb_page) {
        void *p = __real_mmap(NULL, 16384, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
        if (p != MAP_FAILED) {
            g_mb_page = p;
        }
    }
    if (g_mb_page) {
        int rc1 = __real_mprotect(g_mb_page, 16384, PROT_READ | PROT_WRITE);
        int e1 = errno;
        __sync_add_and_fetch((volatile uint64_t *)g_mb_page, 1);
        int rc2 = __real_mprotect(g_mb_page, 16384, PROT_NONE);
        int e2 = errno;
        if (!g_mb_logged) {
            g_mb_logged = 1;
            char buf[160];
            snprintf(buf, sizeof(buf), "[SHIM] process_wide_mb page=%p rw=%d(e=%d) none=%d(e=%d)",
                     g_mb_page, rc1, e1, rc2, e2);
            tml_ps5_log(buf);
        }
    } else if (!g_mb_logged) {
        g_mb_logged = 1;
        tml_ps5_log("[SHIM] process_wide_mb mmap FAILED!");
    }
    __sync_synchronize();
    pthread_mutex_unlock(&g_mb_lock);
}

/* Diagnostics + MAP_STACK fallback for CoreCLR SEHInitializeSignals / EnsureSignalAlternateStack */

void *__wrap_mmap(void *addr, size_t len, int prot, int flags, int fd, off_t off) {
    void *res = __real_mmap(addr, len, prot, flags, fd, off);
    if (res == MAP_FAILED && fd == -1 && (flags & MAP_STACK)) {
        int saved = errno;
        res = __real_mmap(addr, len, prot, flags & ~MAP_STACK, fd, off);
        if (res != MAP_FAILED) {
            return res;
        }
        char buf[160];
        snprintf(buf, sizeof(buf), "[SHIM] mmap(len=0x%zx, prot=0x%x, flags=0x%x) FAILED errno=%d (retry=%d)",
                 len, prot, flags, saved, errno);
        tml_ps5_log(buf);
    } else if (res == MAP_FAILED) {
        int saved = errno;
        char buf[160];
        snprintf(buf, sizeof(buf), "[SHIM] mmap(addr=%p, len=0x%zx, prot=0x%x, flags=0x%x, fd=%d) FAILED errno=%d",
                 addr, len, prot, flags, fd, saved);
        tml_ps5_log(buf);
        errno = saved;
    }
    return res;
}

#include <stdarg.h>
#include <stdbool.h>
#include <sys/ioctl.h>
extern int __real_fcntl(int fd, int cmd, ...);
static int g_fcntl_err_log_n = 0;

int __wrap_fcntl(int fd, int cmd, ...) {
    va_list ap;
    va_start(ap, cmd);
    intptr_t arg = va_arg(ap, intptr_t);
    va_end(ap);

    if (cmd == F_SETFD || cmd == F_GETFD) {
        int rc = __real_fcntl(fd, cmd, arg);
        return rc < 0 ? 0 : rc;
    }
    if (cmd == F_SETFL) {
        int rc = __real_fcntl(fd, F_SETFL, arg);
        if (rc < 0 && (errno == EACCES || errno == EPERM || errno == EINVAL)) {
            int nb = (arg & O_NONBLOCK) ? 1 : 0;
            if (ioctl(fd, FIONBIO, &nb) == 0) {
                return 0;
            }
            /* PS5 Orbis/Prospero libkernel sockets use SCE_NET_SO_NBIO (0x1200) for non-blocking mode */
            if (setsockopt(fd, SOL_SOCKET, 0x1200, &nb, sizeof(nb)) == 0) {
                return 0;
            }
            int saved = errno;
            if (g_fcntl_err_log_n < 16) {
                g_fcntl_err_log_n++;
                char buf[192];
                snprintf(buf, sizeof(buf), "[SHIM] fcntl(fd=%d, F_SETFL, 0x%lx) + FIONBIO + SO_NBIO failed (errno=%d); proceeding",
                         fd, (unsigned long)arg, saved);
                tml_ps5_log(buf);
            }
            return 0;
        }
        return rc;
    }
    if (cmd == F_DUPFD_CLOEXEC) {
        int rc = __real_fcntl(fd, F_DUPFD_CLOEXEC, arg);
        if (rc >= 0) return rc;
        rc = __real_fcntl(fd, F_DUPFD, arg);
        if (rc < 0) rc = dup(fd);
        if (rc >= 0) {
            int saved = errno;
            (void)__real_fcntl(rc, F_SETFD, FD_CLOEXEC);
            errno = saved;
        }
        return rc;
    }
    int rc = __real_fcntl(fd, cmd, arg);
    if (rc < 0 && g_fcntl_err_log_n < 16) {
        int saved = errno;
        g_fcntl_err_log_n++;
        char buf[128];
        snprintf(buf, sizeof(buf), "[SHIM] fcntl(fd=%d, cmd=%d, arg=0x%lx) FAILED errno=%d",
                 fd, cmd, (unsigned long)arg, saved);
        tml_ps5_log(buf);
        errno = saved;
    }
    return rc;
}

extern int __real_ioctl(int fd, unsigned long req, ...);
int __wrap_ioctl(int fd, unsigned long req, ...) {
    va_list ap;
    va_start(ap, req);
    void *arg = va_arg(ap, void *);
    va_end(ap);

    int rc = __real_ioctl(fd, req, arg);
    if (rc == 0) return 0;

    int saved = errno;
    if (arg != NULL && (saved == EPERM || saved == EACCES || saved == ENOTTY || saved == ENOSYS || saved == EINVAL)) {
        if (req == (unsigned long)FIONREAD) {
            /* PS5 libkernel blocks ioctl(FIONREAD) with EPERM, breaking .NET Socket.Available /
             * NetworkStream.DataAvailable (Terraria Netplay.InnerClientLoop). Emulate via poll + MSG_PEEK. */
            struct pollfd pfd;
            pfd.fd = fd;
            pfd.events = POLLIN;
            pfd.revents = 0;
            int pr = poll(&pfd, 1, 0);
            if (pr == 0) {
                *(int *)arg = 0;
                return 0;
            }
            uint8_t peek_buf[4096];
            ssize_t n = recv(fd, peek_buf, sizeof(peek_buf), MSG_PEEK | MSG_DONTWAIT);
            if (n > 0) {
                *(int *)arg = (int)n;
                return 0;
            }
            if (n == 0 || errno == EAGAIN || errno == EWOULDBLOCK) {
                *(int *)arg = 0;
                return 0;
            }
            return -1;
        }
        if (req == (unsigned long)FIONBIO) {
            int nb = *(int *)arg ? 1 : 0;
            if (setsockopt(fd, SOL_SOCKET, 0x1200 /* SCE_NET_SO_NBIO */, &nb, sizeof(nb)) == 0) {
                return 0;
            }
        }
#ifdef SIOCATMARK
        if (req == (unsigned long)SIOCATMARK) {
            *(int *)arg = 0;
            return 0;
        }
#endif
    }
    errno = saved;
    return rc;
}

/* Direct open() replacement for VMToOSInterface::OpenFile (avoids dup/F_DUPFD_CLOEXEC returning EPERM/EINVAL on PS5) */
int __wrap__ZN15VMToOSInterface8OpenFileEPKDsb(const uint16_t *path16, bool unused) {
    (void)unused;
    if (!path16) {
        errno = EINVAL;
        return -1;
    }
    char path8[2048];
    size_t out = 0;
    for (size_t i = 0; path16[i] != 0; i++) {
        uint32_t cp = path16[i];
        if (cp >= 0xD800u && cp <= 0xDBFFu && path16[i + 1] >= 0xDC00u && path16[i + 1] <= 0xDFFFu) {
            cp = 0x10000u + (((cp - 0xD800u) << 10) | (path16[i + 1] - 0xDC00u));
            i++;
        }
        if (cp < 0x80u) {
            if (out + 1 >= sizeof(path8)) { errno = ENAMETOOLONG; return -1; }
            path8[out++] = (char)cp;
        } else if (cp < 0x800u) {
            if (out + 2 >= sizeof(path8)) { errno = ENAMETOOLONG; return -1; }
            path8[out++] = (char)(0xC0u | (cp >> 6));
            path8[out++] = (char)(0x80u | (cp & 0x3Fu));
        } else if (cp < 0x10000u) {
            if (out + 3 >= sizeof(path8)) { errno = ENAMETOOLONG; return -1; }
            path8[out++] = (char)(0xE0u | (cp >> 12));
            path8[out++] = (char)(0x80u | ((cp >> 6) & 0x3Fu));
            path8[out++] = (char)(0x80u | (cp & 0x3Fu));
        } else {
            if (out + 4 >= sizeof(path8)) { errno = ENAMETOOLONG; return -1; }
            path8[out++] = (char)(0xF0u | (cp >> 18));
            path8[out++] = (char)(0x80u | ((cp >> 12) & 0x3Fu));
            path8[out++] = (char)(0x80u | ((cp >> 6) & 0x3Fu));
            path8[out++] = (char)(0x80u | (cp & 0x3Fu));
        }
    }
    path8[out] = '\0';

    int fd;
    do {
        fd = open(path8, O_RDONLY);
    } while (fd < 0 && errno == EINTR);
    if (fd < 0) {
        return -1;
    }

    struct stat st;
    while (fstat(fd, &st) != 0) {
        if (errno == EINTR) continue;
        int e = errno;
        close(fd);
        errno = e;
        return -1;
    }
    if (S_ISDIR(st.st_mode)) {
        close(fd);
        errno = EISDIR;
        return -1;
    }
    return fd;
}

int __wrap_mprotect(void *addr, size_t len, int prot) {
    int rc = __real_mprotect(addr, len, prot);
    if (rc != 0) {
        int saved = errno;
        char buf[160];
        snprintf(buf, sizeof(buf), "[SHIM] mprotect(addr=%p, len=0x%zx, prot=0x%x) FAILED errno=%d",
                 addr, len, prot, saved);
        tml_ps5_log(buf);
        errno = saved;
    }
    return rc;
}

int __wrap_sigaltstack(const stack_t *ss, stack_t *oss) {
    int rc = __real_sigaltstack(ss, oss);
    if (rc != 0) {
        int saved = errno;
        char buf[160];
        snprintf(buf, sizeof(buf), "[SHIM] sigaltstack(ss=%p, oss=%p) FAILED errno=%d",
                 (const void *)ss, (void *)oss, saved);
        tml_ps5_log(buf);
        errno = saved;
    }
    return rc;
}

/* Route dlopen/dlsym/dlclose to static PS5 module registry so LOADInitializeModules() succeeds */
#include <dlfcn.h>

/* Redirect memcpy reads from execute-only JIT_PatchedCodeStart..Last (.text) to its .rodata mirror */
extern const uint8_t JIT_PatchedCodeStart[];
extern const uint8_t JIT_PatchedCodeLast[];
extern const uint8_t kPs5PatchedCodeMirror[];
extern const size_t  kPs5PatchedCodeMirrorSize;
extern void *__real_memcpy(void *dst, const void *src, size_t n);

void *__wrap_memcpy(void *dst, const void *src, size_t n) {
    uintptr_t s = (uintptr_t)src;
    uintptr_t base = (uintptr_t)JIT_PatchedCodeStart;
    if (__builtin_expect(s >= base && s < (uintptr_t)JIT_PatchedCodeLast, 0)) {
        size_t off = (size_t)(s - base);
        if (off + n <= kPs5PatchedCodeMirrorSize) {
            src = kPs5PatchedCodeMirror + off;
        }
    }
    return __real_memcpy(dst, src, n);
}

extern void *pal_ps5_lookup_static_module(const char *name);
extern void *pal_ps5_lookup_static_symbol(void *mod, const char *sym);
extern void *__real_dlopen(const char *path, int flags);
extern void *__real_dlsym(void *handle, const char *sym);
extern int   __real_dlclose(void *handle);
extern long  __real_sysconf(int name);

static inline int ps5_is_static_handle(void *h) {
    return (((uintptr_t)h) & 0xFFFFFFFF00000000ULL) == 0x5053350000000000ULL;
}

void *__wrap_dlopen(const char *path, int flags) {
    void *st = pal_ps5_lookup_static_module(path);
    if (st != NULL) {
        return st;
    }
    return __real_dlopen(path, flags);
}

void *__wrap_dlsym(void *handle, const char *sym) {
    if (ps5_is_static_handle(handle)) {
        return pal_ps5_lookup_static_symbol(handle, sym);
    }
    return __real_dlsym(handle, sym);
}

int __wrap_dlclose(void *handle) {
    if (ps5_is_static_handle(handle)) {
        return 0;
    }
    return __real_dlclose(handle);
}

char *__wrap_minipal_getexepath(void) {
    return strdup("/app0/eboot.bin");
}

long __wrap_sysconf(int name) {
    long v = __real_sysconf(name);
    if (v > 0) return v;
    if (name == _SC_PAGESIZE) return 16384;
    if (name == _SC_NPROCESSORS_ONLN || name == _SC_NPROCESSORS_CONF) return 16;
    return v;
}

extern void _start(void);

int __wrap_ps5_dladdr(const void *addr, Dl_info *info) {
    if (!info) return 0;
    (void)addr;
    info->dli_fname = "/app0/eboot.bin";
    info->dli_fbase = (void *)((uintptr_t)&_start & ~(uintptr_t)0x3FFFULL);
    info->dli_sname = NULL;
    info->dli_saddr = NULL;
    return 1;
}

/* Chain PS5 crash logger underneath CoreCLR's signal handlers without interfering with managed EH */
#include <ps5platform/context.h>

extern int __real_sigaction(int sig, const struct sigaction *act, struct sigaction *oact);
static struct sigaction g_clr_sigact[64];
static volatile int g_crash_count = 0;

static void sh_wstr(int fd, const char *s) {
    size_t n = 0;
    while (s[n]) n++;
    (void)write(fd, s, n);
}

static void sh_whex(int fd, uint64_t v) {
    static const char kHex[] = "0123456789abcdef";
    char buf[19];
    buf[0] = '0'; buf[1] = 'x';
    for (int i = 0; i < 16; i++) buf[2 + i] = kHex[(v >> ((15 - i) * 4)) & 0xF];
    buf[18] = '\0';
    sh_wstr(fd, buf);
}

static void chained_crash_log(int sig, siginfo_t *info, void *uctx) {
    int idx = __sync_fetch_and_add(&g_crash_count, 1);
    ucontext_t *uc = (ucontext_t *)uctx;
    uintptr_t base = (uintptr_t)&_start & ~(uintptr_t)0x3FFFULL;
    if (idx < 8) {
        int fd = open("/app0/crash_rip.txt", O_WRONLY | O_CREAT | (idx == 0 ? O_TRUNC : O_APPEND), 0666);
        if (fd >= 0) {
            uint64_t rip = uc ? (uint64_t)uc->uc_mcontext.mc_rip : 0;
            uint64_t rbp = uc ? (uint64_t)uc->uc_mcontext.mc_rbp : 0;
            uint64_t rsp = uc ? (uint64_t)uc->uc_mcontext.mc_rsp : 0;
            uint64_t rax = uc ? (uint64_t)uc->uc_mcontext.mc_rax : 0;
            uint64_t rdi = uc ? (uint64_t)uc->uc_mcontext.mc_rdi : 0;
            uint64_t rsi = uc ? (uint64_t)uc->uc_mcontext.mc_rsi : 0;
            uint64_t rdx = uc ? (uint64_t)uc->uc_mcontext.mc_rdx : 0;
            uint64_t rcx = uc ? (uint64_t)uc->uc_mcontext.mc_rcx : 0;
            uint64_t rbx = uc ? (uint64_t)uc->uc_mcontext.mc_rbx : 0;
            uint64_t r12 = uc ? (uint64_t)uc->uc_mcontext.mc_r12 : 0;
            uint64_t r13 = uc ? (uint64_t)uc->uc_mcontext.mc_r13 : 0;
            uint64_t r14 = uc ? (uint64_t)uc->uc_mcontext.mc_r14 : 0;
            uint64_t r15 = uc ? (uint64_t)uc->uc_mcontext.mc_r15 : 0;
            uint64_t faddr = info ? (uint64_t)(uintptr_t)info->si_addr : 0;
            uint64_t scode = info ? (uint64_t)(unsigned)info->si_code : 0;
            uint64_t top_ret = (rsp > 0x10000ULL) ? *(const uint64_t *)(uintptr_t)rsp : 0;
            sh_wstr(fd, "--- SIG="); sh_whex(fd, (uint64_t)sig);
            sh_wstr(fd, " CODE="); sh_whex(fd, scode);
            sh_wstr(fd, " BASE="); sh_whex(fd, (uint64_t)base);
            sh_wstr(fd, " RIP="); sh_whex(fd, rip);
            sh_wstr(fd, " RIP_OFF="); sh_whex(fd, rip >= base ? rip - base : 0);
            sh_wstr(fd, " FAULT="); sh_whex(fd, faddr);
            sh_wstr(fd, "\n    RSP="); sh_whex(fd, rsp);
            sh_wstr(fd, " [RSP]="); sh_whex(fd, top_ret);
            sh_wstr(fd, " RBP="); sh_whex(fd, rbp);
            sh_wstr(fd, "\n    RAX="); sh_whex(fd, rax);
            sh_wstr(fd, " RBX="); sh_whex(fd, rbx);
            sh_wstr(fd, " RDI="); sh_whex(fd, rdi);
            sh_wstr(fd, " RSI="); sh_whex(fd, rsi);
            sh_wstr(fd, " RDX="); sh_whex(fd, rdx);
            sh_wstr(fd, " RCX="); sh_whex(fd, rcx);
            sh_wstr(fd, "\n    R12="); sh_whex(fd, r12);
            sh_wstr(fd, " R13="); sh_whex(fd, r13);
            sh_wstr(fd, " R14="); sh_whex(fd, r14);
            sh_wstr(fd, " R15="); sh_whex(fd, r15);
            sh_wstr(fd, "\n");
            /* Dump 24 bytes before [RSP] if in JIT/direct memory (outside execute-only .text) */
            uintptr_t text_end = base + 0x1600000ULL;
            if (top_ret >= 0x2000000000ULL && top_ret < 0x3000000000ULL) {
                const uint8_t *code = (const uint8_t *)(uintptr_t)(top_ret - 24);
                sh_wstr(fd, "    CALL_BYTES:");
                static const char kHex2[] = "0123456789abcdef";
                char cb[4]; cb[0] = ' '; cb[3] = '\0';
                for (int i = 0; i < 24; i++) {
                    cb[1] = kHex2[code[i] >> 4];
                    cb[2] = kHex2[code[i] & 0xF];
                    sh_wstr(fd, cb);
                }
                sh_wstr(fd, "\n");
            }
            if (rax >= 0x2000000000ULL && rax < 0x3000000000ULL) {
                const uint64_t *q = (const uint64_t *)(uintptr_t)rax;
                sh_wstr(fd, "    [RAX]="); sh_whex(fd, q[0]);
                sh_wstr(fd, " [RAX+8]="); sh_whex(fd, q[1]);
                sh_wstr(fd, "\n");
            }
            if ((rdi >= 0x2000000000ULL && rdi < 0x3000000000ULL) || (rdi >= text_end && rdi < base + 0x2b00000ULL)) {
                const uint8_t *rb = (const uint8_t *)(uintptr_t)rdi;
                sh_wstr(fd, "    RDI_STR:");
                char sb[40];
                int n = 0;
                for (int i = 0; i < 36; i++) {
                    uint8_t c = rb[i];
                    sb[n++] = (c >= 32 && c < 127) ? (char)c : '.';
                }
                sb[n] = '\0';
                sh_wstr(fd, sb);
                sh_wstr(fd, "\n");
            }
            uint64_t *fp = (uint64_t *)(uintptr_t)rbp;
            for (int i = 0; i < 12 && fp && (uintptr_t)fp > 0x10000ULL; i++) {
                uint64_t ret = fp[1];
                sh_wstr(fd, "  BT "); sh_whex(fd, ret);
                sh_wstr(fd, " (off "); sh_whex(fd, ret >= base ? ret - base : 0); sh_wstr(fd, ")\n");
                uint64_t *next = (uint64_t *)(uintptr_t)fp[0];
                if (next <= fp || (uintptr_t)next - (uintptr_t)fp > 0x100000ULL) break;
                fp = next;
            }
            close(fd);
        }
    }
    if (sig > 0 && sig < 64) {
        if ((g_clr_sigact[sig].sa_flags & SA_SIGINFO) && g_clr_sigact[sig].sa_sigaction) {
            g_clr_sigact[sig].sa_sigaction(sig, info, uctx);
            if (idx < 8) {
                int fd = open("/app0/crash_rip.txt", O_WRONLY | O_CREAT | O_APPEND, 0666);
                if (fd >= 0) {
                    uint64_t new_rip = uc ? (uint64_t)uc->uc_mcontext.mc_rip : 0;
                    sh_wstr(fd, "  < clr_sigact returned new_RIP="); sh_whex(fd, new_rip); sh_wstr(fd, "\n");
                    close(fd);
                }
            }
            return;
        }
        if (g_clr_sigact[sig].sa_handler != SIG_DFL && g_clr_sigact[sig].sa_handler != SIG_IGN &&
            g_clr_sigact[sig].sa_handler != NULL) {
            g_clr_sigact[sig].sa_handler(sig);
            return;
        }
    }
    _exit(128 + (sig & 0x7f));
}

int __wrap_sigaction(int sig, const struct sigaction *act, struct sigaction *oact) {
    if (act && (sig == SIGSEGV || sig == SIGBUS || sig == SIGILL || sig == SIGABRT || sig == SIGFPE || sig == SIGTRAP)) {
        if (act->sa_handler != SIG_DFL && act->sa_handler != SIG_IGN) {
            g_clr_sigact[sig] = *act;
            struct sigaction wrapped = *act;
            wrapped.sa_sigaction = chained_crash_log;
            wrapped.sa_flags |= SA_SIGINFO;
            return __real_sigaction(sig, &wrapped, oact);
        }
    }
    return __real_sigaction(sig, act, oact);
}

extern void __real__exit(int status) __attribute__((noreturn));
extern void __real_exit(int status) __attribute__((noreturn));
extern void __real_abort(void) __attribute__((noreturn));

static void log_term(const char *kind, int status, void *caller) {
    uintptr_t base = (uintptr_t)&_start & ~(uintptr_t)0x3FFFULL;
    uintptr_t c = (uintptr_t)caller;
    int fd = open("/app0/exit_trace.txt", O_WRONLY | O_CREAT | O_APPEND, 0666);
    if (fd >= 0) {
        sh_wstr(fd, kind);
        sh_wstr(fd, " status="); sh_whex(fd, (uint64_t)(unsigned)status);
        sh_wstr(fd, " caller_off="); sh_whex(fd, c >= base ? c - base : 0);
        sh_wstr(fd, "\n");
        close(fd);
    }
}

__attribute__((noreturn)) void __wrap__exit(int status) {
    log_term("_exit", status, __builtin_return_address(0));
    __real__exit(status);
}

__attribute__((noreturn)) void __wrap_exit(int status) {
    log_term("exit", status, __builtin_return_address(0));
    __real_exit(status);
}

__attribute__((noreturn)) void __wrap_abort(void) {
    log_term("abort", -1, __builtin_return_address(0));
    __real_abort();
}

/* Intercept GCToOSInterface::DebugBreak() (which executes PS5 int $0x41 and hangs without a debugger)
 * and dump exact caller offset + backtrace + GC write barrier globals when HeapVerify catches corruption. */
extern uintptr_t g_lowest_address;
extern uintptr_t g_highest_address;
extern uintptr_t g_ephemeral_low;
extern uintptr_t g_ephemeral_high;
extern uintptr_t g_card_table;
extern uintptr_t g_card_bundle_table;
extern uintptr_t g_region_to_generation_table;
extern uint8_t   g_region_shr;
extern uintptr_t JIT_WriteBarrier_Loc;
extern void __real__ZN3WKS7gc_heap11verify_heapEi(int begin_gc);

void __wrap__ZN15GCToOSInterface10DebugBreakEv(void) {
    uintptr_t base = (uintptr_t)&_start & ~(uintptr_t)0x3FFFULL;
    uintptr_t ret0 = (uintptr_t)__builtin_return_address(0);
    char buf[320];
    snprintf(buf, sizeof(buf),
             "[GC_BREAK] caller_off=0x%lx wb_loc=0x%lx (off 0x%lx) ephem=[0x%lx..0x%lx) heap=[0x%lx..0x%lx)",
             (unsigned long)(ret0 >= base ? ret0 - base : ret0),
             (unsigned long)JIT_WriteBarrier_Loc,
             (unsigned long)(JIT_WriteBarrier_Loc >= base ? JIT_WriteBarrier_Loc - base : 0),
             (unsigned long)g_ephemeral_low, (unsigned long)g_ephemeral_high,
             (unsigned long)g_lowest_address, (unsigned long)g_highest_address);
    tml_ps5_log(buf);

    uint64_t *fp = (uint64_t *)__builtin_frame_address(0);
    for (int i = 0; i < 12 && fp && (uintptr_t)fp > 0x10000ULL; i++) {
        uint64_t ret = fp[1];
        snprintf(buf, sizeof(buf), "[GC_BREAK] BT[%d] 0x%lx (off 0x%lx)",
                 i, (unsigned long)ret, (unsigned long)(ret >= base ? ret - base : 0));
        tml_ps5_log(buf);
        uint64_t *next = (uint64_t *)(uintptr_t)fp[0];
        if (next <= fp || (uintptr_t)next - (uintptr_t)fp > 0x100000ULL) break;
        fp = next;
    }
    _exit(99);
}
