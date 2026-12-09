using System.Reflection;
using MobileLauncher.Bootstrap;
using MobileLauncher.Bootstrap.Platform;

namespace MobileLauncher.Host;

/// <summary>
/// Transfers a completed worker preparation to the next UIKit-thread host invocation.
/// The prepared bootstrap is consumed once; imported game code is never loaded here.
/// </summary>
internal static class PreparedIosGameSession
{
    private static readonly object Sync = new();
    private static PendingGame? _pending;
    private static bool _preparing;
    private static bool _launchStarted;

    private sealed record GameIdentity(
        string AssemblyPath, string ContentRoot, string FilesDirectory, string CacheDirectory,
        bool NoJit, bool UseCecil, long AssemblyLength, DateTime AssemblyModified)
    {
        public static GameIdentity Capture(string assemblyPath, string contentRoot,
            IAndroidBridge bridge, bool noJit, bool useCecil)
        {
            var source = new FileInfo(Path.GetFullPath(assemblyPath));
            return new GameIdentity(source.FullName, Path.GetFullPath(contentRoot),
                Path.GetFullPath(bridge.FilesDirectory), Path.GetFullPath(bridge.CacheDirectory),
                noJit, useCecil, source.Length, source.LastWriteTimeUtc);
        }
    }

    private sealed record PendingGame(GameIdentity Identity, GameBootstrap Bootstrap);

    public static void Prepare(string assemblyPath, string contentRoot,
        IAndroidBridge bridge, bool noJit, bool useCecil, Assembly iosSupportAssembly)
    {
        lock (Sync)
        {
            if (_launchStarted)
                throw new InvalidOperationException("Restart the guest before launching tModLoader again.");
            if (_preparing)
                throw new InvalidOperationException("Game preparation is already running.");
            _pending = null;
            _preparing = true;
        }

        try
        {
            ArgumentNullException.ThrowIfNull(iosSupportAssembly);
            var identity = GameIdentity.Capture(assemblyPath, contentRoot, bridge, noJit, useCecil);
            var bootstrap = new GameBootstrap(bridge);
            bootstrap.PrepareIosManagedGame(identity.AssemblyPath, iosSupportAssembly);
            if (identity != GameIdentity.Capture(assemblyPath, contentRoot, bridge, noJit, useCecil))
                throw new IOException("The selected game changed during preparation. Prepare it again.");

            lock (Sync)
                _pending = new PendingGame(identity, bootstrap);
        }
        finally
        {
            lock (Sync)
                _preparing = false;
        }
    }

    public static GameBootstrap Take(string assemblyPath, string contentRoot,
        IAndroidBridge bridge, bool noJit, bool useCecil)
    {
        lock (Sync)
        {
            if (_launchStarted)
                throw new InvalidOperationException("Restart the guest before launching tModLoader again.");
            var prepared = _pending;
            _pending = null;
            if (_preparing || prepared is null)
                throw new InvalidOperationException("Game preparation has not completed. Prepare tModLoader before launching.");
            if (prepared.Identity != GameIdentity.Capture(assemblyPath, contentRoot, bridge, noJit, useCecil))
                throw new InvalidOperationException("The selected game or runtime settings changed after preparation. Prepare it again.");

            _launchStarted = true;
            return prepared.Bootstrap;
        }
    }

    public static void Discard()
    {
        lock (Sync)
            _pending = null;
    }
}
