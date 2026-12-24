/*
 * Clean-room POSIX/BSD compatibility shims for PS5 static linking (SDL3, FNA3D, CoreCLR).
 * Only fills small FreeBSD libc functions absent from PS5 libkernel / libc.prx.
 */
#include <errno.h>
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
