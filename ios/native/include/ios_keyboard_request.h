#pragma once

#include <cstdint>

// UIKit can accept text input before its keyboard animation or SDL view
// attachment finishes. Keep that pending request separate from SDL's text-event
// switch, and invalidate delayed work when the user changes their mind.
struct TmlIosKeyboardObservation {
    bool has_window;
    bool text_input_active;
    bool text_events_enabled;
    bool responder_focused;
    bool keyboard_visible;
};

enum class TmlIosKeyboardAction { None, Show, Hide, Wait, TimedOut };

class TmlIosKeyboardRequest {
public:
    std::uint64_t begin(bool visible) {
        ++serial_;
        desired_visible_ = visible;
        pending_ = true;
        attempts_ = 0;
        return serial_;
    }

    std::uint64_t toggle(bool keyboard_visible) {
        return begin(pending_ ? !desired_visible_ : !keyboard_visible);
    }

    bool is_pending(std::uint64_t serial) const {
        return serial == serial_ && pending_;
    }

    void cancel() {
        ++serial_;
        pending_ = false;
    }

    bool wants_visible() const { return desired_visible_; }

    TmlIosKeyboardAction next(std::uint64_t serial, TmlIosKeyboardObservation observed) {
        if (!is_pending(serial)) return TmlIosKeyboardAction::None;

        if (!desired_visible_) {
            pending_ = false;
            // Even an unattached/inactive SDL field can have focus requested.
            // Clear that deferred request so a later viewDidAppear cannot show it.
            return observed.has_window ? TmlIosKeyboardAction::Hide : TmlIosKeyboardAction::None;
        }

        if (observed.has_window && observed.text_input_active && observed.text_events_enabled &&
            observed.responder_focused && observed.keyboard_visible) {
            pending_ = false;
            return TmlIosKeyboardAction::None;
        }

        if (attempts_++ == maximum_attempts) {
            pending_ = false;
            return TmlIosKeyboardAction::TimedOut;
        }

        if (!observed.has_window) return TmlIosKeyboardAction::Wait;
        // Once UIKit has the responder, wait for its keyboard animation. Never
        // reset an active composition merely because the animation is pending
        // or a physical keyboard is connected.
        if (observed.text_input_active && observed.text_events_enabled && observed.responder_focused)
            return TmlIosKeyboardAction::Wait;
        return TmlIosKeyboardAction::Show;
    }

    static constexpr unsigned maximum_attempts = 6;

private:
    std::uint64_t serial_ = 0;
    unsigned attempts_ = 0;
    bool desired_visible_ = false;
    bool pending_ = false;
};
