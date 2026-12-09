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

if (args.Length is not (2 or 4) || args[0] != "--native-shim" ||
    (args.Length == 4 && args[2] != "--release-assembly"))
    throw new ArgumentException("Expected --native-shim PATH [--release-assembly PATH]");

var checkpoints = new Checkpoints(Path.GetFullPath(args[1]));
var root = Path.Combine(Path.GetTempPath(), "tml-preparation-integration-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    // Select the iOS compatibility branch; this remains an ordinary host .NET process.
    Environment.SetEnvironmentVariable("TML_IOS", "1");
    Environment.SetEnvironmentVariable("TML_IOS_NOJIT", "1");
    var source = WriteFixture(Path.Combine(root, "game"), "tModLoader");
    TestPreparation("synthetic", source, Path.Combine(root, "synthetic-cache"), checkpoints);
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

static void TestPreparation(string label, string source, string cache, Checkpoints checkpoints)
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
        AssertOrdered(stages, "game-prepare-cecil", "game-prepare-resolve-patcher", "game-prepare-invoke-patcher",
            "game-prepare-companions-relogic", "game-prepare-hash-tml", "game-prepare-tml-read",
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
        AssertOrdered(stages, "game-prepare-invoke-patcher", "game-prepare-cache-hit", "game-prepare-read-result", "game-preparation-ready");
        Assert(!stages.Contains("game-prepare-tml-read") && !stages.Contains("game-prepare-tml-write"),
            "A warm Bootstrap preparation must reuse the completed cache");
        Assert(bridge.Statuses.Count > 0 && bridge.Statuses[^1].Percent == 100, "Warm preparation lost its completion callback");
        Assert(sourceHash.SequenceEqual(Hash(source)), "Preparation modified the imported source assembly");
        Assert(!loadedPaths.Any(path => path == source || path.StartsWith(cache + Path.DirectorySeparatorChar, StringComparison.Ordinal)),
            "Preparation loaded an imported or prepared game assembly into the runtime");
        Console.WriteLine($"PASS {label}: real Bootstrap/support-assembly/patcher handoff, worker progress, verifier, cold/warm cache");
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
    using var resolver = new GameAssemblyResolver(game, AppContext.BaseDirectory, patched);
    var reused = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(existingName));
    Assert(ReferenceEquals(existing, reused), "Targeted name loading must preserve an already loaded companion");
    var fresh = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(newName));
    Assert(fresh.Location == patchedPath, "An unloaded companion must resolve from the prepared override directory");
    Console.WriteLine("PASS targeted companion lookup reuses loaded identity and prefers the prepared cache when absent");
}

static string WriteFixture(string directory, string name)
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
    string path = Path.Combine(directory, name + ".dll");
    assembly.Write(path);
    return path;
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
