// JSPEED DeckLink bridge: a small C API over the Blackmagic DeckLink SDK,
// so the C# app can drive an UltraStudio / DeckLink output on Windows and macOS.
#pragma once

#ifdef _WIN32
#define SPD_API extern "C" __declspec(dllexport)
#else
#define SPD_API extern "C" __attribute__((visibility("default")))
#endif

// Finds DeckLink devices that can output video. Returns the device count,
// or -1 when the Blackmagic Desktop Video driver isn't installed.
SPD_API int spd_init(void);

SPD_API int spd_device_name(int device, char* buffer, int length);

// Display modes the device can output as 8-bit BGRA.
SPD_API int spd_mode_count(int device);
SPD_API int spd_mode_info(int device, int mode, char* name, int nameLength,
                          int* width, int* height, long long* frameDuration,
                          long long* timeScale, unsigned int* modeId);

// Output slots: 0 is the program output, 1 the test pattern. Each runs on its own device.

// Starts scheduled playback on a slot. audio != 0 also enables 48 kHz stereo embedded audio
// (silence until spd_slot_set_tone). Returns 0 on success, otherwise an error code (see .cpp).
SPD_API int spd_slot_start(int slot, int device, unsigned int modeId, int audio);

// Hands over the newest frame; it is copied, and repeated until the next one arrives.
SPD_API void spd_slot_submit(int slot, const unsigned char* bgra, int width, int height, int rowBytes);

SPD_API void spd_slot_stop(int slot);

// Frames the hardware reported as late or dropped since the slot started.
SPD_API long long spd_slot_late_frames(int slot);

// 1 when the slot is sending audio (the device accepted it).
SPD_API int spd_slot_has_audio(int slot);

// mode 0 silence, 1 continuous tone, 2 tone with a 250 ms left-channel cut every 3 s.
SPD_API void spd_slot_set_tone(int slot, int mode, double frequency, double levelDbfs);

// Single-output calls from earlier versions; they act on slot 0.
SPD_API int spd_start(int device, unsigned int modeId);
SPD_API void spd_submit(const unsigned char* bgra, int width, int height, int rowBytes);
SPD_API void spd_stop(void);
SPD_API long long spd_late_frames(void);

SPD_API void spd_shutdown(void);
