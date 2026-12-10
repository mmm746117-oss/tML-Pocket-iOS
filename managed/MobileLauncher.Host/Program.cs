using System.Runtime.InteropServices;
using System.Reflection;
using System.Runtime.Loader;
using MobileLauncher.Bootstrap.Platform;
using MobileLauncher.Host;

var gameRoot = Environment.GetEnvironmentVariable("TML_ANDROID_GAME_ROOT")
    ?? Directory.GetCurrentDirectory();
var cacheRoot = Environment.GetEnvironmentVariable("TML_ANDROID_CACHE")
    ?? Path.Combine(gameRoot, "cache");
var isIos = OperatingSystem.IsIOS() ||
    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TML_IOS"));
var isAndroid = OperatingSystem.IsAndroid() ||
    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANDROID_ROOT"));
var qualificationPhase = isIos
    ? Array.Find(args, arg => arg is "--ios-selftest" or "--ios-selftest-graphics" or "--ios-selftest-hooks")
    : null;
var isSelfTest = qualificationPhase is not null;
var isGamePreparation = isIos && args.Length > 0 && args[0] == "--ios-prepare-game";

[DllImport("main", EntryPoint = "tml_ios_runtime_checkpoint")]
static extern void IosCheckpoint([MarshalAs(UnmanagedType.LPUTF8Str)] string stage);
[DllImport("main", EntryPoint = "tml_ios_set_launch_error")]
static extern void IosSetLaunchError([MarshalAs(UnmanagedType.LPUTF8Str)] string message);
bool IsNoJitMode()
{
    if (!isIos) return false;
    if (Environment.GetEnvironmentVariable("TML_IOS_NOJIT") == "1") return true;
    var raw = Environment.GetEnvironmentVariable("DOTNET_InterpMode");
    return !string.IsNullOrWhiteSpace(raw) && raw != "0";
}

bool UseIosCecilPatcher()
{
    if (!isIos) return false;
    if (IsNoJitMode()) return true;
    return Environment.GetEnvironmentVariable("TML_IOS_NATIVE_MONOMOD") != "1";
}

if (isIos) IosCheckpoint("managed-host-entry");
Directory.CreateDirectory(cacheRoot);
RuntimeLogging.Initialize(gameRoot);
Environment.SetEnvironmentVariable("TML_ANDROID_FILES", gameRoot);

// The launcher ships its own mobile detour libraries, independently of the game package.
var compatibilityRoot = Path.Combine(AppContext.BaseDirectory, isIos ? "MonoMod.iOS" : "MonoMod.Android");
if (isIos && !Directory.Exists(compatibilityRoot))
{
    compatibilityRoot = AppContext.BaseDirectory;
}

Environment.SetEnvironmentVariable("MONOMOD_PATH", compatibilityRoot);
Assembly? ResolveLauncherAssembly(AssemblyLoadContext _, AssemblyName name)
{
    // When iOS Cecil pre-patching is active, let GameAssemblyResolver serve the Cecil-patched
    // MonoMod.RuntimeDetour.dll from cache before falling back to MonoMod.iOS.
    if (UseIosCecilPatcher() && !isSelfTest &&
        string.Equals(name.Name, "MonoMod.RuntimeDetour", StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    var path = Path.Combine(compatibilityRoot, name.Name + ".dll");
    return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
}
AssemblyLoadContext.Default.Resolving += ResolveLauncherAssembly;
try
{
    return RunHost();
}
finally
{
    AssemblyLoadContext.Default.Resolving -= ResolveLauncherAssembly;
}

int RunHost()
{
    Assembly? iosAssembly = null;
    try
    {
        if (isIos)
        {
            var iosPath = Path.Combine(AppContext.BaseDirectory, "MobileLauncher.Ios.dll");
            if (File.Exists(iosPath))
            {
                IosCheckpoint("managed-platform-setup");
                iosAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(iosPath);
                iosAssembly.GetType("MobileLauncher.Ios.IosPlatformSetup", throwOnError: true)!
                    .GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)!
                    .Invoke(null, null);
            }
        }

        if (isSelfTest)
        {
            if (iosAssembly is null)
            {
                Console.Error.WriteLine("[MobileLauncher.Host] MobileLauncher.Ios.dll is missing.");
                return 2;
            }

            var selfTestResult = iosAssembly.GetType("MobileLauncher.Ios.IosSelfTest", throwOnError: true)!
                .GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, new object?[] { qualificationPhase });
            return selfTestResult is int code ? code : 2;
        }
    }
    catch (Exception exception)
    {
        if (isIos && !isSelfTest)
        {
            PreparedIosGameSession.Discard();
            IosSetLaunchError("iOS runtime setup failed: " + exception.GetBaseException().Message);
        }
        Console.Error.WriteLine("iOS platform setup / self-test failed: " + exception.ToString());
        return 1;
    }

    IAndroidBridge bridge = (isAndroid || isIos)
        ? new JniAndroidBridge(gameRoot, cacheRoot)
        : new NullAndroidBridge(gameRoot, cacheRoot);

    try
    {
        string? assemblyPath;
        string? contentRoot;
        var gameArgs = args;
        if (isIos)
        {
            if (args.Length < 3 || (args[0] != "--ios-game" && args[0] != "--ios-prepare-game"))
            {
                throw new InvalidOperationException("The iOS launcher did not pass the selected game paths.");
            }
            assemblyPath = args[1];
            contentRoot = args[2];
            gameArgs = args[3..];
        }
        else
        {
            assemblyPath = Environment.GetEnvironmentVariable("TML_TMODLOADER_ASSEMBLY");
            contentRoot = Environment.GetEnvironmentVariable("TML_ANDROID_CONTENT");
        }

        if (string.IsNullOrWhiteSpace(assemblyPath) || string.IsNullOrWhiteSpace(contentRoot) ||
            !File.Exists(assemblyPath) || !Directory.Exists(Path.Combine(contentRoot, "Images")))
        {
            throw new InvalidOperationException("The imported tModLoader or Terraria package is incomplete.");
        }

        if (isIos)
        {
            // The compatibility adapters read these values from the managed environment.
            Environment.SetEnvironmentVariable("TML_TMODLOADER_ASSEMBLY", assemblyPath);
            Environment.SetEnvironmentVariable("TML_ANDROID_CONTENT", contentRoot);
            Environment.SetEnvironmentVariable("TML_ANDROID_TERRARIA_ROOT", Directory.GetParent(contentRoot)?.FullName);
            IosCheckpoint("game-paths-validated");
            if (isGamePreparation)
            {
                if (iosAssembly is null)
                    throw new FileNotFoundException("MobileLauncher.Ios.dll is missing. The iOS support assembly must be loaded before preparing tModLoader.");
                IosCheckpoint("game-preparation-worker");
                PreparedIosGameSession.Prepare(assemblyPath, contentRoot, bridge, IsNoJitMode(), UseIosCecilPatcher(), iosAssembly);
                IosCheckpoint("game-preparation-stored");
                return 0;
            }
        }
        else
        {
            // The iOS launcher draws its startup overlay and records memory in native checkpoints.
            var gcInfo = GC.GetGCMemoryInfo();
            Console.WriteLine(
                "[MobileLauncher.Host] Launching game: assembly=" + assemblyPath + ", content=" + contentRoot + ", " +
                "noJit=False, cecilPatch=False, gcAvailMiB=" + (gcInfo.TotalAvailableMemoryBytes / (1024 * 1024)).ToString() + ", " +
                "gcHardLimit=" + (Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit") ?? "<auto>"));
            Console.Out.Flush();
            bridge.SetStartupStatus("正在进入游戏", "正在加载 tModLoader (RyuJIT)，等待游戏画面…", -1);
        }
        if (isIos) IosCheckpoint("game-bootstrap");
        var bootstrap = isIos
            ? PreparedIosGameSession.Take(assemblyPath, contentRoot, bridge, IsNoJitMode(), UseIosCecilPatcher())
            : new MobileLauncher.Bootstrap.GameBootstrap(bridge);
        return bootstrap.LaunchManagedGame(assemblyPath, gameArgs);
    }
    catch (Exception exception)
    {
        if (isIos)
        {
            PreparedIosGameSession.Discard();
            IosCheckpoint(isGamePreparation ? "game-preparation-exception" : "game-startup-exception");
            IosSetLaunchError((isGamePreparation ? "tModLoader preparation failed: " : "tModLoader startup failed: ") +
                exception.GetBaseException().Message);
        }
        Console.Error.WriteLine("Imported tModLoader startup failed: " + exception.ToString());
        if (!isIos) bridge.SetStartupStatus("Startup failed", exception.ToString(), 0);
        return 1;
    }
}
