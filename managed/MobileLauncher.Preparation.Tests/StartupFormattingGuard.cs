using Mono.Cecil;
using System.IO.Compression;

// The affected ARM64 interpreter crashes while formatting a char through this
// generic handler. Check emitted assemblies, including compiler-generated code,
// so a source-level rewrite cannot silently leave or reintroduce that call path.
internal static class StartupFormattingGuard
{
    private static readonly string[] Names = ["MobileLauncher.Host", "MobileLauncher.Bootstrap", "MobileLauncher.Ios"];

    internal static void VerifyDirectory(string directory)
    {
        foreach (string name in Names)
        {
            string path = Path.Combine(directory, name + ".dll");
            using var assembly = AssemblyDefinition.ReadAssembly(path);
            VerifyAssembly(assembly, name);
        }
        Console.WriteLine("PASS compiled Host, Bootstrap and Ios assemblies contain no DefaultInterpolatedStringHandler references");
    }

    internal static void VerifyIpa(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        foreach (string name in Names)
        {
            string suffix = ".app/launcher/" + name + ".dll";
            var entries = archive.Entries.Where(entry => entry.FullName.StartsWith("Payload/", StringComparison.Ordinal) &&
                entry.FullName.EndsWith(suffix, StringComparison.Ordinal)).ToArray();
            if (entries.Length != 1)
                throw new InvalidDataException("Expected one packaged launcher assembly: " + name);
            using var entryStream = entries[0].Open();
            using var bytes = new MemoryStream();
            entryStream.CopyTo(bytes);
            bytes.Position = 0;
            using var assembly = AssemblyDefinition.ReadAssembly(bytes);
            VerifyAssembly(assembly, name);
        }
        Console.WriteLine("PASS final IPA Host, Bootstrap and Ios assemblies contain no DefaultInterpolatedStringHandler references");
    }

    private static void VerifyAssembly(AssemblyDefinition assembly, string name)
    {
        if (assembly.Name.Name != name)
            throw new InvalidDataException("Unexpected assembly identity for " + name);
        foreach (var module in assembly.Modules)
        {
            if (module.GetTypeReferences().Any(type =>
                type.FullName == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler"))
            {
                throw new InvalidOperationException(name +
                    " still references DefaultInterpolatedStringHandler. Use explicit string conversions in launcher code.");
            }
        }
    }
}
