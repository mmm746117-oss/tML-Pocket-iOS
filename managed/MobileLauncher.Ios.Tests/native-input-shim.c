#if defined(_WIN32)
#define EXPORT __declspec(dllexport)
#else
#define EXPORT __attribute__((visibility("default")))
#endif

static int pump_count, frame_count, order_errors, last_scene, scene_count;

EXPORT void tml_test_reset_input(void)
{
    pump_count = frame_count = order_errors = scene_count = 0;
    last_scene = -1;
}

EXPORT void tml_test_platform_pump(void) { ++pump_count; }
EXPORT int tml_test_frame_count(void) { return frame_count; }
EXPORT int tml_test_order_errors(void) { return order_errors; }
EXPORT int tml_test_last_scene(void) { return last_scene; }
EXPORT int tml_test_scene_count(void) { return scene_count; }

EXPORT void tml_ios_begin_touch_frame(void)
{
    if (pump_count != frame_count + 1) ++order_errors;
    ++frame_count;
}

EXPORT int tml_ios_set_nojit_touch_scene(int scene)
{
    last_scene = scene;
    ++scene_count;
    return 1;
}
