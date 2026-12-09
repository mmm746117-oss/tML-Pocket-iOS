using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using MobileLauncher.Bootstrap.Runtime;

var tests = new (string Name, Action Test)[]
{
    ("Direct exact matches preserve priority and defer library discovery", DirectMatchDefersIndex),
    ("An indexed exact version wins over a direct fallback", IndexedExactBeforeFallback),
    ("Reference assemblies are rejected in direct and indexed locations", RejectReferenceAssemblies),
    ("Library discovery never loads unrelated or requested assemblies", MetadataOnlyDiscovery),
    ("Malformed candidates and wrong public keys cannot win resolution", InvalidCandidates),
    ("Supplied inventory is authoritative, including an empty snapshot", SuppliedInventoryIsAuthoritative),
    ("iOS inventory preserves direct, exact-version and platform priority", IosInventoryPreservesPriority)
};
int failed = 0;
foreach (var (name, test) in tests)
{
    try
    {
        test();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {name}: {exception}");
    }
}
Console.WriteLine($"{tests.Length - failed}/{tests.Length} resolver regressions passed.");
return failed == 0 ? 0 : 1;

static void DirectMatchDefersIndex()
{
    using var fixture = new Fixture();
    const string name = "ResolverFixture.Priority";
    var preferred = WriteAssembly(fixture.Override, name);
    var compatibility = WriteAssembly(fixture.Compatibility, name);
    var game = WriteAssembly(fixture.Game, name);
    Directory.CreateDirectory(fixture.Libraries);
    using var resolver = fixture.CreateResolver();

    Equal(preferred, resolver.FindAssemblyPath(Request(name)), "Override must take precedence");
    File.Delete(preferred);
    Equal(compatibility, resolver.FindAssemblyPath(Request(name)), "Compatibility must precede game root");
    File.Delete(compatibility);
    Equal(game, resolver.FindAssemblyPath(Request(name)), "Game root must remain a direct candidate");

    // A successful direct lookup must not freeze an otherwise unused Libraries
    // snapshot. Discovering this later file proves the earlier lookups stayed direct.
    const string later = "ResolverFixture.AddedLater";
    var addedLater = WriteAssembly(Path.Combine(fixture.Libraries, "later"), later);
    Equal(addedLater, resolver.FindAssemblyPath(Request(later)), "Direct lookups must defer library indexing");
}

static void SuppliedInventoryIsAuthoritative()
{
    using var fixture = new Fixture();
    const string listedName = "ResolverFixture.Listed";
    const string unlistedName = "ResolverFixture.Unlisted";
    var listed = WriteAssembly(Path.Combine(fixture.Libraries, "listed"), listedName);
    WriteAssembly(Path.Combine(fixture.Libraries, "unlisted"), unlistedName);
    using var resolver = new GameAssemblyResolver(fixture.Game, fixture.Compatibility, fixture.Override, [listed]);
    Equal(listed, resolver.FindAssemblyPath(Request(listedName)), "The supplied candidate must resolve");
    Equal(null, resolver.FindAssemblyPath(Request(unlistedName)), "A supplied inventory must not trigger a later directory scan");

    using var empty = new GameAssemblyResolver(fixture.Game, fixture.Compatibility, fixture.Override, []);
    Equal(null, empty.FindAssemblyPath(Request(listedName)), "An empty inventory must remain empty even when the directory has DLLs");
}

static void IosInventoryPreservesPriority()
{
    string? previousIos = Environment.GetEnvironmentVariable("TML_IOS");
    Environment.SetEnvironmentVariable("TML_IOS", "1");
    try
    {
        using var fixture = new Fixture();
        const string name = "ResolverFixture.SnapshotPriority";
        var fallback = WriteAssembly(fixture.Override, name, new Version(1, 0, 0, 0));
        var directExact = WriteAssembly(fixture.Game, name, new Version(3, 0, 0, 0));
        var generic = WriteAssembly(Path.Combine(fixture.Libraries, "generic"), name, new Version(3, 0, 0, 0));
        var reference = WriteAssembly(Path.Combine(fixture.Libraries, "runtimes", "ios-arm64", "reference-marked"),
            name, new Version(3, 0, 0, 0), referenceAssembly: true);
        var apple = WriteAssembly(Path.Combine(fixture.Libraries, "runtimes", "osx", "implementation"),
            name, new Version(3, 0, 0, 0));
        using var resolver = new GameAssemblyResolver(fixture.Game, fixture.Compatibility, fixture.Override,
            [reference, generic, apple]);
        Equal(directExact, resolver.FindAssemblyPath(Request(name, new Version(3, 0, 0, 0))),
            "A direct exact version must win over indexed platform variants");
        File.Delete(directExact);
        Equal(apple, resolver.FindAssemblyPath(Request(name, new Version(3, 0, 0, 0))),
            "An indexed Apple exact version must beat a direct fallback and a generic exact version; references must be skipped");
        Equal(fallback, resolver.FindAssemblyPath(Request(name, new Version(4, 0, 0, 0))),
            "An absent exact version must still prefer the direct override fallback");

        bool rejected = false;
        try { using var missing = new GameAssemblyResolver(fixture.Game); }
        catch (ArgumentException) { rejected = true; }
        Assert(rejected, "An iOS resolver must require a prepared inventory instead of entering managed recursive discovery");
    }
    finally
    {
        Environment.SetEnvironmentVariable("TML_IOS", previousIos);
    }
}

static void IndexedExactBeforeFallback()
{
    using var fixture = new Fixture();
    const string name = "ResolverFixture.Versioned";
    var firstFallback = WriteAssembly(fixture.Override, name, new Version(1, 0, 0, 0));
    WriteAssembly(fixture.Compatibility, name, new Version(2, 0, 0, 0));
    var exact = WriteAssembly(Path.Combine(fixture.Libraries, "runtime"), name, new Version(3, 0, 0, 0));
    using var resolver = fixture.CreateResolver();

    Equal(exact, resolver.FindAssemblyPath(Request(name, new Version(3, 0, 0, 0))),
        "An indexed exact version must beat earlier direct fallback versions");
    Equal(firstFallback, resolver.FindAssemblyPath(Request(name, new Version(4, 0, 0, 0))),
        "Fallback must preserve override, compatibility, game, then indexed precedence");
    Equal(firstFallback, resolver.FindAssemblyPath(new AssemblyName(name)),
        "An unspecified version must preserve direct precedence");
    Equal(firstFallback, resolver.FindAssemblyPath(Request(name, new Version(0, 0, 0, 0))),
        "Version zero must preserve direct precedence");
}

static void RejectReferenceAssemblies()
{
    using var fixture = new Fixture();
    const string name = "ResolverFixture.References";
    WriteAssembly(fixture.Override, name, referenceAssembly: true);
    WriteAssembly(fixture.Compatibility, name, referenceAssembly: true, localAttribute: true);
    WriteAssembly(Path.Combine(fixture.Libraries, "not-a-ref-folder"), name, referenceAssembly: true);
    var implementation = WriteAssembly(Path.Combine(fixture.Libraries, "implementation"), name);
    using var resolver = fixture.CreateResolver();

    Equal(implementation, resolver.FindAssemblyPath(Request(name)),
        "References anywhere must be skipped, including direct overrides and ordinary library folders");
    File.Delete(implementation);
    Equal(null, resolver.FindAssemblyPath(Request(name)), "Reference-only packages must remain unresolved");

    const string similar = "ResolverFixture.SimilarAttribute";
    var unrelatedAttribute = WriteAssembly(fixture.Game, similar, referenceAssembly: true,
        attributeNamespace: "Some.Other.Namespace");
    Equal(unrelatedAttribute, resolver.FindAssemblyPath(Request(similar)),
        "An unrelated attribute with the same short name must not mark a reference assembly");
}

static void MetadataOnlyDiscovery()
{
    using var fixture = new Fixture();
    const string name = "ResolverFixture.MetadataOnly";
    var target = WriteAssembly(Path.Combine(fixture.Libraries, "target"), name);
    WriteAssembly(Path.Combine(fixture.Libraries, "unrelated"), "ResolverFixture.Unrelated");
    File.WriteAllBytes(Path.Combine(fixture.Libraries, "unrelated", "broken.dll"), [0, 1, 2]);
    var loaded = new List<string>();
    AssemblyLoadEventHandler observe = (_, args) =>
    {
        var loadedName = args.LoadedAssembly.GetName().Name;
        if (loadedName?.StartsWith("ResolverFixture.", StringComparison.Ordinal) == true)
            loaded.Add(loadedName);
    };
    AppDomain.CurrentDomain.AssemblyLoad += observe;
    try
    {
        using var resolver = fixture.CreateResolver();
        Equal(target, resolver.FindAssemblyPath(Request(name)), "The valid indexed candidate must resolve");
        Assert(loaded.Count == 0, "Path discovery loaded imported assemblies: " + string.Join(", ", loaded));
        // Metadata readers must release file handles immediately, including on Windows.
        File.Move(target, target + ".moved");
    }
    finally
    {
        AppDomain.CurrentDomain.AssemblyLoad -= observe;
    }
}

static void InvalidCandidates()
{
    using var fixture = new Fixture();
    const string name = "ResolverFixture.Invalid";
    Directory.CreateDirectory(fixture.Override);
    File.WriteAllBytes(Path.Combine(fixture.Override, name + ".dll"), [0, 1, 2]);
    var valid = WriteAssembly(fixture.Game, name);
    using var resolver = fixture.CreateResolver();
    Equal(valid, resolver.FindAssemblyPath(Request(name)), "Invalid PE overrides must not hide a valid candidate");
    var strongRequest = Request(name);
    strongRequest.SetPublicKeyToken([1, 2, 3, 4, 5, 6, 7, 8]);
    Equal(null, resolver.FindAssemblyPath(strongRequest), "An unsigned candidate cannot satisfy a strong-name request");

    // Use a framework assembly's real public key to exercise full-key to token
    // conversion, not only rejection of unsigned fixtures.
    var framework = typeof(Enumerable).Assembly;
    var signedPath = Path.Combine(fixture.Game, Path.GetFileName(framework.Location));
    File.Copy(framework.Location, signedPath);
    var signedRequest = framework.GetName();
    Equal(signedPath, resolver.FindAssemblyPath(signedRequest), "A matching real strong name must resolve");
    signedRequest.SetPublicKeyToken([1, 2, 3, 4, 5, 6, 7, 8]);
    Equal(null, resolver.FindAssemblyPath(signedRequest), "A different public key must not resolve");
}

static AssemblyName Request(string name, Version? version = null) =>
    new(name) { Version = version ?? new Version(1, 0, 0, 0) };

static string WriteAssembly(string directory, string name, Version? version = null,
    bool referenceAssembly = false, bool localAttribute = false,
    string attributeNamespace = "System.Runtime.CompilerServices")
{
    Directory.CreateDirectory(directory);
    var metadata = new MetadataBuilder();
    metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
    var assembly = metadata.AddAssembly(metadata.GetOrAddString(name), version ?? new Version(1, 0, 0, 0),
        default, default, (AssemblyFlags)0, AssemblyHashAlgorithm.None);
    metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
        MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
    var il = new BlobBuilder();

    if (referenceAssembly)
    {
        var systemRuntime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"),
            new Version(10, 0, 0, 0), default, default, (AssemblyFlags)0, default);
        var signature = metadata.GetOrAddBlob(new byte[] { 0x20, 0x00, 0x01 }); // instance void .ctor()
        EntityHandle constructor;
        if (localAttribute)
        {
            var baseType = metadata.AddTypeReference(systemRuntime,
                metadata.GetOrAddString("System"), metadata.GetOrAddString("Attribute"));
            metadata.AddTypeDefinition(TypeAttributes.Public, metadata.GetOrAddString(attributeNamespace),
                metadata.GetOrAddString("ReferenceAssemblyAttribute"), baseType,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var code = new BlobBuilder();
            var instructions = new InstructionEncoder(code);
            instructions.OpCode(ILOpCode.Ret);
            var body = new MethodBodyStreamEncoder(il).AddMethodBody(instructions);
            constructor = metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                MethodImplAttributes.IL, metadata.GetOrAddString(".ctor"), signature, body, MetadataTokens.ParameterHandle(1));
        }
        else
        {
            var type = metadata.AddTypeReference(systemRuntime, metadata.GetOrAddString(attributeNamespace),
                metadata.GetOrAddString("ReferenceAssemblyAttribute"));
            constructor = metadata.AddMemberReference(type, metadata.GetOrAddString(".ctor"), signature);
        }
        metadata.AddCustomAttribute(assembly, constructor, metadata.GetOrAddBlob(new byte[] { 1, 0, 0, 0 }));
    }

    var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
        new MetadataRootBuilder(metadata), il, flags: CorFlags.ILOnly);
    var bytes = new BlobBuilder();
    pe.Serialize(bytes);
    var path = Path.Combine(directory, name + ".dll");
    File.WriteAllBytes(path, bytes.ToArray());
    return path;
}

static void Equal(string? expected, string? actual, string detail) =>
    Assert(expected == actual, $"{detail}; expected '{expected ?? "<null>"}', got '{actual ?? "<null>"}'");

static void Assert(bool condition, string detail)
{
    if (!condition) throw new InvalidOperationException(detail);
}

sealed class Fixture : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tml-resolver-" + Guid.NewGuid().ToString("N"));
    public string Game => Path.Combine(_root, "game");
    public string Compatibility => Path.Combine(_root, "compat");
    public string Override => Path.Combine(_root, "patched");
    public string Libraries => Path.Combine(Game, "Libraries");
    public GameAssemblyResolver CreateResolver() => new(Game, Compatibility, Override);
    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
