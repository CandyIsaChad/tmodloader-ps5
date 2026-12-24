#!/usr/bin/env python3
"""Generate static P/Invoke module & symbol dispatch tables for PS5 CoreCLR.

Usage:
  gen_pinvoke_tables.py <out.c> <mod:archive.a[:strip_prefix]> ...
"""

import pathlib
import re
import shutil
import subprocess
import sys


VALID_C_IDENT = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")


def collect_symbols(archive: pathlib.Path, strip_prefix: str) -> list[tuple[str, str]]:
    nm_bin = shutil.which("llvm-nm") or shutil.which("llvm-nm-21") or shutil.which("nm") or "nm"
    out = subprocess.check_output([nm_bin, "--defined-only", "-g", str(archive)], text=True)
    pairs: dict[str, str] = {}
    for line in out.splitlines():
        parts = line.split()
        if len(parts) < 3:
            continue
        sym_type, sym_name = parts[1], parts[2]
        if sym_type not in ("T", "W"):
            continue
        if not VALID_C_IDENT.match(sym_name):
            continue
        # Skip C++ mangled symbols & internal compiler helpers
        if sym_name.startswith("_Z") or sym_name.startswith("__"):
            continue
        if strip_prefix:
            if not sym_name.startswith(strip_prefix):
                continue
            lookup_name = sym_name[len(strip_prefix):]
        else:
            lookup_name = sym_name
        pairs[lookup_name] = sym_name
    return sorted(pairs.items(), key=lambda kv: kv[0])


def main() -> None:
    if len(sys.argv) < 3:
        print(f"Usage: {sys.argv[0]} <out.c> <mod:archive.a[:strip_prefix]> ...", file=sys.stderr)
        sys.exit(2)

    out_path = pathlib.Path(sys.argv[1])
    specs = sys.argv[2:]

    modules_map: dict[str, dict[str, str]] = {}
    all_externs: set[str] = set()

    for spec in specs:
        parts = spec.split(":")
        mod_name = parts[0]
        archive = pathlib.Path(parts[1])
        strip_prefix = parts[2] if len(parts) > 2 else ""
        syms = collect_symbols(archive, strip_prefix)
        print(f"[pinvoke-gen] {mod_name}: +{len(syms)} symbols from {archive.name}")
        bucket = modules_map.setdefault(mod_name, {})
        for lookup_name, c_sym in syms:
            bucket[lookup_name] = c_sym
            all_externs.add(c_sym)

    modules: list[tuple[str, list[tuple[str, str]]]] = [
        (m, sorted(d.items(), key=lambda kv: kv[0])) for m, d in modules_map.items()
    ]

    lines: list[str] = [
        "/* Auto-generated static P/Invoke registry for PS5 CoreCLR (no dlopen). */",
        "#include <stddef.h>",
        "#include <stdint.h>",
        "#include <stdlib.h>",
        "#include <string.h>",
        "#include <strings.h>",
        "",
        "/* Host bridge exports */",
        "extern void tml_ps5_log(const char *msg);",
        "extern void tml_get_native_screen_pixels(int *w, int *h, float *scale);",
        "extern int  tml_get_available_memory_mb(void);",
        "extern int  tml_trim_native_memory(void);",
        "extern void ps5_bc3_set_static_scope(int delta);",
        "extern int  tml_ui_open(void);",
        "extern void tml_ui_close(void);",
        "extern void tml_ui_set_state(const char *s, const char *t, const char *m, const char *a, float p, int f);",
        "extern void tml_ui_set_qr(const uint8_t *modules, int size);",
        "extern void tml_ui_push_log(const char *line);",
        "extern int  tml_ui_poll_action(char *out_buf, int buf_sz);",
        "extern void *tml_ps5_alloc_rwx(size_t size);",
        "extern void *tml_ps5_alloc_rwx_in_range(uintptr_t low, uintptr_t high, size_t size);",
        "extern void tml_ps5_free_rwx(void *addr, size_t size);",
        "extern uint8_t tml_ps5_patch_data(void *target, const void *data, size_t len, uint8_t is_exec, void *backup);",
        "extern size_t tml_ps5_readable_size(void *start, size_t guess);",
        "extern void *ps5_pinvoke_mmap(void *addr, size_t len, int prot, int flags, int fd, int64_t off);",
        "extern int  ps5_pinvoke_mprotect(void *addr, size_t len, int prot);",
        "extern int  ps5_pinvoke_munmap(void *addr, size_t len);",
        "extern int  ps5_pinvoke_getpagesize(void);",
        "extern long ps5_pinvoke_sysconf(int name);",
        "extern void *ps5_pinvoke_dlopen(const char *path, int flags);",
        "extern void *pal_ps5_lookup_static_symbol(void *mod, const char *sym);",
        "extern int  ps5_pinvoke_dlclose(void *h);",
        "extern int  getpid(void);",
        "extern char *getenv(const char *name);",
        "extern int  setenv(const char *name, const char *val, int overwrite);",
        "extern int  unsetenv(const char *name);",
        "",
    ]

    for sym in sorted(all_externs):
        lines.append(f"extern void {sym}(void);")

    lines.extend([
        "",
        "typedef struct SymEntry { const char *name; void *addr; } SymEntry;",
        "typedef struct ModEntry { const char *name; const SymEntry *syms; size_t count; } ModEntry;",
        "",
        "static const SymEntry kHostSyms[] = {",
        '    { "ps5_bc3_set_static_scope", (void*)&ps5_bc3_set_static_scope },',
        '    { "tml_get_available_memory_mb", (void*)&tml_get_available_memory_mb },',
        '    { "tml_get_native_screen_pixels", (void*)&tml_get_native_screen_pixels },',
        '    { "tml_ps5_alloc_rwx", (void*)&tml_ps5_alloc_rwx },',
        '    { "tml_ps5_alloc_rwx_in_range", (void*)&tml_ps5_alloc_rwx_in_range },',
        '    { "tml_ps5_free_rwx", (void*)&tml_ps5_free_rwx },',
        '    { "tml_ps5_log", (void*)&tml_ps5_log },',
        '    { "tml_ps5_patch_data", (void*)&tml_ps5_patch_data },',
        '    { "tml_ps5_readable_size", (void*)&tml_ps5_readable_size },',
        '    { "tml_trim_native_memory", (void*)&tml_trim_native_memory },',
        '    { "tml_ui_close", (void*)&tml_ui_close },',
        '    { "tml_ui_open", (void*)&tml_ui_open },',
        '    { "tml_ui_poll_action", (void*)&tml_ui_poll_action },',
        '    { "tml_ui_push_log", (void*)&tml_ui_push_log },',
        '    { "tml_ui_set_qr", (void*)&tml_ui_set_qr },',
        '    { "tml_ui_set_state", (void*)&tml_ui_set_state },',
        "};",
        "",
        "static const SymEntry kLibcSyms[] = {",
        '    { "dlclose", (void*)&ps5_pinvoke_dlclose },',
        '    { "dlopen", (void*)&ps5_pinvoke_dlopen },',
        '    { "dlsym", (void*)&pal_ps5_lookup_static_symbol },',
        '    { "getenv", (void*)&getenv },',
        '    { "getpagesize", (void*)&ps5_pinvoke_getpagesize },',
        '    { "getpid", (void*)&getpid },',
        '    { "mmap", (void*)&ps5_pinvoke_mmap },',
        '    { "mprotect", (void*)&ps5_pinvoke_mprotect },',
        '    { "munmap", (void*)&ps5_pinvoke_munmap },',
        '    { "setenv", (void*)&setenv },',
        '    { "sysconf", (void*)&ps5_pinvoke_sysconf },',
        '    { "unsetenv", (void*)&unsetenv },',
        "};",
        "",
    ])

    for idx, (mod_name, syms) in enumerate(modules):
        lines.append(f"static const SymEntry kModSyms_{idx}[] = {{")
        for lookup_name, c_sym in syms:
            lines.append(f'    {{ "{lookup_name}", (void*)&{c_sym} }},')
        if not syms:
            lines.append('    { "", NULL },')
        lines.append("};")
        lines.append("")

    lines.append("static const ModEntry kModules[] = {")
    lines.append('    { "__Internal", kHostSyms, sizeof(kHostSyms)/sizeof(kHostSyms[0]) },')
    lines.append('    { "c", kLibcSyms, sizeof(kLibcSyms)/sizeof(kLibcSyms[0]) },')
    lines.append('    { "dl", kLibcSyms, sizeof(kLibcSyms)/sizeof(kLibcSyms[0]) },')
    for idx, (mod_name, syms) in enumerate(modules):
        lines.append(f'    {{ "{mod_name}", kModSyms_{idx}, {len(syms)} }},')
    lines.append("};")
    lines.append("")

    lines.append(r"""
#define PS5_STATIC_MOD_TAG ((uintptr_t)0x5053350000000000ULL)
#define PS5_SELF_MOD_HANDLE ((void*)(PS5_STATIC_MOD_TAG | 0xFFFFu))

static void normalize_mod_name(const char *raw, char *out, size_t out_sz) {
    if (!raw) { out[0] = '\0'; return; }
    const char *slash = strrchr(raw, '/');
    const char *base = slash ? slash + 1 : raw;
    if (strncmp(base, "lib", 3) == 0) base += 3;
    size_t len = strlen(base);
    if (len >= out_sz) len = out_sz - 1;
    memcpy(out, base, len);
    out[len] = '\0';
    /* Strip .so, .so.X, .dylib, .dll */
    char *dot = strstr(out, ".so");
    if (dot) *dot = '\0';
    dot = strstr(out, ".dylib");
    if (dot) *dot = '\0';
    dot = strstr(out, ".dll");
    if (dot) *dot = '\0';
}

static int cmp_sym(const void *key, const void *elem) {
    return strcmp((const char *)key, ((const SymEntry *)elem)->name);
}

static void *search_table(const SymEntry *syms, size_t count, const char *name) {
    if (!syms || count == 0 || !name) return NULL;
    const SymEntry *hit = (const SymEntry *)bsearch(name, syms, count, sizeof(SymEntry), cmp_sym);
    return hit ? hit->addr : NULL;
}

void *pal_ps5_lookup_static_module(const char *name) {
    if (!name || !name[0]) {
        return PS5_SELF_MOD_HANDLE;
    }
    char norm[128];
    normalize_mod_name(name, norm, sizeof(norm));
    if (strcasecmp(norm, "eboot") == 0 || strcasecmp(norm, "__Internal") == 0 ||
        strcasecmp(norm, "coreclr") == 0) {
        return PS5_SELF_MOD_HANDLE;
    }
    /* Map common versioned aliases (SDL2-2.0 -> SDL2, SDL3-0 -> SDL3) without
     * hijacking extension libraries like SDL3_shadercross or SDL2_image. */
    if (strncasecmp(norm, "SDL2", 4) == 0 && (norm[4] == '\0' || norm[4] == '-' || norm[4] == '.')) strcpy(norm, "SDL2");
    else if (strncasecmp(norm, "SDL3", 4) == 0 && (norm[4] == '\0' || norm[4] == '-' || norm[4] == '.')) strcpy(norm, "SDL3");
    else if (strncasecmp(norm, "FNA3D", 5) == 0 && (norm[5] == '\0' || norm[5] == '-' || norm[5] == '.')) strcpy(norm, "FNA3D");
    else if (strncasecmp(norm, "FAudio", 6) == 0 && (norm[6] == '\0' || norm[6] == '-' || norm[6] == '.')) strcpy(norm, "FAudio");

    size_t nmods = sizeof(kModules) / sizeof(kModules[0]);
    for (size_t i = 0; i < nmods; i++) {
        char mnorm[128];
        normalize_mod_name(kModules[i].name, mnorm, sizeof(mnorm));
        if (strcasecmp(norm, mnorm) == 0 || strcasecmp(norm, kModules[i].name) == 0) {
            return (void *)(PS5_STATIC_MOD_TAG | (uintptr_t)(i + 1));
        }
    }
    return NULL;
}

void *pal_ps5_lookup_static_symbol(void *mod, const char *sym) {
    if (!mod || !sym || !sym[0]) return NULL;
    uintptr_t u = (uintptr_t)mod;
    if ((u & 0xFFFFFFFF00000000ULL) != PS5_STATIC_MOD_TAG) {
        return NULL;
    }
    uint32_t idx = (uint32_t)(u & 0xFFFFu);
    size_t nmods = sizeof(kModules) / sizeof(kModules[0]);
    if (idx == 0xFFFFu) {
        /* Self / global search across all static tables */
        for (size_t i = 0; i < nmods; i++) {
            void *p = search_table(kModules[i].syms, kModules[i].count, sym);
            if (p) return p;
        }
        return NULL;
    }
    if (idx >= 1 && idx <= nmods) {
        void *p = search_table(kModules[idx - 1].syms, kModules[idx - 1].count, sym);
        if (p) return p;
    }
    return NULL;
}

/* Intercept sdl2-compat's incomplete static SDL3 table via -Wl,--wrap=ps5_static_lookup_sdl3 */
void *__wrap_ps5_static_lookup_sdl3(const char *name) {
    if (!name || !name[0]) return NULL;
    size_t nmods = sizeof(kModules) / sizeof(kModules[0]);
    for (size_t i = 0; i < nmods; i++) {
        if (strcmp(kModules[i].name, "SDL3") == 0) {
            return search_table(kModules[i].syms, kModules[i].count, name);
        }
    }
    return NULL;
}
""")

    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text("\n".join(lines), encoding="utf-8")
    print(f"[pinvoke-gen] Wrote {out_path} ({len(all_externs)} total unique symbols)")


if __name__ == "__main__":
    main()
