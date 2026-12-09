#pragma once

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef void (*TmlIosLogCallback)(int priority, const char* message);
typedef void (*TmlIosStatusCallback)(const char* title, const char* detail, int progress_percent);
typedef void (*TmlIosHideStatusCallback)(void);
typedef void (*TmlIosToastCallback)(const char* message, int long_duration);
typedef void (*TmlIosOrientationCallback)(int landscape);

// Register UI callbacks from Swift/Obj-C++ launcher shell.
void tml_ios_set_callbacks(
    TmlIosLogCallback log_cb,
    TmlIosStatusCallback status_cb,
    TmlIosHideStatusCallback hide_status_cb,
    TmlIosToastCallback toast_cb);

void tml_ios_set_orientation_callback(TmlIosOrientationCallback orientation_cb);
int tml_pocket_bridge_set_orientation(int landscape);

int tml_converter_synthetic_smoke(const char *scratch_path);
int tml_prepare_ios_sounds(const char *workspace, const char *output,
    int (*progress)(const char *phase, int completed, int total, void *context),
    void *context, char *error, size_t error_size);
int tml_prepare_ios_art(const char *workspace, const char *layout, const char *output,
    int (*progress)(const char *phase, int completed, int total, void *context),
    void *context, char *error, size_t error_size);
int tml_prepare_ios_music(const char *workspace, const char *output,
    int (*progress)(const char *phase, int completed, int total, void *context),
    void *context, char *error, size_t error_size);

// JIT, runtime & memory diagnostics.
void tml_ios_set_display_size(int32_t width, int32_t height);
int tml_ios_is_jit_enabled(void);
int tml_ios_is_coreclr_initialized(void);
uint64_t tml_ios_available_memory_bytes(void);
uint64_t tml_ios_physical_memory_bytes(void);
int tml_pocket_bridge_recent_process_pss_kib(void);

// CoreCLR launch entry points.
// interp_mode: 0 = full RyuJIT (requires JIT), 3 = pure CoreCLR interpreter fallback.
// phase: 0 = managed core, 1 = graphics/audio, 2 = hooks.
int tml_ios_run_selftest(
    const char* app_bundle_dir,
    const char* docs_dir,
    const char* cache_dir,
    int interp_mode,
    int phase);

void tml_ios_runtime_checkpoint(const char* stage);

// Cold startup runs on the UIKit thread. Use qualification=1 for the system-test log.
int tml_ios_prepare_runtime(
    const char* app_bundle_dir, const char* docs_dir, const char* cache_dir, int interp_mode, int qualification);

// After cold startup, prepare managed game assemblies on a worker without entering SDL.
// The following launch consumes this preparation once on the UIKit thread.
int tml_ios_prepare_game(
    const char* app_bundle_dir,
    const char* docs_dir,
    const char* cache_dir,
    const char* tml_assembly_path,
    const char* terraria_content_dir,
    int interp_mode);

int tml_ios_launch_game(
    const char* app_bundle_dir,
    const char* docs_dir,
    const char* cache_dir,
    const char* tml_assembly_path,
    const char* terraria_content_dir,
    int interp_mode);

const char* tml_ios_last_error(void);
void tml_ios_set_launch_error(const char* message);

// Managed log sink (called by MobileLauncher.Host).
void tml_pocket_managed_log(int priority, const char* message);

// Native UIKit virtual touch controls overlay for No-JIT mode (-1=detach, 0=menu, 1=inventory, 2=gameplay).
// Returns 1 when attached/applied, 0 when the SDL window is not ready yet.
int tml_ios_set_nojit_touch_scene(int scene);

#ifdef __cplusplus
}
#endif
