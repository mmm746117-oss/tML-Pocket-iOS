using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Terraria.ModLoader.Engine;

public enum DistributionPlatform
{
    Unknown,
    Steam,
    GoG
}

// A compiled, independently executable model of the upstream verifier. The two
// Windows hashes describe synthetic test files, never a shipped Terraria binary.
// The production patcher must retain these checks instead of returning success.
internal static class InstallVerifier
{
    private static string VanillaExe = "Terraria.exe";
    private const string TerrariaVersion = "1.4.4.9";
    private static string CheckExe = $"Terraria_v{TerrariaVersion}.exe";
    internal static string vanillaExePath = null!;
    public static DistributionPlatform DistributionPlatform;
    private static string steamAPIPath = null!;
    private static string vanillaSteamAPI = null!;
    private static byte[] steamAPIHash = null!;
    private static byte[] gogHash = null!;
    private static byte[] steamHash = null!;
    private static bool IsSteamUnsupported = false;

    // Observable continuation: rejection must leave this count unchanged.
    public static int SuccessfulStarts;

    static InstallVerifier()
    {
        string portableRid = RuntimeInformation.RuntimeIdentifier;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            if (RuntimeInformation.ProcessArchitecture == Architecture.X86)
            {
                steamAPIPath = "/libsteam_api.dll";
                steamAPIHash = ToByteArray("6750595142dad4552d0f6f04973a7331");
            }
            else
            {
                steamAPIPath = "/steam_api64.dll";
                steamAPIHash = ToByteArray("3bae3a5ecad22eec751e154f68e09361");
            }

            vanillaSteamAPI = "steam_api.dll";
            gogHash = ToByteArray("3904d94bc51cacd61f8a77ac4b56ced7");
            steamHash = ToByteArray("582ec97def88a598455dc7f8d1bf047a");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            portableRid = "osx";
            steamAPIPath = "libsteam_api.dylib";
            vanillaSteamAPI = "libsteam_api.dylib";
            gogHash = ToByteArray("da2b740b4c6031df3a8b1f68b40cb82b");
            steamHash = ToByteArray("4512beef5d7607fa1771c3fdf6cdc712");
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            portableRid = "linux-x64";
            steamAPIPath = "libsteam_api.so";
            vanillaSteamAPI = "libsteam_api.so";
            gogHash = ToByteArray("9db40ef7cd4b37794cfe29e8866bb6b4");
            steamHash = ToByteArray("2ff21c600897a9485ca5ae645a06202d");
        }
        else
        {
            ErrorReporting.FatalExit("tModLoader.UnknownVerificationOS");
        }

        // A desktop-only action that must never survive the iOS constructor.
        throw new PlatformNotSupportedException("Desktop Steamworks discovery: " + portableRid + steamAPIPath);
    }

    internal static void Startup()
    {
        DistributionPlatform = DetectPlatform(out string detectionDetails);
        Console.WriteLine("Fixture distribution: " + DistributionPlatform + "; " + detectionDetails);
        if (DistributionPlatform == DistributionPlatform.GoG)
            CheckGoG();
        else
            CheckSteam();
        SuccessfulStarts++;
    }

    private static DistributionPlatform DetectPlatform(out string detectionDetails)
    {
        detectionDetails = "Unadapted desktop discovery";
        return DistributionPlatform.Steam;
    }

    private static bool HashMatchesFile(string path, byte[] hash)
    {
        using var md5 = MD5.Create();
        using var stream = File.OpenRead(path);
        return hash.SequenceEqual(md5.ComputeHash(stream));
    }

    private static byte[] ToByteArray(string hexString, bool forceLowerCase = true)
    {
        if (forceLowerCase) hexString = hexString.ToLowerInvariant();
        byte[] result = new byte[hexString.Length / 2];
        for (int i = 0; i < hexString.Length; i += 2)
            result[i / 2] = Convert.ToByte(hexString.Substring(i, 2), 16);
        return result;
    }

    private static void CheckSteam()
    {
        if (IsSteamUnsupported) return;
        throw new PlatformNotSupportedException("A desktop Steam client must not be launched on iOS");
    }

    private static void CheckGoG()
    {
        if (!HashMatchesFile(vanillaExePath, gogHash) && !HashMatchesFile(vanillaExePath, steamHash))
            ErrorReporting.FatalExit("tModLoader.GOGHashMismatch");

        if (Path.GetFileName(vanillaExePath) != CheckExe)
        {
            string pathToCheckExe = Path.Combine(Path.GetDirectoryName(vanillaExePath)!, CheckExe);
            File.Copy(vanillaExePath, pathToCheckExe);
        }
    }
}

internal static class ErrorReporting
{
    public static void FatalExit(string message) => throw new InvalidOperationException(message);
}
