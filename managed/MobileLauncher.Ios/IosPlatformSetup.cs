using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Mono.Cecil.Cil;
using MonoMod.Core.Platforms;
using MonoMod.Core.Utils;
using MonoMod.Utils;

namespace MobileLauncher.Ios;

/// <summary>
/// Initializes iOS native library resolution (@rpath/lib*.dylib in Frameworks/) and installs
/// our W^X-safe MonoMod PlatformTriple before any detour is created.
/// </summary>
public static class IosPlatformSetup
{
    private static int _initialized;

    public static bool IsInterpreterMode()
    {
        string? raw = Environment.GetEnvironmentVariable("DOTNET_InterpMode");
        if (!string.IsNullOrWhiteSpace(raw) && raw != "0")
        {
            return true;
        }
        if (Environment.GetEnvironmentVariable("TML_IOS_NOJIT") == "1")
        {
            return true;
        }
        if (OperatingSystem.IsIOS() && NativeIosMonoMod.IsJitEnabled() == 0)
        {
            return true;
        }
        return false;
    }

    public static bool UseCecilPatcher()
    {
        if (IsInterpreterMode())
        {
            return true;
        }
        return Environment.GetEnvironmentVariable("TML_IOS_NATIVE_MONOMOD") != "1";
    }

    public static void Initialize()
    {
        bool noJit = IsInterpreterMode();
        string? runtimeFlavor = Environment.GetEnvironmentVariable("TML_IOS_RUNTIME_FLAVOR");
        // Validate every invocation before the once-only setup flag. A rejected
        // profile must still be rejected if the host is invoked again after failure.
        if (runtimeFlavor == "interpreter" &&
            (!noJit || System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled))
        {
            throw new InvalidOperationException(
                "The selected interpreter runtime does not match its CoreLib or execution mode. Restart the guest with a complete app build.");
        }
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }

        AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveIosNativeLibrary;
        bool cecilPatch = UseCecilPatcher();
        if (!cecilPatch)
        {
            ConfigureMonoModForIos();
        }
        else if (noJit)
        {
            Environment.SetEnvironmentVariable("TML_IOS_NOJIT", "1");
            Console.WriteLine(
                "[MobileLauncher.Ios] No-JIT interpreter mode active (DOTNET_InterpMode=" +
                (Environment.GetEnvironmentVariable("DOTNET_InterpMode") ?? "<auto>") + ", " +
                "jit=" + (NativeIosMonoMod.IsJitEnabled() != 0 ? "enabled" : "disabled") +
                ", clrjit=" + (HasActiveClrJit() ? "active" : "inactive") + "); " +
                "using Cecil pre-patcher (skipped MonoMod PlatformTriple setup).");
        }
        else
        {
            Console.WriteLine(
                "[MobileLauncher.Ios] RyuJIT mode active with Cecil pre-patcher (DOTNET_InterpMode=" +
                (Environment.GetEnvironmentVariable("DOTNET_InterpMode") ?? "0") + ", " +
                "jit=" + (NativeIosMonoMod.IsJitEnabled() != 0 ? "enabled" : "disabled") +
                "); skipped native MonoMod detours for TXM/W^X safety.");
        }

        Console.WriteLine(
            "[MobileLauncher.Ios] Platform setup complete: " +
            "runtime=" + RuntimeInformation.FrameworkDescription + ", " +
            "flavor=" + (runtimeFlavor ?? "unspecified") + ", " +
            "arch=" + RuntimeInformation.ProcessArchitecture.ToString() + ", " +
            "jit=" + (NativeIosMonoMod.IsJitEnabled() != 0 ? "enabled" : "disabled") + ", " +
            "dynCodeCompiled=" + System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled.ToString() + ", " +
            "noJit=" + noJit.ToString() + ", cecilPatch=" + cecilPatch.ToString());
    }

    private static IntPtr ResolveIosNativeLibrary(Assembly assembly, string libraryName)
    {
        if (string.IsNullOrWhiteSpace(libraryName))
        {
            return IntPtr.Zero;
        }

        string stem = NormalizeLibraryStem(libraryName);
        string? runtimeDirectory = Environment.GetEnvironmentVariable("TML_IOS_RUNTIME_NATIVE_DIR");
        if (!string.IsNullOrWhiteSpace(runtimeDirectory) &&
            (stem.StartsWith("System.", StringComparison.Ordinal) || stem is "coreclr" or "clrjit" or "clrinterpreter"))
        {
            // These libraries must come from the same profile as CoreCLR/CoreLib.
            // Returning zero here would let another profile's @rpath copy win.
            if (IsInterpreterMode() && (stem is "clrjit" or "clrinterpreter"))
                throw new DllNotFoundException("The interpreter profile does not load a separate " + stem + " library.");
            string runtimePath = Path.Combine(runtimeDirectory, "lib" + stem + ".dylib");
            if (NativeLibrary.TryLoad(runtimePath, out IntPtr runtimeHandle)) return runtimeHandle;
            throw new DllNotFoundException("The selected runtime library could not be loaded: " + runtimePath);
        }
        string[] candidates =
        {
            "@rpath/lib" + stem + ".dylib",
            "@executable_path/Frameworks/lib" + stem + ".dylib",
            "lib" + stem + ".dylib",
            libraryName
        };

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out IntPtr handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    private static string NormalizeLibraryStem(string libraryName)
    {
        string name = Path.GetFileName(libraryName);
        if (name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^6];
        }
        else if (name.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^3];
        }
        else if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        if (name.StartsWith("lib", StringComparison.Ordinal))
        {
            name = name[3..];
        }

        // Map common FNA/tML aliases to our bundled iOS Frameworks dylibs.
        return name switch
        {
            "SDL2_compat" => "SDL2",
            "FNA3D_sdl3" => "FNA3D",
            "FAudio_sdl3" => "FAudio",
            _ => name
        };
    }

    private static void ConfigureMonoModForIos()
    {
        // Trigger lazy detection first so platInitState=1 and DetectPlatformInfo() cannot
        // overwrite our iOS/ARM64 overrides (uname().machine is "iPhone..." -> Unknown).
        _ = PlatformDetection.OS;
        _ = PlatformDetection.Architecture;
        _ = PlatformDetection.Runtime;
        ForcePlatformDetectionField("arch", ArchitectureKind.Arm64);
        ForcePlatformDetectionField("os", OSKind.OSX);
        ForcePlatformDetectionField("platInitState", 1);

        var system = new IosSystem();
        var arch = PlatformTriple.CreateCurrentArchitecture(system);
        var innerRuntime = PlatformTriple.CreateCurrentRuntime(system, arch);
        var runtime = new IosRuntimeProxy(innerRuntime);
        PlatformTriple.SetPlatformTriple(new PlatformTriple(arch, system, runtime));
        Console.WriteLine(
            "[MobileLauncher.Ios] Installed MonoMod PlatformTriple: " +
            "sys=" + system.GetType().Name + ", arch=" + arch.GetType().Name +
            ", rt=" + innerRuntime.GetType().Name + ", jitHook=" + runtime.JitHookEnabled.ToString());
    }

    private sealed class IosRuntimeProxy : IRuntime, IInitialize<PlatformTriple>, IInitialize
    {
        private readonly IRuntime _inner;
        public bool JitHookEnabled { get; private set; }

        public IosRuntimeProxy(IRuntime inner)
        {
            _inner = inner;
        }

        public RuntimeKind Target => _inner.Target;

        public RuntimeFeature Features => JitHookEnabled
            ? _inner.Features
            : (_inner.Features & ~RuntimeFeature.CompileMethodHook);

        public Abi Abi => _inner.Abi;

        public event OnMethodCompiledCallback? OnMethodCompiled
        {
            add => _inner.OnMethodCompiled += value;
            remove => _inner.OnMethodCompiled -= value;
        }

        public void Initialize(PlatformTriple value)
        {
            if (_inner is IInitialize<PlatformTriple> init)
            {
                init.Initialize(value);
            }
        }

        public void Initialize()
        {
            if (_inner is not IInitialize init)
            {
                return;
            }

            if (HasActiveClrJit())
            {
                init.Initialize();
                JitHookEnabled = true;
            }
            else
            {
                JitHookEnabled = false;
                Console.WriteLine("[MobileLauncher.Ios] Static CoreCLR JIT detected (libclrjit getJit() == 0); skipping MonoMod CompileMethod hook.");
            }
        }

        internal static unsafe bool HasActiveClrJit()
        {
            return IosPlatformSetup.HasActiveClrJit();
        }

        public MethodBase GetIdentifiable(MethodBase method) => _inner.GetIdentifiable(method);
        public RuntimeMethodHandle GetMethodHandle(MethodBase method) => _inner.GetMethodHandle(method);
        public MethodAbiFlags GetMethodAbiFlags(MethodAbiUsage usage, MethodBase method, RuntimeMethodHandle handle) =>
            _inner.GetMethodAbiFlags(usage, method, handle);
        public void EmitAbiFixupEpilog(ILProcessor il, MethodAbi abi) => _inner.EmitAbiFixupEpilog(il, abi);
        public void DisableInlining(MethodBase method, RuntimeMethodHandle handle) => _inner.DisableInlining(method, handle);
        public IDisposable? PinMethodIfNeeded(MethodBase method) => _inner.PinMethodIfNeeded(method);
        public IntPtr GetMethodEntryPoint(MethodBase method, RuntimeMethodHandle handle) => _inner.GetMethodEntryPoint(method, handle);
        public void Compile(MethodBase method, RuntimeMethodHandle handle) => _inner.Compile(method, handle);
        public bool TryGetRuntimeAsyncInfo(MethodBase method, out RuntimeAsyncMethodInfo runtimeAsyncInfo) =>
            _inner.TryGetRuntimeAsyncInfo(method, out runtimeAsyncInfo);
        public (MethodInfo, RuntimeMethodHandle) GetAsyncVariantRealDetourTarget(
            GetAsyncVariantRealDetourTargetArgs args,
            AbiArgumentMap argumentMap,
            out IDisposable? handle) =>
            _inner.GetAsyncVariantRealDetourTarget(args, argumentMap, out handle);
    }

    internal static unsafe bool HasActiveClrJit()
    {
        // A diagnostic must not load the JIT profile into an interpreter process.
        if (IsInterpreterMode()) return false;
        string[] candidates =
        {
            "@rpath/libclrjit.dylib",
            "@executable_path/Frameworks/libclrjit.dylib",
            "libclrjit.dylib"
        };
        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out IntPtr handle) &&
                NativeLibrary.TryGetExport(handle, "getJit", out IntPtr getJitPtr))
            {
                var fn = (delegate* unmanaged[Cdecl]<IntPtr>)getJitPtr;
                return fn() != IntPtr.Zero;
            }
        }
        return false;
    }

    private static void ForcePlatformDetectionField<T>(string fieldName, T value)
    {
        var field = typeof(PlatformDetection).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static);
        if (field is not null && field.FieldType == typeof(T))
        {
            field.SetValue(null, value);
        }
    }
}
