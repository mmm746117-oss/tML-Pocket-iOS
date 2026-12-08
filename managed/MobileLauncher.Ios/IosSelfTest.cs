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
    public static int Run(bool graphics)
    {
        int failures = 0;
        var results = new List<object>();
        void Record(string name, string status) => results.Add(new { name, status });
        Console.WriteLine("=== tML Pocket iOS Vertical-Slice Self-Test ===");

        if (!graphics)
        {
            Stage("managed-runtime-info");
            // 1. Runtime & JIT
            bool jit = NativeIosMonoMod.IsJitEnabled() != 0;
            bool noJit = IosPlatformSetup.IsInterpreterMode();
            Console.WriteLine(
                $"[INFO] Framework={RuntimeInformation.FrameworkDescription} " +
                $"OS={RuntimeInformation.OSDescription} " +
                $"Arch={RuntimeInformation.ProcessArchitecture} " +
                $"JIT={(jit ? "ACTIVE" : "INACTIVE")} " +
                $"InterpMode={Environment.GetEnvironmentVariable("DOTNET_InterpMode") ?? "<default>"} " +
                $"NoJitMode={(noJit ? "ON" : "OFF")}");

            Stage("managed-dynamic-delegate");
            if (noJit || !jit || !RuntimeFeature.IsDynamicCodeCompiled)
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
                    Record("Managed JIT delegate execution", "FAIL");
                    Console.Error.WriteLine($"[FAIL] JIT delegate: {ex.GetType().Name}");
                }
            }

            Stage("native-bridge");
            // 2. Native C Bridge
            try
            {
                Stage("native-bridge-display");
                long packed = BridgeGetDisplaySize();
                int w = (int)(packed >> 32);
                int h = (int)(packed & uint.MaxValue);
                if (w <= 0 || h <= 0)
                    throw new InvalidOperationException("UIKit has not published valid display dimensions.");
                Stage("native-bridge-thermal");
                int thermal = BridgeGetThermalPressure();
                Stage("native-bridge-memory");
                int pssKiB = BridgeRecentProcessPssKiB();
                Stage("native-bridge-complete");
                Record("Native bridge", "PASS");
                Console.WriteLine($"[PASS] Native bridge: display={w}x{h}, thermal={thermal}, footprint={pssKiB / 1024} MiB");
            }
            catch (Exception ex)
            {
                failures++;
                Record("Native bridge", "FAIL");
                Console.Error.WriteLine($"[FAIL] Native bridge: {ex}");
            }

            Stage("prepared-hooks");
            // 3. ManagedHookSlot (No-JIT managed On_* hook chain + IL skip)
            try
            {
                VerifyManagedHookSlot();
                Record("Prepared managed hooks", "PASS");
                Console.WriteLine("[PASS] ManagedHookSlot (No-JIT): baseline=21 -> hooked=121 -> chained=131 -> removed=121 -> cleared=21");
            }
            catch (Exception ex)
            {
                failures++;
                Record("Prepared managed hooks", "FAIL");
                Console.Error.WriteLine($"[FAIL] ManagedHookSlot (No-JIT): {ex}");
            }

            Stage("runtime-detours");
            // 4. MonoMod ARM64 Detouring via IosSystem (native MonoMod mode only)
            if (IosPlatformSetup.UseCecilPatcher())
            {
                Record("Native MonoMod hook", "SKIPPED");
                Console.WriteLine(
                    $"[SKIPPED] MonoMod IosSystem hook: (Cecil pre-patcher active; DOTNET_InterpMode={Environment.GetEnvironmentVariable("DOTNET_InterpMode") ?? "0"})");
            }
            else
            {
                try
                {
                    JitHookProbe.Verify();
                    Record("Native MonoMod hook", "PASS");
                    Console.WriteLine("[PASS] MonoMod IosSystem hook: baseline=21 -> hooked=121 -> restored=21");
                }
                catch (Exception ex)
                {
                    failures++;
                    Record("Native MonoMod hook", "FAIL");
                    Console.Error.WriteLine($"[FAIL] MonoMod IosSystem hook: {ex}");
                }
            }

        }
        else
        {
            Stage("sdl-initialize");
            bool sdlInitialized = false;
            try
            {
                SdlSetMainReady();
                int rc = SdlInit(0x00000020u | 0x00000010u); // SDL_INIT_VIDEO | SDL_INIT_AUDIO
                if (rc != 0)
                {
                    string err = Marshal.PtrToStringUTF8(SdlGetError()) ?? "unknown";
                    throw new InvalidOperationException($"SDL_Init failed ({rc}): {err}");
                }

                sdlInitialized = true;
                string video = Marshal.PtrToStringUTF8(SdlGetCurrentVideoDriver()) ?? "<null>";
                string audio = Marshal.PtrToStringUTF8(SdlGetCurrentAudioDriver()) ?? "<null>";
                Record("SDL initialization", "PASS");
                Console.WriteLine($"[PASS] SDL2-compat/SDL3 init: video={video}, audio={audio}");
            }
            catch (Exception ex)
            {
                failures++;
                Record("SDL initialization", "FAIL");
                Console.Error.WriteLine($"[FAIL] SDL2-compat/SDL3 init: {ex}");
            }

            Stage("metal-device");
            // 5. FNA3D Metal library & driver probe
            try
            {
                if (!sdlInitialized) throw new InvalidOperationException("SDL failed to initialize");
                uint linked = Fna3dLinkedVersion();
                uint major = linked / 10000;
                uint minor = (linked % 10000) / 100;
                uint patch = linked % 100;
                uint attrs = Fna3dPrepareWindowAttributes();
                Console.WriteLine($"[PASS] FNA3D loaded: version={major}.{minor}.{patch}, windowAttrs=0x{attrs:X}");

                IntPtr win = SdlCreateWindow("tMLPocketSelfTest", 0, 0, 640, 360, attrs | 0x00000008u); // SDL_WINDOW_HIDDEN
                if (win != IntPtr.Zero)
                {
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
                        IntPtr dev = Fna3dCreateDevice(ref pp, 0);
                        if (dev == IntPtr.Zero)
                        {
                            string sdlErr = Marshal.PtrToStringUTF8(SdlGetError()) ?? "none";
                            throw new InvalidOperationException($"FNA3D_CreateDevice returned null (Metal/SDL_GPU init failed; SDL_GetError={sdlErr})");
                        }

                        Record("Metal device creation", "PASS");
                        Console.WriteLine($"[PASS] FNA3D Metal device created: 0x{dev.ToInt64():X}");
                        Fna3dDestroyDevice(dev);
                    }
                    finally { SdlDestroyWindow(win); }
                }
                else
                {
                    string err = Marshal.PtrToStringUTF8(SdlGetError()) ?? "unknown";
                    throw new InvalidOperationException($"SDL_CreateWindow failed: {err}");
                }
            }
            catch (Exception ex)
            {
                failures++;
                Record("SDL / Metal", "FAIL");
                Console.Error.WriteLine($"[FAIL] FNA3D Metal probe: {ex}");
            }
            finally
            {
                if (sdlInitialized)
                {
                    // Leave SDL cleanly shut down so a subsequent tModLoader launch initializes fresh.
                    SdlQuit();
                }
            }

            Stage("faudio-engine");
            // 6. FAudio library load probe
            try
            {
                uint faudioVer = FAudioLinkedVersion();
                uint hr = FAudioCreate(out IntPtr engine, 0, uint.MaxValue);
                if (hr != 0 || engine == IntPtr.Zero)
                    throw new InvalidOperationException($"FAudioCreate failed (0x{hr:X8})");
                FAudioRelease(engine);
                Record("FAudio engine creation", "PASS");
                Console.WriteLine($"[PASS] FAudio engine: version={faudioVer}");
            }
            catch (Exception ex)
            {
                failures++;
                Record("FAudio engine creation", "FAIL");
                Console.Error.WriteLine($"[FAIL] FAudio probe: {ex}");
            }

        }

        Stage("managed-report-write");
        Console.WriteLine(failures == 0
            ? "=== SELF-TEST PASSED (0 failures) ==="
            : $"=== SELF-TEST FINISHED ({failures} failure(s)) ===");
        string cache = Environment.GetEnvironmentVariable("TML_ANDROID_CACHE")
            ?? throw new InvalidOperationException("Missing diagnostics cache");
        File.WriteAllText(Path.Combine(cache, graphics ? "qualification-graphics.json" : "qualification-headless.json"),
            System.Text.Json.JsonSerializer.Serialize(new { runtime = RuntimeInformation.FrameworkDescription, results }));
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
                throw new InvalidOperationException($"Unexpected baseline return {before}");
            }

            var targetInfo = typeof(IosSelfTest).GetMethod(
                nameof(TargetMethod),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

            using (new Hook(targetInfo, (Func<Func<int, int>, int, int>)((orig, x) => orig(x) + 100)))
            {
                int hooked = TargetMethod(20);
                if (hooked != 121)
                {
                    throw new InvalidOperationException($"Hook returned {hooked}, expected 121");
                }
            }

            int after = TargetMethod(20);
            if (after != 21)
            {
                throw new InvalidOperationException($"Unhooked return {after}, expected 21");
            }
        }
    }

    private static void VerifyManagedHookSlot()
    {
        const string key = "IosSelfTest::TargetMethod(System.Int32)";
        ManagedHookSlot.ResetAll();
        try
        {
            ManagedHookSlot.RegisterPrepared(key, typeof(SelfTestSlotBinder));
            int baseline = SelfTestSlotBinder.Call(20);
            if (baseline != 21)
            {
                throw new InvalidOperationException($"ManagedHookSlot baseline={baseline}, expected 21");
            }

            Func<Func<int, int>, int, int> add100 = (orig, x) => orig(x) + 100;
            Func<Func<int, int>, int, int> add10 = (orig, x) => orig(x) + 10;

            ManagedHookSlot.Add(key, add100);
            int hooked = SelfTestSlotBinder.Call(20);
            if (hooked != 121)
            {
                throw new InvalidOperationException($"ManagedHookSlot hooked={hooked}, expected 121");
            }

            ManagedHookSlot.Add(key, add10);
            int chained = SelfTestSlotBinder.Call(20);
            if (chained != 131)
            {
                throw new InvalidOperationException($"ManagedHookSlot chained={chained}, expected 131");
            }

            ManagedHookSlot.Remove(key, add10);
            int removed = SelfTestSlotBinder.Call(20);
            if (removed != 121)
            {
                throw new InvalidOperationException($"ManagedHookSlot removed={removed}, expected 121");
            }

            ManagedHookSlot.ClearAll();
            int cleared = SelfTestSlotBinder.Call(20);
            if (cleared != 21)
            {
                throw new InvalidOperationException($"ManagedHookSlot cleared={cleared}, expected 21");
            }

            // Confirm unprepared AddForMethod rejects cleanly and unsupported IL modification is reported to the caller.
            var method = typeof(IosSelfTest).GetMethod(
                nameof(TargetMethod),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            bool rejected = false;
            try
            {
                ManagedHookSlot.AddForMethod(method, add100);
            }
            catch (PlatformNotSupportedException)
            {
                rejected = true;
            }
            if (!rejected)
            {
                throw new InvalidOperationException("ManagedHookSlot.AddForMethod did not reject unprepared target");
            }

            try
            {
                ManagedHookSlot.SkipModify(method, null);
                throw new InvalidOperationException("Unsupported IL modification reported success");
            }
            catch (PlatformNotSupportedException) { }
        }
        finally
        {
            ManagedHookSlot.ResetAll();
        }
    }

    private static class SelfTestSlotBinder
    {
        private static Func<int, int>? _chain;

        private static void Initialize()
        {
            ManagedHookSlot.For("IosSelfTest::TargetMethod(System.Int32)").BindPublished(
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

    [DllImport("SDL2", EntryPoint = "SDL_GetError", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SdlGetError();

    [DllImport("SDL2", EntryPoint = "SDL_GetCurrentVideoDriver", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SdlGetCurrentVideoDriver();

    [DllImport("SDL2", EntryPoint = "SDL_GetCurrentAudioDriver", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SdlGetCurrentAudioDriver();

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

    [DllImport("FNA3D", EntryPoint = "FNA3D_LinkedVersion", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint Fna3dLinkedVersion();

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

    [DllImport("FAudio", EntryPoint = "FAudioLinkedVersion", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint FAudioLinkedVersion();
}
