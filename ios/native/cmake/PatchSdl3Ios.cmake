# Patch pinned RotatingArtDev/SDL3 for iOS:
# 1. Opt-in A15+ (MTLGPUFamilyApple8) lossy Metal texture compression for sampled RGBA8 textures >= 16384 px.
# 2. Keep UIKit software keyboard textField focusable (1x1 alpha=0.02 instead of hidden=YES).
# 3. Distinguish a requested text session from actual UIKit focus/keyboard presentation.

set(METAL_FILE "src/gpu/metal/SDL_gpu_metal.m")
if(NOT EXISTS "${METAL_FILE}")
    message(FATAL_ERROR "PatchSdl3Ios: ${METAL_FILE} not found")
endif()

file(READ "${METAL_FILE}" METAL_CONTENT)
string(FIND "${METAL_CONTENT}" "TML_IOS_COMPRESS_TEXTURES" METAL_PATCHED)
if(METAL_PATCHED EQUAL -1)
    set(TEXTURE_ANCHOR "    texture = [renderer->device newTextureWithDescriptor:textureDescriptor];")
    string(FIND "${METAL_CONTENT}" "${TEXTURE_ANCHOR}" TEXTURE_POS)
    if(TEXTURE_POS EQUAL -1)
        message(FATAL_ERROR "PatchSdl3Ios: Metal texture creation anchor not found in ${METAL_FILE}")
    endif()
    set(TEXTURE_PATCH [=[#if TARGET_OS_IOS && !TARGET_OS_SIMULATOR
    if (SDL_GetHintBoolean("TML_IOS_COMPRESS_TEXTURES", false) &&
        createinfo->type == SDL_GPU_TEXTURETYPE_2D &&
        createinfo->usage == SDL_GPU_TEXTUREUSAGE_SAMPLER &&
        textureDescriptor.pixelFormat == MTLPixelFormatRGBA8Unorm &&
        (Uint64)createinfo->width * createinfo->height >= 16384 &&
        [renderer->device supportsFamily:MTLGPUFamilyApple8]) {
        textureDescriptor.compressionType = MTLTextureCompressionTypeLossy;
    }
#endif
    texture = [renderer->device newTextureWithDescriptor:textureDescriptor];
#if TARGET_OS_IOS && !TARGET_OS_SIMULATOR
    if (!texture && textureDescriptor.compressionType == MTLTextureCompressionTypeLossy) {
        textureDescriptor.compressionType = MTLTextureCompressionTypeLossless;
        texture = [renderer->device newTextureWithDescriptor:textureDescriptor];
    }
#endif]=])
    string(REPLACE "${TEXTURE_ANCHOR}" "${TEXTURE_PATCH}" METAL_CONTENT "${METAL_CONTENT}")
    file(WRITE "${METAL_FILE}" "${METAL_CONTENT}")
    message(STATUS "Patched SDL_gpu_metal.m with A15+ lossy Metal texture compression")
endif()

set(UIKIT_FILE "src/video/uikit/SDL_uikitviewcontroller.m")
if(NOT EXISTS "${UIKIT_FILE}")
    message(FATAL_ERROR "PatchSdl3Ios: ${UIKIT_FILE} not found")
endif()

file(READ "${UIKIT_FILE}" UIKIT_CONTENT)
string(FIND "${UIKIT_CONTENT}" "TML_IOS_KEYBOARD_RESPONDER" UIKIT_PATCHED)
if(UIKIT_PATCHED EQUAL -1)
    set(KEYBOARD_ANCHOR "    textField.hidden = YES;")
    string(FIND "${UIKIT_CONTENT}" "${KEYBOARD_ANCHOR}" KEYBOARD_POS)
    if(KEYBOARD_POS EQUAL -1)
        message(FATAL_ERROR "PatchSdl3Ios: UIKit keyboard textField anchor not found in ${UIKIT_FILE}")
    endif()
    set(KEYBOARD_PATCH [=[    /* TML_IOS_KEYBOARD_RESPONDER */
    textField.frame = CGRectMake(0, 0, 1, 1);
    textField.alpha = 0.02;
    textField.accessibilityElementsHidden = YES;]=])
    string(REPLACE "${KEYBOARD_ANCHOR}" "${KEYBOARD_PATCH}" UIKIT_CONTENT "${UIKIT_CONTENT}")
    file(WRITE "${UIKIT_FILE}" "${UIKIT_CONTENT}")
    message(STATUS "Patched SDL_uikitviewcontroller.m keyboard responder for iOS")
endif()

# SDL's textFieldFocused means "focus requested". It can remain true after a
# renderer swaps the controller's view, or before its UITextField is attached.
# Expose the actual responder through the pinned SDL backend so the launcher can
# retry that same text field without creating a second text-input pipeline.
set(UIKIT_HEADER "src/video/uikit/SDL_uikitviewcontroller.h")
if(NOT EXISTS "${UIKIT_HEADER}")
    message(FATAL_ERROR "PatchSdl3Ios: ${UIKIT_HEADER} not found")
endif()

file(READ "${UIKIT_FILE}" UIKIT_CONTENT)
file(READ "${UIKIT_HEADER}" UIKIT_HEADER_CONTENT)
string(FIND "${UIKIT_CONTENT}" "TML_IOS_KEYBOARD_ACTUAL_FOCUS" UIKIT_FOCUS_PATCHED)
if(UIKIT_FOCUS_PATCHED EQUAL -1)
    set(FOCUS_ANCHOR "@synthesize textFieldFocused;")
    set(SHOWN_ANCHOR "            return vc.textFieldFocused;")
    set(EXPORT_ANCHOR "bool UIKit_HasScreenKeyboardSupport(SDL_VideoDevice *_this)")
    foreach(ANCHOR FOCUS_ANCHOR SHOWN_ANCHOR EXPORT_ANCHOR)
        string(FIND "${UIKIT_CONTENT}" "${${ANCHOR}}" ANCHOR_POS)
        if(ANCHOR_POS EQUAL -1)
            message(FATAL_ERROR "PatchSdl3Ios: UIKit ${ANCHOR} not found in ${UIKIT_FILE}")
        endif()
    endforeach()

    set(FOCUS_PATCH [=[@synthesize textFieldFocused;

/* TML_IOS_KEYBOARD_ACTUAL_FOCUS: requested focus is not UIKit responder state. */
- (BOOL)tmlTextInputHasFocus
{
    return textField.window != nil && textField.isFirstResponder;
}

- (void)viewDidAppear:(BOOL)animated
{
    [super viewDidAppear:animated];
    /* setView runs before the replacement render view is attached to UIWindow. */
    if (textFieldFocused && !textField.isFirstResponder) {
        [self startTextInput];
    }
}]=])
    set(EXPORT_PATCH [=[/* These helpers retain SDL's own text/composition/backspace event handling. */
SDL_DECLSPEC bool SDLCALL tml_ios_sdl_text_input_focused(SDL_Window *window)
{
    @autoreleasepool {
        return [GetWindowViewController(window) tmlTextInputHasFocus];
    }
}

SDL_DECLSPEC bool SDLCALL tml_ios_sdl_set_text_input_focused(SDL_Window *window, bool focused)
{
    @autoreleasepool {
        SDL_uikitviewcontroller *vc = GetWindowViewController(window);
        return focused ? [vc startTextInput] : [vc stopTextInput];
    }
}

bool UIKit_HasScreenKeyboardSupport(SDL_VideoDevice *_this)]=])
    string(REPLACE "${FOCUS_ANCHOR}" "${FOCUS_PATCH}" UIKIT_CONTENT "${UIKIT_CONTENT}")
    string(REPLACE "${SHOWN_ANCHOR}"
        "            return [vc tmlTextInputHasFocus] && vc.keyboardHeight > 0;"
        UIKIT_CONTENT "${UIKIT_CONTENT}")
    string(REPLACE "${EXPORT_ANCHOR}" "${EXPORT_PATCH}" UIKIT_CONTENT "${UIKIT_CONTENT}")
    file(WRITE "${UIKIT_FILE}" "${UIKIT_CONTENT}")
    message(STATUS "Patched SDL UIKit actual keyboard focus and render-view reattachment")
endif()

string(FIND "${UIKIT_HEADER_CONTENT}" "tmlTextInputHasFocus" UIKIT_HEADER_PATCHED)
if(UIKIT_HEADER_PATCHED EQUAL -1)
    set(HEADER_ANCHOR "- (bool)startTextInput;")
    string(FIND "${UIKIT_HEADER_CONTENT}" "${HEADER_ANCHOR}" HEADER_POS)
    if(HEADER_POS EQUAL -1)
        message(FATAL_ERROR "PatchSdl3Ios: UIKit startTextInput declaration not found")
    endif()
    string(REPLACE "${HEADER_ANCHOR}"
        "- (BOOL)tmlTextInputHasFocus;\n${HEADER_ANCHOR}"
        UIKIT_HEADER_CONTENT "${UIKIT_HEADER_CONTENT}")
    file(WRITE "${UIKIT_HEADER}" "${UIKIT_HEADER_CONTENT}")
endif()
