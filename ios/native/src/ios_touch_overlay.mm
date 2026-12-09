#import <UIKit/UIKit.h>
#include <SDL3/SDL.h>
#include "ios_host.h"
#include "ios_touch_input_state.h"
#include <cmath>

extern "C" {
void TML_SDL_SendKey(int scancode, int down);
void TML_SDL_SendMouseButton(int button, int down);
void TML_SDL_SendMouseWheel(float y);
void TML_SDL_MovePointerNormalized(float normX, float normY);
void TML_SDL_MoveTouchPointerNormalized(float normX, float normY);
void TML_SDL_SendTouchPointer(int down, float normX, float normY);
void TML_SDL_CancelTouchPointer(void);
void TML_SDL_CancelMouseButton(int button);
void TML_SDL_CancelKey(int scancode);
void TML_SDL_ResetTouchInput(void);
void TML_SDL_BeginTouchFrame(void);
bool TML_SDL_SendFallbackCharacter(int code);
void tml_ios_toggle_keyboard(void);
}

namespace {

// SDL3 scancodes used by Terraria / tModLoader default desktop bindings.
constexpr int kKeyA = 4;
constexpr int kKeyD = 7;
constexpr int kKeyE = 8;
constexpr int kKeyH = 11;
constexpr int kKeyS = 22;
constexpr int kKeyW = 26;
constexpr int kKeyEscape = 41;
constexpr int kKeySpace = 44;
constexpr int kKeyLCtrl = 224;

SDL_Window* find_sdl_window() {
    SDL_Window* win = SDL_GetKeyboardFocus();
    if (!win) {
        win = SDL_GetMouseFocus();
    }
    if (!win) {
        int count = 0;
        SDL_Window** windows = SDL_GetWindows(&count);
        if (windows) {
            if (count > 0) {
                win = windows[0];
            }
            SDL_free(windows);
        }
    }
    return win;
}

UIWindow* find_sdl_uiwindow() {
    SDL_Window* win = find_sdl_window();
    if (!win) {
        return nil;
    }
    SDL_PropertiesID props = SDL_GetWindowProperties(win);
    return (__bridge UIWindow*)SDL_GetPointerProperty(props, SDL_PROP_WINDOW_UIKIT_WINDOW_POINTER, nullptr);
}

} // namespace

// Left virtual thumbstick sending WASD via SDL3 input state.
@interface TmlVirtualStickView : UIView
@property (nonatomic, strong) UIView* knobView;
@property (nonatomic, strong) UITouch* activeTouch;
@property (nonatomic, assign) BOOL heldLeft;
@property (nonatomic, assign) BOOL heldRight;
@property (nonatomic, assign) BOOL heldUp;
@property (nonatomic, assign) BOOL heldDown;
- (void)releaseAll;
- (void)cancelAll;
@end

@implementation TmlVirtualStickView

- (instancetype)initWithFrame:(CGRect)frame {
    if ((self = [super initWithFrame:frame])) {
        self.backgroundColor = [UIColor colorWithWhite:0.08 alpha:0.32];
        self.layer.cornerRadius = frame.size.width * 0.5;
        self.layer.borderWidth = 1.5;
        self.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.28].CGColor;
        self.userInteractionEnabled = YES;
        self.multipleTouchEnabled = YES;

        CGFloat knobSize = 52.0;
        _knobView = [[UIView alloc] initWithFrame:CGRectMake(0, 0, knobSize, knobSize)];
        _knobView.center = CGPointMake(frame.size.width * 0.5, frame.size.height * 0.5);
        _knobView.backgroundColor = [UIColor colorWithWhite:1.0 alpha:0.42];
        _knobView.layer.cornerRadius = knobSize * 0.5;
        _knobView.userInteractionEnabled = NO;
        [self addSubview:_knobView];
    }
    return self;
}

- (void)updateDirectionForPoint:(CGPoint)pt {
    CGFloat radius = self.bounds.size.width * 0.5;
    CGFloat cx = radius;
    CGFloat cy = self.bounds.size.height * 0.5;
    CGFloat dx = pt.x - cx;
    CGFloat dy = pt.y - cy;
    CGFloat dist = std::hypot(dx, dy);
    CGFloat maxR = radius - 22.0;
    if (dist > maxR && dist > 0.001) {
        dx = dx * (maxR / dist);
        dy = dy * (maxR / dist);
    }
    self.knobView.center = CGPointMake(cx + dx, cy + dy);

    CGFloat nx = maxR > 0.001 ? dx / maxR : 0.0;
    CGFloat ny = maxR > 0.001 ? dy / maxR : 0.0;
    [self setKey:kKeyA flag:&_heldLeft value:(nx < -0.24)];
    [self setKey:kKeyD flag:&_heldRight value:(nx > 0.24)];
    [self setKey:kKeyW flag:&_heldUp value:(ny < -0.45)];
    [self setKey:kKeyS flag:&_heldDown value:(ny > 0.45)];
}

- (void)setKey:(int)scancode flag:(BOOL*)flag value:(BOOL)down {
    if (*flag == down) {
        return;
    }
    *flag = down;
    TML_SDL_SendKey(scancode, down ? 1 : 0);
}

- (void)releaseAll {
    self.activeTouch = nil;
    self.knobView.center = CGPointMake(self.bounds.size.width * 0.5, self.bounds.size.height * 0.5);
    [self setKey:kKeyA flag:&_heldLeft value:NO];
    [self setKey:kKeyD flag:&_heldRight value:NO];
    [self setKey:kKeyW flag:&_heldUp value:NO];
    [self setKey:kKeyS flag:&_heldDown value:NO];
}

- (void)cancelAll {
    [self releaseAll];
    const int keys[] = {kKeyA, kKeyD, kKeyW, kKeyS};
    for (int key : keys) {
        TML_SDL_CancelKey(key);
    }
}

- (void)touchesBegan:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.activeTouch) return;
    self.activeTouch = touches.anyObject;
    if (self.activeTouch) {
        [self updateDirectionForPoint:[self.activeTouch locationInView:self]];
    }
}

- (void)touchesMoved:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.activeTouch && [touches containsObject:self.activeTouch]) {
        [self updateDirectionForPoint:[self.activeTouch locationInView:self]];
    }
}

- (void)touchesEnded:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.activeTouch && [touches containsObject:self.activeTouch]) {
        [self releaseAll];
    }
}

- (void)touchesCancelled:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.activeTouch && [touches containsObject:self.activeTouch]) {
        [self cancelAll];
    }
}

@end

// Holdable button supporting scancode keys, mouse use+aim drag, or one-shot actions.
@interface TmlTouchButtonView : UIView
@property (nonatomic, strong) UILabel* titleLabel;
@property (nonatomic, strong) UITouch* activeTouch;
@property (nonatomic, assign) int scancode;
@property (nonatomic, assign) BOOL aimAndUse;
@property (nonatomic, copy) void (^onTap)(void);
@property (nonatomic, assign) BOOL pressed;
- (instancetype)initWithFrame:(CGRect)frame title:(NSString*)title scancode:(int)scancode;
- (void)releaseState;
- (void)cancelState;
@end

@implementation TmlTouchButtonView

- (instancetype)initWithFrame:(CGRect)frame title:(NSString*)title scancode:(int)scancode {
    if ((self = [super initWithFrame:frame])) {
        _scancode = scancode;
        self.backgroundColor = [UIColor colorWithWhite:0.08 alpha:0.38];
        self.layer.cornerRadius = MIN(frame.size.width, frame.size.height) * 0.5;
        self.layer.borderWidth = 1.25;
        self.layer.borderColor = [UIColor colorWithWhite:1.0 alpha:0.32].CGColor;
        self.userInteractionEnabled = YES;
        self.multipleTouchEnabled = YES;

        _titleLabel = [[UILabel alloc] initWithFrame:self.bounds];
        _titleLabel.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
        _titleLabel.text = title;
        _titleLabel.textColor = [UIColor colorWithWhite:1.0 alpha:0.90];
        _titleLabel.font = [UIFont boldSystemFontOfSize:13.0];
        _titleLabel.textAlignment = NSTextAlignmentCenter;
        _titleLabel.userInteractionEnabled = NO;
        [self addSubview:_titleLabel];
    }
    return self;
}

- (void)applyAimForPoint:(CGPoint)pt {
    CGFloat radius = MAX(1.0, self.bounds.size.width * 0.5);
    CGFloat nx = (pt.x - radius) / radius;
    CGFloat ny = (pt.y - self.bounds.size.height * 0.5) / radius;
    CGFloat mag = std::hypot(nx, ny);
    if (mag > 1.0) {
        nx /= mag;
        ny /= mag;
    }
    // Aim around screen center (player position in Terraria gameplay).
    if (mag > 0.12) {
        TML_SDL_MovePointerNormalized(0.5f + (float)(nx * 0.38), 0.5f + (float)(ny * 0.38));
    }
}

- (void)setPressedVisual:(BOOL)down {
    self.backgroundColor = down
        ? [UIColor colorWithRed:0.18 green:0.56 blue:0.42 alpha:0.65]
        : [UIColor colorWithWhite:0.08 alpha:0.38];
}

- (void)releaseState {
    if (!self.pressed) {
        self.activeTouch = nil;
        return;
    }
    self.pressed = NO;
    self.activeTouch = nil;
    [self setPressedVisual:NO];
    if (self.aimAndUse) {
        TML_SDL_SendMouseButton(1, 0);
    } else if (self.scancode > 0) {
        TML_SDL_SendKey(self.scancode, 0);
    }
}

- (void)cancelState {
    [self releaseState];
    if (self.aimAndUse) {
        TML_SDL_CancelMouseButton(1);
    } else if (self.scancode > 0) {
        TML_SDL_CancelKey(self.scancode);
    }
}

- (void)touchesBegan:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.activeTouch) return;
    self.activeTouch = touches.anyObject;
    self.pressed = YES;
    [self setPressedVisual:YES];
    if (self.onTap) {
        self.onTap();
        return;
    }
    if (self.aimAndUse) {
        if (self.activeTouch) {
            [self applyAimForPoint:[self.activeTouch locationInView:self]];
        }
        TML_SDL_SendMouseButton(1, 1);
    } else if (self.scancode > 0) {
        TML_SDL_SendKey(self.scancode, 1);
    }
}

- (void)touchesMoved:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.aimAndUse && self.activeTouch && [touches containsObject:self.activeTouch]) {
        [self applyAimForPoint:[self.activeTouch locationInView:self]];
    }
}

- (void)touchesEnded:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.activeTouch && [touches containsObject:self.activeTouch]) {
        [self releaseState];
    }
}

- (void)touchesCancelled:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.activeTouch && [touches containsObject:self.activeTouch]) {
        [self cancelState];
    }
}

@end

// A touch-only keyboard that never asks UIKit for a first responder. It
// remains usable in hosts where the system software keyboard is suppressed.
enum { TmlKeyboardShift = 128, TmlKeyboardSymbols, TmlKeyboardHide, TmlKeyboardSystem, TmlKeyboardDone };

@interface TmlFallbackKeyboardView : UIView
@property(nonatomic, strong) UIStackView* rows;
@property(nonatomic, assign) BOOL shifted;
@property(nonatomic, assign) BOOL symbols;
@property(nonatomic, copy) void (^onHide)(void);
@property(nonatomic, copy) void (^onSystem)(void);
- (void)rebuildKeys;
@end

@implementation TmlFallbackKeyboardView

- (instancetype)initWithFrame:(CGRect)frame {
    if ((self = [super initWithFrame:frame])) {
        self.backgroundColor = [UIColor colorWithRed:0.10 green:0.12 blue:0.17 alpha:0.98];
        self.layer.cornerRadius = 14;
        self.layer.borderWidth = 1;
        self.layer.borderColor = [UIColor colorWithWhite:1 alpha:0.35].CGColor;
        self.clipsToBounds = YES;
        _rows = [[UIStackView alloc] initWithFrame:CGRectInset(self.bounds, 8, 8)];
        _rows.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
        _rows.axis = UILayoutConstraintAxisVertical;
        _rows.distribution = UIStackViewDistributionFillEqually;
        _rows.spacing = 5;
        [self addSubview:_rows];
        [self rebuildKeys];
    }
    return self;
}

- (UIButton*)key:(NSString*)title code:(NSInteger)code {
    UIButton* button = [UIButton buttonWithType:UIButtonTypeSystem];
    button.tag = code;
    button.backgroundColor = [UIColor colorWithWhite:1 alpha:0.13];
    button.layer.cornerRadius = 7;
    [button setTitle:title forState:UIControlStateNormal];
    [button setTitleColor:[UIColor whiteColor] forState:UIControlStateNormal];
    button.titleLabel.font = [UIFont systemFontOfSize:17 weight:UIFontWeightMedium];
    button.titleLabel.adjustsFontSizeToFitWidth = YES;
    button.titleLabel.minimumScaleFactor = 0.6;
    [button addTarget:self action:@selector(keyTapped:) forControlEvents:UIControlEventTouchUpInside];
    return button;
}

- (UIStackView*)row {
    UIStackView* row = [[UIStackView alloc] init];
    row.axis = UILayoutConstraintAxisHorizontal;
    row.distribution = UIStackViewDistributionFillEqually;
    row.spacing = 5;
    [self.rows addArrangedSubview:row];
    return row;
}

- (void)appendCharacters:(NSString*)characters toRow:(UIStackView*)row {
    for (NSUInteger index = 0; index < characters.length; ++index) {
        unichar ch = [characters characterAtIndex:index];
        NSString* title = [NSString stringWithCharacters:&ch length:1];
        [row addArrangedSubview:[self key:title code:ch]];
    }
}

- (void)rebuildKeys {
    for (UIView* old in [self.rows.arrangedSubviews copy]) {
        [self.rows removeArrangedSubview:old];
        [old removeFromSuperview];
    }
    [self appendCharacters:@"1234567890" toRow:[self row]];
    if (self.symbols) {
        [self appendCharacters:@"!@#$%^&*()" toRow:[self row]];
        [self appendCharacters:@"-_=+[]{}\\|" toRow:[self row]];
        UIStackView* third = [self row];
        [self appendCharacters:@";:'\",.<>/?" toRow:third];
        UIStackView* more = [self row];
        [self appendCharacters:@"`~" toRow:more];
        [more addArrangedSubview:[self key:@"Backspace" code:8]];
    } else {
        NSString* first = @"qwertyuiop";
        NSString* second = @"asdfghjkl";
        NSString* third = @"zxcvbnm";
        [self appendCharacters:self.shifted ? first.uppercaseString : first toRow:[self row]];
        [self appendCharacters:self.shifted ? second.uppercaseString : second toRow:[self row]];
        UIStackView* letters = [self row];
        [letters addArrangedSubview:[self key:self.shifted ? @"SHIFT" : @"Shift" code:TmlKeyboardShift]];
        [self appendCharacters:self.shifted ? third.uppercaseString : third toRow:letters];
        [letters addArrangedSubview:[self key:@"⌫" code:8]];
    }
    UIStackView* bottom = [self row];
    [bottom addArrangedSubview:[self key:self.symbols ? @"ABC" : @"#+=" code:TmlKeyboardSymbols]];
    [bottom addArrangedSubview:[self key:@"Space" code:32]];
    [bottom addArrangedSubview:[self key:@"Done" code:TmlKeyboardDone]];
    [bottom addArrangedSubview:[self key:@"System" code:TmlKeyboardSystem]];
    [bottom addArrangedSubview:[self key:@"Hide" code:TmlKeyboardHide]];
}

- (void)keyTapped:(UIButton*)sender {
    NSInteger code = sender.tag;
    if (code == TmlKeyboardShift) {
        self.shifted = !self.shifted;
        [self rebuildKeys];
    } else if (code == TmlKeyboardSymbols) {
        self.symbols = !self.symbols;
        [self rebuildKeys];
    } else if (code == TmlKeyboardHide) {
        if (self.onHide) self.onHide();
    } else if (code == TmlKeyboardSystem) {
        if (self.onSystem) self.onSystem();
    } else {
        BOOL done = code == TmlKeyboardDone;
        if (!TML_SDL_SendFallbackCharacter(done ? 13 : (int)code)) {
            tml_pocket_managed_log(5, "[iOS IME] Built-in keyboard event could not be queued.");
            return;
        }
        if (done && self.onHide) self.onHide();
    }
}

@end

// Direct UIKit surface input and independent virtual controls. Hardware mouse
// events still reach SDL; direct touches are never also synthesized by SDL.
@interface TmlNoJitTouchOverlay : UIView
@property (nonatomic, strong) TmlVirtualStickView* moveStick;
@property (nonatomic, strong) TmlTouchButtonView* jumpBtn;
@property (nonatomic, strong) TmlTouchButtonView* useBtn;
@property (nonatomic, strong) TmlTouchButtonView* grappleBtn;
@property (nonatomic, strong) TmlTouchButtonView* healBtn;
@property (nonatomic, strong) TmlTouchButtonView* smartBtn;
@property (nonatomic, strong) TmlTouchButtonView* hotbarPrevBtn;
@property (nonatomic, strong) TmlTouchButtonView* hotbarNextBtn;
@property (nonatomic, strong) TmlTouchButtonView* invBtn;
@property (nonatomic, strong) TmlTouchButtonView* kbBtn;
@property (nonatomic, strong) TmlTouchButtonView* padToggleBtn;
@property (nonatomic, strong) TmlFallbackKeyboardView* keyboardPanel;
- (void)setFallbackKeyboardVisible:(BOOL)visible;
- (void)toggleFallbackKeyboard;
@property (nonatomic, assign) int scene;
@property (nonatomic, assign) BOOL padHiddenByUser;
@property (nonatomic, strong) UITouch* pointerTouch;
@property (nonatomic, assign) CGSize lastSurfaceSize;
- (void)applyScene:(int)scene;
- (void)releaseAllControls;
@end

@implementation TmlNoJitTouchOverlay

- (instancetype)initWithFrame:(CGRect)frame {
    if ((self = [super initWithFrame:frame])) {
        self.backgroundColor = [UIColor clearColor];
        self.opaque = NO;
        self.multipleTouchEnabled = YES;
        self.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;

        _moveStick = [[TmlVirtualStickView alloc] initWithFrame:CGRectMake(0, 0, 128, 128)];
        _jumpBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 68, 68) title:@"Jump" scancode:kKeySpace];
        _useBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 82, 82) title:@"Use" scancode:0];
        _useBtn.aimAndUse = YES;
        _grappleBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 52, 52) title:@"Hook" scancode:kKeyE];
        _healBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 52, 52) title:@"Heal" scancode:kKeyH];
        _smartBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 52, 52) title:@"Smart" scancode:kKeyLCtrl];

        _hotbarPrevBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 40, 32) title:@"<" scancode:0];
        _hotbarPrevBtn.layer.cornerRadius = 10;
        _hotbarPrevBtn.onTap = ^{ TML_SDL_SendMouseWheel(1.0f); };

        _hotbarNextBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 40, 32) title:@">" scancode:0];
        _hotbarNextBtn.layer.cornerRadius = 10;
        _hotbarNextBtn.onTap = ^{ TML_SDL_SendMouseWheel(-1.0f); };

        _invBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 46, 32) title:@"Inv" scancode:kKeyEscape];
        _invBtn.layer.cornerRadius = 10;

        __weak typeof(self) weakSelf = self;
        _kbBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 40, 32) title:@"KB" scancode:0];
        _kbBtn.layer.cornerRadius = 10;
        _kbBtn.onTap = ^{
            [weakSelf toggleFallbackKeyboard];
        };

        _padToggleBtn = [[TmlTouchButtonView alloc] initWithFrame:CGRectMake(0, 0, 46, 32) title:@"Pad" scancode:0];
        _padToggleBtn.layer.cornerRadius = 10;
        _padToggleBtn.onTap = ^{
            TmlNoJitTouchOverlay* strongSelf = weakSelf;
            if (!strongSelf) return;
            strongSelf.padHiddenByUser = !strongSelf.padHiddenByUser;
            [strongSelf updateVisibility];
        };

        for (UIView* v in @[_moveStick, _jumpBtn, _useBtn, _grappleBtn, _healBtn, _smartBtn,
                            _hotbarPrevBtn, _hotbarNextBtn, _invBtn, _kbBtn, _padToggleBtn]) {
            [self addSubview:v];
        }
        [[NSNotificationCenter defaultCenter] addObserver:self
            selector:@selector(applicationInterrupted:) name:UIApplicationWillResignActiveNotification object:nil];
        [[NSNotificationCenter defaultCenter] addObserver:self
            selector:@selector(applicationInterrupted:) name:UIApplicationDidEnterBackgroundNotification object:nil];
        [self updateVisibility];
    }
    return self;
}

- (void)dealloc {
    [[NSNotificationCenter defaultCenter] removeObserver:self];
}

- (void)applicationInterrupted:(NSNotification*)notification {
    [self releaseAllControls];
    [self setFallbackKeyboardVisible:NO];
}

- (void)setFallbackKeyboardVisible:(BOOL)visible {
    if (!visible) {
        [self.keyboardPanel removeFromSuperview];
        self.keyboardPanel = nil;
        self.kbBtn.titleLabel.text = @"KB";
        return;
    }
    if (self.keyboardPanel) return;
    [self releaseAllControls];
    TmlFallbackKeyboardView* panel = [[TmlFallbackKeyboardView alloc] initWithFrame:self.bounds];
    self.keyboardPanel = panel;
    __weak typeof(self) weakSelf = self;
    panel.onHide = ^{ [weakSelf setFallbackKeyboardVisible:NO]; };
    panel.onSystem = ^{
        [weakSelf setFallbackKeyboardVisible:NO];
        tml_pocket_bridge_set_ime_visible(1);
    };
    [self addSubview:panel];
    self.kbBtn.titleLabel.text = @"KB-";
    [self setNeedsLayout];
    [self layoutIfNeeded];
    tml_ios_suspend_system_keyboard();
    tml_pocket_managed_log(4, "[iOS IME] Built-in touch keyboard opened.");
}

- (void)toggleFallbackKeyboard {
    if (self.keyboardPanel) {
        [self setFallbackKeyboardVisible:NO];
    } else {
        SDL_Window* window = find_sdl_window();
        if (window && SDL_ScreenKeyboardShown(window)) {
            tml_ios_toggle_keyboard();
        } else {
            [self setFallbackKeyboardVisible:YES];
        }
    }
}

- (UIView*)hitTest:(CGPoint)point withEvent:(UIEvent*)event {
    UIView* hit = [super hitTest:point withEvent:event];
    if (hit != self) {
        return hit;
    }
    if (event && event.type != UIEventTypeTouches) {
        return nil;
    }
    if (@available(iOS 13.4, *)) {
        for (UITouch* touch in event.allTouches) {
            if (touch.type == UITouchTypeIndirectPointer) {
                return nil;
            }
        }
    }
    return self;
}

- (TmlTouchPoint)pointForTouch:(UITouch*)touch {
    // Convert into the rendered SDL view, not the safe-area control layout.
    // UIKit points -> normalized surface -> SDL logical window coordinates;
    // FNA alone scales the result to its backbuffer (Retina/render scale).
    UIView* surface = self.window.rootViewController.view;
    if (!surface) {
        return (TmlTouchPoint){0};
    }
    CGPoint point = [touch locationInView:surface];
    return tml_touch_normalize((float)(point.x - surface.bounds.origin.x),
        (float)(point.y - surface.bounds.origin.y),
        (float)surface.bounds.size.width, (float)surface.bounds.size.height);
}

- (void)touchesBegan:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.pointerTouch) {
        return;
    }
    UITouch* first = nil;
    for (UITouch* touch in touches) {
        if ((touch.type == UITouchTypeDirect || touch.type == UITouchTypePencil) &&
            (!first || touch.timestamp < first.timestamp)) {
            first = touch;
        }
    }
    if (!first) {
        return;
    }
    TmlTouchPoint point = [self pointForTouch:first];
    if (point.valid) {
        self.pointerTouch = first;
        TML_SDL_SendTouchPointer(1, point.x, point.y);
    }
}

- (void)touchesMoved:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.pointerTouch && [touches containsObject:self.pointerTouch]) {
        TmlTouchPoint point = [self pointForTouch:self.pointerTouch];
        if (point.valid) {
            TML_SDL_MoveTouchPointerNormalized(point.x, point.y);
        }
    }
}

- (void)touchesEnded:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.pointerTouch && [touches containsObject:self.pointerTouch]) {
        TmlTouchPoint point = [self pointForTouch:self.pointerTouch];
        if (point.valid) {
            TML_SDL_SendTouchPointer(0, point.x, point.y);
        } else {
            TML_SDL_CancelTouchPointer();
        }
        self.pointerTouch = nil;
    }
}

- (void)touchesCancelled:(NSSet<UITouch*>*)touches withEvent:(UIEvent*)event {
    if (self.pointerTouch && [touches containsObject:self.pointerTouch]) {
        self.pointerTouch = nil;
        TML_SDL_CancelTouchPointer();
    }
}

- (void)layoutSubviews {
    [super layoutSubviews];
    if (!CGSizeEqualToSize(self.lastSurfaceSize, self.bounds.size)) {
        [self releaseAllControls];
        self.lastSurfaceSize = self.bounds.size;
    }
    UIEdgeInsets safe = self.safeAreaInsets;
    CGFloat w = self.bounds.size.width;
    CGFloat h = self.bounds.size.height;
    CGFloat leftX = MAX(18.0, safe.left + 12.0);
    CGFloat rightX = w - MAX(18.0, safe.right + 12.0);
    CGFloat topY = MAX(10.0, safe.top + 8.0);
    CGFloat bottomY = h - MAX(18.0, safe.bottom + 12.0);

    self.moveStick.frame = CGRectMake(leftX, bottomY - 128.0, 128.0, 128.0);

    self.useBtn.frame = CGRectMake(rightX - 82.0, bottomY - 86.0, 82.0, 82.0);
    self.jumpBtn.frame = CGRectMake(rightX - 164.0, bottomY - 72.0, 68.0, 68.0);
    self.grappleBtn.frame = CGRectMake(rightX - 62.0, bottomY - 152.0, 52.0, 52.0);
    self.healBtn.frame = CGRectMake(rightX - 126.0, bottomY - 144.0, 52.0, 52.0);
    self.smartBtn.frame = CGRectMake(rightX - 186.0, bottomY - 134.0, 52.0, 52.0);

    // Keep all utility controls at least 44 points high for direct touch.
    CGFloat x = rightX;
    x -= 44.0; self.kbBtn.frame = CGRectMake(x, topY, 44.0, 44.0);
    x -= 52.0; self.padToggleBtn.frame = CGRectMake(x, topY, 46.0, 44.0);
    x -= 52.0; self.invBtn.frame = CGRectMake(x, topY, 46.0, 44.0);
    x -= 50.0; self.hotbarNextBtn.frame = CGRectMake(x, topY, 44.0, 44.0);
    x -= 50.0; self.hotbarPrevBtn.frame = CGRectMake(x, topY, 44.0, 44.0);

    if (self.keyboardPanel) {
        CGFloat height = MIN(318.0, (bottomY - topY) * 0.48);
        self.keyboardPanel.frame = CGRectMake(leftX, bottomY - height,
            MAX(1.0, rightX - leftX), MAX(1.0, height));
        [self bringSubviewToFront:self.keyboardPanel];
    }
}

- (void)releaseAllControls {
    self.pointerTouch = nil;
    // Clear all native owners first; per-view visual cleanup cannot resurrect
    // a pending press from another control while the overlay is being removed.
    TML_SDL_ResetTouchInput();
    [self.moveStick cancelAll];
    for (TmlTouchButtonView* btn in @[self.jumpBtn, self.useBtn, self.grappleBtn, self.healBtn, self.smartBtn,
                                     self.invBtn, self.hotbarPrevBtn, self.hotbarNextBtn, self.kbBtn, self.padToggleBtn]) {
        [btn cancelState];
    }
}

- (void)updateVisibility {
    BOOL showGameplayPad = (self.scene == 2) && !self.padHiddenByUser;
    if (!showGameplayPad) {
        [self releaseAllControls];
    }
    self.moveStick.hidden = !showGameplayPad;
    self.jumpBtn.hidden = !showGameplayPad;
    self.useBtn.hidden = !showGameplayPad;
    self.grappleBtn.hidden = !showGameplayPad;
    self.healBtn.hidden = !showGameplayPad;
    self.smartBtn.hidden = !showGameplayPad;
    self.hotbarPrevBtn.hidden = !showGameplayPad;
    self.hotbarNextBtn.hidden = !showGameplayPad;

    // Show Inv & Pad toggle in gameplay and inventory; keep KB accessible in all scenes.
    BOOL inWorld = (self.scene == 1 || self.scene == 2);
    self.invBtn.hidden = !inWorld;
    self.padToggleBtn.hidden = !inWorld;
    self.kbBtn.hidden = NO;
    self.padToggleBtn.titleLabel.text = self.padHiddenByUser ? @"Pad+" : @"Pad";
}

- (void)applyScene:(int)scene {
    if (self.scene == scene) {
        return;
    }
    [self releaseAllControls];
    [self setFallbackKeyboardVisible:NO];
    self.scene = scene;
    [self updateVisibility];
}

@end

static TmlNoJitTouchOverlay* g_overlay = nil;

static int apply_touch_scene_on_main(int scene) {
    if (scene < 0) {
        if (g_overlay) {
            [g_overlay releaseAllControls];
            [g_overlay removeFromSuperview];
            g_overlay = nil;
        }
        return 1;
    }

    UIWindow* win = find_sdl_uiwindow();
    if (!win) {
        return 0;
    }
    if (!g_overlay) {
        g_overlay = [[TmlNoJitTouchOverlay alloc] initWithFrame:win.bounds];
        [win addSubview:g_overlay];
    } else if (g_overlay.superview != win) {
        [g_overlay releaseAllControls];
        [g_overlay removeFromSuperview];
        g_overlay.frame = win.bounds;
        [win addSubview:g_overlay];
    } else if (!CGRectEqualToRect(g_overlay.frame, win.bounds)) {
        g_overlay.frame = win.bounds;
        [g_overlay setNeedsLayout];
    }
    [win bringSubviewToFront:g_overlay];
    [g_overlay applyScene:scene];
    return 1;
}

extern "C" {

__attribute__((visibility("default"))) int tml_ios_fallback_keyboard_visible(void) {
    return g_overlay && g_overlay.keyboardPanel != nil;
}

__attribute__((visibility("default"))) void tml_ios_begin_touch_frame(void) {
    if (g_overlay) {
        TML_SDL_BeginTouchFrame();
    }
}

__attribute__((visibility("default"))) int tml_ios_set_nojit_touch_scene(int scene) {
    if ([NSThread isMainThread]) {
        return apply_touch_scene_on_main(scene);
    }
    dispatch_async(dispatch_get_main_queue(), ^{
        apply_touch_scene_on_main(scene);
    });
    return 1;
}

} // extern "C"
