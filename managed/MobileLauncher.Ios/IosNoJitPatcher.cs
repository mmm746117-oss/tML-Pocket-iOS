using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MobileLauncher.Ios;

public sealed record NoJitPatchResult(
    string PatchedTmlPath,
    string CacheDirectory,
    string OriginalGameDirectory,
    bool CacheHit,
    int AppliedPatches);

/// <summary>
/// On-device Mono.Cecil pre-patcher for true standalone iOS No-JIT mode (DOTNET_InterpMode != 0).
/// Rewrites and caches tModLoader.dll (plus optional ReLogic.dll and MonoMod.RuntimeDetour.dll)
/// under &lt;cacheRoot&gt;/ios-nojit/&lt;sha256&gt;/ so repeat launches reuse prepared output without runtime detours.
/// </summary>
public static class IosNoJitPatcher
{
    private const string PatcherVersion = "tml-ios-nojit-v7";
    private const string DetourError =
        "Runtime detours are unavailable on iOS in No-JIT (interpreter) mode. Enable JIT (StikDebug/TrollStore) to use this mod.";

    public static NoJitPatchResult PrepareCachedAssemblies(
        string sourceTmlPath,
        string cacheRoot,
        string? compatibilityDirectory = null,
        IEnumerable<string>? preparedHookTargets = null,
        Action<string, string, int>? progress = null,
        string[]? libraryFiles = null)
    {
        if (string.IsNullOrWhiteSpace(sourceTmlPath) || !File.Exists(sourceTmlPath))
        {
            throw new FileNotFoundException("tModLoader assembly was not found for No-JIT patching.", sourceTmlPath);
        }

        string fullSourcePath = Path.GetFullPath(sourceTmlPath);
        string originalGameDir = Path.GetDirectoryName(fullSourcePath)!;
        string tmlFileName = Path.GetFileName(fullSourcePath);
        libraryFiles = IosPreparationFiles.LibraryFiles(originalGameDir, libraryFiles);

        progress?.Invoke("companions-relogic", "Finding game support libraries…", 0);
        string? reLogicPath = FindCompanionAssembly(originalGameDir, null, "ReLogic.dll", libraryFiles);
        progress?.Invoke("companions-detour", "Finding compatibility libraries…", 2);
        string? detourPath = FindCompanionAssembly(originalGameDir, compatibilityDirectory, "MonoMod.RuntimeDetour.dll", libraryFiles);

        string[] normalizedHooks = preparedHookTargets?
            .Select(s => s.Trim())
            .Where(s => s.Length > 0 && !s.StartsWith('#'))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray() ?? Array.Empty<string>();

        string cacheKey = ComputeCacheKey(fullSourcePath, reLogicPath, detourPath, normalizedHooks, progress);
        string noJitRoot = Path.Combine(Path.GetFullPath(cacheRoot), "ios-nojit");
        string cacheDir = Path.Combine(noJitRoot, cacheKey);
        string cachedTmlPath = Path.Combine(cacheDir, tmlFileName);
        string readyMarker = Path.Combine(cacheDir, ".ready");

        progress?.Invoke("cache-check", "Checking prepared game files…", 12);
        if (File.Exists(readyMarker) && File.Exists(cachedTmlPath) &&
            (reLogicPath is null || File.Exists(Path.Combine(cacheDir, "ReLogic.dll"))) &&
            (detourPath is null || File.Exists(Path.Combine(cacheDir, "MonoMod.RuntimeDetour.dll"))))
        {
            progress?.Invoke("cache-hit", "Prepared game files are ready.", 100);
            Console.WriteLine("[iOS No-JIT] Cache hit: " + cacheDir);
            return new NoJitPatchResult(cachedTmlPath, cacheDir, originalGameDir, CacheHit: true, AppliedPatches: 0);
        }

        progress?.Invoke("runtime-check", "Checking iOS runtime compatibility…", 13);
        IosRuntimeCompatibility.Verify(stage => progress?.Invoke(stage, "Checking iOS runtime compatibility…", 13));

        Directory.CreateDirectory(noJitRoot);
        string stagingDir = Path.Combine(noJitRoot, ".staging-" + cacheKey[..12] + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);

        try
        {
            int totalPatches = 0;
            totalPatches += PatchTModLoaderFile(
                fullSourcePath,
                Path.Combine(stagingDir, tmlFileName),
                originalGameDir,
                compatibilityDirectory,
                normalizedHooks,
                progress,
                libraryFiles);

            if (reLogicPath is not null)
            {
                totalPatches += PatchReLogicFile(
                    reLogicPath,
                    Path.Combine(stagingDir, "ReLogic.dll"),
                    originalGameDir,
                    compatibilityDirectory,
                    progress,
                    libraryFiles);
            }

            if (detourPath is not null)
            {
                totalPatches += PatchRuntimeDetourFile(
                    detourPath,
                    Path.Combine(stagingDir, "MonoMod.RuntimeDetour.dll"),
                    originalGameDir,
                    compatibilityDirectory,
                    progress,
                    libraryFiles);
            }

            // The last cancellable progress notification precedes the publication boundary.
            // A completed cache remains reusable even if its completion observer fails.
            progress?.Invoke("cache-publish", "Saving prepared game files…", 95);
            File.WriteAllText(
                Path.Combine(stagingDir, ".ready"),
                "version=" + PatcherVersion + "\npatches=" + totalPatches.ToString() + "\n");

            if (Directory.Exists(cacheDir))
            {
                IosPreparationFiles.RemoveCache(noJitRoot, cacheKey);
            }

            Directory.Move(stagingDir, cacheDir);
            IosPreparationFiles.PruneCaches(noJitRoot, cacheKey);

            progress?.Invoke("complete", "Game preparation complete.", 100);
            Console.WriteLine("[iOS No-JIT] Prepared cached assemblies (" + totalPatches.ToString() + " patches) at " + cacheDir);
            return new NoJitPatchResult(cachedTmlPath, cacheDir, originalGameDir, CacheHit: false, AppliedPatches: totalPatches);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try
                {
                    IosPreparationFiles.RemoveCache(noJitRoot, Path.GetFileName(stagingDir));
                }
                catch
                {
                    // Best-effort cleanup of failed staging directory.
                }
            }
        }
    }

    public static int PatchTModLoaderFile(
        string sourcePath,
        string outputPath,
        string? gameDirectory = null,
        string? compatibilityDirectory = null,
        IEnumerable<string>? preparedHookTargets = null,
        Action<string, string, int>? progress = null,
        string[]? libraryFiles = null)
    {
        progress?.Invoke("tml-resolver", "Finding tModLoader dependencies…", 15);
        using var resolver = CreateResolver(sourcePath, gameDirectory, compatibilityDirectory, libraryFiles);
        progress?.Invoke("tml-read", "Reading tModLoader assemblies…", 20);
        using var assembly = AssemblyDefinition.ReadAssembly(
            sourcePath,
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true });

        progress?.Invoke("tml-patch", "Preparing tModLoader for iOS…", 25);
        int patches = PatchTModLoaderModule(assembly.MainModule, preparedHookTargets);
        progress?.Invoke("tml-write", "Writing prepared tModLoader…", 55);
        WriteAssembly(assembly, outputPath);
        return patches;
    }

    public static int PatchReLogicFile(
        string sourcePath,
        string outputPath,
        string? gameDirectory = null,
        string? compatibilityDirectory = null,
        Action<string, string, int>? progress = null,
        string[]? libraryFiles = null)
    {
        progress?.Invoke("relogic-resolver", "Finding game library dependencies…", 65);
        using var resolver = CreateResolver(sourcePath, gameDirectory, compatibilityDirectory, libraryFiles);
        progress?.Invoke("relogic-read", "Reading game support libraries…", 67);
        using var assembly = AssemblyDefinition.ReadAssembly(
            sourcePath,
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true });

        progress?.Invoke("relogic-patch", "Preparing game support libraries…", 69);
        int patches = PatchReLogicModule(assembly.MainModule);
        progress?.Invoke("relogic-write", "Writing prepared game libraries…", 72);
        WriteAssembly(assembly, outputPath);
        return patches;
    }

    public static int PatchRuntimeDetourFile(
        string sourcePath,
        string outputPath,
        string? gameDirectory = null,
        string? compatibilityDirectory = null,
        Action<string, string, int>? progress = null,
        string[]? libraryFiles = null)
    {
        progress?.Invoke("detour-resolver", "Finding compatibility dependencies…", 78);
        using var resolver = CreateResolver(sourcePath, gameDirectory, compatibilityDirectory, libraryFiles);
        progress?.Invoke("detour-read", "Reading compatibility libraries…", 80);
        using var assembly = AssemblyDefinition.ReadAssembly(
            sourcePath,
            new ReaderParameters { AssemblyResolver = resolver, InMemory = true });

        progress?.Invoke("detour-patch", "Preparing compatibility libraries…", 82);
        int patches = PatchRuntimeDetourModule(assembly.MainModule);
        progress?.Invoke("detour-write", "Writing prepared compatibility libraries…", 90);
        WriteAssembly(assembly, outputPath);
        return patches;
    }

    internal static int PatchTModLoaderModule(ModuleDefinition mod, IEnumerable<string>? preparedHookTargets = null)
    {
        // Select the imported Windows verification profile without changing the
        // upstream executable hash checks or invoking desktop native libraries.
        int count = IosInstallVerifierPatcher.Patch(mod);

        // 0. Bypass desktop MonoLaunch platform checks (RuntimeInformation.IsOSPlatform(OSX) is false on iOS).
        if (TryGetMethod(mod, "Terraria.MonoLaunch", "get_NativePlatformDir") is { HasBody: true } nativePlatDir)
        {
            Rewrite(nativePlatDir, Instruction.Create(OpCodes.Ldstr, "OSX"), Instruction.Create(OpCodes.Ret));
            count++;
        }
        if (TryGetMethod(mod, "Terraria.MonoLaunch", "Main", parameterCount: 1) is { HasBody: true } monoLaunchMain &&
            TryGetMethod(mod, "Terraria.Program", "LaunchGame", parameterCount: 2) is { } launchGame)
        {
            Rewrite(
                monoLaunchMain,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldc_I4_1),
                Instruction.Create(OpCodes.Call, launchGame),
                Instruction.Create(OpCodes.Ret));
            count++;
        }

        // 1. No-op desktop/detour initialization hooks.
        count += RewriteNoOp(mod, "Terraria.ModLoader.Engine.LoggingHooks", "Init");
        count += RewriteNoOp(mod, "Terraria.ModLoader.MonoModHooks", "Initialize");
        count += RewriteNoOp(mod, "Terraria.ModLoader.Engine.FNAFixes", "Init");
        count += RewriteNoOp(mod, "Terraria.ModLoader.Core.MemoryTracking", "InGameUpdate");
        count += RewriteNoOp(mod, "Terraria.ModLoader.Engine.FileAssociationSupport", "UpdateFileAssociation");
        count += RewriteNoOp(mod, "Terraria.ModLoader.Engine.FolderShortcutSupport", "UpdateFolderShortcuts");

        if (TryGetMethod(mod, "Terraria.ModLoader.ModLoader", "EngineInit") is { HasBody: true } engineInit)
        {
            count += OmitCallsContaining(engineInit, "UpdateFileAssociation");
            count += OmitCallsContaining(engineInit, "UpdateFolderShortcuts");
            count += OmitCallsContaining(engineInit, "MonoModHooks::Initialize");
            count += OmitCallsContaining(engineInit, "FNAFixes::Init");
        }

        if (TryGetMethod(mod, "Terraria.ModLoader.Logging", "LogStartup") is { HasBody: true } logStartup)
        {
            count += OmitCallsContaining(logStartup, "LoggingHooks::Init");
        }

        // Skip desktop file-system probes, FAudio log redirects, first-chance exception symbol tracing,
        // and unsupported System.Drawing screenshot capture in interpreter mode.
        if (TryGetMethod(mod, "Terraria.Program", "StartupSequenceTml") is { HasBody: true } startupTml)
        {
            count += OmitCallsContaining(startupTml, "ControlledFolderAccessSupport::CheckFileSystemAccess");
            count += OmitCallsContaining(startupTml, "FNALogging::RedirectLogs");
        }
        count += RewriteNoOp(mod, "Terraria.ModLoader.Engine.FNALogging", "PostAudioInit");
        count += RewriteNoOp(mod, "Terraria.ModLoader.Logging", "FirstChanceExceptionHandler");
        count += RewriteNoOp(mod, "Terraria.Graphics.Capture.CaptureInterface", "QuickScreenshot");
        count += RewriteNoOp(mod, "Terraria.Graphics.Capture.CaptureManager", "Capture");

        // Skip eager full-assembly reflection/JIT scan in StartForceLoad (~20-40s speedup on interpreter).
        if (TryGetMethod(mod, "Terraria.Program", "StartForceLoad") is { HasBody: true } startForceLoad)
        {
            var skipField = mod.GetType("Terraria.Main")?.Fields.FirstOrDefault(f => f.Name == "SkipAssemblyLoad" && f.IsStatic);
            if (skipField is not null)
            {
                PrependInstructions(
                    startForceLoad,
                    Instruction.Create(OpCodes.Ldc_I4_1),
                    Instruction.Create(OpCodes.Stsfld, skipField));
                count++;
            }
            else
            {
                var loadedField = mod.GetType("Terraria.Program")?.Fields.FirstOrDefault(f => f.Name == "LoadedEverything" && f.IsStatic);
                if (loadedField is not null)
                {
                    Rewrite(
                        startForceLoad,
                        Instruction.Create(OpCodes.Ldc_I4_1),
                        Instruction.Create(OpCodes.Stsfld, loadedField),
                        Instruction.Create(OpCodes.Ret));
                    count++;
                }
            }
        }

        // Return fatal startup errors to the launcher log viewer instead of killing the iOS app process.
        if (TryGetMethod(mod, "Terraria.ModLoader.Engine.ErrorReporting", "FatalExit", parameterCount: 1) is { HasBody: true } fatal1)
        {
            Rewrite(
                fatal1,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldnull),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.ThrowFatalExit))),
                Instruction.Create(OpCodes.Ret));
            count++;
        }
        if (TryGetMethod(mod, "Terraria.ModLoader.Engine.ErrorReporting", "FatalExit", parameterCount: 2) is { HasBody: true } fatal2)
        {
            Rewrite(
                fatal2,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.ThrowFatalExit))),
                Instruction.Create(OpCodes.Ret));
            count++;
        }

        // Guard desktop Process memory probes (working-set / private-memory) that throw on iOS.
        if (TryGetMethod(mod, "Terraria.ModLoader.Core.MemoryTracking", "Finish") is { HasBody: true } finishMemory)
        {
            WrapMethodInTryCatch(finishMemory, "MemoryTracking.Finish");
            count++;
        }
        if (TryGetMethod(mod, "Terraria.ModLoader.UI.UIMemoryBar", "RecalculateMemory") is { HasBody: true } recalcMemory)
        {
            WrapMethodInTryCatch(recalcMemory, "UIMemoryBar.RecalculateMemory");
            count++;
        }

        // Keep upstream override checks in ForceJITOnMethod and omit only eager RuntimeHelpers.PrepareMethod.
        if (TryGetMethod(mod, "Terraria.ModLoader.Core.AssemblyManager", "ForceJITOnMethod") is { HasBody: true } forceJit)
        {
            count += OmitPrepareMethodCalls(forceJit);
        }

        // Omit desktop MonoMod hook at the tail of AssemblyRedirects..cctor while preserving the redirect map.
        if (TryGetMethod(mod, "Terraria.ModLoader.Core.AssemblyManager/AssemblyRedirects", ".cctor") is { HasBody: true } redirectsCctor)
        {
            count += StripAssemblyRedirectsDetour(redirectsCctor);
        }

        // 2. Wire offline & iOS static bridge equivalents (zero MonoMod detours).
        if (TryGetMethod(mod, "Terraria.Social.SocialAPI", "Initialize") is { HasBody: true } socialInit)
        {
            if (ForceSocialModeNone(mod, socialInit))
            {
                count++;
            }
        }

        if (TryGetMethod(mod, "Terraria.Social.Steam.SteamedWraps", "Initialize") is { HasBody: true } steamInit)
        {
            Rewrite(
                steamInit,
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.SteamedWrapsInitialize))),
                Instruction.Create(OpCodes.Ret));
            count++;
        }

        if (TryGetMethod(mod, "Terraria.Social.Steam.SteamedWraps", "TryInitViaGameServer") is { HasBody: true } tryGameServer)
        {
            Rewrite(tryGameServer, Instruction.Create(OpCodes.Ldc_I4_0), Instruction.Create(OpCodes.Ret));
            count++;
        }

        if (TryGetMethod(mod, "Terraria.ModLoader.Core.ModOrganizer", "DetectAbnormalSteamWorkshopDownloads") is { HasBody: true } workshopCheck)
        {
            RewriteAbnormalWorkshopCheck(mod, workshopCheck);
            count++;
        }

        if (TryGetMethod(mod, "Terraria.Main", "InitTMLContentManager") is { HasBody: true } initContent)
        {
            Rewrite(
                initContent,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.InitTMLContentManager))),
                Instruction.Create(OpCodes.Ret));
            count++;
        }

        if (TryGetMethod(mod, "Terraria.Utils", "OpenToURL", parameterCount: 1) is { HasBody: true } openUrl)
        {
            Rewrite(
                openUrl,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.OpenToUrl))),
                Instruction.Create(OpCodes.Ret));
            count++;
        }

        if (TryGetMethod(mod, "Terraria.Utils", "OpenFolder", parameterCount: 1) is { HasBody: true } openFolder)
        {
            Rewrite(
                openFolder,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.OpenFolder))),
                Instruction.Create(OpCodes.Ret));
            count++;
        }

        if (TryGetMethod(mod, "Terraria.Main", "SetDisplayMode", parameterCount: 3) is { HasBody: true } setDisplayMode &&
            setDisplayMode.IsStatic &&
            setDisplayMode.Parameters[0].ParameterType.FullName == "System.Int32" &&
            setDisplayMode.Parameters[1].ParameterType.FullName == "System.Int32" &&
            setDisplayMode.Parameters[2].ParameterType.FullName == "System.Boolean")
        {
            PrependInstructions(
                setDisplayMode,
                Instruction.Create(OpCodes.Ldarga, setDisplayMode.Parameters[0]),
                Instruction.Create(OpCodes.Ldarga, setDisplayMode.Parameters[1]),
                Instruction.Create(OpCodes.Ldarga, setDisplayMode.Parameters[2]),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.ResolveDisplayMode))));
            count++;
        }

        if (TryGetMethod(mod, "Terraria.GameInput.PlayerInput", "MouseInput", parameterCount: 0) is { HasBody: true } mouseInput)
        {
            PrependInstructions(
                mouseInput,
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.PumpEvents))));
            count++;
        }

        // Trigger iOS software keyboard when tML UI text inputs receive focus/click.
        foreach (string textInputMethod in new[] { "Focus", "LeftClick" })
        {
            if (TryGetMethod(mod, "Terraria.ModLoader.UI.UIFocusInputTextField", textInputMethod) is { HasBody: true } inputMethod)
            {
                InsertBeforeEveryRet(
                    inputMethod,
                    Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.RequestImeVisible))));
                count++;
            }
        }

        // Apply mobile/interpreter defaults once Main.LoadContent finishes.
        if (TryGetMethod(mod, "Terraria.Main", "LoadContent") is { HasBody: true } loadContent)
        {
            InsertBeforeEveryRet(
                loadContent,
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.OnAfterLoadContent))));
            count++;
        }

        // Jetsam mapTarget release on clearMap + edge-chunk shrink + world-sized Tilemap compaction.
        if (TryGetMethod(mod, "Terraria.WorldGen", "clearWorld", parameterCount: 0) is { HasBody: true } clearWorld)
        {
            PrependInstructions(
                clearWorld,
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.OnBeforeClearWorld))));
            count++;
        }

        if (TryGetMethod(mod, "Terraria.Main", "DrawToMap") is { HasBody: true, HasThis: true } drawToMap)
        {
            PrependInstructions(
                drawToMap,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.OnBeforeDrawToMap))));
            count++;
        }

        if (TryGetMethod(mod, "Terraria.Main", "checkMap", parameterCount: 2) is { HasBody: true, HasThis: true } checkMap &&
            checkMap.Parameters[0].ParameterType.FullName == "System.Int32" &&
            checkMap.Parameters[1].ParameterType.FullName == "System.Int32")
        {
            InsertBeforeEveryRet(
                checkMap,
                Instruction.Create(OpCodes.Ldarg_0),
                Instruction.Create(OpCodes.Ldarg_1),
                Instruction.Create(OpCodes.Ldarg_2),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.OnAfterCheckMap))));
            count++;
        }

        // 3. Managed On_* hook dispatch + graceful IL_* Modify fallback + Unload ClearAll.
        var monoModHooks = mod.GetType("Terraria.ModLoader.MonoModHooks");
        if (monoModHooks is not null)
        {
            var addForMethod = ImportSlotMethod(mod, nameof(ManagedHookSlot.AddForMethod));
            var skipModify = ImportSlotMethod(mod, nameof(ManagedHookSlot.SkipModify));

            foreach (var method in monoModHooks.Methods.Where(m => m.HasBody && m.IsStatic && m.Name == "Add"))
            {
                if (method.Parameters.Count == 2)
                {
                    Rewrite(
                        method,
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldarg_1),
                        Instruction.Create(OpCodes.Call, addForMethod),
                        Instruction.Create(OpCodes.Ret));
                    count++;
                }
            }

            foreach (var method in monoModHooks.Methods.Where(m => m.HasBody && m.IsStatic && m.Name == "Modify"))
            {
                if (method.Parameters.Count == 2)
                {
                    Rewrite(
                        method,
                        Instruction.Create(OpCodes.Ldarg_0),
                        Instruction.Create(OpCodes.Ldarg_1),
                        Instruction.Create(OpCodes.Call, skipModify),
                        Instruction.Create(OpCodes.Ret));
                    count++;
                }
            }
        }

        var clearAll = ImportSlotMethod(mod, nameof(ManagedHookSlot.ClearAll));
        if (TryGetMethod(mod, "Terraria.ModLoader.ModLoader", "do_Unload") is { HasBody: true } doUnload)
        {
            var unloadContentCall = doUnload.Body.Instructions.FirstOrDefault(i =>
                i.Operand is MethodReference mr && mr.Name == "UnloadModContent");
            if (unloadContentCall is not null)
            {
                ExpandShortBranches(doUnload.Body);
                doUnload.Body.GetILProcessor().InsertAfter(unloadContentCall, Instruction.Create(OpCodes.Call, clearAll));
            }
            else
            {
                InsertBeforeEveryRet(doUnload, Instruction.Create(OpCodes.Call, clearAll));
            }
            count++;
        }

        if (TryGetMethod(mod, "Terraria.ModLoader.ModLoader", "Unload") is { HasBody: true } unload)
        {
            InsertBeforeEveryRet(unload, Instruction.Create(OpCodes.Call, clearAll));
            count++;
        }

        // 4. Optional prepared hook wrappers for ManagedHookSlot-backed On_* targets.
        if (preparedHookTargets is not null)
        {
            var preparedBinders = new List<(string Key, TypeDefinition Binder)>();
            foreach (string rawTarget in preparedHookTargets)
            {
                string key = rawTarget.Trim();
                if (key.Length == 0 || key.StartsWith('#'))
                {
                    continue;
                }

                var targetMethod = ResolveMethodByKey(mod, key);
                if (targetMethod is null)
                {
                    Console.WriteLine("[iOS No-JIT] Prepared hook target not found: " + key);
                    continue;
                }

                string canonicalKey = FormatKey(targetMethod);
                var binder = GenerateManagedHookWrapper(targetMethod, canonicalKey);
                if (binder is not null)
                {
                    preparedBinders.Add((canonicalKey, binder));
                    count++;
                }
            }

            if (preparedBinders.Count > 0)
            {
                EmitPreparedHookRegistry(mod, preparedBinders);
            }
        }

        return count;
    }

    internal static int PatchReLogicModule(ModuleDefinition mod)
    {
        int count = 0;

        // No-op IWindowService.SetIcon (default interface method and concrete implementations).
        foreach (var type in mod.GetTypes())
        {
            if (type.FullName == "ReLogic.OS.IWindowService" ||
                type.Name.EndsWith("WindowService", StringComparison.Ordinal))
            {
                foreach (var method in type.Methods.Where(m => m.Name == "SetIcon" && m.HasBody))
                {
                    Rewrite(method, Instruction.Create(OpCodes.Ret));
                    count++;
                }
            }
        }

        // Wire platform clipboard and IME methods to IosNoJitBridge.
        foreach (string clipboardType in new[] { "ReLogic.OS.OSX.Clipboard", "ReLogic.OS.Linux.Clipboard" })
        {
            if (TryGetMethod(mod, clipboardType, "GetClipboard") is { HasBody: true } getClip)
            {
                Rewrite(
                    getClip,
                    Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.GetClipboardText))),
                    Instruction.Create(OpCodes.Ret));
                count++;
            }

            if (TryGetMethod(mod, clipboardType, "SetClipboard", parameterCount: 1) is { HasBody: true } setClip)
            {
                Rewrite(
                    setClip,
                    Instruction.Create(setClip.HasThis ? OpCodes.Ldarg_1 : OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.SetClipboardText))),
                    Instruction.Create(OpCodes.Ret));
                count++;
            }
        }

        if (TryGetMethod(mod, "ReLogic.Localization.IME.PlatformIme", "Enable") is { HasBody: true } imeEnable)
        {
            PrependInstructions(
                imeEnable,
                Instruction.Create(OpCodes.Ldc_I4_1),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.SetImeVisible))));
            count++;
        }

        if (TryGetMethod(mod, "ReLogic.Localization.IME.PlatformIme", "Disable") is { HasBody: true } imeDisable)
        {
            PrependInstructions(
                imeDisable,
                Instruction.Create(OpCodes.Ldc_I4_0),
                Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.SetImeVisible))));
            count++;
        }

        return count;
    }

    internal static int PatchRuntimeDetourModule(ModuleDefinition mod)
    {
        int count = 0;
        var errorCtor = mod.ImportReference(typeof(PlatformNotSupportedException).GetConstructor(new[] { typeof(string) })!);
        var suppressFinalize = mod.ImportReference(typeof(GC).GetMethod(nameof(GC.SuppressFinalize), new[] { typeof(object) })!);

        foreach (string typeName in new[] { "Hook", "ILHook", "NativeHook", "Detour", "NativeDetour" })
        {
            var type = mod.GetType("MonoMod.RuntimeDetour." + typeName);
            if (type is null)
            {
                continue;
            }

            // Every constructor overload chains to a base constructor calling System.Object::.ctor.
            // Call GC.SuppressFinalize(this) before throwing so GC finalizers never touch an uninitialized detour.
            foreach (var ctor in type.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody))
            {
                var baseCtorCall = ctor.Body.Instructions.FirstOrDefault(i =>
                    i.Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "System.Object" &&
                    mr.Name == ".ctor");
                if (baseCtorCall is null)
                {
                    continue;
                }

                Rewrite(
                    ctor,
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Call, (MethodReference)baseCtorCall.Operand),
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Call, suppressFinalize),
                    Instruction.Create(OpCodes.Ldstr, DetourError),
                    Instruction.Create(OpCodes.Newobj, errorCtor),
                    Instruction.Create(OpCodes.Throw));
                count++;
            }
        }

        // Legacy HookEndpointManager fallback if present.
        var endpoints = mod.GetType("MonoMod.RuntimeDetour.HookGen.HookEndpointManager");
        if (endpoints is not null)
        {
            var skipModify = ImportSlotMethod(mod, nameof(ManagedHookSlot.SkipModify));
            foreach (var m in endpoints.Methods.Where(m => m.HasBody && m.IsStatic && m.Name == "Modify" && m.Parameters.Count == 2))
            {
                Rewrite(
                    m,
                    Instruction.Create(OpCodes.Ldarg_0),
                    Instruction.Create(OpCodes.Ldarg_1),
                    Instruction.Create(OpCodes.Call, skipModify),
                    Instruction.Create(OpCodes.Ret));
                count++;
            }
            foreach (var m in endpoints.Methods.Where(m => m.HasBody && m.IsStatic && m.Name == "Unmodify"))
            {
                Rewrite(m, Instruction.Create(OpCodes.Ret));
                count++;
            }
        }

        return count;
    }

    internal static TypeDefinition? GenerateManagedHookWrapper(MethodDefinition target, string key)
    {
        if (!target.HasBody || target.IsConstructor || target.HasGenericParameters ||
            target.DeclaringType.HasGenericParameters || target.DeclaringType.IsValueType)
        {
            return null;
        }

        var argTypes = new List<TypeReference>();
        if (target.HasThis)
        {
            argTypes.Add(target.DeclaringType);
        }
        foreach (var param in target.Parameters)
        {
            if (param.ParameterType.IsByReference || param.ParameterType.IsPointer)
            {
                return null;
            }
            argTypes.Add(param.ParameterType);
        }

        bool isVoid = target.ReturnType.FullName == "System.Void";
        if (argTypes.Count > (isVoid ? 15 : 15))
        {
            return null;
        }

        var module = target.Module;
        var origType = BuildStandardDelegateType(module, argTypes, isVoid ? null : target.ReturnType);
        var hookArgTypes = new List<TypeReference> { origType };
        hookArgTypes.AddRange(argTypes);
        var hookType = BuildStandardDelegateType(module, hookArgTypes, isVoid ? null : target.ReturnType);

        var origCtor = GetDelegateMethod(module, origType, ".ctor");
        var origInvoke = GetDelegateMethod(module, origType, "Invoke");
        var hookInvoke = GetDelegateMethod(module, hookType, "Invoke");

        var original = CopyOriginalBody(target);
        string uniqueSuffix = target.Name + "_" + target.MetadataToken.RID.ToString();
        var bridge = new TypeDefinition(
            "",
            "<TmlNoJitHook>" + uniqueSuffix,
            TypeAttributes.NestedPrivate | TypeAttributes.Sealed,
            module.TypeSystem.Object);
        target.DeclaringType.NestedTypes.Add(bridge);

        var slotField = new FieldDefinition(
            "Slot",
            FieldAttributes.Assembly | FieldAttributes.Static,
            module.ImportReference(typeof(ManagedHookSlot)));
        var chainField = new FieldDefinition(
            "Chain",
            FieldAttributes.Assembly | FieldAttributes.Static,
            origType);
        var nextField = new FieldDefinition("Next", FieldAttributes.Private | FieldAttributes.InitOnly, origType);
        var callbackField = new FieldDefinition("Callback", FieldAttributes.Private | FieldAttributes.InitOnly, module.ImportReference(typeof(Delegate)));
        bridge.Fields.Add(slotField);
        bridge.Fields.Add(chainField);
        bridge.Fields.Add(nextField);
        bridge.Fields.Add(callbackField);

        var originalCall = AddMethod(
            bridge,
            "Original",
            MethodAttributes.Private | MethodAttributes.Static,
            target.ReturnType,
            argTypes);
        Rewrite(
            originalCall,
            LoadParameters(originalCall)
                .Append(Instruction.Create(OpCodes.Call, original))
                .Append(Instruction.Create(OpCodes.Ret))
                .ToArray());

        var bridgeCtor = AddMethod(
            bridge,
            ".ctor",
            MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            module.TypeSystem.Void,
            new[] { origType, module.ImportReference(typeof(Delegate)) });
        Rewrite(
            bridgeCtor,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Call, module.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!)),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Stfld, nextField),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldarg_2),
            Instruction.Create(OpCodes.Stfld, callbackField),
            Instruction.Create(OpCodes.Ret));

        // Fast-path typed hook invoke + fallback InvokeCustomHook for distinct custom On_*.hook_* delegates.
        var invoke = AddMethod(bridge, "Invoke", MethodAttributes.Private, target.ReturnType, argTypes);
        var customFallback = Instruction.Create(OpCodes.Ldarg_0);
        var invokeInstrs = new List<Instruction>
        {
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, callbackField),
            Instruction.Create(OpCodes.Isinst, hookType),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Brfalse, customFallback),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, nextField)
        };
        invokeInstrs.AddRange(LoadParameters(invoke));
        invokeInstrs.Add(Instruction.Create(OpCodes.Callvirt, hookInvoke));
        invokeInstrs.Add(Instruction.Create(OpCodes.Ret));

        // Custom hook delegate fallback path.
        var popNull = Instruction.Create(OpCodes.Pop);
        invokeInstrs[4].Operand = popNull;
        invokeInstrs.Add(popNull);
        invokeInstrs.Add(customFallback);
        invokeInstrs.Add(Instruction.Create(OpCodes.Ldfld, nextField));
        invokeInstrs.Add(Instruction.Create(OpCodes.Ldarg_0));
        invokeInstrs.Add(Instruction.Create(OpCodes.Ldfld, callbackField));
        invokeInstrs.Add(Instruction.Create(OpCodes.Ldc_I4, argTypes.Count));
        invokeInstrs.Add(Instruction.Create(OpCodes.Newarr, module.TypeSystem.Object));
        for (int idx = 0; idx < argTypes.Count; idx++)
        {
            invokeInstrs.Add(Instruction.Create(OpCodes.Dup));
            invokeInstrs.Add(Instruction.Create(OpCodes.Ldc_I4, idx));
            invokeInstrs.Add(Instruction.Create(OpCodes.Ldarg, invoke.Parameters[idx]));
            if (argTypes[idx].IsValueType)
            {
                invokeInstrs.Add(Instruction.Create(OpCodes.Box, argTypes[idx]));
            }
            invokeInstrs.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }
        invokeInstrs.Add(Instruction.Create(OpCodes.Call, ImportSlotMethod(module, nameof(ManagedHookSlot.InvokeCustomHook))));
        if (isVoid)
        {
            invokeInstrs.Add(Instruction.Create(OpCodes.Pop));
        }
        else if (target.ReturnType.IsValueType)
        {
            invokeInstrs.Add(Instruction.Create(OpCodes.Unbox_Any, target.ReturnType));
        }
        else
        {
            invokeInstrs.Add(Instruction.Create(OpCodes.Castclass, target.ReturnType));
        }
        invokeInstrs.Add(Instruction.Create(OpCodes.Ret));
        Rewrite(invoke, invokeInstrs.ToArray());

        var delegateType = module.ImportReference(typeof(Delegate));
        var link = AddMethod(
            bridge,
            "Link",
            MethodAttributes.Private | MethodAttributes.Static,
            delegateType,
            new[] { delegateType, delegateType });
        Rewrite(
            link,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Castclass, origType),
            Instruction.Create(OpCodes.Ldarg_1),
            Instruction.Create(OpCodes.Newobj, bridgeCtor),
            Instruction.Create(OpCodes.Ldftn, invoke),
            Instruction.Create(OpCodes.Newobj, origCtor),
            Instruction.Create(OpCodes.Ret));

        var publish = AddMethod(
            bridge,
            "Publish",
            MethodAttributes.Private | MethodAttributes.Static,
            module.TypeSystem.Void,
            new[] { delegateType });
        Rewrite(
            publish,
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Castclass, origType),
            Instruction.Create(OpCodes.Volatile),
            Instruction.Create(OpCodes.Stsfld, chainField),
            Instruction.Create(OpCodes.Ret));

        var initialize = AddMethod(
            bridge,
            "Initialize",
            MethodAttributes.Assembly | MethodAttributes.Static,
            module.TypeSystem.Void,
            Array.Empty<TypeReference>());
        var funcCtor = module.ImportReference(
            typeof(Func<Delegate, Delegate, Delegate>).GetConstructor(new[] { typeof(object), typeof(IntPtr) })!);
        var actionCtor = module.ImportReference(
            typeof(Action<Delegate?>).GetConstructor(new[] { typeof(object), typeof(IntPtr) })!);
        Rewrite(
            initialize,
            Instruction.Create(OpCodes.Ldstr, key),
            Instruction.Create(OpCodes.Call, ImportSlotMethod(module, nameof(ManagedHookSlot.For))),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Stsfld, slotField),
            Instruction.Create(OpCodes.Ldnull),
            Instruction.Create(OpCodes.Ldftn, originalCall),
            Instruction.Create(OpCodes.Newobj, origCtor),
            Instruction.Create(OpCodes.Ldnull),
            Instruction.Create(OpCodes.Ldftn, link),
            Instruction.Create(OpCodes.Newobj, funcCtor),
            Instruction.Create(OpCodes.Ldnull),
            Instruction.Create(OpCodes.Ldftn, publish),
            Instruction.Create(OpCodes.Newobj, actionCtor),
            Instruction.Create(OpCodes.Callvirt, ImportSlotMethod(module, nameof(ManagedHookSlot.BindPublished))),
            Instruction.Create(OpCodes.Ret));

        // Rewrite target method: volatile check Chain; fast-path direct call to original when unhooked.
        var noHook = Instruction.Create(OpCodes.Pop);
        Instruction[] LoadTargetArgs() =>
            (target.HasThis ? new[] { Instruction.Create(OpCodes.Ldarg_0) } : Array.Empty<Instruction>())
            .Concat(LoadParameters(target))
            .ToArray();

        var wrapperInstrs = new List<Instruction>
        {
            Instruction.Create(OpCodes.Volatile),
            Instruction.Create(OpCodes.Ldsfld, chainField),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Brfalse, noHook)
        };
        wrapperInstrs.AddRange(LoadTargetArgs());
        wrapperInstrs.Add(Instruction.Create(OpCodes.Callvirt, origInvoke));
        wrapperInstrs.Add(Instruction.Create(OpCodes.Ret));
        wrapperInstrs.Add(noHook);
        wrapperInstrs.AddRange(LoadTargetArgs());
        wrapperInstrs.Add(Instruction.Create(OpCodes.Call, original));
        wrapperInstrs.Add(Instruction.Create(OpCodes.Ret));
        Rewrite(target, wrapperInstrs.ToArray());

        return bridge;
    }

    private static void EmitPreparedHookRegistry(ModuleDefinition mod, List<(string Key, TypeDefinition Binder)> binders)
    {
        var registry = new TypeDefinition(
            "",
            "<TmlNoJitPreparedHooks>",
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed,
            mod.TypeSystem.Object);
        mod.Types.Add(registry);

        var register = AddMethod(
            registry,
            "Register",
            MethodAttributes.Assembly | MethodAttributes.Static,
            mod.TypeSystem.Void,
            Array.Empty<TypeReference>());
        var getTypeFromHandle = mod.ImportReference(typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!);
        var registerPrepared = ImportSlotMethod(mod, nameof(ManagedHookSlot.RegisterPrepared));

        foreach (var (key, binder) in binders)
        {
            register.Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, key));
            register.Body.Instructions.Add(Instruction.Create(OpCodes.Ldtoken, binder));
            register.Body.Instructions.Add(Instruction.Create(OpCodes.Call, getTypeFromHandle));
            register.Body.Instructions.Add(Instruction.Create(OpCodes.Call, registerPrepared));
        }
        register.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));

        // Invoke Register() from the module initializer (<Module>..cctor) so registration happens
        // automatically on load for both executables (EntryPoint) and class libraries (tests).
        var moduleType = mod.Types.Single(t => t.Name == "<Module>");
        var moduleCctor = moduleType.Methods.FirstOrDefault(m => m.Name == ".cctor");
        if (moduleCctor is null)
        {
            moduleCctor = new MethodDefinition(
                ".cctor",
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                mod.TypeSystem.Void);
            moduleType.Methods.Add(moduleCctor);
            moduleCctor.Body.Instructions.Add(Instruction.Create(OpCodes.Call, register));
            moduleCctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }
        else
        {
            PrependInstructions(moduleCctor, Instruction.Create(OpCodes.Call, register));
        }
    }

    private static TypeReference BuildStandardDelegateType(
        ModuleDefinition mod,
        IReadOnlyList<TypeReference> argTypes,
        TypeReference? returnType)
    {
        if (returnType is null)
        {
            if (argTypes.Count == 0)
            {
                return mod.ImportReference(typeof(Action));
            }

            Type openAction = argTypes.Count switch
            {
                1 => typeof(Action<>),
                2 => typeof(Action<,>),
                3 => typeof(Action<,,>),
                4 => typeof(Action<,,,>),
                5 => typeof(Action<,,,,>),
                6 => typeof(Action<,,,,,>),
                7 => typeof(Action<,,,,,,>),
                8 => typeof(Action<,,,,,,,>),
                9 => typeof(Action<,,,,,,,,>),
                10 => typeof(Action<,,,,,,,,,>),
                11 => typeof(Action<,,,,,,,,,,>),
                12 => typeof(Action<,,,,,,,,,,,>),
                13 => typeof(Action<,,,,,,,,,,,,>),
                14 => typeof(Action<,,,,,,,,,,,,,>),
                15 => typeof(Action<,,,,,,,,,,,,,,>),
                16 => typeof(Action<,,,,,,,,,,,,,,,>),
                _ => throw new NotSupportedException("Too many Action parameters: " + argTypes.Count.ToString())
            };
            var generic = new GenericInstanceType(mod.ImportReference(openAction));
            foreach (var arg in argTypes)
            {
                generic.GenericArguments.Add(arg);
            }
            return generic;
        }
        else
        {
            Type openFunc = argTypes.Count switch
            {
                0 => typeof(Func<>),
                1 => typeof(Func<,>),
                2 => typeof(Func<,,>),
                3 => typeof(Func<,,,>),
                4 => typeof(Func<,,,,>),
                5 => typeof(Func<,,,,,>),
                6 => typeof(Func<,,,,,,>),
                7 => typeof(Func<,,,,,,,>),
                8 => typeof(Func<,,,,,,,,>),
                9 => typeof(Func<,,,,,,,,,>),
                10 => typeof(Func<,,,,,,,,,,>),
                11 => typeof(Func<,,,,,,,,,,,>),
                12 => typeof(Func<,,,,,,,,,,,,>),
                13 => typeof(Func<,,,,,,,,,,,,,>),
                14 => typeof(Func<,,,,,,,,,,,,,,>),
                15 => typeof(Func<,,,,,,,,,,,,,,,>),
                16 => typeof(Func<,,,,,,,,,,,,,,,,>),
                _ => throw new NotSupportedException("Too many Func parameters: " + argTypes.Count.ToString())
            };
            var generic = new GenericInstanceType(mod.ImportReference(openFunc));
            foreach (var arg in argTypes)
            {
                generic.GenericArguments.Add(arg);
            }
            generic.GenericArguments.Add(returnType);
            return generic;
        }
    }

    private static MethodReference GetDelegateMethod(ModuleDefinition mod, TypeReference delegateType, string methodName)
    {
        if (delegateType is GenericInstanceType git)
        {
            var openDef = git.ElementType.Resolve();
            var openMethod = mod.ImportReference(openDef.Methods.Single(m => m.Name == methodName));
            return MakeHostInstanceGeneric(openMethod, git);
        }

        var def = delegateType.Resolve();
        return mod.ImportReference(def.Methods.Single(m => m.Name == methodName));
    }

    private static MethodReference MakeHostInstanceGeneric(MethodReference self, GenericInstanceType declaringType)
    {
        var reference = new MethodReference(self.Name, self.ReturnType, declaringType)
        {
            HasThis = self.HasThis,
            ExplicitThis = self.ExplicitThis,
            CallingConvention = self.CallingConvention
        };
        foreach (var param in self.Parameters)
        {
            reference.Parameters.Add(new ParameterDefinition(param.ParameterType));
        }
        foreach (var gp in self.GenericParameters)
        {
            reference.GenericParameters.Add(new GenericParameter(gp.Name, reference));
        }
        return reference;
    }

    private static MethodDefinition? ResolveMethodByKey(ModuleDefinition mod, string key)
    {
        int sep = key.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0)
        {
            return null;
        }

        string typeName = key[..sep];
        string rest = key[(sep + 2)..];
        var type = mod.GetType(typeName);
        if (type is null)
        {
            return null;
        }

        int paren = rest.IndexOf('(');
        if (paren < 0)
        {
            return type.Methods.FirstOrDefault(m => m.Name == rest && m.HasBody);
        }

        return type.Methods.FirstOrDefault(m => m.HasBody && string.Equals(FormatKey(m), key, StringComparison.Ordinal));
    }

    internal static string FormatKey(MethodDefinition method)
    {
        string parameters = string.Join(",", method.Parameters.Select(p => p.ParameterType.FullName));
        return method.DeclaringType.FullName + "::" + method.Name + "(" + parameters + ")";
    }

    private static bool ForceSocialModeNone(ModuleDefinition mod, MethodDefinition socialInit)
    {
        if (socialInit.Parameters.Count < 1)
        {
            return false;
        }

        if (socialInit.Parameters[0].ParameterType is not GenericInstanceType nullableType ||
            nullableType.ElementType.FullName != "System.Nullable`1")
        {
            return false;
        }

        var enumType = nullableType.GenericArguments[0];
        var enumDef = enumType.Resolve();
        int noneValue = 0;
        var noneField = enumDef?.Fields.FirstOrDefault(f => f.Name == "None" && f.HasConstant);
        if (noneField?.Constant is not null)
        {
            noneValue = Convert.ToInt32(noneField.Constant);
        }

        var openNullableCtor = mod.ImportReference(
            nullableType.ElementType.Resolve().Methods.Single(m => m.IsConstructor && m.Parameters.Count == 1));
        var nullableCtor = MakeHostInstanceGeneric(openNullableCtor, nullableType);

        PrependInstructions(
            socialInit,
            Instruction.Create(OpCodes.Ldarga, socialInit.Parameters[0]),
            Instruction.Create(OpCodes.Ldc_I4, noneValue),
            Instruction.Create(OpCodes.Call, nullableCtor));
        return true;
    }

    private static void RewriteAbnormalWorkshopCheck(ModuleDefinition mod, MethodDefinition method)
    {
        var emptyField = mod.ImportReference(typeof(string).GetField(nameof(string.Empty))!);
        var instrs = new List<Instruction>();
        foreach (var param in method.Parameters)
        {
            if (param.ParameterType is ByReferenceType byRef)
            {
                instrs.Add(Instruction.Create(OpCodes.Ldarg, param));
                if (byRef.ElementType.FullName == "System.String")
                {
                    instrs.Add(Instruction.Create(OpCodes.Ldsfld, emptyField));
                    instrs.Add(Instruction.Create(OpCodes.Stind_Ref));
                }
                else if (byRef.ElementType.IsValueType)
                {
                    instrs.Add(Instruction.Create(OpCodes.Initobj, byRef.ElementType));
                }
                else
                {
                    instrs.Add(Instruction.Create(OpCodes.Ldnull));
                    instrs.Add(Instruction.Create(OpCodes.Stind_Ref));
                }
            }
        }

        if (method.ReturnType.FullName == "System.String")
        {
            instrs.Add(Instruction.Create(OpCodes.Ldsfld, emptyField));
        }
        instrs.Add(Instruction.Create(OpCodes.Ret));
        Rewrite(method, instrs.ToArray());
    }

    private static void WrapMethodInTryCatch(MethodDefinition method, string site)
    {
        var mod = method.Module;
        var original = CopyOriginalBody(method);
        var exVar = new VariableDefinition(mod.ImportReference(typeof(Exception)));
        method.Body.Variables.Add(exVar);
        method.Body.InitLocals = true;

        var end = Instruction.Create(OpCodes.Ret);
        var tryStart = targetArgsStart(method, out var callArgs);
        var catchStart = Instruction.Create(OpCodes.Stloc, exVar);

        var il = method.Body.GetILProcessor();
        foreach (var instr in callArgs)
        {
            il.Append(instr);
        }
        il.Append(Instruction.Create(OpCodes.Call, original));
        il.Append(Instruction.Create(OpCodes.Leave, end));
        il.Append(catchStart);
        il.Append(Instruction.Create(OpCodes.Ldstr, site));
        il.Append(Instruction.Create(OpCodes.Ldloc, exVar));
        il.Append(Instruction.Create(OpCodes.Call, ImportBridgeMethod(mod, nameof(IosNoJitBridge.LogIgnoredError))));
        il.Append(Instruction.Create(OpCodes.Leave, end));
        il.Append(end);

        method.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            CatchType = mod.ImportReference(typeof(Exception)),
            TryStart = tryStart,
            TryEnd = catchStart,
            HandlerStart = catchStart,
            HandlerEnd = end
        });

        static Instruction targetArgsStart(MethodDefinition m, out List<Instruction> list)
        {
            list = new List<Instruction>();
            if (m.HasThis)
            {
                list.Add(Instruction.Create(OpCodes.Ldarg_0));
            }
            list.AddRange(LoadParameters(m));
            if (list.Count == 0)
            {
                list.Add(Instruction.Create(OpCodes.Nop));
            }
            return list[0];
        }
    }

    private static int OmitPrepareMethodCalls(MethodDefinition method)
    {
        int removed = 0;
        var il = method.Body.GetILProcessor();
        ExpandShortBranches(method.Body);
        foreach (var instr in method.Body.Instructions.ToArray())
        {
            if (instr.Operand is MethodReference mr && mr.Name == "PrepareMethod")
            {
                int pops = mr.Parameters.Count;
                if (pops <= 0)
                {
                    instr.OpCode = OpCodes.Nop;
                    instr.Operand = null;
                }
                else
                {
                    instr.OpCode = OpCodes.Pop;
                    instr.Operand = null;
                    for (int i = 1; i < pops; i++)
                    {
                        il.InsertAfter(instr, Instruction.Create(OpCodes.Pop));
                    }
                }
                removed++;
            }
        }
        return removed;
    }

    private static int StripAssemblyRedirectsDetour(MethodDefinition cctor)
    {
        var storeMap = cctor.Body.Instructions.FirstOrDefault(i =>
            i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference fr && fr.Name == "_redirects");
        if (storeMap is null)
        {
            return 0;
        }

        // Only strip if there are non-Ret instructions after storing _redirects (the desktop MonoMod hook).
        if (storeMap.Next is null || (storeMap.Next.OpCode == OpCodes.Ret && storeMap.Next.Next is null))
        {
            return 0;
        }

        var il = cctor.Body.GetILProcessor();
        while (storeMap.Next is { } trailing)
        {
            il.Remove(trailing);
        }
        il.Append(Instruction.Create(OpCodes.Ret));
        return 1;
    }

    private static int OmitCallsContaining(MethodDefinition method, string fragment)
    {
        int removed = 0;
        foreach (var instr in method.Body.Instructions)
        {
            if ((instr.OpCode == OpCodes.Call || instr.OpCode == OpCodes.Callvirt) &&
                instr.Operand is MethodReference mr &&
                mr.FullName.Contains(fragment, StringComparison.Ordinal) &&
                mr.Parameters.Count == 0 &&
                !mr.HasThis &&
                mr.ReturnType.FullName == "System.Void")
            {
                instr.OpCode = OpCodes.Nop;
                instr.Operand = null;
                removed++;
            }
        }
        return removed;
    }

    private static int RewriteNoOp(ModuleDefinition mod, string typeName, string methodName)
    {
        var method = TryGetMethod(mod, typeName, methodName);
        if (method is null || !method.HasBody)
        {
            return 0;
        }
        Rewrite(method, Instruction.Create(OpCodes.Ret));
        return 1;
    }

    private static MethodDefinition? TryGetMethod(ModuleDefinition mod, string typeName, string methodName, int? parameterCount = null)
    {
        var type = mod.GetType(typeName);
        if (type is null)
        {
            return null;
        }

        return type.Methods.FirstOrDefault(m =>
            m.Name == methodName && (parameterCount is null || m.Parameters.Count == parameterCount));
    }

    private static MethodReference ImportBridgeMethod(ModuleDefinition mod, string name) =>
        mod.ImportReference(typeof(IosNoJitBridge).GetMethod(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!);

    private static MethodReference ImportSlotMethod(ModuleDefinition mod, string name) =>
        mod.ImportReference(typeof(ManagedHookSlot).GetMethod(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance)!);

    private static MethodDefinition AddMethod(
        TypeDefinition owner,
        string name,
        MethodAttributes attributes,
        TypeReference returnType,
        IEnumerable<TypeReference> paramTypes)
    {
        var method = new MethodDefinition(name, attributes, returnType);
        foreach (var type in paramTypes)
        {
            method.Parameters.Add(new ParameterDefinition(type));
        }
        owner.Methods.Add(method);
        return method;
    }

    private static IEnumerable<Instruction> LoadParameters(MethodDefinition method) =>
        method.Parameters.Select(p => Instruction.Create(OpCodes.Ldarg, p));

    private static MethodDefinition CopyOriginalBody(MethodDefinition target)
    {
        var original = AddMethod(
            target.DeclaringType,
            "<TmlNoJitOrig>" + target.Name + "_" + target.MetadataToken.RID.ToString(),
            MethodAttributes.Private | (target.IsStatic ? MethodAttributes.Static : 0),
            target.ReturnType,
            target.Parameters.Select(p => p.ParameterType));

        var body = target.Body;
        var receiver = target.HasThis ? body.ThisParameter : null;
        var copy = original.Body;
        copy.InitLocals = body.InitLocals;
        copy.MaxStackSize = body.MaxStackSize;
        foreach (var local in body.Variables)
        {
            copy.Variables.Add(local);
        }
        foreach (var handler in body.ExceptionHandlers)
        {
            copy.ExceptionHandlers.Add(handler);
        }
        foreach (var instr in body.Instructions)
        {
            if (instr.Operand is ParameterDefinition param)
            {
                instr.Operand = param == receiver ? copy.ThisParameter : original.Parameters[param.Index];
            }
            copy.Instructions.Add(instr);
        }

        target.Body = new MethodBody(target);
        return original;
    }

    private static void Rewrite(MethodDefinition method, params Instruction[] instructions)
    {
        method.Body.Instructions.Clear();
        method.Body.Variables.Clear();
        method.Body.ExceptionHandlers.Clear();
        foreach (var instruction in instructions)
        {
            method.Body.Instructions.Add(instruction);
        }
    }

    private static void PrependInstructions(MethodDefinition method, params Instruction[] instructions)
    {
        ExpandShortBranches(method.Body);
        var il = method.Body.GetILProcessor();
        var first = method.Body.Instructions[0];
        foreach (var instruction in instructions)
        {
            il.InsertBefore(first, instruction);
        }
    }

    private static void InsertBeforeEveryRet(MethodDefinition method, params Instruction[] template)
    {
        ExpandShortBranches(method.Body);
        var il = method.Body.GetILProcessor();
        foreach (var ret in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
        {
            // Mutate the existing Ret in-place so all branch targets & handler ends land on our call.
            ret.OpCode = template[0].OpCode;
            ret.Operand = template[0].Operand;
            var cursor = ret;
            for (int i = 1; i < template.Length; i++)
            {
                var clone = CloneInstruction(template[i]);
                il.InsertAfter(cursor, clone);
                cursor = clone;
            }
            il.InsertAfter(cursor, Instruction.Create(OpCodes.Ret));
        }
    }

    private static Instruction CloneInstruction(Instruction src) => src.Operand switch
    {
        null => Instruction.Create(src.OpCode),
        MethodReference mr => Instruction.Create(src.OpCode, mr),
        FieldReference fr => Instruction.Create(src.OpCode, fr),
        TypeReference tr => Instruction.Create(src.OpCode, tr),
        string s => Instruction.Create(src.OpCode, s),
        int i => Instruction.Create(src.OpCode, i),
        ParameterDefinition p => Instruction.Create(src.OpCode, p),
        VariableDefinition v => Instruction.Create(src.OpCode, v),
        _ => throw new NotSupportedException("Unsupported template operand: " + src.Operand.GetType().Name)
    };

    private static void ExpandShortBranches(MethodBody body)
    {
        foreach (var instr in body.Instructions)
        {
            instr.OpCode = instr.OpCode.Code switch
            {
                Code.Br_S => OpCodes.Br,
                Code.Brfalse_S => OpCodes.Brfalse,
                Code.Brtrue_S => OpCodes.Brtrue,
                Code.Beq_S => OpCodes.Beq,
                Code.Bge_S => OpCodes.Bge,
                Code.Bgt_S => OpCodes.Bgt,
                Code.Ble_S => OpCodes.Ble,
                Code.Blt_S => OpCodes.Blt,
                Code.Bne_Un_S => OpCodes.Bne_Un,
                Code.Bge_Un_S => OpCodes.Bge_Un,
                Code.Bgt_Un_S => OpCodes.Bgt_Un,
                Code.Ble_Un_S => OpCodes.Ble_Un,
                Code.Blt_Un_S => OpCodes.Blt_Un,
                Code.Leave_S => OpCodes.Leave,
                _ => instr.OpCode
            };
        }
    }

    private static DefaultAssemblyResolver CreateResolver(string sourcePath, string? gameDir, string? compatDir,
        string[]? libraryFiles)
    {
        libraryFiles = IosPreparationFiles.LibraryFiles(gameDir ?? Path.GetDirectoryName(Path.GetFullPath(sourcePath)), libraryFiles);
        var resolver = new DefaultAssemblyResolver();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddDir(string? dir)
        {
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && dirs.Add(dir))
            {
                resolver.AddSearchDirectory(dir);
            }
        }

        AddDir(Path.GetDirectoryName(Path.GetFullPath(sourcePath)));
        AddDir(gameDir);
        AddDir(compatDir);
        AddDir(AppContext.BaseDirectory);
        AddDir(Path.GetDirectoryName(typeof(IosNoJitPatcher).Assembly.Location));
        // The iOS bundle keeps BCL assemblies in runtime/bcl, apart from the launcher.
        AddDir(Path.GetDirectoryName(typeof(object).Assembly.Location));

        foreach (string libraryFile in libraryFiles)
        {
            AddDir(Path.GetDirectoryName(libraryFile));
        }

        return resolver;
    }

    private static string? FindCompanionAssembly(string gameDir, string? compatDir, string fileName,
        string[] libraryFiles)
    {
        if (!string.IsNullOrWhiteSpace(compatDir))
        {
            string inCompat = Path.Combine(compatDir, fileName);
            if (File.Exists(inCompat))
            {
                return Path.GetFullPath(inCompat);
            }
        }

        string direct = Path.Combine(gameDir, fileName);
        if (File.Exists(direct))
        {
            return Path.GetFullPath(direct);
        }

        string inBase = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(inBase))
        {
            return Path.GetFullPath(inBase);
        }

        foreach (string path in libraryFiles)
        {
            if (string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                return path;
        }

        return null;
    }

    private static string ComputeCacheKey(
        string sourceTmlPath,
        string? reLogicPath,
        string? detourPath,
        string[] preparedHooks,
        Action<string, string, int>? progress)
    {
        progress?.Invoke("hash-start", "Checking source game files…", 4);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Encoding.UTF8.GetBytes(PatcherVersion + "\n"));
        progress?.Invoke("hash-tml", "Checking tModLoader file contents…", 5);
        AppendFileHash(hasher, "tml", sourceTmlPath);
        if (reLogicPath is not null)
        {
            progress?.Invoke("hash-relogic", "Checking game library contents…", 8);
            AppendFileHash(hasher, "relogic", reLogicPath);
        }
        if (detourPath is not null)
        {
            progress?.Invoke("hash-detour", "Checking compatibility library contents…", 10);
            AppendFileHash(hasher, "detour", detourPath);
        }
        foreach (string hook in preparedHooks)
        {
            hasher.AppendData(Encoding.UTF8.GetBytes("hook:" + hook + "\n"));
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    private static void AppendFileHash(IncrementalHash target, string label, string filePath)
    {
        target.AppendData(Encoding.UTF8.GetBytes(label + ":"));
        using var stream = File.OpenRead(filePath);
        byte[] fileHash = SHA256.HashData(stream);
        target.AppendData(fileHash);
        target.AppendData(Encoding.UTF8.GetBytes("\n"));
    }

    private static void WriteAssembly(AssemblyDefinition assembly, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        assembly.Write(outputPath, new WriterParameters { DeterministicMvid = true });
    }
}
