using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using MobileLauncher.Bootstrap.Platform;
using MobileLauncher.Bootstrap.Runtime;
using MobileLauncher.Ios;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length == 2 && args[0] is "--verify-launcher-directory" or "--verify-ipa")
{
    try
    {
        if (args[0] == "--verify-ipa") StartupFormattingGuard.VerifyIpa(Path.GetFullPath(args[1]));
        else StartupFormattingGuard.VerifyDirectory(Path.GetFullPath(args[1]));
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine("Launcher formatting verification failed: " + error.Message);
        return 1;
    }
}

if (args.Length is not (2 or 4) || args[0] != "--native-shim" ||
    (args.Length == 4 && args[2] != "--release-assembly"))
    throw new ArgumentException("Expected --native-shim PATH [--release-assembly PATH], --verify-launcher-directory PATH, or --verify-ipa PATH");

StartupFormattingGuard.VerifyDirectory(AppContext.BaseDirectory);

var checkpoints = new Checkpoints(Path.GetFullPath(args[1]));
var root = Path.Combine(Path.GetTempPath(), "tml-preparation-integration-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    // Select the iOS compatibility branch; this remains an ordinary host .NET process.
    Environment.SetEnvironmentVariable("TML_IOS", "1");
    Environment.SetEnvironmentVariable("TML_IOS_NOJIT", "1");
    var game = Path.Combine(root, "game");
    var libraries = Path.Combine(game, "Libraries");
    var dependency = WriteModeFixture(Path.Combine(libraries, "vendor é", "音楽\nruntime"),
        "Preparation.ArbitraryDependency." + Guid.NewGuid().ToString("N"));
    var reLogic = WriteReLogicFixture(Path.Combine(libraries, "relogic", "1.0.0", "lib", "net8.0"));
    var referenceDirectory = Path.Combine(libraries, "000", "ref");
    Directory.CreateDirectory(referenceDirectory);
    File.WriteAllText(Path.Combine(referenceDirectory, "ReLogic.dll"), "reference-directory decoy must never be opened");
    var source = WriteFixture(game, "tModLoader", dependency);
    var prepared = TestPreparation("nested synthetic package", source, Path.Combine(root, "synthetic-cache"), checkpoints);
    VerifyNestedPreparation(prepared, reLogic);
    TestInventoryFailure(Path.Combine(root, "invalid-inventory"), checkpoints);
    TestCompanionNameResolution(Path.Combine(root, "companions"));
    if (args.Length == 4)
        TestPreparation("official release", Path.GetFullPath(args[3]), Path.Combine(root, "release-cache"), checkpoints);
    Console.WriteLine("ALL BOOTSTRAP PREPARATION INTEGRATION TESTS PASSED (host only).");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

static string TestPreparation(string label, string source, string cache, Checkpoints checkpoints)
{
    var sourceHash = Hash(source);
    var sourceVerifier = VerifierInstructions(source);
    var supportAssembly = typeof(IosNoJitPatcher).Assembly;
    var bridge = new PreparationBridge(Path.GetDirectoryName(source)!, cache, Environment.CurrentManagedThreadId);
    var loadedPaths = new ConcurrentBag<string>();
    AssemblyLoadEventHandler observe = (_, eventArgs) =>
    {
        if (!eventArgs.LoadedAssembly.IsDynamic) loadedPaths.Add(eventArgs.LoadedAssembly.Location);
    };
    AppDomain.CurrentDomain.AssemblyLoad += observe;
    try
    {
        checkpoints.Reset();
        var cold = new TmlLoaderEntrypoint();
        Task.Run(() => cold.PrepareIosAssemblies(source, bridge, supportAssembly)).GetAwaiter().GetResult();
        var stages = checkpoints.Read();
        AssertOrdered(stages, "game-prepare-library-inventory-begin", "game-prepare-library-inventory-ready",
            "game-prepare-cecil", "game-prepare-resolve-patcher", "game-prepare-invoke-patcher",
            "game-prepare-companions-relogic", "game-prepare-hash-tml", "game-prepare-runtime-check",
            "game-prepare-runtime-compat-complete", "game-prepare-tml-read",
            "game-prepare-tml-patch", "game-prepare-tml-write", "game-prepare-complete",
            "game-prepare-read-result", "game-preparation-ready");
        Assert(!stages.Contains("game-invoke-entry") && !stages.Contains("game-load-assembly"),
            "Preparation must stop before imported game code is loaded or entered");
        Assert(bridge.Statuses.Count > 0 && bridge.Statuses[^1].Percent == 100,
            "The real Bootstrap callback must deliver completion to the native-facing bridge");
        Assert(bridge.Statuses.All(s => !string.IsNullOrWhiteSpace(s.Detail)), "Progress descriptions must be nonempty");
        string prepared = Directory.GetFiles(cache, Path.GetFileName(source), SearchOption.AllDirectories).Single();
        Assert(File.Exists(Path.Combine(Path.GetDirectoryName(prepared)!, ".ready")), "Preparation did not publish its cache");
        Assert(sourceVerifier.SequenceEqual(VerifierInstructions(prepared)), "Bootstrap preparation changed the installation verifier");

        checkpoints.Reset();
        bridge.Statuses.Clear();
        var warm = new TmlLoaderEntrypoint();
        Task.Run(() => warm.PrepareIosAssemblies(source, bridge, supportAssembly)).GetAwaiter().GetResult();
        stages = checkpoints.Read();
        AssertOrdered(stages, "game-prepare-library-inventory-begin", "game-prepare-library-inventory-ready",
            "game-prepare-invoke-patcher", "game-prepare-cache-hit", "game-prepare-read-result", "game-preparation-ready");
        Assert(!stages.Contains("game-prepare-tml-read") && !stages.Contains("game-prepare-tml-write"),
            "A warm Bootstrap preparation must reuse the completed cache");
        Assert(bridge.Statuses.Count > 0 && bridge.Statuses[^1].Percent == 100, "Warm preparation lost its completion callback");
        Assert(sourceHash.SequenceEqual(Hash(source)), "Preparation modified the imported source assembly");
        string libraryPrefix = Path.Combine(Path.GetDirectoryName(source)!, "Libraries") + Path.DirectorySeparatorChar;
        Assert(!loadedPaths.Any(path => path == source || path.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            path.StartsWith(libraryPrefix, StringComparison.Ordinal)),
            "Preparation loaded an imported, nested dependency or prepared game assembly into the runtime");
        Console.WriteLine($"PASS {label}: native inventory, real Bootstrap/patcher handoff, worker progress, verifier, cold/warm cache, no game assembly loads");
        return prepared;
    }
    finally
    {
        AppDomain.CurrentDomain.AssemblyLoad -= observe;
    }
}

static void TestCompanionNameResolution(string root)
{
    string game = Path.Combine(root, "game");
    string patched = Path.Combine(root, "patched");
    string existingName = "Preparation.Existing." + Guid.NewGuid().ToString("N");
    string originalPath = WriteFixture(game, existingName);
    WriteFixture(patched, existingName); // Same identity, different MVID, as with a patched companion.
    var existing = AssemblyLoadContext.Default.LoadFromAssemblyPath(originalPath);
    string newName = "Preparation.New." + Guid.NewGuid().ToString("N");
    WriteFixture(game, newName);
    string patchedPath = WriteFixture(patched, newName);
    using var resolver = new GameAssemblyResolver(game, AppContext.BaseDirectory, patched, []);
    var reused = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(existingName));
    Assert(ReferenceEquals(existing, reused), "Targeted name loading must preserve an already loaded companion");
    var fresh = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(newName));
    Assert(fresh.Location == patchedPath, "An unloaded companion must resolve from the prepared override directory");
    Console.WriteLine("PASS targeted companion lookup reuses loaded identity and prefers the prepared cache when absent");
}

static string WriteFixture(string directory, string name, string? dependencyPath = null)
{
    Directory.CreateDirectory(directory);
    using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0, 0, 0)),
        name + ".dll", ModuleKind.Dll);
    var module = assembly.MainModule;
    var launch = new TypeDefinition("Terraria", "MonoLaunch", Mono.Cecil.TypeAttributes.Public, module.TypeSystem.Object);
    var method = new MethodDefinition("get_NativePlatformDir", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
        module.TypeSystem.String);
    method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "Windows"));
    method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
    launch.Methods.Add(method);
    module.Types.Add(launch);
    var verifier = new TypeDefinition("Terraria.ModLoader.Engine", "InstallVerifier", Mono.Cecil.TypeAttributes.Public, module.TypeSystem.Object);
    var check = new MethodDefinition("IsValid", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Boolean);
    check.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
    check.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
    verifier.Methods.Add(check);
    module.Types.Add(verifier);
    if (dependencyPath is not null)
    {
        // Force Cecil to resolve an arbitrary library from its native-inventory
        // search directories while rewriting the SocialAPI nullable-enum argument.
        using var dependency = AssemblyDefinition.ReadAssembly(dependencyPath);
        var mode = module.ImportReference(dependency.MainModule.GetType("PreparationFixture.Mode"));
        var nullableMode = new GenericInstanceType(module.ImportReference(typeof(Nullable<>)));
        nullableMode.GenericArguments.Add(mode);
        var social = new TypeDefinition("Terraria.Social", "SocialAPI", Mono.Cecil.TypeAttributes.Public, module.TypeSystem.Object);
        var initialize = new MethodDefinition("Initialize", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
            module.TypeSystem.Void);
        initialize.Parameters.Add(new ParameterDefinition("mode", Mono.Cecil.ParameterAttributes.None, nullableMode));
        initialize.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        social.Methods.Add(initialize);
        module.Types.Add(social);
    }
    string path = Path.Combine(directory, name + ".dll");
    assembly.Write(path);
    return path;
}

static string WriteModeFixture(string directory, string name)
{
    Directory.CreateDirectory(directory);
    using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0, 0, 0)),
        name + ".dll", ModuleKind.Dll);
    var module = assembly.MainModule;
    var mode = new TypeDefinition("PreparationFixture", "Mode",
        Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Sealed, module.ImportReference(typeof(Enum)));
    mode.Fields.Add(new FieldDefinition("value__", Mono.Cecil.FieldAttributes.Public |
        Mono.Cecil.FieldAttributes.SpecialName | Mono.Cecil.FieldAttributes.RTSpecialName, module.TypeSystem.Int32));
    mode.Fields.Add(new FieldDefinition("None", Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static |
        Mono.Cecil.FieldAttributes.Literal | Mono.Cecil.FieldAttributes.HasDefault, mode) { Constant = 23 });
    module.Types.Add(mode);
    string path = Path.Combine(directory, name + ".dll");
    assembly.Write(path);
    return path;
}

static string WriteReLogicFixture(string directory)
{
    Directory.CreateDirectory(directory);
    using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("ReLogic", new Version(1, 0, 0, 0)),
        "ReLogic.dll", ModuleKind.Dll);
    var module = assembly.MainModule;
    var window = new TypeDefinition("ReLogic.OS.OSX", "WindowService", Mono.Cecil.TypeAttributes.Public, module.TypeSystem.Object);
    var setIcon = new MethodDefinition("SetIcon", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static,
        module.TypeSystem.Void);
    setIcon.Body.Instructions.Add(Instruction.Create(OpCodes.Ldstr, "unpatched-window-icon"));
    setIcon.Body.Instructions.Add(Instruction.Create(OpCodes.Pop));
    setIcon.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
    window.Methods.Add(setIcon);
    module.Types.Add(window);
    string path = Path.Combine(directory, "ReLogic.dll");
    assembly.Write(path);
    return path;
}

static void VerifyNestedPreparation(string prepared, string originalReLogic)
{
    using var tml = ModuleDefinition.ReadModule(prepared);
    var social = tml.GetType("Terraria.Social.SocialAPI").Methods.Single(m => m.Name == "Initialize");
    Assert(social.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldc_I4 && i.Operand is int value && value == 23),
        "Cecil did not resolve the arbitrary nested dependency and use its enum constant");
    string patchedReLogic = Path.Combine(Path.GetDirectoryName(prepared)!, "ReLogic.dll");
    Assert(File.Exists(patchedReLogic), "The nested ReLogic library was not prepared");
    using var original = ModuleDefinition.ReadModule(originalReLogic);
    using var rewritten = ModuleDefinition.ReadModule(patchedReLogic);
    var originalIcon = original.GetType("ReLogic.OS.OSX.WindowService").Methods.Single(m => m.Name == "SetIcon");
    var rewrittenIcon = rewritten.GetType("ReLogic.OS.OSX.WindowService").Methods.Single(m => m.Name == "SetIcon");
    Assert(originalIcon.Body.Instructions.Count == 3 && rewrittenIcon.Body.Instructions.Count == 1 &&
        rewrittenIcon.Body.Instructions[0].OpCode == OpCodes.Ret,
        "The real nested ReLogic companion must be patched without changing its imported source");
    Console.WriteLine("PASS nested ReLogic and arbitrary dependency resolution through the native inventory, including UTF-8/newline paths");
}

static void TestInventoryFailure(string root, Checkpoints checkpoints)
{
    var source = WriteFixture(root, "tModLoader");
    File.WriteAllText(Path.Combine(root, "Libraries"), "not a directory");
    var bridge = new PreparationBridge(root, Path.Combine(root, "cache"), Environment.CurrentManagedThreadId);
    checkpoints.Reset();
    bool failed = false;
    try
    {
        var entrypoint = new TmlLoaderEntrypoint();
        Task.Run(() => entrypoint.PrepareIosAssemblies(source, bridge, typeof(IosNoJitPatcher).Assembly)).GetAwaiter().GetResult();
    }
    catch (IOException error)
    {
        failed = error.Message.Contains("inventory", StringComparison.OrdinalIgnoreCase);
    }
    Assert(failed, "A native inventory error must reach the caller instead of publishing an empty inventory");
    var stages = checkpoints.Read();
    Assert(stages.Contains("game-prepare-library-inventory-begin") &&
        !stages.Contains("game-prepare-library-inventory-ready") && !stages.Contains("game-prepare-invoke-patcher"),
        "Inventory failure must stop before patching or readiness");
    Console.WriteLine("PASS native inventory failure stops preparation with a readable error");
}

static byte[] Hash(string path)
{
    using var stream = File.OpenRead(path);
    return SHA256.HashData(stream);
}

static string[] VerifierInstructions(string path)
{
    using var module = ModuleDefinition.ReadModule(path);
    var verifier = module.GetType("Terraria.ModLoader.Engine.InstallVerifier")
        ?? throw new InvalidDataException("No installation-verifier fixture was found");
    return verifier.Methods.Where(m => m.HasBody)
        .SelectMany(m => m.Body.Instructions.Select(i => $"{m.FullName} {i}")).ToArray();
}

static void AssertOrdered(IReadOnlyList<string> actual, params string[] expected)
{
    int last = -1;
    foreach (var stage in expected)
    {
        int index = actual.ToList().IndexOf(stage);
        Assert(index > last, $"Missing or out-of-order native checkpoint: {stage}; got {string.Join(", ", actual)}");
        last = index;
    }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class Checkpoints
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ResetFunction();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CountFunction();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint AtFunction(int index);
    private readonly ResetFunction _reset;
    private readonly CountFunction _count;
    private readonly AtFunction _at;

    public Checkpoints(string path)
    {
        nint handle = NativeLibrary.Load(path);
        NativeLibrary.SetDllImportResolver(typeof(TmlLoaderEntrypoint).Assembly,
            (name, _, _) => name == "main" ? handle : nint.Zero);
        NativeLibrary.SetDllImportResolver(typeof(IosNoJitPatcher).Assembly,
            (name, _, _) => name == "main" ? handle : nint.Zero);
        _reset = Marshal.GetDelegateForFunctionPointer<ResetFunction>(NativeLibrary.GetExport(handle, "tml_test_reset_checkpoints"));
        _count = Marshal.GetDelegateForFunctionPointer<CountFunction>(NativeLibrary.GetExport(handle, "tml_test_checkpoint_count"));
        _at = Marshal.GetDelegateForFunctionPointer<AtFunction>(NativeLibrary.GetExport(handle, "tml_test_checkpoint_at"));
    }

    public void Reset() => _reset();
    public string[] Read() => Enumerable.Range(0, _count()).Select(i => Marshal.PtrToStringUTF8(_at(i))!).ToArray();
}

sealed class PreparationBridge(string files, string cache, int mainThread) : IAndroidBridge
{
    public string FilesDirectory { get; } = files;
    public string CacheDirectory { get; } = cache;
    public AndroidEventQueue Events { get; } = new();
    public List<(string Detail, int Percent)> Statuses { get; } = [];
    public void SetStartupStatus(string title, string detail, int progressPercent = -1)
    {
        if (Environment.CurrentManagedThreadId == mainThread)
            throw new InvalidOperationException("Preparation callback unexpectedly ran on the caller's UI thread");
        Statuses.Add((detail, progressPercent));
    }

    private static Exception Unexpected() => new InvalidOperationException("Preparation called a game/UI bridge operation");
    public void RunOnUiThread(Action action) => throw Unexpected();
    public bool OpenUrl(string url) => throw Unexpected();
    public string? GetClipboardText() => throw Unexpected();
    public void SetClipboardText(string text) => throw Unexpected();
    public void SetOrientation(bool landscape) => throw Unexpected();
    public bool TryGetDisplaySize(out int width, out int height) => throw Unexpected();
    public void SetFullscreen(bool fullscreen) => throw Unexpected();
    public void SetImeVisible(bool visible) => throw Unexpected();
    public void ShowToast(string message, bool longDuration = false) => throw Unexpected();
    public void HideStartupStatus() => throw Unexpected();
    public bool HasPermission(string permission) => throw Unexpected();
    public void RequestPermission(string permission, int requestCode) => throw Unexpected();
    public ValueTask<string?> PromptTextAsync(string title, bool password, CancellationToken cancellationToken = default) => throw Unexpected();
    public void PumpEvents() => throw Unexpected();
}
