// Exercises the real native host's profile selection and load requests. The
// loader and CoreCLR entry point are recorded fakes; this does not run iOS code.
#include <algorithm>
#include <dlfcn.h>
#include <fstream>
#include <iostream>
#include <map>
#include <pthread.h>
#include <stdexcept>

static int test_main_thread() { return 1; }
static void* test_dlopen(const char*, int);
static void* test_dlsym(void*, const char*);
#define pthread_main_np test_main_thread
#define dlopen test_dlopen
#define dlsym test_dlsym
#include "../native/src/ios_coreclr.cpp"
#undef pthread_main_np
#undef dlopen
#undef dlsym

namespace {
int fakeHandle;
int debugged = 1;
int initializations = 0;
std::string failingLoad;
std::vector<std::string> loads;
std::map<std::string, std::string> properties;

void require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}

void write_fixture(const fs::path& path) {
    fs::create_directories(path.parent_path());
    std::ofstream(path) << "fixture";
}

void fresh_process() {
    // No real libraries are loaded by this test, so resetting the host simulates
    // a fresh guest process without allowing production to retry a failed boot.
    g_host_handle = nullptr;
    g_coreclr_lib = nullptr;
    g_execute_assembly = nullptr;
    g_initialization_attempted = false;
    g_initialized_mode.store(-1);
    g_bcl_dir.clear();
    loads.clear();
    properties.clear();
    failingLoad.clear();
    initializations = 0;
}

int initialize(const char*, const char*, int count, const char** keys, const char** values,
               void** handle, unsigned int* domain) {
    ++initializations;
    for (int index = 0; index < count; ++index) properties[keys[index]] = values[index];
    *handle = &fakeHandle;
    *domain = 1;
    return 0;
}

int execute(void*, unsigned int, int, const char**, const char*, unsigned int*) { return 0; }

void verify_profile(const std::string& bundle, int mode, const std::string& native, const std::string& bcl) {
    fresh_process();
    require(ensure_coreclr_initialized(bundle, mode), "Selected runtime profile did not initialize");
    require(initializations == 1, "Runtime was not initialized exactly once");
    require(tml_ios_initialized_interp_mode() == mode, "Initialized runtime mode was not exposed accurately");
    require(std::string(getenv("TML_IOS_RUNTIME_NATIVE_DIR")) == native, "Managed resolver received the wrong runtime directory");
    require(std::string(getenv("TML_IOS_RUNTIME_BCL_DIR")) == bcl, "Runtime BCL directory is wrong");
    require(std::string(getenv("TML_IOS_RUNTIME_FLAVOR")) == (mode == 0 ? "jit" : "interpreter"), "Wrong runtime flavor");
    require(g_bcl_dir == bcl, "CoreLib contract points at another runtime profile");
    char corelib[2048];
    host_get_runtime_property("SYSTEM_CORELIB_DIRECTORY", corelib, sizeof(corelib), &g_bcl_dir);
    require(corelib == bcl, "CoreLib contract returned the wrong directory");

    const std::string opposite = mode == 0 ? bundle + "/runtime/interpreter/bcl/" : bundle + "/runtime/bcl/";
    require(properties["TRUSTED_PLATFORM_ASSEMBLIES"].find(bcl + "/System.Private.CoreLib.dll") != std::string::npos,
        "The selected CoreLib is not in TPA");
    require(properties["TRUSTED_PLATFORM_ASSEMBLIES"].find(opposite) == std::string::npos &&
        properties["APP_PATHS"].find(opposite.substr(0, opposite.size() - 1)) == std::string::npos,
        "The other profile leaked into managed assembly search paths");
    require(properties["NATIVE_DLL_SEARCH_DIRECTORIES"].rfind(native + ":", 0) == 0,
        "Native search does not prefer the selected runtime");

    for (const auto& path : loads) {
        const std::string name = fs::path(path).filename().string();
        if (name.rfind("libSystem.", 0) == 0 || name == "libcoreclr.dylib" ||
            name == "libclrjit.dylib" || name == "libclrinterpreter.dylib") {
            require(path == native + "/" + name, "Runtime library loaded from the wrong profile or fallback path");
            require(mode == 0 || (name != "libclrjit.dylib" && name != "libclrinterpreter.dylib"),
                "Interpreter mode loaded a separate JIT or interpreter library");
        }
    }
    require(std::count(loads.begin(), loads.end(), native + "/libcoreclr.dylib") == 1,
        "The selected CoreCLR was not loaded exactly once");
}

void verify_touch_routing(const std::string& bundle, const std::string& root) {
    const auto gameplay = bundle + "/launcher/MobileLauncher.Gameplay.dll";
    for (bool bundled : {false, true}) {
        if (bundled) write_fixture(gameplay);
        else fs::remove(gameplay);
        for (int nativeHooks : {0, 1}) {
            setenv("TML_IOS_NATIVE_MONOMOD", nativeHooks ? "1" : "0", 1);
            for (int mode : {0, 3}) {
                configure_common_env(bundle, root + "/Documents", root + "/Caches", mode);
                const bool expectsSdlFallback = mode == 0 && nativeHooks == 1 && !bundled;
                require(std::string(getenv("SDL_TOUCH_MOUSE_EVENTS")) == (expectsSdlFallback ? "1" : "0"),
                    "Touch routing duplicates native input or disables the unbundled SDL fallback");
                require(std::string(getenv("SDL_MOUSE_TOUCH_EVENTS")) == "0",
                    "Physical mouse input must not synthesize touch controls");
            }
        }
    }
    unsetenv("TML_IOS_NATIVE_MONOMOD");
}
}

static void* test_dlopen(const char* path, int) {
    loads.emplace_back(path);
    return failingLoad == path ? nullptr : &fakeHandle;
}

static void* test_dlsym(void*, const char* name) {
    if (std::strcmp(name, "coreclr_initialize") == 0) return reinterpret_cast<void*>(initialize);
    if (std::strcmp(name, "coreclr_execute_assembly") == 0) return reinterpret_cast<void*>(execute);
    return nullptr;
}

extern "C" void SDL_SetMainReady(void) {}
extern "C" int tml_ios_is_jit_enabled(void) { return debugged; }
extern "C" uint64_t tml_ios_available_memory_bytes(void) { return 8ULL * 1024 * 1024 * 1024; }
extern "C" void tml_pocket_managed_log(int, const char*) {}

int main() {
    char pattern[] = "/tmp/tml-runtime-profiles-XXXXXX";
    const char* root = mkdtemp(pattern);
    if (!root) return 1;
    const std::string bundle = std::string(root) + "/app";
    try {
        write_fixture(bundle + "/launcher/MobileLauncher.Host.dll");
        for (const auto& profile : {select_runtime_layout(bundle, 0), select_runtime_layout(bundle, 3)}) {
            write_fixture(profile.native_directory + "/libcoreclr.dylib");
            write_fixture(profile.bcl_directory + "/System.Private.CoreLib.dll");
            write_fixture(profile.bcl_directory + "/System.Runtime.dll");
        }

        verify_touch_routing(bundle, root);

        const auto jitTracePath = fs::path(root) / "Diagnostics/coreclr-jit-startup.log";
        require(!previous_jit_startup_incomplete(root), "Missing startup trace blocked first JIT launch");
        write_fixture(jitTracePath);
        require(!previous_jit_startup_incomplete(root), "Unrelated file blocked first JIT launch");
        {
            std::ofstream(jitTracePath) << "1 cold-start profile=jit\n2 initialize-enter debugged=1 interp=0\n";
            require(previous_jit_startup_incomplete(root), "Interrupted JIT boot was not detected");
            std::ofstream(jitTracePath, std::ios::app) << "3 coreclr-initialize-return hr=0x80004005 host=0\n";
            require(previous_jit_startup_incomplete(root), "Failed JIT boot was accepted");
            std::ofstream(jitTracePath, std::ios::app) << "4 coreclr-initialize-return hr=0x00000000 host=1\n";
            require(!previous_jit_startup_incomplete(root), "Completed JIT boot was incorrectly blocked");
            std::ofstream(jitTracePath, std::ios::app) << "5 cold-start profile=jit\n";
            require(previous_jit_startup_incomplete(root), "New interrupted JIT boot was hidden by old success");
        }

        begin_checkpoints(root, "profile-test.log", true);
        begin_startup_trace(0);
        startup_trace("first attempt");
        begin_startup_trace(0);
        coreclr_error_writer("synthetic failure\nsecond line");
        {
            std::ifstream stream(fs::path(root) / "Diagnostics/coreclr-jit-startup.log");
            const std::string trace((std::istreambuf_iterator<char>(stream)), {});
            require(trace.find("first attempt") == std::string::npos,
                "A new cold attempt retained the previous startup trace");
            require(trace.find("coreclr-error synthetic failure second line") != std::string::npos,
                "Native error details were not persisted or escaped");
        }

        verify_profile(bundle, 3, bundle + "/Frameworks/Interpreter", bundle + "/runtime/interpreter/bcl");
        verify_profile(bundle, 0, bundle + "/Frameworks", bundle + "/runtime/bcl");
        {
            std::ifstream stream(fs::path(root) / "Diagnostics/coreclr-jit-startup.log");
            const std::string trace((std::istreambuf_iterator<char>(stream)), {});
            require(trace.find("cold-start profile=jit") != std::string::npos &&
                trace.find("initialize-enter debugged=1 interp=0") != std::string::npos &&
                trace.find("coreclr-initialize-return hr=0x00000000 host=1") != std::string::npos &&
                trace.find("contract-corelib-directory-returned") != std::string::npos,
                "JIT cold startup and host contract checkpoints were not persisted");
            require(trace.find("cold-start profile=interpreter") == std::string::npos,
                "Latest cold startup trace was not isolated from previous profile");
        }
        // The separately built JIT-only candidate must never preload an interpreter.
        const auto runtimeSource = fs::path(bundle) / "runtime/runtime-source.txt";
        std::ofstream(runtimeSource) << "JIT-only overlay 11.0.0\n";
        verify_profile(bundle, 0, bundle + "/Frameworks", bundle + "/runtime/bcl");
        require(std::find(loads.begin(), loads.end(), bundle + "/Frameworks/libclrinterpreter.dylib") == loads.end(),
            "JIT-only candidate preloaded an interpreter library");
        {
            std::ifstream stream(jitTracePath);
            const std::string trace((std::istreambuf_iterator<char>(stream)), {});
            require(trace.find("jit-overlay-kind=jit-only") != std::string::npos,
                "Clean JIT candidate provenance was not persisted");
        }
        fresh_process();
        write_fixture(bundle + "/Frameworks/libclrinterpreter.dylib");
        require(!ensure_coreclr_initialized(bundle, 0) && initializations == 0 && loads.empty(),
            "JIT-only profile accepted a stray interpreter library");
        fs::remove(bundle + "/Frameworks/libclrinterpreter.dylib");
        fs::remove(runtimeSource);
        verify_profile(bundle, 0, bundle + "/Frameworks", bundle + "/runtime/bcl");

        debugged = 0;
        fresh_process();
        require(tml_ios_initialized_interp_mode() == -1, "Cold process reported an initialized runtime");
        require(tml_ios_prepare_runtime(bundle.c_str(), root, root, 0, 1) == -4,
            "Force JIT silently selected another runtime without debug authorization");
        require(loads.empty() && initializations == 0 && !g_initialization_attempted,
            "Rejected Force JIT request touched runtime libraries");
        require(std::string(tml_ios_last_error()).find("debug-authorized process") != std::string::npos,
            "Rejected Force JIT request did not explain the missing authorization");
        require(!ensure_coreclr_initialized(bundle, 0) && loads.empty(),
            "Direct initialization bypassed the JIT authorization check");
        verify_profile(bundle, 3, bundle + "/Frameworks/Interpreter", bundle + "/runtime/interpreter/bcl");
        debugged = 1;
        require(tml_ios_initialized_interp_mode() == 3,
            "Existing interpreter runtime was lost after debugger authorization changed");
        require(!check_mode(0), "Warm interpreter-to-JIT switch was accepted");
        {
            std::ifstream jit(fs::path(root) / "Diagnostics/coreclr-jit-startup.log");
            std::ifstream interpreter(fs::path(root) / "Diagnostics/coreclr-interpreter-startup.log");
            const std::string jitTrace((std::istreambuf_iterator<char>(jit)), {});
            const std::string interpTrace((std::istreambuf_iterator<char>(interpreter)), {});
            require(jitTrace.find("cold-start profile=jit") != std::string::npos &&
                jitTrace.find("initialize-enter debugged=1 interp=0") != std::string::npos &&
                interpTrace.find("cold-start profile=interpreter") != std::string::npos,
                "A successful interpreter launch erased the separate JIT startup trace");
        }

        fresh_process();
        failingLoad = bundle + "/Frameworks/Interpreter/libSystem.Native.dylib";
        require(!ensure_coreclr_initialized(bundle, 3) && initializations == 0,
            "A failed interpreter dependency reached CoreCLR initialization");
        require(loads == std::vector<std::string>{failingLoad}, "A failed dependency fell back to another runtime");
        const auto previousLoads = loads;
        require(!ensure_coreclr_initialized(bundle, 0) && loads == previousLoads,
            "A failed partial boot was allowed to switch runtime profiles");

        fresh_process();
        failingLoad = bundle + "/Frameworks/Interpreter/libcoreclr.dylib";
        require(!ensure_coreclr_initialized(bundle, 3) && initializations == 0,
            "A failed interpreter CoreCLR load reached initialization");
        require(std::find(loads.begin(), loads.end(), bundle + "/Frameworks/libcoreclr.dylib") == loads.end() &&
            std::find(loads.begin(), loads.end(), "@rpath/libcoreclr.dylib") == loads.end(),
            "A failed CoreCLR load fell back to the JIT runtime");

        fresh_process();
        fs::remove(bundle + "/runtime/interpreter/bcl/System.Private.CoreLib.dll");
        require(!ensure_coreclr_initialized(bundle, 3) && loads.empty() && initializations == 0,
            "An incomplete native/CoreLib pair loaded runtime images");

        fs::remove_all(root);
        std::cout << "PASS: runtime profiles keep native libraries and CoreLib paired, reject cross-profile fallback, and lock failed startup\n";
        return 0;
    } catch (const std::exception& error) {
        fs::remove_all(root);
        std::cerr << "FAIL: " << error.what() << '\n';
        return 1;
    }
}
