/*
 * SDL3 native PS5 AudioOut driver (48 kHz, S16 stereo, 256-frame grain).
 */
#include "SDL_internal.h"

#ifdef SDL_AUDIO_DRIVER_PS5

#include "../SDL_sysaudio.h"
#include <stdint.h>

extern int32_t sceAudioOutInit(void);
extern int32_t sceAudioOutOpen(int32_t user, int32_t type, int32_t index,
                               uint32_t grain, uint32_t rate, uint32_t format);
extern int32_t sceAudioOutOutput(int32_t port, const void *samples);
extern int32_t sceAudioOutClose(int32_t port);

struct SDL_PrivateAudioData {
    int32_t port;
    Uint8  *mixbuf;
};

static bool PS5AUDIO_OpenDevice(SDL_AudioDevice *device) {
    device->hidden = (struct SDL_PrivateAudioData *)SDL_calloc(1, sizeof(*device->hidden));
    if (!device->hidden) return false;
    device->hidden->port = -1;

    device->spec.freq = 48000;
    device->spec.channels = 2;
    device->spec.format = SDL_AUDIO_S16;
    device->sample_frames = 256;
    SDL_UpdatedAudioDeviceFormat(device);

    device->hidden->mixbuf = (Uint8 *)SDL_aligned_alloc(64, device->buffer_size);
    if (!device->hidden->mixbuf) return false;
    SDL_memset(device->hidden->mixbuf, 0, device->buffer_size);

    (void)sceAudioOutInit();
    int32_t port = sceAudioOutOpen(0xff, 0, 0, 256, 48000, 1 /* S16 stereo */);
    if (port < 0) {
        return SDL_SetError("sceAudioOutOpen failed (0x%x)", (unsigned)port);
    }
    device->hidden->port = port;
    return true;
}

static bool PS5AUDIO_WaitDevice(SDL_AudioDevice *device) {
    (void)device;
    return true;
}

static bool PS5AUDIO_PlayDevice(SDL_AudioDevice *device, const Uint8 *buffer, int buflen) {
    (void)buflen;
    if (device->hidden && device->hidden->port >= 0) {
        (void)sceAudioOutOutput(device->hidden->port, buffer);
    }
    return true;
}

static Uint8 *PS5AUDIO_GetDeviceBuf(SDL_AudioDevice *device, int *buffer_size) {
    (void)buffer_size;
    return device->hidden ? device->hidden->mixbuf : NULL;
}

static void PS5AUDIO_CloseDevice(SDL_AudioDevice *device) {
    if (!device->hidden) return;
    if (device->hidden->port >= 0) {
        (void)sceAudioOutOutput(device->hidden->port, NULL);
        (void)sceAudioOutClose(device->hidden->port);
        device->hidden->port = -1;
    }
    if (device->hidden->mixbuf) {
        SDL_aligned_free(device->hidden->mixbuf);
        device->hidden->mixbuf = NULL;
    }
    SDL_free(device->hidden);
    device->hidden = NULL;
}

static bool PS5AUDIO_Init(SDL_AudioDriverImpl *impl) {
    impl->OpenDevice = PS5AUDIO_OpenDevice;
    impl->WaitDevice = PS5AUDIO_WaitDevice;
    impl->PlayDevice = PS5AUDIO_PlayDevice;
    impl->GetDeviceBuf = PS5AUDIO_GetDeviceBuf;
    impl->CloseDevice = PS5AUDIO_CloseDevice;
    impl->OnlyHasDefaultPlaybackDevice = true;
    return true;
}

AudioBootStrap PS5AUDIO_bootstrap = {
    "ps5",
    "PlayStation 5 libSceAudioOut driver",
    PS5AUDIO_Init,
    false,
    false
};

#endif /* SDL_AUDIO_DRIVER_PS5 */
