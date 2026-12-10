using System.Reflection;
using System.Runtime;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace MobileLauncher.Ios;

/// <summary>
/// Static runtime bridge called directly from Cecil-patched tModLoader/ReLogic assemblies
/// in iOS No-JIT (interpreter) mode, eliminating all MonoMod bootstrap detours.
/// </summary>
public static class IosNoJitBridge
{
    public delegate void DisplayModeResolver(ref int width, ref int height, ref bool fullscreen);

    private const BindingFlags Flags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    private static Assembly? _gameAssembly;
    private static string? _contentRoot;
    private static string? _originalGameDir;
    private static Action<string>? _openUrl;
    private static Action<string>? _showToast;
    private static Func<string?>? _getClipboard;
    private static Action<string>? _setClipboard;
    private static Action<bool>? _setImeVisible;
    private static Action? _pumpEvents;
    private static Action? _hideStartupStatus;
    private static DisplayModeResolver? _resolveDisplayMode;
    private static bool _warnedMapShrink;
    private static bool _maxScreenRaised;
    private static bool _startupHidden;

    // Cached reflection handles for Terraria.Main mapTarget Jetsam cleanup.
    private static FieldInfo? _clearMapField;
    private static FieldInfo? _mapTargetField;
    private static FieldInfo? _initMapField;
    private static FieldInfo? _maxTilesXField;
    private static FieldInfo? _maxTilesYField;
    private static FieldInfo? _textureMaxWidthField;
    private static FieldInfo? _textureMaxHeightField;
    private static bool _mapFieldsResolved;

    // Cached reflection handles for lightweight No-JIT touch scene & keyboard sync.
    private static FieldInfo? _gameMenuField;
    private static FieldInfo? _inFancyUiField;
    private static FieldInfo? _playerInventoryField;
    private static FieldInfo? _drawingPlayerChatField;
    private static FieldInfo? _editSignField;
    private static FieldInfo? _editChestField;
    private static FieldInfo? _writingTextField;
    private static PropertyInfo? _writingTextProp;
    private static bool _sceneFieldsResolved;
    private static int _pumpFrameCounter;
    private static int _lastTouchScene = -2;
    private static bool _lastWritingText;
    private static bool _nativeOverlayUnavailable;
    private static bool _nativeTouchFrameUnavailable;

    public static void Configure(
        string contentRoot,
        string originalGameDir,
        Action<string>? openUrl,
        Action<string>? showToast,
        Func<string?>? getClipboard,
        Action<string>? setClipboard,
        Action<bool>? setImeVisible,
        Action? pumpEvents,
        DisplayModeResolver? resolveDisplayMode)
    {
        _contentRoot = contentRoot;
        _originalGameDir = originalGameDir;
        _openUrl = openUrl;
        _showToast = showToast;
        _getClipboard = getClipboard;
        _setClipboard = setClipboard;
        _setImeVisible = setImeVisible;
        _pumpEvents = pumpEvents;
        _hideStartupStatus = null;
        _resolveDisplayMode = resolveDisplayMode;
        _warnedMapShrink = false;
        _maxScreenRaised = false;
        _startupHidden = false;
        _mapFieldsResolved = false;
        _sceneFieldsResolved = false;
        _pumpFrameCounter = 0;
        _lastTouchScene = -2;
        _lastWritingText = false;
        _nativeOverlayUnavailable = false;
        _nativeTouchFrameUnavailable = false;
    }

    public static void SetHideStartupStatus(Action? hideStartupStatus)
    {
        _hideStartupStatus = hideStartupStatus;
        _startupHidden = false;
    }

    public static void AttachGameAssembly(Assembly gameAssembly)
    {
        _gameAssembly = gameAssembly ?? throw new ArgumentNullException(nameof(gameAssembly));
        _mapFieldsResolved = false;
        _sceneFieldsResolved = false;
    }

    public static void Reset()
    {
        TrySetNativeTouchScene(-1);
        _gameAssembly = null;
        _contentRoot = null;
        _originalGameDir = null;
        _openUrl = null;
        _showToast = null;
        _getClipboard = null;
        _setClipboard = null;
        _setImeVisible = null;
        _pumpEvents = null;
        _hideStartupStatus = null;
        _resolveDisplayMode = null;
        _maxScreenRaised = false;
        _startupHidden = false;
        _mapFieldsResolved = false;
        _sceneFieldsResolved = false;
        _lastTouchScene = -2;
        _lastWritingText = false;
        _clearMapField = null;
        _mapTargetField = null;
        _initMapField = null;
        _maxTilesXField = null;
        _maxTilesYField = null;
        _textureMaxWidthField = null;
        _textureMaxHeightField = null;
        _gameMenuField = null;
        _inFancyUiField = null;
        _playerInventoryField = null;
        _drawingPlayerChatField = null;
        _editSignField = null;
        _editChestField = null;
        _writingTextField = null;
        _writingTextProp = null;
    }

    public static void SteamedWrapsInitialize()
    {
        var workshop = _gameAssembly?.GetType("Terraria.Social.Steam.SteamedWraps", throwOnError: false);
        if (workshop is null)
        {
            return;
        }

        foreach (string propName in new[] { "SteamClient", "SteamAvailable" })
        {
            workshop.GetProperty(propName, Flags)?.SetValue(null, false);
        }

        workshop.GetMethod("InitializeModTags", Flags, null, Type.EmptyTypes, null)?.Invoke(null, null);
        Console.WriteLine("[iOS No-JIT] Offline workshop metadata initialized; desktop Steam API disabled.");
    }

    public static string ResolveImportedTerrariaExecutable(
        string versionedExeName, string vanillaExeName, out string detectionDetails)
    {
        detectionDetails = "Imported Windows installation; upstream offline executable hash verification";
        if (string.IsNullOrWhiteSpace(_contentRoot))
            throw new InvalidOperationException("No Terraria Content directory configured for installation verification.");

        string content = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_contentRoot));
        if (!Directory.Exists(content) || !Directory.Exists(Path.Combine(content, "Images")))
            throw new DirectoryNotFoundException("The imported Terraria Content/Images directory is missing: " + content);

        string installation = Path.GetDirectoryName(content)
            ?? throw new InvalidOperationException("The imported Terraria Content directory has no installation parent.");
        foreach (string name in new[] { versionedExeName, vanillaExeName })
        {
            if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) ||
                name.Contains('/') || name.Contains('\\') || !name.EndsWith(".exe", StringComparison.Ordinal))
                throw new InvalidOperationException("The imported tModLoader executable verification filename is invalid.");
        }

        // Preserve upstream's versioned-backup precedence. CheckGoG creates that
        // backup after the first successful check, and verifies its bytes again
        // on every later launch. Never probe the working directory or Steam.
        foreach (string name in new[] { versionedExeName, vanillaExeName })
        {
            string candidate = Path.Combine(installation, name);
            if (!File.Exists(candidate)) continue;
            Console.WriteLine("[iOS No-JIT] Verifying imported Windows Terraria executable without execution: " + candidate);
            return candidate;
        }

        throw new FileNotFoundException(
            "Terraria.exe is missing beside the imported Content directory. Import your existing complete Windows Terraria ZIP, including Terraria.exe and Content.",
            Path.Combine(installation, vanillaExeName));
    }

    public static void InitTMLContentManager(object? mainInstance)
    {
        if (mainInstance is null)
        {
            return;
        }

        var game = _gameAssembly ?? mainInstance.GetType().Assembly;
        var contentDirectory = _contentRoot ?? Environment.GetEnvironmentVariable("TML_ANDROID_CONTENT");
        if (string.IsNullOrWhiteSpace(contentDirectory))
        {
            throw new InvalidOperationException("No Terraria Content directory configured for iOS No-JIT mode.");
        }

        var mainType = game.GetType("Terraria.Main", throwOnError: false);
        if (mainType?.GetField("dedServ", Flags)?.GetValue(null) is true)
        {
            return;
        }

        var contentProperty = mainInstance.GetType().GetProperty("Content", Flags)
            ?? throw new NotSupportedException("Terraria.Main has no Content manager property.");
        var previous = contentProperty.GetValue(mainInstance)
            ?? throw new NotSupportedException("Terraria.Main Content manager has not been initialized.");
        var provider = previous.GetType().GetProperty("ServiceProvider", Flags)!.GetValue(previous);
        var managerType = game.GetType("Terraria.ModLoader.Engine.TMLContentManager", throwOnError: true)!;

        // Check tML's own override Content directory (original install dir first, then CWD).
        string? localOverrideDir = null;
        if (!string.IsNullOrWhiteSpace(_originalGameDir))
        {
            string candidate = Path.Combine(_originalGameDir, "Content");
            if (Directory.Exists(Path.Combine(candidate, "Images")))
            {
                localOverrideDir = Path.GetFullPath(candidate);
            }
        }
        if (localOverrideDir is null)
        {
            string cwdCandidate = Path.GetFullPath("Content");
            if (Directory.Exists(Path.Combine(cwdCandidate, "Images")))
            {
                localOverrideDir = cwdCandidate;
            }
        }

        object? overrides = localOverrideDir is not null
            ? Activator.CreateInstance(managerType, Flags, null, new[] { provider, localOverrideDir, null }, null)
            : null;
        var manager = Activator.CreateInstance(
            managerType, Flags, null, new[] { provider, Path.GetFullPath(contentDirectory), overrides }, null);
        contentProperty.SetValue(mainInstance, manager);
    }

    public static void OpenToUrl(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            _openUrl?.Invoke(url);
        }
    }

    public static void OpenFolder(string? _)
    {
        _showToast?.Invoke("请使用启动器管理游戏文件");
    }

    public static void ResolveDisplayMode(ref int width, ref int height, ref bool fullscreen)
    {
        EnsureRetinaMaxScreenBounds();
        _resolveDisplayMode?.Invoke(ref width, ref height, ref fullscreen);
    }

    private static void EnsureRetinaMaxScreenBounds()
    {
        if (_maxScreenRaised)
        {
            return;
        }
        var mainType = _gameAssembly?.GetType("Terraria.Main", throwOnError: false);
        if (mainType is null)
        {
            return;
        }
        var maxW = mainType.GetField("maxScreenW", Flags);
        var maxH = mainType.GetField("maxScreenH", Flags);
        if (maxW?.GetValue(null) is int mw && mw < 3840)
        {
            maxW.SetValue(null, 3840);
        }
        if (maxH?.GetValue(null) is int mh && mh < 2160)
        {
            maxH.SetValue(null, 2160);
        }
        _maxScreenRaised = true;
    }

    private static void HideStartupStatusOnce()
    {
        if (_startupHidden)
        {
            return;
        }
        _startupHidden = true;
        try
        {
            _hideStartupStatus?.Invoke();
        }
        catch
        {
            // Non-fatal UI status dismissal.
        }
    }

    public static void PumpEvents()
    {
        _pumpEvents?.Invoke();

        // UIKit may deliver both ends of a quick tap while pumping its run loop.
        // Publish one native touch transition per game update before MouseInput
        // reads SDL state, so a press survives at least one input snapshot.
        BeginNativeTouchFrame();

        // Sync native UIKit No-JIT touch overlay scene & software keyboard every ~6 frames.
        if ((_pumpFrameCounter++ % 6) != 0)
        {
            return;
        }

        SyncTouchSceneAndIme();
    }

    public static void ThrowFatalExit(string? message, Exception? exception)
    {
        if (exception is not null)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "tModLoader fatal exit." : message);
    }

    public static void OnAfterLoadContent()
    {
        var mainType = _gameAssembly?.GetType("Terraria.Main", throwOnError: false);
        if (mainType is null)
        {
            return;
        }

        // Disable unsupported desktop PNG capture mode and apply smooth interpreter defaults.
        mainType.GetField("CaptureModeDisabled", Flags)?.SetValue(null, true);
        var waveQuality = mainType.GetField("WaveQuality", Flags);
        if (waveQuality is not null && waveQuality.FieldType == typeof(int))
        {
            waveQuality.SetValue(null, 0);
        }

        // Allow mobile Retina display resolutions without clamping below native size.
        EnsureRetinaMaxScreenBounds();
        HideStartupStatusOnce();

        Console.WriteLine("[iOS No-JIT] Applied Main.LoadContent defaults.");
    }

    /// <summary>
    /// Compacts LOH and resizes Main.tile to the actual world dimensions (maxTilesX+1 x maxTilesY+1)
    /// before WorldGen.clearWorld initializes TileData&lt;T&gt; arrays, avoiding 300+ MiB Large-world
    /// pinned LOH allocations when loading or generating Small/Medium worlds on iOS.
    /// </summary>
    public static void OnBeforeClearWorld()
    {
        var game = _gameAssembly;
        if (game is null)
        {
            return;
        }

        try
        {
            var mainType = game.GetType("Terraria.Main", throwOnError: false);
            var tileField = mainType?.GetField("tile", Flags);
            var maxXField = mainType?.GetField("maxTilesX", Flags);
            var maxYField = mainType?.GetField("maxTilesY", Flags);
            if (mainType is null || tileField is null || maxXField is null || maxYField is null)
            {
                return;
            }

            int maxX = (int)(maxXField.GetValue(null) ?? 0);
            int maxY = (int)(maxYField.GetValue(null) ?? 0);
            if (maxX <= 0 || maxY <= 0)
            {
                return;
            }

            ushort targetW = (ushort)Math.Clamp(maxX + 1, 1, ushort.MaxValue);
            ushort targetH = (ushort)Math.Clamp(maxY + 1, 1, ushort.MaxValue);
            object? currentTile = tileField.GetValue(null);
            int curW = currentTile is not null ? Convert.ToInt32(tileField.FieldType.GetField("Width", Flags)?.GetValue(currentTile) ?? 0) : 0;
            int curH = currentTile is not null ? Convert.ToInt32(tileField.FieldType.GetField("Height", Flags)?.GetValue(currentTile) ?? 0) : 0;

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            Console.WriteLine(
                "[iOS WorldMem] clearWorld: tile=" + curW.ToString() + "x" + curH.ToString() +
                " -> target=" + targetW.ToString() + "x" + targetH.ToString() +
                " (" + ((long)targetW * targetH).ToString() + " tiles)");

            if (curW != targetW || curH != targetH)
            {
                object? resized = Activator.CreateInstance(
                    tileField.FieldType,
                    Flags,
                    binder: null,
                    args: new object[] { targetW, targetH },
                    culture: null);
                if (resized is not null)
                {
                    tileField.SetValue(null, resized);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[iOS WorldMem] OnBeforeClearWorld skipped: " + ex.Message);
        }
    }

    public static void RequestImeVisible() => SetImeVisible(true);

    public static string GetClipboardText() => _getClipboard?.Invoke() ?? string.Empty;

    public static void SetClipboardText(string? text) => _setClipboard?.Invoke(text ?? string.Empty);

    public static void SetImeVisible(bool visible) => _setImeVisible?.Invoke(visible);

    public static void LogIgnoredError(string site, Exception? exception)
    {
        Console.WriteLine("[iOS No-JIT] Ignoring desktop-only " + site + " failure: " + exception?.Message);
    }

    public static void OnBeforeDrawToMap(object? mainInstance)
    {
        if (mainInstance is null)
        {
            return;
        }

        EnsureMapFields(mainInstance.GetType());
        if (_clearMapField?.GetValue(null) is not true)
        {
            return;
        }

        if (_mapTargetField?.GetValue(mainInstance) is Array mapTargets)
        {
            foreach (object? entry in mapTargets)
            {
                if (entry is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            Array.Clear(mapTargets);
        }

        if (_initMapField?.GetValue(null) is Array initMap)
        {
            Array.Clear(initMap);
        }
    }

    public static void OnAfterCheckMap(object? mainInstance, int i, int j)
    {
        if (mainInstance is null)
        {
            return;
        }

        EnsureMapFields(mainInstance.GetType());
        if (_mapTargetField?.GetValue(mainInstance) is not Array mapTargets ||
            mapTargets.Rank != 2 ||
            i < 0 || j < 0 ||
            i >= mapTargets.GetLength(0) || j >= mapTargets.GetLength(1))
        {
            return;
        }

        object? target = mapTargets.GetValue(i, j);
        if (target is null)
        {
            return;
        }

        int maxTilesX = (int)(_maxTilesXField?.GetValue(null) ?? 0);
        int maxTilesY = (int)(_maxTilesYField?.GetValue(null) ?? 0);
        int chunkW = (int)(_textureMaxWidthField?.GetValue(null) ?? 0);
        int chunkH = (int)(_textureMaxHeightField?.GetValue(null) ?? 0);
        if (maxTilesX <= 0 || maxTilesY <= 0 || chunkW <= 0 || chunkH <= 0)
        {
            return;
        }

        int expectedW = Math.Clamp(maxTilesX - (i * chunkW), 1, chunkW);
        int expectedH = Math.Clamp(maxTilesY - (j * chunkH), 1, chunkH);
        Type targetType = target.GetType();
        if (targetType.GetProperty("Width", Flags)?.GetValue(target) is not int currentW ||
            targetType.GetProperty("Height", Flags)?.GetValue(target) is not int currentH ||
            (currentW <= expectedW && currentH <= expectedH))
        {
            return;
        }

        try
        {
            object? graphicsDevice = targetType.GetProperty("GraphicsDevice", Flags)?.GetValue(target);
            object? format = targetType.GetProperty("Format", Flags)?.GetValue(target);
            object? depthFormat = targetType.GetProperty("DepthStencilFormat", Flags)?.GetValue(target);
            object? multiSample = targetType.GetProperty("MultiSampleCount", Flags)?.GetValue(target);
            object? usage = targetType.GetProperty("RenderTargetUsage", Flags)?.GetValue(target);
            if (graphicsDevice is null || format is null || depthFormat is null || multiSample is null || usage is null)
            {
                return;
            }

            object? resized = Activator.CreateInstance(
                targetType,
                new[] { graphicsDevice, expectedW, expectedH, false, format, depthFormat, multiSample, usage });
            if (resized is not null)
            {
                mapTargets.SetValue(resized, i, j);
                if (target is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            if (!_warnedMapShrink)
            {
                _warnedMapShrink = true;
                Console.WriteLine("[iOS No-JIT] Skipped mapTarget edge shrink: " + ex.Message);
            }
        }
    }

    private static void SyncTouchSceneAndIme()
    {
        if (!_sceneFieldsResolved)
        {
            var game = _gameAssembly;
            if (game is null)
            {
                return;
            }
            var mainType = game.GetType("Terraria.Main", throwOnError: false);
            _gameMenuField = mainType?.GetField("gameMenu", Flags);
            _inFancyUiField = mainType?.GetField("inFancyUI", Flags);
            _playerInventoryField = mainType?.GetField("playerInventory", Flags);
            _drawingPlayerChatField = mainType?.GetField("drawingPlayerChat", Flags);
            _editSignField = mainType?.GetField("editSign", Flags);
            _editChestField = mainType?.GetField("editChest", Flags);
            var playerInputType = game.GetType("Terraria.GameInput.PlayerInput", throwOnError: false);
            _writingTextField = playerInputType?.GetField("WritingText", Flags);
            _writingTextProp = playerInputType?.GetProperty("WritingText", Flags);
            _sceneFieldsResolved = true;
        }

        bool writingText =
            (_writingTextField?.GetValue(null) is true) ||
            (_writingTextProp?.GetValue(null) is true) ||
            (_drawingPlayerChatField?.GetValue(null) is true) ||
            (_editSignField?.GetValue(null) is true) ||
            (_editChestField?.GetValue(null) is true);
        if (writingText != _lastWritingText)
        {
            _lastWritingText = writingText;
            SetImeVisible(writingText);
        }

        if (_gameMenuField is null)
        {
            return;
        }

        bool inMenu = (_gameMenuField.GetValue(null) is true) || (_inFancyUiField?.GetValue(null) is true);
        bool inInventory = !inMenu && (_playerInventoryField?.GetValue(null) is true);
        int scene = inMenu ? 0 : (inInventory ? 1 : 2);
        if (scene != _lastTouchScene && TrySetNativeTouchScene(scene))
        {
            _lastTouchScene = scene;
        }
    }

    private static bool TrySetNativeTouchScene(int scene)
    {
        if (_nativeOverlayUnavailable)
        {
            return false;
        }
        try
        {
            return NativeSetNoJitTouchScene(scene) != 0;
        }
        catch (DllNotFoundException)
        {
            _nativeOverlayUnavailable = true;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            _nativeOverlayUnavailable = true;
            return false;
        }
    }

    private static void BeginNativeTouchFrame()
    {
        if (_nativeTouchFrameUnavailable)
        {
            return;
        }
        try
        {
            NativeBeginTouchFrame();
        }
        catch (DllNotFoundException)
        {
            _nativeTouchFrameUnavailable = true;
        }
        catch (EntryPointNotFoundException)
        {
            _nativeTouchFrameUnavailable = true;
        }
    }

    [DllImport("main", EntryPoint = "tml_ios_begin_touch_frame", CallingConvention = CallingConvention.Cdecl)]
    private static extern void NativeBeginTouchFrame();

    [DllImport("main", EntryPoint = "tml_ios_set_nojit_touch_scene")]
    private static extern int NativeSetNoJitTouchScene(int scene);

    private static void EnsureMapFields(Type mainType)
    {
        if (_mapFieldsResolved)
        {
            return;
        }

        _clearMapField = mainType.GetField("clearMap", Flags);
        _mapTargetField = mainType.GetField("mapTarget", Flags);
        _initMapField = mainType.GetField("initMap", Flags);
        _maxTilesXField = mainType.GetField("maxTilesX", Flags);
        _maxTilesYField = mainType.GetField("maxTilesY", Flags);
        _textureMaxWidthField = mainType.GetField("textureMaxWidth", Flags);
        _textureMaxHeightField = mainType.GetField("textureMaxHeight", Flags);
        _mapFieldsResolved = true;
    }
}
