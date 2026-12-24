#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PS5_VULKAN="${PS5_VULKAN_DIR:-$HOME/ps5-dev/PS5_Vulkan}"
SDK="$PS5_VULKAN/.deps/native/ps5-payload-sdk"
WORK_DIR="${WORK_DIR:-$HOME/coreclr-ps5-work}"
ROOTFS="$WORK_DIR/ps5-rootfs"
RUNTIME_DIR="$WORK_DIR/runtime"
OUT_DIR="$ROOT_DIR/coreclr-ps5-x64"
ARCHIVE_PATH="$ROOT_DIR/coreclr-ps5-x64.tar.zst"

RUNTIME_COMMIT="6d574553e558082e62acb45eec182efb57f44762"
OPENSSL_VER="3.4.1"
ZLIB_VER="1.3.2"

DEPS_ONLY=0
if [ "${1:-}" = "--deps-only" ]; then
    DEPS_ONLY=1
fi

mkdir -p "$WORK_DIR" "$ROOTFS/bin" "$ROOTFS/usr/include" "$ROOTFS/usr/lib" "$ROOTFS/usr/local/include" "$ROOTFS/usr/local/lib"
mkdir -p "$OUT_DIR/native" "$OUT_DIR/include" "$OUT_DIR/managed"

echo "==> 1/5 Preparing PS5 FreeBSD-compatible cross rootfs at $ROOTFS..."
cat > "$ROOTFS/bin/freebsd-version" <<'EOF'
#!/bin/sh
echo 13.2-RELEASE
EOF
chmod +x "$ROOTFS/bin/freebsd-version"
cp -a "$SDK/target/include/." "$ROOTFS/usr/include/"
cp -a "$SDK/target/lib/." "$ROOTFS/usr/lib/"
for stublib in librt.a libm.a; do
    if [ ! -f "$ROOTFS/usr/lib/$stublib" ]; then
        printf '!<arch>\n' > "$ROOTFS/usr/lib/$stublib"
    fi
done
BUILTINS_A="$(clang --print-resource-dir)/lib/linux/libclang_rt.builtins-x86_64.a"
cp "$BUILTINS_A" "$ROOTFS/usr/lib/libclang_rt.builtins-x86_64.a"

PS5_CC="$(command -v clang)"
PS5_CXX="$(command -v clang++)"
PS5_AR="$(command -v llvm-ar)"
PS5_RANLIB="$(command -v llvm-ranlib)"
PS5_CFLAGS="-target x86_64-sie-ps5 -isysroot $SDK -isystem $SDK/target/include -fno-stack-protector -fno-plt -femulated-tls -fdenormal-fp-math=ieee -fvisibility-nodllstorageclass=default -O2 -fPIC"

echo "==> 2/5 Building static zlib $ZLIB_VER for x86_64-sie-ps5..."
if [ ! -f "$ROOTFS/usr/local/lib/libz.a" ]; then
    mkdir -p "$WORK_DIR/zlib"
    curl -fsSL "https://github.com/madler/zlib/releases/download/v${ZLIB_VER}/zlib-${ZLIB_VER}.tar.gz" | tar -xz -C "$WORK_DIR/zlib"
    cmake -S "$WORK_DIR/zlib/zlib-${ZLIB_VER}" -B "$WORK_DIR/zlib/build" -G Ninja \
        -DCMAKE_SYSTEM_NAME=FreeBSD \
        -DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY \
        -DCMAKE_C_COMPILER="$PS5_CC" \
        -DCMAKE_AR="$PS5_AR" \
        -DCMAKE_RANLIB="$PS5_RANLIB" \
        -DCMAKE_C_FLAGS="$PS5_CFLAGS" \
        -DCMAKE_INSTALL_PREFIX="$ROOTFS/usr/local" \
        -DZLIB_BUILD_TESTING=OFF \
        -DZLIB_BUILD_SHARED=OFF \
        -DZLIB_BUILD_STATIC=ON
    cmake --build "$WORK_DIR/zlib/build" -j"$(nproc)"
    cmake --install "$WORK_DIR/zlib/build"
fi

echo "==> 3/5 Building static OpenSSL $OPENSSL_VER for x86_64-sie-ps5..."
if [ ! -f "$ROOTFS/usr/local/lib/libssl.a" ]; then
    mkdir -p "$WORK_DIR/openssl"
    curl -fsSL "https://github.com/openssl/openssl/releases/download/openssl-${OPENSSL_VER}/openssl-${OPENSSL_VER}.tar.gz" | tar -xz -C "$WORK_DIR/openssl"
    (
        cd "$WORK_DIR/openssl/openssl-${OPENSSL_VER}"
        CC="$PS5_CC" AR="$PS5_AR" RANLIB="$PS5_RANLIB" \
        CFLAGS="$PS5_CFLAGS -DOPENSSL_NO_SECURE_MEMORY" \
        ./Configure BSD-x86_64 \
            no-shared no-apps no-tests no-docs no-dso no-async no-engine no-afalgeng \
            --prefix="$ROOTFS/usr/local" --openssldir="/app0/certs"
        make -j"$(nproc)" build_libs
        make install_dev
    )
fi
cp "$ROOTFS/usr/local/lib/libz.a" "$ROOTFS/usr/local/lib/libssl.a" "$ROOTFS/usr/local/lib/libcrypto.a" "$OUT_DIR/native/"

if [ "$DEPS_ONLY" = "1" ]; then
    echo "==> --deps-only complete (zlib + OpenSSL ready for caching)."
    exit 0
fi

# Inject -k 0 into ninja so any compile errors across all translation units are reported in a single pass
mkdir -p "$WORK_DIR/bin"
REAL_NINJA="$(command -v ninja)"
cat > "$WORK_DIR/bin/ninja" <<EOF
#!/bin/sh
exec "$REAL_NINJA" -k 0 "\$@"
EOF
chmod +x "$WORK_DIR/bin/ninja"
export PATH="$WORK_DIR/bin:$PATH"

echo "==> 4/5 Fetching and patching dotnet/runtime @ $RUNTIME_COMMIT..."
if [ ! -d "$RUNTIME_DIR/.git" ]; then
    mkdir -p "$RUNTIME_DIR"
    git -C "$RUNTIME_DIR" init
    git -C "$RUNTIME_DIR" remote add origin https://github.com/dotnet/runtime.git
    git -C "$RUNTIME_DIR" fetch --depth 1 origin "$RUNTIME_COMMIT"
    git -C "$RUNTIME_DIR" checkout FETCH_HEAD
fi
python3 "$ROOT_DIR/scripts/patch-coreclr-ps5.py" "$RUNTIME_DIR"

echo "==> 5/5 Building CoreCLR static + RyuJIT + native libs + managed BCL (freebsd-x64 / x86_64-sie-ps5)..."
export PATH="$SDK/bin:$PATH"
export ROOTFS_DIR="$ROOTFS"
export TOOLCHAIN="x86_64-sie-ps5"
export TARGET_BUILD_ARCH="x64"

(
    cd "$RUNTIME_DIR"
    ./build.sh clr.native+clr.corelib+libs.native+libs.sfx \
        -os freebsd -arch x64 -cross -c Release \
        --dynamiccodecompiled true \
        -cmakeargs "-DFEATURE_STATICALLY_LINKED=1" \
        -cmakeargs "-DFEATURE_PERFTRACING=0" \
        -cmakeargs "-DFEATURE_EVENT_TRACE=0" \
        -cmakeargs "-DFEATURE_INTERPRETER=0" \
        -cmakeargs "-DCLR_CMAKE_USE_SYSTEM_LIBUNWIND=1" \
        -cmakeargs "-DCLR_CMAKE_ENABLE_CODE_COVERAGE=0" \
        /p:FeatureInterpreter=false \
        /p:BuildNativeLibsStatic=true
)

echo "==> Collecting artifacts into $OUT_DIR..."
cp "$RUNTIME_DIR/src/coreclr/hosts/inc/coreclrhost.h" "$OUT_DIR/include/"

# Collect all static CoreCLR archives from obj/coreclr/freebsd.x64.Release
CORECLR_OBJ="$RUNTIME_DIR/artifacts/obj/coreclr/freebsd.x64.Release"
CORECLR_BIN="$RUNTIME_DIR/artifacts/bin/coreclr/freebsd.x64.Release"
find "$CORECLR_OBJ" "$CORECLR_BIN" -name "*.a" -type f -exec cp -n {} "$OUT_DIR/native/" \; 2>/dev/null || true

# Collect native BCL static libs
find "$RUNTIME_DIR/artifacts/bin/native" "$RUNTIME_DIR/artifacts/obj/native" \
    \( -name "libSystem.*.a" -o -name "libbrotli*.a" -o -name "libzstd*.a" \) ! -name "*.Aot.a" -type f \
    -exec cp -n {} "$OUT_DIR/native/" \; 2>/dev/null || true

# Collect managed CoreLib + BCL DLLs
while IFS= read -r dll; do
    base="$(basename "$dll")"
    if [ ! -f "$OUT_DIR/managed/$base" ]; then
        cp "$dll" "$OUT_DIR/managed/"
    fi
done < <(find "$RUNTIME_DIR/artifacts/bin/runtime" -maxdepth 3 -name "*.dll" 2>/dev/null)

if [ -f "$CORECLR_BIN/IL/System.Private.CoreLib.dll" ]; then
    cp "$CORECLR_BIN/IL/System.Private.CoreLib.dll" "$OUT_DIR/managed/System.Private.CoreLib.dll"
elif [ -f "$CORECLR_BIN/System.Private.CoreLib.dll" ]; then
    cp "$CORECLR_BIN/System.Private.CoreLib.dll" "$OUT_DIR/managed/System.Private.CoreLib.dll"
fi

ls -lh "$OUT_DIR/native/"
echo "Managed DLL count: $(find "$OUT_DIR/managed" -name '*.dll' | wc -l)"
tar --zstd -C "$ROOT_DIR" -cf "$ARCHIVE_PATH" coreclr-ps5-x64
ls -lh "$ARCHIVE_PATH"
