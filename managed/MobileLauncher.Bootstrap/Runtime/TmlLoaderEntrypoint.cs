using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using MobileLauncher.Bootstrap.Compatibility;
using MobileLauncher.Bootstrap.Platform;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;

namespace MobileLauncher.Bootstrap.Runtime;

public sealed class TmlLoaderEntrypoint
{
    private static IDisposable? _loggingHooksBypass;
    private int _started;
    private IosAssemblyPreparation? _iosPreparation;

    private sealed record IosAssemblyPreparation(
        string SourcePath,
        bool NoJit,
        bool UseCecil,
        Assembly? SupportAssembly,
        string LoadAssemblyPath,
        string? OverrideDirectory,
        string[] LibraryFiles);

    public void PrepareIosAssemblies(string assemblyPath, IAndroidBridge bridge, Assembly iosSupportAssembly)
    {
        ArgumentNullException.ThrowIfNull(iosSupportAssembly);
        if (!IsIosRuntime())
            throw new InvalidOperationException("The separate assembly preparation phase is only used on iOS.");
        if (Volatile.Read(ref _started) != 0)
            throw new InvalidOperationException("Restart the guest before preparing another game session.");

        _iosPreparation = null;
        string sourcePath = Path.GetFullPath(assemblyPath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("The selected tModLoader assembly was not found.", sourcePath);

        bool noJit = IsInterpreterMode();
        bool useCecil = noJit || Environment.GetEnvironmentVariable("TML_IOS_NATIVE_MONOMOD") != "1";
        Assembly? iosAssembly = null;
        string loadPath = sourcePath;
        string? overrideDirectory = null;
        IosCheckpoint("game-prepare-library-inventory-begin");
        bridge.SetStartupStatus("Preparing tModLoader", "Finding installed game libraries…", 0);
        string[] libraryFiles = IosLibraryInventory.Read(Path.Combine(Path.GetDirectoryName(sourcePath)!, "Libraries"));
        IosCheckpoint("game-prepare-library-inventory-ready");
        if (useCecil)
        {
            IosCheckpoint("game-prepare-cecil");
            Console.WriteLine("[MobileLauncher.Bootstrap] [1/4] Preparing iOS Cecil-patched assemblies (noJit=" + noJit.ToString() + ")...");
            Console.Out.Flush();
            // The host already loaded and initialized this exact support assembly.
            // Rediscovering it via GetAssemblies/GetName touches unrelated runtime metadata.
            iosAssembly = iosSupportAssembly;
            IosCheckpoint("game-prepare-support-reused");
            IosCheckpoint("game-prepare-compatibility-directory");
            string compatibilityDirectory = GetCompatibilityDirectory();
            IosCheckpoint("game-prepare-call-patcher");
            (loadPath, overrideDirectory) = PrepareIosNoJit(
                iosAssembly, sourcePath, compatibilityDirectory, bridge, libraryFiles);
        }

        _iosPreparation = new IosAssemblyPreparation(sourcePath, noJit, useCecil,
            iosAssembly, loadPath, overrideDirectory, libraryFiles);
        IosCheckpoint("game-preparation-ready");
    }

    public int Launch(
        string assemblyPath,
        string[] arguments,
        string workingDirectory,
        IAndroidBridge androidBridge)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("tModLoader can only be launched once per CoreCLR process.");
        }

        if (!File.Exists(assemblyPath))
        {
            throw new BootstrapStageException(BootstrapStage.Validation, "tModLoader assembly was not found: " + assemblyPath);
        }

        Directory.CreateDirectory(workingDirectory);
        Directory.SetCurrentDirectory(workingDirectory);

        try
        {
            var originalAssemblyPath = Path.GetFullPath(assemblyPath);
            var originalAssemblyDirectory = Path.GetDirectoryName(originalAssemblyPath)!;
            var monoModPath = GetCompatibilityDirectory();
            Environment.SetEnvironmentVariable("MONOMOD_PATH", monoModPath);

            bool isIos = IsIosRuntime();
            bool iosNoJit = isIos && IsInterpreterMode();
            bool useIosCecil = isIos && (iosNoJit || Environment.GetEnvironmentVariable("TML_IOS_NATIVE_MONOMOD") != "1");
            string loadAssemblyPath = originalAssemblyPath;
            string? overrideDirectory = null;
            Assembly? iosAssembly = null;
            string[]? libraryFiles = null;

            if (isIos)
            {
                var prepared = Interlocked.Exchange(ref _iosPreparation, null);
                if (prepared is null || prepared.SourcePath != originalAssemblyPath ||
                    prepared.NoJit != iosNoJit || prepared.UseCecil != useIosCecil)
                {
                    throw new BootstrapStageException(BootstrapStage.Validation,
                        "The selected game has no matching completed preparation. Prepare it before launching.");
                }
                loadAssemblyPath = prepared.LoadAssemblyPath;
                overrideDirectory = prepared.OverrideDirectory;
                iosAssembly = prepared.SupportAssembly;
                libraryFiles = prepared.LibraryFiles;
                if (useIosCecil && iosAssembly is not null)
                {
                    IosCheckpoint("game-configure-bridge");
                    ConfigureIosNoJit(iosAssembly, originalAssemblyDirectory, androidBridge);
                }
            }

            using var dependencies = new GameAssemblyResolver(originalAssemblyDirectory, monoModPath, overrideDirectory, libraryFiles);
            if (useIosCecil && !string.IsNullOrWhiteSpace(overrideDirectory))
            {
                // Preload patched companion assemblies so FNA/tML worker-thread Type.GetType()
                // and runtime detour references resolve to the cached copies immediately.
                foreach (string companion in new[] { "MonoMod.RuntimeDetour.dll", "ReLogic.dll" })
                {
                    string patchedCompanion = Path.Combine(overrideDirectory, companion);
                    if (!File.Exists(patchedCompanion))
                    {
                        continue;
                    }

                    string simpleName = Path.GetFileNameWithoutExtension(companion);
                    IosCheckpoint("game-load-companion-" + simpleName);
                    // Bind only this name. The runtime reuses an existing assembly, or
                    // GameAssemblyResolver supplies the prepared override when absent.
                    // Loading a patched path directly can conflict with an already-loaded
                    // assembly whose name/version match but whose MVID differs.
                    Assembly companionAssembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(simpleName));
                    if (!string.Equals(companionAssembly.Location, patchedCompanion, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(
                            "[MobileLauncher.Bootstrap] Note: " + simpleName + " is loaded from '" +
                            companionAssembly.Location + "'; prepared copy is '" + patchedCompanion + "'.");
                    }
                }
            }

            if (isIos) IosCheckpoint("game-load-assembly");
            Console.WriteLine("[MobileLauncher.Bootstrap] [2/4] Loading tModLoader from " + loadAssemblyPath);
            Console.Out.Flush();
            Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(loadAssemblyPath);
            if (useIosCecil && iosAssembly is not null)
            {
                AttachIosNoJitGameAssembly(iosAssembly, assembly);
            }

            if (!useIosCecil)
            {
                if (isIos) IosCheckpoint("game-install-hooks");
                Console.WriteLine("[MobileLauncher.Bootstrap] [3/4] Installing JIT compatibility hooks...");
                Console.Out.Flush();
                ApplyAndroidCompatibilityPatch(assembly);
            }

            if (isIos) IosCheckpoint("game-platform-services");
            using var platformServices = useIosCecil ? null : AndroidPlatformServiceProxy.TryConfigure(assembly, androidBridge);
            using var mobilePatches = (IsMobileRuntime() && !useIosCecil) ? LoadBundledPatches(assembly, androidBridge) : null;
            using var gameplay = (IsMobileRuntime() && !useIosCecil) ? LoadBundledGameplay() : null;
            using var importedCompatibility = (IsMobileRuntime() && !useIosCecil)
                ? new ImportedGameCompatibility(assembly, androidBridge, platformServices is null)
                : null;
            LogPlatformConfiguration(androidBridge, platformServices is not null, iosNoJit);
            MethodInfo? entryPoint = assembly.EntryPoint;
            if (entryPoint is null)
            {
                throw new BootstrapStageException(BootstrapStage.Runtime, "tModLoader assembly has no entry point.");
            }

            Console.WriteLine("[MobileLauncher.Bootstrap] [4/4] Invoking entry point " +
                entryPoint.DeclaringType?.FullName + "." + entryPoint.Name + "...");
            Console.Out.Flush();

            if (isIos) IosCheckpoint("game-invoke-entry");
            SynchronizationContext? previousSyncContext = isIos ? SynchronizationContext.Current : null;
            try
            {
                // ReLogic dispatches GPU uploads to its own main-thread queue; clear UIKit's
                // SynchronizationContext so Task.Yield() resumes on the thread pool without stalling.
                if (isIos)
                {
                    SynchronizationContext.SetSynchronizationContext(null);
                }

                object? result;
                if (isIos && !useIosCecil &&
                    string.Equals(entryPoint.DeclaringType?.FullName, "Terraria.MonoLaunch", StringComparison.Ordinal) &&
                    assembly.GetType("Terraria.Program", throwOnError: false)?.GetMethod(
                        "LaunchGame",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                        binder: null,
                        new[] { typeof(string[]), typeof(bool) },
                        modifiers: null) is { } iosLaunchGame)
                {
                    // Bypass desktop MonoLaunch OS checks on iOS JIT launches.
                    result = iosLaunchGame.Invoke(null, new object?[] { arguments, true });
                }
                else
                {
                    result = entryPoint.GetParameters().Length == 0
                        ? entryPoint.Invoke(null, null)
                        : entryPoint.Invoke(null, new object?[] { arguments });
                }
                return result is int exitCode ? exitCode : 0;
            }
            finally
            {
                if (isIos)
                {
                    SynchronizationContext.SetSynchronizationContext(previousSyncContext);
                }
                if (useIosCecil && iosAssembly is not null)
                {
                    CleanupIosNoJit(iosAssembly);
                }
            }
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw new BootstrapStageException(BootstrapStage.Game, "tModLoader entry point failed.", exception.InnerException);
        }
    }

    [DllImport("main", EntryPoint = "tml_ios_runtime_checkpoint")]
    private static extern void IosCheckpoint([MarshalAs(UnmanagedType.LPUTF8Str)] string stage);

    private static string GetCompatibilityDirectory()
    {
        string path = Path.Combine(AppContext.BaseDirectory, IsIosRuntime() ? "MonoMod.iOS" : "MonoMod.Android");
        return IsIosRuntime() && !Directory.Exists(path) ? AppContext.BaseDirectory : path;
    }

    private static IDisposable? LoadBundledPatches(Assembly game, IAndroidBridge bridge)
    {
        // Only this fixed app-owned path may provide executable patches.
        var path = Path.Combine(AppContext.BaseDirectory, "MobileLauncher.Patches.dll");
        if (IsIosRuntime() && !File.Exists(path))
        {
            Console.WriteLine("[MobileLauncher.Bootstrap] Optional MobileLauncher.Patches.dll not bundled; continuing without patches.");
            return null;
        }
        var patches = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        var entry = patches.GetType("MobileLauncher.Patches.PatchSession", true)!
            .GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)!;
        return (IDisposable)entry.Invoke(null, new object[] { game, bridge })!;
    }

    private static IDisposable? LoadBundledGameplay()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "MobileLauncher.Gameplay.dll");
        if (IsIosRuntime() && !File.Exists(path))
        {
            Console.WriteLine("[MobileLauncher.Bootstrap] Optional MobileLauncher.Gameplay.dll not bundled; continuing without touch overlay.");
            return null;
        }
        var gameplay = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
        var initialize = gameplay.GetType("MobileJoystick.MobileControlsSession", true)!
            .GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)!;
        return (IDisposable)initialize.Invoke(null, null)!;
    }

    private static void LogPlatformConfiguration(IAndroidBridge bridge, bool servicesConfigured, bool iosNoJit)
    {
        var platformType = Type.GetType("ReLogic.OS.Platform, ReLogic", throwOnError: false);
        var isAndroid = platformType?.GetProperty("IsAndroid", BindingFlags.Public | BindingFlags.Static)
            ?.GetValue(null) as bool? ?? false;
        Console.WriteLine(
            "[MobileLauncher.Bootstrap] PlatformType=" + (IsIosRuntime() ? "iOS" : isAndroid ? "Android" : "Other") + "; " +
            "iosNoJit=" + iosNoJit.ToString() + "; files=" + bridge.FilesDirectory + "; cache=" + bridge.CacheDirectory + "; " +
            "platformServicesConfigured=" + servicesConfigured.ToString());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string PatchedTmlPath, string CacheDirectory) PrepareIosNoJit(
        Assembly iosAssembly,
        string originalAssemblyPath,
        string monoModPath,
        IAndroidBridge bridge,
        string[] libraryFiles)
    {
        IosCheckpoint("game-prepare-resolve-patcher");
        var patcherType = iosAssembly.GetType("MobileLauncher.Ios.IosNoJitPatcher", throwOnError: true)!;
        IosCheckpoint("game-prepare-resolve-method");
        var prepareMethod = patcherType.GetMethod("PrepareCachedAssemblies", BindingFlags.Public | BindingFlags.Static)!;
        IosCheckpoint("game-prepare-progress-callback");
        var reporter = new IosPreparationReporter(bridge);
        var progress = new Action<string, string, int>(reporter.Report);
        IosCheckpoint("game-prepare-invoke-patcher");
        var result = prepareMethod.Invoke(null, new object?[]
        {
            originalAssemblyPath, bridge.CacheDirectory, monoModPath, null,
            progress, libraryFiles
        })!;
        IosCheckpoint("game-prepare-read-result");
        string patchedTmlPath = (string)result.GetType().GetProperty("PatchedTmlPath")!.GetValue(result)!;
        string cacheDirectory = (string)result.GetType().GetProperty("CacheDirectory")!.GetValue(result)!;
        bool cacheHit = (bool)result.GetType().GetProperty("CacheHit")!.GetValue(result)!;
        int appliedPatches = (int)result.GetType().GetProperty("AppliedPatches")!.GetValue(result)!;

        Console.WriteLine(
            "[MobileLauncher.Bootstrap] iOS assemblies prepared: cacheHit=" + cacheHit.ToString() +
            ", patches=" + appliedPatches.ToString() + ", dir=" + cacheDirectory);
        return (patchedTmlPath, cacheDirectory);
    }

    private sealed class IosPreparationReporter(IAndroidBridge bridge)
    {
        private string? _lastDetail;
        private int _lastPercent = -1;

        public void Report(string stage, string detail, int percent)
        {
            // Native rows already contain timestamps. Progress must not depend on
            // initializing Stopwatch or formatting a timer before the first marker.
            IosCheckpoint("game-prepare-" + stage);
            // Compatibility probes keep every durable boundary without flooding
            // the visible log and UIKit with the same status dozens of times.
            if (_lastDetail == detail && _lastPercent == percent) return;
            _lastDetail = detail;
            _lastPercent = percent;
            bridge.SetStartupStatus("Preparing tModLoader", detail, percent);
            Console.WriteLine("[iOS preparation] " + detail);
            Console.Out.Flush();
        }
    }

    private static void ConfigureIosNoJit(
        Assembly iosAssembly,
        string originalAssemblyDirectory,
        IAndroidBridge bridge)
    {
        var contentRoot = Environment.GetEnvironmentVariable("TML_ANDROID_CONTENT")
            ?? throw new BootstrapStageException(BootstrapStage.Validation, "No Terraria Content directory configured.");

        // Bind static No-JIT bridge callbacks before loading/invoking the patched game assembly.
        var bridgeType = iosAssembly.GetType("MobileLauncher.Ios.IosNoJitBridge", throwOnError: true)!;
        var resolverDelegateType = bridgeType.GetNestedType("DisplayModeResolver", BindingFlags.Public)!;
        var displayResolver = new NoJitDisplayResolver(bridge);
        var resolverDelegate = Delegate.CreateDelegate(
            resolverDelegateType,
            displayResolver,
            typeof(NoJitDisplayResolver).GetMethod(nameof(NoJitDisplayResolver.Resolve))!);

        var configureMethod = bridgeType.GetMethod("Configure", BindingFlags.Public | BindingFlags.Static)!;
        configureMethod.Invoke(null, new object?[]
        {
            contentRoot,
            originalAssemblyDirectory,
            new Action<string>(url => bridge.OpenUrl(url)),
            new Action<string>(msg => bridge.ShowToast(msg)),
            new Func<string?>(() => bridge.GetClipboardText()),
            new Action<string>(text => bridge.SetClipboardText(text)),
            new Action<bool>(visible => bridge.SetImeVisible(visible)),
            new Action(() =>
            {
                bridge.PumpEvents();
                while (bridge.Events.TryDequeue(out _)) { }
            }),
            resolverDelegate
        });
        bridgeType.GetMethod("SetHideStartupStatus", BindingFlags.Public | BindingFlags.Static)
            ?.Invoke(null, new object?[] { new Action(() => bridge.HideStartupStatus()) });

    }

    private static void AttachIosNoJitGameAssembly(Assembly iosAssembly, Assembly gameAssembly)
    {
        var bridgeType = iosAssembly.GetType("MobileLauncher.Ios.IosNoJitBridge", throwOnError: true)!;
        bridgeType.GetMethod("AttachGameAssembly", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, new object?[] { gameAssembly });
    }

    private static void CleanupIosNoJit(Assembly iosAssembly)
    {
        iosAssembly.GetType("MobileLauncher.Ios.ManagedHookSlot", throwOnError: false)
            ?.GetMethod("ClearAll", BindingFlags.Public | BindingFlags.Static)
            ?.Invoke(null, null);
        iosAssembly.GetType("MobileLauncher.Ios.IosNoJitBridge", throwOnError: false)
            ?.GetMethod("Reset", BindingFlags.Public | BindingFlags.Static)
            ?.Invoke(null, null);
    }

    private sealed class NoJitDisplayResolver
    {
        private readonly IAndroidBridge _bridge;
        private readonly bool _autoScale;
        private readonly int _renderPercent;
        private readonly bool _fixed1080p;
        private int _lastW = -1;
        private int _lastH = -1;
        private int _cachedW;
        private int _cachedH;
        private bool _fullscreenApplied;

        public NoJitDisplayResolver(IAndroidBridge bridge)
        {
            _bridge = bridge;
            string? env = Environment.GetEnvironmentVariable("TML_RENDER_RESOLUTION_PERCENT");
            _autoScale = string.Equals(env, "auto", StringComparison.OrdinalIgnoreCase);
            _ = int.TryParse(env, out _renderPercent);
            _fixed1080p = Environment.GetEnvironmentVariable("TML_FIXED_2400_1080") == "1";
        }

        public void Resolve(ref int width, ref int height, ref bool fullscreen)
        {
            if (_bridge.TryGetDisplaySize(out int rawW, out int rawH))
            {
                if (rawW != _lastW || rawH != _lastH)
                {
                    (int normW, int normH) = AndroidDisplayResolution.NormalizeLandscape(rawW, rawH);
                    int targetPercent = _autoScale
                        ? AndroidDisplayResolution.RecommendPercentForDisplay(normW, normH)
                        : _renderPercent;
                    if (_fixed1080p)
                    {
                        (normW, normH) = (2400, 1080);
                    }
                    else if (AndroidDisplayResolution.IsValidScalePercent(targetPercent) &&
                             targetPercent < AndroidDisplayResolution.MaxScalePercent)
                    {
                        (normW, normH) = AndroidDisplayResolution.Scale(normW, normH, targetPercent, 800, 720);
                    }

                    _lastW = rawW;
                    _lastH = rawH;
                    _cachedW = normW;
                    _cachedH = normH;
                    _fullscreenApplied = false;
                }

                width = _cachedW;
                height = _cachedH;
                fullscreen = true;
            }

            if (!_fullscreenApplied)
            {
                _bridge.SetFullscreen(true);
                _fullscreenApplied = true;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ApplyAndroidCompatibilityPatch(Assembly assembly)
    {
        if (!IsMobileRuntime())
        {
            return;
        }

        if (!IsIosRuntime())
        {
            ConfigureMonoModArchitecture(RuntimeInformation.ProcessArchitecture);
        }
        var loggingHooks = assembly.GetType("Terraria.ModLoader.Engine.LoggingHooks");
        var initialize = loggingHooks?.GetMethod(
            "Init",
            BindingFlags.Static | BindingFlags.NonPublic);
        if (initialize is null)
        {
            throw new BootstrapStageException(BootstrapStage.Runtime, "tModLoader LoggingHooks.Init was not found.");
        }

        _loggingHooksBypass = JitCompatibilityHooks.InstallLoggingBypass(initialize);
        Console.WriteLine("[MobileLauncher.Bootstrap] Applied " + (IsIosRuntime() ? "iOS" : "Android") + " LoggingHooks MonoMod hook.");
    }

    private static class JitCompatibilityHooks
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static IDisposable InstallLoggingBypass(MethodInfo initialize) =>
            new Hook(initialize, new Action<Action>(SkipUnsupportedAndroidLoggingHooks));

        private static void SkipUnsupportedAndroidLoggingHooks(Action original)
        {
        }
    }

    private static void ConfigureMonoModArchitecture(Architecture processArchitecture)
    {
        var expected = processArchitecture switch
        {
            Architecture.Arm64 => ArchitectureKind.Arm64,
            Architecture.X64 => ArchitectureKind.x86_64,
            _ => throw new PlatformNotSupportedException("Unsupported Android process architecture: " + processArchitecture.ToString())
        };
        var detected = PlatformDetection.Architecture;
        if (detected == expected) return;

        // The bundled MonoMod caches the kernel's platform string before creating
        // its first PlatformTriple. The running CoreCLR knows its own instruction set.
        var field = typeof(PlatformDetection).GetField("arch", BindingFlags.NonPublic | BindingFlags.Static);
        if (field?.FieldType != typeof(ArchitectureKind))
            throw new PlatformNotSupportedException("Cannot correct MonoMod architecture " + detected.ToString() + " to " + expected.ToString() + ".");
        field.SetValue(null, expected);
        Console.WriteLine("[MobileLauncher.Bootstrap] Corrected MonoMod architecture " + detected.ToString() + " to " + expected.ToString() + ".");
    }

    private static bool IsAndroidRuntime() => OperatingSystem.IsAndroid() ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANDROID_ROOT"));

    private static bool IsIosRuntime() => OperatingSystem.IsIOS() ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TML_IOS"));

    private static bool IsInterpreterMode()
    {
        if (Environment.GetEnvironmentVariable("TML_IOS_NOJIT") == "1")
        {
            return true;
        }
        string? raw = Environment.GetEnvironmentVariable("DOTNET_InterpMode");
        return !string.IsNullOrWhiteSpace(raw) && raw != "0";
    }

    private static bool IsMobileRuntime() => IsAndroidRuntime() || IsIosRuntime();
}
