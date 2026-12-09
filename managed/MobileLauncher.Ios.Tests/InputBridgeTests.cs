using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using MobileLauncher.Ios;
using Mono.Cecil;

internal static class InputBridgeTests
{
    private static nint _nativeShim;
    private static NativeVoid? _resetNative;
    private static NativeVoid? _pumpNative;
    private static NativeInt? _frameCount;
    private static NativeInt? _orderErrors;
    private static NativeInt? _lastScene;
    private static NativeInt? _sceneCount;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeVoid();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NativeInt();

    internal static void LoadNativeShim(string path)
    {
        _nativeShim = NativeLibrary.Load(Path.GetFullPath(path));
        NativeLibrary.SetDllImportResolver(typeof(IosNoJitBridge).Assembly,
            (name, _, _) => name == "main" ? _nativeShim : 0);
        _resetNative = Export<NativeVoid>("tml_test_reset_input");
        _pumpNative = Export<NativeVoid>("tml_test_platform_pump");
        _frameCount = Export<NativeInt>("tml_test_frame_count");
        _orderErrors = Export<NativeInt>("tml_test_order_errors");
        _lastScene = Export<NativeInt>("tml_test_last_scene");
        _sceneCount = Export<NativeInt>("tml_test_scene_count");
    }

    private static T Export<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_nativeShim, name));

    internal static void Run(Assembly fixture)
    {
        IosNoJitBridge.Reset();
        _resetNative?.Invoke();
        var main = fixture.GetType("Terraria.Main")!;
        var input = fixture.GetType("Terraria.GameInput.PlayerInput")!;
        var mouseInput = input.GetMethod("MouseInput")!;
        var visibility = new List<bool>();
        int pumps = 0;
        IosNoJitBridge.Configure("content", "game", null, null, null, null, visibility.Add,
            () => { pumps++; _pumpNative?.Invoke(); }, null);
        IosNoJitBridge.AttachGameAssembly(fixture);
        main.GetField("gameMenu")!.SetValue(null, true);

        void Tick(int count = 6)
        {
            for (int i = 0; i < count; i++) mouseInput.Invoke(null, null);
        }

        Tick(19);
        Assert(pumps == 19, "Each game input update must pump the platform");
        if (_frameCount is not null)
        {
            Assert(_frameCount() == 19, "Native touch frames must run every update, including between scene checks");
            Assert(_orderErrors!() == 0, "Native touch publication must follow the platform event pump");
            Assert(_lastScene!() == 0 && _sceneCount!() == 1,
                "The main menu must select menu touch handling once, without resetting contacts each frame");
        }

        IosNoJitBridge.RequestImeVisible();
        Tick();
        Assert(visibility.SequenceEqual(new[] { true }),
            "An idle menu must not immediately dismiss the manually opened keyboard");
        visibility.Clear();
        input.GetField("WritingText")!.SetValue(null, true);
        Tick(12);
        Assert(visibility.SequenceEqual(new[] { true }), "Text focus must request the keyboard only on its edge");
        input.GetField("WritingText")!.SetValue(null, false);
        Tick(12);
        Assert(visibility.SequenceEqual(new[] { true, false }), "Leaving text focus must dismiss the keyboard once");

        foreach (string field in new[] { "drawingPlayerChat", "editSign", "editChest" })
        {
            visibility.Clear();
            main.GetField(field)!.SetValue(null, true);
            Tick();
            main.GetField(field)!.SetValue(null, false);
            Tick();
            Assert(visibility.SequenceEqual(new[] { true, false }), field + " must preserve the text focus lifecycle");
        }

        main.GetField("gameMenu")!.SetValue(null, false);
        Tick();
        if (_lastScene is not null) Assert(_lastScene() == 2, "Entering a world must enable gameplay controls");
        main.GetField("playerInventory")!.SetValue(null, true);
        Tick();
        if (_lastScene is not null) Assert(_lastScene() == 1, "Inventory must select direct inventory input");
        main.GetField("inFancyUI")!.SetValue(null, true);
        Tick();
        if (_lastScene is not null) Assert(_lastScene() == 0, "In-game menus must select menu input");
        if (_frameCount is not null)
            Assert(_frameCount() == pumps && _orderErrors!() == 0, "Touch publication must remain ordered through scene changes");

        IosNoJitBridge.Reset();
        if (_lastScene is not null) Assert(_lastScene() == -1, "Ending a session must remove the touch overlay");
        Console.WriteLine(_nativeShim != 0
            ? "[PASS] No-JIT native input frame cadence, scene changes, and keyboard focus"
            : "[PASS] No-JIT keyboard focus (native input ABI requires --native-input-shim)");
    }

    internal static void AssertReleaseInput(string sourcePath, string preparedPath)
    {
        using (var source = ModuleDefinition.ReadModule(sourcePath))
        using (var prepared = ModuleDefinition.ReadModule(preparedPath))
        {
            var mouse = prepared.GetType("Terraria.GameInput.PlayerInput").Methods.Single(m => m.Name == "MouseInput");
            Assert(mouse.Body.Instructions[0].Operand is MethodReference method &&
                method.DeclaringType.FullName == typeof(IosNoJitBridge).FullName && method.Name == "PumpEvents",
                "The actual release must pump touch transitions before its Mouse.GetState snapshot");
            var focus = prepared.GetType("Terraria.ModLoader.UI.UIFocusInputTextField").Methods.Single(m => m.Name == "LeftClick");
            Assert(focus.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                call.DeclaringType.FullName == typeof(IosNoJitBridge).FullName && call.Name == "RequestImeVisible"),
                "Tapping a text field in the actual release must request the software keyboard");
            var originalText = source.GetType("Terraria.Main").Methods.Single(m => m.Name == "GetInputText");
            var preparedText = prepared.GetType("Terraria.Main").Methods.Single(m => m.Name == "GetInputText");
            Assert(originalText.Body.Instructions.Select(i => i.ToString()).SequenceEqual(
                preparedText.Body.Instructions.Select(i => i.ToString())),
                "Terraria text editing must retain its existing character, backspace, and submit handling");
        }

        string sourceDir = Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;
        string preparedDir = Path.GetDirectoryName(Path.GetFullPath(preparedPath))!;
        var context = new InputReleaseContext(preparedDir, sourceDir);
        object? ime = null;
        try
        {
            var fna = context.LoadFromAssemblyPath(Path.Combine(sourceDir, "FNA.dll"));
            var reLogic = context.LoadFromAssemblyPath(Path.Combine(preparedDir, "ReLogic.dll"));
            var imeType = reLogic.GetType("ReLogic.Localization.IME.FnaIme", throwOnError: true)!;
            var textType = fna.GetType("Microsoft.Xna.Framework.Input.TextInputEXT", throwOnError: true)!;
            var deliver = textType.GetMethod("OnTextInput", BindingFlags.Static | BindingFlags.NonPublic)!;
            var visibility = new List<bool>();
            IosNoJitBridge.Configure("content", "game", null, null, null, null, visibility.Add, null, null);
            ime = Activator.CreateInstance(imeType, nonPublic: true)!;
            var received = new StringBuilder();
            Action<char> listener = key => received.Append(key);
            imeType.GetMethod("AddKeyListener")!.Invoke(ime, new object[] { listener });

            deliver.Invoke(null, new object[] { 'x' });
            Assert(received.Length == 0, "Inactive ReLogic IME must ignore SDL characters");
            imeType.GetMethod("Enable")!.Invoke(ime, null);
            const string input = "Ab é中🙂\b\r";
            foreach (char key in input) deliver.Invoke(null, new object[] { key });
            Assert(received.ToString() == input,
                "FNA text events must reach the actual ReLogic listener once, preserving Unicode and control characters");
            imeType.GetMethod("Disable")!.Invoke(ime, null);
            deliver.Invoke(null, new object[] { 'x' });
            Assert(received.ToString() == input && visibility.SequenceEqual(new[] { true, false }),
                "Disabling the actual release IME must retain its input gate and request keyboard dismissal");
            Console.WriteLine("[PASS] Official release input hook, FNA/ReLogic Unicode delivery, and unchanged Terraria text editing");
        }
        finally
        {
            (ime as IDisposable)?.Dispose();
            IosNoJitBridge.Reset();
            context.Unload();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ASSERT FAILED: " + message);
    }

    private sealed class InputReleaseContext(string preparedDir, string sourceDir) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == "MobileLauncher.Ios") return typeof(IosNoJitBridge).Assembly;
            foreach (string directory in new[] { preparedDir, sourceDir })
            {
                string path = Path.Combine(directory, name.Name + ".dll");
                if (File.Exists(path)) return LoadFromAssemblyPath(path);
            }
            return null;
        }
    }
}
