using System.Runtime.InteropServices;

namespace MobileLauncher.Bootstrap.Runtime;

/// <summary>Copies one native library-tree snapshot without managed directory enumeration.</summary>
internal static class IosLibraryInventory
{
    public static string[] Read(string librariesDirectory)
    {
        nint inventory = Create(librariesDirectory);
        if (inventory == nint.Zero)
            throw new IOException("Could not allocate the native game library inventory.");

        try
        {
            string? error = Marshal.PtrToStringUTF8(Error(inventory));
            if (!string.IsNullOrEmpty(error))
                throw new IOException("Could not read the game library inventory: " + error);
            int count = Count(inventory);
            if (count < 0)
                throw new IOException("The native game library inventory is invalid.");

            var files = new string[count];
            for (int index = 0; index < count; index++)
            {
                nint path = PathAt(inventory, index);
                string? file = path == nint.Zero ? null : Marshal.PtrToStringUTF8(path);
                if (string.IsNullOrEmpty(file))
                    throw new IOException("The native game library inventory contains an invalid path.");
                files[index] = file;
            }
            return files;
        }
        finally
        {
            Destroy(inventory);
        }
    }

    [DllImport("main", EntryPoint = "tml_ios_library_inventory_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint Create([MarshalAs(UnmanagedType.LPUTF8Str)] string librariesDirectory);

    [DllImport("main", EntryPoint = "tml_ios_library_inventory_count", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Count(nint inventory);

    [DllImport("main", EntryPoint = "tml_ios_library_inventory_path", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint PathAt(nint inventory, int index);

    [DllImport("main", EntryPoint = "tml_ios_library_inventory_error", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint Error(nint inventory);

    [DllImport("main", EntryPoint = "tml_ios_library_inventory_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Destroy(nint inventory);
}
