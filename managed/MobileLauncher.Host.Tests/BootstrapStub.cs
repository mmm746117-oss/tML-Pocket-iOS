using System.Reflection;

// The production session-transfer code is linked into this host-only regression
// executable. Counted bootstrap work keeps these protocol tests independent of
// UIKit, CoreCLR embedding and Cecil, which have their own build/device gates.
namespace MobileLauncher.Bootstrap.Platform
{
    public interface IAndroidBridge
    {
        string FilesDirectory { get; }
        string CacheDirectory { get; }
    }
}

namespace MobileLauncher.Bootstrap
{
    public sealed class GameBootstrap(Platform.IAndroidBridge bridge)
    {
        public static int PreparationCalls { get; private set; }
        public static Action<string>? DuringPreparation { get; set; }
        public string? PreparedPath { get; private set; }
        public Assembly? IosSupportAssembly { get; private set; }
        public Platform.IAndroidBridge AndroidBridge { get; } = bridge;

        public void PrepareIosManagedGame(string assemblyPath, Assembly iosSupportAssembly)
        {
            PreparationCalls++;
            DuringPreparation?.Invoke(assemblyPath);
            PreparedPath = assemblyPath;
            IosSupportAssembly = iosSupportAssembly;
        }
    }
}
