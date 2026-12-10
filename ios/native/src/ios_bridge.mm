#import <CoreFoundation/CoreFoundation.h>
#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#import <mach/mach.h>
#import <os/log.h>
#import <os/proc.h>

#include <SDL3/SDL.h>

#include "ios_host.h"
#include "ios_keyboard_request.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <deque>
#include <mutex>
#include <string>

// Provided by the pinned SDL UIKit backend patch. These reuse its sole
// UITextField and its normal SDL text/composition/backspace event translation.
extern "C" bool tml_ios_sdl_text_input_focused(SDL_Window* window);
extern "C" bool tml_ios_sdl_set_text_input_focused(SDL_Window* window, bool focused);

namespace {

struct TmlPocketAndroidEvent {
    std::int32_t kind;
    std::int32_t action;
    std::int64_t timestamp_nanos;
    std::int32_t key_code;
    std::int32_t pointer_id;
    float x;
    float y;
    std::int32_t pressed;
    std::int32_t focused;
    std::int32_t paused;
    std::int32_t request_code;
    std::int32_t granted;
    const char* text;
};

struct QueuedEvent {
    TmlPocketAndroidEvent raw;
    std::string owned_text;
};

std::mutex g_cb_mutex;
TmlIosLogCallback g_log_cb = nullptr;
TmlIosStatusCallback g_status_cb = nullptr;
TmlIosHideStatusCallback g_hide_status_cb = nullptr;
TmlIosToastCallback g_toast_cb = nullptr;
TmlIosOrientationCallback g_orientation_cb = nullptr;

std::mutex g_event_mutex;
std::deque<QueuedEvent> g_events;
std::string g_last_polled_text;
std::string g_clipboard_buf;

std::atomic<std::int64_t> g_display_size{0};
std::atomic<int> g_back_pressed{0};
std::atomic<int> g_keyboard_requested{0};

// Accessed only on the UIKit thread, including delayed responder retries.
TmlIosKeyboardRequest g_keyboard_request;
bool g_updating_keyboard = false;

struct KeyboardUpdateScope {
    KeyboardUpdateScope() { g_updating_keyboard = true; }
    ~KeyboardUpdateScope() { g_updating_keyboard = false; }
};

void observe_keyboard_dismissal() {
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        [[NSNotificationCenter defaultCenter] addObserverForName:UIKeyboardWillHideNotification
            object:nil queue:[NSOperationQueue mainQueue] usingBlock:^(NSNotification*) {
                // Respect UIKit's hide key and focus changes. A delayed show
                // retry must not reopen a keyboard the user just dismissed.
                if (!g_updating_keyboard) g_keyboard_request.cancel();
            }];
    });
}

os_log_t ios_logger() {
    static os_log_t logger = os_log_create("app.com.tmlpocket.ios", "coreclr");
    return logger;
}

void pump_ui_briefly_if_main() {
    if ([NSThread isMainThread]) {
        CFRunLoopRunInMode(kCFRunLoopDefaultMode, 0.002, true);
    }
}

int64_t monotonic_nanos() {
    using namespace std::chrono;
    return duration_cast<nanoseconds>(steady_clock::now().time_since_epoch()).count();
}

void enqueue_text_event(int request_code, const char* text) {
    QueuedEvent item{};
    item.raw.kind = 1; // AndroidInputEventKind.Text
    item.raw.timestamp_nanos = monotonic_nanos();
    item.raw.request_code = request_code;
    if (text) {
        item.owned_text = text;
    }
    std::lock_guard lock(g_event_mutex);
    g_events.push_back(std::move(item));
}

UIViewController* find_top_view_controller() {
    UIWindow* keyWindow = nil;
    for (UIScene* scene in [UIApplication sharedApplication].connectedScenes) {
        if (![scene isKindOfClass:[UIWindowScene class]]) {
            continue;
        }
        UIWindowScene* ws = (UIWindowScene*)scene;
        for (UIWindow* win in ws.windows) {
            if (win.isKeyWindow) {
                keyWindow = win;
                break;
            }
            if (!keyWindow && !win.hidden) {
                keyWindow = win;
            }
        }
        if (keyWindow) {
            break;
        }
    }
    UIViewController* vc = keyWindow.rootViewController;
    while (vc.presentedViewController != nil) {
        vc = vc.presentedViewController;
    }
    return vc;
}

SDL_Window* find_active_sdl_window() {
    SDL_Window* win = SDL_GetKeyboardFocus();
    if (win) {
        return win;
    }
    int count = 0;
    SDL_Window** windows = SDL_GetWindows(&count);
    if (windows) {
        if (count > 0) {
            win = windows[0];
        }
        SDL_free(windows);
    }
    return win;
}

TmlIosKeyboardObservation observe_keyboard(SDL_Window* window) {
    if (!window) return {};
    return {
        true,
        SDL_TextInputActive(window),
        SDL_EventEnabled(SDL_EVENT_TEXT_INPUT) && SDL_EventEnabled(SDL_EVENT_TEXT_EDITING),
        tml_ios_sdl_text_input_focused(window),
        SDL_ScreenKeyboardShown(window)
    };
}

void apply_keyboard_request(std::uint64_t serial) {
    if (!g_keyboard_request.is_pending(serial)) return;

    SDL_Window* window = find_active_sdl_window();
    auto observed = observe_keyboard(window);
    const auto action = g_keyboard_request.next(serial, observed);
    if (action == TmlIosKeyboardAction::None) {
        if (g_keyboard_request.wants_visible() && observed.keyboard_visible)
            tml_pocket_managed_log(4, "[iOS IME] Software keyboard visible; SDL text input is ready.");
        return;
    }

    if (action == TmlIosKeyboardAction::Hide) {
        KeyboardUpdateScope updating;
        SDL_StopTextInput(window);
        // SDL_StopTextInput skips its platform callback if text_input_active was
        // already cleared. A stale UIKit responder must still be dismissed.
        if (!observed.text_input_active || tml_ios_sdl_text_input_focused(window))
            tml_ios_sdl_set_text_input_focused(window, false);
        tml_pocket_managed_log(4, "[iOS IME] Keyboard dismissed.");
        return;
    }

    if (action == TmlIosKeyboardAction::TimedOut) {
        // Hardware keyboards intentionally keep text focus without a software
        // keyboard. Preserve that session instead of repeatedly resetting it.
        tml_pocket_managed_log(observed.responder_focused ? 4 : 5,
            observed.responder_focused
                ? "[iOS IME] Text responder active; software keyboard is not presented."
                : "[iOS IME] Keyboard could not acquire the SDL text responder; tap KB to retry.");
        return;
    }

    if (action == TmlIosKeyboardAction::Show) {
        KeyboardUpdateScope updating;
        // sdl2-compat's SDL_StopTextInput also disables events globally. Restore
        // both event types before reusing SDL's text field.
        SDL_SetEventEnabled(SDL_EVENT_TEXT_INPUT, true);
        SDL_SetEventEnabled(SDL_EVENT_TEXT_EDITING, true);
        const auto props = SDL_GetWindowProperties(window);
        UIWindow* uiWindow = (__bridge UIWindow*)SDL_GetPointerProperty(
            props, SDL_PROP_WINDOW_UIKIT_WINDOW_POINTER, nullptr);
        if (uiWindow && !uiWindow.isKeyWindow) [uiWindow makeKeyAndVisible];

        bool started = true;
        if (!SDL_TextInputActive(window)) {
            const auto input_props = SDL_CreateProperties();
            SDL_SetNumberProperty(input_props, SDL_PROP_TEXTINPUT_TYPE_NUMBER, SDL_TEXTINPUT_TYPE_TEXT);
            SDL_SetNumberProperty(input_props, SDL_PROP_TEXTINPUT_CAPITALIZATION_NUMBER, SDL_CAPITALIZE_NONE);
            SDL_SetBooleanProperty(input_props, SDL_PROP_TEXTINPUT_AUTOCORRECT_BOOLEAN, false);
            started = SDL_StartTextInputWithProperties(window, input_props);
            SDL_DestroyProperties(input_props);
        }
        // SDL_StartTextInput is idempotent for an active session, even if UIKit
        // lost focus when the Metal view replaced its initial SDL view.
        if (started && !tml_ios_sdl_text_input_focused(window))
            started = tml_ios_sdl_set_text_input_focused(window, true);
        if (!started) {
            const char* error = SDL_GetError();
            tml_pocket_managed_log(4, (std::string("[iOS IME] Waiting for SDL text responder: ") +
                (error && *error ? error : "UIKit view is not ready")).c_str());
        }
    }

    // UIKit attachment and keyboard animation complete on a later run-loop
    // turn. A later hide/toggle invalidates this serial before the retry runs.
    if (g_keyboard_request.is_pending(serial)) {
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 120 * NSEC_PER_MSEC),
            dispatch_get_main_queue(), ^{ apply_keyboard_request(serial); });
    }
}

} // namespace

extern "C" {

__attribute__((visibility("default"))) void tml_ios_set_callbacks(
    TmlIosLogCallback log_cb,
    TmlIosStatusCallback status_cb,
    TmlIosHideStatusCallback hide_status_cb,
    TmlIosToastCallback toast_cb) {
    std::lock_guard lock(g_cb_mutex);
    g_log_cb = log_cb;
    g_status_cb = status_cb;
    g_hide_status_cb = hide_status_cb;
    g_toast_cb = toast_cb;
}

__attribute__((visibility("default"))) void tml_ios_set_orientation_callback(
    TmlIosOrientationCallback orientation_cb) {
    std::lock_guard lock(g_cb_mutex);
    g_orientation_cb = orientation_cb;
}

__attribute__((visibility("default"))) uint64_t tml_ios_available_memory_bytes(void) {
    if (@available(iOS 13.0, *)) {
        return static_cast<uint64_t>(os_proc_available_memory());
    }
    return 0;
}

__attribute__((visibility("default"))) uint64_t tml_ios_physical_memory_bytes(void) {
    return static_cast<uint64_t>([NSProcessInfo processInfo].physicalMemory);
}

__attribute__((visibility("default"))) void tml_pocket_managed_log(int priority, const char* message) {
    if (!message) {
        return;
    }
    if (priority >= 6) {
        os_log_error(ios_logger(), "%{public}s", message);
    } else {
        os_log_info(ios_logger(), "%{public}s", message);
    }

    TmlIosLogCallback cb = nullptr;
    {
        std::lock_guard lock(g_cb_mutex);
        cb = g_log_cb;
    }
    if (cb) {
        cb(priority, message);
    }
}

__attribute__((visibility("default"))) int tml_pocket_bridge_open_url(const char* url) {
    if (!url || !*url) {
        return -1;
    }
    NSString* str = [NSString stringWithUTF8String:url];
    NSURL* nsurl = [NSURL URLWithString:str];
    if (!nsurl) {
        return -1;
    }
    dispatch_async(dispatch_get_main_queue(), ^{
        [[UIApplication sharedApplication] openURL:nsurl options:@{} completionHandler:nil];
    });
    return 0;
}

__attribute__((visibility("default"))) const char* tml_pocket_bridge_get_clipboard_text() {
    __block NSString* text = nil;
    if ([NSThread isMainThread]) {
        text = [UIPasteboard generalPasteboard].string;
    } else {
        dispatch_sync(dispatch_get_main_queue(), ^{
            text = [UIPasteboard generalPasteboard].string;
        });
    }
    if (!text) {
        return nullptr;
    }
    g_clipboard_buf = [text UTF8String];
    return g_clipboard_buf.c_str();
}

__attribute__((visibility("default"))) int tml_pocket_bridge_set_clipboard_text(const char* text) {
    if (!text) {
        return -1;
    }
    NSString* str = [NSString stringWithUTF8String:text];
    dispatch_async(dispatch_get_main_queue(), ^{
        [UIPasteboard generalPasteboard].string = str ?: @"";
    });
    return 0;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_set_orientation(int landscape) {
    TmlIosOrientationCallback cb = nullptr;
    {
        std::lock_guard lock(g_cb_mutex);
        cb = g_orientation_cb;
    }
    if (cb) {
        cb(landscape);
    }
    auto apply = ^{
        if (@available(iOS 16.0, *)) {
            UIInterfaceOrientationMask mask = landscape
                ? UIInterfaceOrientationMaskLandscape
                : UIInterfaceOrientationMaskAllButUpsideDown;
            UIWindowSceneGeometryPreferencesIOS* prefs =
                [[UIWindowSceneGeometryPreferencesIOS alloc] initWithInterfaceOrientations:mask];
            for (UIScene* scene in [UIApplication sharedApplication].connectedScenes) {
                if ([scene isKindOfClass:[UIWindowScene class]]) {
                    [(UIWindowScene*)scene requestGeometryUpdateWithPreferences:prefs errorHandler:nil];
                }
            }
        }
    };
    if ([NSThread isMainThread]) {
        apply();
    } else {
        dispatch_async(dispatch_get_main_queue(), apply);
    }
    return 0;
}

__attribute__((visibility("default"))) void tml_ios_set_display_size(int32_t width, int32_t height) {
    if (width <= 0 || height <= 0) {
        return;
    }
    // Preserve the landscape-normalized size expected by AndroidDisplayResolution.
    const auto w = std::max(width, height);
    const auto h = std::min(width, height);
    g_display_size.store((static_cast<int64_t>(w) << 32) | static_cast<uint32_t>(h));
}

__attribute__((visibility("default"))) std::int64_t tml_pocket_bridge_get_display_size() {
    // UIKit publishes the native size before managed startup. Managed or rendering
    // threads can read it without waiting for a UIKit thread servicing CoreCLR/SDL.
    return g_display_size.load();
}

__attribute__((visibility("default"))) int tml_pocket_bridge_set_fullscreen(int /*fullscreen*/) {
    return 0;
}

// Invoked by the UIKit overlay on the game thread. Explicit fallback input
// takes precedence over automatic native IME requests until the panel closes.
__attribute__((visibility("default"))) void tml_ios_suspend_system_keyboard(void) {
    auto apply = ^{
        g_keyboard_request.cancel();
        if (SDL_Window* window = find_active_sdl_window()) {
            KeyboardUpdateScope updating;
            SDL_StopTextInput(window);
            tml_ios_sdl_set_text_input_focused(window, false);
        }
    };
    if ([NSThread isMainThread]) apply();
    else dispatch_async(dispatch_get_main_queue(), apply);
}

__attribute__((visibility("default"))) int tml_pocket_bridge_set_ime_visible(int visible) {
    auto apply = ^{
        // Main.WritingText may flicker during focus changes; never tear down
        // a manually opened in-game keyboard or start a competing responder.
        if (tml_ios_fallback_keyboard_visible()) return;
        observe_keyboard_dismissal();
        apply_keyboard_request(g_keyboard_request.begin(visible != 0));
    };
    if ([NSThread isMainThread]) {
        apply();
    } else {
        dispatch_async(dispatch_get_main_queue(), apply);
    }
    return 0;
}

__attribute__((visibility("default"))) void tml_ios_toggle_keyboard(void) {
    auto apply = ^{
        observe_keyboard_dismissal();
        const auto observed = observe_keyboard(find_active_sdl_window());
        const auto serial = g_keyboard_request.toggle(observed.keyboard_visible);
        tml_pocket_managed_log(4, (std::string("[iOS IME] KB ") +
            (g_keyboard_request.wants_visible() ? "show" : "hide") +
            ": textActive=" + (observed.text_input_active ? "1" : "0") +
            ", responder=" + (observed.responder_focused ? "1" : "0") +
            ", visible=" + (observed.keyboard_visible ? "1" : "0")).c_str());
        apply_keyboard_request(serial);
    };
    if ([NSThread isMainThread]) apply();
    else dispatch_async(dispatch_get_main_queue(), apply);
}

__attribute__((visibility("default"))) int tml_pocket_bridge_show_toast(const char* message, int long_duration) {
    if (!message) {
        return 0;
    }
    tml_pocket_managed_log(4, (std::string("[Toast] ") + message).c_str());
    TmlIosToastCallback cb = nullptr;
    {
        std::lock_guard lock(g_cb_mutex);
        cb = g_toast_cb;
    }
    if (cb) {
        cb(message, long_duration);
    }
    return 0;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_set_startup_status(
    const char* title,
    const char* detail,
    int progress_percent) {
    TmlIosStatusCallback cb = nullptr;
    {
        std::lock_guard lock(g_cb_mutex);
        cb = g_status_cb;
    }
    if (cb) {
        cb(title ? title : "", detail ? detail : "", progress_percent);
    }
    pump_ui_briefly_if_main();
    return 0;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_hide_startup_status() {
    TmlIosHideStatusCallback cb = nullptr;
    {
        std::lock_guard lock(g_cb_mutex);
        cb = g_hide_status_cb;
    }
    if (cb) {
        cb();
    }
    pump_ui_briefly_if_main();
    return 0;
}

__attribute__((visibility("default"))) void tml_pocket_bridge_report_frame_rate(int /*fps*/) {}

__attribute__((visibility("default"))) int tml_pocket_bridge_set_game_state(int /*is_loading*/, int /*mode*/) {
    return 0;
}

__attribute__((visibility("default"))) void tml_pocket_bridge_report_frame_work(
    std::int64_t /*target_duration_nanos*/,
    std::int64_t /*actual_duration_nanos*/) {}

__attribute__((visibility("default"))) int tml_pocket_bridge_get_thermal_pressure() {
    switch ([NSProcessInfo processInfo].thermalState) {
        case NSProcessInfoThermalStateNominal:
            return 0;
        case NSProcessInfoThermalStateFair:
            return 1;
        case NSProcessInfoThermalStateSerious:
        case NSProcessInfoThermalStateCritical:
        default:
            return 2;
    }
}

__attribute__((visibility("default"))) float tml_pocket_bridge_get_thermal_headroom() {
    switch ([NSProcessInfo processInfo].thermalState) {
        case NSProcessInfoThermalStateNominal:
            return 1.0f;
        case NSProcessInfoThermalStateFair:
            return 0.85f;
        case NSProcessInfoThermalStateSerious:
            return 0.60f;
        case NSProcessInfoThermalStateCritical:
        default:
            return 0.35f;
    }
}

__attribute__((visibility("default"))) int tml_pocket_bridge_recent_process_pss_kib() {
    task_vm_info_data_t info{};
    mach_msg_type_number_t count = TASK_VM_INFO_COUNT;
    kern_return_t kr = task_info(mach_task_self(), TASK_VM_INFO, reinterpret_cast<task_info_t>(&info), &count);
    if (kr != KERN_SUCCESS) {
        return 0;
    }
    return static_cast<int>(info.phys_footprint / 1024ULL);
}

__attribute__((visibility("default"))) int tml_pocket_bridge_is_frame_pacing_active() {
    return 0;
}

__attribute__((visibility("default"))) void tml_pocket_bridge_set_target_frame_rate(int /*fps*/) {}

__attribute__((visibility("default"))) int tml_pocket_bridge_has_permission(const char* /*permission*/) {
    return 1;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_request_permission(
    const char* /*permission*/,
    int /*request_code*/) {
    return 0;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_begin_text_prompt(
    const char* title,
    int password,
    int request_code) {
    NSString* nsTitle = (title && *title) ? [NSString stringWithUTF8String:title] : @"Input";
    dispatch_async(dispatch_get_main_queue(), ^{
        UIViewController* presenter = find_top_view_controller();
        if (!presenter) {
            enqueue_text_event(request_code, nullptr);
            return;
        }
        UIAlertController* alert = [UIAlertController alertControllerWithTitle:nsTitle
                                                                       message:nil
                                                                preferredStyle:UIAlertControllerStyleAlert];
        [alert addTextFieldWithConfigurationHandler:^(UITextField* tf) {
            tf.secureTextEntry = (password != 0);
            tf.autocorrectionType = UITextAutocorrectionTypeNo;
            tf.autocapitalizationType = UITextAutocapitalizationTypeNone;
        }];
        [alert addAction:[UIAlertAction actionWithTitle:@"Cancel"
                                                  style:UIAlertActionStyleCancel
                                                handler:^(__unused UIAlertAction* action) {
                                                    enqueue_text_event(request_code, nullptr);
                                                }]];
        [alert addAction:[UIAlertAction actionWithTitle:@"OK"
                                                  style:UIAlertActionStyleDefault
                                                handler:^(__unused UIAlertAction* action) {
                                                    NSString* val = alert.textFields.firstObject.text ?: @"";
                                                    enqueue_text_event(request_code, [val UTF8String]);
                                                }]];
        [presenter presentViewController:alert animated:YES completion:nil];
    });
    return 0;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_poll_event(TmlPocketAndroidEvent* event) {
    if (!event) {
        return 0;
    }
    std::lock_guard lock(g_event_mutex);
    if (g_events.empty()) {
        return 0;
    }
    QueuedEvent item = std::move(g_events.front());
    g_events.pop_front();
    g_last_polled_text = std::move(item.owned_text);
    *event = item.raw;
    event->text = g_last_polled_text.empty() ? nullptr : g_last_polled_text.c_str();
    return 1;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_take_back() {
    return g_back_pressed.exchange(0);
}

__attribute__((visibility("default"))) int tml_pocket_bridge_take_keyboard_request() {
    return g_keyboard_requested.exchange(0);
}

__attribute__((visibility("default"))) int tml_pocket_bridge_poll_control_editor(int /*available*/) {
    return 0;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_take_title_editor(int /*available*/) {
    return 0;
}

__attribute__((visibility("default"))) int tml_pocket_bridge_touch_mouse_enabled() {
    return 0;
}

} // extern "C"
