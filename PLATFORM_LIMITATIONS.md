# Platform boundaries

The launcher reads files selected by the user or placed in its own storage. It has no supported access to another application's private installation. Owning the App Store Terraria app alone does not establish that compatible desktop content or exportable mobile resources are available.

CoreCLR supports a separately selected interpreter path. Prepared managed hooks and arbitrary runtime detours have different capabilities. The Cecil compatibility path rejects unsupported IL edits. Report which path actually ran. The debug flag alone does not prove a working JIT or successful hooks.

Treat each mod as third-party executable code with access to the running game's data. Use trusted sources, keep a separate test save and record dependencies. A .tmod header identifies a claimed version without authenticating the publisher.

Side-loading and signing can change the process entitlements. Record available process memory and actual runtime behavior on device. No performance claim follows from the M1's physical memory specification.
