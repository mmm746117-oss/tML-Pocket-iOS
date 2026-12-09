using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MonoMod.RuntimeDetour;

namespace MobileLauncher.Ios;

/// <summary>
/// Vertical-slice self-test invoked from the iOS PoC UI to verify CoreCLR, JIT,
/// C bridge, MonoMod ARM64 detouring, SDL3/SDL2-compat, and FNA3D Metal on real hardware
/// before importing game files.
/// </summary>
public static class IosSelfTest
{
    public static int Run(string phase) => phase switch
    {
        "--ios-selftest" => RunCoreProbes(),
        "--ios-selftest-graphics" => RunGraphicsProbes(),
        "--ios-selftest-hooks" => RunHookProbes(),
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };

    // Publish each result to the native log immediately. The qualification path
    // does not require the managed Console sink or reflection-based JSON writer.
    private static void Record(string name, string status) =>
        Stage("probe|" + status + "|" + name);

    private static void RecordFailure(string name, Exception error)
    {
        Record(name, "FAIL");
        Stage("probe-error|" + error.GetType().Name);
    }

    private static int RunCoreProbes()
    {
        int failures = 0;
        Stage("managed-runtime-info");
        Stage("qualification-runtime|" + RuntimeInformation.FrameworkDescription);

        try
        {
            IosRuntimeCompatibility.Verify(Stage);
            Record("Interpreter and Cecil compatibility", "PASS");
        }
        catch (Exception ex)
        {
            failures++;
            RecordFailure("Interpreter and Cecil compatibility", ex);
        }

        Stage("managed-dynamic-delegate");
        bool noJit = IosPlatformSetup.IsInterpreterMode();
        if (noJit || NativeIosMonoMod.IsJitEnabled() == 0 || !RuntimeFeature.IsDynamicCodeCompiled)
        {
            Record("Managed JIT delegate execution", noJit ? "SKIPPED" : "UNSUPPORTED");
        }
        else
        {
            try
            {
                var method = new System.Reflection.Emit.DynamicMethod("QualificationAddOne", typeof(int), new[] { typeof(int) });
                var il = method.GetILGenerator();
                il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
                il.Emit(System.Reflection.Emit.OpCodes.Add);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
                var fn = method.CreateDelegate<Func<int, int>>();
                if (fn(41) != 42) throw new InvalidOperationException("Unexpected delegate result");
                Record("Managed JIT delegate execution", "PASS");
            }
            catch (Exception ex)
            {
                failures++;
                RecordFailure("Managed JIT delegate execution", ex);
            }
        }

        try
        {
            Stage("native-bridge-display");
            long packed = BridgeGetDisplaySize();
            int w = (int)(packed >> 32);
            int h = (int)(packed & uint.MaxValue);
            if (w <= 0 || h <= 0)
                throw new InvalidOperationException("UIKit has not published valid display dimensions.");
            Record("Native bridge display", "PASS");

            Stage("native-bridge-thermal");
            int thermal = BridgeGetThermalPressure();
            if (thermal is < 0 or > 2)
                throw new InvalidOperationException("Unexpected native thermal status.");
            Record("Native bridge thermal", "PASS");

            Stage("native-bridge-memory");
            if (BridgeRecentProcessPssKiB() <= 0)
                throw new InvalidOperationException("The native process footprint is unavailable.");
            Record("Native bridge memory", "PASS");
            Stage("native-bridge-complete");
        }
        catch (Exception ex)
        {
            failures++;
            RecordFailure("Native bridge", ex);
        }

        return failures == 0 ? 0 : 1;
    }

    private const string SelfTestHookKey = "IosSelfTest::TargetMethod(System.Int32)";

    private static int RunHookProbes()
    {
        int failures = 0;
        Stage("prepared-hooks");
        try
        {
            Stage("prepared-hook-register");
            ManagedHookSlot.RegisterPrepared(SelfTestHookKey, typeof(SelfTestSlotBinder));
            Stage("prepared-hook-baseline");
            RequireHookResult(21);
            Stage("prepared-hook-exercise");
            VerifyManagedHookSlot();
            Record("Prepared managed hooks", "PASS");
        }
        catch (Exception ex)
        {
            failures++;
            RecordFailure("Prepared managed hooks", ex);
        }

        Stage("unsupported-hook-diagnostics");
        try
        {
            VerifyUnsupportedHooks();
            Record("Unsupported hook diagnostics", "PASS");
        }
        catch (Exception ex)
        {
            failures++;
            RecordFailure("Unsupported hook diagnostics", ex);
        }

        Stage("runtime-detours");
        if (IosPlatformSetup.UseCecilPatcher())
        {
            Record("Native MonoMod hook", "SKIPPED");
        }
        else
        {
            try
            {
                JitHookProbe.Verify();
                Record("Native MonoMod hook", "PASS");
            }
            catch (Exception ex)
            {
                failures++;
                RecordFailure("Native MonoMod hook", ex);
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static int RunGraphicsProbes()
    {
        int failures = 0;
        bool sdlInitialized = false;
        try
        {
            Stage("sdl-initialize");
            SdlSetMainReady();
            if (SdlInit(0x00000020u | 0x00000010u) != 0) // SDL_INIT_VIDEO | SDL_INIT_AUDIO
                throw new InvalidOperationException("SDL_Init failed.");
            sdlInitialized = true;
            Record("SDL initialization", "PASS");
        }
        catch (Exception ex)
        {
            failures++;
            RecordFailure("SDL initialization", ex);
        }

        if (sdlInitialized)
        {
            try
            {
                Stage("metal-prepare-window");
                uint attrs = Fna3dPrepareWindowAttributes();
                Stage("metal-create-window");
                IntPtr win = SdlCreateWindow("tMLPocketSelfTest", 0, 0, 640, 360, attrs | 0x00000008u); // SDL_WINDOW_HIDDEN
                if (win == IntPtr.Zero)
                    throw new InvalidOperationException("SDL_CreateWindow failed.");

                var pp = new Fna3dPresentationParameters
                {
                    BackBufferWidth = 640,
                    BackBufferHeight = 360,
                    BackBufferFormat = 0, // Color
                    MultiSampleCount = 0,
                    DeviceWindowHandle = win,
                    IsFullScreen = 1,
                    DepthStencilFormat = 2, // Depth24Stencil8
                    PresentationInterval = 1,
                    DisplayOrientation = 0,
                    RenderTargetUsage = 0
                };
                try
                {
                    Stage("metal-device");
                    IntPtr dev = Fna3dCreateDevice(ref pp, 0);
                    if (dev == IntPtr.Zero)
                        throw new InvalidOperationException("FNA3D_CreateDevice failed.");
                    Stage("metal-destroy-device");
                    Fna3dDestroyDevice(dev);
                }
                finally
                {
                    Stage("metal-destroy-window");
                    SdlDestroyWindow(win);
                }
                Record("Metal device creation", "PASS");
            }
            catch (Exception ex)
            {
                failures++;
                RecordFailure("Metal device creation", ex);
            }
        }
        else
        {
            Record("Metal device creation", "SKIPPED");
        }

        // FAudio's SDL backend can use the active audio subsystem. Release the
        // engine before tearing down SDL so game launch can initialize fresh.
        try
        {
            Stage("faudio-engine");
            uint hr = FAudioCreate(out IntPtr engine, 0, uint.MaxValue);
            if (hr != 0 || engine == IntPtr.Zero)
                throw new InvalidOperationException("FAudioCreate failed.");
            Stage("faudio-release");
            FAudioRelease(engine);
            Record("FAudio engine creation", "PASS");
        }
        catch (Exception ex)
        {
            failures++;
            RecordFailure("FAudio engine creation", ex);
        }
        finally
        {
            if (sdlInitialized)
            {
                Stage("sdl-quit");
                SdlQuit();
            }
        }

        return failures == 0 ? 0 : 1;
    }

    [DllImport("main", EntryPoint = "tml_ios_runtime_checkpoint")]
    private static extern void Stage([MarshalAs(UnmanagedType.LPUTF8Str)] string stage);

    // Isolated in a nested type so No-JIT self-tests never resolve MonoMod.RuntimeDetour
    // in the shared CoreCLR AppDomain before a subsequent game launch loads the patched copy.
    private static class JitHookProbe
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Verify()
        {
            int before = TargetMethod(20);
            if (before != 21)
            {
                throw new InvalidOperationException("Native hook baseline did not return 21.");
            }

            var targetInfo = typeof(IosSelfTest).GetMethod(
                nameof(TargetMethod),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

            using (new Hook(targetInfo, (Func<Func<int, int>, int, int>)((orig, x) => orig(x) + 100)))
            {
                int hooked = TargetMethod(20);
                if (hooked != 121)
                {
                    throw new InvalidOperationException("Native hook did not return 121.");
                }
            }

            int after = TargetMethod(20);
            if (after != 21)
            {
                throw new InvalidOperationException("Native hook removal did not restore 21.");
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyManagedHookSlot()
    {
        Stage("prepared-hook-create-delegates");
        Func<Func<int, int>, int, int> add100 = AddHundred;
        Func<Func<int, int>, int, int> add10 = AddTen;
        try
        {
            Stage("prepared-hook-first-add");
            ManagedHookSlot.Add(SelfTestHookKey, add100);
            Stage("prepared-hook-first-call");
            RequireHookResult(121);
            Stage("prepared-hook-chain");
            ManagedHookSlot.Add(SelfTestHookKey, add10);
            RequireHookResult(131);
            Stage("prepared-hook-remove");
            ManagedHookSlot.Remove(SelfTestHookKey, add10);
            RequireHookResult(121);
        }
        finally
        {
            Stage("prepared-hook-cleanup");
            ManagedHookSlot.Remove(SelfTestHookKey, add10);
            ManagedHookSlot.Remove(SelfTestHookKey, add100);
        }
        Stage("prepared-hook-restored");
        RequireHookResult(21);
    }

    private static void RequireHookResult(int expected)
    {
        if (SelfTestSlotBinder.Call(20) != expected)
            throw new InvalidOperationException("Prepared hook returned an unexpected value.");
    }

    private static int AddHundred(Func<int, int> original, int value) => original(value) + 100;
    private static int AddTen(Func<int, int> original, int value) => original(value) + 10;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyUnsupportedHooks()
    {
        Stage("unsupported-hook-target");
        var method = typeof(IosSelfTest).GetMethod(nameof(TargetMethod),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Stage("unsupported-hook-reject-unprepared");
        try
        {
            ManagedHookSlot.AddForMethod(method, (Func<Func<int, int>, int, int>)AddHundred);
            throw new InvalidOperationException("Unprepared target reported success.");
        }
        catch (PlatformNotSupportedException) { }

        Stage("unsupported-hook-reject-il");
        try
        {
            ManagedHookSlot.SkipModify(method, null);
            throw new InvalidOperationException("Unsupported IL modification reported success.");
        }
        catch (PlatformNotSupportedException) { }
    }

    private static class SelfTestSlotBinder
    {
        private static Func<int, int>? _chain;

        private static void Initialize()
        {
            Stage("prepared-hook-bind");
            ManagedHookSlot.For(SelfTestHookKey).BindPublished(
                (Func<int, int>)TargetMethod,
                static (prev, hook) =>
                {
                    var p = (Func<int, int>)prev;
                    var h = (Func<Func<int, int>, int, int>)hook;
                    return (Func<int, int>)(x => h(p, x));
                },
                static published => Volatile.Write(ref _chain, (Func<int, int>?)published));
        }

        public static int Call(int x)
        {
            var chain = Volatile.Read(ref _chain);
            return chain is not null ? chain(x) : TargetMethod(x);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TargetMethod(int value) => value + 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Fna3dPresentationParameters
    {
        public int BackBufferWidth;
        public int BackBufferHeight;
        public int BackBufferFormat;
        public int MultiSampleCount;
        public IntPtr DeviceWindowHandle;
        public byte IsFullScreen;
        public int DepthStencilFormat;
        public int PresentationInterval;
        public int DisplayOrientation;
        public int RenderTargetUsage;
    }

    [DllImport("main", EntryPoint = "tml_pocket_bridge_get_display_size")]
    private static extern long BridgeGetDisplaySize();

    [DllImport("main", EntryPoint = "tml_pocket_bridge_get_thermal_pressure")]
    private static extern int BridgeGetThermalPressure();

    [DllImport("main", EntryPoint = "tml_pocket_bridge_recent_process_pss_kib")]
    private static extern int BridgeRecentProcessPssKiB();

    [DllImport("SDL2", EntryPoint = "SDL_SetMainReady", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SdlSetMainReady();

    [DllImport("SDL2", EntryPoint = "SDL_Init", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SdlInit(uint flags);

    [DllImport("SDL2", EntryPoint = "SDL_Quit", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SdlQuit();

    [DllImport("SDL2", EntryPoint = "SDL_CreateWindow", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SdlCreateWindow(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        int x,
        int y,
        int w,
        int h,
        uint flags);

    [DllImport("SDL2", EntryPoint = "SDL_DestroyWindow", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SdlDestroyWindow(IntPtr window);

    [DllImport("FNA3D", EntryPoint = "FNA3D_PrepareWindowAttributes", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint Fna3dPrepareWindowAttributes();

    [DllImport("FNA3D", EntryPoint = "FNA3D_CreateDevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Fna3dCreateDevice(ref Fna3dPresentationParameters presentationParameters, byte debugMode);

    [DllImport("FNA3D", EntryPoint = "FNA3D_DestroyDevice", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Fna3dDestroyDevice(IntPtr device);

    [DllImport("FAudio", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FAudioCreate(out IntPtr engine, uint flags, uint processor);
    [DllImport("FAudio", EntryPoint = "FAudio_Release", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FAudioRelease(IntPtr engine);

}
