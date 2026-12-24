#!/usr/bin/env python3
"""Generate static P/Invoke module & symbol dispatch tables for PS5 CoreCLR.

Usage:
  gen_pinvoke_tables.py <out.c> <mod:archive.a[:strip_prefix]> ...
"""

import pathlib
import re
import subprocess
import sys


VALID_C_IDENT = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")


def collect_symbols(archive: pathlib.Path, strip_prefix: str) -> list[tuple[str, str]]:
    nm_bin = "llvm-nm"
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

    modules: list[tuple[str, list[tuple[str, str]]]] = []
    all_externs: set[str] = set()

    for spec in specs:
        parts = spec.split(":")
        mod_name = parts[0]
        archive = pathlib.Path(parts[1])
        strip_prefix = parts[2] if len(parts) > 2 else ""
        syms = collect_symbols(archive, strip_prefix)
        print(f"[pinvoke-gen] {mod_name}: {len(syms)} symbols from {archive.name}")
        modules.append((mod_name, syms))
        for _, c_sym in syms:
            all_externs.add(c_sym)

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
        '    { "tml_get_available_memory_mb", (void*)&tml_get_available_memory_mb },',
        '    { "tml_get_native_screen_pixels", (void*)&tml_get_native_screen_pixels },',
        '    { "tml_ps5_log", (void*)&tml_ps5_log },',
        '    { "tml_trim_native_memory", (void*)&tml_trim_native_memory },',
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
    /* Map common aliases: SDL2-2.0 -> SDL2, SDL3-0 -> SDL3 */
    if (strncasecmp(norm, "SDL2", 4) == 0) strcpy(norm, "SDL2");
    else if (strncasecmp(norm, "SDL3", 4) == 0) strcpy(norm, "SDL3");
    else if (strncasecmp(norm, "FNA3D", 5) == 0) strcpy(norm, "FNA3D");
    else if (strncasecmp(norm, "FAudio", 6) == 0) strcpy(norm, "FAudio");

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
""")

    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text("\n".join(lines), encoding="utf-8")
    print(f"[pinvoke-gen] Wrote {out_path} ({len(all_externs)} total unique symbols)")


if __name__ == "__main__":
    main()
