using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MobileLauncher.Ios;

/// <summary>Uses the native inventory and cache operations when running the iOS host.</summary>
internal static class IosPreparationFiles
{
    private static bool IsIosRuntime => OperatingSystem.IsIOS() ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TML_IOS"));

    internal static string[] LibraryFiles(string? gameDirectory, string[]? supplied)
    {
        if (supplied is null && IsIosRuntime)
            throw new InvalidOperationException("iOS game preparation requires the native library file inventory.");
        if (string.IsNullOrWhiteSpace(gameDirectory)) return [];

        string separator = Path.DirectorySeparatorChar.ToString();
        string root = Path.Combine(Path.GetFullPath(gameDirectory), "Libraries") + separator;
        string referenceSegment = separator + "ref" + separator;
        supplied ??= ReadManagedLibraryFiles(root);
        var paths = new List<string>(supplied.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in supplied)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(root, StringComparison.Ordinal) &&
                string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase) &&
                !fullPath.Contains(referenceSegment, StringComparison.OrdinalIgnoreCase) &&
                seen.Add(fullPath))
                paths.Add(fullPath);
        }
        return paths.ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string[] ReadManagedLibraryFiles(string root) =>
        Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories) : [];

    internal static void RemoveCache(string noJitRoot, string name)
    {
        if (IsIosRuntime)
        {
            int error = NativeRemoveCache(noJitRoot, name);
            if (error != 0)
                throw new IOException("Could not remove preparation cache '" + name + "' (native error " + error.ToString() + ").");
            return;
        }
        Directory.Delete(Path.Combine(noJitRoot, name), recursive: true);
    }

    internal static void PruneCaches(string noJitRoot, string keepKey)
    {
        try
        {
            if (IsIosRuntime)
            {
                int error = NativePruneCaches(noJitRoot, keepKey);
                if (error != 0)
                    Console.WriteLine("[iOS preparation] Could not remove older preparation caches (native error " + error.ToString() + ").");
                return;
            }
            PruneManagedCaches(noJitRoot, keepKey);
        }
        catch
        {
            // Pruning is best effort. Never fall back to managed directory walking on iOS.
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PruneManagedCaches(string noJitRoot, string keepKey)
    {
        foreach (string directory in Directory.EnumerateDirectories(noJitRoot))
        {
            string name = Path.GetFileName(directory);
            if (!string.Equals(name, keepKey, StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith(".staging-", StringComparison.Ordinal))
                Directory.Delete(directory, recursive: true);
        }
    }

    [DllImport("main", EntryPoint = "tml_ios_remove_preparation_cache", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeRemoveCache(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string noJitRoot,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("main", EntryPoint = "tml_ios_prune_preparation_caches", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativePruneCaches(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string noJitRoot,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string keepKey);
}
