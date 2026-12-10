// Host control-flow qualification only: no CoreCLR, SDL, or iOS execution is simulated faithfully.
#include <pthread.h>
#include <chrono>
#include <condition_variable>
#include <csignal>
#include <exception>
#include <functional>
#include <iostream>
#include <stdexcept>
#include <thread>

static thread_local bool testMainThread = true;
static int test_pthread_main_np() { return testMainThread ? 1 : 0; }
#define pthread_main_np test_pthread_main_np
#include "../native/src/ios_coreclr.cpp"
#undef pthread_main_np

namespace {
int sdlRegistrations = 0;
int executions = 0;
int fakeHost;
unsigned int managedExitCode = 0;
std::vector<std::string> lastArguments;
std::string lastAssembly;
bool lastExecutionWasMain = false;
bool inspectErrorCallback = false;
std::string callbackError;
std::mutex executionMutex;
std::condition_variable executionCondition;
bool blockExecution = false;
bool executionEntered = false;
bool releaseExecution = false;

void require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}

int fake_execute(void*, unsigned int, int argc, const char** argv, const char* assembly, unsigned int* code) {
    std::unique_lock lock(executionMutex);
    ++executions;
    lastArguments.assign(argv, argv + argc);
    lastAssembly = assembly;
    lastExecutionWasMain = testMainThread;
    if (blockExecution) {
        executionEntered = true;
        executionCondition.notify_all();
        executionCondition.wait(lock, [] { return releaseExecution; });
    }
    *code = managedExitCode;
    return 0;
}

void initialized_runtime() {
    g_initialized_mode.store(3);
    g_host_handle = &fakeHost;
    g_execute_assembly = fake_execute;
    g_initialization_attempted = true;
}

int worker(const std::function<int()>& action) {
    int result = 0;
    std::exception_ptr error;
    std::thread thread([&] {
        testMainThread = false;
        try { result = action(); } catch (...) { error = std::current_exception(); }
    });
    thread.join();
    if (error) std::rethrow_exception(error);
    return result;
}

struct Workspace {
    fs::path previous = fs::current_path();
    fs::path root;
    Workspace() {
        char pattern[] = "/tmp/tml-runtime-launch-XXXXXX";
        const char* created = mkdtemp(pattern);
        require(created != nullptr, "Cannot create temporary workspace");
        root = fs::canonical(created);
    }
    ~Workspace() {
        std::error_code error;
        fs::current_path(previous, error);
        fs::remove_all(root, error);
    }
};
}

extern "C" void SDL_SetMainReady(void) { ++sdlRegistrations; }
extern "C" int tml_ios_is_jit_enabled(void) { return 1; }
extern "C" uint64_t tml_ios_available_memory_bytes(void) { return 8ULL * 1024 * 1024 * 1024; }
extern "C" void tml_pocket_managed_log(int priority, const char*) {
    if (inspectErrorCallback && priority >= 6) {
        // Must not deadlock: set_error must release g_mutex before invoking this callback.
        callbackError = tml_ios_last_error();
        tml_ios_runtime_checkpoint("test-error-callback");
    }
}

int main() {
    // A callback-lock regression must fail the harness instead of hanging its CI job.
    std::signal(SIGALRM, [](int) {
        constexpr char message[] = "Runtime launch tests timed out\n";
        write(STDERR_FILENO, message, sizeof(message) - 1);
        _Exit(2);
    });
    alarm(20);
    try {
        Workspace workspace;
        const auto bundle = (workspace.root / "app").string();
        const auto docs = (workspace.root / "Documents").string();
        const auto cache = (workspace.root / "Caches").string();
        const auto game = (workspace.root / "game").string();
        const auto assembly = game + "/tModLoader.dll";
        const auto content = (workspace.root / "Terraria/Content").string();
        fs::create_directories(game);
        fs::create_directories(content + "/Images");
        auto prepare = [&](int mode = 3) {
            return tml_ios_prepare_game(bundle.c_str(), docs.c_str(), cache.c_str(), assembly.c_str(), content.c_str(), mode);
        };
        auto launch = [&](int mode = 3) {
            return tml_ios_launch_game(bundle.c_str(), docs.c_str(), cache.c_str(), assembly.c_str(), content.c_str(), mode);
        };

        initialized_runtime();
        require(worker([&] { return prepare(); }) == 0, "Worker preparation failed");
        require(lastArguments == std::vector<std::string>{"--ios-prepare-game", assembly, content}, "Wrong preparation arguments");
        require(lastAssembly == bundle + "/launcher/MobileLauncher.Host.dll", "Wrong managed host assembly");
        require(!lastExecutionWasMain && sdlRegistrations == 0, "Preparation entered SDL or the main thread");
        require(prepare() == -1 && executions == 1, "Preparation accepted the main thread");

        g_initialized_mode.store(-1);
        g_host_handle = nullptr;
        g_execute_assembly = nullptr;
        g_initialization_attempted = false;
        require(worker([&] { return prepare(); }) == -1, "Worker preparation accepted a cold runtime");
        require(worker([&] { return tml_ios_prepare_runtime(bundle.c_str(), docs.c_str(), cache.c_str(), 3, 0); }) == -1,
            "Cold runtime initialization accepted a worker");
        require(!g_initialization_attempted && executions == 1, "Cold worker reached runtime execution");
        initialized_runtime();

        require(worker([&] { return launch(); }) == -1 && sdlRegistrations == 0, "Game entry accepted a worker");
        require(launch() == 0, "Main-thread game entry failed");
        require(lastArguments == std::vector<std::string>{"--ios-game", assembly, content, "-savedirectory", docs + "/userdata"},
            "Game entry lost explicit game paths or save arguments");
        require(lastExecutionWasMain && sdlRegistrations == 1, "Game entry did not register SDL on the main thread");
        const int beforeMismatch = executions;
        require(worker([&] { return prepare(0); }) == -4 && launch(0) == -4, "Initialized runtime mode mismatch was accepted");
        require(executions == beforeMismatch && sdlRegistrations == 1, "Mode mismatch reached managed code or SDL");

        managedExitCode = 17;
        require(worker([&] { return prepare(); }) == 17, "Preparation swallowed managed failure");
        managedExitCode = 0;

        blockExecution = true;
        int activeResult = -99;
        std::thread active([&] { testMainThread = false; activeResult = prepare(); });
        bool entered;
        {
            std::unique_lock lock(executionMutex);
            entered = executionCondition.wait_for(lock, std::chrono::seconds(5), [] { return executionEntered; });
        }
        int overlappingPrepare = entered ? worker([&] { return prepare(); }) : 0;
        int overlappingLaunch = entered ? launch() : 0;
        int overlappingRuntime = entered ? tml_ios_prepare_runtime(bundle.c_str(), docs.c_str(), cache.c_str(), 3, 0) : 0;
        {
            std::lock_guard lock(executionMutex);
            releaseExecution = true;
        }
        executionCondition.notify_all();
        active.join();
        require(entered && activeResult == 0, "Concurrent runtime fixture failed");
        require(overlappingPrepare == -3 && overlappingLaunch == -3 && overlappingRuntime == -3,
            "Runtime lock allowed overlapping native entry points");

        inspectErrorCallback = true;
        tml_ios_set_launch_error("Synthetic startup failure");
        require(callbackError == "Synthetic startup failure", "Error callback could not read the published error");
        alarm(0);
        std::cout << "PASS: native launch arguments, thread boundaries, runtime mode, exclusion, and error callback\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "FAIL: " << error.what() << '\n';
        return 1;
    }
}
