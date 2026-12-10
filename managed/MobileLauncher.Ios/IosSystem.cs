using System.Reflection;
using System.Runtime.InteropServices;
using MonoMod.Core.Platforms;
using MonoMod.Utils;

namespace MobileLauncher.Ios;

/// <summary>
/// Custom MonoMod.Core ISystem for iOS ARM64 with JIT enabled (StikDebug/StikJIT/TrollStore).
/// Avoids MacOSSystem's unsigned /tmp dylib extraction by calling into signed native helpers
/// compiled into libmain.dylib.
/// </summary>
internal sealed class IosSystem : ISystem
{
    private readonly IosMemoryAllocator _allocator = new();

    public IosSystem()
    {
        DefaultAbi = CreateDarwinArm64Abi();
    }

    // Report OSX so MonoMod's Arm64 architecture and CoreCLR 11 runtime use the Darwin ARM64 ABI.
    public OSKind Target => OSKind.OSX;

    public SystemFeature Features => SystemFeature.RXPages | SystemFeature.MayUseNativeJitHooks;

    public Abi? DefaultAbi { get; }

    public IMemoryAllocator MemoryAllocator => _allocator;

    // Returning null prevents MonoMod from attempting to extract/dlopen a native exception helper.
    public INativeExceptionHelper? NativeExceptionHelper => null;

    public IEnumerable<LoadedModule> EnumerateLoadedModules()
    {
        int count = NativeIosMonoMod.GetImageCount();
        var modules = new List<LoadedModule>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            if (NativeIosMonoMod.GetImageInfo(i, out IntPtr baseAddress, out IntPtr namePtr) != 0 &&
                namePtr != IntPtr.Zero)
            {
                string? name = Marshal.PtrToStringUTF8(namePtr);
                if (!string.IsNullOrEmpty(name))
                {
                    modules.Add(new LoadedModule((ulong)baseAddress.ToInt64(), name, null));
                }
            }
        }

        return modules;
    }

    public IEnumerable<string?> EnumerateLoadedModuleFiles()
    {
        foreach (var module in EnumerateLoadedModules())
        {
            yield return module.FileName;
        }
    }

    public IntPtr GetSizeOfReadableMemory(IntPtr start, IntPtr guess)
    {
        nuint size = NativeIosMonoMod.GetReadableSize(start, (nuint)Math.Max(0, guess.ToInt64()));
        return (IntPtr)size;
    }

    public unsafe void PatchData(
        PatchTargetKind targetKind,
        IntPtr patchTarget,
        ReadOnlySpan<byte> data,
        Span<byte> backup)
    {
        if (data.IsEmpty)
        {
            return;
        }

        fixed (byte* srcPtr = data)
        fixed (byte* backupPtr = backup)
        {
            int result = NativeIosMonoMod.PatchData(
                (int)targetKind,
                patchTarget,
                (IntPtr)srcPtr,
                (nuint)data.Length,
                backup.IsEmpty ? IntPtr.Zero : (IntPtr)backupPtr,
                (nuint)backup.Length);
            if (result != 0)
            {
                throw new InvalidOperationException(
                    "iOS MonoMod PatchData failed at 0x" + patchTarget.ToInt64().ToString("X") +
                    " (len=" + data.Length.ToString() + ", kind=" + targetKind.ToString() + ", err=" + result.ToString() + "). " +
                    "Ensure JIT is enabled via StikDebug/StikJIT.");
            }
        }
    }

    public void FlushInstructionCache(IntPtr address, nuint size)
    {
        NativeIosMonoMod.FlushICache(address, size);
    }

    public IntPtr GetNativeJitHookConfig(uint runtimeId, int runtimeMajMin)
    {
        return NativeIosMonoMod.GetJitHookConfig(runtimeMajMin);
    }

    private static Abi? CreateDarwinArm64Abi()
    {
        var sysV = typeof(ISystem).Assembly.GetType("MonoMod.Core.Platforms.Systems.SystemVABI");
        var classifyMethod = sysV?.GetMethod("ClassifyARM64", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (classifyMethod is null)
        {
            return null;
        }

        var classifier = classifyMethod.CreateDelegate<Classifier>();
        return new Abi(
            new[] { SpecialArgumentKind.ThisPointer, SpecialArgumentKind.UserArguments },
            classifier,
            false);
    }
}

internal static class NativeIosMonoMod
{
    [DllImport("main", EntryPoint = "tml_ios_alloc_exec", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr Alloc(nuint size, int executable);

    [DllImport("main", EntryPoint = "tml_ios_alloc_exec_in_range", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr AllocInRange(nuint size, int executable, IntPtr target, IntPtr lowBound, IntPtr highBound);

    [DllImport("main", EntryPoint = "tml_ios_free_exec", CallingConvention = CallingConvention.Cdecl)]
    public static extern void Free(IntPtr ptr, nuint size);

    [DllImport("main", EntryPoint = "tml_ios_patch_data", CallingConvention = CallingConvention.Cdecl)]
    public static extern int PatchData(
        int targetKind,
        IntPtr dst,
        IntPtr src,
        nuint length,
        IntPtr backup,
        nuint backupLength);

    [DllImport("main", EntryPoint = "tml_ios_flush_icache", CallingConvention = CallingConvention.Cdecl)]
    public static extern void FlushICache(IntPtr address, nuint size);

    [DllImport("main", EntryPoint = "tml_ios_readable_size", CallingConvention = CallingConvention.Cdecl)]
    public static extern nuint GetReadableSize(IntPtr start, nuint guess);

    [DllImport("main", EntryPoint = "tml_ios_get_image_count", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetImageCount();

    [DllImport("main", EntryPoint = "tml_ios_get_image_info", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetImageInfo(int index, out IntPtr baseAddress, out IntPtr namePtr);

    [DllImport("main", EntryPoint = "tml_monomod_jit_config", CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr GetJitHookConfig(int abi);

    [DllImport("main", EntryPoint = "tml_ios_is_jit_enabled", CallingConvention = CallingConvention.Cdecl)]
    public static extern int IsJitEnabled();
}
