using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace MobileLauncher.Bootstrap.Runtime;

/// <summary>Resolves game dependencies while keeping launcher detours isolated from release copies.</summary>
public sealed class GameAssemblyResolver : IDisposable
{
    private readonly string _assemblyDirectory;
    private readonly string? _compatibilityDirectory;
    private readonly string? _overrideDirectory;
    private readonly Lazy<IReadOnlyDictionary<string, string[]>> _assemblyIndex;

    public GameAssemblyResolver(
        string assemblyDirectory,
        string? compatibilityDirectory = null,
        string? overrideDirectory = null,
        string[]? libraryFiles = null)
    {
        if (IsIosRuntime() && libraryFiles is null)
            throw new ArgumentException("iOS game resolution requires the library inventory captured during preparation.", nameof(libraryFiles));
        _assemblyDirectory = Path.GetFullPath(assemblyDirectory);
        _compatibilityDirectory = compatibilityDirectory;
        _overrideDirectory = string.IsNullOrWhiteSpace(overrideDirectory)
            ? null
            : Path.GetFullPath(overrideDirectory);
        _assemblyIndex = new Lazy<IReadOnlyDictionary<string, string[]>>(
            () => BuildAssemblyIndex(Path.Combine(_assemblyDirectory, "Libraries"), libraryFiles),
            LazyThreadSafetyMode.ExecutionAndPublication);
        AssemblyLoadContext.Default.Resolving += OnResolving;
        AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
    }

    internal string? FindAssemblyPath(AssemblyName requestedAssembly)
    {
        var searchDirectories = new List<string>();
        if (!string.IsNullOrWhiteSpace(_overrideDirectory))
        {
            searchDirectories.Add(_overrideDirectory);
        }
        if (!string.IsNullOrWhiteSpace(_compatibilityDirectory))
        {
            searchDirectories.Add(_compatibilityDirectory);
        }

        searchDirectories.Add(_assemblyDirectory);
        var assemblyFile = requestedAssembly.Name + ".dll";
        var directCandidates = new List<string>();
        foreach (var directory in searchDirectories)
        {
            var candidate = Path.Combine(directory, assemblyFile);
            if (File.Exists(candidate))
            {
                directCandidates.Add(candidate);
            }
        }

        // Patched and app-owned assemblies normally resolve here. Do not scan every
        // imported library merely to confirm an exact match already found on disk.
        var resolvedPath = directCandidates.FirstOrDefault(candidate =>
            MatchesAssembly(candidate, requestedAssembly, requireExactVersion: true));
        if (resolvedPath is not null)
        {
            return resolvedPath;
        }

        _assemblyIndex.Value.TryGetValue(assemblyFile, out var indexedCandidates);
        indexedCandidates ??= [];
        // Preserve exact-version preference across all locations before accepting
        // a different version from an override or compatibility directory.
        resolvedPath = indexedCandidates.FirstOrDefault(candidate =>
            MatchesAssembly(candidate, requestedAssembly, requireExactVersion: true));
        resolvedPath ??= directCandidates.FirstOrDefault(candidate =>
            MatchesAssembly(candidate, requestedAssembly, requireExactVersion: false));
        resolvedPath ??= indexedCandidates.FirstOrDefault(candidate =>
            MatchesAssembly(candidate, requestedAssembly, requireExactVersion: false));

        return resolvedPath;
    }

    private Assembly? OnResolving(AssemblyLoadContext context, AssemblyName requestedAssembly)
    {
        var path = FindAssemblyPath(requestedAssembly);
        if (path is null)
        {
            return null;
        }

        Console.WriteLine($"[MobileLauncher.Bootstrap] Resolved {requestedAssembly.FullName} from {path}");
        return context.LoadFromAssemblyPath(path);
    }

    private Assembly? OnAssemblyResolve(object? sender, ResolveEventArgs args) =>
        OnResolving(AssemblyLoadContext.Default, new AssemblyName(args.Name));

    public void Dispose()
    {
        AssemblyLoadContext.Default.Resolving -= OnResolving;
        AppDomain.CurrentDomain.AssemblyResolve -= OnAssemblyResolve;
    }

    private static IReadOnlyDictionary<string, string[]> BuildAssemblyIndex(string libraryDirectory, string[]? libraryFiles)
    {
        // A supplied snapshot, including an empty one, is authoritative. In iOS
        // launches this came from the native worker; do not scan again on first bind.
        if (libraryFiles is null && !Directory.Exists(libraryDirectory))
        {
            return new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        }

        IEnumerable<string> files = libraryFiles is not null
            ? libraryFiles
            : Directory.EnumerateFiles(libraryDirectory, "*.dll", SearchOption.AllDirectories);
        return files
            .Select(path => (Name: Path.GetFileName(path)!, Path: path))
            .GroupBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(file => file.Path)
                    .OrderBy(GetAssemblyCandidatePriority)
                    .ToArray(),
                StringComparer.OrdinalIgnoreCase);
    }

    private static int GetAssemblyCandidatePriority(string path)
    {
        if (IsIosRuntime())
        {
            if (path.Contains($"{Path.DirectorySeparatorChar}runtimes{Path.DirectorySeparatorChar}ios", StringComparison.OrdinalIgnoreCase) ||
                path.Contains($"{Path.DirectorySeparatorChar}runtimes{Path.DirectorySeparatorChar}osx", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
            if (path.Contains($"{Path.DirectorySeparatorChar}runtimes{Path.DirectorySeparatorChar}unix{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
        }

        if (IsAndroidRuntime() &&
            path.Contains(
                $"{Path.DirectorySeparatorChar}runtimes{Path.DirectorySeparatorChar}linux{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (path.Contains(
                $"{Path.DirectorySeparatorChar}runtimes{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 2;
    }

    private static bool IsAndroidRuntime()
    {
        return OperatingSystem.IsAndroid() ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANDROID_ROOT"));
    }

    private static bool IsIosRuntime()
    {
        return OperatingSystem.IsIOS() ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TML_IOS"));
    }

    private static bool IsReferenceAssembly(MetadataReader metadata)
    {
        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            EntityHandle declaringType = attribute.Constructor.Kind switch
            {
                HandleKind.MemberReference => metadata.GetMemberReference(
                    (MemberReferenceHandle)attribute.Constructor).Parent,
                HandleKind.MethodDefinition => metadata.GetMethodDefinition(
                    (MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
                _ => default
            };
            StringHandle name;
            StringHandle @namespace;
            if (declaringType.Kind == HandleKind.TypeReference)
            {
                var type = metadata.GetTypeReference((TypeReferenceHandle)declaringType);
                name = type.Name;
                @namespace = type.Namespace;
            }
            else if (declaringType.Kind == HandleKind.TypeDefinition)
            {
                var type = metadata.GetTypeDefinition((TypeDefinitionHandle)declaringType);
                name = type.Name;
                @namespace = type.Namespace;
            }
            else
            {
                continue;
            }

            if (metadata.StringComparer.Equals(name, "ReferenceAssemblyAttribute") &&
                metadata.StringComparer.Equals(@namespace, "System.Runtime.CompilerServices"))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesAssembly(
        string path,
        AssemblyName requestedAssembly,
        bool requireExactVersion)
    {
        try
        {
            // Inspect only requested candidates, without loading imported code into
            // a temporary runtime context. This also rejects reference assemblies
            // placed in direct/override directories, not just Libraries/ref/.
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                return false;
            }
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
            {
                return false;
            }
            var definition = metadata.GetAssemblyDefinition();
            if (!string.Equals(metadata.GetString(definition.Name), requestedAssembly.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (requireExactVersion && requestedAssembly.Version is not null &&
                requestedAssembly.Version != new Version(0, 0, 0, 0) &&
                definition.Version != requestedAssembly.Version)
            {
                return false;
            }

            if (IsReferenceAssembly(metadata))
            {
                return false;
            }

            var requestedToken = requestedAssembly.GetPublicKeyToken();
            if (requestedToken is null || requestedToken.Length == 0)
            {
                return true;
            }
            var candidate = new AssemblyName();
            var publicKey = metadata.GetBlobBytes(definition.PublicKey);
            if ((definition.Flags & AssemblyFlags.PublicKey) != 0)
            {
                candidate.SetPublicKey(publicKey);
            }
            else
            {
                candidate.SetPublicKeyToken(publicKey);
            }
            var candidateToken = candidate.GetPublicKeyToken();
            return candidateToken is not null && requestedToken.SequenceEqual(candidateToken);
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
