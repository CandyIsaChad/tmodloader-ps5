#!/usr/bin/env python3
"""Patch dotnet/runtime CoreCLR (freebsd-x64) for native PS5 (x86_64-sie-ps5).

Key adaptations:
1. PS5 Direct-Memory Virtual Memory Manager (ps5_vmem.h / ps5_vmem.cpp) using
   sceKernelReserveVirtualRange + sceKernelAllocateDirectMemory (WB_ONION) +
   sceKernelMapDirectMemory(RW) + sceKernelMprotect(RWX) for executable pages.
   Wired into minipal/Unix/{execmemallocator,mapping,doublemapping}.cpp and
   gc/unix/gcenv.unix.cpp (giving CoreCLR access to ~11.4 GiB Direct Memory).
2. Disable split-W^X double-mapping on PS5 (direct memory supports native RWX).
3. Static P/Invoke module/symbol registry hooks in pal/src/loader/module.cpp
   (PS5 titles cannot dlopen arbitrary .so files).
4. Signal handling: include <ps5platform/context.h> (verified +48-byte ucontext_t
   layout) and use SIGUSR1 for INJECT_ACTIVATION_SIGNAL.
5. FreeBSD cross-toolchain adjustments in eng/common/cross/toolchain.cmake for
   TOOLCHAIN=x86_64-sie-ps5.
"""

import pathlib
import sys


def replace_exact(path: pathlib.Path, old: str, new: str, label: str) -> None:
    text = path.read_text(encoding="utf-8")
    if old not in text:
        raise RuntimeError(f"Anchor not found in {path} for: {label}")
    count = text.count(old)
    if count != 1:
        raise RuntimeError(f"Expected 1 occurrence in {path} for {label}, found {count}")
    path.write_text(text.replace(old, new, 1), encoding="utf-8")
    print(f"Patched {path.name}: {label}")


PS5_VMEM_H = r"""#pragma once
#include <stddef.h>
#include <stdint.h>
#include <stdbool.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Direct-memory backed virtual reservation/commit manager for PS5 CoreCLR. */
void* ps5_vmem_reserve(void* preferred_addr, size_t size, size_t alignment, uintptr_t near_anchor);
void* ps5_vmem_reserve_in_range(uintptr_t range_start, uintptr_t range_end, size_t size);
bool  ps5_vmem_commit(void* addr, size_t size, int posix_prot);
bool  ps5_vmem_protect(void* addr, size_t size, int posix_prot);
bool  ps5_vmem_decommit(void* addr, size_t size);
bool  ps5_vmem_release(void* addr, size_t size);
void* ps5_vmem_alloc(void* preferred_addr, size_t size, int posix_prot, uintptr_t near_anchor);
size_t ps5_vmem_total_physical_memory(void);
size_t ps5_vmem_available_physical_memory(void);

#ifdef __cplusplus
}
#endif
"""

PS5_VMEM_CPP = r"""#if defined(__PROSPERO__)

#include "ps5_vmem.h"
#include <ps5platform/kernel.h>

#include <errno.h>
#include <pthread.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>

namespace {

constexpr size_t kPageSize = 16 * 1024;          /* 16 KiB PS5 OS page */
constexpr size_t kChunkSize = 64 * 1024;         /* 64 KiB direct-memory unit */
constexpr size_t kGpuWindowEnd = 0x1000000000ULL; /* Avoid low GPU window when unanchored */
constexpr uintptr_t kDefaultBase = 0x2000000000ULL;

constexpr int kProtR = PS5_KERNEL_PROT_CPU_READ;
constexpr int kProtW = PS5_KERNEL_PROT_CPU_WRITE;
constexpr int kProtX = PS5_KERNEL_PROT_CPU_EXEC;

static int posix_to_ps5_prot(int p) {
    int out = 0;
    if (p & PROT_READ)  out |= kProtR;
    if (p & PROT_WRITE) out |= kProtW;
    if (p & PROT_EXEC)  out |= kProtX;
    /* Keep RWX for any exec page so CoreCLR RyuJIT/MonoMod never trips W^X faults */
    if (out & kProtX)   out |= (kProtR | kProtW | kProtX);
    return out;
}

static size_t align_up(size_t v, size_t a) {
    return (v + a - 1) & ~(a - 1);
}

static uintptr_t align_down_ptr(uintptr_t v, size_t a) {
    return v & ~(uintptr_t)(a - 1);
}

struct ChunkEntry {
    int64_t phys; /* -1 if uncommitted */
};

struct Reservation {
    uintptr_t base;       /* 64 KiB aligned */
    size_t    size;       /* 64 KiB aligned */
    size_t    num_chunks;
    ChunkEntry* chunks;   /* allocated on platform direct-memory heap */
    Reservation* next;
};

static pthread_mutex_t g_lock = PTHREAD_MUTEX_INITIALIZER;
static Reservation* g_head = nullptr;
static uintptr_t g_gc_cursor = kDefaultBase;
static size_t g_committed_bytes = 0;

static Reservation* find_res_locked(uintptr_t addr) {
    for (Reservation* r = g_head; r != nullptr; r = r->next) {
        if (addr >= r->base && addr < r->base + r->size) {
            return r;
        }
    }
    return nullptr;
}

static Reservation* register_res_locked(uintptr_t base, size_t size) {
    Reservation* r = (Reservation*)calloc(1, sizeof(Reservation));
    if (!r) return nullptr;
    size_t n = size / kChunkSize;
    r->chunks = (ChunkEntry*)malloc(n * sizeof(ChunkEntry));
    if (!r->chunks) {
        free(r);
        return nullptr;
    }
    for (size_t i = 0; i < n; i++) {
        r->chunks[i].phys = -1;
    }
    r->base = base;
    r->size = size;
    r->num_chunks = n;
    r->next = g_head;
    g_head = r;
    return r;
}

static int64_t alloc_dmem_chunk(size_t bytes) {
    int64_t phys = -1;
    int64_t total = (int64_t)sceKernelGetDirectMemorySize();
    int32_t rc = sceKernelAllocateDirectMemory(0, total, bytes, kChunkSize, 12 /* PS5_KERNEL_DIRECT_TYPE_CPU */, &phys);
    if (rc != 0) {
        return -1;
    }
    return phys;
}

static void* reserve_exact_range(uintptr_t hint, size_t size, size_t alignment, bool require_exact) {
    size_t align = alignment < kChunkSize ? kChunkSize : align_up(alignment, kChunkSize);
    void* addr = (void*)hint;
    int32_t rc = sceKernelReserveVirtualRange(&addr, size, 0, align);
    if (rc != 0) {
        return nullptr;
    }
    if (require_exact && (uintptr_t)addr != hint) {
        sceKernelMunmap(addr, size);
        return nullptr;
    }
    return addr;
}

} // namespace

extern "C" {

size_t ps5_vmem_total_physical_memory(void) {
    size_t dmem = (size_t)sceKernelGetDirectMemorySize();
    return dmem ? dmem : (11ULL * 1024 * 1024 * 1024);
}

size_t ps5_vmem_available_physical_memory(void) {
    size_t total = ps5_vmem_total_physical_memory();
    pthread_mutex_lock(&g_lock);
    size_t used = g_committed_bytes;
    pthread_mutex_unlock(&g_lock);
    /* Keep 512 MiB headroom for RADV/OS allocations */
    constexpr size_t kHeadroom = 512ULL * 1024 * 1024;
    if (used + kHeadroom >= total) return 64ULL * 1024 * 1024;
    return total - used - kHeadroom;
}

void* ps5_vmem_reserve(void* preferred_addr, size_t size, size_t alignment, uintptr_t near_anchor) {
    if (size == 0) {
        errno = EINVAL;
        return nullptr;
    }
    size_t rsize = align_up(size, kChunkSize);
    size_t ralign = alignment < kChunkSize ? kChunkSize : align_up(alignment, kChunkSize);

    void* addr = nullptr;
    if (preferred_addr != nullptr) {
        uintptr_t hint = align_down_ptr((uintptr_t)preferred_addr, kChunkSize);
        addr = reserve_exact_range(hint, rsize, ralign, true);
    } else if (near_anchor != 0) {
        /* Try within +/- 1.5 GiB of anchor (above first, then below) */
        uintptr_t anchor = align_up(near_anchor + (16ULL * 1024 * 1024), ralign);
        for (size_t step = 0; step < 24 && !addr; step++) {
            uintptr_t cand = anchor + step * (64ULL * 1024 * 1024);
            if (cand >= near_anchor && (cand - near_anchor) + rsize < 0x78000000ULL) {
                addr = reserve_exact_range(cand, rsize, ralign, true);
            }
        }
        if (!addr && near_anchor > rsize + 0x10000000ULL) {
            uintptr_t cand = align_down_ptr(near_anchor - rsize - (16ULL * 1024 * 1024), ralign);
            for (size_t step = 0; step < 16 && !addr && cand > 0x10000000ULL; step++) {
                if ((near_anchor - cand) < 0x78000000ULL) {
                    addr = reserve_exact_range(cand, rsize, ralign, true);
                }
                cand = cand > (64ULL * 1024 * 1024) ? cand - (64ULL * 1024 * 1024) : 0;
            }
        }
    }

    if (!addr) {
        pthread_mutex_lock(&g_lock);
        uintptr_t hint = align_up(g_gc_cursor, ralign);
        if (hint < kGpuWindowEnd) hint = kDefaultBase;
        g_gc_cursor = hint + rsize + kChunkSize;
        pthread_mutex_unlock(&g_lock);

        addr = reserve_exact_range(hint, rsize, ralign, false);
        if (!addr) {
            addr = reserve_exact_range(0, rsize, ralign, false);
        }
    }

    if (!addr) {
        errno = ENOMEM;
        return nullptr;
    }

    pthread_mutex_lock(&g_lock);
    Reservation* r = register_res_locked((uintptr_t)addr, rsize);
    pthread_mutex_unlock(&g_lock);
    if (!r) {
        sceKernelMunmap(addr, rsize);
        errno = ENOMEM;
        return nullptr;
    }
    return addr;
}

void* ps5_vmem_reserve_in_range(uintptr_t range_start, uintptr_t range_end, size_t size) {
    if (size == 0 || range_end <= range_start) {
        errno = EINVAL;
        return nullptr;
    }
    size_t rsize = align_up(size, kChunkSize);
    uintptr_t cur = align_up(range_start, kChunkSize);
    size_t step = rsize < (4 * 1024 * 1024) ? (4 * 1024 * 1024) : kChunkSize;

    while (cur < range_end && rsize <= range_end - cur) {
        void* addr = reserve_exact_range(cur, rsize, kChunkSize, true);
        if (addr) {
            pthread_mutex_lock(&g_lock);
            Reservation* r = register_res_locked((uintptr_t)addr, rsize);
            pthread_mutex_unlock(&g_lock);
            if (!r) {
                sceKernelMunmap(addr, rsize);
                errno = ENOMEM;
                return nullptr;
            }
            return addr;
        }
        if (cur > UINTPTR_MAX - step) break;
        cur += step;
    }
    errno = ENOMEM;
    return nullptr;
}

bool ps5_vmem_commit(void* addr, size_t size, int posix_prot) {
    if (!addr || size == 0) {
        errno = EINVAL;
        return false;
    }
    uintptr_t uaddr = (uintptr_t)addr;
    uintptr_t cstart = align_down_ptr(uaddr, kChunkSize);
    uintptr_t cend = align_up(uaddr + size, kChunkSize);
    int ps5_prot = posix_to_ps5_prot(posix_prot);

    pthread_mutex_lock(&g_lock);
    Reservation* r = find_res_locked(uaddr);
    if (!r || cend > r->base + r->size) {
        pthread_mutex_unlock(&g_lock);
        /* Fallback for non-tracked mmap ranges */
        if (ps5_prot != 0) {
            return sceKernelMprotect((void*)align_down_ptr(uaddr, kPageSize),
                                     align_up(uaddr + size, kPageSize) - align_down_ptr(uaddr, kPageSize),
                                     ps5_prot) == 0;
        }
        return true;
    }

    size_t first_idx = (cstart - r->base) / kChunkSize;
    size_t last_idx = (cend - r->base) / kChunkSize;
    uintptr_t pstart = align_down_ptr(uaddr, kPageSize);
    uintptr_t pend = align_up(uaddr + size, kPageSize);

    /* Batch contiguous uncommitted chunks for speed */
    size_t i = first_idx;
    while (i < last_idx) {
        if (r->chunks[i].phys >= 0) {
            /* Already backed by direct memory — only upgrade protection on the
             * requested 16 KiB page overlap, and never strip CPU_EXEC from a
             * chunk shared with live JIT code/stubs. */
            if (ps5_prot != 0) {
                uintptr_t c_lo = r->base + i * kChunkSize;
                uintptr_t c_hi = c_lo + kChunkSize;
                uintptr_t ov_lo = pstart > c_lo ? pstart : c_lo;
                uintptr_t ov_hi = pend < c_hi ? pend : c_hi;
                if (ov_hi > ov_lo) {
                    int eff_prot = ps5_prot;
                    if ((eff_prot & kProtX) == 0) {
                        uintptr_t cur = ov_lo;
                        while (cur < ov_hi) {
                            void* qs = nullptr;
                            void* qe = nullptr;
                            uint32_t qp = 0;
                            if (sceKernelQueryMemoryProtection((void*)cur, &qs, &qe, &qp) != 0 ||
                                (uintptr_t)qe <= cur) {
                                break;
                            }
                            if ((qp & kProtX) != 0) {
                                eff_prot |= kProtX;
                                break;
                            }
                            cur = (uintptr_t)qe;
                        }
                    }
                    sceKernelMprotect((void*)ov_lo, ov_hi - ov_lo, eff_prot);
                }
            }
            i++;
            continue;
        }
        size_t j = i + 1;
        while (j < last_idx && r->chunks[j].phys < 0) {
            j++;
        }
        size_t run_bytes = (j - i) * kChunkSize;
        int64_t phys = alloc_dmem_chunk(run_bytes);
        if (phys < 0) {
            pthread_mutex_unlock(&g_lock);
            errno = ENOMEM;
            return false;
        }
        void* va = (void*)(r->base + i * kChunkSize);
        int32_t rc = sceKernelMapDirectMemory(&va, run_bytes, kProtR | kProtW,
                                              PS5_KERNEL_MAP_FIXED, phys, kChunkSize);
        if (rc != 0) {
            sceKernelReleaseDirectMemory(phys, run_bytes);
            pthread_mutex_unlock(&g_lock);
            errno = ENOMEM;
            return false;
        }
        memset(va, 0, run_bytes);
        if (ps5_prot != (kProtR | kProtW)) {
            int32_t prc = sceKernelMprotect(va, run_bytes, ps5_prot);
            if (prc != 0) {
                sceKernelMunmap(va, run_bytes);
                sceKernelReleaseDirectMemory(phys, run_bytes);
                pthread_mutex_unlock(&g_lock);
                errno = EACCES;
                return false;
            }
        }
        for (size_t k = i; k < j; k++) {
            r->chunks[k].phys = phys + (int64_t)((k - i) * kChunkSize);
        }
        g_committed_bytes += run_bytes;
        i = j;
    }

    pthread_mutex_unlock(&g_lock);
    return true;
}

bool ps5_vmem_protect(void* addr, size_t size, int posix_prot) {
    if (!addr || size == 0) {
        errno = EINVAL;
        return false;
    }
    uintptr_t uaddr = (uintptr_t)addr;
    uintptr_t pstart = align_down_ptr(uaddr, kPageSize);
    uintptr_t pend = align_up(uaddr + size, kPageSize);
    int ps5_prot = posix_to_ps5_prot(posix_prot);

    /* Ensure backing exists if transitioning from reserved (PROT_NONE) to accessible */
    if (ps5_prot != 0) {
        pthread_mutex_lock(&g_lock);
        Reservation* r = find_res_locked(uaddr);
        bool needs_commit = false;
        if (r) {
            size_t first_idx = (align_down_ptr(uaddr, kChunkSize) - r->base) / kChunkSize;
            size_t last_idx = (align_up(uaddr + size, kChunkSize) - r->base) / kChunkSize;
            if (last_idx > r->num_chunks) last_idx = r->num_chunks;
            for (size_t i = first_idx; i < last_idx; i++) {
                if (r->chunks[i].phys < 0) {
                    needs_commit = true;
                    break;
                }
            }
        }
        pthread_mutex_unlock(&g_lock);
        if (needs_commit) {
            return ps5_vmem_commit(addr, size, posix_prot);
        }
    }

    return sceKernelMprotect((void*)pstart, pend - pstart, ps5_prot) == 0;
}

bool ps5_vmem_decommit(void* addr, size_t size) {
    if (!addr || size == 0) {
        errno = EINVAL;
        return false;
    }
    uintptr_t uaddr = (uintptr_t)addr;
    uintptr_t pstart = align_down_ptr(uaddr, kPageSize);
    uintptr_t pend = align_up(uaddr + size, kPageSize);

    /* Only release full 64 KiB chunks strictly inside [uaddr, uaddr+size) */
    uintptr_t full_start = align_up(uaddr, kChunkSize);
    uintptr_t full_end = align_down_ptr(uaddr + size, kChunkSize);

    pthread_mutex_lock(&g_lock);
    Reservation* r = find_res_locked(uaddr);
    if (!r) {
        pthread_mutex_unlock(&g_lock);
        sceKernelMprotect((void*)pstart, pend - pstart, 0);
        return true;
    }

    if (full_end > full_start && full_end <= r->base + r->size) {
        size_t first_idx = (full_start - r->base) / kChunkSize;
        size_t last_idx = (full_end - r->base) / kChunkSize;
        for (size_t i = first_idx; i < last_idx; i++) {
            if (r->chunks[i].phys >= 0) {
                void* chunk_va = (void*)(r->base + i * kChunkSize);
                int64_t phys = r->chunks[i].phys;
                sceKernelMunmap(chunk_va, kChunkSize);
                sceKernelReleaseDirectMemory(phys, kChunkSize);
                void* re_va = chunk_va;
                sceKernelReserveVirtualRange(&re_va, kChunkSize, 0, kChunkSize);
                r->chunks[i].phys = -1;
                if (g_committed_bytes >= kChunkSize) g_committed_bytes -= kChunkSize;
            }
        }
    }
    /* Zero any partial edge pages that remain committed */
    if (pstart < full_start) {
        size_t edge = (full_start < pend ? full_start : pend) - pstart;
        size_t idx = (align_down_ptr(pstart, kChunkSize) - r->base) / kChunkSize;
        if (idx < r->num_chunks && r->chunks[idx].phys >= 0) {
            sceKernelMprotect((void*)pstart, edge, kProtR | kProtW);
            memset((void*)pstart, 0, edge);
        }
    }
    if (full_end < pend && full_end >= full_start) {
        size_t edge = pend - full_end;
        size_t idx = (full_end - r->base) / kChunkSize;
        if (idx < r->num_chunks && r->chunks[idx].phys >= 0) {
            sceKernelMprotect((void*)full_end, edge, kProtR | kProtW);
            memset((void*)full_end, 0, edge);
        }
    }
    pthread_mutex_unlock(&g_lock);
    return true;
}

bool ps5_vmem_release(void* addr, size_t size) {
    if (!addr || size == 0) {
        errno = EINVAL;
        return false;
    }
    uintptr_t uaddr = (uintptr_t)addr;
    size_t rsize = align_up(size, kChunkSize);

    pthread_mutex_lock(&g_lock);
    Reservation** prev = &g_head;
    Reservation* r = g_head;
    while (r) {
        if (uaddr >= r->base && uaddr < r->base + r->size) {
            break;
        }
        prev = &r->next;
        r = r->next;
    }
    if (!r) {
        pthread_mutex_unlock(&g_lock);
        return munmap(addr, size) == 0;
    }

    if (uaddr == r->base && rsize >= r->size) {
        *prev = r->next;
        size_t freed = 0;
        for (size_t i = 0; i < r->num_chunks; i++) {
            if (r->chunks[i].phys >= 0) freed += kChunkSize;
        }
        g_committed_bytes = (g_committed_bytes >= freed) ? (g_committed_bytes - freed) : 0;
        pthread_mutex_unlock(&g_lock);
        for (size_t i = 0; i < r->num_chunks; i++) {
            if (r->chunks[i].phys >= 0) {
                sceKernelMunmap((void*)(r->base + i * kChunkSize), kChunkSize);
                sceKernelReleaseDirectMemory(r->chunks[i].phys, kChunkSize);
            }
        }
        sceKernelMunmap((void*)r->base, r->size);
        free(r->chunks);
        free(r);
        return true;
    }

    /* Partial unmap of a subrange (e.g. trimming padding) */
    uintptr_t cstart = align_up(uaddr, kChunkSize);
    uintptr_t cend = align_down_ptr(uaddr + size, kChunkSize);
    if (cend > r->base + r->size) cend = r->base + r->size;
    if (cend > cstart) {
        size_t first_idx = (cstart - r->base) / kChunkSize;
        size_t last_idx = (cend - r->base) / kChunkSize;
        for (size_t i = first_idx; i < last_idx; i++) {
            if (r->chunks[i].phys >= 0) {
                sceKernelMunmap((void*)(r->base + i * kChunkSize), kChunkSize);
                sceKernelReleaseDirectMemory(r->chunks[i].phys, kChunkSize);
                r->chunks[i].phys = -1;
                if (g_committed_bytes >= kChunkSize) g_committed_bytes -= kChunkSize;
            }
        }
    }
    pthread_mutex_unlock(&g_lock);
    return true;
}

void* ps5_vmem_alloc(void* preferred_addr, size_t size, int posix_prot, uintptr_t near_anchor) {
    void* base = ps5_vmem_reserve(preferred_addr, size, kChunkSize, near_anchor);
    if (!base) return nullptr;
    if (posix_prot != PROT_NONE) {
        if (!ps5_vmem_commit(base, size, posix_prot)) {
            ps5_vmem_release(base, size);
            return nullptr;
        }
    }
    return base;
}

} // extern "C"

#endif // __PROSPERO__
"""


def write_ps5_vmem(root: pathlib.Path) -> None:
    unix_dir = root / "src/coreclr/minipal/Unix"
    (unix_dir / "ps5_vmem.h").write_text(PS5_VMEM_H, encoding="utf-8")
    (unix_dir / "ps5_vmem.cpp").write_text(PS5_VMEM_CPP, encoding="utf-8")
    print("Wrote src/coreclr/minipal/Unix/ps5_vmem.{h,cpp}")

    cm = unix_dir / "CMakeLists.txt"
    replace_exact(
        cm,
        """    list(APPEND SOURCES
        doublemapping.cpp
        execmemallocator.cpp
        mapping.cpp
        ${CMAKE_CURRENT_SOURCE_DIR}/../mappingholders.cpp
    )""",
        """    list(APPEND SOURCES
        doublemapping.cpp
        execmemallocator.cpp
        mapping.cpp
        ps5_vmem.cpp
        ${CMAKE_CURRENT_SOURCE_DIR}/../mappingholders.cpp
    )""",
        "Add ps5_vmem.cpp to minipal/Unix/CMakeLists.txt",
    )


def patch_execmemallocator(root: pathlib.Path) -> None:
    p = root / "src/coreclr/minipal/Unix/execmemallocator.cpp"
    replace_exact(
        p,
        '#include "minipal.h"\n',
        '#include "minipal.h"\n#if defined(__PROSPERO__)\n#include "ps5_vmem.h"\n#endif\n',
        "Include ps5_vmem.h",
    )
    replace_exact(
        p,
        """    void* ReserveFromOS(void* address, size_t size)
    {
        int flags = MAP_ANON | MAP_PRIVATE;""",
        """    void* ReserveFromOS(void* address, size_t size)
    {
#if defined(__PROSPERO__)
        if (address != nullptr)
        {
            return ps5_vmem_reserve(address, size, Granularity64KB, 0);
        }
        return ps5_vmem_reserve(nullptr, size, Granularity64KB, (uintptr_t)&ReserveFromOS);
#endif
        int flags = MAP_ANON | MAP_PRIVATE;""",
        "ReserveFromOS via ps5_vmem_reserve",
    )
    replace_exact(
        p,
        """        Dl_info info;
        uintptr_t coreclrLoadAddress = dladdr((void*)&TryReserveInitialMemory, &info) != 0
            ? (uintptr_t)info.dli_fbase
            : 0;""",
        """        Dl_info info;
#if defined(__PROSPERO__)
        (void)info;
        uintptr_t coreclrLoadAddress = ((uintptr_t)&TryReserveInitialMemory) & ~(uintptr_t)0xFFFFF;
#else
        uintptr_t coreclrLoadAddress = dladdr((void*)&TryReserveInitialMemory, &info) != 0
            ? (uintptr_t)info.dli_fbase
            : 0;
#endif""",
        "Avoid dladdr in TryReserveInitialMemory on PS5",
    )


def patch_mapping(root: pathlib.Path) -> None:
    p = root / "src/coreclr/minipal/Unix/mapping.cpp"
    replace_exact(
        p,
        '#include "minipal.h"\n',
        '#include "minipal.h"\n#if defined(__PROSPERO__)\n#include <stdint.h>\n#include <unistd.h>\n#include "ps5_vmem.h"\n#endif\n',
        "Include ps5_vmem.h and unistd.h in mapping.cpp",
    )
    replace_exact(
        p,
        """    // A preferred address is a hint; never replace memory the caller does not own.
    void* result = mmap(address, size, nativeProtection, flags, -1, 0);
    return result == MAP_FAILED ? nullptr : result;""",
        """#if defined(__PROSPERO__)
    return ps5_vmem_alloc(address, size, nativeProtection,
                          (executable || executableBacking) ? (uintptr_t)&VMToOSInterface::AllocateMemory : 0);
#else
    // A preferred address is a hint; never replace memory the caller does not own.
    void* result = mmap(address, size, nativeProtection, flags, -1, 0);
    return result == MAP_FAILED ? nullptr : result;
#endif""",
        "AllocateMemory fallback via ps5_vmem_alloc",
    )
    replace_exact(
        p,
        """                if (mmap(allocation, size, nativeProtection, flags | MAP_FIXED, -1, 0) == MAP_FAILED)
                {
                    error = errno;
                }""",
        """#if defined(__PROSPERO__)
                if (!ps5_vmem_commit(allocation, size, nativeProtection))
                {
                    error = errno ? errno : ENOMEM;
                }
#else
                if (mmap(allocation, size, nativeProtection, flags | MAP_FIXED, -1, 0) == MAP_FAILED)
                {
                    error = errno;
                }
#endif""",
        "AllocateMemory exec commit via ps5_vmem_commit",
    )
    replace_exact(
        p,
        """    void* result = mmap(address, size, nativeProtection, flags, fd, fileOffset);
    return result == MAP_FAILED ? nullptr : result;""",
        """#if defined(__PROSPERO__)
    if (fd == -1)
    {
        if (address != nullptr)
        {
            if (!ps5_vmem_commit(address, size, nativeProtection))
                return nullptr;
            return address;
        }
        return ps5_vmem_alloc(nullptr, size, nativeProtection,
                              (nativeProtection & PROT_EXEC) ? (uintptr_t)&VMToOSInterface::MapMemory : 0);
    }
    /* File-backed mapping on PS5: allocate RW/RWX direct memory and pread */
    void* target = address;
    if (target == nullptr)
    {
        target = ps5_vmem_alloc(nullptr, size, PROT_READ | PROT_WRITE,
                                (nativeProtection & PROT_EXEC) ? (uintptr_t)&VMToOSInterface::MapMemory : 0);
        if (!target) return nullptr;
    }
    else
    {
        if (!ps5_vmem_commit(target, size, PROT_READ | PROT_WRITE))
            return nullptr;
    }
    uint8_t* dst = static_cast<uint8_t*>(target);
    size_t done = 0;
    while (done < size)
    {
        ssize_t n = pread(fd, dst + done, size - done, fileOffset + (off_t)done);
        if (n <= 0) break;
        done += (size_t)n;
    }
    if (nativeProtection != (PROT_READ | PROT_WRITE))
    {
        ps5_vmem_protect(target, size, nativeProtection);
    }
    return target;
#else
    void* result = mmap(address, size, nativeProtection, flags, fd, fileOffset);
    return result == MAP_FAILED ? nullptr : result;
#endif""",
        "MapMemory via ps5_vmem + pread",
    )
    replace_exact(
        p,
        """    return munmap(address, size);""",
        """#if defined(__PROSPERO__)
    return ps5_vmem_release(address, size) ? 0 : -1;
#else
    return munmap(address, size);
#endif""",
        "UnmapMemory via ps5_vmem_release",
    )
    replace_exact(
        p,
        """    return IsValidPlaceholderRange(address, size) && munmap(address, size) == 0;""",
        """#if defined(__PROSPERO__)
    return IsValidPlaceholderRange(address, size) && ps5_vmem_release(address, size);
#else
    return IsValidPlaceholderRange(address, size) && munmap(address, size) == 0;
#endif""",
        "ReleaseMemoryReservation via ps5_vmem_release",
    )
    replace_exact(
        p,
        """    while (tryAddress <= end && size <= end - tryAddress)
    {""",
        """#if defined(__PROSPERO__)
    (void)tryAddress;
    (void)flags;
    return ps5_vmem_reserve_in_range(start, end, size);
#endif
    while (tryAddress <= end && size <= end - tryAddress)
    {""",
        "ReserveMemoryWithinRange via ps5_vmem_reserve_in_range",
    )
    replace_exact(
        p,
        """    if (mprotect(address, size, GetNativeProtection(protection)) != 0)
    {
        return nullptr;
    }""",
        """#if defined(__PROSPERO__)
    if (!ps5_vmem_commit(address, size, GetNativeProtection(protection)))
    {
        return nullptr;
    }
#else
    if (mprotect(address, size, GetNativeProtection(protection)) != 0)
    {
        return nullptr;
    }
#endif""",
        "CommitReservedMemory via ps5_vmem_commit",
    )
    replace_exact(
        p,
        """    void* result = mmap(address, size, PROT_NONE, MAP_ANON | MAP_PRIVATE | MAP_FIXED, -1, 0);
    return result != MAP_FAILED;""",
        """#if defined(__PROSPERO__)
    return ps5_vmem_decommit(address, size);
#else
    void* result = mmap(address, size, PROT_NONE, MAP_ANON | MAP_PRIVATE | MAP_FIXED, -1, 0);
    return result != MAP_FAILED;
#endif""",
        "DecommitMemory via ps5_vmem_decommit",
    )
    replace_exact(
        p,
        """    return mprotect(reinterpret_cast<void*>(pageStart), size + offsetInPage, GetNativeProtection(protection)) == 0;""",
        """#if defined(__PROSPERO__)
    return ps5_vmem_protect(reinterpret_cast<void*>(pageStart), size + offsetInPage, GetNativeProtection(protection));
#else
    return mprotect(reinterpret_cast<void*>(pageStart), size + offsetInPage, GetNativeProtection(protection)) == 0;
#endif""",
        "ProtectMemory via ps5_vmem_protect",
    )


def patch_doublemapping(root: pathlib.Path) -> None:
    p = root / "src/coreclr/minipal/Unix/doublemapping.cpp"
    replace_exact(
        p,
        '#include "minipal.h"\n',
        '#include "minipal.h"\n#if defined(__PROSPERO__)\n#include "ps5_vmem.h"\n#endif\n',
        "Include ps5_vmem.h in doublemapping.cpp",
    )
    replace_exact(
        p,
        """void* VMToOSInterface::CreateTemplate(void* pImageTemplate, size_t templateSize, void (*codePageGenerator)(uint8_t* pageBase, uint8_t* pageBaseRX, size_t size))
{
#if defined(TARGET_APPLE)""",
        """void* VMToOSInterface::CreateTemplate(void* pImageTemplate, size_t templateSize, void (*codePageGenerator)(uint8_t* pageBase, uint8_t* pageBaseRX, size_t size))
{
#if defined(__PROSPERO__)
    if (codePageGenerator != NULL)
    {
        void* pMem = ps5_vmem_alloc(NULL, templateSize, PROT_READ | PROT_WRITE | PROT_EXEC, (uintptr_t)&VMToOSInterface::CreateTemplate);
        if (pMem == NULL) return NULL;
        codePageGenerator((uint8_t*)pMem, (uint8_t*)pMem, templateSize);
        return pMem;
    }
    return pImageTemplate;
#elif defined(TARGET_APPLE)""",
        "CreateTemplate on PS5",
    )
    replace_exact(
        p,
        """void* VMToOSInterface::AllocateThunksFromTemplate(void* pTemplate, size_t templateSize, void* pStartSpecification, void (*dataPageGenerator)(uint8_t* pageBase, size_t size))
{
#if defined(TARGET_APPLE)""",
        """void* VMToOSInterface::AllocateThunksFromTemplate(void* pTemplate, size_t templateSize, void* pStartSpecification, void (*dataPageGenerator)(uint8_t* pageBase, size_t size))
{
#if defined(__PROSPERO__)
    void* ps5Start = ps5_vmem_alloc(pStartSpecification, templateSize * 2, PROT_READ | PROT_WRITE | PROT_EXEC,
                                    (uintptr_t)&VMToOSInterface::AllocateThunksFromTemplate);
    if (ps5Start == NULL) return NULL;
    memcpy(ps5Start, pTemplate, templateSize);
    if (dataPageGenerator)
    {
        dataPageGenerator(((uint8_t*)ps5Start) + templateSize, templateSize);
    }
    return ps5Start;
#elif defined(TARGET_APPLE)""",
        "AllocateThunksFromTemplate on PS5",
    )
    replace_exact(
        p,
        """bool VMToOSInterface::FreeThunksFromTemplate(void* thunks, size_t templateSize)
{
#ifdef TARGET_APPLE""",
        """bool VMToOSInterface::FreeThunksFromTemplate(void* thunks, size_t templateSize)
{
#if defined(__PROSPERO__)
    return ps5_vmem_release(thunks, templateSize * 2);
#elif defined(TARGET_APPLE)""",
        "FreeThunksFromTemplate on PS5",
    )


def patch_executableallocator(root: pathlib.Path) -> None:
    p = root / "src/coreclr/utilcode/executableallocator.cpp"
    replace_exact(
        p,
        """bool ExecutableAllocator::IsDoubleMappingEnabled()
{
    LIMITED_METHOD_CONTRACT;

#if defined(HOST_APPLE) && defined(HOST_ARM64)
    return false;
#else
    return g_isWXorXEnabled;
#endif
}""",
        """bool ExecutableAllocator::IsDoubleMappingEnabled()
{
    LIMITED_METHOD_CONTRACT;

#if (defined(HOST_APPLE) && defined(HOST_ARM64)) || defined(__PROSPERO__)
    return false;
#else
    return g_isWXorXEnabled;
#endif
}""",
        "Disable double-mapping on PS5 (direct memory supports RWX)",
    )


def patch_gcenv(root: pathlib.Path) -> None:
    p = root / "src/coreclr/gc/unix/gcenv.unix.cpp"
    replace_exact(
        p,
        "#include <sys/sysctl.h>\n",
        "#include <sys/sysctl.h>\n#if defined(__PROSPERO__)\n#include \"../../minipal/Unix/ps5_vmem.h\"\n#endif\n",
        "Include ps5_vmem.h in gcenv.unix.cpp",
    )
    replace_exact(
        p,
        """    // Get the physical memory size
#if HAVE_SYSCONF && HAVE__SC_PHYS_PAGES""",
        """    // Get the physical memory size
#if defined(__PROSPERO__)
    g_totalPhysicalMemSize = ps5_vmem_total_physical_memory();
#elif HAVE_SYSCONF && HAVE__SC_PHYS_PAGES""",
        "Report PS5 Direct Memory size to GC",
    )
    replace_exact(
        p,
        """static void* VirtualReserveInner(size_t size, size_t alignment, uint32_t flags, uint32_t hugePagesFlag, bool committing)
{
    assert(!(flags & VirtualReserveFlags::WriteWatch) && "WriteWatch not supported on Unix");""",
        """static void* VirtualReserveInner(size_t size, size_t alignment, uint32_t flags, uint32_t hugePagesFlag, bool committing)
{
    assert(!(flags & VirtualReserveFlags::WriteWatch) && "WriteWatch not supported on Unix");
#if defined(__PROSPERO__)
    (void)flags; (void)hugePagesFlag; (void)committing;
    return ps5_vmem_reserve(nullptr, size, alignment, 0);
#endif""",
        "GC VirtualReserve via ps5_vmem_reserve",
    )
    replace_exact(
        p,
        """bool GCToOSInterface::VirtualRelease(void* address, size_t size)
{
    int ret = munmap(address, size);

    return (ret == 0);
}""",
        """bool GCToOSInterface::VirtualRelease(void* address, size_t size)
{
#if defined(__PROSPERO__)
    return ps5_vmem_release(address, size);
#else
    int ret = munmap(address, size);

    return (ret == 0);
#endif
}""",
        "GC VirtualRelease via ps5_vmem_release",
    )
    replace_exact(
        p,
        """static bool VirtualCommitInner(void* address, size_t size, uint16_t node, bool newMemory)
{
    bool success = mprotect(address, size, PROT_WRITE | PROT_READ) == 0;""",
        """static bool VirtualCommitInner(void* address, size_t size, uint16_t node, bool newMemory)
{
#if defined(__PROSPERO__)
    (void)node; (void)newMemory;
    return ps5_vmem_commit(address, size, PROT_READ | PROT_WRITE);
#endif
    bool success = mprotect(address, size, PROT_WRITE | PROT_READ) == 0;""",
        "GC VirtualCommit via ps5_vmem_commit",
    )
    replace_exact(
        p,
        """bool GCToOSInterface::VirtualDecommit(void* address, size_t size)
{""",
        """bool GCToOSInterface::VirtualDecommit(void* address, size_t size)
{
#if defined(__PROSPERO__)
    return ps5_vmem_decommit(address, size);
#endif""",
        "GC VirtualDecommit via ps5_vmem_decommit",
    )
    replace_exact(
        p,
        "#if HAVE_SCHED_GETAFFINITY\n",
        "#if HAVE_SCHED_GETAFFINITY && !defined(__PROSPERO__)\n",
        "Skip dynamic CPU_ALLOC affinity init on PS5",
    )
    replace_exact(
        p,
        """bool GCToOSInterface::CanSetThreadAffinity()
{
    return HAVE_SCHED_SETAFFINITY || HAVE_PTHREAD_SETAFFINITY_NP;
}""",
        """bool GCToOSInterface::CanSetThreadAffinity()
{
#if defined(__PROSPERO__)
    return false;
#else
    return HAVE_SCHED_SETAFFINITY || HAVE_PTHREAD_SETAFFINITY_NP;
#endif
}""",
        "Disable CanSetThreadAffinity on PS5",
    )
    replace_exact(
        p,
        "#if HAVE_SCHED_SETAFFINITY || HAVE_PTHREAD_SETAFFINITY_NP\n",
        "#if (HAVE_SCHED_SETAFFINITY || HAVE_PTHREAD_SETAFFINITY_NP) && !defined(__PROSPERO__)\n",
        "Skip CPU_ALLOC in SetThreadAffinity on PS5",
    )
    replace_exact(
        p,
        "#if HAVE_SCHED_GETAFFINITY && HAVE_SCHED_SETAFFINITY\n",
        "#if HAVE_SCHED_GETAFFINITY && HAVE_SCHED_SETAFFINITY && !defined(__PROSPERO__)\n",
        "Skip CPU_ALLOC in ResetThreadAffinity on PS5",
    )
    replace_exact(
        p,
        "#elif defined(__FreeBSD__)\n    size_t inactive_count = 0, laundry_count = 0, free_count = 0;",
        """#elif defined(__PROSPERO__)
    available = ps5_vmem_available_physical_memory();
#elif defined(__FreeBSD__)
    size_t inactive_count = 0, laundry_count = 0, free_count = 0;""",
        "Report PS5 Direct Memory availability in GetAvailablePhysicalMemory",
    )


def patch_module(root: pathlib.Path) -> None:
    p = root / "src/coreclr/pal/src/loader/module.cpp"
    hooks = """#if defined(__PROSPERO__)
#include <stdint.h>
extern "C" __attribute__((weak)) void* pal_ps5_lookup_static_module(const char* name) { (void)name; return nullptr; }
extern "C" __attribute__((weak)) void* pal_ps5_lookup_static_symbol(void* mod, const char* sym) { (void)mod; (void)sym; return nullptr; }
static inline bool ps5_is_static_mod(void* h) { return (((uintptr_t)h) & 0xFFFFFFFF00000000ULL) == 0x5053350000000000ULL; }
#endif
"""
    replace_exact(
        p,
        "static NATIVE_LIBRARY_HANDLE LOADLoadLibraryDirect(LPCSTR libraryNameOrPath);\n",
        hooks + "static NATIVE_LIBRARY_HANDLE LOADLoadLibraryDirect(LPCSTR libraryNameOrPath);\n",
        "Declare PS5 static module hooks in module.cpp",
    )
    replace_exact(
        p,
        """    // Getting nullptr as name indicates redirection to current library
    if (libraryNameOrPath == nullptr)
    {
        dl_handle = dlopen(NULL, RTLD_LAZY);
    }
    else
    {
        _ASSERTE(libraryNameOrPath != nullptr);
        _ASSERTE(libraryNameOrPath[0] != '\\0');
        dl_handle = dlopen(libraryNameOrPath, RTLD_LAZY);
    }""",
        """#if defined(__PROSPERO__)
    dl_handle = pal_ps5_lookup_static_module(libraryNameOrPath);
    if (dl_handle != nullptr)
    {
        return dl_handle;
    }
#endif
    // Getting nullptr as name indicates redirection to current library
    if (libraryNameOrPath == nullptr)
    {
        dl_handle = dlopen(NULL, RTLD_LAZY);
    }
    else
    {
        _ASSERTE(libraryNameOrPath != nullptr);
        _ASSERTE(libraryNameOrPath[0] != '\\0');
        dl_handle = dlopen(libraryNameOrPath, RTLD_LAZY);
    }""",
        "Hook LOADLoadLibraryDirect for static PS5 modules",
    )
    replace_exact(
        p,
        """    // If we aren't looking inside the PAL or we didn't find a PAL_ variant
    // inside the PAL, fall back to a normal search.
    if (ProcAddress == nullptr)
    {
        ProcAddress = (FARPROC) dlsym(module->dl_handle, lpProcName);
    }""",
        """#if defined(__PROSPERO__)
    if (ps5_is_static_mod(module->dl_handle))
    {
        ProcAddress = (FARPROC) pal_ps5_lookup_static_symbol(module->dl_handle, lpProcName);
    }
    else
#endif
    // If we aren't looking inside the PAL or we didn't find a PAL_ variant
    // inside the PAL, fall back to a normal search.
    if (ProcAddress == nullptr)
    {
        ProcAddress = (FARPROC) dlsym(module->dl_handle, lpProcName);
    }""",
        "Hook GetProcAddress for static PS5 symbols without passing fake handle to dlsym",
    )
    replace_exact(
        p,
        """    if (module->dl_handle && 0 != dlclose(module->dl_handle))""",
        """#if defined(__PROSPERO__)
    if (module->dl_handle && !ps5_is_static_mod(module->dl_handle) && 0 != dlclose(module->dl_handle))
#else
    if (module->dl_handle && 0 != dlclose(module->dl_handle))
#endif""",
        "Avoid dlclose on static PS5 module handle in LOADFreeLibrary",
    )
    replace_exact(
        p,
        """            dlclose(dl_handle);
            *pIsAlreadyLoaded = TRUE;""",
        """#if defined(__PROSPERO__)
            if (!ps5_is_static_mod(dl_handle)) dlclose(dl_handle);
#else
            dlclose(dl_handle);
#endif
            *pIsAlreadyLoaded = TRUE;""",
        "Avoid dlclose on already-loaded static PS5 module handle",
    )
    replace_exact(
        p,
        """    /* We now get the address of DllMain if the module contains one. */
    module->pDllMain = (PDLLMAIN)dlsym(module->dl_handle, "DllMain");""",
        """    /* We now get the address of DllMain if the module contains one. */
#if defined(__PROSPERO__)
    module->pDllMain = ps5_is_static_mod(module->dl_handle) ? nullptr : (PDLLMAIN)dlsym(module->dl_handle, "DllMain");
#else
    module->pDllMain = (PDLLMAIN)dlsym(module->dl_handle, "DllMain");
#endif""",
        "Avoid dlsym(DllMain) on static PS5 module handle",
    )


def patch_signal(root: pathlib.Path) -> None:
    p = root / "src/coreclr/pal/src/exception/signal.cpp"
    replace_exact(
        p,
        """#ifdef SIGRTMIN
#define INJECT_ACTIVATION_SIGNAL SIGRTMIN
#else
#define INJECT_ACTIVATION_SIGNAL SIGUSR1
#endif""",
        """#if defined(__PROSPERO__)
#include <ps5platform/context.h>
#define INJECT_ACTIVATION_SIGNAL SIGUSR1
#elif defined(SIGRTMIN)
#define INJECT_ACTIVATION_SIGNAL SIGRTMIN
#else
#define INJECT_ACTIVATION_SIGNAL SIGUSR1
#endif""",
        "Force SIGUSR1 and validate PS5 ucontext_t layout in signal.cpp",
    )


def patch_toolchain(root: pathlib.Path) -> None:
    p = root / "eng/common/cross/toolchain.cmake"
    replace_exact(
        p,
        """elseif(FREEBSD OR OPENBSD)
    # we cross-compile by instructing clang
    set(CMAKE_C_COMPILER_TARGET ${TOOLCHAIN})
    set(CMAKE_CXX_COMPILER_TARGET ${TOOLCHAIN})
    set(CMAKE_ASM_COMPILER_TARGET ${TOOLCHAIN})
    set(CMAKE_SYSROOT "${CROSS_ROOTFS}")
    set(CMAKE_EXE_LINKER_FLAGS "${CMAKE_EXE_LINKER_FLAGS} -fuse-ld=lld")
    set(CMAKE_SHARED_LINKER_FLAGS "${CMAKE_SHARED_LINKER_FLAGS} -fuse-ld=lld")
    set(CMAKE_MODULE_LINKER_FLAGS "${CMAKE_MODULE_LINKER_FLAGS} -fuse-ld=lld")""",
        """elseif(FREEBSD OR OPENBSD)
    # we cross-compile by instructing clang
    set(CMAKE_C_COMPILER_TARGET ${TOOLCHAIN})
    set(CMAKE_CXX_COMPILER_TARGET ${TOOLCHAIN})
    set(CMAKE_ASM_COMPILER_TARGET ${TOOLCHAIN})
    set(CMAKE_SYSROOT "${CROSS_ROOTFS}")
    if(TOOLCHAIN STREQUAL "x86_64-sie-ps5")
      list(APPEND CMAKE_PREFIX_PATH "${CROSS_ROOTFS}/usr/local" "${CROSS_ROOTFS}/usr")
      set(OPENSSL_ROOT_DIR "${CROSS_ROOTFS}/usr/local")
      set(OPENSSL_USE_STATIC_LIBS TRUE)
      set(OPENSSL_INCLUDE_DIR "${CROSS_ROOTFS}/usr/local/include" CACHE PATH "" FORCE)
      set(OPENSSL_SSL_LIBRARY "${CROSS_ROOTFS}/usr/local/lib/libssl.a" CACHE FILEPATH "" FORCE)
      set(OPENSSL_CRYPTO_LIBRARY "${CROSS_ROOTFS}/usr/local/lib/libcrypto.a" CACHE FILEPATH "" FORCE)
      set(FEATURE_DISTRO_AGNOSTIC_SSL 0 CACHE BOOL "" FORCE)
      set(ZLIB_ROOT "${CROSS_ROOTFS}/usr/local")
      set(ZLIB_INCLUDE_DIR "${CROSS_ROOTFS}/usr/local/include" CACHE PATH "" FORCE)
      set(ZLIB_LIBRARY "${CROSS_ROOTFS}/usr/local/lib/libz.a" CACHE FILEPATH "" FORCE)
      set(PS5_COMMON_FLAGS "-fno-stack-protector -fno-plt -femulated-tls -fdenormal-fp-math=ieee -fvisibility-nodllstorageclass=default -isystem ${CROSS_ROOTFS}/usr/include/c++/v1 -isystem ${CROSS_ROOTFS}/usr/include -isystem ${CROSS_ROOTFS}/usr/local/include")
      set(CMAKE_C_FLAGS "${CMAKE_C_FLAGS} ${PS5_COMMON_FLAGS}")
      set(CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS} ${PS5_COMMON_FLAGS} -fexceptions -fcxx-exceptions -frtti")
      # Strict executable link flags with full radv-link.sh libps5platform defsyms so try_compile matches final link!
      set(PS5_TRY_DEFSYMS "-Wl,--defsym=__assert=ps5___assert -Wl,--defsym=__cxa_thread_atexit_impl=ps5___cxa_thread_atexit_impl -Wl,--defsym=__xuname=ps5___xuname -Wl,--defsym=__memset_chk=ps5___memset_chk -Wl,--defsym=mkstemps=ps5_mkstemps -Wl,--defsym=qsort_r=ps5_qsort_r -Wl,--defsym=openlog=ps5_openlog -Wl,--defsym=popen=ps5_popen -Wl,--defsym=pclose=ps5_pclose -Wl,--defsym=open_memstream=ps5_open_memstream -Wl,--defsym=regcomp=ps5_regcomp -Wl,--defsym=regexec=ps5_regexec -Wl,--defsym=regfree=ps5_regfree -Wl,--defsym=regerror=ps5_regerror -Wl,--defsym=gmtime_r=ps5_gmtime_r -Wl,--defsym=localtime_r=ps5_localtime_r -Wl,--defsym=arc4random=ps5_arc4random -Wl,--defsym=arc4random_buf=ps5_arc4random_buf -Wl,--defsym=arc4random_uniform=ps5_arc4random_uniform -Wl,--defsym=dladdr=ps5_dladdr -Wl,--defsym=utimensat=ps5_utimensat -Wl,--defsym=futimens=ps5_futimens -Wl,--defsym=clock_nanosleep=ps5_clock_nanosleep -Wl,--defsym=getaddrinfo=ps5_getaddrinfo -Wl,--defsym=freeaddrinfo=ps5_freeaddrinfo -Wl,--defsym=if_nameindex=ps5_if_nameindex -Wl,--defsym=if_freenameindex=ps5_if_freenameindex -Wl,--defsym=statvfs=ps5_statvfs -Wl,--defsym=fstatvfs=ps5_fstatvfs -Wl,--defsym=opendir=ps5_opendir -Wl,--defsym=fdopendir=ps5_fdopendir -Wl,--defsym=readdir=ps5_readdir -Wl,--defsym=rewinddir=ps5_rewinddir -Wl,--defsym=dirfd=ps5_dirfd -Wl,--defsym=closedir=ps5_closedir -Wl,--defsym=nl_langinfo=ps5_nl_langinfo -Wl,--defsym=getpwuid_r=ps5_getpwuid_r -Wl,--defsym=posix_fallocate=ps5_posix_fallocate -Wl,--defsym=access=ps5_access -Wl,--defsym=openat=ps5_openat -Wl,--defsym=unlinkat=ps5_unlinkat -Wl,--defsym=fchmodat=ps5_fchmodat -Wl,--defsym=fstatat=ps5_fstatat -Wl,--defsym=mkdirat=ps5_mkdirat -Wl,--defsym=renameat=ps5_renameat -Wl,--defsym=memfd_create=ps5_memfd_create -Wl,--defsym=backtrace=ps5_backtrace -Wl,--defsym=backtrace_symbols_fd=ps5_backtrace_symbols_fd")
      set(CMAKE_EXE_LINKER_FLAGS "${CMAKE_EXE_LINKER_FLAGS} -nostdlib -L${CROSS_ROOTFS}/usr/lib -Wl,-e,main ${PS5_TRY_DEFSYMS}")
      set(CMAKE_C_STANDARD_LIBRARIES "${CROSS_ROOTFS}/usr/lib/libps5platform.a ${CROSS_ROOTFS}/usr/lib/libclang_rt.builtins-x86_64.a ${CROSS_ROOTFS}/usr/lib/libkernel.so ${CROSS_ROOTFS}/usr/lib/libc_stub_weak.so")
      set(CMAKE_CXX_STANDARD_LIBRARIES "-Wl,--start-group ${CROSS_ROOTFS}/usr/lib/libc++.a ${CROSS_ROOTFS}/usr/lib/libc++abi.a ${CROSS_ROOTFS}/usr/lib/libunwind.a ${CROSS_ROOTFS}/usr/lib/libps5platform.a ${CROSS_ROOTFS}/usr/lib/libclang_rt.builtins-x86_64.a -Wl,--end-group ${CROSS_ROOTFS}/usr/lib/libkernel.so ${CROSS_ROOTFS}/usr/lib/libc_stub_weak.so")
      set(PS5_SHLIB_FLAGS "-nostdlib -L${CROSS_ROOTFS}/usr/lib -Wl,--unresolved-symbols=ignore-all")
      set(CMAKE_SHARED_LINKER_FLAGS "${CMAKE_SHARED_LINKER_FLAGS} ${PS5_SHLIB_FLAGS}")
      set(CMAKE_MODULE_LINKER_FLAGS "${CMAKE_MODULE_LINKER_FLAGS} ${PS5_SHLIB_FLAGS}")
    else()
      set(CMAKE_EXE_LINKER_FLAGS "${CMAKE_EXE_LINKER_FLAGS} -fuse-ld=lld")
      set(CMAKE_SHARED_LINKER_FLAGS "${CMAKE_SHARED_LINKER_FLAGS} -fuse-ld=lld")
      set(CMAKE_MODULE_LINKER_FLAGS "${CMAKE_MODULE_LINKER_FLAGS} -fuse-ld=lld")
    endif()""",
        "Add PS5 (x86_64-sie-ps5) compiler flags to toolchain.cmake",
    )


def patch_native_libs(root: pathlib.Path) -> None:
    # Skip Kerberos/GSSAPI (System.Net.Security.Native) on PS5; OpenSSL handles TLS/HTTPS
    p_extra = root / "src/native/libs/System.Net.Security.Native/extra_libs.cmake"
    replace_exact(
        p_extra,
        "macro(append_extra_security_libs NativeLibsExtra)\n",
        """macro(append_extra_security_libs NativeLibsExtra)
  if(TOOLCHAIN STREQUAL "x86_64-sie-ps5")
    return()
  endif()
""",
        "Skip GSSAPI/Kerberos libs on PS5 in extra_libs.cmake",
    )
    p_libs = root / "src/native/libs/CMakeLists.txt"
    replace_exact(
        p_libs,
        """elseif (STATIC_LIBS_ONLY)""",
        """elseif (STATIC_LIBS_ONLY OR TOOLCHAIN STREQUAL "x86_64-sie-ps5")""",
        "Force STATIC_LIBS_ONLY on PS5 in libs/CMakeLists.txt",
    )
    replace_exact(
        p_libs,
        """    if (NOT CLR_CMAKE_TARGET_BROWSER AND NOT CLR_CMAKE_TARGET_WASI AND NOT CLR_CMAKE_TARGET_IOS AND NOT CLR_CMAKE_TARGET_TVOS)
        add_subdirectory(System.IO.Ports.Native)
    endif ()""",
        """    if (NOT CLR_CMAKE_TARGET_BROWSER AND NOT CLR_CMAKE_TARGET_WASI AND NOT CLR_CMAKE_TARGET_IOS AND NOT CLR_CMAKE_TARGET_TVOS AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
        add_subdirectory(System.IO.Ports.Native)
    endif ()""",
        "Skip System.IO.Ports.Native on PS5",
    )
    replace_exact(
        p_libs,
        """    elseif (FORCE_ANDROID_OPENSSL OR CLR_CMAKE_TARGET_OPENHARMONY)
        # Both paths use the OpenSSL crypto shim and skip System.Net.Security.Native.
        add_subdirectory(System.Security.Cryptography.Native)""",
        """    elseif (FORCE_ANDROID_OPENSSL OR CLR_CMAKE_TARGET_OPENHARMONY OR TOOLCHAIN STREQUAL "x86_64-sie-ps5")
        # Use OpenSSL crypto shim and skip System.Net.Security.Native (Kerberos/GSSAPI).
        add_subdirectory(System.Security.Cryptography.Native)""",
        "Skip System.Net.Security.Native on PS5 in libs/CMakeLists.txt",
    )

    # Stub System.Globalization.Native-Static on PS5 (runs with DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1)
    glob_dir = root / "src/native/libs/System.Globalization.Native"
    (glob_dir / "ps5_glob_stub.c").write_text(
        """/* Invariant-mode globalization stub for PS5 (no ICU dependency). */
#include <stddef.h>
#include <string.h>

int GlobalizationNative_LoadICU(void);
int GlobalizationNative_InitICUFunctions(void* a, void* b, const char* c, const char* d);
int GlobalizationNative_GetICUVersion(void);
const void* GlobalizationResolveDllImport(const char* name);

int GlobalizationNative_LoadICU(void) { return 0; }
int GlobalizationNative_InitICUFunctions(void* a, void* b, const char* c, const char* d) {
    (void)a; (void)b; (void)c; (void)d; return 0;
}
int GlobalizationNative_GetICUVersion(void) { return 0; }

const void* GlobalizationResolveDllImport(const char* name) {
    if (!name) return NULL;
    if (strcmp(name, "GlobalizationNative_LoadICU") == 0) return (const void*)&GlobalizationNative_LoadICU;
    if (strcmp(name, "GlobalizationNative_InitICUFunctions") == 0) return (const void*)&GlobalizationNative_InitICUFunctions;
    if (strcmp(name, "GlobalizationNative_GetICUVersion") == 0) return (const void*)&GlobalizationNative_GetICUVersion;
    return NULL;
}
""",
        encoding="utf-8",
    )
    replace_exact(
        glob_dir / "CMakeLists.txt",
        "project(System.Globalization.Native C)\n",
        """project(System.Globalization.Native C)

if (TOOLCHAIN STREQUAL "x86_64-sie-ps5")
    add_library(System.Globalization.Native-Static STATIC ps5_glob_stub.c)
    set_target_properties(System.Globalization.Native-Static PROPERTIES OUTPUT_NAME System.Globalization.Native CLEAN_DIRECT_OUTPUT 1)
    install(TARGETS System.Globalization.Native-Static DESTINATION ${STATIC_LIB_DESTINATION} COMPONENT libs)
    return()
endif()
""",
        "Stub System.Globalization.Native-Static on PS5 (invariant mode)",
    )

    # Use pthread_set_name_np on PS5 in minipal/thread.c
    replace_exact(
        root / "src/native/minipal/thread.c",
        """#elif defined(__OpenBSD__)
    pthread_set_name_np(thread, threadName);
    return 0;""",
        """#elif defined(__OpenBSD__) || defined(__PROSPERO__)
    pthread_set_name_np(thread, threadName);
    return 0;""",
        "Use pthread_set_name_np on PS5 in minipal/thread.c",
    )

    # Enable FEATURE_EMULATED_TLS on PS5 (compiled with -femulated-tls) in vm/CMakeLists.txt & threadstatics.cpp
    replace_exact(
        root / "src/coreclr/vm/CMakeLists.txt",
        "if(CLR_CMAKE_TARGET_ANDROID OR CLR_CMAKE_TARGET_OPENBSD)",
        'if(CLR_CMAKE_TARGET_ANDROID OR CLR_CMAKE_TARGET_OPENBSD OR TOOLCHAIN STREQUAL "x86_64-sie-ps5")',
        "Enable FEATURE_EMULATED_TLS for PS5 in vm/CMakeLists.txt",
    )
    replace_exact(
        root / "src/coreclr/vm/threadstatics.cpp",
        "#elif defined(TARGET_ANDROID)",
        "#elif defined(TARGET_ANDROID) || defined(__PROSPERO__)",
        "Disable native-TLS JIT optimization on PS5 (uses emulated TLS)",
    )

    # Avoid mlock() EPERM in memorybarrierprocesswide.c on PS5 (direct memory is wired/non-swappable)
    p_mb = root / "src/native/minipal/memorybarrierprocesswide.c"
    replace_exact(
        p_mb,
        '#include <minipal/memorybarrierprocesswide.h>\n',
        '#include <minipal/memorybarrierprocesswide.h>\n#if defined(__PROSPERO__)\n#include <ps5platform/kernel.h>\n#endif\n',
        "Include ps5platform/kernel.h in memorybarrierprocesswide.c",
    )
    replace_exact(
        p_mb,
        """    if (s_initializedMemoryBarrierSuccessfullyInitialized)
    {
        return true;
    }

#ifdef HOST_WASMARCH
    // browser/wasm is currently single threaded""",
        """    if (s_initializedMemoryBarrierSuccessfullyInitialized)
    {
        return true;
    }

#ifdef HOST_WASMARCH
    // browser/wasm is currently single threaded
#elif defined(__PROSPERO__)
    s_pageSize = 16384;
    void* va = NULL;
    int64_t phys = -1;
    int64_t total = (int64_t)sceKernelGetDirectMemorySize();
    if (sceKernelReserveVirtualRange(&va, 65536, 0, 65536) != 0) return false;
    if (sceKernelAllocateDirectMemory(0, total, 65536, 65536, 12 /* PS5_KERNEL_DIRECT_TYPE_CPU */, &phys) != 0) return false;
    if (sceKernelMapDirectMemory(&va, 65536, PS5_KERNEL_PROT_CPU_READ | PS5_KERNEL_PROT_CPU_WRITE,
                                 PS5_KERNEL_MAP_FIXED, phys, 65536) != 0) return false;
    g_helperPage = (uint8_t*)va;
    if (pthread_mutex_init(&g_flushProcessWriteBuffersMutex, NULL) != 0) return false;""",
        "Use wired PS5 direct memory helper page (no mlock) in memorybarrierprocesswide.c",
    )
    replace_exact(
        p_mb,
        """    assert(s_initializedMemoryBarrierSuccessfullyInitialized);

#ifdef HOST_WASMARCH
    // browser/wasm is currently single threaded""",
        """    assert(s_initializedMemoryBarrierSuccessfullyInitialized);

#ifdef HOST_WASMARCH
    // browser/wasm is currently single threaded
#elif defined(__PROSPERO__)
    pthread_mutex_lock(&g_flushProcessWriteBuffersMutex);
    sceKernelMprotect(g_helperPage, s_pageSize, PS5_KERNEL_PROT_CPU_READ | PS5_KERNEL_PROT_CPU_WRITE);
    __sync_add_and_fetch((size_t*)g_helperPage, 1);
    sceKernelMprotect(g_helperPage, s_pageSize, 0);
    pthread_mutex_unlock(&g_flushProcessWriteBuffersMutex);""",
        "Use sceKernelMprotect in minipal_memory_barrier_process_wide on PS5",
    )

    # Fast-path static P/Invoke lookup directly inside DefaultResolveDllImport on PS5
    replace_exact(
        root / "src/coreclr/vm/pinvokeoverride.cpp",
        'extern "C" const void* GlobalizationResolveDllImport(const char* name);\n',
        '''extern "C" const void* GlobalizationResolveDllImport(const char* name);
#if defined(__PROSPERO__)
extern "C" __attribute__((weak)) void* pal_ps5_lookup_static_module(const char* name);
extern "C" __attribute__((weak)) void* pal_ps5_lookup_static_symbol(void* mod, const char* sym);
#endif
''',
        "Declare PS5 static P/Invoke hooks in pinvokeoverride.cpp",
    )
    replace_exact(
        root / "src/coreclr/vm/pinvokeoverride.cpp",
        """    return nullptr;
}

void PInvokeOverride::SetPInvokeOverride""",
        """#if defined(__PROSPERO__)
    if (pal_ps5_lookup_static_module != nullptr && pal_ps5_lookup_static_symbol != nullptr)
    {
        void* mod = pal_ps5_lookup_static_module(libraryName);
        if (mod != nullptr)
        {
            void* sym = pal_ps5_lookup_static_symbol(mod, entrypointName);
            if (sym != nullptr)
            {
                return sym;
            }
        }
    }
#endif
    return nullptr;
}

void PInvokeOverride::SetPInvokeOverride""",
        "Fast-path static P/Invoke resolution on PS5 in pinvokeoverride.cpp",
    )

    # Avoid missing dl_iterate_phdr in stresslog.cpp on PS5 (mkfifo is declared in sys/stat.h and shimmed in ps5_compat_shims.c)
    replace_exact(
        root / "src/coreclr/utilcode/stresslog.cpp",
        "#else\n    dl_iterate_phdr(CopyModuleDataCallback, &param);\n#endif",
        "#elif defined(__PROSPERO__)\n    (void)param;\n#else\n    dl_iterate_phdr(CopyModuleDataCallback, &param);\n#endif",
        "Skip dl_iterate_phdr on PS5 in stresslog.cpp",
    )

    # Undefine __SCE__ for gc_vxsort so Clang's immintrin.h exposes AVX-512 types/macros (CPUID-gated at runtime)
    replace_exact(
        root / "src/coreclr/gc/vxsort/CMakeLists.txt",
        "add_library(gc_vxsort OBJECT ${VXSORT_SOURCES} ${VXSORT_TARGET_SOURCES})",
        """add_library(gc_vxsort OBJECT ${VXSORT_SOURCES} ${VXSORT_TARGET_SOURCES})
if(TOOLCHAIN STREQUAL "x86_64-sie-ps5")
  target_compile_options(gc_vxsort PRIVATE -U__SCE__)
endif()""",
        "Undefine __SCE__ for gc_vxsort on PS5 so immintrin.h exposes AVX-512 defs",
    )

    # Fix upstream missing include when FEATURE_PERFTRACING=0 in proftoeeinterfaceimpl.cpp
    replace_exact(
        root / "src/coreclr/vm/proftoeeinterfaceimpl.cpp",
        """#ifdef FEATURE_PERFTRACING
#include "eventpipeadapter.h"
#include "ProcessEnvironment.h"
#endif // FEATURE_PERFTRACING""",
        """#include "ProcessEnvironment.h"
#ifdef FEATURE_PERFTRACING
#include "eventpipeadapter.h"
#endif // FEATURE_PERFTRACING""",
        "Include ProcessEnvironment.h unconditionally when FEATURE_PERFTRACING=0",
    )

    # Replace pal_mount.c with clean PS5 statvfs implementation (PS5 has no getmntinfo/getfsstat)
    (root / "src/native/libs/System.Native/pal_mount.c").write_text(
        """/* PS5 mount point & filesystem info implementation using statvfs (libps5platform). */
#include "pal_config.h"
#include "pal_mount.h"
#include "pal_utilities.h"
#include "pal_safecrt.h"
#include <assert.h>
#include <string.h>
#include <sys/statvfs.h>

int32_t SystemNative_GetAllMountPoints(MountPointFound onFound, void* context)
{
    if (onFound != NULL)
    {
        onFound(context, "/");
        onFound(context, "/app0");
        onFound(context, "/data");
    }
    return 0;
}

int32_t SystemNative_GetSpaceInfoForMountPoint(const char* name, MountPointInformation* mpi)
{
    assert(name != NULL);
    assert(mpi != NULL);

    struct statvfs stats;
    memset(&stats, 0, sizeof(struct statvfs));
    int result = statvfs(name, &stats);
    if (result == 0)
    {
        uint64_t bsize = (uint64_t)(stats.f_frsize ? stats.f_frsize : stats.f_bsize);
        mpi->AvailableFreeSpace = bsize * (uint64_t)(stats.f_bavail);
        mpi->TotalFreeSpace = bsize * (uint64_t)(stats.f_bfree);
        mpi->TotalSize = bsize * (uint64_t)(stats.f_blocks);
    }
    else
    {
        memset(mpi, 0, sizeof(MountPointInformation));
    }
    return result;
}

int32_t SystemNative_GetFileSystemTypeNameForMountPoint(
    const char* name, char* formatNameBuffer, int32_t bufferLength, int64_t* formatType)
{
    (void)name;
    assert((formatNameBuffer != NULL) && (formatType != NULL));
    assert(bufferLength > 0);
    SafeStringCopy(formatNameBuffer, Int32ToSizeT(bufferLength), "pfs");
    *formatType = -1;
    return 0;
}
""",
        encoding="utf-8",
    )
    print("Wrote PS5 src/native/libs/System.Native/pal_mount.c")

    # Disable -Werror on PS5 cross-build so harmless platform/unused-param warnings don't abort CI
    replace_exact(
        root / "eng/native/configurecompiler.cmake",
        """  if (PRERELEASE)
    add_compile_options(-Werror)
  endif(PRERELEASE)""",
        """  if (PRERELEASE AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
    add_compile_options(-Werror)
  endif()""",
        "Disable -Werror on PS5 in configurecompiler.cmake",
    )

    # Skip building 6 unused cross-arch JITs (wasm, arm64, arm, win_x86, win_x64, unix_x64) on PS5
    replace_exact(
        root / "src/coreclr/jit/CMakeLists.txt",
        "# Enable profile guided optimization\nadd_pgo(clrjit)\n",
        '# Enable profile guided optimization\nadd_pgo(clrjit)\nif (TOOLCHAIN STREQUAL "x86_64-sie-ps5")\n  return()\nendif()\n',
        "Skip unused cross-arch JITs on PS5",
    )

    # Use pal_networkstatistics_wasm.c on PS5 (FreeBSD 11 xinpcb differs from FreeBSD 12+ and PS5 exposes no kernel TCP stats)
    replace_exact(
        root / "src/native/libs/System.Native/CMakeLists.txt",
        "        pal_networkstatistics.c\n",
        '        $<IF:$<STREQUAL:${TOOLCHAIN},x86_64-sie-ps5>,pal_networkstatistics_wasm.c,pal_networkstatistics.c>\n',
        "Use pal_networkstatistics_wasm.c on PS5",
    )

    # Use pal_crossprocessmutex_unsupported.c on PS5 (no cross-process robust mutexes in libkernel)
    replace_exact(
        root / "src/native/libs/System.Native/CMakeLists.txt",
        "if (CLR_CMAKE_TARGET_APPLE OR CLR_CMAKE_TARGET_ANDROID OR CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI OR CLR_CMAKE_TARGET_OPENBSD OR CLR_CMAKE_TARGET_HAIKU OR CLR_CMAKE_TARGET_OPENHARMONY)",
        'if (CLR_CMAKE_TARGET_APPLE OR CLR_CMAKE_TARGET_ANDROID OR CLR_CMAKE_TARGET_BROWSER OR CLR_CMAKE_TARGET_WASI OR CLR_CMAKE_TARGET_OPENBSD OR CLR_CMAKE_TARGET_HAIKU OR CLR_CMAKE_TARGET_OPENHARMONY OR TOOLCHAIN STREQUAL "x86_64-sie-ps5")',
        "Disable cross-process robust mutexes on PS5",
    )

    # Skip unneeded desktop executables, NativeAOT, and DAC/DBI targets on PS5
    cm_core = root / "src/coreclr/CMakeLists.txt"
    replace_exact(
        cm_core,
        "if(NOT CLR_CROSS_COMPONENTS_BUILD AND NOT CLR_CMAKE_TARGET_APPLE_MOBILE AND NOT CLR_CMAKE_TARGET_ARCH_WASMARCH)",
        'if(NOT CLR_CROSS_COMPONENTS_BUILD AND NOT CLR_CMAKE_TARGET_APPLE_MOBILE AND NOT CLR_CMAKE_TARGET_ARCH_WASMARCH AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")',
        "Skip singlefilehost on PS5",
    )
    replace_exact(
        cm_core,
        """if(NOT CLR_CMAKE_HOST_MACCATALYST AND NOT CLR_CMAKE_HOST_IOS AND NOT CLR_CMAKE_HOST_TVOS AND NOT CLR_CMAKE_TARGET_BROWSER AND NOT CLR_CMAKE_TARGET_WASI)
  add_subdirectory("${CLR_SRC_NATIVE_DIR}/watchdog" test-watchdog)
endif()""",
        """if(NOT CLR_CMAKE_HOST_MACCATALYST AND NOT CLR_CMAKE_HOST_IOS AND NOT CLR_CMAKE_HOST_TVOS AND NOT CLR_CMAKE_TARGET_BROWSER AND NOT CLR_CMAKE_TARGET_WASI AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
  add_subdirectory("${CLR_SRC_NATIVE_DIR}/watchdog" test-watchdog)
endif()""",
        "Skip test-watchdog on PS5",
    )
    replace_exact(
        cm_core,
        """if ((NOT CLR_CMAKE_TARGET_BROWSER AND NOT CLR_CMAKE_TARGET_WASI) OR CLR_CROSS_COMPONENTS_BUILD)
  add_subdirectory(tools/aot/jitinterface)
endif ()

if(NOT CLR_CROSS_COMPONENTS_BUILD)
  add_subdirectory(nativeaot)
endif(NOT CLR_CROSS_COMPONENTS_BUILD)""",
        """if (NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
  if ((NOT CLR_CMAKE_TARGET_BROWSER AND NOT CLR_CMAKE_TARGET_WASI) OR CLR_CROSS_COMPONENTS_BUILD)
    add_subdirectory(tools/aot/jitinterface)
  endif ()

  if(NOT CLR_CROSS_COMPONENTS_BUILD)
    add_subdirectory(nativeaot)
  endif(NOT CLR_CROSS_COMPONENTS_BUILD)
endif()""",
        "Skip NativeAOT targets on PS5",
    )
    replace_exact(
        cm_core,
        """if (CLR_CMAKE_BUILD_TOOLS)
  add_subdirectory(ilasm)
  add_subdirectory(ildasm)
endif(CLR_CMAKE_BUILD_TOOLS)""",
        """if (CLR_CMAKE_BUILD_TOOLS AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
  add_subdirectory(ilasm)
  add_subdirectory(ildasm)
endif()""",
        "Skip ilasm/ildasm on PS5",
    )
    replace_exact(
        cm_core,
        """if(NOT CLR_CMAKE_HOST_MACCATALYST AND NOT CLR_CMAKE_HOST_IOS AND NOT CLR_CMAKE_HOST_TVOS)
  add_subdirectory(tools)
  add_subdirectory(hosts)
endif(NOT CLR_CMAKE_HOST_MACCATALYST AND NOT CLR_CMAKE_HOST_IOS AND NOT CLR_CMAKE_HOST_TVOS)""",
        """if(NOT CLR_CMAKE_HOST_MACCATALYST AND NOT CLR_CMAKE_HOST_IOS AND NOT CLR_CMAKE_HOST_TVOS AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
  add_subdirectory(tools)
  add_subdirectory(hosts)
endif()""",
        "Skip tools/hosts (corerun/superpmi/crossgen) on PS5",
    )
    replace_exact(
        root / "src/coreclr/debug/CMakeLists.txt",
        """add_subdirectory(daccess)
add_subdirectory(ee)
add_subdirectory(di)
if(FEATURE_INPROC_CRASHREPORT AND NOT CLR_CROSS_COMPONENTS_BUILD)
    add_subdirectory(crashreport)
endif()
if(CLR_CMAKE_HOST_WIN32)
    add_subdirectory(createdump)
endif(CLR_CMAKE_HOST_WIN32)
if(FEATURE_SINGLE_FILE_DIAGNOSTICS)
    add_subdirectory(runtimeinfo)
endif(FEATURE_SINGLE_FILE_DIAGNOSTICS)""",
        """if(NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
    add_subdirectory(daccess)
endif()
add_subdirectory(ee)
if(NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
    add_subdirectory(di)
endif()
if(FEATURE_INPROC_CRASHREPORT AND NOT CLR_CROSS_COMPONENTS_BUILD)
    add_subdirectory(crashreport)
endif()
if(CLR_CMAKE_HOST_WIN32)
    add_subdirectory(createdump)
endif(CLR_CMAKE_HOST_WIN32)
if(FEATURE_SINGLE_FILE_DIAGNOSTICS AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
    add_subdirectory(runtimeinfo)
endif()""",
        "Skip debug/daccess, debug/di, and debug/runtimeinfo on PS5",
    )
    replace_exact(
        root / "src/coreclr/dlls/CMakeLists.txt",
        """    if (NOT CLR_CMAKE_TARGET_ARCH_WASMARCH)
        add_subdirectory(mscordbi_universal)

        # Only build the legacy DAC and DBI when not using the cDAC memory enumerator.
        if (NOT CLR_DUMP_ENUMERATOR_PATH)
            add_subdirectory(mscordbi)
            add_subdirectory(mscordac)
        endif()
    endif()
    add_subdirectory(mscoree)
endif()
if (NOT CLR_CMAKE_TARGET_ARCH_WASMARCH)
    add_subdirectory(mscorpe)
endif()""",
        """    if (NOT CLR_CMAKE_TARGET_ARCH_WASMARCH AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
        add_subdirectory(mscordbi_universal)

        # Only build the legacy DAC and DBI when not using the cDAC memory enumerator.
        if (NOT CLR_DUMP_ENUMERATOR_PATH)
            add_subdirectory(mscordbi)
            add_subdirectory(mscordac)
        endif()
    endif()
    add_subdirectory(mscoree)
endif()
if (NOT CLR_CMAKE_TARGET_ARCH_WASMARCH AND NOT TOOLCHAIN STREQUAL "x86_64-sie-ps5")
    add_subdirectory(mscorpe)
endif()""",
        "Skip DAC/DBI/mscorpe on PS5",
    )


def main() -> None:
    if len(sys.argv) != 2:
        print(f"Usage: {sys.argv[0]} <dotnet-runtime-root>", file=sys.stderr)
        sys.exit(2)
    root = pathlib.Path(sys.argv[1]).resolve()
    write_ps5_vmem(root)
    patch_execmemallocator(root)
    patch_mapping(root)
    patch_doublemapping(root)
    patch_executableallocator(root)
    patch_gcenv(root)
    patch_module(root)
    patch_signal(root)
    patch_toolchain(root)
    patch_native_libs(root)
    print("All CoreCLR PS5 patches applied cleanly!")


if __name__ == "__main__":
    main()
