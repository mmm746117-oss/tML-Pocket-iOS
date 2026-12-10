#include "ios_host.h"

#define SDL_MAIN_HANDLED
#include <SDL3/SDL_main.h>

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <thread>
#if defined(__APPLE__) && defined(__aarch64__)
#include <mach/mach.h>
#include <mach/arm/thread_status.h>
#include <mach/vm_map.h>
#include <mach/vm_region.h>
#include <mach-o/dyld.h>
#include <mach-o/loader.h>
#endif
#include <cstdint>
#include <ctime>
#include <fcntl.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <strings.h>
#include <dlfcn.h>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <memory>
#include <pthread.h>
#include <string>
#include <unordered_set>
#include <unistd.h>
#include <vector>

namespace fs = std::filesystem;

namespace {

using CoreClrInitializeFn = int (*)(
    const char* exePath,
    const char* appDomainFriendlyName,
    int propertyCount,
    const char** propertyKeys,
    const char** propertyValues,
    void** hostHandle,
    unsigned int* domainId);

using CoreClrExecuteAssemblyFn = int (*)(
    void* hostHandle,
    unsigned int domainId,
    int argc,
    const char** argv,
    const char* managedAssemblyPath,
    unsigned int* exitCode);

using CoreClrErrorWriterFn = void (*)(const char* message);
using CoreClrSetErrorWriterFn = int (*)(CoreClrErrorWriterFn errorWriter);

struct TmlHostRuntimeContract {
    size_t size;
    void* context;
    size_t (*get_runtime_property)(
        const char* key,
        char* value_buffer,
        size_t value_buffer_size,
        void* contract_context);
    bool (*bundle_probe)(const char* path, int64_t* offset, int64_t* size, int64_t* compressed_size);
    const void* (*pinvoke_override)(const char* library_name, const char* entry_point_name);
    bool (*external_assembly_probe)(const char* path, void** data_start, int64_t* size);
    bool (*get_native_code_data)(const void* context, void* data);
};

std::mutex g_mutex;
std::mutex g_runtime_run;
std::atomic<int> g_initialized_mode{-1};
bool g_initialization_attempted = false;
std::string g_checkpoint_path;
std::string g_startup_trace_path;
std::string g_last_error;
std::string g_bcl_dir;
TmlHostRuntimeContract g_host_contract{};
void* g_coreclr_lib = nullptr;
void* g_host_handle = nullptr;
unsigned int g_domain_id = 0;
CoreClrExecuteAssemblyFn g_execute_assembly = nullptr;

void checkpoint(const char* stage) {
    std::string path;
    {
        std::lock_guard lock(g_mutex);
        path = g_checkpoint_path;
    }
    if (path.empty() || !stage) return;
    char row[256];
    int count = std::snprintf(row, sizeof(row), "%lld %llu %s\n",
        static_cast<long long>(std::time(nullptr)),
        static_cast<unsigned long long>(tml_ios_available_memory_bytes()), stage);
    int fd = open(path.c_str(), O_WRONLY | O_CREAT | O_APPEND, 0600);
    if (fd < 0) return;
    if (count > 0 && count < static_cast<int>(sizeof(row))) {
        write(fd, row, static_cast<size_t>(count));
        fsync(fd);
    }
    close(fd);
}

void begin_checkpoints(const char* docs_dir, const char* name, bool reset) {
    auto folder = fs::path(docs_dir) / "Diagnostics";
    std::error_code ec;
    fs::create_directories(folder, ec);
    auto path = folder / name;
    if (reset) fs::remove(path, ec);
    std::lock_guard lock(g_mutex);
    g_checkpoint_path = path.string();
    // A later game/preparation checkpoint must not redirect an active trace.
    // Select its file only when a new cold startup actually begins.
}

// Keep the latest cold attempt in its own file. Do not send callbacks from
// inside CoreCLR's runtime contract or from its watchdog thread.
void startup_trace(const char* message, bool durable = true) {
    std::string path;
    {
        std::lock_guard lock(g_mutex);
        path = g_startup_trace_path;
    }
    if (path.empty() || !message) return;
    std::string line = std::to_string(static_cast<long long>(std::time(nullptr))) + " ";
    for (const char* p = message; *p && line.size() < 4096; ++p) {
        line += (*p == '\n' || *p == '\r') ? ' ' : *p;
    }
    line += '\n';
    int fd = open(path.c_str(), O_WRONLY | O_CREAT | O_APPEND, 0600);
    if (fd < 0) return;
    write(fd, line.data(), line.size());
    if (durable) fsync(fd);
    close(fd);
}

void begin_startup_trace(int interp_mode) {
    std::string path;
    {
        std::lock_guard lock(g_mutex);
        if (g_checkpoint_path.empty()) {
            g_startup_trace_path.clear();
            return;
        }
        g_startup_trace_path = (fs::path(g_checkpoint_path).parent_path() /
            (interp_mode == 0 ? "coreclr-jit-startup.log" : "coreclr-interpreter-startup.log")).string();
        path = g_startup_trace_path;
    }
    if (!path.empty()) {
        int fd = open(path.c_str(), O_WRONLY | O_CREAT | O_TRUNC, 0600);
        if (fd >= 0) { fsync(fd); close(fd); }
    }
}

// Use the last isolated JIT trace to avoid repeated Automatic-mode startup
// crashes. Only a completed native initialization clears the failure; explicit
// JIT selection is still a deliberate retry. Never switch loaded runtimes.
bool previous_jit_startup_incomplete(const char* docs_dir) {
    if (!docs_dir || !*docs_dir) return false;
    std::ifstream stream(fs::path(docs_dir) / "Diagnostics/coreclr-jit-startup.log");
    if (!stream) return false;
    bool started = false;
    bool ready = false;
    std::string row;
    while (std::getline(stream, row)) {
        const auto separator = row.find(' ');
        if (separator == std::string::npos) continue;
        const std::string stage = row.substr(separator + 1);
        if (stage == "cold-start profile=jit") {
            started = true;
            ready = false;
        } else if (started && stage.rfind("coreclr-initialize-return hr=0x", 0) == 0) {
            unsigned hr = 0;
            int host = 0;
            if (std::sscanf(stage.c_str(), "coreclr-initialize-return hr=0x%X host=%d", &hr, &host) == 2)
                ready = (hr & 0x80000000u) == 0 && host == 1;
        }
    }
    return started && !ready;
}

#if defined(__APPLE__) && defined(__aarch64__)
// Sample the initializing thread without suspending it, calling into UIKit,
// resolving symbols under the dyld lock, or trying to recover in-process.
// Image bases are recorded before initialization to support offline symbolication.
// Inspect existing mappings in this process only. Do not read their bytes,
// change protections, or try to recover from a generated-code fault.
void trace_startup_region(const char* label, uint64_t address) {
    vm_address_t start = static_cast<vm_address_t>(address);
    vm_size_t size = 0;
    vm_region_basic_info_data_64_t info{};
    mach_msg_type_number_t count = VM_REGION_BASIC_INFO_COUNT_64;
    mach_port_t object = MACH_PORT_NULL;
    const kern_return_t result = vm_region_64(mach_task_self(), &start, &size,
        VM_REGION_BASIC_INFO_64, reinterpret_cast<vm_region_info_t>(&info), &count, &object);
    if (object != MACH_PORT_NULL) mach_port_deallocate(mach_task_self(), object);
    char row[320];
    if (result == KERN_SUCCESS) {
        const bool contains = address >= start && address - start < size;
        std::snprintf(row, sizeof(row),
            "init-region %s address=0x%llx contains=%d start=0x%llx size=0x%llx prot=%d maxprot=%d",
            label, static_cast<unsigned long long>(address), contains ? 1 : 0,
            static_cast<unsigned long long>(start), static_cast<unsigned long long>(size),
            static_cast<int>(info.protection), static_cast<int>(info.max_protection));
    } else {
        std::snprintf(row, sizeof(row), "init-region %s address=0x%llx query-result=%d",
            label, static_cast<unsigned long long>(address), static_cast<int>(result));
    }
    startup_trace(row);
}

class StartupWatchdog {
public:
    StartupWatchdog() {
        thread_ = mach_thread_self();
        try {
            worker_ = std::thread([this] {
                const auto start = std::chrono::steady_clock::now();
                std::unique_lock<std::mutex> lock(mutex_);
                for (int seconds : {2, 5, 10, 20, 40, 80}) {
                    if (condition_.wait_until(lock, start + std::chrono::seconds(seconds),
                            [this] { return finished_; })) return;
                    arm_thread_state64_t state{};
                    mach_msg_type_number_t count = ARM_THREAD_STATE64_COUNT;
                    kern_return_t result = thread_get_state(thread_, ARM_THREAD_STATE64,
                        reinterpret_cast<thread_state_t>(&state), &count);
                    char row[256];
                    if (result == KERN_SUCCESS) {
                        std::snprintf(row, sizeof(row),
                            "init-still-running elapsed=%ds pc=0x%llx lr=0x%llx sp=0x%llx available=%llu",
                            seconds,
                            static_cast<unsigned long long>(arm_thread_state64_get_pc(state)),
                            static_cast<unsigned long long>(arm_thread_state64_get_lr(state)),
                            static_cast<unsigned long long>(arm_thread_state64_get_sp(state)),
                            static_cast<unsigned long long>(tml_ios_available_memory_bytes()));
                    } else {
                        std::snprintf(row, sizeof(row), "init-still-running elapsed=%ds thread_get_state=%d",
                            seconds, static_cast<int>(result));
                    }
                    lock.unlock();
                    startup_trace(row);
                    if (result == KERN_SUCCESS) {
                        trace_startup_region("pc", arm_thread_state64_get_pc(state));
                        trace_startup_region("lr", arm_thread_state64_get_lr(state));
                    }
                    lock.lock();
                }
            });
        } catch (...) {
            startup_trace("watchdog-thread-unavailable");
        }
    }
    ~StartupWatchdog() {
        {
            std::lock_guard<std::mutex> lock(mutex_);
            finished_ = true;
        }
        condition_.notify_all();
        if (worker_.joinable()) worker_.join();
        mach_port_deallocate(mach_task_self(), thread_);
    }
private:
    thread_t thread_ = MACH_PORT_NULL;
    std::mutex mutex_;
    std::condition_variable condition_;
    bool finished_ = false;
    std::thread worker_;
};

void trace_loaded_images() {
    const uint32_t count = _dyld_image_count();
    for (uint32_t i = 0; i < count; ++i) {
        const char* name = _dyld_get_image_name(i);
        if (!name) continue;
        const char* base = std::strrchr(name, '/');
        base = base ? base + 1 : name;
        // Record basenames only. No app data or user paths are collected.
        char row[256];
        const auto* header = _dyld_get_image_header(i);
        std::snprintf(row, sizeof(row), "image base=%p %s",
            static_cast<const void*>(header), base);
        startup_trace(row, false);
        // Include executable segment bounds for the runtime, so anonymous
        // generated code can be distinguished from a fault inside a dylib.
        if (std::strncmp(base, "libclr", 6) != 0 && std::strcmp(base, "libcoreclr.dylib") != 0) continue;
        if (!header || header->magic != MH_MAGIC_64) continue;
        const auto* mh = reinterpret_cast<const mach_header_64*>(header);
        const auto* command = reinterpret_cast<const uint8_t*>(mh + 1);
        size_t remaining = mh->sizeofcmds;
        const auto slide = _dyld_get_image_vmaddr_slide(i);
        for (uint32_t index = 0; index < mh->ncmds && remaining >= sizeof(load_command); ++index) {
            const auto* lc = reinterpret_cast<const load_command*>(command);
            if (lc->cmdsize < sizeof(load_command) || lc->cmdsize > remaining) break;
            if (lc->cmd == LC_UUID && lc->cmdsize >= sizeof(uuid_command)) {
                const auto* uuid = reinterpret_cast<const uuid_command*>(lc);
                char hex[33]{};
                for (size_t byte = 0; byte < 16; ++byte) {
                    std::snprintf(hex + byte * 2, 3, "%02x", static_cast<unsigned>(uuid->uuid[byte]));
                }
                std::snprintf(row, sizeof(row), "image-uuid %s %s", hex, base);
                startup_trace(row, false);
            }
            if (lc->cmd == LC_SEGMENT_64 && lc->cmdsize >= sizeof(segment_command_64)) {
                const auto* segment = reinterpret_cast<const segment_command_64*>(command);
                if (segment->initprot & VM_PROT_EXECUTE) {
                    const auto start = static_cast<unsigned long long>(segment->vmaddr + slide);
                    std::snprintf(row, sizeof(row), "image-exec start=0x%llx end=0x%llx %s",
                        start, start + static_cast<unsigned long long>(segment->vmsize), base);
                    startup_trace(row, false);
                }
            }
            remaining -= lc->cmdsize;
            command += lc->cmdsize;
        }
    }
    // Flush the complete map once rather than synchronously writing every image.
    startup_trace("image-list-end");
}
#else
void trace_loaded_images() {}
#endif

void coreclr_error_writer(const char* message) {
    if (message && *message) {
        checkpoint("coreclr-error-writer");
        startup_trace((std::string("coreclr-error ") + message).c_str());
    }
}

size_t host_get_runtime_property(
    const char* key,
    char* value_buffer,
    size_t value_buffer_size,
    void* contract_context) {
    if (!key || !contract_context) {
        return static_cast<size_t>(-1);
    }
    if (std::strcmp(key, "SYSTEM_CORELIB_DIRECTORY") != 0) {
        startup_trace((std::string("contract-unknown-key ") + key).c_str());
        return static_cast<size_t>(-1);
    }
    const auto* dir = static_cast<const std::string*>(contract_context);
    if (value_buffer == nullptr) {
        checkpoint("corelib-directory-size-query");
        startup_trace("contract-corelib-directory-size-query");
    }
    size_t needed = dir->size() + 1;
    if (value_buffer != nullptr && value_buffer_size >= needed) {
        std::memcpy(value_buffer, dir->c_str(), needed);
        checkpoint("corelib-directory-returned");
        startup_trace("contract-corelib-directory-returned");
    }
    return needed;
}

void set_error(std::string msg) {
    {
        std::lock_guard lock(g_mutex);
        g_last_error = msg;
    }
    // UI/log callbacks may read the error or record another checkpoint.
    if (!msg.empty()) {
        startup_trace((std::string("host-error ") + msg).c_str());
        tml_pocket_managed_log(6, msg.c_str());
    }
}

void collect_dlls(const fs::path& dir, std::unordered_set<std::string>& seen, std::string& tpa) {
    std::error_code ec;
    if (!fs::exists(dir, ec) || !fs::is_directory(dir, ec)) {
        return;
    }
    for (const auto& entry : fs::directory_iterator(dir, ec)) {
        if (!entry.is_regular_file(ec)) {
            continue;
        }
        auto ext = entry.path().extension().string();
        if (ext != ".dll" && ext != ".DLL") {
            continue;
        }
        auto fname = entry.path().filename().string();
        if (!seen.insert(fname).second) {
            continue;
        }
        if (!tpa.empty()) {
            tpa.push_back(':');
        }
        tpa += entry.path().string();
    }
}

struct RuntimeLayout {
    bool interpreter;
    std::string flavor;
    std::string native_directory;
    std::string bcl_directory;
};

RuntimeLayout select_runtime_layout(const std::string& bundle, int interp_mode) {
    if (interp_mode != 0) {
        return {true, "interpreter", bundle + "/Frameworks/Interpreter", bundle + "/runtime/interpreter/bcl"};
    }
    return {false, "jit", bundle + "/Frameworks", bundle + "/runtime/bcl"};
}

bool preload_runtime_dylibs(const RuntimeLayout& runtime) {
    std::vector<const char*> libs = {
        "libSystem.Native.dylib",
        "libSystem.Globalization.Native.dylib",
        "libSystem.IO.Compression.Native.dylib",
        "libSystem.Net.Security.Native.dylib",
        "libSystem.Security.Cryptography.Native.Apple.dylib"
    };
    if (!runtime.interpreter) {
        libs.push_back("libclrjit.dylib");
        // The clean JIT-only candidate is built without FEATURE_INTERPRETER.
        // Older mixed overlays still require their matching interpreter module.
        std::ifstream source(fs::path(runtime.bcl_directory).parent_path() / "runtime-source.txt");
        std::string provenance;
        std::getline(source, provenance);
        const bool jit_only = provenance.rfind("JIT-only overlay ", 0) == 0;
        startup_trace(jit_only ? "jit-overlay-kind=jit-only" : "jit-overlay-kind=mixed");
        if (jit_only) {
            if (fs::exists(fs::path(runtime.native_directory) / "libclrinterpreter.dylib")) {
                set_error("JIT-only profile contains an unexpected interpreter library. Reinstall this build.");
                return false;
            }
        } else {
            libs.push_back("libclrinterpreter.dylib");
        }
    }
    for (const char* name : libs) {
        // A different profile's copy may have the same basename. Never fall back
        // to @rpath or the other profile after selecting the runtime/CoreLib pair.
        const std::string path = runtime.native_directory + "/" + name;
        if (!dlopen(path.c_str(), RTLD_NOW | RTLD_GLOBAL)) {
            const char* error = dlerror();
            set_error("Could not load " + runtime.flavor + " runtime library " + path + ": " +
                (error ? error : "not found"));
            return false;
        }
    }
    return true;
}

void preload_graphics_dylibs(const std::string& frameworks_dir) {
    const char* libs[] = {
        "libSDL3.dylib",
        "libSDL2.dylib",
        "libFNA3D.dylib",
        "libFAudio.dylib"
    };
    for (const char* name : libs) {
        std::string full = frameworks_dir + "/" + name;
        void* handle = dlopen(full.c_str(), RTLD_NOW | RTLD_GLOBAL);
        if (!handle) {
            std::string rpath = std::string("@rpath/") + name;
            handle = dlopen(rpath.c_str(), RTLD_NOW | RTLD_GLOBAL);
        }
        if (!handle) {
            const char* error = dlerror();
            std::string msg = std::string("[iOS CoreCLR] Optional preload note for ") + name + ": " + (error ? error : "not found");
            tml_pocket_managed_log(4, msg.c_str());
        }
    }
}

bool use_cecil_patcher(int interp_mode) {
    if (interp_mode != 0) {
        return true;
    }
    const char* native_mm = getenv("TML_IOS_NATIVE_MONOMOD");
    return !(native_mm != nullptr && native_mm[0] == '1');
}

bool ensure_coreclr_initialized(const std::string& app_bundle_dir, int interp_mode) {
    if (g_host_handle != nullptr && g_execute_assembly != nullptr) {
        return true;
    }
    if (!pthread_main_np()) {
        set_error("Cold CoreCLR startup requires the UIKit thread. Prepare the runtime first.");
        return false;
    }
    if (g_initialization_attempted) {
        set_error("CoreCLR initialization already failed in this process. Restart the guest.");
        return false;
    }

    // A requested JIT profile must never silently run the interpreter.
    // The launcher resolves Automatic mode before entering the native host.
    if (interp_mode == 0 && tml_ios_is_jit_enabled() == 0) {
        set_error("Force JIT requires a debug-authorized process. Enable JIT through your supported host and restart the guest.");
        return false;
    }

    begin_startup_trace(interp_mode);
    startup_trace(interp_mode == 0 ? "cold-start profile=jit" : "cold-start profile=interpreter");
    const RuntimeLayout runtime = select_runtime_layout(app_bundle_dir, interp_mode);
    std::string frameworks_dir = app_bundle_dir + "/Frameworks";
    const std::string& bcl_dir = runtime.bcl_directory;
    std::string launcher_dir = app_bundle_dir + "/launcher";
    std::string monomod_dir = launcher_dir + "/MonoMod.iOS";
    std::string host_dll = launcher_dir + "/MobileLauncher.Host.dll";

    if (!fs::exists(host_dll)) {
        set_error("Missing managed host assembly: " + host_dll);
        return false;
    }
    if (!fs::is_regular_file(runtime.native_directory + "/libcoreclr.dylib") ||
        !fs::is_regular_file(bcl_dir + "/System.Private.CoreLib.dll")) {
        set_error("The " + runtime.flavor + " runtime profile is incomplete. Reinstall this app build.");
        return false;
    }

    setenv("TML_IOS_RUNTIME_FLAVOR", runtime.flavor.c_str(), 1);
    setenv("TML_IOS_RUNTIME_NATIVE_DIR", runtime.native_directory.c_str(), 1);
    setenv("TML_IOS_RUNTIME_BCL_DIR", bcl_dir.c_str(), 1);
    checkpoint(runtime.interpreter ? "runtime-profile-interpreter" : "runtime-profile-jit");
    tml_pocket_managed_log(4, ("[iOS CoreCLR] Selected " + runtime.flavor + " runtime: native=" +
        runtime.native_directory + ", bcl=" + bcl_dir).c_str());

    // CoreCLR runtime configuration via environment variables (must be set before coreclr_initialize).
    setenv("DOTNET_EnableDiagnostics", "0", 1);
    setenv("DOTNET_ReadyToRun", "0", 1);
    setenv("DOTNET_TieredCompilation", "0", 1);
    setenv("DOTNET_InterpMode", std::to_string(interp_mode).c_str(), 1);
    if (interp_mode != 0) {
        setenv("TML_IOS_NOJIT", "1", 1);
    } else {
        unsetenv("TML_IOS_NOJIT");
    }
    if (getenv("DOTNET_EnableWriteXorExecute") == nullptr) {
        setenv("DOTNET_EnableWriteXorExecute", "1", 1);
    }
    setenv("DOTNET_Thread_DefaultStackSize", "800000", 1); // 8 MiB for WorldGen / modded stacks

    // Apply Jetsam-aware GC memory conservation before CoreCLR boots if not overridden.
    if (getenv("DOTNET_GCConserveMemory") == nullptr) {
        uint64_t avail_bytes = tml_ios_available_memory_bytes();
        const char* conserve = (avail_bytes > 0 && avail_bytes < 2500ULL * 1024ULL * 1024ULL) ? "7" : "5";
        setenv("DOTNET_GCConserveMemory", conserve, 1);
    }

    // Once any runtime image may have loaded, another attempt must use a fresh
    // process. Retrying with another profile could mix globals from two runtimes.
    g_initialization_attempted = true;
    checkpoint("native-library-preload");
    if (!preload_runtime_dylibs(runtime)) return false;
    preload_graphics_dylibs(frameworks_dir);
    checkpoint("native-coreclr-dlopen");

    std::string coreclr_path = runtime.native_directory + "/libcoreclr.dylib";
    g_coreclr_lib = dlopen(coreclr_path.c_str(), RTLD_NOW | RTLD_GLOBAL);
    if (!g_coreclr_lib) {
        const char* error = dlerror();
        set_error(std::string("dlopen(libcoreclr.dylib) failed: ") + (error ? error : "unknown"));
        return false;
    }

    auto init_fn = reinterpret_cast<CoreClrInitializeFn>(dlsym(g_coreclr_lib, "coreclr_initialize"));
    auto exec_fn = reinterpret_cast<CoreClrExecuteAssemblyFn>(dlsym(g_coreclr_lib, "coreclr_execute_assembly"));
    auto set_err_writer = reinterpret_cast<CoreClrSetErrorWriterFn>(dlsym(g_coreclr_lib, "coreclr_set_error_writer"));
    if (!init_fn || !exec_fn) {
        set_error("libcoreclr.dylib is missing coreclr_initialize or coreclr_execute_assembly");
        return false;
    }
    if (set_err_writer) {
        set_err_writer(coreclr_error_writer);
    }

    // Build TPA list: MonoMod.iOS first, then launcher, then BCL.
    // Whenever Cecil pre-patching is active (default for both No-JIT and RyuJIT on iOS),
    // keep MonoMod.RuntimeDetour.dll out of TPA so the cached Cecil-patched copy loads instead.
    bool cecil_patch = use_cecil_patcher(interp_mode);
    std::unordered_set<std::string> seen;
    if (cecil_patch) {
        seen.insert("MonoMod.RuntimeDetour.dll");
    }
    std::string tpa;
    collect_dlls(monomod_dir, seen, tpa);
    collect_dlls(launcher_dir, seen, tpa);
    collect_dlls(bcl_dir, seen, tpa);

    if (tpa.empty()) {
        set_error("No BCL or launcher assemblies found under " + bcl_dir);
        return false;
    }

    // Pair the selected native CoreCLR with its own System.Private.CoreLib.dll.
    g_bcl_dir = bcl_dir;
    g_host_contract = {};
    g_host_contract.size = sizeof(TmlHostRuntimeContract);
    g_host_contract.context = &g_bcl_dir;
    g_host_contract.get_runtime_property = host_get_runtime_property;
    char contract_ptr[32];
    std::snprintf(contract_ptr, sizeof(contract_ptr), "0x%llx",
                  static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(&g_host_contract)));

    // Keep monomod_dir out of APP_PATHS when Cecil pre-patching is active so CoreCLR cannot
    // eagerly load unpatched MonoMod.iOS/MonoMod.RuntimeDetour.dll before our patched cache.
    std::string app_paths = cecil_patch
        ? (launcher_dir + ":" + bcl_dir)
        : (launcher_dir + ":" + monomod_dir + ":" + bcl_dir);
    std::string native_dirs = runtime.native_directory + ":" +
        (runtime.interpreter ? frameworks_dir + ":" : "") + app_bundle_dir;

    const char* prop_keys[] = {
        "HOST_RUNTIME_CONTRACT",
        "TRUSTED_PLATFORM_ASSEMBLIES",
        "APP_PATHS",
        "APP_NI_PATHS",
        "NATIVE_DLL_SEARCH_DIRECTORIES",
        "System.GC.Server",
        "System.Globalization.Invariant"
    };
    const char* prop_vals[] = {
        contract_ptr,
        tpa.c_str(),
        app_paths.c_str(),
        app_paths.c_str(),
        native_dirs.c_str(),
        "false",
        "false"
    };

    std::error_code corelib_ec;
    bool corelib_exists = fs::exists(bcl_dir + "/System.Private.CoreLib.dll", corelib_ec);
    tml_pocket_managed_log(4, ("[iOS CoreCLR] Initializing CoreCLR (interp_mode=" + std::to_string(interp_mode) +
                               ", flavor=" + runtime.flavor +
                               ", jit=" + std::to_string(tml_ios_is_jit_enabled()) +
                               ", tpa_assemblies=" + std::to_string(seen.size()) +
                               ", corelib_exists=" + std::to_string(corelib_exists ? 1 : 0) +
                               ", err_writer=" + std::to_string(set_err_writer ? 1 : 0) + ")").c_str());

    checkpoint("coreclr-initialize-main");
    const char* wx = getenv("DOTNET_EnableWriteXorExecute");
    const char* gc = getenv("DOTNET_GCConserveMemory");
    startup_trace((std::string("initialize-enter debugged=") + std::to_string(tml_ios_is_jit_enabled()) +
        " interp=" + std::to_string(interp_mode) + " wx=" + (wx ? wx : "?") +
        " gc=" + (gc ? gc : "?") + " corelib=" + (corelib_exists ? "present" : "missing")).c_str());
    if (interp_mode == 0) trace_loaded_images();
    int hr;
    {
#if defined(__APPLE__) && defined(__aarch64__)
        // Only the experimental JIT profile needs background PC/LR sampling.
        std::unique_ptr<StartupWatchdog> watchdog;
        if (interp_mode == 0) watchdog = std::make_unique<StartupWatchdog>();
#endif
        hr = init_fn(
        host_dll.c_str(),
        "tMLPocket",
        static_cast<int>(sizeof(prop_keys) / sizeof(prop_keys[0])),
        prop_keys,
        prop_vals,
        &g_host_handle,
        &g_domain_id);
    }

    char result[96];
    std::snprintf(result, sizeof(result), "coreclr-initialize-return hr=0x%08X host=%d",
        static_cast<unsigned>(hr), g_host_handle != nullptr ? 1 : 0);
    checkpoint(result);
    startup_trace(result);
    if (hr < 0 || g_host_handle == nullptr) {
        char buf[128];
        std::snprintf(buf, sizeof(buf), "coreclr_initialize failed with HRESULT 0x%08X", static_cast<unsigned>(hr));
        set_error(buf);
        return false;
    }

    g_execute_assembly = exec_fn;
    g_initialized_mode.store(interp_mode);
    checkpoint("coreclr-initialized");
    tml_pocket_managed_log(4, "[iOS CoreCLR] coreclr_initialize succeeded.");
    return true;
}

void configure_common_env(
    const std::string& app_bundle_dir,
    const std::string& docs_dir,
    const std::string& cache_dir,
    int interp_mode) {
    std::string userdata = docs_dir + "/userdata";
    std::error_code ec;
    fs::create_directories(userdata, ec);
    fs::create_directories(cache_dir, ec);

    setenv("TML_IOS", "1", 1);
    setenv("TML_ANDROID_GAME_ROOT", userdata.c_str(), 1);
    setenv("TML_ANDROID_CACHE", cache_dir.c_str(), 1);
    setenv("HOME", userdata.c_str(), 1);
    setenv("XDG_DATA_HOME", userdata.c_str(), 1);
    setenv("XDG_CONFIG_HOME", userdata.c_str(), 1);
    setenv("XDG_CACHE_HOME", cache_dir.c_str(), 1);
    setenv("TMPDIR", cache_dir.c_str(), 1);

    // SDL3 Metal + CoreAudio configuration for FNA/FNA3D/FAudio.
    // FNA3D's SDL_GPU driver registers as "SDLGPU" and aliases "Metal" -> SDLGPU + metal.
    setenv("FNA_PLATFORM_BACKEND", "SDL2", 1);
    setenv("FNA3D_FORCE_DRIVER", "Metal", 1);
    setenv("SDL_GPU_DRIVER", "metal", 1);
    setenv("FNA3D_MOJOSHADER_PROFILE", "metal", 1);
    // Cecil mode routes direct touches through the native overlay and retains
    // quick taps until the game polls them. SDL synthesis would duplicate those
    // clicks. Only an unbundled, non-Cecil launch needs SDL's fallback.
    bool has_gameplay = fs::exists(app_bundle_dir + "/launcher/MobileLauncher.Gameplay.dll", ec);
    bool use_touch_mouse = !use_cecil_patcher(interp_mode) && !has_gameplay;
    setenv("SDL_TOUCH_MOUSE_EVENTS", use_touch_mouse ? "1" : "0", 1);
    setenv("SDL_MOUSE_TOUCH_EVENTS", "0", 1);
    setenv("SDL_RETURN_KEY_HIDES_IME", "1", 1);
    setenv("SDL_AUDIODRIVER", "coreaudio", 1);
    if (getenv("SDL_AUDIO_DEVICE_SAMPLE_FRAMES") == nullptr) {
        setenv("SDL_AUDIO_DEVICE_SAMPLE_FRAMES", "1024", 1);
    }

    // Auto-enable A15+ lossy Metal texture compression on constrained RAM or Low-RAM preset.
    if (getenv("TML_IOS_COMPRESS_TEXTURES") == nullptr) {
        uint64_t avail_bytes = tml_ios_available_memory_bytes();
        const char* preset = getenv("TML_IOS_PERF_PRESET");
        if (!preset || !*preset) {
            preset = getenv("TML_PERF_PRESET");
        }
        bool low_preset = preset != nullptr &&
            (strcasecmp(preset, "low-end") == 0 || strcasecmp(preset, "Low-RAM") == 0);
        if ((avail_bytes > 0 && avail_bytes < 2500ULL * 1024ULL * 1024ULL) || low_preset) {
            setenv("TML_IOS_COMPRESS_TEXTURES", "1", 1);
            tml_pocket_managed_log(4, "[iOS CoreCLR] Auto-enabled TML_IOS_COMPRESS_TEXTURES=1 for constrained memory/preset.");
        }
    }
}

int execute_host(const std::string& app_bundle_dir, std::vector<const char*>& args, int interp_mode) {
    if (!ensure_coreclr_initialized(app_bundle_dir, interp_mode)) {
        return -1;
    }

    std::string host_dll = app_bundle_dir + "/launcher/MobileLauncher.Host.dll";
    unsigned int exit_code = 0;
    checkpoint("coreclr-execute-assembly");
    int hr = g_execute_assembly(
        g_host_handle,
        g_domain_id,
        static_cast<int>(args.size()),
        args.empty() ? nullptr : args.data(),
        host_dll.c_str(),
        &exit_code);

    if (hr < 0) {
        char buf[128];
        std::snprintf(buf, sizeof(buf), "coreclr_execute_assembly failed with HRESULT 0x%08X", static_cast<unsigned>(hr));
        set_error(buf);
        return -2;
    }
    checkpoint(exit_code == 0 ? "managed-returned-success" : "managed-returned-failure");
    return static_cast<int>(exit_code);
}

bool check_mode(int mode) {
    int actual = g_initialized_mode.load();
    if (actual >= 0 && actual != mode) {
        set_error("CoreCLR already uses a different runtime mode. Restart the guest to change it.");
        return false;
    }
    if (mode == 0 && tml_ios_is_jit_enabled() == 0) {
        set_error("Force JIT requires a debug-authorized process. Enable JIT through your supported host and restart the guest.");
        return false;
    }
    return true;
}

void configure_game_env(
    const char* app_bundle_dir, const char* docs_dir, const char* cache_dir,
    const char* tml_assembly_path, const char* terraria_content_dir, int effective_interp) {
    if (effective_interp != 0) {
        setenv("DOTNET_InterpMode", std::to_string(effective_interp).c_str(), 1);
        setenv("TML_IOS_NOJIT", "1", 1);
    } else {
        unsetenv("TML_IOS_NOJIT");
    }
    configure_common_env(app_bundle_dir, docs_dir, cache_dir, effective_interp);
    setenv("TML_TMODLOADER_ASSEMBLY", tml_assembly_path, 1);
    setenv("TML_ANDROID_CONTENT", terraria_content_dir, 1);
    std::string terraria_root = fs::path(terraria_content_dir).parent_path().string();
    setenv("TML_ANDROID_TERRARIA_ROOT", terraria_root.c_str(), 1);
    if (getenv("TML_MOBILE_PATCHES") == nullptr) {
        setenv("TML_MOBILE_PATCHES", "mobile-perf", 1);
    }
}

} // namespace

extern "C" {

__attribute__((visibility("default"))) void tml_ios_runtime_checkpoint(const char* stage) {
    checkpoint(stage);
}

__attribute__((visibility("default"))) void tml_ios_set_launch_error(const char* message) {
    set_error(message ? message : "");
}

__attribute__((visibility("default"))) int tml_ios_run_selftest(
    const char* app_bundle_dir,
    const char* docs_dir,
    const char* cache_dir,
    int interp_mode,
    int phase) {
    std::unique_lock lock(g_runtime_run, std::try_to_lock);
    if (!lock.owns_lock()) return -3;
    set_error("");
    if (!app_bundle_dir || !docs_dir || !cache_dir) {
        set_error("tml_ios_run_selftest received null path");
        return -1;
    }

    begin_checkpoints(docs_dir, "qualification-runtime.log", false);
    const char* argument;
    switch (phase) {
        case 0:
            checkpoint("qualification-managed-begin");
            argument = "--ios-selftest";
            break;
        case 1:
            checkpoint("qualification-graphics-begin");
            argument = "--ios-selftest-graphics";
            break;
        case 2:
            checkpoint("qualification-hooks-begin");
            argument = "--ios-selftest-hooks";
            break;
        default:
            set_error("Unknown qualification phase");
            return -1;
    }
    if (phase == 1) {
        if (!pthread_main_np()) {
            set_error("SDL and Metal qualification requires the UIKit main thread.");
            return -1;
        }
        // SDL_SetMainReady records the calling thread as SDL's main thread.
        SDL_SetMainReady();
    }
    const int effective_interp = interp_mode;
    if (!check_mode(effective_interp)) return -4;
    if (effective_interp != 0) {
        setenv("DOTNET_InterpMode", std::to_string(effective_interp).c_str(), 1);
        setenv("TML_IOS_NOJIT", "1", 1);
    } else {
        unsetenv("TML_IOS_NOJIT");
    }

    configure_common_env(app_bundle_dir, docs_dir, cache_dir, effective_interp);
    chdir(docs_dir);

    std::vector<const char*> args = {argument};
    return execute_host(app_bundle_dir, args, effective_interp);
}

__attribute__((visibility("default"))) int tml_ios_prepare_runtime(
    const char* app_bundle_dir, const char* docs_dir, const char* cache_dir, int interp_mode,
    int qualification) {
    std::unique_lock lock(g_runtime_run, std::try_to_lock);
    if (!lock.owns_lock()) return -3;
    set_error("");
    if (!app_bundle_dir || !docs_dir || !cache_dir) return -1;
    begin_checkpoints(docs_dir, qualification ? "qualification-runtime.log" : "launch-runtime.log", true);
    const int effective_interp = interp_mode;
    char mode[160];
    std::snprintf(mode, sizeof(mode), "runtime-prepare requested=%d effective=%d debugged=%d main-thread=%d existing=%d",
        interp_mode, effective_interp, tml_ios_is_jit_enabled(), pthread_main_np(), g_initialized_mode.load());
    checkpoint(mode);
    if (!check_mode(effective_interp)) return -4;
    configure_common_env(app_bundle_dir, docs_dir, cache_dir, effective_interp);
    const bool initialized = ensure_coreclr_initialized(app_bundle_dir, effective_interp);
    checkpoint(initialized ? "runtime-prepare-ready" : "runtime-prepare-failed");
    return initialized ? 0 : -1;
}

__attribute__((visibility("default"))) int tml_ios_prepare_game(
    const char* app_bundle_dir,
    const char* docs_dir,
    const char* cache_dir,
    const char* tml_assembly_path,
    const char* terraria_content_dir,
    int interp_mode) {
    std::unique_lock lock(g_runtime_run, std::try_to_lock);
    if (!lock.owns_lock()) return -3;
    set_error("");
    if (!app_bundle_dir || !docs_dir || !cache_dir || !tml_assembly_path || !terraria_content_dir) {
        set_error("tml_ios_prepare_game received null argument");
        return -1;
    }
    if (pthread_main_np()) {
        set_error("Game assembly preparation requires a worker thread.");
        return -1;
    }
    if (g_initialized_mode.load() < 0) {
        set_error("Initialize CoreCLR on the UIKit thread before preparing the game.");
        return -1;
    }

    begin_checkpoints(docs_dir, "launch-runtime.log", false);
    checkpoint("game-preparation-worker-begin");
    const int effective_interp = interp_mode;
    if (!check_mode(effective_interp)) return -4;
    configure_game_env(app_bundle_dir, docs_dir, cache_dir, tml_assembly_path, terraria_content_dir, effective_interp);
    std::vector<const char*> args = { "--ios-prepare-game", tml_assembly_path, terraria_content_dir };
    int result = execute_host(app_bundle_dir, args, effective_interp);
    checkpoint(result == 0 ? "game-preparation-worker-ready" : "game-preparation-worker-failed");
    return result;
}

__attribute__((visibility("default"))) int tml_ios_launch_game(
    const char* app_bundle_dir,
    const char* docs_dir,
    const char* cache_dir,
    const char* tml_assembly_path,
    const char* terraria_content_dir,
    int interp_mode) {
    std::unique_lock lock(g_runtime_run, std::try_to_lock);
    if (!lock.owns_lock()) return -3;
    set_error("");
    if (!app_bundle_dir || !docs_dir || !cache_dir || !tml_assembly_path || !terraria_content_dir) {
        set_error("tml_ios_launch_game received null argument");
        return -1;
    }
    if (!pthread_main_np()) {
        set_error("The game must enter SDL on the UIKit main thread.");
        return -1;
    }

    begin_checkpoints(docs_dir, "launch-runtime.log", false);
    checkpoint("launch-begin");
    const int effective_interp = interp_mode;
    if (!check_mode(effective_interp)) return -4;
    configure_game_env(app_bundle_dir, docs_dir, cache_dir, tml_assembly_path, terraria_content_dir, effective_interp);
    SDL_SetMainReady();

    std::string work_dir = fs::path(tml_assembly_path).parent_path().string();
    chdir(work_dir.c_str());

    std::string save_dir = std::string(docs_dir) + "/userdata";
    std::vector<const char*> args = {
        // CoreCLR may have cached the managed environment in an earlier self-test.
        "--ios-game",
        tml_assembly_path,
        terraria_content_dir,
        "-savedirectory",
        save_dir.c_str()
    };

    return execute_host(app_bundle_dir, args, effective_interp);
}

__attribute__((visibility("default"))) int tml_ios_previous_jit_startup_incomplete(const char* docs_dir) {
    // Report only a previous cold process failure. A live initialized runtime
    // must never be switched based on its own or another profile's log.
    if (g_initialized_mode.load() >= 0) return 0;
    return previous_jit_startup_incomplete(docs_dir) ? 1 : 0;
}

__attribute__((visibility("default"))) int tml_ios_initialized_interp_mode(void) {
    return g_initialized_mode.load();
}

__attribute__((visibility("default"))) int tml_ios_is_coreclr_initialized(void) {
    return g_initialized_mode.load() >= 0 ? 1 : 0;
}

__attribute__((visibility("default"))) const char* tml_ios_last_error(void) {
    std::lock_guard lock(g_mutex);
    return g_last_error.c_str();
}

} // extern "C"
