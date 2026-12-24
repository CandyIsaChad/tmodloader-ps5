#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PS5_VULKAN="${PS5_VULKAN_DIR:-/home/caleb/ps5-dev/PS5_Vulkan}"
SDK="$PS5_VULKAN/.deps/native/ps5-payload-sdk"
RADV_DIR="$PS5_VULKAN/.deps/native/radv-release"
RADV_ARCHIVE="$RADV_DIR/lib/libvulkan_radeon.ps5.a"
NATIVE="$PS5_VULKAN/tooling/native"
TOOL="$PS5_VULKAN/build/runtime-shim/ps5-native-tool"

DEPS_DIR="$ROOT/.deps/deps-ps5-x64"
CLR_DIR="$ROOT/.deps/coreclr-ps5-x64"
WORK="$ROOT/build/app"
APP="$ROOT/dist/PPSA99420"

mkdir -p "$ROOT/.deps" "$WORK/obj" "$WORK/stubs" "$WORK/gen" "$APP/sce_sys" "$APP/sce_module" "$APP/dotnet" "$APP/certs"

# Download prebuilt CI archives if missing
if [ ! -d "$DEPS_DIR/lib" ]; then
    echo "==> Downloading deps-ps5-x64 from GitHub Release..."
    gh release download deps-ps5-x64 --repo CandyIsaChad/tmodloader-ps5 --pattern deps-ps5-x64.tar.zst --dir "$ROOT/.deps" --clobber
    tar --zstd -C "$ROOT/.deps" -xf "$ROOT/.deps/deps-ps5-x64.tar.zst"
fi
if [ ! -d "$CLR_DIR/native" ]; then
    echo "==> Downloading coreclr-ps5-x64 from GitHub Release..."
    gh release download coreclr-ps5-x64 --repo CandyIsaChad/tmodloader-ps5 --pattern coreclr-ps5-x64.tar.zst --dir "$ROOT/.deps" --clobber
    tar --zstd -C "$ROOT/.deps" -xf "$ROOT/.deps/coreclr-ps5-x64.tar.zst"
fi

cc() { PS5_PAYLOAD_SDK="$SDK" sh "$PS5_VULKAN/tooling/prospero-clang18" "$@"; }

echo "==> 1/6 Generating static P/Invoke dispatch tables..."
PINVOKE_SPECS=(
    "SDL3:$DEPS_DIR/lib/libSDL3.a"
    "SDL2:$DEPS_DIR/lib/libSDL2_compat_ps5.a:sdl2_"
    "FNA3D:$DEPS_DIR/lib/libFNA3D.a"
    "FAudio:$DEPS_DIR/lib/libFAudio.a"
)
for nat in libSystem.Native.a libSystem.IO.Compression.Native.a libSystem.Security.Cryptography.Native.OpenSsl.a libSystem.Globalization.Native.a; do
    if [ -f "$CLR_DIR/native/$nat" ]; then
        mod="${nat%.a}"
        PINVOKE_SPECS+=("${mod}:$CLR_DIR/native/$nat")
    fi
done
for brotli in "$CLR_DIR/native"/libbrotli*.a; do
    if [ -f "$brotli" ]; then
        PINVOKE_SPECS+=("libSystem.IO.Compression.Native:$brotli")
    fi
done
python3 "$ROOT/scripts/gen_pinvoke_tables.py" "$WORK/gen/ps5_pinvoke_tables.c" "${PINVOKE_SPECS[@]}"

echo "==> 2/6 Compiling PS5 host sources & CRT..."
cc -std=c11 -O2 -Wall -Wextra -ffunction-sections -fdata-sections \
    -I"$CLR_DIR/include" -I"$DEPS_DIR/include" \
    -c "$ROOT/src/main.c" -o "$WORK/obj/main.o"
cc -std=c11 -O2 -Wall -Wextra -ffunction-sections -fdata-sections \
    -c "$ROOT/src/ps5_compat_shims.c" -o "$WORK/obj/ps5_compat_shims.o"
cc -std=c11 -O2 -ffunction-sections -fdata-sections \
    -c "$WORK/gen/ps5_pinvoke_tables.c" -o "$WORK/obj/ps5_pinvoke_tables.o"
cc -std=c++20 -O2 -Wall -Wextra -fno-exceptions -fno-rtti -ffunction-sections -fdata-sections \
    -c "$NATIVE/app_crt.cpp" -o "$WORK/obj/app_crt.o"
cc -std=c++20 -O2 -Wall -Wextra -fno-exceptions -fno-rtti -ffunction-sections -fdata-sections \
    -c "$NATIVE/app_cpp_runtime.cpp" -o "$WORK/obj/app_cpp_runtime.o"

echo "==> 3/6 Building PS5 system import stubs (AGC + Mouse)..."
stub() {
    local library=$1 source=$2
    cc -std=c11 -O2 -fPIC -c "$source" -o "$WORK/obj/${library}_stub.o"
    "$SDK/bin/prospero-lld" --shared -soname "${library}.prx" \
        -o "$WORK/stubs/${library}.so" "$WORK/obj/${library}_stub.o"
}
stub libSceAgc "$PS5_VULKAN/vendor/ps5/sdk/stubs/agc_canary_link_stub.c"
stub libSceAgcDriver "$PS5_VULKAN/vendor/ps5/sdk/stubs/agc_driver_canary_link_stub.c"
stub libSceMouse "$ROOT/probe/mouse_stub.c"

echo "==> 4/6 Linking full native tModLoader PS5 PIE (CoreCLR + RyuJIT + RADV + SDL3 + FNA3D + FAudio)..."
source "$PS5_VULKAN/tools/radv-link.sh"
radv_link_recipe "$PS5_VULKAN" "$SDK" "$RADV_ARCHIVE" || exit 2

CLR_ARCHIVES=()
while IFS= read -r a; do
    base="$(basename "$a")"
    case "$base" in
        *_dac.a|*-dbi.a|*_ppdb.a|*nohost*.a|*_mergeable.a|libclrgc*.a|libz.a|libzlib*.a|libclrjit.a)
            continue
            ;;
    esac
    CLR_ARCHIVES+=("$a")
done < <(find "$CLR_DIR/native" -maxdepth 1 -name '*.a' | sort)

cat > "$WORK/gen/ps5-hide-exports.map" <<'EOF'
{
    local: *;
};
EOF

"$SDK/bin/prospero-lld" \
    "${radv_linker_script[@]}" --eh-frame-hdr -z nodynamic-undefined-weak "${radv_link_flags[@]}" \
    --version-script "$WORK/gen/ps5-hide-exports.map" --exclude-libs=ALL \
    -e _start -o "$WORK/llvm-pie.elf" \
    "$WORK/obj/app_crt.o" "$WORK/obj/app_cpp_runtime.o" \
    "$WORK/obj/main.o" "$WORK/obj/ps5_compat_shims.o" "$WORK/obj/ps5_pinvoke_tables.o" \
    "$WORK/stubs/libSceAgc.so" "$WORK/stubs/libSceAgcDriver.so" "$WORK/stubs/libSceMouse.so" \
    --start-group \
        "${CLR_ARCHIVES[@]}" \
        "$DEPS_DIR/lib/libFNA3D.a" \
        "$DEPS_DIR/lib/libmojoshader.a" \
        "$DEPS_DIR/lib/libFAudio.a" \
        "$DEPS_DIR/lib/libSDL2_compat_ps5.a" \
        "$DEPS_DIR/lib/libSDL3.a" \
    --end-group \
    "${radv_link_inputs[@]}" \
    --as-needed "$SDK"/target/lib/*.so

echo "==> 5/6 Converting & signing FSELF eboot.bin..."
"$TOOL" link --in "$WORK/llvm-pie.elf" --out "$WORK/eboot.elf" \
    --stub-dir "$SDK/target/lib" \
    --stub "$WORK/stubs/libSceAgc.so" \
    --stub "$WORK/stubs/libSceAgcDriver.so" \
    --stub "$WORK/stubs/libSceMouse.so" \
    --module-sdk 0x02000009 --companion-sdk 0x08050001 \
    --file-name eboot.elf

"$TOOL" self --sign --in "$WORK/eboot.elf" --out "$APP/eboot.bin" --magic 0x1D3D154F
cp "$ROOT/probe/param.json" "$APP/sce_sys/param.json"
cp "$PS5_VULKAN/runtime/libc.prx" "$APP/sce_module/libc.prx"

echo "==> 6/6 Staging managed .NET BCL + ManagedPs5Host + CA certs..."
cp -a "$CLR_DIR/managed/." "$APP/dotnet/"
if [ -f /etc/ssl/certs/ca-certificates.crt ]; then
    cp /etc/ssl/certs/ca-certificates.crt "$APP/certs/ca-bundle.crt"
fi

DOTNET_BIN="${DOTNET_BIN:-$(command -v dotnet || true)}"
if [ -x "$HOME/.dotnet/dotnet" ]; then
    DOTNET_BIN="$HOME/.dotnet/dotnet"
fi
if [ -n "$DOTNET_BIN" ] && "$DOTNET_BIN" --list-sdks 2>/dev/null | grep -q .; then
    "$DOTNET_BIN" publish "$ROOT/managed/ManagedPs5Host/ManagedPs5Host.csproj" -c Release -o "$WORK/managed-out"
    cp "$WORK/managed-out/"*.dll "$APP/dotnet/"
fi

"$TOOL" self --inspect --file "$APP/eboot.bin" | head -n 15
ls -lh "$APP/eboot.bin"
echo "Staged $(find "$APP/dotnet" -name '*.dll' | wc -l) managed DLLs in $APP/dotnet"
