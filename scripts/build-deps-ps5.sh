#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PS5_VULKAN="${PS5_VULKAN_DIR:-$HOME/ps5-dev/PS5_Vulkan}"
SDK="$PS5_VULKAN/.deps/native/ps5-payload-sdk"
RADV_INC="$PS5_VULKAN/.deps/native/radv-release/include"
WORK_DIR="${WORK_DIR:-$HOME/deps-ps5-work}"
SRC_DIR="$WORK_DIR/src"
BUILD_DIR="$WORK_DIR/build"
INSTALL_DIR="$ROOT_DIR/deps-ps5-x64"
ARCHIVE_PATH="$ROOT_DIR/deps-ps5-x64.tar.zst"

SDL3_TAG="release-3.4.22"
SDL2_COMPAT_TAG="release-2.32.74"
FNA3D_COMMIT="05bf025e5bec5cc9aa8eeee5298c37c8cb10ac7d"
FAUDIO_TAG="26.12"

rm -rf "$INSTALL_DIR" "$ARCHIVE_PATH"
mkdir -p "$SRC_DIR" "$BUILD_DIR" "$INSTALL_DIR/include" "$INSTALL_DIR/lib"

PS5_CC="$(command -v clang)"
PS5_CXX="$(command -v clang++)"
PS5_AR="$(command -v llvm-ar)"
PS5_RANLIB="$(command -v llvm-ranlib)"
PS5_OBJCOPY="$(command -v llvm-objcopy)"

PS5_COMMON_FLAGS="-target x86_64-sie-ps5 -isysroot $SDK -isystem $SDK/target/include -I$RADV_INC -fno-stack-protector -fno-plt -femulated-tls -fdenormal-fp-math=ieee -fvisibility-nodllstorageclass=default -O2 -fPIC"
PS5_CXXFLAGS="$PS5_COMMON_FLAGS -isystem $SDK/target/include/c++/v1"

TOOLCHAIN_FILE="$WORK_DIR/ps5-toolchain.cmake"
cat > "$TOOLCHAIN_FILE" <<EOF
set(CMAKE_SYSTEM_NAME FreeBSD)
set(CMAKE_SYSTEM_PROCESSOR x86_64)
set(CMAKE_TRY_COMPILE_TARGET_TYPE STATIC_LIBRARY)
set(CMAKE_C_COMPILER "$PS5_CC")
set(CMAKE_CXX_COMPILER "$PS5_CXX")
set(CMAKE_AR "$PS5_AR")
set(CMAKE_RANLIB "$PS5_RANLIB")
set(CMAKE_C_FLAGS_INIT "$PS5_COMMON_FLAGS")
set(CMAKE_CXX_FLAGS_INIT "$PS5_CXXFLAGS")
set(CMAKE_FIND_ROOT_PATH "$SDK/target" "$INSTALL_DIR")
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
EOF

echo "==> 1/4 Building SDL3 ($SDL3_TAG) static library for PS5 (RADV Vulkan + USB KBM + DualSense + AudioOut)..."
if [ ! -d "$SRC_DIR/SDL" ]; then
    git clone --depth 1 --branch "$SDL3_TAG" https://github.com/libsdl-org/SDL.git "$SRC_DIR/SDL"
fi

mkdir -p "$SRC_DIR/SDL/src/video/ps5" "$SRC_DIR/SDL/src/audio/ps5" "$SRC_DIR/SDL/src/joystick/ps5"
cp "$ROOT_DIR/sdl3-ps5/SDL_ps5video.c" "$SRC_DIR/SDL/src/video/ps5/"
cp "$ROOT_DIR/sdl3-ps5/SDL_ps5audio.c" "$SRC_DIR/SDL/src/audio/ps5/"
cp "$ROOT_DIR/sdl3-ps5/SDL_ps5joystick.c" "$SRC_DIR/SDL/src/joystick/ps5/"

python3 - "$SRC_DIR/SDL" << 'PYEOF'
import pathlib, sys
root = pathlib.Path(sys.argv[1])

def patch(rel, old, new):
    p = root / rel
    t = p.read_text()
    if new in t:
        return
    assert old in t, f"Anchor missing in {rel}"
    p.write_text(t.replace(old, new, 1))
    print(f"Patched SDL/{rel}")

patch("src/video/SDL_sysvideo.h",
      "extern VideoBootStrap DUMMY_bootstrap;",
      "extern VideoBootStrap PS5_bootstrap;\nextern VideoBootStrap DUMMY_bootstrap;")
patch("src/video/SDL_video.c",
      "#ifdef SDL_VIDEO_DRIVER_DUMMY",
      "#ifdef SDL_VIDEO_DRIVER_PS5\n    &PS5_bootstrap,\n#endif\n#ifdef SDL_VIDEO_DRIVER_DUMMY")
patch("src/audio/SDL_sysaudio.h",
      "extern AudioBootStrap DUMMYAUDIO_bootstrap;",
      "extern AudioBootStrap PS5AUDIO_bootstrap;\nextern AudioBootStrap DUMMYAUDIO_bootstrap;")
patch("src/audio/SDL_audio.c",
      "#ifdef SDL_AUDIO_DRIVER_DUMMY",
      "#ifdef SDL_AUDIO_DRIVER_PS5\n    &PS5AUDIO_bootstrap,\n#endif\n#ifdef SDL_AUDIO_DRIVER_DUMMY")
patch("src/joystick/SDL_sysjoystick.h",
      "extern SDL_JoystickDriver SDL_DUMMY_JoystickDriver;",
      "extern SDL_JoystickDriver SDL_PS5_JoystickDriver;\nextern SDL_JoystickDriver SDL_DUMMY_JoystickDriver;")
patch("src/joystick/SDL_joystick.c",
      "#if defined(SDL_JOYSTICK_DUMMY) || defined(SDL_JOYSTICK_DISABLED)",
      "#ifdef SDL_JOYSTICK_PS5\n    &SDL_PS5_JoystickDriver,\n#endif\n#if defined(SDL_JOYSTICK_DUMMY) || defined(SDL_JOYSTICK_DISABLED)")
patch("src/gpu/vulkan/SDL_gpu_vulkan.c",
      "if (!isConformant) {\n        return 0;\n    }",
      "#ifndef __PROSPERO__\n    if (!isConformant) {\n        return 0;\n    }\n#endif")
patch("CMakeLists.txt",
      '"${SDL3_SOURCE_DIR}/src/video/dummy/*.c"',
      '"${SDL3_SOURCE_DIR}/src/video/dummy/*.c"\n      "${SDL3_SOURCE_DIR}/src/video/ps5/SDL_ps5video.c"\n      "${SDL3_SOURCE_DIR}/src/audio/ps5/SDL_ps5audio.c"\n      "${SDL3_SOURCE_DIR}/src/joystick/ps5/SDL_ps5joystick.c"')
# Disable FreeBSD usbhid/libusbhid joystick backend on PS5 (we use SDL_JOYSTICK_PS5)
cm_path = root / "CMakeLists.txt"
cm_txt = cm_path.read_text()
cm_txt = cm_txt.replace("set(SDL_JOYSTICK_USBHID 1)", "set(SDL_JOYSTICK_USBHID 0)")
cm_path.write_text(cm_txt)
PYEOF

cmake -S "$SRC_DIR/SDL" -B "$BUILD_DIR/SDL" -G Ninja \
    -DCMAKE_TOOLCHAIN_FILE="$TOOLCHAIN_FILE" \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_INSTALL_PREFIX="$INSTALL_DIR" \
    -DCMAKE_C_FLAGS="$PS5_COMMON_FLAGS -DSDL_VIDEO_DRIVER_PS5=1 -DSDL_AUDIO_DRIVER_PS5=1 -DSDL_JOYSTICK_PS5=1" \
    -DSDL_UNIX_CONSOLE_BUILD=ON \
    -DSDL_SHARED=OFF \
    -DSDL_STATIC=ON \
    -DSDL_VULKAN=ON \
    -DSDL_GPU=ON \
    -DSDL_X11=OFF \
    -DSDL_WAYLAND=OFF \
    -DSDL_KMSDRM=OFF \
    -DSDL_OPENGL=OFF \
    -DSDL_OPENGLES=OFF \
    -DSDL_DBUS=OFF \
    -DSDL_IBUS=OFF \
    -DSDL_ALSA=OFF \
    -DSDL_PULSEAUDIO=OFF \
    -DSDL_PIPEWIRE=OFF \
    -DSDL_SNDIO=OFF \
    -DSDL_OSS=OFF \
    -DSDL_JACK=OFF \
    -DSDL_HIDAPI=OFF \
    -DSDL_LIBUDEV=OFF \
    -DSDL_CAMERA=OFF \
    -DSDL_TRAY=OFF \
    -DSDL_DIALOG=OFF \
    -DSDL_TESTS=OFF \
    -DSDL_TEST_LIBRARY=OFF \
    -DSDL_EXAMPLES=OFF

cmake --build "$BUILD_DIR/SDL" -j"$(nproc)"
cmake --install "$BUILD_DIR/SDL"

echo "==> 2/4 Building static sdl2-compat ($SDL2_COMPAT_TAG) directly bound to static SDL3..."
if [ ! -d "$SRC_DIR/sdl2-compat" ]; then
    git clone --depth 1 --branch "$SDL2_COMPAT_TAG" https://github.com/libsdl-org/sdl2-compat.git "$SRC_DIR/sdl2-compat"
fi

# Patch sdl2-compat so LookupSDL3Sym uses a static dispatch table compiled against libSDL3.a (no dlopen!),
# and build it as a static archive whose exported SDL_* symbols are prefixed with sdl2_ (no clash with libSDL3.a).
python3 - "$SRC_DIR/sdl2-compat" << 'PYEOF'
import pathlib, re, sys
root = pathlib.Path(sys.argv[1])
syms_h = (root / "src/sdl3_syms.h").read_text()

# Collect all SDL3 function names declared via SDL3_SYM / SDL3_SYM_PASSTHROUGH / SDL3_SYM_VARARGS
sym_names = sorted(set(re.findall(r"SDL3_SYM(?:_PASSTHROUGH|_VARARGS|_RENAMED)?\s*\([^,]+,\s*(?:[^,]+,\s*)?([A-Za-z0-9_]+)\s*,", syms_h)))
# Better: parse line by line matching SDL3_SYM* macros cleanly
found = set()
for line in syms_h.splitlines():
    m = re.match(r"^\s*SDL3_SYM\s*\([^,]+,\s*([A-Za-z0-9_]+)\s*,", line)
    if m: found.add(m.group(1)); continue
    m = re.match(r"^\s*SDL3_SYM_PASSTHROUGH\s*\([^,]+,\s*([A-Za-z0-9_]+)\s*,", line)
    if m: found.add(m.group(1)); continue
    m = re.match(r"^\s*SDL3_SYM_VARARGS\s*\([^,]+,\s*([A-Za-z0-9_]+)\s*,", line)
    if m: found.add(m.group(1)); continue
    m = re.match(r"^\s*SDL3_SYM_RENAMED\s*\([^,]+,\s*[A-Za-z0-9_]+\s*,\s*([A-Za-z0-9_]+)\s*,", line)
    if m: found.add(m.group(1)); continue

found.add("GetVersion")
table_lines = [
    "/* Auto-generated static SDL3 symbol lookup for PS5 (no dlopen) */",
    "#include <stddef.h>",
    "#include <string.h>",
]
for fn in sorted(found):
    table_lines.append(f"extern void SDL_{fn}(void);")
table_lines.append("void *ps5_static_lookup_sdl3(const char *name) {")
table_lines.append("    static const struct { const char *n; void *p; } tbl[] = {")
for fn in sorted(found):
    table_lines.append(f'        {{ "SDL_{fn}", (void*)&SDL_{fn} }},')
table_lines.append("    };")
table_lines.append("    for (size_t i = 0; i < sizeof(tbl)/sizeof(tbl[0]); i++) {")
table_lines.append("        if (strcmp(tbl[i].n, name) == 0) return tbl[i].p;")
table_lines.append("    }")
table_lines.append("    return NULL;")
table_lines.append("}")
(root / "src/ps5_sdl3_static_table.c").write_text("\n".join(table_lines) + "\n")
print(f"Generated ps5_sdl3_static_table.c with {len(found)} SDL3 symbols")

compat_c = root / "src/sdl2_compat.c"
txt = compat_c.read_text()
if "ps5_static_lookup_sdl3" not in txt:
    anchor = "#if defined(_WIN32)"
    inject = """#if defined(__PROSPERO__)
    extern void *ps5_static_lookup_sdl3(const char *name);
    static void *Loaded_SDL3 = NULL;
    #define DIRSEP "/"
    #define LoadSDL3Library() ((Loaded_SDL3 = (void*)1) != NULL)
    #define LookupSDL3Sym(sym) ps5_static_lookup_sdl3(sym)
    #define CloseSDL3Library() do { Loaded_SDL3 = NULL; } while (0)
#elif defined(_WIN32)"""
    assert anchor in txt
    txt = txt.replace(anchor, inject, 1)
    # Avoid OpenGL header include when building without OpenGL
    old_gl = "#include <SDL3/SDL_opengl.h>\n#include <SDL3/SDL_opengl_glext.h>"
    new_gl = """#ifdef __PROSPERO__
#ifndef GLAPIENTRY
#define GLAPIENTRY
#endif
typedef unsigned int GLenum;
typedef unsigned int GLuint;
#define GL_TEXTURE0 0x84C0
#define GL_TEXTURE1 0x84C1
#define GL_TEXTURE2 0x84C2
#define GL_TEXTURE0_ARB 0x84C0
#define GL_TEXTURE1_ARB 0x84C1
#define GL_TEXTURE2_ARB 0x84C2
#else
#include <SDL3/SDL_opengl.h>
#include <SDL3/SDL_opengl_glext.h>
#endif"""
    if old_gl in txt:
        txt = txt.replace(old_gl, new_gl, 1)
    compat_c.write_text(txt)
    print("Patched sdl2_compat.c for static PS5 SDL3 lookup")

dynapi_h = root / "src/dynapi/SDL_dynapi.h"
dtxt = dynapi_h.read_text()
if "Nope, you have to edit this file" in dtxt:
    dtxt = dtxt.replace("#error Nope, you have to edit this file to force this off.", "/* disabled for static PS5 build */")
    dynapi_h.write_text(dtxt)
    print("Disabled SDL2 dynapi for static PS5 build")
PYEOF

# Compile sdl2_compat.c and ps5_sdl3_static_table.c separately so SDL2/SDL3 prototypes never clash
mkdir -p "$BUILD_DIR/sdl2-compat"
"$PS5_CC" $PS5_COMMON_FLAGS -DSDL2COMPAT_STATIC=1 -DSDL_DYNAMIC_API=0 \
    -I"$SRC_DIR/sdl2-compat/include" -I"$SRC_DIR/sdl2-compat/src" -I"$INSTALL_DIR/include" \
    -c "$SRC_DIR/sdl2-compat/src/sdl2_compat.c" -o "$BUILD_DIR/sdl2-compat/sdl2_compat.o"
"$PS5_CC" $PS5_COMMON_FLAGS \
    -c "$SRC_DIR/sdl2-compat/src/ps5_sdl3_static_table.c" -o "$BUILD_DIR/sdl2-compat/ps5_sdl3_static_table.o"

# Rename defined SDL_* symbols (T/W) in sdl2_compat.o to sdl2_SDL_* while ps5_sdl3_static_table.o links real SDL_* from libSDL3.a!
python3 - "$BUILD_DIR/sdl2-compat/sdl2_compat.o" "$BUILD_DIR/sdl2-compat/redef.txt" << 'PYEOF'
import subprocess, sys
obj, out = sys.argv[1], sys.argv[2]
nm = subprocess.check_output(["llvm-nm", "--defined-only", "-g", obj], text=True)
lines = []
for ln in nm.splitlines():
    parts = ln.split()
    if len(parts) >= 3 and parts[2].startswith("SDL_"):
        lines.append(f"{parts[2]} sdl2_{parts[2]}")
open(out, "w").write("\n".join(lines) + "\n")
print(f"Prepared {len(lines)} SDL2 symbol renames (SDL_* -> sdl2_SDL_*)")
PYEOF
"$PS5_OBJCOPY" --redefine-syms="$BUILD_DIR/sdl2-compat/redef.txt" \
    "$BUILD_DIR/sdl2-compat/sdl2_compat.o" "$BUILD_DIR/sdl2-compat/sdl2_compat_prefixed.o"
"$PS5_AR" rcs "$INSTALL_DIR/lib/libSDL2_compat_ps5.a" \
    "$BUILD_DIR/sdl2-compat/sdl2_compat_prefixed.o" \
    "$BUILD_DIR/sdl2-compat/ps5_sdl3_static_table.o"

echo "==> 3/4 Building FNA3D ($FNA3D_COMMIT) static library (SDL_GPU Vulkan)..."
if [ ! -d "$SRC_DIR/FNA3D" ]; then
    git clone https://github.com/FNA-XNA/FNA3D.git "$SRC_DIR/FNA3D"
fi
git -C "$SRC_DIR/FNA3D" checkout -f "$FNA3D_COMMIT"
git -C "$SRC_DIR/FNA3D" submodule update --init --recursive

python3 - "$SRC_DIR/FNA3D/CMakeLists.txt" << 'PYEOF'
import pathlib, sys
p = pathlib.Path(sys.argv[1])
txt = p.read_text()
txt = txt.replace("add_definitions(\n\t-DFNA3D_DRIVER_OPENGL\n)", "")
txt = txt.replace("\tsrc/FNA3D_Driver_OpenGL.c\n", "")
p.write_text(txt)
PYEOF

cmake -S "$SRC_DIR/FNA3D" -B "$BUILD_DIR/FNA3D" -G Ninja \
    -DCMAKE_TOOLCHAIN_FILE="$TOOLCHAIN_FILE" \
    -DCMAKE_BUILD_TYPE=Release \
    -DBUILD_SHARED_LIBS=OFF \
    -DBUILD_SDL3=ON \
    -DSDL3_INCLUDE_DIRS="$INSTALL_DIR/include" \
    -DSDL3_LIBRARIES="$INSTALL_DIR/lib/libSDL3.a"
cmake --build "$BUILD_DIR/FNA3D" -j"$(nproc)"
cp "$(find "$BUILD_DIR/FNA3D" -name 'libFNA3D*.a' -type f | head -n 1)" "$INSTALL_DIR/lib/libFNA3D.a"
MOJO_A="$(find "$BUILD_DIR/FNA3D" -name 'libmojoshader*.a' -type f | head -n 1 || true)"
if [ -n "$MOJO_A" ]; then
    cp "$MOJO_A" "$INSTALL_DIR/lib/libmojoshader.a"
fi
cp "$SRC_DIR/FNA3D/include/FNA3D.h" "$SRC_DIR/FNA3D/include/FNA3D_Image.h" "$INSTALL_DIR/include/"

echo "==> 4/4 Building FAudio ($FAUDIO_TAG) static library..."
if [ ! -d "$SRC_DIR/FAudio" ]; then
    git clone --depth 1 --branch "$FAUDIO_TAG" https://github.com/FNA-XNA/FAudio.git "$SRC_DIR/FAudio"
fi

cmake -S "$SRC_DIR/FAudio" -B "$BUILD_DIR/FAudio" -G Ninja \
    -DCMAKE_TOOLCHAIN_FILE="$TOOLCHAIN_FILE" \
    -DCMAKE_BUILD_TYPE=Release \
    -DBUILD_SHARED_LIBS=OFF \
    -DBUILD_SDL3=ON \
    -DBUILD_UTILS=OFF \
    -DBUILD_TESTS=OFF \
    -DSDL3_INCLUDE_DIRS="$INSTALL_DIR/include" \
    -DSDL3_LIBRARIES="$INSTALL_DIR/lib/libSDL3.a"
cmake --build "$BUILD_DIR/FAudio" -j"$(nproc)"
cp "$(find "$BUILD_DIR/FAudio" -name 'libFAudio*.a' -type f | head -n 1)" "$INSTALL_DIR/lib/libFAudio.a"
cp "$SRC_DIR/FAudio/include/"*.h "$INSTALL_DIR/include/"

ls -lh "$INSTALL_DIR/lib/"
tar --zstd -C "$ROOT_DIR" -cf "$ARCHIVE_PATH" deps-ps5-x64
ls -lh "$ARCHIVE_PATH"
