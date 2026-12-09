using System.Runtime.CompilerServices;
using Mono.Cecil;

namespace MobileLauncher.Ios;

/// <summary>Exercises interpreter operations used by formatting and Cecil before game preparation.</summary>
public static class IosRuntimeCompatibility
{
    /// <summary>
    /// Runs on the caller's thread and reports each operation before entering it.
    /// The caller supplies a durable checkpoint sink; failures propagate to that caller.
    /// </summary>
    public static void Verify(Action<string> checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        checkpoint("runtime-compat-begin");
        VerifyPrimitives(checkpoint, "cold");
        VerifyPrimitives(checkpoint, "repeat");
        VerifyCecil(checkpoint);
        checkpoint("runtime-compat-complete");
    }

    private static void VerifyPrimitives(Action<string> checkpoint, string pass)
    {
        string prefix = "runtime-compat-" + pass + "-";
        checkpoint(prefix + "begin");

        checkpoint(prefix + "char-format-begin");
        Span<char> formatted = stackalloc char[2];
        formatted[1] = '!';
        if (!FormatValue('/', formatted, out int written) || written != 1 ||
            formatted[0] != '/' || formatted[1] != '!')
            throw new InvalidOperationException("The constrained character formatter returned an unexpected result.");
        checkpoint(prefix + "char-format-end");

        var first = new AssemblyNameReference("CompatibilityProbe.First", new Version(1, 0, 0, 0));
        var second = new AssemblyNameReference("CompatibilityProbe.Second", new Version(2, 0, 0, 0));
        AssemblyNameReference[] references = [first, second];

        checkpoint(prefix + "reference-count-begin");
        if (CountItems<AssemblyNameReference>(references) != 2)
            throw new InvalidOperationException("The reference array interface returned an unexpected count.");
        checkpoint(prefix + "reference-count-end");

        checkpoint(prefix + "reference-allocation-begin");
        var referenceCopy = AllocateItems<AssemblyNameReference>(2);
        if (referenceCopy.Length != 2 || referenceCopy[0] is not null || referenceCopy[1] is not null)
            throw new InvalidOperationException("The generic reference array allocation returned an unexpected result.");
        checkpoint(prefix + "reference-allocation-end");

        checkpoint(prefix + "reference-copy-begin");
        CopyItems<AssemblyNameReference>(references, referenceCopy);
        if (!ReferenceEquals(referenceCopy[0], first) || !ReferenceEquals(referenceCopy[1], second))
            throw new InvalidOperationException("The reference array interface did not preserve copied object identities.");
        checkpoint(prefix + "reference-copy-end");

        int[] values = [17, -23];
        checkpoint(prefix + "value-count-begin");
        if (CountItems<int>(values) != 2)
            throw new InvalidOperationException("The value array interface returned an unexpected count.");
        checkpoint(prefix + "value-count-end");

        checkpoint(prefix + "value-allocation-begin");
        var valueCopy = AllocateItems<int>(2);
        if (valueCopy.Length != 2 || valueCopy[0] != 0 || valueCopy[1] != 0)
            throw new InvalidOperationException("The generic value array allocation returned an unexpected result.");
        checkpoint(prefix + "value-allocation-end");

        checkpoint(prefix + "value-copy-begin");
        CopyItems<int>(values, valueCopy);
        if (valueCopy[0] != 17 || valueCopy[1] != -23)
            throw new InvalidOperationException("The value array interface did not preserve copied values.");
        checkpoint(prefix + "value-copy-end");
        checkpoint(prefix + "end");
    }

    // Keep the generic interface calls and allocation separate in IL and in the
    // crash stack. Successful host execution alone does not qualify the iOS runtime.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FormatValue<T>(T value, Span<char> destination, out int written)
        where T : ISpanFormattable =>
        value.TryFormat(destination, out written, default, null);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CountItems<T>(ICollection<T> items) => items.Count;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T[] AllocateItems<T>(int count) => new T[count];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CopyItems<T>(ICollection<T> items, T[] destination) =>
        items.CopyTo(destination, 0);

    private static void VerifyCecil(Action<string> checkpoint)
    {
        checkpoint("runtime-compat-cecil-read-begin");
        string source = typeof(IosNoJitPatcher).Assembly.Location;
        using (var assembly = AssemblyDefinition.ReadAssembly(source,
            new ReaderParameters { ReadingMode = ReadingMode.Deferred, InMemory = true }))
        {
            checkpoint("runtime-compat-cecil-read-end");
            var module = assembly.MainModule;

            // This invokes the exact Collection<AssemblyNameReference>(ICollection<T>)
            // path used by deferred metadata loading during game preparation.
            checkpoint("runtime-compat-cecil-assemblyrefs-begin");
            if (module.AssemblyReferences.Count == 0)
                throw new InvalidOperationException("Cecil did not read the launcher assembly references.");
            checkpoint("runtime-compat-cecil-assemblyrefs-end");

            checkpoint("runtime-compat-cecil-types-begin");
            var patcher = module.GetType("MobileLauncher.Ios.IosNoJitPatcher")
                ?? throw new InvalidOperationException("Cecil did not find the launcher patcher type.");
            checkpoint("runtime-compat-cecil-types-end");

            checkpoint("runtime-compat-cecil-methods-begin");
            bool found = false;
            var methods = patcher.Methods;
            for (int index = 0; index < methods.Count; index++)
            {
                if (methods[index].Name == nameof(IosNoJitPatcher.PrepareCachedAssemblies) && methods[index].HasBody)
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                throw new InvalidOperationException("Cecil did not read the launcher patcher methods.");
            checkpoint("runtime-compat-cecil-methods-end");
        }
        checkpoint("runtime-compat-cecil-complete");
    }
}
