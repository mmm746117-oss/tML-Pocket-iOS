#include "ios_keyboard_request.h"

#include <iostream>
#include <stdexcept>

namespace {
void require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}

void test_stale_sdl_state() {
    TmlIosKeyboardRequest request;
    // SDL/FNA has text events enabled but UIKit never acquired its responder.
    const TmlIosKeyboardObservation stale{true, true, true, false, false};
    auto serial = request.toggle(stale.keyboard_visible);
    require(request.wants_visible(), "KB must open when only SDL text input is active");
    require(request.next(serial, stale) == TmlIosKeyboardAction::Show,
        "Stale SDL active state must reacquire UIKit focus");
    const TmlIosKeyboardObservation animating{true, true, true, true, false};
    require(request.next(serial, animating) == TmlIosKeyboardAction::Wait,
        "An acquired responder must not be reset while UIKit animates");
    const TmlIosKeyboardObservation shown{true, true, true, true, true};
    require(request.next(serial, shown) == TmlIosKeyboardAction::None && !request.is_pending(serial),
        "Visible keyboard should settle the show request");
    serial = request.toggle(shown.keyboard_visible);
    require(request.next(serial, shown) == TmlIosKeyboardAction::Hide,
        "KB must close the visible keyboard");
    std::cout << "PASS stale SDL active state, responder acquisition, visible toggle\n";
}

void test_cancelled_show_and_delayed_window() {
    TmlIosKeyboardRequest request;
    const TmlIosKeyboardObservation no_window{};
    const auto old_show = request.begin(true);
    require(request.next(old_show, no_window) == TmlIosKeyboardAction::Wait,
        "A request before SDL attaches its window should be retried");
    const auto hide = request.toggle(false);
    require(!request.wants_visible(), "A second KB tap must cancel an in-flight show");
    require(request.next(hide, no_window) == TmlIosKeyboardAction::None,
        "Hiding without a window should finish immediately");
    const TmlIosKeyboardObservation ready{true, false, false, false, false};
    require(request.next(old_show, ready) == TmlIosKeyboardAction::None,
        "A stale retry must never reopen the keyboard");
    const auto new_show = request.begin(true);
    require(request.next(new_show, ready) == TmlIosKeyboardAction::Show,
        "A fresh focus request should work after cancellation");
    std::cout << "PASS delayed SDL window, rapid KB cancellation, stale retry suppression\n";
}

void test_event_reenable_and_focus_dismissal() {
    TmlIosKeyboardRequest request;
    auto serial = request.begin(true);
    const TmlIosKeyboardObservation disabled_events{true, true, false, true, true};
    require(request.next(serial, disabled_events) == TmlIosKeyboardAction::Show,
        "SDL2-compat disabled text events must be reenabled even when UIKit is focused");
    serial = request.begin(false);
    const TmlIosKeyboardObservation stale_focus{true, false, false, true, false};
    require(request.next(serial, stale_focus) == TmlIosKeyboardAction::Hide,
        "Hide must resign UIKit even when SDL's active flag is false");
    serial = request.begin(false);
    require(request.next(serial, {true, false, false, false, false}) == TmlIosKeyboardAction::Hide,
        "Hide must also clear focus requested before the UIKit field was attached");
    serial = request.begin(true);
    request.cancel();
    require(request.next(serial, stale_focus) == TmlIosKeyboardAction::None,
        "UIKit keyboard dismissal must cancel pending retries");
    std::cout << "PASS disabled text-event recovery and stale responder dismissal\n";
}

void test_bounded_retry_and_hardware_keyboard() {
    TmlIosKeyboardRequest request;
    auto serial = request.begin(true);
    const TmlIosKeyboardObservation unavailable{};
    for (unsigned attempt = 0; attempt < TmlIosKeyboardRequest::maximum_attempts; ++attempt)
        require(request.next(serial, unavailable) == TmlIosKeyboardAction::Wait,
            "A missing window should retry for the bounded interval");
    require(request.next(serial, unavailable) == TmlIosKeyboardAction::TimedOut,
        "A missing window must not create an unbounded retry loop");
    require(!request.is_pending(serial), "An expired request must clear pending state");

    serial = request.begin(true);
    const TmlIosKeyboardObservation physical_keyboard{true, true, true, true, false};
    for (unsigned attempt = 0; attempt < TmlIosKeyboardRequest::maximum_attempts; ++attempt)
        require(request.next(serial, physical_keyboard) == TmlIosKeyboardAction::Wait,
            "A physical keyboard must preserve its active text responder");
    require(request.next(serial, physical_keyboard) == TmlIosKeyboardAction::TimedOut,
        "Focus without software presentation should stop polling");
    serial = request.toggle(false);
    require(request.wants_visible(), "A later KB tap may retry a keyboard dismissed by UIKit");
    require(request.next(serial, {true, true, true, false, false}) == TmlIosKeyboardAction::Show,
        "A later request must be able to restore a lost responder");
    std::cout << "PASS bounded retries, physical keyboard composition, later reopen\n";
}
} // namespace

int main() {
    try {
        test_stale_sdl_state();
        test_cancelled_show_and_delayed_window();
        test_event_reenable_and_focus_dismissal();
        test_bounded_retry_and_hardware_keyboard();
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "FAIL " << error.what() << '\n';
        return 1;
    }
}
