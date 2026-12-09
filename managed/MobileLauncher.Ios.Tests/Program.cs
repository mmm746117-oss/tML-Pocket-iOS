using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MobileLauncher.Ios;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.RuntimeDetour;

var tempRoot = Path.Combine(Path.GetTempPath(), "tml-ios-nojit-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);

try
{
    TestRuntimeProfileRejection();
    TestRuntimeCompatibility();
    TestManagedHookSlotBasics();
    TestCecilPatcherEndToEnd(tempRoot);
    TestPreparationFailureRecovery(tempRoot);
    TestPreparationLibrarySnapshot(tempRoot);
    if (args.Length != 0)
    {
        if (args.Length != 2 || args[0] != "--release-assembly")
            throw new ArgumentException("Expected --release-assembly PATH");
        TestReleasePreparation(args[1], tempRoot);
    }
    Console.WriteLine("ALL iOS NO-JIT TESTS PASSED.");
    return 0;
}
finally
{
    ManagedHookSlot.ResetAll();
    IosNoJitBridge.Reset();
    try
    {
        Directory.Delete(tempRoot, recursive: true);
    }
    catch
    {
        // Collectible ALC may still hold file handles briefly on Windows.
    }
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException("ASSERT FAILED: " + message);
    }
}

static void TestRuntimeProfileRejection()
{
    string? previousMode = Environment.GetEnvironmentVariable("DOTNET_InterpMode");
    string? previousFlavor = Environment.GetEnvironmentVariable("TML_IOS_RUNTIME_FLAVOR");
    try
    {
        Assert(System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled,
            "This host regression requires the normal JIT-capable test runtime");
        Environment.SetEnvironmentVariable("DOTNET_InterpMode", "3");
        Environment.SetEnvironmentVariable("TML_IOS_RUNTIME_FLAVOR", "interpreter");
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool rejected = false;
            try { IosPlatformSetup.Initialize(); }
            catch (InvalidOperationException error) when (error.Message.Contains("does not match its CoreLib"))
            {
                rejected = true;
            }
            Assert(rejected, "An invalid interpreter/CoreLib pair must remain rejected on retry");
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable("DOTNET_InterpMode", previousMode);
        Environment.SetEnvironmentVariable("TML_IOS_RUNTIME_FLAVOR", previousFlavor);
    }
    Console.WriteLine("[PASS] TestRuntimeProfileRejection");
}

static void TestRuntimeCompatibility()
{
    var stages = new List<string>();
    IosRuntimeCompatibility.Verify(stages.Add);
    Assert(stages[0] == "runtime-compat-begin" && stages[^1] == "runtime-compat-complete",
        "Runtime compatibility must report successful completion after its probes");

    string[] operations = ["char-format", "reference-count", "reference-allocation", "reference-copy",
        "value-count", "value-allocation", "value-copy"];
    int previous = 0;
    foreach (string pass in new[] { "cold", "repeat" })
    {
        foreach (string operation in operations)
        {
            string prefix = "runtime-compat-" + pass + "-" + operation;
            int begin = stages.IndexOf(prefix + "-begin");
            int end = stages.IndexOf(prefix + "-end");
            Assert(begin > previous && end > begin,
                "Each runtime operation must have ordered checkpoints: " + prefix);
            previous = end;
        }
    }
    foreach (string operation in new[] { "read", "assemblyrefs", "types", "methods" })
    {
        string prefix = "runtime-compat-cecil-" + operation;
        int begin = stages.IndexOf(prefix + "-begin");
        int end = stages.IndexOf(prefix + "-end");
        Assert(begin > previous && end > begin,
            "The shipped Cecil metadata read must report ordered checkpoints: " + prefix);
        previous = end;
    }

    var expected = new InvalidOperationException("Stop before the interface count probe");
    stages.Clear();
    bool propagated = false;
    try
    {
        IosRuntimeCompatibility.Verify(stage =>
        {
            stages.Add(stage);
            if (stage == "runtime-compat-cold-reference-count-begin") throw expected;
        });
    }
    catch (InvalidOperationException error) when (ReferenceEquals(error, expected))
    {
        propagated = true;
    }
    Assert(propagated && stages[^1] == "runtime-compat-cold-reference-count-begin" &&
        !stages.Contains("runtime-compat-complete"),
        "A checkpoint failure must propagate without reporting operation or overall success");
    Console.WriteLine("[PASS] TestRuntimeCompatibility (host assertions; device interpreter qualification is separate)");
}

static void TestReleasePreparation(string source, string tempRoot)
{
    static string[] VerifierInstructions(string path)
    {
        using var module = ModuleDefinition.ReadModule(path);
        var verifier = module.GetType("Terraria.ModLoader.Engine.InstallVerifier")
            ?? throw new InvalidDataException("Release has no recognized installation verifier");
        return verifier.Methods.Where(m => m.HasBody)
            .SelectMany(m => m.Body.Instructions.Select(i => $"{m.FullName} {i}")).ToArray();
    }

    var cache = Path.Combine(tempRoot, "release-cache");
    var prepared = IosNoJitPatcher.PrepareCachedAssemblies(source, cache, AppContext.BaseDirectory);
    Assert(prepared.AppliedPatches > 0 && !prepared.CacheHit, "Expected a freshly prepared release");
    Assert(VerifierInstructions(source).SequenceEqual(VerifierInstructions(prepared.PatchedTmlPath)),
        "Installation verifier changed during release preparation");
    var repeat = IosNoJitPatcher.PrepareCachedAssemblies(source, cache, AppContext.BaseDirectory);
    Assert(repeat.CacheHit, "Prepared release must be reused on the second launch");
    Console.WriteLine($"[PASS] Official release prepared, verifier retained, cache reused ({prepared.AppliedPatches} patches)");
}

static void TestManagedHookSlotBasics()
{
    ManagedHookSlot.ResetAll();
    LazyBinder.InitCount = 0;

    const string key = "Test::Compute(System.Int32)";
    ManagedHookSlot.RegisterPrepared(key, typeof(LazyBinder));
    Assert(LazyBinder.InitCount == 0, "RegisterPrepared must stay lazy before first Add");
    Assert(LazyBinder.Call(10) == 11, "Unbound baseline should return 11");

    Func<Func<int, int>, int, int> add100 = (orig, x) => orig(x) + 100;
    Func<Func<int, int>, int, int> times2 = (orig, x) => orig(x) * 2;

    ManagedHookSlot.Add(key, add100);
    Assert(LazyBinder.InitCount == 1, "First Add should run lazy binder Initialize once");
    Assert(LazyBinder.Call(10) == 111, "Single hook should return 111");

    ManagedHookSlot.Add(key, times2);
    Assert(LazyBinder.InitCount == 1, "Second Add must not re-run Initialize");
    Assert(LazyBinder.Call(10) == 222, "Chained hooks should evaluate outer times2(add100(orig(10))) == 222");

    ManagedHookSlot.Remove(key, times2);
    Assert(LazyBinder.Call(10) == 111, "After Remove(times2), result should return to 111");

    ManagedHookSlot.ClearAll();
    Assert(LazyBinder.Call(10) == 11, "After ClearAll(), result should return to baseline 11");

    // Re-adding after ClearAll must work without re-binding.
    ManagedHookSlot.Add(key, add100);
    Assert(LazyBinder.Call(10) == 111, "Re-adding after ClearAll should work");

    // Custom delegate adaptation check.
    CustomOrig adaptedOrig = (CustomOrig)ManagedHookSlot.AdaptDelegate((Func<int, int>)(x => x + 5), typeof(CustomOrig));
    Assert(adaptedOrig(7) == 12, "AdaptDelegate should adapt Func<int,int> to custom orig delegate");
    CustomHook customHook = (orig, x) => orig(x) + 50;
    object? customResult = ManagedHookSlot.InvokeCustomHook((Func<int, int>)(x => x + 5), customHook, new object?[] { 7 });
    Assert(customResult is 62, $"InvokeCustomHook returned {customResult}, expected 62");

    ManagedHookSlot.ResetAll();
    Console.WriteLine("[PASS] TestManagedHookSlotBasics");
}

static void TestCecilPatcherEndToEnd(string tempRoot)
{
    string gameDir = Path.Combine(tempRoot, "game");
    string cacheRoot = Path.Combine(tempRoot, "cache");
    string contentDir = Path.Combine(tempRoot, "terraria", "Content");
    Directory.CreateDirectory(gameDir);
    Directory.CreateDirectory(cacheRoot);
    Directory.CreateDirectory(Path.Combine(contentDir, "Images"));

    string tmlSource = Path.Combine(gameDir, "tModLoader.dll");
    string reLogicSource = Path.Combine(gameDir, "ReLogic.dll");
    string detourSource = Path.Combine(gameDir, "MonoMod.RuntimeDetour.dll");

    CreateFixtureTModLoader(tmlSource);
    CreateFixtureReLogic(reLogicSource);
    CreateFixtureRuntimeDetour(detourSource);

    string[] preparedHooks = new[] { "Terraria.Main::SampleHookable(System.Int32)" };

    // First patch -> cache miss. Progress describes the actual operation about to run.
    var progress = new List<(string Stage, string Detail, int Percent)>();
    var first = IosNoJitPatcher.PrepareCachedAssemblies(tmlSource, cacheRoot, gameDir, preparedHooks,
        (stage, detail, percent) => progress.Add((stage, detail, percent)));
    Assert(!first.CacheHit, "First PrepareCachedAssemblies should be a cache miss");
    Assert(first.AppliedPatches >= 15, $"Expected >=15 applied patches, got {first.AppliedPatches}");
    Assert(File.Exists(first.PatchedTmlPath), "Patched tModLoader.dll must exist");
    Assert(File.Exists(Path.Combine(first.CacheDirectory, "ReLogic.dll")), "Patched ReLogic.dll must exist");
    Assert(File.Exists(Path.Combine(first.CacheDirectory, "MonoMod.RuntimeDetour.dll")), "Patched MonoMod.RuntimeDetour.dll must exist");
    string[] requiredStages = ["companions-relogic", "companions-detour", "hash-start", "hash-tml", "hash-relogic", "hash-detour",
        "cache-check", "tml-resolver", "tml-read", "tml-patch", "tml-write", "relogic-resolver", "relogic-read",
        "relogic-patch", "relogic-write", "detour-resolver", "detour-read", "detour-patch", "detour-write", "cache-publish", "complete"];
    int lastStage = -1;
    foreach (string stage in requiredStages)
    {
        int current = progress.FindIndex(p => p.Stage == stage);
        Assert(current > lastStage, $"Missing or out-of-order preparation progress: {stage}");
        lastStage = current;
    }
    Assert(progress.All(p => !string.IsNullOrWhiteSpace(p.Detail) && p.Percent is >= 0 and <= 100),
        "Preparation progress must have a user message and a bounded percentage");
    Assert(progress.Zip(progress.Skip(1)).All(pair => pair.First.Percent <= pair.Second.Percent),
        "Preparation progress must not move backwards");

    // Repeat preparation validates the source hashes, then skips all assembly rewriting.
    progress.Clear();
    var second = IosNoJitPatcher.PrepareCachedAssemblies(tmlSource, cacheRoot, gameDir, preparedHooks,
        (stage, detail, percent) => progress.Add((stage, detail, percent)));
    Assert(second.CacheHit, "Second PrepareCachedAssemblies must be a cache hit");
    Assert(second.PatchedTmlPath == first.PatchedTmlPath, "Cache hit path must match");
    Assert(progress[^1].Stage == "cache-hit" && progress[^1].Percent == 100,
        "Cache reuse must report completion");
    Assert(!progress.Any(p => p.Stage.EndsWith("-patch") || p.Stage.EndsWith("-write")),
        "A cache hit must skip assembly patching and writing");

    // A ready marker alone cannot make a cache with a missing companion usable.
    File.Delete(Path.Combine(first.CacheDirectory, "ReLogic.dll"));
    var repaired = IosNoJitPatcher.PrepareCachedAssemblies(tmlSource, cacheRoot, gameDir, preparedHooks);
    Assert(!repaired.CacheHit && File.Exists(Path.Combine(repaired.CacheDirectory, "ReLogic.dll")),
        "A missing required companion must trigger preparation again");

    // Configure bridge and execute every rewritten method in a collectible ALC.
    string? openedUrl = null;
    string? clipboard = "ios-clip";
    int pumpCount = 0;
    bool imeVisible = false;
    bool startupHidden = false;

    IosNoJitBridge.Configure(
        contentDir,
        gameDir,
        url => openedUrl = url,
        _ => { },
        () => clipboard,
        text => clipboard = text,
        vis => imeVisible = vis,
        () => pumpCount++,
        (ref int w, ref int h, ref bool fs) =>
        {
            w = 1920;
            h = 1080;
            fs = true;
        });
    IosNoJitBridge.SetHideStartupStatus(() => startupHidden = true);

    ManagedHookSlot.ResetAll();
    var alc = new FixtureLoadContext(first.CacheDirectory);
    try
    {
        var tmlAsm = alc.LoadFromAssemblyPath(first.PatchedTmlPath);
        var reLogicAsm = alc.LoadFromAssemblyPath(Path.Combine(first.CacheDirectory, "ReLogic.dll"));
        var detourAsm = alc.LoadFromAssemblyPath(Path.Combine(first.CacheDirectory, "MonoMod.RuntimeDetour.dll"));
        IosNoJitBridge.AttachGameAssembly(tmlAsm);

        // 0. MonoLaunch bypasses desktop OS platform checks on iOS.
        Assert(Equals(InvokeStatic(tmlAsm, "Terraria.MonoLaunch", "get_NativePlatformDir"), "OSX"), "MonoLaunch.get_NativePlatformDir must return OSX");
        InvokeStatic(tmlAsm, "Terraria.MonoLaunch", "Main", (object)new[] { "-test" });
        Assert((bool)tmlAsm.GetType("Terraria.Program")!.GetField("LaunchGameCalled")!.GetValue(null)!, "MonoLaunch.Main must forward to Program.LaunchGame(args, true)");

        // 1. No-op checks (original methods threw InvalidOperationException).
        InvokeStatic(tmlAsm, "Terraria.ModLoader.Engine.LoggingHooks", "Init");
        InvokeStatic(tmlAsm, "Terraria.ModLoader.MonoModHooks", "Initialize");
        InvokeStatic(tmlAsm, "Terraria.ModLoader.Engine.FNAFixes", "Init");
        InvokeStatic(tmlAsm, "Terraria.ModLoader.Core.MemoryTracking", "InGameUpdate");
        InvokeStatic(tmlAsm, "Terraria.ModLoader.ModLoader", "EngineInit");
        InvokeStatic(tmlAsm, "Terraria.ModLoader.Engine.FNALogging", "PostAudioInit");
        InvokeStatic(tmlAsm, "Terraria.ModLoader.Logging", "FirstChanceExceptionHandler");
        InvokeStatic(tmlAsm, "Terraria.Graphics.Capture.CaptureInterface", "QuickScreenshot");

        // StartForceLoad must set Main.SkipAssemblyLoad = true for fast No-JIT boot.
        InvokeStatic(tmlAsm, "Terraria.Program", "StartForceLoad");
        bool skipLoad = (bool)tmlAsm.GetType("Terraria.Main")!.GetField("SkipAssemblyLoad")!.GetValue(null)!;
        Assert(skipLoad, "Program.StartForceLoad must set Main.SkipAssemblyLoad = true");

        // ErrorReporting.FatalExit must throw instead of terminating the iOS process.
        bool fatal1Threw = false;
        try { InvokeStatic(tmlAsm, "Terraria.ModLoader.Engine.ErrorReporting", "FatalExit", "boom"); }
        catch (TargetInvocationException tie) when (tie.InnerException is InvalidOperationException) { fatal1Threw = true; }
        Assert(fatal1Threw, "ErrorReporting.FatalExit(string) must throw InvalidOperationException");

        bool fatal2Threw = false;
        try { InvokeStatic(tmlAsm, "Terraria.ModLoader.Engine.ErrorReporting", "FatalExit", "boom2", new NotSupportedException("inner")); }
        catch (TargetInvocationException tie) when (tie.InnerException is NotSupportedException) { fatal2Threw = true; }
        Assert(fatal2Threw, "ErrorReporting.FatalExit(string, Exception) must rethrow inner exception");

        // Main.LoadContent applies mobile/interpreter defaults (CaptureModeDisabled = true, WaveQuality = 0) and hides startup status.
        InvokeStatic(tmlAsm, "Terraria.Main", "LoadContent");
        Assert((bool)tmlAsm.GetType("Terraria.Main")!.GetField("CaptureModeDisabled")!.GetValue(null)!, "Main.LoadContent must set CaptureModeDisabled = true");
        Assert((int)tmlAsm.GetType("Terraria.Main")!.GetField("WaveQuality")!.GetValue(null)! == 0, "Main.LoadContent must set WaveQuality = 0");
        Assert(startupHidden, "Main.LoadContent must dismiss the iOS startup overlay");

        // UIMemoryBar.RecalculateMemory swallows desktop Process probe failures cleanly.
        var memBar = Activator.CreateInstance(tmlAsm.GetType("Terraria.ModLoader.UI.UIMemoryBar")!)!;
        memBar.GetType().GetMethod("RecalculateMemory")!.Invoke(memBar, null);

        // UIFocusInputTextField.Focus triggers software keyboard visibility.
        imeVisible = false;
        InvokeStatic(tmlAsm, "Terraria.ModLoader.UI.UIFocusInputTextField", "Focus");
        Assert(imeVisible, "UIFocusInputTextField.Focus must request IME visibility");

        // 2. MemoryTracking.Finish runs managed work before catching desktop Process probe failure.
        InvokeStatic(tmlAsm, "Terraria.ModLoader.Core.MemoryTracking", "Finish");
        int finishCounter = (int)tmlAsm.GetType("Terraria.ModLoader.Core.MemoryTracking")!.GetField("FinishStepCount")!.GetValue(null)!;
        Assert(finishCounter == 1, $"MemoryTracking.Finish managed work should have run once, got {finishCounter}");

        // 3. ForceJITOnMethod keeps override check flag and omits RuntimeHelpers.PrepareMethod.
        var someMethod = typeof(string).GetMethod(nameof(string.IsNullOrEmpty))!;
        InvokeStatic(tmlAsm, "Terraria.ModLoader.Core.AssemblyManager", "ForceJITOnMethod", someMethod);
        bool forceJitVisited = (bool)tmlAsm.GetType("Terraria.ModLoader.Core.AssemblyManager")!.GetField("Visited")!.GetValue(null)!;
        Assert(forceJitVisited, "ForceJITOnMethod must keep upstream logic while omitting PrepareMethod");

        // An unsupported upstream installation verifier must still reject this fixture.
        try
        {
            InvokeStatic(tmlAsm, "Terraria.ModLoader.Engine.InstallVerifier", "Startup");
            throw new Exception("Installation verifier unexpectedly accepted the fixture");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is TypeInitializationException) { }

        var socialModeEnum = tmlAsm.GetType("Terraria.Social.SocialMode")!;
        InvokeStatic(tmlAsm, "Terraria.Social.SocialAPI", "Initialize", Enum.Parse(socialModeEnum, "Steam"));
        var actualSocialMode = tmlAsm.GetType("Terraria.Social.SocialAPI")!.GetField("Mode")!.GetValue(null)!;
        Assert(actualSocialMode.ToString() == "None", $"SocialAPI.Initialize must force SocialMode.None, got {actualSocialMode}");

        InvokeStatic(tmlAsm, "Terraria.Social.Steam.SteamedWraps", "Initialize");
        bool tagsInit = (bool)tmlAsm.GetType("Terraria.Social.Steam.SteamedWraps")!.GetField("TagsInitialized")!.GetValue(null)!;
        Assert(tagsInit, "SteamedWraps.Initialize must initialize offline mod tags");
        bool viaServer = (bool)InvokeStatic(tmlAsm, "Terraria.Social.Steam.SteamedWraps", "TryInitViaGameServer")!;
        Assert(!viaServer, "SteamedWraps.TryInitViaGameServer must return false");

        var workshopArgs = new object?[] { null, "bad", "bad" };
        var workshopRet = tmlAsm.GetType("Terraria.ModLoader.Core.ModOrganizer")!
            .GetMethod("DetectAbnormalSteamWorkshopDownloads")!
            .Invoke(null, workshopArgs);
        Assert(Equals(workshopRet, string.Empty) && workshopArgs[0] is null && Equals(workshopArgs[1], string.Empty) && Equals(workshopArgs[2], string.Empty),
            "DetectAbnormalSteamWorkshopDownloads must clear out args and return empty string");

        // 5. OpenToURL, SetDisplayMode, MouseInput.
        InvokeStatic(tmlAsm, "Terraria.Utils", "OpenToURL", "https://example.org");
        Assert(openedUrl == "https://example.org", "OpenToURL must route to IosNoJitBridge");

        InvokeStatic(tmlAsm, "Terraria.Main", "SetDisplayMode", 800, 600, false);
        var mainType = tmlAsm.GetType("Terraria.Main")!;
        Assert((int)mainType.GetField("maxScreenW")!.GetValue(null)! >= 3840 &&
               (int)mainType.GetField("maxScreenH")!.GetValue(null)! >= 2160,
            "SetDisplayMode must raise maxScreenW/maxScreenH before clamping");
        Assert((int)mainType.GetField("LastWidth")!.GetValue(null)! == 1920 &&
               (int)mainType.GetField("LastHeight")!.GetValue(null)! == 1080 &&
               (bool)mainType.GetField("LastFullscreen")!.GetValue(null)!,
            "SetDisplayMode must apply IosNoJitBridge.ResolveDisplayMode");

        InvokeStatic(tmlAsm, "Terraria.GameInput.PlayerInput", "MouseInput");
        Assert(pumpCount == 1, "PlayerInput.MouseInput must invoke IosNoJitBridge.PumpEvents");

        // WorldGen.clearWorld resizes oversized 8401x2401 Tilemap down to actual world dimensions (4201x1201).
        mainType.GetField("maxTilesX")!.SetValue(null, 4200);
        mainType.GetField("maxTilesY")!.SetValue(null, 1200);
        InvokeStatic(tmlAsm, "Terraria.WorldGen", "clearWorld");
        var tileObj = mainType.GetField("tile")!.GetValue(null)!;
        ushort tileW = (ushort)tileObj.GetType().GetField("Width")!.GetValue(tileObj)!;
        ushort tileH = (ushort)tileObj.GetType().GetField("Height")!.GetValue(tileObj)!;
        Assert(tileW == 4201 && tileH == 1201, $"WorldGen.clearWorld must resize Main.tile to 4201x1201, got {tileW}x{tileH}");

        // 6. Managed On_* hook via MonoModHooks.Add + graceful IL Modify no-op + Unload ClearAll!
        var hookable = mainType.GetMethod("SampleHookable")!;
        Assert((int)hookable.Invoke(null, new object[] { 10 })! == 15, "SampleHookable baseline expected 15");

        Func<Func<int, int>, int, int> modHook = (orig, x) => orig(x) + 100;
        InvokeStatic(tmlAsm, "Terraria.ModLoader.MonoModHooks", "Add", hookable, modHook);
        Assert((int)hookable.Invoke(null, new object[] { 10 })! == 115, "SampleHookable hooked expected 115");

        // Custom delegate hook (different delegate type than Func<Func<int,int>,int,int>).
        CustomHook custom = (orig, x) => orig(x) * 2;
        InvokeStatic(tmlAsm, "Terraria.ModLoader.MonoModHooks", "Add", hookable, custom);
        Assert((int)hookable.Invoke(null, new object[] { 10 })! == 230, "SampleHookable custom-delegate chained expected 230");

        // Unprepared target rejects cleanly with PlatformNotSupportedException.
        var unprepared = mainType.GetMethod("UnpreparedMethod")!;
        bool rejectedUnprepared = false;
        try
        {
            InvokeStatic(tmlAsm, "Terraria.ModLoader.MonoModHooks", "Add", unprepared, modHook);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is PlatformNotSupportedException)
        {
            rejectedUnprepared = true;
        }
        Assert(rejectedUnprepared, "MonoModHooks.Add must reject unprepared target with PlatformNotSupportedException");

        try
        {
            InvokeStatic(tmlAsm, "Terraria.ModLoader.MonoModHooks", "Modify", hookable, (Action)(() => { }));
            throw new Exception("Unsupported IL hook reported success");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is PlatformNotSupportedException) { }

        // ModLoader.Unload clears all ManagedHookSlot chains back to baseline.
        InvokeStatic(tmlAsm, "Terraria.ModLoader.ModLoader", "Unload");
        Assert((int)hookable.Invoke(null, new object[] { 10 })! == 15, "ModLoader.Unload must clear hooks back to baseline 15");

        // 7. ReLogic.dll SetIcon no-op + Clipboard + PlatformIme bridge.
        var winSvc = Activator.CreateInstance(reLogicAsm.GetType("ReLogic.OS.OSX.WindowService")!)!;
        winSvc.GetType().GetMethod("SetIcon")!.Invoke(winSvc, null);
        var osxClip = Activator.CreateInstance(reLogicAsm.GetType("ReLogic.OS.OSX.Clipboard")!)!;
        Assert((string)osxClip.GetType().GetMethod("GetClipboard")!.Invoke(osxClip, null)! == "ios-clip", "ReLogic clipboard get failed");
        osxClip.GetType().GetMethod("SetClipboard")!.Invoke(osxClip, new object[] { "updated" });
        Assert(clipboard == "updated", "ReLogic clipboard set failed");
        var ime = Activator.CreateInstance(reLogicAsm.GetType("ReLogic.Localization.IME.PlatformIme")!)!;
        ime.GetType().GetMethod("Enable")!.Invoke(ime, null);
        Assert(imeVisible, "PlatformIme.Enable must call SetImeVisible(true)");
        ime.GetType().GetMethod("Disable")!.Invoke(ime, null);
        Assert(!imeVisible, "PlatformIme.Disable must call SetImeVisible(false)");

        // 8. MonoMod.RuntimeDetour constructors suppress finalization and throw PlatformNotSupportedException.
        VerifyDetourCtorSuppressesFinalizer(detourAsm, "MonoMod.RuntimeDetour.Hook");
        VerifyDetourCtorSuppressesFinalizer(detourAsm, "MonoMod.RuntimeDetour.ILHook");
        VerifyDetourCtorSuppressesFinalizer(detourAsm, "MonoMod.RuntimeDetour.NativeHook");

        Console.WriteLine("[PASS] TestCecilPatcherEndToEnd");
    }
    finally
    {
        alc.Unload();
    }
}

static void TestPreparationFailureRecovery(string tempRoot)
{
    string gameDir = Path.Combine(tempRoot, "preparation-recovery-game");
    Directory.CreateDirectory(gameDir);
    string source = Path.Combine(gameDir, "tModLoader.dll");
    CreateFixtureTModLoader(source);
    CreateFixtureReLogic(Path.Combine(gameDir, "ReLogic.dll"));
    CreateFixtureRuntimeDetour(Path.Combine(gameDir, "MonoMod.RuntimeDetour.dll"));

    foreach (string cancelStage in new[] { "tml-write", "cache-publish" })
    {
        string cacheRoot = Path.Combine(tempRoot, "cancelled-" + cancelStage);
        var previous = IosNoJitPatcher.PrepareCachedAssemblies(source, cacheRoot, gameDir);
        string[] newHooks = ["Terraria.Main::SampleHookable(System.Int32)"];
        var cancellation = new OperationCanceledException("Synthetic preparation cancellation");
        bool propagated = false;
        try
        {
            IosNoJitPatcher.PrepareCachedAssemblies(source, cacheRoot, gameDir, newHooks, (stage, _, _) =>
            {
                if (stage == cancelStage) throw cancellation;
            });
        }
        catch (OperationCanceledException exception) when (ReferenceEquals(exception, cancellation))
        {
            propagated = true;
        }
        Assert(propagated, $"Preparation must propagate progress callback cancellation at {cancelStage}");
        string noJitRoot = Path.Combine(cacheRoot, "ios-nojit");
        Assert(Directory.EnumerateFileSystemEntries(noJitRoot).SequenceEqual(new[] { previous.CacheDirectory }),
            "Interrupted preparation must preserve the previous cache and remove its own staging directory");
        Assert(IosNoJitPatcher.PrepareCachedAssemblies(source, cacheRoot, gameDir).CacheHit,
            "The previous complete cache must remain reusable after cancellation");
        var retry = IosNoJitPatcher.PrepareCachedAssemblies(source, cacheRoot, gameDir, newHooks);
        Assert(!retry.CacheHit && File.Exists(Path.Combine(retry.CacheDirectory, ".ready")),
            "A fresh preparation must succeed after cancellation");
    }

    string invalidGame = Path.Combine(tempRoot, "invalid-preparation-game");
    Directory.CreateDirectory(invalidGame);
    string invalidSource = Path.Combine(invalidGame, "tModLoader.dll");
    File.WriteAllText(invalidSource, "This is not a managed assembly.");
    string invalidCache = Path.Combine(tempRoot, "invalid-preparation-cache");
    bool failed = false;
    try
    {
        IosNoJitPatcher.PrepareCachedAssemblies(invalidSource, invalidCache, gameDir);
    }
    catch (BadImageFormatException)
    {
        failed = true;
    }
    Assert(failed, "An invalid assembly must fail preparation");
    Assert(!Directory.EnumerateFileSystemEntries(Path.Combine(invalidCache, "ios-nojit")).Any(),
        "An assembly read failure must not publish a cache or leave staging files");
    Console.WriteLine("[PASS] TestPreparationFailureRecovery");
}

static void TestPreparationLibrarySnapshot(string tempRoot)
{
    string game = Path.Combine(tempRoot, "snapshot-game");
    string libraries = Path.Combine(game, "Libraries");
    string compatibility = Path.Combine(tempRoot, "snapshot-compatibility");
    string reLogic = Path.Combine(libraries, "ReLogic", "1.0.0", "ReLogic.dll");
    string referenceReLogic = Path.Combine(libraries, "ReLogic", "ref", "ReLogic.dll");
    string dependency = Path.Combine(libraries, "Snapshot.Social", "lib", "Snapshot.Social.dll");
    string referenceDependency = Path.Combine(libraries, "Snapshot.Social", "ref", "Snapshot.Social.dll");
    foreach (string file in new[] { reLogic, referenceReLogic, dependency, referenceDependency })
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    Directory.CreateDirectory(compatibility);
    CreateFixtureReLogic(reLogic);
    File.WriteAllText(referenceReLogic, "A ref-directory companion must not be selected.");
    CreateFixtureRuntimeDetour(Path.Combine(compatibility, "MonoMod.RuntimeDetour.dll"));
    File.WriteAllText(Path.Combine(game, "MonoMod.RuntimeDetour.dll"), "Compatibility must precede the game root.");
    WriteSocialDependency(dependency, 37);
    WriteSocialDependency(referenceDependency, 99);
    string source = Path.Combine(game, "tModLoader.dll");
    WriteSocialSource(source);
    string[] snapshot = [referenceReLogic, referenceDependency, reLogic, dependency];

    var prepared = IosNoJitPatcher.PrepareCachedAssemblies(source, Path.Combine(tempRoot, "snapshot-cache"),
        compatibility, libraryFiles: snapshot);
    Assert(File.Exists(Path.Combine(prepared.CacheDirectory, "ReLogic.dll")),
        "The supplied inventory must locate a nested companion while excluding ref directories");
    using (var module = ModuleDefinition.ReadModule(prepared.PatchedTmlPath))
    {
        var initialize = module.GetType("Terraria.Social.SocialAPI").Methods.Single(m => m.Name == "Initialize");
        Assert(initialize.Body.Instructions[1].Operand is int value && value == 37,
            "Cecil must resolve the implementation dependency from the snapshot, not its ref-directory sibling");
    }
    var fallback = IosNoJitPatcher.PrepareCachedAssemblies(source, Path.Combine(tempRoot, "snapshot-host-cache"), compatibility);
    Assert(Path.GetFileName(prepared.CacheDirectory) == Path.GetFileName(fallback.CacheDirectory),
        "Equivalent native and host inventories must retain the existing cache key");
    Assert(File.ReadAllBytes(prepared.PatchedTmlPath).SequenceEqual(File.ReadAllBytes(fallback.PatchedTmlPath)),
        "Supplying an inventory must not change the IL transformation");

    foreach (var (label, files) in new[] { ("empty", Array.Empty<string>()), ("ref-only", new[] { referenceDependency }) })
    {
        string cache = Path.Combine(tempRoot, "snapshot-" + label + "-cache");
        bool rejected = false;
        try
        {
            IosNoJitPatcher.PrepareCachedAssemblies(source, cache, compatibility, libraryFiles: files);
        }
        catch (AssemblyResolutionException)
        {
            rejected = true;
        }
        Assert(rejected, "Cecil must not discover dependency directories omitted from the supplied inventory");
        Assert(!Directory.EnumerateFileSystemEntries(Path.Combine(cache, "ios-nojit")).Any(),
            "A missing snapshot dependency must not publish or retain partial cache files");
    }

    string? previousIos = Environment.GetEnvironmentVariable("TML_IOS");
    bool missingInventoryRejected = false;
    try
    {
        Environment.SetEnvironmentVariable("TML_IOS", "1");
        IosNoJitPatcher.PrepareCachedAssemblies(source, Path.Combine(tempRoot, "missing-ios-snapshot"), compatibility);
    }
    catch (InvalidOperationException exception) when (exception.Message.Contains("native library file inventory"))
    {
        missingInventoryRejected = true;
    }
    finally
    {
        Environment.SetEnvironmentVariable("TML_IOS", previousIos);
    }
    Assert(missingInventoryRejected, "The iOS path must refuse a missing native inventory instead of enumerating directories");
    Console.WriteLine("[PASS] TestPreparationLibrarySnapshot");

    static void WriteSocialDependency(string path, int noneValue)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Snapshot.Social", new Version(1, 0, 0, 0)),
            "Snapshot.Social.dll", ModuleKind.Dll);
        AddEnum(assembly.MainModule, "Snapshot.Support", "SocialMode", ("None", noneValue), ("Steam", 1));
        assembly.Write(path);
    }

    static void WriteSocialSource(string path)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("tModLoader", new Version(1, 4, 4, 9)),
            "tModLoader.dll", ModuleKind.Dll);
        var module = assembly.MainModule;
        var dependencyName = new AssemblyNameReference("Snapshot.Social", new Version(1, 0, 0, 0));
        module.AssemblyReferences.Add(dependencyName);
        var socialMode = new TypeReference("Snapshot.Support", "SocialMode", module, dependencyName, valueType: true);
        var nullable = new GenericInstanceType(module.ImportReference(typeof(Nullable<>)));
        nullable.GenericArguments.Add(socialMode);
        var socialApi = AddType(module, "Terraria.Social", "SocialAPI");
        var initialize = new MethodDefinition("Initialize", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
            module.TypeSystem.Void);
        initialize.Parameters.Add(new ParameterDefinition("mode", Mono.Cecil.ParameterAttributes.None, nullable));
        initialize.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        socialApi.Methods.Add(initialize);
        assembly.Write(path);
    }
}

static void VerifyDetourCtorSuppressesFinalizer(Assembly detourAsm, string typeName)
{
    var type = detourAsm.GetType(typeName)!;
    var finalizerRanField = type.GetField("FinalizerRan")!;
    finalizerRanField.SetValue(null, false);

    CreateAndThrow(type);
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    bool finalizerRan = (bool)finalizerRanField.GetValue(null)!;
    Assert(!finalizerRan, $"{typeName} finalizer ran despite GC.SuppressFinalize patch!");

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void CreateAndThrow(Type t)
    {
        bool threw = false;
        try
        {
            Activator.CreateInstance(t);
        }
        catch (TargetInvocationException tie) when (tie.InnerException is PlatformNotSupportedException)
        {
            threw = true;
        }
        if (!threw)
        {
            throw new InvalidOperationException($"{t.FullName} constructor did not throw PlatformNotSupportedException");
        }
    }
}

static object? InvokeStatic(Assembly asm, string typeName, string methodName, params object?[] args) =>
    asm.GetType(typeName, throwOnError: true)!
        .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        .Single(m => m.Name == methodName && m.GetParameters().Length == args.Length)
        .Invoke(null, args);

static void CreateFixtureTModLoader(string outputPath)
{
    var asm = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("tModLoader", new Version(1, 4, 4, 9)), "tModLoader.dll", ModuleKind.Dll);
    var mod = asm.MainModule;
    var invalidOpCtor = mod.ImportReference(typeof(InvalidOperationException).GetConstructor(new[] { typeof(string) })!);
    var pnsCtor = mod.ImportReference(typeof(PlatformNotSupportedException).GetConstructor(new[] { typeof(string) })!);

    MethodDefinition AddThrowingStatic(string ns, string name, string methodName)
    {
        var type = mod.GetType(ns + "." + name) ?? AddType(mod, ns, name);
        var m = new MethodDefinition(methodName, Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
        var il = m.Body.GetILProcessor();
        il.Append(Instruction.Create(OpCodes.Ldstr, "should-have-been-patched"));
        il.Append(Instruction.Create(OpCodes.Newobj, invalidOpCtor));
        il.Append(Instruction.Create(OpCodes.Throw));
        type.Methods.Add(m);
        return m;
    }

    // No-op targets
    AddThrowingStatic("Terraria.ModLoader.Engine", "LoggingHooks", "Init");
    var monoModHooksInit = AddThrowingStatic("Terraria.ModLoader", "MonoModHooks", "Initialize");
    var fnaFixesInit = AddThrowingStatic("Terraria.ModLoader.Engine", "FNAFixes", "Init");
    AddThrowingStatic("Terraria.ModLoader.Core", "MemoryTracking", "InGameUpdate");
    var updateAssoc = AddThrowingStatic("Terraria.ModLoader.Engine", "FileAssociationSupport", "UpdateFileAssociation");
    var updateShortcuts = AddThrowingStatic("Terraria.ModLoader.Engine", "FolderShortcutSupport", "UpdateFolderShortcuts");
    AddThrowingStatic("Terraria.ModLoader.Engine", "FNALogging", "PostAudioInit");
    AddThrowingStatic("Terraria.ModLoader", "Logging", "FirstChanceExceptionHandler");
    AddThrowingStatic("Terraria.Graphics.Capture", "CaptureInterface", "QuickScreenshot");

    // Program.StartForceLoad & LaunchGame + MonoLaunch.Main / get_NativePlatformDir
    var programType = AddType(mod, "Terraria", "Program");
    var launchCalled = new FieldDefinition("LaunchGameCalled", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Boolean);
    programType.Fields.Add(launchCalled);
    var launchGame = new MethodDefinition("LaunchGame", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    launchGame.Parameters.Add(new ParameterDefinition("args", Mono.Cecil.ParameterAttributes.None, new ArrayType(mod.TypeSystem.String)));
    launchGame.Parameters.Add(new ParameterDefinition("monoArgs", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.Boolean));
    launchGame.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldarg_1));
    launchGame.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Stsfld, launchCalled));
    launchGame.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    programType.Methods.Add(launchGame);
    var startForceLoad = new MethodDefinition("StartForceLoad", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    startForceLoad.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    programType.Methods.Add(startForceLoad);

    var monoLaunch = AddType(mod, "Terraria", "MonoLaunch");
    var nativePlatDir = new MethodDefinition("get_NativePlatformDir", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.String);
    nativePlatDir.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "BAD"));
    nativePlatDir.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    monoLaunch.Methods.Add(nativePlatDir);
    var mlMain = new MethodDefinition("Main", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    mlMain.Parameters.Add(new ParameterDefinition("args", Mono.Cecil.ParameterAttributes.None, new ArrayType(mod.TypeSystem.String)));
    mlMain.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "unpatched-monolaunch"));
    mlMain.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Newobj, invalidOpCtor));
    mlMain.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Throw));
    monoLaunch.Methods.Add(mlMain);

    // ErrorReporting.FatalExit (1-arg and 2-arg)
    var errRep = AddType(mod, "Terraria.ModLoader.Engine", "ErrorReporting");
    var fatal1 = new MethodDefinition("FatalExit", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    fatal1.Parameters.Add(new ParameterDefinition("msg", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.String));
    fatal1.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    errRep.Methods.Add(fatal1);
    var fatal2 = new MethodDefinition("FatalExit", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    fatal2.Parameters.Add(new ParameterDefinition("msg", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.String));
    fatal2.Parameters.Add(new ParameterDefinition("ex", Mono.Cecil.ParameterAttributes.None, mod.ImportReference(typeof(Exception))));
    fatal2.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    errRep.Methods.Add(fatal2);

    // UIFocusInputTextField.Focus
    var textField = AddType(mod, "Terraria.ModLoader.UI", "UIFocusInputTextField");
    var focusMethod = new MethodDefinition("Focus", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    focusMethod.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    textField.Methods.Add(focusMethod);

    // ModLoader.EngineInit + Unload
    var modLoader = AddType(mod, "Terraria.ModLoader", "ModLoader");
    var engineInit = new MethodDefinition("EngineInit", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    engineInit.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Call, updateAssoc));
    engineInit.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Call, updateShortcuts));
    engineInit.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Call, monoModHooksInit));
    engineInit.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Call, fnaFixesInit));
    engineInit.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    modLoader.Methods.Add(engineInit);

    var unload = new MethodDefinition("Unload", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    unload.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    modLoader.Methods.Add(unload);

    // MemoryTracking.Finish: increments FinishStepCount then throws PlatformNotSupportedException (desktop Process probe).
    var memTracking = mod.GetType("Terraria.ModLoader.Core.MemoryTracking")!;
    var finishCount = new FieldDefinition("FinishStepCount", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Int32);
    memTracking.Fields.Add(finishCount);
    var finish = new MethodDefinition("Finish", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    var fil = finish.Body.GetILProcessor();
    fil.Append(Instruction.Create(OpCodes.Ldsfld, finishCount));
    fil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
    fil.Append(Instruction.Create(OpCodes.Add));
    fil.Append(Instruction.Create(OpCodes.Stsfld, finishCount));
    fil.Append(Instruction.Create(OpCodes.Ldstr, "Process.WorkingSet64 unsupported on iOS"));
    fil.Append(Instruction.Create(OpCodes.Newobj, pnsCtor));
    fil.Append(Instruction.Create(OpCodes.Throw));
    memTracking.Methods.Add(finish);

    // AssemblyManager.ForceJITOnMethod(MethodBase): sets Visited = true then calls RuntimeHelpers.PrepareMethod.
    var asmMgr = AddType(mod, "Terraria.ModLoader.Core", "AssemblyManager");
    var visitedField = new FieldDefinition("Visited", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Boolean);
    asmMgr.Fields.Add(visitedField);
    var forceJit = new MethodDefinition("ForceJITOnMethod", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    forceJit.Parameters.Add(new ParameterDefinition("method", Mono.Cecil.ParameterAttributes.None, mod.ImportReference(typeof(MethodBase))));
    var jil = forceJit.Body.GetILProcessor();
    jil.Append(Instruction.Create(OpCodes.Ldc_I4_1));
    jil.Append(Instruction.Create(OpCodes.Stsfld, visitedField));
    jil.Append(Instruction.Create(OpCodes.Ldarg_0));
    jil.Append(Instruction.Create(OpCodes.Callvirt, mod.ImportReference(typeof(MethodBase).GetProperty(nameof(MethodBase.MethodHandle))!.GetMethod!)));
    jil.Append(Instruction.Create(OpCodes.Call, mod.ImportReference(typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.PrepareMethod), new[] { typeof(RuntimeMethodHandle) })!)));
    jil.Append(Instruction.Create(OpCodes.Ret));
    asmMgr.Methods.Add(forceJit);

    // UIMemoryBar.RecalculateMemory (instance method throwing PlatformNotSupportedException like Process.PrivateMemorySize64)
    var objCtorRef = mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!);
    var uiMemBar = AddType(mod, "Terraria.ModLoader.UI", "UIMemoryBar");
    AddDefaultCtor(uiMemBar, objCtorRef);
    var recalcMem = new MethodDefinition("RecalculateMemory", Mono.Cecil.MethodAttributes.Public, mod.TypeSystem.Void);
    recalcMem.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "PrivateMemorySize64 unsupported on iOS"));
    recalcMem.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Newobj, pnsCtor));
    recalcMem.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Throw));
    uiMemBar.Methods.Add(recalcMem);

    // InstallVerifier + DistributionPlatform enum (with a throwing .cctor replicating tModLoader.UnknownVerificationOS on iOS)
    var distEnum = AddEnum(mod, "Terraria.ModLoader.Engine", "DistributionPlatform", ("Unknown", 0), ("Steam", 1), ("GoG", 2));
    var installVerifier = AddType(mod, "Terraria.ModLoader.Engine", "InstallVerifier");
    installVerifier.Fields.Add(new FieldDefinition("DistributionPlatform", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, distEnum));
    installVerifier.Fields.Add(new FieldDefinition("vanillaExePath", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.String));
    var verifierCctor = new MethodDefinition(
        ".cctor",
        Mono.Cecil.MethodAttributes.Private | Mono.Cecil.MethodAttributes.Static | Mono.Cecil.MethodAttributes.SpecialName | Mono.Cecil.MethodAttributes.RTSpecialName,
        mod.TypeSystem.Void);
    verifierCctor.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "tModLoader.UnknownVerificationOS"));
    verifierCctor.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Call, fatal1));
    verifierCctor.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    installVerifier.Methods.Add(verifierCctor);
    AddThrowingStatic("Terraria.ModLoader.Engine", "InstallVerifier", "Startup");

    // SocialMode + SocialAPI.Initialize(SocialMode? mode)
    var socialEnum = AddEnum(mod, "Terraria.Social", "SocialMode", ("None", 0), ("Steam", 1), ("WeGame", 2));
    var nullableSocial = new GenericInstanceType(mod.ImportReference(typeof(Nullable<>)));
    nullableSocial.GenericArguments.Add(socialEnum);
    var socialApi = AddType(mod, "Terraria.Social", "SocialAPI");
    var modeField = new FieldDefinition("Mode", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, socialEnum);
    socialApi.Fields.Add(modeField);
    var socialInit = new MethodDefinition("Initialize", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    socialInit.Parameters.Add(new ParameterDefinition("mode", Mono.Cecil.ParameterAttributes.None, nullableSocial));
    var getValOrDefOpen = mod.ImportReference(typeof(Nullable<>).GetMethod("GetValueOrDefault", Type.EmptyTypes)!);
    var getValOrDef = new MethodReference(getValOrDefOpen.Name, getValOrDefOpen.ReturnType, nullableSocial) { HasThis = true };
    var sil = socialInit.Body.GetILProcessor();
    sil.Append(Instruction.Create(OpCodes.Ldarga_S, socialInit.Parameters[0]));
    sil.Append(Instruction.Create(OpCodes.Call, getValOrDef));
    sil.Append(Instruction.Create(OpCodes.Stsfld, modeField));
    sil.Append(Instruction.Create(OpCodes.Ret));
    socialApi.Methods.Add(socialInit);

    // SteamedWraps
    var steamed = AddType(mod, "Terraria.Social.Steam", "SteamedWraps");
    var tagsInitField = new FieldDefinition("TagsInitialized", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Boolean);
    steamed.Fields.Add(tagsInitField);
    var initTags = new MethodDefinition("InitializeModTags", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    initTags.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldc_I4_1));
    initTags.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Stsfld, tagsInitField));
    initTags.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    steamed.Methods.Add(initTags);
    AddThrowingStatic("Terraria.Social.Steam", "SteamedWraps", "Initialize");
    var tryServer = new MethodDefinition("TryInitViaGameServer", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Boolean);
    tryServer.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldc_I4_1));
    tryServer.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    steamed.Methods.Add(tryServer);

    // ModOrganizer.DetectAbnormalSteamWorkshopDownloads
    var organizer = AddType(mod, "Terraria.ModLoader.Core", "ModOrganizer");
    var abnormal = new MethodDefinition("DetectAbnormalSteamWorkshopDownloads", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.String);
    abnormal.Parameters.Add(new ParameterDefinition("resolve", Mono.Cecil.ParameterAttributes.Out, new ByReferenceType(mod.ImportReference(typeof(Action)))));
    abnormal.Parameters.Add(new ParameterDefinition("cont", Mono.Cecil.ParameterAttributes.Out, new ByReferenceType(mod.TypeSystem.String)));
    abnormal.Parameters.Add(new ParameterDefinition("cancel", Mono.Cecil.ParameterAttributes.Out, new ByReferenceType(mod.TypeSystem.String)));
    abnormal.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "bad"));
    abnormal.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    organizer.Methods.Add(abnormal);

    // Utils.OpenToURL
    var utils = AddType(mod, "Terraria", "Utils");
    var openUrl = new MethodDefinition("OpenToURL", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    openUrl.Parameters.Add(new ParameterDefinition("url", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.String));
    openUrl.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    utils.Methods.Add(openUrl);

    // Tilemap struct + WorldGen.clearWorld + Main.tile / maxTilesX / maxTilesY
    var tilemap = new TypeDefinition(
        "Terraria",
        "Tilemap",
        Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Sealed | Mono.Cecil.TypeAttributes.SequentialLayout,
        mod.ImportReference(typeof(ValueType)));
    var tmWidth = new FieldDefinition("Width", Mono.Cecil.FieldAttributes.Public, mod.TypeSystem.UInt16);
    var tmHeight = new FieldDefinition("Height", Mono.Cecil.FieldAttributes.Public, mod.TypeSystem.UInt16);
    tilemap.Fields.Add(tmWidth);
    tilemap.Fields.Add(tmHeight);
    var tmCtor = new MethodDefinition(
        ".ctor",
        Mono.Cecil.MethodAttributes.Assembly | Mono.Cecil.MethodAttributes.HideBySig | Mono.Cecil.MethodAttributes.SpecialName | Mono.Cecil.MethodAttributes.RTSpecialName,
        mod.TypeSystem.Void);
    tmCtor.Parameters.Add(new ParameterDefinition("width", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.UInt16));
    tmCtor.Parameters.Add(new ParameterDefinition("height", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.UInt16));
    var tmil = tmCtor.Body.GetILProcessor();
    tmil.Append(Instruction.Create(OpCodes.Ldarg_0));
    tmil.Append(Instruction.Create(OpCodes.Ldarg_1));
    tmil.Append(Instruction.Create(OpCodes.Stfld, tmWidth));
    tmil.Append(Instruction.Create(OpCodes.Ldarg_0));
    tmil.Append(Instruction.Create(OpCodes.Ldarg_2));
    tmil.Append(Instruction.Create(OpCodes.Stfld, tmHeight));
    tmil.Append(Instruction.Create(OpCodes.Ret));
    tilemap.Methods.Add(tmCtor);
    mod.Types.Add(tilemap);

    var worldGen = AddType(mod, "Terraria", "WorldGen");
    var clearWorld = new MethodDefinition("clearWorld", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    clearWorld.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    worldGen.Methods.Add(clearWorld);

    // Main: SetDisplayMode, LoadContent, SkipAssemblyLoad, CaptureModeDisabled, WaveQuality, maxScreenW/H, tile, SampleHookable, UnpreparedMethod
    var main = AddType(mod, "Terraria", "Main");
    main.Fields.Add(new FieldDefinition("SkipAssemblyLoad", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Boolean));
    main.Fields.Add(new FieldDefinition("CaptureModeDisabled", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Boolean));
    main.Fields.Add(new FieldDefinition("WaveQuality", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Int32));
    main.Fields.Add(new FieldDefinition("maxScreenW", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Int32));
    main.Fields.Add(new FieldDefinition("maxScreenH", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Int32));
    main.Fields.Add(new FieldDefinition("maxTilesX", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Int32));
    main.Fields.Add(new FieldDefinition("maxTilesY", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Int32));
    main.Fields.Add(new FieldDefinition("tile", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, tilemap));
    var loadContent = new MethodDefinition("LoadContent", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    loadContent.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    main.Methods.Add(loadContent);
    var lastW = new FieldDefinition("LastWidth", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Int32);
    var lastH = new FieldDefinition("LastHeight", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Int32);
    var lastFs = new FieldDefinition("LastFullscreen", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Boolean);
    main.Fields.Add(lastW);
    main.Fields.Add(lastH);
    main.Fields.Add(lastFs);
    var setDisplay = new MethodDefinition("SetDisplayMode", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    setDisplay.Parameters.Add(new ParameterDefinition("width", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.Int32));
    setDisplay.Parameters.Add(new ParameterDefinition("height", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.Int32));
    setDisplay.Parameters.Add(new ParameterDefinition("fullscreen", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.Boolean));
    var dil = setDisplay.Body.GetILProcessor();
    dil.Append(Instruction.Create(OpCodes.Ldarg_0));
    dil.Append(Instruction.Create(OpCodes.Stsfld, lastW));
    dil.Append(Instruction.Create(OpCodes.Ldarg_1));
    dil.Append(Instruction.Create(OpCodes.Stsfld, lastH));
    dil.Append(Instruction.Create(OpCodes.Ldarg_2));
    dil.Append(Instruction.Create(OpCodes.Stsfld, lastFs));
    dil.Append(Instruction.Create(OpCodes.Ret));
    main.Methods.Add(setDisplay);

    var hookable = new MethodDefinition("SampleHookable", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Int32);
    hookable.Parameters.Add(new ParameterDefinition("x", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.Int32));
    hookable.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldarg_0));
    hookable.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldc_I4_5));
    hookable.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Add));
    hookable.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    main.Methods.Add(hookable);

    var unprepared = new MethodDefinition("UnpreparedMethod", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Int32);
    unprepared.Parameters.Add(new ParameterDefinition("x", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.Int32));
    unprepared.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldarg_0));
    unprepared.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    main.Methods.Add(unprepared);

    // PlayerInput.MouseInput
    var playerInput = AddType(mod, "Terraria.GameInput", "PlayerInput");
    var mouseInput = new MethodDefinition("MouseInput", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    mouseInput.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    playerInput.Methods.Add(mouseInput);

    // MonoModHooks.Add & Modify
    var mmh = mod.GetType("Terraria.ModLoader.MonoModHooks")!;
    var mmhAdd = new MethodDefinition("Add", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    mmhAdd.Parameters.Add(new ParameterDefinition("orig", Mono.Cecil.ParameterAttributes.None, mod.ImportReference(typeof(MethodBase))));
    mmhAdd.Parameters.Add(new ParameterDefinition("hook", Mono.Cecil.ParameterAttributes.None, mod.ImportReference(typeof(Delegate))));
    mmhAdd.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "unpatched-add"));
    mmhAdd.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Newobj, invalidOpCtor));
    mmhAdd.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Throw));
    mmh.Methods.Add(mmhAdd);

    var mmhMod = new MethodDefinition("Modify", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Void);
    mmhMod.Parameters.Add(new ParameterDefinition("orig", Mono.Cecil.ParameterAttributes.None, mod.ImportReference(typeof(MethodBase))));
    mmhMod.Parameters.Add(new ParameterDefinition("callback", Mono.Cecil.ParameterAttributes.None, mod.ImportReference(typeof(Delegate))));
    mmhMod.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "unpatched-modify"));
    mmhMod.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Newobj, invalidOpCtor));
    mmhMod.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Throw));
    mmh.Methods.Add(mmhMod);

    asm.Write(outputPath);
}

static void CreateFixtureReLogic(string outputPath)
{
    var asm = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("ReLogic", new Version(1, 0, 0, 0)), "ReLogic.dll", ModuleKind.Dll);
    var mod = asm.MainModule;
    var objCtor = mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!);
    var invalidOpCtor = mod.ImportReference(typeof(InvalidOperationException).GetConstructor(new[] { typeof(string) })!);

    var winSvc = AddType(mod, "ReLogic.OS.OSX", "WindowService");
    AddDefaultCtor(winSvc, objCtor);
    var setIcon = new MethodDefinition("SetIcon", Mono.Cecil.MethodAttributes.Public, mod.TypeSystem.Void);
    setIcon.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "SetIcon-unpatched"));
    setIcon.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Newobj, invalidOpCtor));
    setIcon.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Throw));
    winSvc.Methods.Add(setIcon);

    var clip = AddType(mod, "ReLogic.OS.OSX", "Clipboard");
    AddDefaultCtor(clip, objCtor);
    var getClip = new MethodDefinition("GetClipboard", Mono.Cecil.MethodAttributes.Public, mod.TypeSystem.String);
    getClip.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldstr, "bad"));
    getClip.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    clip.Methods.Add(getClip);
    var setClip = new MethodDefinition("SetClipboard", Mono.Cecil.MethodAttributes.Public, mod.TypeSystem.Void);
    setClip.Parameters.Add(new ParameterDefinition("text", Mono.Cecil.ParameterAttributes.None, mod.TypeSystem.String));
    setClip.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    clip.Methods.Add(setClip);

    var ime = AddType(mod, "ReLogic.Localization.IME", "PlatformIme");
    AddDefaultCtor(ime, objCtor);
    var enable = new MethodDefinition("Enable", Mono.Cecil.MethodAttributes.Public, mod.TypeSystem.Void);
    enable.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    ime.Methods.Add(enable);
    var disable = new MethodDefinition("Disable", Mono.Cecil.MethodAttributes.Public, mod.TypeSystem.Void);
    disable.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    ime.Methods.Add(disable);

    asm.Write(outputPath);
}

static void CreateFixtureRuntimeDetour(string outputPath)
{
    var asm = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("MonoMod.RuntimeDetour", new Version(25, 4, 0, 0)), "MonoMod.RuntimeDetour.dll", ModuleKind.Dll);
    var mod = asm.MainModule;
    var objCtor = mod.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!);

    foreach (string typeName in new[] { "Hook", "ILHook", "NativeHook" })
    {
        var type = AddType(mod, "MonoMod.RuntimeDetour", typeName);
        var finField = new FieldDefinition("FinalizerRan", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, mod.TypeSystem.Boolean);
        type.Fields.Add(finField);
        AddDefaultCtor(type, objCtor);

        var finalize = new MethodDefinition(
            "Finalize",
            Mono.Cecil.MethodAttributes.Family | Mono.Cecil.MethodAttributes.Virtual | Mono.Cecil.MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        var il = finalize.Body.GetILProcessor();
        il.Append(Instruction.Create(OpCodes.Ldc_I4_1));
        il.Append(Instruction.Create(OpCodes.Stsfld, finField));
        il.Append(Instruction.Create(OpCodes.Ret));
        type.Methods.Add(finalize);
    }

    asm.Write(outputPath);
}

static TypeDefinition AddType(ModuleDefinition mod, string ns, string name)
{
    var t = new TypeDefinition(ns, name, Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, mod.TypeSystem.Object);
    mod.Types.Add(t);
    return t;
}

static TypeDefinition AddEnum(ModuleDefinition mod, string ns, string name, params (string Label, int Value)[] values)
{
    var t = new TypeDefinition(ns, name, Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Sealed, mod.ImportReference(typeof(Enum)));
    t.Fields.Add(new FieldDefinition("value__", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.SpecialName | Mono.Cecil.FieldAttributes.RTSpecialName, mod.TypeSystem.Int32));
    foreach (var (label, val) in values)
    {
        t.Fields.Add(new FieldDefinition(
            label,
            Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static | Mono.Cecil.FieldAttributes.Literal | Mono.Cecil.FieldAttributes.HasDefault,
            t) { Constant = val });
    }
    mod.Types.Add(t);
    return t;
}

static void AddDefaultCtor(TypeDefinition type, MethodReference objCtor)
{
    var ctor = new MethodDefinition(
        ".ctor",
        Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.HideBySig | Mono.Cecil.MethodAttributes.SpecialName | Mono.Cecil.MethodAttributes.RTSpecialName,
        type.Module.TypeSystem.Void);
    ctor.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ldarg_0));
    ctor.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Call, objCtor));
    ctor.Body.GetILProcessor().Append(Instruction.Create(OpCodes.Ret));
    type.Methods.Add(ctor);
}

delegate int CustomOrig(int x);
delegate int CustomHook(CustomOrig orig, int x);

static class LazyBinder
{
    public static int InitCount;
    private static Func<int, int>? _chain;

    private static void Initialize()
    {
        InitCount++;
        ManagedHookSlot.For("Test::Compute(System.Int32)").BindPublished(
            (Func<int, int>)(x => x + 1),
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
        var c = Volatile.Read(ref _chain);
        return c is not null ? c(x) : x + 1;
    }
}

sealed class FixtureLoadContext(string dir) : AssemblyLoadContext(isCollectible: true)
{
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.Equals(assemblyName.Name, "MobileLauncher.Ios", StringComparison.OrdinalIgnoreCase))
        {
            return typeof(ManagedHookSlot).Assembly;
        }
        string candidate = Path.Combine(dir, assemblyName.Name + ".dll");
        return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
    }
}
