# Engineering decisions

- Keep the shared Android converter and isolate JNI at the build boundary. The portable and Apple targets link the same conversion code and pinned native dependencies. The shipping interface currently invokes its synthetic probe only.
- Separate source-format discovery, inventory preflight, ownership, runtime initialization and gameplay. A matching header or a successful compilation cannot supply evidence for the later stages.
- Preserve the selected tML installation verifier on iOS. The inherited implementation forced a GOG classification after finding an Images directory. Removing that substitution exposes an outstanding platform integration requirement.
- Publish content using a same-volume directory swap. An interruption leaves either installation at the live name. Keep unidentified legacy backup directories for manual recovery.
- Build IPA candidates with a pinned loader reference and versioned artifact name. Manual publication protects the shared prerelease. GitHub lists macos-15-intel and macos-26-intel as Intel, and macos-15 and macos-26 as ARM64. Host architecture is independent of the arm64 iOS SDK target. [Runner reference](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)

- Decode FSB5 Vorbis through the pinned vgmstream and libvorbis code already shipped by the project. Check the bank envelope, sample metadata and packet boundaries first and stream PCM through a bounded sink. Use raw Vorbis packets in production. The optional independent host comparison uses Ogg solely to feed FFmpeg.
- Keep the Build 993 Unity 2019.4.15f1 iOS profile separate from Unity 2021.3 Android object layouts. PVRTC decode uses the MIT-licensed PowerVR SDK pinned at `63f0098acdc11ec9a072c30000d2fa670a955bee`. [Source and license](https://github.com/powervr-graphics/Native_SDK/tree/63f0098acdc11ec9a072c30000d2fa670a955bee)
- Keep CoreCLR initialization separate from SDL main-thread registration. The pinned SDL sets its main-thread ID from the first `SDL_SetMainReady` caller. Only the UIKit-thread graphics and game paths call it.
