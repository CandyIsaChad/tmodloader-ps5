#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PS5_VULKAN="${PS5_VULKAN_DIR:-/home/caleb/ps5-dev/PS5_Vulkan}"
SDK="$PS5_VULKAN/.deps/native/ps5-payload-sdk"
NATIVE="$PS5_VULKAN/tooling/native"
TOOL="$PS5_VULKAN/build/runtime-shim/ps5-native-tool"
WORK="$ROOT/build/probe"
APP="$ROOT/dist/PPSA99420"

mkdir -p "$WORK/obj" "$WORK/stubs" "$APP/sce_sys" "$APP/sce_module"

cc() { PS5_PAYLOAD_SDK="$SDK" sh "$PS5_VULKAN/tooling/prospero-clang18" "$@"; }

echo "==> Compiling probe sources..."
cc -std=c11 -O2 -Wall -Wextra -ffunction-sections -fdata-sections \
    -c "$ROOT/probe/ps5_probe.c" -o "$WORK/obj/ps5_probe.o"
cc -std=c++20 -O2 -Wall -Wextra -fno-exceptions -fno-rtti -ffunction-sections -fdata-sections \
    -c "$NATIVE/app_crt.cpp" -o "$WORK/obj/app_crt.o"
cc -std=c++20 -O2 -Wall -Wextra -fno-exceptions -fno-rtti -ffunction-sections -fdata-sections \
    -c "$NATIVE/app_cpp_runtime.cpp" -o "$WORK/obj/app_cpp_runtime.o"

echo "==> Building libSceMouse import stub..."
cc -std=c11 -O2 -fPIC -c "$ROOT/probe/mouse_stub.c" -o "$WORK/obj/mouse_stub.o"
"$SDK/bin/prospero-lld" --shared -soname "libSceMouse.prx" \
    -o "$WORK/stubs/libSceMouse.so" "$WORK/obj/mouse_stub.o"

BUILTINS="$($(command -v clang) --print-resource-dir)/lib/linux/libclang_rt.builtins-x86_64.a"
PLATFORM="$SDK/target/lib/libps5platform.a"

WRAP_FLAGS=(
    --wrap=pthread_create --wrap=pthread_join --wrap=pthread_detach
    --wrap=fclose --wrap=fflush
    --wrap=malloc --wrap=calloc --wrap=realloc --wrap=free
    --wrap=posix_memalign --wrap=aligned_alloc --wrap=memalign
    --wrap=malloc_usable_size --wrap=reallocf --wrap=reallocarray
    --wrap=getline --wrap=getdelim
)

echo "==> Linking PIE..."
"$SDK/bin/prospero-lld" \
    -T "$PS5_VULKAN/tooling/psbc/ps5-pie-unwind.ld" -L "$NATIVE" \
    --eh-frame-hdr "${WRAP_FLAGS[@]}" \
    --version-script "$NATIVE/app-symbols.map" --exclude-libs=ALL \
    -e _start -o "$WORK/llvm-pie.elf" \
    "$WORK/obj/app_crt.o" "$WORK/obj/app_cpp_runtime.o" "$WORK/obj/ps5_probe.o" \
    "$WORK/stubs/libSceMouse.so" \
    -L "$SDK/target/lib" \
    --start-group "$SDK/target/lib/libc++.a" "$SDK/target/lib/libc++abi.a" \
    "$SDK/target/lib/libunwind.a" "$BUILTINS" "$PLATFORM" --end-group \
    --as-needed "$SDK"/target/lib/*.so

echo "==> Converting to PS5 eboot.elf..."
"$TOOL" link --in "$WORK/llvm-pie.elf" --out "$WORK/eboot.elf" \
    --stub-dir "$SDK/target/lib" \
    --stub "$WORK/stubs/libSceMouse.so" \
    --module-sdk 0x02000009 --companion-sdk 0x08050001 \
    --file-name eboot.elf

echo "==> Signing FSELF eboot.bin..."
"$TOOL" self --sign --in "$WORK/eboot.elf" --out "$APP/eboot.bin" --magic 0x1D3D154F
cp "$ROOT/probe/param.json" "$APP/sce_sys/param.json"
cp "$PS5_VULKAN/runtime/libc.prx" "$APP/sce_module/libc.prx"

# Generate simple 512x512 icon0.png if missing
if [ ! -f "$APP/sce_sys/icon0.png" ]; then
    python3 -c '
import struct, zlib
w, h = 512, 512
raw = bytearray()
for y in range(h):
    raw.append(0)
    for x in range(w):
        # Simple terraria-style sky + grass + dirt gradient icon
        if y < 290:
            r, g, b = 70, 145, 235
        elif y < 330:
            r, g, b = 52, 175, 72
        else:
            r, g, b = 132, 86, 54
        raw.extend((r, g, b, 255))
def chunk(tag, data):
    return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xffffffff)
ihdr = struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)
png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + chunk(b"IEND", b"")
open("'"$APP"'/sce_sys/icon0.png", "wb").write(png)
'
fi

"$TOOL" self --inspect --file "$APP/eboot.bin" | head -n 20
ls -lh "$APP/eboot.bin" "$APP/sce_module/libc.prx" "$APP/sce_sys/param.json" "$APP/sce_sys/icon0.png"
