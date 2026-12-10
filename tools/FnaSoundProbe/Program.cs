using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Content;

if (args.Length != 4 || !int.TryParse(args[2], out int frames) || frames <= 0 ||
    !int.TryParse(args[3], out int rate) || rate <= 0)
    throw new ArgumentException("Expected NATIVE_DIRECTORY SOUND_XNB FRAME_COUNT SAMPLE_RATE");

var native = Path.GetFullPath(args[0]);
var input = Path.GetFullPath(args[1]);
NativeLibrary.SetDllImportResolver(typeof(ContentManager).Assembly, (name, _, _) =>
{
    string? file = name switch
    {
        "FAudio" => "libFAudio.so.0",
        "SDL2" => "libSDL2-2.0.so.0",
        _ => null
    };
    return file is null ? IntPtr.Zero : NativeLibrary.Load(Path.Combine(native, file));
});

using var content = new ContentManager(new GameServiceContainer(), Path.GetDirectoryName(input)!);
var effect = content.Load<SoundEffect>(Path.GetFileNameWithoutExtension(input));
var duration = effect.Duration.TotalSeconds;
if (Math.Abs(duration - (double)frames / rate) > 0.002)
    throw new InvalidDataException($"Unexpected SoundEffect duration {duration:F6}s");

using var source = effect.CreateInstance();
source.Play();
if (source.State != SoundState.Playing)
    throw new InvalidOperationException($"FAudio did not start playback: {source.State}");
source.Stop();
Console.WriteLine($"PASS: FNA SoundEffect load and FAudio dummy-device playback, duration={duration:F6}s");
