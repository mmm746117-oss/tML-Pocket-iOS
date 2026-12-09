using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using MobileLauncher.Ios;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class InstallVerifierTests
{
    private const string VerifierName = "Terraria.ModLoader.Engine.InstallVerifier";
    private const string FixtureName = "MobileLauncher.InstallVerifierFixture.dll";
    private const string VersionedExe = "Terraria_v1.4.4.9.exe";
    private const BindingFlags StaticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "install-verifier");
        Directory.CreateDirectory(root);
        string source = Path.Combine(AppContext.BaseDirectory, FixtureName);
        byte[] originalAssembly = File.ReadAllBytes(source);
        string cache = Path.Combine(root, "cache");
        string previousCache = SeedPreviousVersionCache(source, cache);
        var prepared = IosNoJitPatcher.PrepareCachedAssemblies(source, cache, AppContext.BaseDirectory);
        Assert(!prepared.CacheHit && prepared.CacheDirectory != previousCache,
            "The old v6 prepared verifier must be invalidated on upgrade");
        AssertPreservedVerifier(source, prepared.PatchedTmlPath);

        foreach (string edition in new[] { "GOG", "Steam" })
        {
            string install = Path.Combine(root, "nested archive", edition, "Terraria");
            string content = CreateContent(install);
            string exe = Path.Combine(install, "Terraria.exe");
            byte[] bytes = ExecutableBytes(edition);
            File.WriteAllBytes(exe, bytes);
            WithVerifier(prepared.PatchedTmlPath, content, verifier =>
            {
                Invoke(verifier, "Startup");
                Assert(Starts(verifier) == 1, "Valid " + edition + " bytes must reach initialization after verification");
                Assert((string)Field(verifier, "vanillaExePath")! == exe,
                    "The first launch must resolve the executable beside the selected Content");
                Assert(Field(verifier, "DistributionPlatform")!.ToString() == "GoG",
                    "The imported Windows installation must use the upstream offline check");
                Assert(bytes.SequenceEqual(File.ReadAllBytes(exe)), "The original imported executable must remain unchanged");
                string backup = Path.Combine(install, VersionedExe);
                Assert(bytes.SequenceEqual(File.ReadAllBytes(backup)), "Upstream must create the verified versioned backup");
                Invoke(verifier, "Startup");
                Assert(Starts(verifier) == 2 && (string)Field(verifier, "vanillaExePath")! == backup,
                    "Repeated launch must verify the versioned backup without a File.Copy collision");
            });
        }

        foreach (var (label, bytes) in new[]
        {
            ("modified", Mutated(ExecutableBytes("GOG"))),
            ("truncated", ExecutableBytes("GOG")[..128]),
            ("wrong-version", ExecutableBytes("1.4.5.8")),
            ("empty", Array.Empty<byte>())
        })
        {
            string install = Path.Combine(root, label);
            string content = CreateContent(install);
            File.WriteAllBytes(Path.Combine(install, "Terraria.exe"), bytes);
            WithVerifier(prepared.PatchedTmlPath, content, verifier =>
            {
                Expect<InvalidOperationException>(() => Invoke(verifier, "Startup"), "GOGHashMismatch");
                Assert(Starts(verifier) == 0, "Rejected " + label + " bytes must not continue initialization");
                Assert(!File.Exists(Path.Combine(install, VersionedExe)), "Rejected files must not create a verified backup");
            });
        }

        string missingContent = CreateContent(Path.Combine(root, "missing-exe"));
        string decoy = Path.Combine(root, "unrelated-working-directory");
        Directory.CreateDirectory(decoy);
        File.WriteAllBytes(Path.Combine(decoy, "Terraria.exe"), ExecutableBytes("GOG"));
        string previousDirectory = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = decoy;
            WithVerifier(prepared.PatchedTmlPath, missingContent, verifier =>
            {
                Expect<FileNotFoundException>(() => Invoke(verifier, "Startup"), "existing complete Windows Terraria ZIP");
                Assert(Starts(verifier) == 0, "An unrelated CWD executable must not satisfy installation verification");
            });
        }
        finally { Environment.CurrentDirectory = previousDirectory; }

        foreach (bool contentExists in new[] { false, true })
        {
            string install = Path.Combine(root, "missing-content-" + contentExists);
            Directory.CreateDirectory(install);
            string content = Path.Combine(install, "Content");
            if (contentExists) Directory.CreateDirectory(content); // Images does not exist.
            File.WriteAllBytes(Path.Combine(install, "Terraria.exe"), ExecutableBytes("GOG"));
            WithVerifier(prepared.PatchedTmlPath, content, verifier =>
            {
                Expect<DirectoryNotFoundException>(() => Invoke(verifier, "Startup"), "Content/Images");
                Assert(Starts(verifier) == 0, "Missing Content must not reach initialization");
            });
        }

        // A prepared DLL is reusable; successful executable verification is not
        // cached. Corrupting the chosen backup must be detected on the next run.
        string warmInstall = Path.Combine(root, "warm-mutation");
        string warmContent = CreateContent(warmInstall);
        File.WriteAllBytes(Path.Combine(warmInstall, "Terraria.exe"), ExecutableBytes("GOG"));
        WithVerifier(prepared.PatchedTmlPath, warmContent, verifier => Invoke(verifier, "Startup"));
        File.WriteAllBytes(Path.Combine(warmInstall, VersionedExe), Mutated(ExecutableBytes("GOG")));
        var warm = IosNoJitPatcher.PrepareCachedAssemblies(source, cache, AppContext.BaseDirectory);
        Assert(warm.CacheHit, "The unchanged prepared assembly should remain cached");
        WithVerifier(warm.PatchedTmlPath, warmContent, verifier =>
        {
            Expect<InvalidOperationException>(() => Invoke(verifier, "Startup"), "GOGHashMismatch");
            Assert(Starts(verifier) == 0, "A cached assembly must verify executable bytes on every launch");
        });

        Configure(warmContent);
        foreach (string name in new[] { "../Terraria.exe", "sub/Terraria.exe", "sub\\Terraria.exe", "" })
            Expect<InvalidOperationException>(() => IosNoJitBridge.ResolveImportedTerrariaExecutable(name, "Terraria.exe", out _), "filename");
        IosNoJitBridge.Reset();
        Expect<InvalidOperationException>(() => IosNoJitBridge.ResolveImportedTerrariaExecutable(VersionedExe, "Terraria.exe", out _), "configured");

        TestUnsupportedProfiles(source, root);
        Assert(originalAssembly.SequenceEqual(File.ReadAllBytes(source)), "Preparation and launch must preserve the imported tML assembly");
        Console.WriteLine("[PASS] Windows install verifier: real fixture hashes, nested paths, repeat launch, bad/missing files, Content, cache invalidation, warm revalidation, unknown profiles");
    }
    public static void AssertPreservedVerifier(string source, string prepared, bool officialRelease = false)
    {
        using var originalModule = ModuleDefinition.ReadModule(source);
        using var patchedModule = ModuleDefinition.ReadModule(prepared);
        var original = originalModule.GetType(VerifierName) ?? throw new InvalidDataException("Missing source installation verifier");
        var patched = patchedModule.GetType(VerifierName) ?? throw new InvalidDataException("Missing prepared installation verifier");
        Assert(original.Methods.Select(m => m.FullName).SequenceEqual(patched.Methods.Select(m => m.FullName)),
            "Verifier methods and signatures must be preserved");
        foreach (var method in original.Methods.Where(m => m.HasBody && m.Name is not (".cctor" or "DetectPlatform")))
        {
            var replacement = patched.Methods.Single(m => m.FullName == method.FullName);
            Assert(method.Body.Instructions.Select(i => i.ToString()).SequenceEqual(replacement.Body.Instructions.Select(i => i.ToString())),
                "The upstream verification method must remain unchanged: " + method.Name);
        }
        var cctor = patched.Methods.Single(m => m.Name == ".cctor");
        Assert(!cctor.Body.Instructions.Any(i => i.Operand is MethodReference called &&
            (called.DeclaringType.Namespace == "Steamworks" || called.DeclaringType.FullName == "System.Runtime.InteropServices.RuntimeInformation")),
            "The adapted constructor must not discover a desktop OS or Steam runtime");
        var detection = patched.Methods.Single(m => m.Name == "DetectPlatform");
        Assert(detection.Body.Instructions.Any(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference called &&
            called.DeclaringType.FullName == typeof(IosNoJitBridge).FullName && called.Name == nameof(IosNoJitBridge.ResolveImportedTerrariaExecutable)),
            "Detection must use the explicitly configured imported installation");
        string[] hashes = officialRelease
            ? ["efccd835e6b54697e05e8a4b72d935cd", "4530e0acfa4c789f462addb77b405ccb"]
            : ["3904d94bc51cacd61f8a77ac4b56ced7", "582ec97def88a598455dc7f8d1bf047a"];
        foreach (string hash in hashes)
            Assert(cctor.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, hash)),
                "The source Windows executable hash must be retained: " + hash);
        if (officialRelease) AssertOfficialRuntimeVerifier(prepared);
    }

    private static void AssertOfficialRuntimeVerifier(string prepared)
    {
        var context = new VerifierLoadContext(Path.GetDirectoryName(prepared)!);
        string sample = Path.Combine(Path.GetTempPath(), "tml-official-verifier-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(prepared));
            var verifier = assembly.GetType(VerifierName, throwOnError: true)!;
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(verifier.TypeHandle);
            Assert((string)Field(verifier, "VanillaExe")! == "Terraria.exe" &&
                (string)Field(verifier, "CheckExe")! == VersionedExe,
                "The real official constructor must initialize its Windows executable names");
            Assert(Convert.ToHexString((byte[])Field(verifier, "gogHash")!).ToLowerInvariant() == "efccd835e6b54697e05e8a4b72d935cd" &&
                Convert.ToHexString((byte[])Field(verifier, "steamHash")!).ToLowerInvariant() == "4530e0acfa4c789f462addb77b405ccb",
                "The real official constructor must initialize the original Windows hashes");
            Assert(context.Assemblies.All(a => !a.GetName().Name!.StartsWith("Steamworks", StringComparison.Ordinal)),
                "Executing the official constructor must not load Steamworks");

            byte[] bytes = ExecutableBytes("GOG");
            File.WriteAllBytes(sample, bytes);
            var check = verifier.GetMethod("HashMatchesFile", StaticFlags)!;
            Assert((bool)check.Invoke(null, new object[] { sample, MD5.HashData(bytes) })!,
                "The retained official hash method must read and hash the supplied bytes");
            Assert(!(bool)check.Invoke(null, new object[] { sample, Field(verifier, "gogHash")! })!,
                "Synthetic bytes must not pass the real official Terraria hash");
        }
        finally { context.Unload(); File.Delete(sample); }
        Console.WriteLine("[PASS] Official InstallVerifier constructor executes without desktop discovery; original hash method accepts matching bytes and rejects a non-Terraria file");
    }

    private static void TestUnsupportedProfiles(string source, string root)
    {
        foreach (string mutation in new[] { "missing-method", "unknown-hash", "missing-windows", "wrong-version" })
        {
            string directory = Path.Combine(root, mutation);
            Directory.CreateDirectory(directory);
            string changed = Path.Combine(directory, FixtureName);
            using (var module = ModuleDefinition.ReadModule(source))
            {
                var verifier = module.GetType(VerifierName);
                var cctor = verifier.Methods.Single(m => m.Name == ".cctor");
                switch (mutation)
                {
                    case "missing-method":
                        verifier.Methods.Single(m => m.Name == "DetectPlatform").Name = "UnrecognizedPlatformDetection";
                        break;
                    case "unknown-hash":
                        cctor.Body.Instructions.Single(i => Equals(i.Operand, "3904d94bc51cacd61f8a77ac4b56ced7")).Operand = "not-a-recognized-hash";
                        break;
                    case "missing-windows":
                        var windows = cctor.Body.Instructions.Single(i => i.Operand is MethodReference call && call.Name == "get_Windows");
                        windows.Operand = module.ImportReference(typeof(System.Runtime.InteropServices.OSPlatform).GetProperty("FreeBSD")!.GetMethod!);
                        break;
                    case "wrong-version":
                        verifier.Fields.Single(f => f.Name == "TerrariaVersion").Constant = "1.4.5.8";
                        break;
                }
                module.Write(changed);
            }
            string cache = Path.Combine(directory, "cache");
            Expect<NotSupportedException>(() => IosNoJitPatcher.PrepareCachedAssemblies(changed, cache, AppContext.BaseDirectory), "verification was not skipped");
            Assert(!Directory.EnumerateFileSystemEntries(Path.Combine(cache, "ios-nojit")).Any(),
                "An unsupported verifier must not publish a ready cache or leave staging files");
        }
    }

    private static string SeedPreviousVersionCache(string source, string cache)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("tml-ios-nojit-v6\n"));
        Append("tml", source);
        string detour = Path.Combine(AppContext.BaseDirectory, "MonoMod.RuntimeDetour.dll");
        Append("detour", detour);
        string old = Path.Combine(cache, "ios-nojit", Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        Directory.CreateDirectory(old);
        File.Copy(source, Path.Combine(old, Path.GetFileName(source)));
        File.Copy(detour, Path.Combine(old, Path.GetFileName(detour)));
        File.WriteAllText(Path.Combine(old, ".ready"), "version=tml-ios-nojit-v6\npatches=1\n");
        return old;

        void Append(string label, string path)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(label + ":"));
            hash.AppendData(SHA256.HashData(File.ReadAllBytes(path)));
            hash.AppendData(Encoding.UTF8.GetBytes("\n"));
        }
    }

    private static string CreateContent(string installation)
    {
        string content = Path.Combine(installation, "Content");
        Directory.CreateDirectory(Path.Combine(content, "Images"));
        return content;
    }

    private static byte[] ExecutableBytes(string edition)
    {
        byte[] bytes = new byte[512];
        bytes[0] = (byte)'M'; bytes[1] = (byte)'Z'; bytes[0x3c] = 0x80;
        bytes[0x80] = (byte)'P'; bytes[0x81] = (byte)'E';
        bytes[0x84] = 0x4c; bytes[0x85] = 0x01; bytes[0x86] = 1;
        bytes[0x94] = 0xe0; bytes[0x96] = 2; bytes[0x97] = 1;
        bytes[0x98] = 0x0b; bytes[0x99] = 1;
        Encoding.ASCII.GetBytes("synthetic Windows " + edition + " Terraria 1.4.4.9").CopyTo(bytes, 0x1c0);
        return bytes;
    }

    private static byte[] Mutated(byte[] bytes) { bytes[^1] ^= 0x5a; return bytes; }

    private static void Configure(string content) => IosNoJitBridge.Configure(content, AppContext.BaseDirectory,
        null, null, null, null, null, null, null);

    private static void WithVerifier(string assemblyPath, string content, Action<Type> check)
    {
        Configure(content);
        var context = new VerifierLoadContext(Path.GetDirectoryName(assemblyPath)!);
        try
        {
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            check(assembly.GetType(VerifierName, throwOnError: true)!);
        }
        finally { context.Unload(); IosNoJitBridge.Reset(); }
    }

    private static object? Field(Type verifier, string name) => verifier.GetField(name, StaticFlags)!.GetValue(null);
    private static int Starts(Type verifier) => (int)Field(verifier, "SuccessfulStarts")!;

    private static void Invoke(Type verifier, string name)
    {
        try { verifier.GetMethod(name, StaticFlags)!.Invoke(null, null); }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private static void Expect<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T error)
        {
            Assert(error.Message.Contains(message, StringComparison.OrdinalIgnoreCase),
                "Expected actionable " + typeof(T).Name + " diagnostic containing " + message + "; received " + error.Message);
            return;
        }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + message);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("ASSERT FAILED: " + message);
    }

    private sealed class VerifierLoadContext(string directory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == typeof(IosNoJitBridge).Assembly.GetName().Name) return typeof(IosNoJitBridge).Assembly;
            string candidate = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }
}
