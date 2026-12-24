/*
 * SDL3 native PS5 video, Vulkan (RADV VK_KHR_display), and direct USB KBM driver.
 * Uses libSceKeyboard (sysmodule 0x0106) and libSceMouse (sysmodule 0x00a9) for
 * native USB keyboard + mouse input, and statically-linked Mesa RADV via
 * vk_icdGetInstanceProcAddr for hardware-accelerated Vulkan 1.4 swapchains.
 */
#include "SDL_internal.h"

#ifdef SDL_VIDEO_DRIVER_PS5

#include "../SDL_sysvideo.h"
#include "../SDL_pixels_c.h"
#include "../SDL_vulkan_internal.h"
#include "../../events/SDL_events_c.h"
#include "../../events/SDL_keyboard_c.h"
#include "../../events/SDL_mouse_c.h"

#include <stdint.h>
#include <string.h>
#include <stdio.h>

extern int sceUserServiceInitialize(const void *params);
extern int sceUserServiceGetInitialUser(int32_t *user_id);
extern int sceSysmoduleLoadModule(uint16_t id);
extern int sceKeyboardInit(void);
extern int sceKeyboardOpen(int32_t user_id, int32_t type, int32_t index, const void *params);
extern int sceKeyboardRead(int32_t handle, void *packets, int32_t count);
extern int sceKeyboardClose(int32_t handle);
extern int sceMouseInit(void);
extern int sceMouseOpen(int32_t user_id, int32_t type, int32_t index, const void *params);
extern int sceMouseRead(int32_t handle, void *packets, int32_t count);
extern int sceMouseClose(int32_t handle);

#ifdef SDL_VIDEO_VULKAN
extern VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL vk_icdGetInstanceProcAddr(VkInstance instance, const char *pName);
#endif

typedef struct ps5_keyboard_packet {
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
} ps5_keyboard_packet;

typedef struct ps5_mouse_packet {
    uint64_t time;
    uint8_t  connected;
    uint8_t  reserved0[3];
    uint32_t buttons;
    int32_t  x;
    int32_t  y;
    int32_t  wheel;
    int32_t  tilt;
    uint8_t  reserved1[8];
} ps5_mouse_packet;

SDL_COMPILE_TIME_ASSERT(ps5_kb_pkt_size, sizeof(ps5_keyboard_packet) == 96);
SDL_COMPILE_TIME_ASSERT(ps5_ms_pkt_size, sizeof(ps5_mouse_packet) == 40);

typedef struct SDL_PS5_VideoData {
    int32_t user_id;
    int32_t kb_handle;
    int32_t ms_handle;
    SDL_KeyboardID kb_id;
    SDL_MouseID ms_id;
    SDL_Window *primary_window;

    uint32_t prev_mods;
    uint8_t  prev_keys[256];
    uint32_t prev_mouse_buttons;
    float    mouse_x;
    float    mouse_y;
    int      win_w;
    int      win_h;
    bool     caps_lock;
} SDL_PS5_VideoData;

static char ps5_scancode_to_ascii(SDL_Scancode sc, bool shift, bool caps) {
    if (sc >= SDL_SCANCODE_A && sc <= SDL_SCANCODE_Z) {
        bool upper = shift ^ caps;
        return (char)((upper ? 'A' : 'a') + (sc - SDL_SCANCODE_A));
    }
    if (sc >= SDL_SCANCODE_1 && sc <= SDL_SCANCODE_9) {
        static const char shifted[] = "!@#$%^&*(";
        int idx = (int)(sc - SDL_SCANCODE_1);
        return shift ? shifted[idx] : (char)('1' + idx);
    }
    switch (sc) {
        case SDL_SCANCODE_0:            return shift ? ')' : '0';
        case SDL_SCANCODE_SPACE:        return ' ';
        case SDL_SCANCODE_MINUS:        return shift ? '_' : '-';
        case SDL_SCANCODE_EQUALS:       return shift ? '+' : '=';
        case SDL_SCANCODE_LEFTBRACKET:  return shift ? '{' : '[';
        case SDL_SCANCODE_RIGHTBRACKET: return shift ? '}' : ']';
        case SDL_SCANCODE_BACKSLASH:    return shift ? '|' : '\\';
        case SDL_SCANCODE_SEMICOLON:    return shift ? ':' : ';';
        case SDL_SCANCODE_APOSTROPHE:   return shift ? '"' : '\'';
        case SDL_SCANCODE_GRAVE:        return shift ? '~' : '`';
        case SDL_SCANCODE_COMMA:        return shift ? '<' : ',';
        case SDL_SCANCODE_PERIOD:       return shift ? '>' : '.';
        case SDL_SCANCODE_SLASH:        return shift ? '?' : '/';
        case SDL_SCANCODE_KP_0:         return '0';
        case SDL_SCANCODE_KP_1:         return '1';
        case SDL_SCANCODE_KP_2:         return '2';
        case SDL_SCANCODE_KP_3:         return '3';
        case SDL_SCANCODE_KP_4:         return '4';
        case SDL_SCANCODE_KP_5:         return '5';
        case SDL_SCANCODE_KP_6:         return '6';
        case SDL_SCANCODE_KP_7:         return '7';
        case SDL_SCANCODE_KP_8:         return '8';
        case SDL_SCANCODE_KP_9:         return '9';
        case SDL_SCANCODE_KP_PERIOD:    return '.';
        case SDL_SCANCODE_KP_DIVIDE:    return '/';
        case SDL_SCANCODE_KP_MULTIPLY:  return '*';
        case SDL_SCANCODE_KP_MINUS:     return '-';
        case SDL_SCANCODE_KP_PLUS:      return '+';
        default:                        return 0;
    }
}

static void PS5_PollKeyboard(SDL_PS5_VideoData *data, Uint64 ts) {
    if (data->kb_handle < 0) return;

    ps5_keyboard_packet pkts[16];
    SDL_zero(pkts);
    int n = sceKeyboardRead(data->kb_handle, pkts, 16);
    if (n <= 0) return;

    static const struct { uint32_t mask; SDL_Scancode sc; } mod_map[] = {
        { 0x01u, SDL_SCANCODE_LCTRL },
        { 0x02u, SDL_SCANCODE_LSHIFT },
        { 0x04u, SDL_SCANCODE_LALT },
        { 0x08u, SDL_SCANCODE_LGUI },
        { 0x10u, SDL_SCANCODE_RCTRL },
        { 0x20u, SDL_SCANCODE_RSHIFT },
        { 0x40u, SDL_SCANCODE_RALT },
        { 0x80u, SDL_SCANCODE_RGUI },
    };

    for (int i = 0; i < n; i++) {
        const ps5_keyboard_packet *p = &pkts[i];
        if (!p->connected) continue;

        uint32_t mods = p->modifiers;
        uint32_t diff_mods = mods ^ data->prev_mods;
        for (size_t m = 0; m < SDL_arraysize(mod_map); m++) {
            if (diff_mods & mod_map[m].mask) {
                bool down = (mods & mod_map[m].mask) != 0;
                SDL_SendKeyboardKey(ts, data->kb_id, (int)mod_map[m].sc, mod_map[m].sc, down);
            }
        }
        data->prev_mods = mods;

        uint8_t cur_keys[256];
        SDL_zero(cur_keys);
        int len = p->length;
        if (len < 0) len = 0;
        if (len > 16) len = 16;
        for (int k = 0; k < len; k++) {
            uint16_t raw = p->keys[k];
            uint8_t hid = (uint8_t)(raw & 0xFFu);
            if (hid >= 4 && hid < 256) {
                cur_keys[hid] = 1;
            }
        }

        bool shift = (mods & (0x02u | 0x20u)) != 0;
        bool ctrl  = (mods & (0x01u | 0x10u)) != 0;
        bool alt   = (mods & (0x04u | 0x40u)) != 0;
        if (p->leds & 0x02u) data->caps_lock = true;
        else if (p->leds == 0 && (cur_keys[SDL_SCANCODE_CAPSLOCK] && !data->prev_keys[SDL_SCANCODE_CAPSLOCK])) {
            data->caps_lock = !data->caps_lock;
        }

        for (int code = 4; code < 256; code++) {
            if (cur_keys[code] && !data->prev_keys[code]) {
                SDL_Scancode sc = (SDL_Scancode)code;
                SDL_SendKeyboardKey(ts, data->kb_id, code, sc, true);
                if (!ctrl && !alt && data->primary_window && SDL_TextInputActive(data->primary_window)) {
                    char ch = ps5_scancode_to_ascii(sc, shift, data->caps_lock);
                    if (ch != 0) {
                        char txt[2] = { ch, '\0' };
                        SDL_SendKeyboardText(txt);
                    }
                }
            } else if (!cur_keys[code] && data->prev_keys[code]) {
                SDL_Scancode sc = (SDL_Scancode)code;
                SDL_SendKeyboardKey(ts, data->kb_id, code, sc, false);
            }
        }
        SDL_memcpy(data->prev_keys, cur_keys, sizeof(cur_keys));
    }
}

static void PS5_PollMouse(SDL_PS5_VideoData *data, Uint64 ts) {
    if (data->ms_handle < 0 || !data->primary_window) return;

    ps5_mouse_packet pkts[16];
    SDL_zero(pkts);
    int n = sceMouseRead(data->ms_handle, pkts, 16);
    if (n <= 0) return;

    static const struct { uint32_t mask; Uint8 btn; } btn_map[] = {
        { 0x01u, SDL_BUTTON_LEFT },
        { 0x02u, SDL_BUTTON_RIGHT },
        { 0x04u, SDL_BUTTON_MIDDLE },
        { 0x08u, SDL_BUTTON_X1 },
        { 0x10u, SDL_BUTTON_X2 },
    };

    for (int i = 0; i < n; i++) {
        const ps5_mouse_packet *p = &pkts[i];
        if (!p->connected) continue;

        if (p->x != 0 || p->y != 0) {
            data->mouse_x += (float)p->x;
            data->mouse_y += (float)p->y;
            if (data->mouse_x < 0.0f) data->mouse_x = 0.0f;
            if (data->mouse_y < 0.0f) data->mouse_y = 0.0f;
            if (data->mouse_x > (float)(data->win_w - 1)) data->mouse_x = (float)(data->win_w - 1);
            if (data->mouse_y > (float)(data->win_h - 1)) data->mouse_y = (float)(data->win_h - 1);
            SDL_SendMouseMotion(ts, data->primary_window, data->ms_id, false, data->mouse_x, data->mouse_y);
        }

        uint32_t diff = p->buttons ^ data->prev_mouse_buttons;
        for (size_t b = 0; b < SDL_arraysize(btn_map); b++) {
            if (diff & btn_map[b].mask) {
                bool down = (p->buttons & btn_map[b].mask) != 0;
                SDL_SendMouseButton(ts, data->primary_window, data->ms_id, btn_map[b].btn, down);
            }
        }
        data->prev_mouse_buttons = p->buttons;

        if (p->wheel != 0 || p->tilt != 0) {
            SDL_SendMouseWheel(ts, data->primary_window, data->ms_id,
                               (float)p->tilt, (float)p->wheel, SDL_MOUSEWHEEL_NORMAL);
        }
    }
}

static void PS5_PumpEvents(SDL_VideoDevice *_this) {
    SDL_PS5_VideoData *data = (SDL_PS5_VideoData *)_this->internal;
    if (!data) return;
    Uint64 ts = SDL_GetTicksNS();
    PS5_PollKeyboard(data, ts);
    PS5_PollMouse(data, ts);
}

static bool PS5_CreateWindow(SDL_VideoDevice *_this, SDL_Window *window, SDL_PropertiesID create_props) {
    (void)create_props;
    SDL_PS5_VideoData *data = (SDL_PS5_VideoData *)_this->internal;
    if (window->w <= 0) window->w = 1920;
    if (window->h <= 0) window->h = 1080;
    data->primary_window = window;
    data->win_w = window->w;
    data->win_h = window->h;
    data->mouse_x = (float)(window->w / 2);
    data->mouse_y = (float)(window->h / 2);
    SDL_SetKeyboardFocus(window);
    SDL_SetMouseFocus(window);
    return true;
}

static void PS5_DestroyWindow(SDL_VideoDevice *_this, SDL_Window *window) {
    SDL_PS5_VideoData *data = (SDL_PS5_VideoData *)_this->internal;
    if (data && data->primary_window == window) {
        data->primary_window = NULL;
    }
}

static void PS5_SetWindowSize(SDL_VideoDevice *_this, SDL_Window *window) {
    SDL_PS5_VideoData *data = (SDL_PS5_VideoData *)_this->internal;
    if (data && window) {
        data->win_w = window->pending.w > 0 ? window->pending.w : window->w;
        data->win_h = window->pending.h > 0 ? window->pending.h : window->h;
    }
    SDL_SendWindowEvent(window, SDL_EVENT_WINDOW_RESIZED, window->pending.w, window->pending.h);
}

#ifdef SDL_VIDEO_VULKAN
static bool PS5_Vulkan_LoadLibrary(SDL_VideoDevice *_this, const char *path) {
    (void)path;
    if (_this->vulkan_config.loader_handle) {
        return true;
    }
    _this->vulkan_config.loader_handle = (SDL_SharedObject *)(uintptr_t)0x1;
    _this->vulkan_config.vkGetInstanceProcAddr = (SDL_FunctionPointer)vk_icdGetInstanceProcAddr;
    _this->vulkan_config.vkEnumerateInstanceExtensionProperties =
        (SDL_FunctionPointer)vk_icdGetInstanceProcAddr(VK_NULL_HANDLE, "vkEnumerateInstanceExtensionProperties");
    if (!_this->vulkan_config.vkEnumerateInstanceExtensionProperties) {
        _this->vulkan_config.loader_handle = NULL;
        return SDL_SetError("RADV vkEnumerateInstanceExtensionProperties unavailable");
    }
    return true;
}

static void PS5_Vulkan_UnloadLibrary(SDL_VideoDevice *_this) {
    _this->vulkan_config.loader_handle = NULL;
    _this->vulkan_config.vkGetInstanceProcAddr = NULL;
}

static char const *const *PS5_Vulkan_GetInstanceExtensions(SDL_VideoDevice *_this, Uint32 *count) {
    (void)_this;
    static const char *const extensions[] = {
        VK_KHR_SURFACE_EXTENSION_NAME,
        VK_KHR_DISPLAY_EXTENSION_NAME,
    };
    if (count) *count = SDL_arraysize(extensions);
    return extensions;
}

static bool PS5_Vulkan_CreateSurface(SDL_VideoDevice *_this,
                                     SDL_Window *window,
                                     VkInstance instance,
                                     const struct VkAllocationCallbacks *allocator,
                                     VkSurfaceKHR *surface) {
    PFN_vkGetInstanceProcAddr gipa = (PFN_vkGetInstanceProcAddr)_this->vulkan_config.vkGetInstanceProcAddr;
    if (!gipa) {
        return SDL_SetError("PS5 Vulkan loader not initialized");
    }

    PFN_vkEnumeratePhysicalDevices enumPhys =
        (PFN_vkEnumeratePhysicalDevices)gipa(instance, "vkEnumeratePhysicalDevices");
    PFN_vkGetPhysicalDeviceDisplayPropertiesKHR getDispProps =
        (PFN_vkGetPhysicalDeviceDisplayPropertiesKHR)gipa(instance, "vkGetPhysicalDeviceDisplayPropertiesKHR");
    PFN_vkGetDisplayModePropertiesKHR getModeProps =
        (PFN_vkGetDisplayModePropertiesKHR)gipa(instance, "vkGetDisplayModePropertiesKHR");
    PFN_vkGetPhysicalDeviceDisplayPlanePropertiesKHR getPlaneProps =
        (PFN_vkGetPhysicalDeviceDisplayPlanePropertiesKHR)gipa(instance, "vkGetPhysicalDeviceDisplayPlanePropertiesKHR");
    PFN_vkCreateDisplayPlaneSurfaceKHR createDispSurf =
        (PFN_vkCreateDisplayPlaneSurfaceKHR)gipa(instance, "vkCreateDisplayPlaneSurfaceKHR");

    if (!enumPhys || !getDispProps || !getModeProps || !getPlaneProps || !createDispSurf) {
        return SDL_SetError("Missing VK_KHR_display entry points in RADV");
    }

    uint32_t physCount = 1;
    VkPhysicalDevice phys = VK_NULL_HANDLE;
    VkResult vr = enumPhys(instance, &physCount, &phys);
    if ((vr != VK_SUCCESS && vr != VK_INCOMPLETE) || physCount == 0 || phys == VK_NULL_HANDLE) {
        return SDL_SetError("vkEnumeratePhysicalDevices failed (%d)", (int)vr);
    }

    uint32_t dispCount = 1;
    VkDisplayPropertiesKHR dispProp;
    SDL_zero(dispProp);
    vr = getDispProps(phys, &dispCount, &dispProp);
    if ((vr != VK_SUCCESS && vr != VK_INCOMPLETE) || dispCount == 0) {
        return SDL_SetError("vkGetPhysicalDeviceDisplayPropertiesKHR failed (%d)", (int)vr);
    }

    uint32_t modeCount = 0;
    getModeProps(phys, dispProp.display, &modeCount, NULL);
    if (modeCount == 0) {
        return SDL_SetError("No RADV display modes available");
    }
    VkDisplayModePropertiesKHR *modes = (VkDisplayModePropertiesKHR *)SDL_calloc(modeCount, sizeof(*modes));
    if (!modes) return false;
    getModeProps(phys, dispProp.display, &modeCount, modes);

    uint32_t targetW = (window && window->w > 0) ? (uint32_t)window->w : 1920u;
    uint32_t targetH = (window && window->h > 0) ? (uint32_t)window->h : 1080u;
    uint32_t chosen = 0;
    for (uint32_t i = 0; i < modeCount; i++) {
        if (modes[i].parameters.visibleRegion.width == targetW &&
            modes[i].parameters.visibleRegion.height == targetH) {
            chosen = i;
            break;
        }
    }
    /* Fallback to 1920x1080 if requested size not offered */
    if (modes[chosen].parameters.visibleRegion.width != targetW ||
        modes[chosen].parameters.visibleRegion.height != targetH) {
        for (uint32_t i = 0; i < modeCount; i++) {
            if (modes[i].parameters.visibleRegion.width == 1920u &&
                modes[i].parameters.visibleRegion.height == 1080u) {
                chosen = i;
                break;
            }
        }
    }

    VkDisplayModeKHR chosenMode = modes[chosen].displayMode;
    VkExtent2D extent = modes[chosen].parameters.visibleRegion;
    SDL_free(modes);

    uint32_t planeCount = 1;
    VkDisplayPlanePropertiesKHR planeProp;
    SDL_zero(planeProp);
    getPlaneProps(phys, &planeCount, &planeProp);

    VkDisplaySurfaceCreateInfoKHR ci;
    SDL_zero(ci);
    ci.sType = VK_STRUCTURE_TYPE_DISPLAY_SURFACE_CREATE_INFO_KHR;
    ci.displayMode = chosenMode;
    ci.planeIndex = 0;
    ci.planeStackIndex = planeProp.currentStackIndex;
    ci.transform = VK_SURFACE_TRANSFORM_IDENTITY_BIT_KHR;
    ci.globalAlpha = 1.0f;
    ci.alphaMode = VK_DISPLAY_PLANE_ALPHA_OPAQUE_BIT_KHR;
    ci.imageExtent = extent;

    vr = createDispSurf(instance, &ci, allocator, surface);
    if (vr != VK_SUCCESS) {
        return SDL_SetError("vkCreateDisplayPlaneSurfaceKHR failed (%d)", (int)vr);
    }

    if (window) {
        SDL_PS5_VideoData *data = (SDL_PS5_VideoData *)_this->internal;
        if (data) {
            data->win_w = (int)extent.width;
            data->win_h = (int)extent.height;
        }
        window->w = (int)extent.width;
        window->h = (int)extent.height;
    }
    return true;
}

static void PS5_Vulkan_DestroySurface(SDL_VideoDevice *_this,
                                      VkInstance instance,
                                      VkSurfaceKHR surface,
                                      const struct VkAllocationCallbacks *allocator) {
    if (_this->vulkan_config.loader_handle) {
        SDL_Vulkan_DestroySurface_Internal(_this->vulkan_config.vkGetInstanceProcAddr, instance, surface, allocator);
    }
}

static bool PS5_Vulkan_GetPresentationSupport(SDL_VideoDevice *_this,
                                              VkInstance instance,
                                              VkPhysicalDevice physicalDevice,
                                              Uint32 queueFamilyIndex) {
    (void)_this;
    (void)instance;
    (void)physicalDevice;
    return queueFamilyIndex == 0;
}
#endif

static bool PS5_VideoInit(SDL_VideoDevice *_this) {
    SDL_PS5_VideoData *data = (SDL_PS5_VideoData *)_this->internal;
    SDL_VideoDisplay display;
    SDL_DisplayMode mode;

    SDL_zero(display);
    SDL_zero(mode);
    mode.format = SDL_PIXELFORMAT_BGRA32;
    mode.w = 1920;
    mode.h = 1080;
    mode.refresh_rate = 60.0f;
    display.name = "PS5 VideoOut";
    display.desktop_mode = mode;

    SDL_DisplayID disp_id = SDL_AddVideoDisplay(&display, false);
    if (disp_id != 0) {
        SDL_DisplayMode m1440 = mode;
        m1440.w = 2560; m1440.h = 1440;
        SDL_AddFullscreenDisplayMode(SDL_GetVideoDisplay(disp_id), &m1440);
        SDL_DisplayMode m2160 = mode;
        m2160.w = 3840; m2160.h = 2160;
        SDL_AddFullscreenDisplayMode(SDL_GetVideoDisplay(disp_id), &m2160);
    }

    (void)sceUserServiceInitialize(NULL);
    data->user_id = -1;
    (void)sceUserServiceGetInitialUser(&data->user_id);

    uint64_t param = 0;
    (void)sceSysmoduleLoadModule(0x0106);
    (void)sceKeyboardInit();
    data->kb_handle = (data->user_id >= 0) ? sceKeyboardOpen(data->user_id, 0, 0, &param) : -1;
    data->kb_id = 1;
    SDL_AddKeyboard(data->kb_id, "PS5 USB Keyboard");

    (void)sceSysmoduleLoadModule(0x00a9);
    (void)sceMouseInit();
    data->ms_handle = (data->user_id >= 0) ? sceMouseOpen(data->user_id, 0, 0, &param) : -1;
    data->ms_id = 1;
    SDL_AddMouse(data->ms_id, "PS5 USB Mouse");

    return true;
}

static void PS5_VideoQuit(SDL_VideoDevice *_this) {
    SDL_PS5_VideoData *data = (SDL_PS5_VideoData *)_this->internal;
    if (!data) return;
    if (data->kb_handle >= 0) {
        sceKeyboardClose(data->kb_handle);
        data->kb_handle = -1;
    }
    if (data->ms_handle >= 0) {
        sceMouseClose(data->ms_handle);
        data->ms_handle = -1;
    }
}

static void PS5_DeleteDevice(SDL_VideoDevice *device) {
    if (device) {
        SDL_free(device->internal);
        SDL_free(device);
    }
}

static SDL_VideoDevice *PS5_CreateDevice(void) {
    SDL_VideoDevice *device = (SDL_VideoDevice *)SDL_calloc(1, sizeof(SDL_VideoDevice));
    if (!device) return NULL;
    SDL_PS5_VideoData *data = (SDL_PS5_VideoData *)SDL_calloc(1, sizeof(SDL_PS5_VideoData));
    if (!data) {
        SDL_free(device);
        return NULL;
    }
    data->kb_handle = -1;
    data->ms_handle = -1;
    data->win_w = 1920;
    data->win_h = 1080;

    device->internal = data;
    device->VideoInit = PS5_VideoInit;
    device->VideoQuit = PS5_VideoQuit;
    device->PumpEvents = PS5_PumpEvents;
    device->CreateSDLWindow = PS5_CreateWindow;
    device->DestroyWindow = PS5_DestroyWindow;
    device->SetWindowSize = PS5_SetWindowSize;
    device->free = PS5_DeleteDevice;

#ifdef SDL_VIDEO_VULKAN
    device->Vulkan_LoadLibrary = PS5_Vulkan_LoadLibrary;
    device->Vulkan_UnloadLibrary = PS5_Vulkan_UnloadLibrary;
    device->Vulkan_GetInstanceExtensions = PS5_Vulkan_GetInstanceExtensions;
    device->Vulkan_CreateSurface = PS5_Vulkan_CreateSurface;
    device->Vulkan_DestroySurface = PS5_Vulkan_DestroySurface;
    device->Vulkan_GetPresentationSupport = PS5_Vulkan_GetPresentationSupport;
#endif

    return device;
}

VideoBootStrap PS5_bootstrap = {
    "ps5",
    "PlayStation 5 RADV Vulkan + USB KBM video driver",
    PS5_CreateDevice,
    NULL,
    false
};

#endif /* SDL_VIDEO_DRIVER_PS5 */
