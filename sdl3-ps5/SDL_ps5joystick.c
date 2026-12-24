/*
 * SDL3 native PS5 DualSense joystick driver (libScePad).
 */
#include "SDL_internal.h"

#ifdef SDL_JOYSTICK_PS5

#include "../SDL_sysjoystick.h"
#include "../SDL_joystick_c.h"
#include <stdint.h>

extern int sceUserServiceInitialize(const void *params);
extern int sceUserServiceGetInitialUser(int32_t *user_id);
extern int scePadInit(void);
extern int scePadOpen(int32_t user_id, int32_t port_type, int32_t index, const void *params);
extern int scePadRead(int32_t handle, void *samples, int32_t capacity);
extern int scePadClose(int32_t handle);

typedef struct ps5_pad_sample {
    uint32_t buttons;
    uint8_t  lx, ly, rx, ry;
    uint8_t  l2, r2;
    uint8_t  pad[110];
} ps5_pad_sample;

SDL_COMPILE_TIME_ASSERT(ps5_pad_sample_size, sizeof(ps5_pad_sample) == 120);

static int32_t g_pad_handle = -1;
static SDL_JoystickID g_pad_id = 0;

static bool PS5_JoystickInit(void) {
    (void)sceUserServiceInitialize(NULL);
    int32_t user_id = -1;
    if (sceUserServiceGetInitialUser(&user_id) < 0 || user_id < 0) return true;
    (void)scePadInit();
    g_pad_handle = scePadOpen(user_id, 0, 0, NULL);
    if (g_pad_handle >= 0) {
        g_pad_id = SDL_GetNextObjectID();
        SDL_PrivateJoystickAdded(g_pad_id);
    }
    return true;
}

static int PS5_JoystickGetCount(void) {
    return g_pad_handle >= 0 ? 1 : 0;
}

static void PS5_JoystickDetect(void) {}

static bool PS5_JoystickIsDevicePresent(Uint16 vendor_id, Uint16 product_id, Uint16 version, const char *name) {
    (void)vendor_id; (void)product_id; (void)version; (void)name;
    return false;
}

static const char *PS5_JoystickGetDeviceName(int device_index) {
    (void)device_index;
    return "PS5 DualSense Controller";
}

static const char *PS5_JoystickGetDevicePath(int device_index) {
    (void)device_index;
    return NULL;
}

static int PS5_JoystickGetDeviceSteamVirtualGamepadSlot(int device_index) {
    (void)device_index;
    return -1;
}

static int PS5_JoystickGetDevicePlayerIndex(int device_index) {
    return device_index;
}

static void PS5_JoystickSetDevicePlayerIndex(int device_index, int player_index) {
    (void)device_index; (void)player_index;
}

static SDL_GUID PS5_JoystickGetDeviceGUID(int device_index) {
    (void)device_index;
    return SDL_CreateJoystickGUID(SDL_HARDWARE_BUS_BLUETOOTH, 0x054C, 0x0CE6, 0x0100, NULL, "DualSense", 0, 0);
}

static SDL_JoystickID PS5_JoystickGetDeviceInstanceID(int device_index) {
    (void)device_index;
    return g_pad_id;
}

static bool PS5_JoystickOpen(SDL_Joystick *joystick, int device_index) {
    (void)device_index;
    joystick->nbuttons = 15;
    joystick->naxes = 6;
    joystick->nhats = 0;
    return true;
}

static bool PS5_JoystickRumble(SDL_Joystick *joystick, Uint16 low, Uint16 high) {
    (void)joystick; (void)low; (void)high;
    return false;
}

static bool PS5_JoystickRumbleTriggers(SDL_Joystick *joystick, Uint16 left, Uint16 right) {
    (void)joystick; (void)left; (void)right;
    return false;
}

static bool PS5_JoystickSetLED(SDL_Joystick *joystick, Uint8 r, Uint8 g, Uint8 b) {
    (void)joystick; (void)r; (void)g; (void)b;
    return false;
}

static bool PS5_JoystickSendEffect(SDL_Joystick *joystick, const void *data, int size) {
    (void)joystick; (void)data; (void)size;
    return false;
}

static bool PS5_JoystickSetSensorsEnabled(SDL_Joystick *joystick, bool enabled) {
    (void)joystick; (void)enabled;
    return false;
}

static void PS5_JoystickUpdate(SDL_Joystick *joystick) {
    if (g_pad_handle < 0) return;
    ps5_pad_sample sample;
    SDL_zero(sample);
    if (scePadRead(g_pad_handle, &sample, 1) <= 0) return;
    if (sample.buttons & 0x80000000u) return; /* Shell intercepted */

    Uint64 ts = SDL_GetTicksNS();
    static const uint32_t btn_bits[15] = {
        0x4000u, /* 0: Cross (A) */
        0x2000u, /* 1: Circle (B) */
        0x8000u, /* 2: Square (X) */
        0x1000u, /* 3: Triangle (Y) */
        0x100000u, /* 4: Touchpad (Back) */
        0x0000u, /* 5: Guide */
        0x0008u, /* 6: Options (Start) */
        0x0002u, /* 7: L3 */
        0x0004u, /* 8: R3 */
        0x0400u, /* 9: L1 */
        0x0800u, /* 10: R1 */
        0x0010u, /* 11: DPad Up */
        0x0040u, /* 12: DPad Down */
        0x0080u, /* 13: DPad Left */
        0x0020u, /* 14: DPad Right */
    };
    for (int i = 0; i < 15; i++) {
        if (btn_bits[i]) {
            SDL_SendJoystickButton(ts, joystick, (Uint8)i, (sample.buttons & btn_bits[i]) != 0);
        }
    }

    auto_scale:;
    Sint16 lx = (Sint16)(((int)sample.lx - 128) * 256);
    Sint16 ly = (Sint16)(((int)sample.ly - 128) * 256);
    Sint16 rx = (Sint16)(((int)sample.rx - 128) * 256);
    Sint16 ry = (Sint16)(((int)sample.ry - 128) * 256);
    Sint16 l2 = (Sint16)((int)sample.l2 * 257 - 32768);
    Sint16 r2 = (Sint16)((int)sample.r2 * 257 - 32768);
    SDL_SendJoystickAxis(ts, joystick, 0, lx);
    SDL_SendJoystickAxis(ts, joystick, 1, ly);
    SDL_SendJoystickAxis(ts, joystick, 2, rx);
    SDL_SendJoystickAxis(ts, joystick, 3, ry);
    SDL_SendJoystickAxis(ts, joystick, 4, l2);
    SDL_SendJoystickAxis(ts, joystick, 5, r2);
}

static void PS5_JoystickClose(SDL_Joystick *joystick) {
    (void)joystick;
}

static void PS5_JoystickQuit(void) {
    if (g_pad_handle >= 0) {
        scePadClose(g_pad_handle);
        g_pad_handle = -1;
    }
}

static bool PS5_JoystickGetGamepadMapping(int device_index, SDL_GamepadMapping *out) {
    (void)device_index;
    out->a.kind = EMappingKind_Button; out->a.target = 0;
    out->b.kind = EMappingKind_Button; out->b.target = 1;
    out->x.kind = EMappingKind_Button; out->x.target = 2;
    out->y.kind = EMappingKind_Button; out->y.target = 3;
    out->back.kind = EMappingKind_Button; out->back.target = 4;
    out->start.kind = EMappingKind_Button; out->start.target = 6;
    out->leftstick.kind = EMappingKind_Button; out->leftstick.target = 7;
    out->rightstick.kind = EMappingKind_Button; out->rightstick.target = 8;
    out->leftshoulder.kind = EMappingKind_Button; out->leftshoulder.target = 9;
    out->rightshoulder.kind = EMappingKind_Button; out->rightshoulder.target = 10;
    out->dpup.kind = EMappingKind_Button; out->dpup.target = 11;
    out->dpdown.kind = EMappingKind_Button; out->dpdown.target = 12;
    out->dpleft.kind = EMappingKind_Button; out->dpleft.target = 13;
    out->dpright.kind = EMappingKind_Button; out->dpright.target = 14;
    out->leftx.kind = EMappingKind_Axis; out->leftx.target = 0;
    out->lefty.kind = EMappingKind_Axis; out->lefty.target = 1;
    out->rightx.kind = EMappingKind_Axis; out->rightx.target = 2;
    out->righty.kind = EMappingKind_Axis; out->righty.target = 3;
    out->lefttrigger.kind = EMappingKind_Axis; out->lefttrigger.target = 4;
    out->righttrigger.kind = EMappingKind_Axis; out->righttrigger.target = 5;
    return true;
}

SDL_JoystickDriver SDL_PS5_JoystickDriver = {
    PS5_JoystickInit,
    PS5_JoystickGetCount,
    PS5_JoystickDetect,
    PS5_JoystickIsDevicePresent,
    PS5_JoystickGetDeviceName,
    PS5_JoystickGetDevicePath,
    PS5_JoystickGetDeviceSteamVirtualGamepadSlot,
    PS5_JoystickGetDevicePlayerIndex,
    PS5_JoystickSetDevicePlayerIndex,
    PS5_JoystickGetDeviceGUID,
    PS5_JoystickGetDeviceInstanceID,
    PS5_JoystickOpen,
    PS5_JoystickRumble,
    PS5_JoystickRumbleTriggers,
    PS5_JoystickSetLED,
    PS5_JoystickSendEffect,
    PS5_JoystickSetSensorsEnabled,
    PS5_JoystickUpdate,
    PS5_JoystickClose,
    PS5_JoystickQuit,
    PS5_JoystickGetGamepadMapping
};

#endif /* SDL_JOYSTICK_PS5 */
