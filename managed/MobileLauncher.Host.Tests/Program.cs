using MobileLauncher.Bootstrap;
using MobileLauncher.Bootstrap.Platform;
using MobileLauncher.Host;

string root = Path.Combine(Path.GetTempPath(), "tml-ios-handoff-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    string sourceA = Path.Combine(root, "game-a.dll");
    string sourceB = Path.Combine(root, "game-b.dll");
    File.WriteAllText(sourceA, "source-a");
    File.WriteAllText(sourceB, "source-b");
    string content = Path.Combine(root, "Content");
    Directory.CreateDirectory(content);
    var bridge = new TestBridge(Path.Combine(root, "files"), Path.Combine(root, "cache"));
    var supportAssembly = typeof(PreparedIosGameSession).Assembly;

    void Prepare(string source) => PreparedIosGameSession.Prepare(source, content, bridge, true, true, supportAssembly);
    GameBootstrap Take(string source) => PreparedIosGameSession.Take(source, content, bridge, true, true);
    void AssertNoPending(string description) => Expect<InvalidOperationException>(() => Take(sourceA), description);

    AssertNoPending("Launch without preparation is rejected");

    // Each mismatch must discard the pending result rather than allowing a later
    // invocation to accidentally launch the old selection.
    var mismatches = new (string Name, Action Take)[]
    {
        ("source path", () => Take(sourceB)),
        ("content path", () => PreparedIosGameSession.Take(sourceA, Path.Combine(root, "OtherContent"), bridge, true, true)),
        ("files directory", () => PreparedIosGameSession.Take(sourceA, content,
            bridge with { FilesDirectory = Path.Combine(root, "other-files") }, true, true)),
        ("cache directory", () => PreparedIosGameSession.Take(sourceA, content,
            bridge with { CacheDirectory = Path.Combine(root, "other-cache") }, true, true)),
        ("interpreter mode", () => PreparedIosGameSession.Take(sourceA, content, bridge, false, true)),
        ("Cecil mode", () => PreparedIosGameSession.Take(sourceA, content, bridge, true, false))
    };
    foreach (var mismatch in mismatches)
    {
        Prepare(sourceA);
        Expect<InvalidOperationException>(mismatch.Take, "Changed " + mismatch.Name + " is rejected");
        AssertNoPending("A rejected " + mismatch.Name + " cannot leave a reusable preparation");
    }
    Console.WriteLine("[PASS] Selection, directories and execution mode must match; rejected handoffs are discarded");

    Prepare(sourceA);
    File.AppendAllText(sourceA, "-changed-after-preparation");
    Expect<InvalidOperationException>(() => Take(sourceA), "Source changed after preparation is rejected");
    AssertNoPending("A changed source cannot leave a reusable preparation");

    GameBootstrap.DuringPreparation = path => File.AppendAllText(path, "-changed-during-preparation");
    Expect<IOException>(() => Prepare(sourceA), "Source changed during preparation is rejected");
    GameBootstrap.DuringPreparation = null;
    AssertNoPending("Interrupted source preparation is not published");
    Console.WriteLine("[PASS] Source changes during or after preparation invalidate the handoff");

    Prepare(sourceA);
    GameBootstrap.DuringPreparation = _ => throw new IOException("Simulated assembly preparation failure");
    Expect<IOException>(() => Prepare(sourceB), "Failed replacement preparation propagates its error");
    GameBootstrap.DuringPreparation = null;
    AssertNoPending("Failed replacement must discard the previous prepared game");

    Prepare(sourceA);
    PreparedIosGameSession.Discard();
    AssertNoPending("Discard removes a completed preparation");

    Prepare(sourceA);
    int callsBeforeMissingSupport = GameBootstrap.PreparationCalls;
    Expect<ArgumentNullException>(() => PreparedIosGameSession.Prepare(sourceB, content, bridge, true, true, null!),
        "Preparation requires the previously loaded support assembly");
    Assert(GameBootstrap.PreparationCalls == callsBeforeMissingSupport, "Missing support cannot enter bootstrap preparation");
    AssertNoPending("Missing support must not retain the previous prepared game");
    Console.WriteLine("[PASS] Failure and explicit discard prevent stale game reuse; preparation can recover");

    // Consume only at the end: the production protocol intentionally has no
    // reset switch once game code may have entered the CoreCLR process.
    Prepare(sourceA);
    var replacementSupport = typeof(string).Assembly;
    Assert(!ReferenceEquals(supportAssembly, replacementSupport), "Test inputs require distinct support handles");
    PreparedIosGameSession.Prepare(sourceB, content, bridge, true, true, replacementSupport);
    int callsBeforeTake = GameBootstrap.PreparationCalls;
    GameBootstrap prepared = Take(sourceB);
    Assert(prepared.PreparedPath == sourceB, "The second selection replaces the first");
    Assert(ReferenceEquals(prepared.AndroidBridge, bridge), "The prepared bootstrap instance and bridge are retained");
    Assert(ReferenceEquals(prepared.IosSupportAssembly, replacementSupport),
        "The exact supplied support assembly must reach bootstrap without rediscovery or fallback");
    Assert(GameBootstrap.PreparationCalls == callsBeforeTake, "Taking the game does not prepare it a second time");
    Expect<InvalidOperationException>(() => Take(sourceB), "Completed handoff is single use");
    Expect<InvalidOperationException>(() => Prepare(sourceA), "A process that entered the game cannot prepare another launch");
    Console.WriteLine("[PASS] Matching handoff retains preparation once and blocks subsequent game entry");
    Console.WriteLine("[PASS] The exact injected support assembly is retained through preparation and handoff");
    Console.WriteLine("ALL iOS GAME HANDOFF TESTS PASSED.");
    return 0;
}
finally
{
    GameBootstrap.DuringPreparation = null;
    Directory.Delete(root, recursive: true);
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("ASSERT FAILED: " + message);
}

static void Expect<T>(Action action, string message) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException("ASSERT FAILED: " + message);
}

internal sealed record TestBridge(string FilesDirectory, string CacheDirectory) : IAndroidBridge;
