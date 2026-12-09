using System.Reflection;
using System.Runtime.ExceptionServices;
using MobileLauncher.Bootstrap.Platform;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;

namespace MobileLauncher.Bootstrap.Compatibility;

/// <summary>Android adapters for unmodified tML/FNA release assemblies.</summary>
public sealed class ImportedGameCompatibility : IDisposable
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private readonly List<IDisposable> _hooks = new();
    private readonly Assembly _game;
    private readonly IAndroidBridge _bridge;
    private object? _ime;
    private string _composition = string.Empty;

    public ImportedGameCompatibility(Assembly game, IAndroidBridge bridge, bool needsPlatformAdapters)
    {
        _game = game;
        _bridge = bridge;
        try
        {
            if (!needsPlatformAdapters) return;

            var content = Environment.GetEnvironmentVariable("TML_ANDROID_CONTENT");
            if (string.IsNullOrWhiteSpace(content) || !Directory.Exists(Path.Combine(content, "Images")))
            {
                throw new InvalidOperationException("The imported Terraria Content directory is incomplete.");
            }

            // Keep the release installation verifier intact on iOS.
            if (!IsIosRuntime())
            {
                Patch("Terraria.ModLoader.Engine.InstallVerifier", "Startup", (_, _) =>
                {
                    var verifier = game.GetType("Terraria.ModLoader.Engine.InstallVerifier", true)!;
                    var distribution = verifier.GetField("DistributionPlatform", Flags)!;
                    distribution.SetValue(null, Enum.Parse(distribution.FieldType, "GoG"));
                    verifier.GetField("vanillaExePath", Flags)!.SetValue(null,
                        Path.Combine(Directory.GetParent(content)!.FullName, "Terraria.exe"));
                    Console.WriteLine("[ImportedGame] Using validated Terraria resources: " + content);
                    return null;
                }, required: true);
            }

            Patch("Terraria.Main", "InitTMLContentManager", (args, _) =>
            {
                ImportedContentManager.Configure(game, args[0]!, content);
                return null;
            }, required: true);

            ImportedMobileUi.Apply(game, content, _hooks);

            if (File.Exists(Path.Combine(content, "..", "conversion-report.json")) &&
                !File.Exists(Path.Combine(content, "Images", "logo_1.xnb")) &&
                !File.Exists(Path.Combine("Content", "Images", "logo_1.xnb")))
            {
                var splashLoader = Find(game, "Terraria.Initializers.AssetInitializer", "LoadSplashAssets")
                    ?? throw new MissingMethodException("Terraria.Initializers.AssetInitializer", "LoadSplashAssets");
                _hooks.Add(new ILHook(splashLoader, il =>
                {
                    var cursor = new ILCursor(il);
                    if (!cursor.TryGotoNext(MoveType.After, op => op.MatchLdstr(@"Images\logo_")) ||
                        !cursor.TryGotoNext(MoveType.After, op => op.MatchCall<string>(nameof(string.Concat))))
                    {
                        throw new InvalidOperationException("The tModLoader splash asset request has changed.");
                    }

                    // The legacy splash field is initialized but the game never reads it.
                    cursor.EmitDelegate<Func<string, string>>(_ => @"Images\SplashScreens\Splash_1");
                }));
            }

            // SocialMode.None still calls SteamedWraps.Initialize in desktop tML.
            // Preserve tag initialization while preventing its native SteamGameServer fallback.
            Patch("Terraria.Social.Steam.SteamedWraps", "Initialize", (_, _) =>
            {
                ImportedWorkshopCompatibility.Initialize(game.GetType("Terraria.Social.Steam.SteamedWraps", true)!);
                return null;
            });
            Patch("Terraria.Social.Steam.SteamedWraps", "TryInitViaGameServer", (_, _) => false);
            Patch("Terraria.Social.SocialAPI", "Initialize", (args, next) =>
            {
                var method = Find(game, "Terraria.Social.SocialAPI", "Initialize")!;
                var enumType = Nullable.GetUnderlyingType(method.GetParameters()[0].ParameterType)!;
                args[0] = Enum.Parse(enumType, "None");
                return next();
            }, required: true);
            Patch("Terraria.ModLoader.Core.ModOrganizer", "DetectAbnormalSteamWorkshopDownloads", (args, _) =>
            {
                args[0] = null;
                args[1] = string.Empty;
                args[2] = string.Empty;
                return string.Empty;
            });
            Patch("Terraria.Utils", "OpenToURL", (args, _) => { bridge.OpenUrl((string)args[0]!); return null; });
            Patch("Terraria.Utils", "OpenFolder", (_, _) => { bridge.ShowToast("请使用启动器管理游戏文件"); return null; });

            // The bundled touch patch is the single pointer adapter. This hook
            // only drains lifecycle/IME messages and must call the patched method.
            var mouseInput = Find(game, "Terraria.GameInput.PlayerInput", "MouseInput")
                ?? throw new NotSupportedException("This tML version is missing Android adapter target Terraria.GameInput.PlayerInput.MouseInput.");
            if (mouseInput.IsStatic && mouseInput.ReturnType == typeof(void) && mouseInput.GetParameters().Length == 0)
            {
                _hooks.Add(new Hook(mouseInput, (Action<Action>)OnMouseInput));
            }
            else
            {
                _hooks.Add(new RuntimeMethodHook(mouseInput, (_, next) =>
                {
                    PumpEvents();
                    return next();
                }));
            }

            string? renderResolutionEnv = Environment.GetEnvironmentVariable("TML_RENDER_RESOLUTION_PERCENT");
            bool autoRenderResolution = string.Equals(renderResolutionEnv, "auto", StringComparison.OrdinalIgnoreCase);
            _ = int.TryParse(renderResolutionEnv, out int renderPercent);
            bool fixed1080p = Environment.GetEnvironmentVariable("TML_FIXED_2400_1080") == "1";
            var mainType = game.GetType("Terraria.Main", throwOnError: true)!;
            var minWidth = mainType.GetField("minScreenW", Flags);
            var minHeight = mainType.GetField("minScreenH", Flags);
            var maxWidth = mainType.GetField("maxScreenW", Flags);
            var maxHeight = mainType.GetField("maxScreenH", Flags);
            int cachedMinW = -1;
            int cachedMinH = -1;
            int lastDisplayW = -1;
            int lastDisplayH = -1;
            int cachedScaledW = 0;
            int cachedScaledH = 0;
            bool fullscreenApplied = false;

            void ResolveAndroidDisplaySize(ref int width, ref int height, ref bool fullscreen)
            {
                if (bridge.TryGetDisplaySize(out var rawW, out var rawH))
                {
                    if (rawW != lastDisplayW || rawH != lastDisplayH)
                    {
                        if (cachedMinW < 0)
                        {
                            // Read lazily after Terraria.Main..cctor() runs during tML startup.
                            cachedMinW = (int?)minWidth?.GetValue(null) ?? 800;
                            cachedMinH = (int?)minHeight?.GetValue(null) ?? 720;
                            if (IsIosRuntime())
                            {
                                if (maxWidth?.GetValue(null) is int mw && mw < 3840) maxWidth.SetValue(null, 3840);
                                if (maxHeight?.GetValue(null) is int mh && mh < 2160) maxHeight.SetValue(null, 2160);
                            }
                        }

                        (int normW, int normH) = AndroidDisplayResolution.NormalizeLandscape(rawW, rawH);
                        int targetPercent = autoRenderResolution
                            ? AndroidDisplayResolution.RecommendPercentForDisplay(normW, normH)
                            : renderPercent;
                        if (fixed1080p)
                        {
                            (normW, normH) = (2400, 1080);
                        }
                        else if (AndroidDisplayResolution.IsValidScalePercent(targetPercent) &&
                                 targetPercent < AndroidDisplayResolution.MaxScalePercent)
                        {
                            (normW, normH) = AndroidDisplayResolution.Scale(normW, normH, targetPercent, cachedMinW, cachedMinH);
                        }

                        lastDisplayW = rawW;
                        lastDisplayH = rawH;
                        cachedScaledW = normW;
                        cachedScaledH = normH;
                        fullscreenApplied = false;
                    }

                    width = cachedScaledW;
                    height = cachedScaledH;
                    fullscreen = true;
                }

                if (!fullscreenApplied)
                {
                    bridge.SetFullscreen(true);
                    fullscreenApplied = true;
                }
            }

            var setDisplayMode = Find(game, "Terraria.Main", "SetDisplayMode")
                ?? throw new NotSupportedException("This tML version is missing Android adapter target Terraria.Main.SetDisplayMode.");
            var setDisplayParams = setDisplayMode.GetParameters();
            if (setDisplayMode.IsStatic && setDisplayMode.ReturnType == typeof(void) &&
                setDisplayParams.Length == 3 &&
                setDisplayParams[0].ParameterType == typeof(int) &&
                setDisplayParams[1].ParameterType == typeof(int) &&
                setDisplayParams[2].ParameterType == typeof(bool))
            {
                _hooks.Add(new Hook(setDisplayMode, (Action<Action<int, int, bool>, int, int, bool>)((orig, width, height, fullscreen) =>
                {
                    ResolveAndroidDisplaySize(ref width, ref height, ref fullscreen);
                    orig(width, height, fullscreen);
                })));
            }
            else
            {
                Patch("Terraria.Main", "SetDisplayMode", (args, next) =>
                {
                    int w = (int)args[0]!;
                    int h = (int)args[1]!;
                    bool fs = (bool)args[2]!;
                    ResolveAndroidDisplaySize(ref w, ref h, ref fs);
                    args[0] = w;
                    args[1] = h;
                    args[2] = fs;
                    return next();
                }, required: true);
            }

            var relogic = Assembly.Load(new AssemblyName("ReLogic"));
            PatchAssembly(relogic, "ReLogic.Localization.IME.PlatformIme", "Enable", (args, next) =>
            {
                _ime = args[0];
                bridge.SetImeVisible(true);
                return next();
            });
            PatchAssembly(relogic, "ReLogic.Localization.IME.PlatformIme", "Disable", (_, next) =>
            {
                bridge.SetImeVisible(false);
                _composition = string.Empty;
                return next();
            });
            PatchAssembly(relogic, "ReLogic.Localization.IME.FnaIme", "get_CompositionString", (_, _) => _composition);
            // FnaIme receives committed characters from SDL's existing TextInputEXT event.
            Patch("Terraria.ModLoader.UI.UIFocusInputTextField", "Focus", (_, next) =>
            {
                var result = next();
                RequestIme();
                return result;
            });
            Patch("Terraria.ModLoader.UI.UIFocusInputTextField", "LeftClick", (_, next) =>
            {
                var result = next();
                RequestIme();
                return result;
            });
            PatchAssembly(relogic, "ReLogic.OS.Linux.Clipboard", "GetClipboard", (_, _) => bridge.GetClipboardText() ?? string.Empty);
            PatchAssembly(relogic, "ReLogic.OS.Linux.Clipboard", "SetClipboard", (args, _) =>
            {
                bridge.SetClipboardText((string)args[1]!); return null;
            });
            PatchAssembly(relogic, "ReLogic.OS.OSX.Clipboard", "GetClipboard", (_, _) => bridge.GetClipboardText() ?? string.Empty);
            PatchAssembly(relogic, "ReLogic.OS.OSX.Clipboard", "SetClipboard", (args, _) =>
            {
                bridge.SetClipboardText((string)args[1]!); return null;
            });

            if (IsIosRuntime())
            {
                ApplyIosRuntimeAdapters(game, mainType);
            }

            Console.WriteLine("[ImportedGame] Installed " + _hooks.Count.ToString() + " " +
                (IsIosRuntime() ? "iOS" : "Android") + " runtime adapters for " + game.GetName().Version?.ToString() + ".");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void ApplyIosRuntimeAdapters(Assembly game, Type mainType)
    {
        // Bypass desktop MonoLaunch OS checks and surface FatalExit cleanly to the launcher log instead of killing the iOS app.
        Patch("Terraria.MonoLaunch", "get_NativePlatformDir", (_, _) => "OSX");
        var errorReporting = game.GetType("Terraria.ModLoader.Engine.ErrorReporting", throwOnError: false);
        if (errorReporting is not null)
        {
            foreach (var fatal in errorReporting.GetMethods(Flags).Where(m => m.Name == "FatalExit" && m.IsStatic && !m.ContainsGenericParameters))
            {
                int paramCount = fatal.GetParameters().Length;
                if (paramCount == 1)
                {
                    _hooks.Add(new RuntimeMethodHook(fatal, (args, _) =>
                    {
                        string? msg = args.Length > 0 ? args[0] as string : null;
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "tModLoader fatal exit." : msg);
                    }));
                }
                else if (paramCount == 2)
                {
                    _hooks.Add(new RuntimeMethodHook(fatal, (args, _) =>
                    {
                        if (args.Length > 1 && args[1] is Exception ex)
                        {
                            ExceptionDispatchInfo.Capture(ex).Throw();
                        }
                        string? msg = args.Length > 0 ? args[0] as string : null;
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(msg) ? "tModLoader fatal exit." : msg);
                    }));
                }
            }
        }

        // iOS does not expose desktop Process working-set/private-memory counters.
        Patch("Terraria.ModLoader.Core.MemoryTracking", "InGameUpdate", (_, _) => null);
        Patch("Terraria.ModLoader.Core.MemoryTracking", "Finish", (_, next) =>
        {
            try
            {
                return next();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ImportedGame] Ignoring iOS MemoryTracking.Finish desktop probe failure: " + ex.Message);
                return null;
            }
        });
        Patch("Terraria.ModLoader.UI.UIMemoryBar", "RecalculateMemory", (_, next) =>
        {
            try
            {
                return next();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ImportedGame] Ignoring iOS UIMemoryBar.RecalculateMemory desktop probe failure: " + ex.Message);
                return null;
            }
        });

        if (IsInterpreterMode())
        {
            var forceJit = Find(game, "Terraria.ModLoader.Core.AssemblyManager", "ForceJITOnMethod");
            if (forceJit is not null)
            {
                _hooks.Add(new ILHook(forceJit, il =>
                {
                    var cursor = new ILCursor(il);
                    while (cursor.TryGotoNext(MoveType.Before, i => i.Operand is MethodReference m && m.Name == "PrepareMethod"))
                    {
                        int popCount = ((MethodReference)cursor.Next!.Operand).Parameters.Count;
                        cursor.Remove();
                        for (int i = 0; i < popCount; i++)
                        {
                            cursor.Emit(OpCodes.Pop);
                        }
                    }
                }));
            }
        }

        // Release map RenderTarget2D allocations on world switches and shrink edge chunks to actual world dimensions.
        var clearMapField = mainType.GetField("clearMap", Flags);
        var mapTargetField = mainType.GetField("mapTarget", Flags);
        var initMapField = mainType.GetField("initMap", Flags);
        var maxTilesXField = mainType.GetField("maxTilesX", Flags);
        var maxTilesYField = mainType.GetField("maxTilesY", Flags);
        var textureMaxWidthField = mainType.GetField("textureMaxWidth", Flags);
        var textureMaxHeightField = mainType.GetField("textureMaxHeight", Flags);

        if (clearMapField is not null && mapTargetField is not null && initMapField is not null)
        {
            Patch("Terraria.Main", "DrawToMap", (args, next) =>
            {
                if (clearMapField.GetValue(null) is true && args.Length > 0 && args[0] is not null)
                {
                    ReleaseWorldMapTargets(args[0]!, mapTargetField, initMapField);
                }
                return next();
            });
        }

        if (mapTargetField is not null && maxTilesXField is not null && maxTilesYField is not null &&
            textureMaxWidthField is not null && textureMaxHeightField is not null)
        {
            bool warnedMapShrink = false;
            Patch("Terraria.Main", "checkMap", (args, next) =>
            {
                var result = next();
                if (args.Length >= 3 && args[0] is not null && args[1] is int i && args[2] is int j)
                {
                    ShrinkEdgeMapTarget(
                        args[0]!, i, j,
                        mapTargetField, maxTilesXField, maxTilesYField,
                        textureMaxWidthField, textureMaxHeightField,
                        ref warnedMapShrink);
                }
                return result;
            });
        }
    }

    internal static void ReleaseWorldMapTargets(object mainInstance, FieldInfo mapTargetField, FieldInfo initMapField)
    {
        if (mapTargetField.GetValue(mainInstance) is Array mapTargets)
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

        if (initMapField.GetValue(null) is Array initMap)
        {
            Array.Clear(initMap);
        }
    }

    internal static void ShrinkEdgeMapTarget(
        object mainInstance,
        int i,
        int j,
        FieldInfo mapTargetField,
        FieldInfo maxTilesXField,
        FieldInfo maxTilesYField,
        FieldInfo textureMaxWidthField,
        FieldInfo textureMaxHeightField,
        ref bool warned)
    {
        if (mapTargetField.GetValue(mainInstance) is not Array mapTargets ||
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

        int maxTilesX = (int)(maxTilesXField.GetValue(null) ?? 0);
        int maxTilesY = (int)(maxTilesYField.GetValue(null) ?? 0);
        int chunkW = (int)(textureMaxWidthField.GetValue(null) ?? 0);
        int chunkH = (int)(textureMaxHeightField.GetValue(null) ?? 0);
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
            if (!warned)
            {
                warned = true;
                Console.WriteLine("[ImportedGame] Skipped iOS mapTarget edge shrink: " + ex.Message);
            }
        }
    }

    private static bool IsIosRuntime() => OperatingSystem.IsIOS() ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TML_IOS"));

    private static bool IsInterpreterMode()
    {
        string? raw = Environment.GetEnvironmentVariable("DOTNET_InterpMode");
        return !string.IsNullOrWhiteSpace(raw) && raw != "0";
    }

    private void RequestIme()
    {
        if (_ime is not null)
            _ime.GetType().GetMethod("Enable", Flags)!.Invoke(_ime, null);
        else
            _bridge.SetImeVisible(true);
    }

    private void OnMouseInput(Action next)
    {
        PumpEvents();
        next();
    }

    private void PumpEvents()
    {
        while (_bridge.Events.TryDequeue(out var input))
        {
            if (input.Kind == AndroidInputEventKind.ImeComposition)
            {
                _composition = input.Text ?? string.Empty;
            }

            if (input.Kind == AndroidInputEventKind.ImeCommit)
            {
                _composition = string.Empty;
            }

            if (input.Kind == AndroidInputEventKind.ImeVisibility && input.Action == 1 && !input.Focused && _ime is not null)
            {
                _ime.GetType().GetMethod("Disable", Flags)?.Invoke(_ime, null);
                _game.GetType("Terraria.GameInput.PlayerInput")?.GetField("WritingText", Flags)?.SetValue(null, false);
                var mainType = _game.GetType("Terraria.Main");
                if (mainType?.GetField("drawingPlayerChat", Flags)?.GetValue(null) is true)
                {
                    mainType.GetMethod("ClosePlayerChat", Flags, Type.EmptyTypes)?.Invoke(null, null);
                }
            }
        }
    }

    private void Patch(string type, string method, Func<object?[], Func<object?>, object?> intercept, bool required = false) =>
        PatchAssembly(_game, type, method, intercept, required);

    private void PatchAssembly(Assembly assembly, string type, string method,
        Func<object?[], Func<object?>, object?> intercept, bool required = false)
    {
        var target = Find(assembly, type, method);
        if (target is null)
        {
            if (required)
            {
                throw new NotSupportedException("This tML version is missing Android adapter target " + type + "." + method + ".");
            }

            Console.WriteLine("[ImportedGame] Optional adapter unavailable: " + type + "." + method);
            return;
        }
        _hooks.Add(new RuntimeMethodHook(target, intercept));
    }

    private static MethodInfo? Find(Assembly assembly, string type, string name) =>
        assembly.GetType(type)?.GetMethods(Flags).FirstOrDefault(method => method.Name == name && !method.ContainsGenericParameters);

    public void Dispose()
    {
        for (var index = _hooks.Count - 1; index >= 0; index--)
        {
            _hooks[index].Dispose();
        }

        _hooks.Clear();
    }
}
