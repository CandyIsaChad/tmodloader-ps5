/*
 * Native SDL3 + RADV Vulkan on-screen launcher UI for tModLoader PS5.
 * Renders a crisp 1920x1080 TV UI with Steam QR code, USB keyboard/mouse
 * username+password / Steam Guard entry, Terraria & tModLoader download
 * progress, live log tail, and DualSense navigation.
 *
 * Cleanly destroys SDL renderer/window and calls SDL_Quit() on close so
 * RADV display plane 0 is fully released before FNA/SDL2-compat starts.
 */
#include <SDL3/SDL.h>

#include <pthread.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

extern void tml_ps5_log(const char *msg);

/* Action codes returned by tml_ui_poll_action() */
#define UI_ACTION_NONE             0
#define UI_ACTION_STEAM_QR         1
#define UI_ACTION_STEAM_CREDS      2 /* out_buf: "username\npassword" */
#define UI_ACTION_STEAM_GUARD      3 /* out_buf: "code" */
#define UI_ACTION_DOWNLOAD_TERR    4
#define UI_ACTION_DOWNLOAD_TML     5
#define UI_ACTION_LAUNCH           6
#define UI_ACTION_STEAM_LOGOUT     7
#define UI_ACTION_CANCEL           8
#define UI_ACTION_QUIT             9

/* Flags bitmask passed to tml_ui_set_state() */
#define UI_FLAG_STEAM_LOGGED_IN    (1 << 0)
#define UI_FLAG_TERRARIA_INSTALLED (1 << 1)
#define UI_FLAG_TML_INSTALLED      (1 << 2)
#define UI_FLAG_BUSY               (1 << 3)
#define UI_FLAG_QR_ACTIVE          (1 << 4)
#define UI_FLAG_CREDS_MODAL        (1 << 5)
#define UI_FLAG_GUARD_MODAL        (1 << 6)

#define LOG_RING_CAP  10
#define LOG_LINE_MAX  160
#define QR_MAX_DIM    177

typedef struct UiState {
    char steam_status[160];
    char terraria_status[160];
    char tml_status[160];
    char action_msg[224];
    float progress;
    int flags;

    int qr_size;
    uint8_t qr_bits[QR_MAX_DIM * QR_MAX_DIM];

    char logs[LOG_RING_CAP][LOG_LINE_MAX];
    int log_head;
    int log_count;
} UiState;

static pthread_mutex_t g_lock = PTHREAD_MUTEX_INITIALIZER;
static UiState g_state;

static SDL_Window *g_window = NULL;
static SDL_Renderer *g_renderer = NULL;
static SDL_Gamepad *g_gamepad = NULL;
static bool g_open = false;

static int g_focus_btn = 0; /* 0..4 left-column buttons */
static int g_hover_btn = -1;
static float g_mouse_x = 960.0f;
static float g_mouse_y = 540.0f;
static bool g_mouse_seen = false;

/* Modal input buffers */
static char g_user_buf[128];
static char g_pass_buf[128];
static char g_guard_buf[32];
static int g_modal_field = 0; /* creds: 0=user, 1=pass, 2=submit, 3=cancel */
static int g_last_flags = 0;

static const SDL_FRect kBtnRects[5] = {
    { 72.0f, 430.0f, 640.0f, 68.0f }, /* Sign in with Steam QR / Sign out */
    { 72.0f, 514.0f, 640.0f, 68.0f }, /* Sign in with Password */
    { 72.0f, 598.0f, 640.0f, 68.0f }, /* Download Terraria */
    { 72.0f, 682.0f, 640.0f, 68.0f }, /* Download / Repair tModLoader */
    { 72.0f, 768.0f, 640.0f, 80.0f }, /* LAUNCH tModLoader */
};

static const SDL_FRect kUserBox   = { 800.0f, 340.0f, 960.0f, 64.0f };
static const SDL_FRect kPassBox   = { 800.0f, 466.0f, 960.0f, 64.0f };
static const SDL_FRect kGuardBox  = { 800.0f, 390.0f, 640.0f, 68.0f };
static const SDL_FRect kSubmitBtn   = { 800.0f, 578.0f, 300.0f, 68.0f };
static const SDL_FRect kCancelBtn   = { 1130.0f, 578.0f, 300.0f, 68.0f };
static const SDL_FRect kQrCancelBtn = { 1180.0f, 780.0f, 240.0f, 46.0f };

static void copy_str(char *dst, size_t dst_sz, const char *src) {
    if (!dst || dst_sz == 0) return;
    if (!src) { dst[0] = '\0'; return; }
    size_t n = strlen(src);
    if (n >= dst_sz) n = dst_sz - 1;
    memcpy(dst, src, n);
    dst[n] = '\0';
}

static bool pt_in_rect(float px, float py, SDL_FRect r) {
    return px >= r.x && px <= r.x + r.w && py >= r.y && py <= r.y + r.h;
}

static void draw_rect_fill(SDL_Renderer *r, float x, float y, float w, float h,
                           Uint8 cr, Uint8 cg, Uint8 cb, Uint8 ca) {
    SDL_FRect rc = { x, y, w, h };
    SDL_SetRenderDrawColor(r, cr, cg, cb, ca);
    SDL_RenderFillRect(r, &rc);
}

static void draw_rect_border(SDL_Renderer *r, float x, float y, float w, float h,
                             float t, Uint8 cr, Uint8 cg, Uint8 cb, Uint8 ca) {
    draw_rect_fill(r, x, y, w, t, cr, cg, cb, ca);
    draw_rect_fill(r, x, y + h - t, w, t, cr, cg, cb, ca);
    draw_rect_fill(r, x, y, t, h, cr, cg, cb, ca);
    draw_rect_fill(r, x + w - t, y, t, h, cr, cg, cb, ca);
}

static void draw_text_scaled(SDL_Renderer *r, float x, float y, float scale,
                             Uint8 cr, Uint8 cg, Uint8 cb, const char *text) {
    if (!text || !text[0]) return;
    SDL_SetRenderDrawColor(r, cr, cg, cb, 255);
    SDL_SetRenderScale(r, scale, scale);
    SDL_RenderDebugText(r, x / scale, y / scale, text);
    SDL_SetRenderScale(r, 1.0f, 1.0f);
}

static void draw_text_clipped(SDL_Renderer *r, float x, float y, float scale,
                              size_t max_chars, Uint8 cr, Uint8 cg, Uint8 cb,
                              const char *text) {
    if (!text || !text[0]) return;
    char buf[256];
    size_t n = strlen(text);
    if (n > max_chars && max_chars > 3) {
        if (max_chars >= sizeof(buf)) max_chars = sizeof(buf) - 1;
        memcpy(buf, text, max_chars - 3);
        buf[max_chars - 3] = '.';
        buf[max_chars - 2] = '.';
        buf[max_chars - 1] = '.';
        buf[max_chars] = '\0';
        draw_text_scaled(r, x, y, scale, cr, cg, cb, buf);
    } else {
        draw_text_scaled(r, x, y, scale, cr, cg, cb, text);
    }
}

static void append_text_safe(char *dst, size_t dst_sz, const char *add) {
    if (!add || dst_sz == 0) return;
    size_t cur = strlen(dst);
    for (size_t i = 0; add[i] != '\0' && cur + 1 < dst_sz; i++) {
        unsigned char c = (unsigned char)add[i];
        if (c >= 32 && c < 127) {
            dst[cur++] = (char)c;
        }
    }
    dst[cur] = '\0';
}

static void pop_char_utf8(char *dst) {
    size_t cur = strlen(dst);
    if (cur > 0) dst[cur - 1] = '\0';
}

static void open_first_gamepad(void) {
    if (g_gamepad) return;
    int count = 0;
    SDL_JoystickID *ids = SDL_GetGamepads(&count);
    if (ids && count > 0) {
        g_gamepad = SDL_OpenGamepad(ids[0]);
        if (g_gamepad) {
            tml_ps5_log("[UI] Gamepad connected (DualSense ready)");
        }
    }
    if (ids) SDL_free(ids);
}

int tml_ui_open(void) {
    if (g_open) return 0;

    SDL_SetHint(SDL_HINT_VIDEO_DRIVER, "ps5");
    if (!SDL_Init(SDL_INIT_VIDEO | SDL_INIT_GAMEPAD)) {
        char buf[256];
        snprintf(buf, sizeof(buf), "[UI] SDL_Init failed: %s", SDL_GetError());
        tml_ps5_log(buf);
        return -1;
    }

    g_window = SDL_CreateWindow("tModLoader PS5", 1920, 1080, SDL_WINDOW_FULLSCREEN);
    if (!g_window) {
        char buf[256];
        snprintf(buf, sizeof(buf), "[UI] SDL_CreateWindow failed: %s", SDL_GetError());
        tml_ps5_log(buf);
        SDL_Quit();
        return -2;
    }

    static const char *kDrivers[] = { "vulkan", "gpu", NULL };
    for (size_t i = 0; i < sizeof(kDrivers) / sizeof(kDrivers[0]); i++) {
        g_renderer = SDL_CreateRenderer(g_window, kDrivers[i]);
        if (g_renderer) break;
    }
    if (!g_renderer) {
        char buf[256];
        snprintf(buf, sizeof(buf), "[UI] SDL_CreateRenderer failed: %s", SDL_GetError());
        tml_ps5_log(buf);
        SDL_DestroyWindow(g_window);
        g_window = NULL;
        SDL_Quit();
        return -3;
    }

    const char *rname = SDL_GetRendererName(g_renderer);
    char info[256];
    snprintf(info, sizeof(info), "[UI] Launcher window ready (1920x1080, renderer=%s)", rname ? rname : "unknown");
    tml_ps5_log(info);

    SDL_SetRenderLogicalPresentation(g_renderer, 1920, 1080, SDL_LOGICAL_PRESENTATION_LETTERBOX);
    SDL_SetRenderDrawBlendMode(g_renderer, SDL_BLENDMODE_BLEND);
    SDL_SetRenderVSync(g_renderer, 1);
    SDL_StartTextInput(g_window);
    open_first_gamepad();

    g_open = true;
    return 0;
}

void tml_ui_close(void) {
    if (!g_open) return;
    tml_ps5_log("[UI] Closing launcher UI cleanly to hand off RADV display plane...");
    if (g_window) {
        SDL_StopTextInput(g_window);
    }
    if (g_gamepad) {
        SDL_CloseGamepad(g_gamepad);
        g_gamepad = NULL;
    }
    if (g_renderer) {
        SDL_DestroyRenderer(g_renderer);
        g_renderer = NULL;
    }
    if (g_window) {
        SDL_DestroyWindow(g_window);
        g_window = NULL;
    }
    SDL_Quit();
    g_open = false;
    tml_ps5_log("[UI] Launcher SDL3 shut down.");
}

void tml_ui_set_state(const char *steam_status,
                      const char *terraria_status,
                      const char *tml_status,
                      const char *action_msg,
                      float progress,
                      int flags) {
    pthread_mutex_lock(&g_lock);
    copy_str(g_state.steam_status, sizeof(g_state.steam_status), steam_status);
    copy_str(g_state.terraria_status, sizeof(g_state.terraria_status), terraria_status);
    copy_str(g_state.tml_status, sizeof(g_state.tml_status), tml_status);
    copy_str(g_state.action_msg, sizeof(g_state.action_msg), action_msg);
    if (progress < 0.0f) progress = 0.0f;
    if (progress > 1.0f) progress = 1.0f;
    g_state.progress = progress;
    g_state.flags = flags;
    pthread_mutex_unlock(&g_lock);
}

void tml_ui_set_qr(const uint8_t *modules, int size) {
    pthread_mutex_lock(&g_lock);
    if (!modules || size <= 0 || size > QR_MAX_DIM) {
        g_state.qr_size = 0;
    } else {
        g_state.qr_size = size;
        memcpy(g_state.qr_bits, modules, (size_t)(size * size));
    }
    pthread_mutex_unlock(&g_lock);
}

void tml_ui_push_log(const char *line) {
    if (!line) return;
    pthread_mutex_lock(&g_lock);
    int idx = (g_state.log_head + g_state.log_count) % LOG_RING_CAP;
    if (g_state.log_count == LOG_RING_CAP) {
        g_state.log_head = (g_state.log_head + 1) % LOG_RING_CAP;
    } else {
        g_state.log_count++;
    }
    copy_str(g_state.logs[idx], LOG_LINE_MAX, line);
    pthread_mutex_unlock(&g_lock);
}

static int trigger_left_button(int idx, int flags) {
    switch (idx) {
        case 0: return (flags & UI_FLAG_STEAM_LOGGED_IN) ? UI_ACTION_STEAM_LOGOUT : UI_ACTION_STEAM_QR;
        case 1: return (flags & UI_FLAG_STEAM_LOGGED_IN) ? UI_ACTION_NONE : UI_ACTION_STEAM_CREDS;
        case 2: return UI_ACTION_DOWNLOAD_TERR;
        case 3: return UI_ACTION_DOWNLOAD_TML;
        case 4: return UI_ACTION_LAUNCH;
        default: return UI_ACTION_NONE;
    }
}

static int handle_events(int flags, char *out_buf, int buf_sz) {
    int action = UI_ACTION_NONE;
    bool creds_modal = (flags & UI_FLAG_CREDS_MODAL) != 0;
    bool guard_modal = (flags & UI_FLAG_GUARD_MODAL) != 0;

    if ((flags & UI_FLAG_CREDS_MODAL) && !(g_last_flags & UI_FLAG_CREDS_MODAL)) {
        g_pass_buf[0] = '\0';
        g_modal_field = g_user_buf[0] ? 1 : 0;
    }
    if ((flags & UI_FLAG_GUARD_MODAL) && !(g_last_flags & UI_FLAG_GUARD_MODAL)) {
        g_guard_buf[0] = '\0';
        g_modal_field = 0;
    }
    g_last_flags = flags;

    SDL_Event ev;
    while (SDL_PollEvent(&ev)) {
        switch (ev.type) {
            case SDL_EVENT_QUIT:
                return UI_ACTION_QUIT;

            case SDL_EVENT_GAMEPAD_ADDED:
                open_first_gamepad();
                break;

            case SDL_EVENT_MOUSE_MOTION:
                g_mouse_x = ev.motion.x;
                g_mouse_y = ev.motion.y;
                g_mouse_seen = true;
                g_hover_btn = -1;
                if (!creds_modal && !guard_modal) {
                    for (int i = 0; i < 5; i++) {
                        if (pt_in_rect(g_mouse_x, g_mouse_y, kBtnRects[i])) {
                            g_hover_btn = i;
                            g_focus_btn = i;
                            break;
                        }
                    }
                }
                break;

            case SDL_EVENT_MOUSE_BUTTON_DOWN:
                if (ev.button.button == SDL_BUTTON_LEFT && ev.button.down) {
                    float mx = ev.button.x;
                    float my = ev.button.y;
                    g_mouse_x = mx;
                    g_mouse_y = my;
                    g_mouse_seen = true;

                    if (creds_modal) {
                        if (pt_in_rect(mx, my, kUserBox)) g_modal_field = 0;
                        else if (pt_in_rect(mx, my, kPassBox)) g_modal_field = 1;
                        else if (pt_in_rect(mx, my, kSubmitBtn)) {
                            if (out_buf && buf_sz > 2) {
                                snprintf(out_buf, (size_t)buf_sz, "%s\n%s", g_user_buf, g_pass_buf);
                            }
                            action = UI_ACTION_STEAM_CREDS;
                        } else if (pt_in_rect(mx, my, kCancelBtn)) {
                            action = UI_ACTION_CANCEL;
                        }
                    } else if (guard_modal) {
                        if (pt_in_rect(mx, my, kGuardBox)) g_modal_field = 0;
                        else if (pt_in_rect(mx, my, kSubmitBtn)) {
                            if (out_buf && buf_sz > 0) copy_str(out_buf, (size_t)buf_sz, g_guard_buf);
                            action = UI_ACTION_STEAM_GUARD;
                        } else if (pt_in_rect(mx, my, kCancelBtn)) {
                            action = UI_ACTION_CANCEL;
                        }
                    } else {
                        for (int i = 0; i < 5; i++) {
                            if (pt_in_rect(mx, my, kBtnRects[i])) {
                                g_focus_btn = i;
                                action = trigger_left_button(i, flags);
                                break;
                            }
                        }
                        if (flags & UI_FLAG_QR_ACTIVE) {
                            if (pt_in_rect(mx, my, kQrCancelBtn)) action = UI_ACTION_CANCEL;
                        }
                    }
                }
                break;

            case SDL_EVENT_TEXT_INPUT:
                if (creds_modal) {
                    if (g_modal_field == 0) append_text_safe(g_user_buf, sizeof(g_user_buf), ev.text.text);
                    else if (g_modal_field == 1) append_text_safe(g_pass_buf, sizeof(g_pass_buf), ev.text.text);
                } else if (guard_modal && g_modal_field == 0) {
                    append_text_safe(g_guard_buf, sizeof(g_guard_buf), ev.text.text);
                }
                break;

            case SDL_EVENT_KEY_DOWN: {
                SDL_Scancode sc = ev.key.scancode;
                if (creds_modal) {
                    if (sc == SDL_SCANCODE_ESCAPE) action = UI_ACTION_CANCEL;
                    else if (sc == SDL_SCANCODE_TAB || sc == SDL_SCANCODE_DOWN) g_modal_field = (g_modal_field + 1) % 4;
                    else if (sc == SDL_SCANCODE_UP) g_modal_field = (g_modal_field + 3) % 4;
                    else if (sc == SDL_SCANCODE_BACKSPACE) {
                        if (g_modal_field == 0) pop_char_utf8(g_user_buf);
                        else if (g_modal_field == 1) pop_char_utf8(g_pass_buf);
                    } else if (sc == SDL_SCANCODE_RETURN || sc == SDL_SCANCODE_KP_ENTER) {
                        if (g_modal_field == 0) g_modal_field = 1;
                        else if (g_modal_field == 3) action = UI_ACTION_CANCEL;
                        else {
                            if (out_buf && buf_sz > 2) {
                                snprintf(out_buf, (size_t)buf_sz, "%s\n%s", g_user_buf, g_pass_buf);
                            }
                            action = UI_ACTION_STEAM_CREDS;
                        }
                    }
                } else if (guard_modal) {
                    if (sc == SDL_SCANCODE_ESCAPE) action = UI_ACTION_CANCEL;
                    else if (sc == SDL_SCANCODE_BACKSPACE) pop_char_utf8(g_guard_buf);
                    else if (sc == SDL_SCANCODE_RETURN || sc == SDL_SCANCODE_KP_ENTER) {
                        if (out_buf && buf_sz > 0) copy_str(out_buf, (size_t)buf_sz, g_guard_buf);
                        action = UI_ACTION_STEAM_GUARD;
                    }
                } else {
                    if (sc == SDL_SCANCODE_UP) g_focus_btn = (g_focus_btn + 4) % 5;
                    else if (sc == SDL_SCANCODE_DOWN || sc == SDL_SCANCODE_TAB) g_focus_btn = (g_focus_btn + 1) % 5;
                    else if (sc == SDL_SCANCODE_RETURN || sc == SDL_SCANCODE_KP_ENTER || sc == SDL_SCANCODE_SPACE) {
                        action = trigger_left_button(g_focus_btn, flags);
                    } else if (sc == SDL_SCANCODE_ESCAPE) {
                        if (flags & (UI_FLAG_QR_ACTIVE | UI_FLAG_BUSY)) action = UI_ACTION_CANCEL;
                    } else if (sc == SDL_SCANCODE_1) action = trigger_left_button(0, flags);
                    else if (sc == SDL_SCANCODE_2) action = trigger_left_button(1, flags);
                    else if (sc == SDL_SCANCODE_3) action = trigger_left_button(2, flags);
                    else if (sc == SDL_SCANCODE_4) action = trigger_left_button(3, flags);
                    else if (sc == SDL_SCANCODE_5) action = trigger_left_button(4, flags);
                }
                break;
            }

            case SDL_EVENT_GAMEPAD_BUTTON_DOWN:
                if (ev.gbutton.down) {
                    Uint8 b = ev.gbutton.button;
                    if (b == SDL_GAMEPAD_BUTTON_DPAD_UP) {
                        if (creds_modal) g_modal_field = (g_modal_field + 3) % 4;
                        else g_focus_btn = (g_focus_btn + 4) % 5;
                    } else if (b == SDL_GAMEPAD_BUTTON_DPAD_DOWN) {
                        if (creds_modal) g_modal_field = (g_modal_field + 1) % 4;
                        else g_focus_btn = (g_focus_btn + 1) % 5;
                    } else if (b == SDL_GAMEPAD_BUTTON_SOUTH) {
                        if (creds_modal) {
                            if (g_modal_field == 3) action = UI_ACTION_CANCEL;
                            else {
                                if (out_buf && buf_sz > 2) {
                                    snprintf(out_buf, (size_t)buf_sz, "%s\n%s", g_user_buf, g_pass_buf);
                                }
                                action = UI_ACTION_STEAM_CREDS;
                            }
                        } else if (guard_modal) {
                            if (out_buf && buf_sz > 0) copy_str(out_buf, (size_t)buf_sz, g_guard_buf);
                            action = UI_ACTION_STEAM_GUARD;
                        } else {
                            action = trigger_left_button(g_focus_btn, flags);
                        }
                    } else if (b == SDL_GAMEPAD_BUTTON_EAST) {
                        action = UI_ACTION_CANCEL;
                    } else if (b == SDL_GAMEPAD_BUTTON_START) {
                        if ((flags & UI_FLAG_TERRARIA_INSTALLED) && (flags & UI_FLAG_TML_INSTALLED)) {
                            action = UI_ACTION_LAUNCH;
                        }
                    }
                }
                break;

            default:
                break;
        }
    }
    return action;
}

static void render_status_card(SDL_Renderer *r, float y, const char *label,
                               const char *value, bool ok, bool warn) {
    draw_rect_fill(r, 72.0f, y, 640.0f, 80.0f, 22, 30, 48, 240);
    draw_rect_border(r, 72.0f, y, 640.0f, 80.0f, 2.0f, 52, 74, 110, 255);
    /* Indicator pill */
    if (ok) draw_rect_fill(r, 88.0f, y + 26.0f, 16.0f, 28.0f, 76, 205, 118, 255);
    else if (warn) draw_rect_fill(r, 88.0f, y + 26.0f, 16.0f, 28.0f, 245, 170, 56, 255);
    else draw_rect_fill(r, 88.0f, y + 26.0f, 16.0f, 28.0f, 110, 128, 158, 255);

    draw_text_scaled(r, 120.0f, y + 14.0f, 2.0f, 160, 185, 225, label);
    draw_text_clipped(r, 120.0f, y + 44.0f, 2.0f, 34,
                      ok ? 120 : 235, ok ? 235 : 240, ok ? 150 : 250, value);
}

static void render_button(SDL_Renderer *r, int idx, const char *label,
                          bool enabled, bool accent_green) {
    SDL_FRect rc = kBtnRects[idx];
    bool active = (g_focus_btn == idx || g_hover_btn == idx);

    Uint8 br = 30, bg = 42, bb = 66;
    if (accent_green && enabled) { br = 30; bg = 108; bb = 64; }
    else if (!enabled) { br = 22; bg = 28; bb = 40; }
    if (active && enabled) {
        br = (Uint8)(br + 24);
        bg = (Uint8)(bg + 30);
        bb = (Uint8)(bb + 38);
    }

    draw_rect_fill(r, rc.x, rc.y, rc.w, rc.h, br, bg, bb, 255);
    if (active) draw_rect_border(r, rc.x, rc.y, rc.w, rc.h, 3.0f, 95, 200, 255, 255);
    else if (accent_green && enabled) draw_rect_border(r, rc.x, rc.y, rc.w, rc.h, 2.0f, 100, 220, 138, 255);
    else draw_rect_border(r, rc.x, rc.y, rc.w, rc.h, 2.0f, 58, 82, 122, 255);

    float ty = rc.y + (rc.h - 16.0f) * 0.5f;
    Uint8 tr = enabled ? 240 : 120;
    Uint8 tg = enabled ? 246 : 132;
    Uint8 tb = enabled ? 255 : 150;
    draw_text_scaled(r, rc.x + 26.0f, ty, 2.0f, tr, tg, tb, label);
}

static void render_frame(const UiState *st) {
    SDL_Renderer *r = g_renderer;
    int flags = st->flags;
    bool steam_ok = (flags & UI_FLAG_STEAM_LOGGED_IN) != 0;
    bool terr_ok = (flags & UI_FLAG_TERRARIA_INSTALLED) != 0;
    bool tml_ok = (flags & UI_FLAG_TML_INSTALLED) != 0;
    bool busy = (flags & UI_FLAG_BUSY) != 0;
    bool qr_active = (flags & UI_FLAG_QR_ACTIVE) != 0;
    bool creds_modal = (flags & UI_FLAG_CREDS_MODAL) != 0;
    bool guard_modal = (flags & UI_FLAG_GUARD_MODAL) != 0;
    bool can_launch = terr_ok && tml_ok && !busy;

    /* Deep slate night-sky background with subtle top band */
    draw_rect_fill(r, 0, 0, 1920, 1080, 13, 18, 30, 255);
    draw_rect_fill(r, 0, 0, 1920, 124, 18, 26, 44, 255);
    draw_rect_fill(r, 0, 124, 1920, 3, 64, 168, 224, 255);

    /* Header */
    draw_text_scaled(r, 72.0f, 34.0f, 4.0f, 235, 244, 255, "tModLoader PS5");
    draw_text_scaled(r, 74.0f, 84.0f, 2.0f, 130, 182, 226,
                     "Bring-Your-Own-Game Steam Launcher  |  CoreCLR 12 + RADV Vulkan");
    draw_text_scaled(r, 1460.0f, 52.0f, 2.0f, 140, 162, 196, "USB KBM + DualSense");

    /* Left column: status cards */
    render_status_card(r, 154.0f, "STEAM ACCOUNT", st->steam_status, steam_ok, busy && !steam_ok);
    render_status_card(r, 246.0f, "TERRARIA CONTENT (APPID 105600)", st->terraria_status, terr_ok, !terr_ok && steam_ok);
    render_status_card(r, 338.0f, "tMODLOADER RUNTIME", st->tml_status, tml_ok, !tml_ok);

    /* Left column: action buttons */
    render_button(r, 0, steam_ok ? "[1] Sign Out of Steam" : "[1] Sign in with Steam QR", !busy || steam_ok, false);
    render_button(r, 1, "[2] Sign in with Username / Password", !steam_ok && !busy, false);
    render_button(r, 2, terr_ok ? "[3] Re-download / Verify Terraria" : "[3] Download Terraria from Steam", steam_ok && !busy, false);
    render_button(r, 3, tml_ok ? "[4] Update / Repair tModLoader" : "[4] Download tModLoader", !busy, false);
    render_button(r, 4, can_launch ? "[5] LAUNCH tModLoader" : "[5] LAUNCH tModLoader (Needs Terraria + tML)", can_launch, can_launch);

    /* Right column: main interactive panel */
    draw_rect_fill(r, 752.0f, 154.0f, 1096.0f, 694.0f, 20, 27, 42, 242);
    draw_rect_border(r, 752.0f, 154.0f, 1096.0f, 694.0f, 2.0f, 52, 74, 110, 255);

    if (creds_modal) {
        draw_text_scaled(r, 800.0f, 204.0f, 3.0f, 238, 246, 255, "Steam Sign-In (USB Keyboard)");
        draw_text_scaled(r, 800.0f, 256.0f, 2.0f, 148, 174, 212,
                         "Type with your USB keyboard. Tab/Up/Down switches fields. Enter submits.");

        draw_text_scaled(r, 800.0f, 306.0f, 2.0f, 180, 205, 238, "Steam Username:");
        draw_rect_fill(r, kUserBox.x, kUserBox.y, kUserBox.w, kUserBox.h, 12, 16, 26, 255);
        draw_rect_border(r, kUserBox.x, kUserBox.y, kUserBox.w, kUserBox.h,
                         g_modal_field == 0 ? 3.0f : 2.0f,
                         g_modal_field == 0 ? 95 : 64, g_modal_field == 0 ? 200 : 88, g_modal_field == 0 ? 255 : 126, 255);
        draw_text_scaled(r, kUserBox.x + 20.0f, kUserBox.y + 24.0f, 2.0f, 242, 248, 255, g_user_buf);

        draw_text_scaled(r, 800.0f, 432.0f, 2.0f, 180, 205, 238, "Steam Password:");
        draw_rect_fill(r, kPassBox.x, kPassBox.y, kPassBox.w, kPassBox.h, 12, 16, 26, 255);
        draw_rect_border(r, kPassBox.x, kPassBox.y, kPassBox.w, kPassBox.h,
                         g_modal_field == 1 ? 3.0f : 2.0f,
                         g_modal_field == 1 ? 95 : 64, g_modal_field == 1 ? 200 : 88, g_modal_field == 1 ? 255 : 126, 255);
        char masked[128];
        size_t plen = strlen(g_pass_buf);
        if (plen >= sizeof(masked)) plen = sizeof(masked) - 1;
        memset(masked, '*', plen);
        masked[plen] = '\0';
        draw_text_scaled(r, kPassBox.x + 20.0f, kPassBox.y + 24.0f, 2.0f, 242, 248, 255, masked);

        draw_rect_fill(r, kSubmitBtn.x, kSubmitBtn.y, kSubmitBtn.w, kSubmitBtn.h, 36, 120, 74, 255);
        draw_rect_border(r, kSubmitBtn.x, kSubmitBtn.y, kSubmitBtn.w, kSubmitBtn.h,
                         g_modal_field == 2 ? 3.0f : 2.0f, 110, 230, 150, 255);
        draw_text_scaled(r, kSubmitBtn.x + 74.0f, kSubmitBtn.y + 26.0f, 2.0f, 245, 255, 248, "Sign In");

        draw_rect_fill(r, kCancelBtn.x, kCancelBtn.y, kCancelBtn.w, kCancelBtn.h, 52, 62, 86, 255);
        draw_rect_border(r, kCancelBtn.x, kCancelBtn.y, kCancelBtn.w, kCancelBtn.h,
                         g_modal_field == 3 ? 3.0f : 2.0f, 130, 150, 185, 255);
        draw_text_scaled(r, kCancelBtn.x + 92.0f, kCancelBtn.y + 26.0f, 2.0f, 235, 240, 250, "Cancel");

        if (st->action_msg[0]) {
            draw_text_clipped(r, 800.0f, 692.0f, 2.0f, 60, 250, 210, 120, st->action_msg);
        }
    } else if (guard_modal) {
        draw_text_scaled(r, 800.0f, 224.0f, 3.0f, 238, 246, 255, "Steam Guard Code");
        draw_text_scaled(r, 800.0f, 286.0f, 2.0f, 168, 198, 236, st->action_msg);
        draw_rect_fill(r, kGuardBox.x, kGuardBox.y, kGuardBox.w, kGuardBox.h, 12, 16, 26, 255);
        draw_rect_border(r, kGuardBox.x, kGuardBox.y, kGuardBox.w, kGuardBox.h, 3.0f, 95, 200, 255, 255);
        draw_text_scaled(r, kGuardBox.x + 24.0f, kGuardBox.y + 26.0f, 2.0f, 245, 250, 255, g_guard_buf);

        draw_rect_fill(r, kSubmitBtn.x, kSubmitBtn.y, kSubmitBtn.w, kSubmitBtn.h, 36, 120, 74, 255);
        draw_text_scaled(r, kSubmitBtn.x + 88.0f, kSubmitBtn.y + 26.0f, 2.0f, 245, 255, 248, "Submit");
        draw_rect_fill(r, kCancelBtn.x, kCancelBtn.y, kCancelBtn.w, kCancelBtn.h, 52, 62, 86, 255);
        draw_text_scaled(r, kCancelBtn.x + 92.0f, kCancelBtn.y + 26.0f, 2.0f, 235, 240, 250, "Cancel");
    } else if (qr_active && st->qr_size > 0) {
        draw_text_scaled(r, 800.0f, 194.0f, 3.0f, 238, 246, 255, "Scan with Steam Mobile App");
        draw_text_scaled(r, 800.0f, 244.0f, 2.0f, 152, 184, 224,
                         "Open Steam App -> Guard -> Sign in with QR code (no typing needed!)");

        int sz = st->qr_size;
        int quiet = 4;
        int total_mod = sz + quiet * 2;
        int cell = 430 / total_mod;
        if (cell < 4) cell = 4;
        int card = total_mod * cell;
        float qx = 752.0f + (1096.0f - (float)card) * 0.5f;
        float qy = 296.0f;

        draw_rect_fill(r, qx, qy, (float)card, (float)card, 255, 255, 255, 255);
        SDL_SetRenderDrawColor(r, 0, 0, 0, 255);
        for (int row = 0; row < sz; row++) {
            for (int col = 0; col < sz; col++) {
                if (st->qr_bits[row * sz + col]) {
                    SDL_FRect m = {
                        qx + (float)((col + quiet) * cell),
                        qy + (float)((row + quiet) * cell),
                        (float)cell,
                        (float)cell
                    };
                    SDL_RenderFillRect(r, &m);
                }
            }
        }

        draw_text_clipped(r, 800.0f, 744.0f, 2.0f, 58, 128, 214, 255, st->action_msg);
        draw_rect_fill(r, kQrCancelBtn.x, kQrCancelBtn.y, kQrCancelBtn.w, kQrCancelBtn.h, 52, 62, 86, 255);
        draw_rect_border(r, kQrCancelBtn.x, kQrCancelBtn.y, kQrCancelBtn.w, kQrCancelBtn.h, 2.0f, 120, 142, 180, 255);
        draw_text_scaled(r, kQrCancelBtn.x + 28.0f, kQrCancelBtn.y + 15.0f, 2.0f, 235, 240, 250, "Cancel (Esc)");
    } else {
        draw_text_scaled(r, 800.0f, 204.0f, 3.0f, 238, 246, 255, "Setup Guide");
        draw_text_scaled(r, 800.0f, 274.0f, 2.0f, 120, 210, 255, "1. Sign in to Steam (own Terraria on Steam)");
        draw_text_scaled(r, 800.0f, 314.0f, 2.0f, 185, 204, 230, "   Press [1] for a scannable QR code on this screen,");
        draw_text_scaled(r, 800.0f, 344.0f, 2.0f, 185, 204, 230, "   or [2] to type username/password with USB keyboard.");

        draw_text_scaled(r, 800.0f, 404.0f, 2.0f, 120, 210, 255, "2. Download Terraria Content (AppID 105600)");
        draw_text_scaled(r, 800.0f, 444.0f, 2.0f, 185, 204, 230, "   Press [3] once signed in. Your Steam session is saved");
        draw_text_scaled(r, 800.0f, 474.0f, 2.0f, 185, 204, 230, "   locally in /data/tmodloader/steam_session.json.");

        draw_text_scaled(r, 800.0f, 534.0f, 2.0f, 120, 210, 255, "3. Launch tModLoader natively");
        draw_text_scaled(r, 800.0f, 574.0f, 2.0f, 185, 204, 230, "   Press [5] or Options/Start on DualSense once both");
        draw_text_scaled(r, 800.0f, 604.0f, 2.0f, 185, 204, 230, "   Terraria Content and tModLoader show green.");

        draw_text_scaled(r, 800.0f, 672.0f, 2.0f, 160, 182, 214,
                         "Controls: USB Mouse click | Arrows/Tab + Enter | 1-5");
        draw_text_scaled(r, 800.0f, 704.0f, 2.0f, 160, 182, 214,
                         "DualSense: D-Pad + Cross (select), Circle (cancel), Start (play)");

        draw_text_scaled(r, 800.0f, 764.0f, 2.0f, 140, 224, 166,
                         "Optional: Copy Players/Worlds/Mods via iPad PS5 Sync or FTP :2121");
    }

    /* Progress bar + status banner */
    draw_rect_fill(r, 72.0f, 868.0f, 1776.0f, 34.0f, 20, 27, 42, 255);
    draw_rect_border(r, 72.0f, 868.0f, 1776.0f, 34.0f, 2.0f, 52, 74, 110, 255);
    if (st->progress > 0.0f) {
        float pw = 1770.0f * st->progress;
        draw_rect_fill(r, 75.0f, 871.0f, pw, 28.0f, 56, 172, 232, 255);
    }
    if (st->action_msg[0]) {
        draw_text_clipped(r, 88.0f, 877.0f, 2.0f, 108, 245, 250, 255, st->action_msg);
    }

    /* Activity log panel */
    draw_rect_fill(r, 72.0f, 916.0f, 1776.0f, 136.0f, 16, 21, 34, 248);
    draw_rect_border(r, 72.0f, 916.0f, 1776.0f, 136.0f, 2.0f, 44, 62, 92, 255);
    for (int i = 0; i < st->log_count; i++) {
        int idx = (st->log_head + i) % LOG_RING_CAP;
        if (i >= 5) break;
        /* Show most recent 5 lines */
        int real_i = (st->log_count > 5) ? (st->log_count - 5 + i) : i;
        idx = (st->log_head + real_i) % LOG_RING_CAP;
        draw_text_clipped(r, 90.0f, 928.0f + (float)i * 23.0f, 1.5f, 144,
                          164, 188, 222, st->logs[idx]);
    }

    /* Software cursor for USB mouse over VK_KHR_display */
    if (g_mouse_seen) {
        float mx = g_mouse_x, my = g_mouse_y;
        draw_rect_fill(r, mx - 2.0f, my - 2.0f, 14.0f, 14.0f, 0, 0, 0, 220);
        draw_rect_fill(r, mx, my, 10.0f, 10.0f, 255, 255, 255, 255);
        draw_rect_fill(r, mx + 2.0f, my + 2.0f, 6.0f, 6.0f, 64, 188, 255, 255);
    }

    SDL_RenderPresent(r);
}

int tml_ui_poll_action(char *out_buf, int buf_sz) {
    if (!g_open || !g_renderer) return UI_ACTION_NONE;
    if (out_buf && buf_sz > 0) out_buf[0] = '\0';

    UiState snap;
    pthread_mutex_lock(&g_lock);
    snap = g_state;
    pthread_mutex_unlock(&g_lock);

    int action = handle_events(snap.flags, out_buf, buf_sz);
    render_frame(&snap);
    return action;
}
