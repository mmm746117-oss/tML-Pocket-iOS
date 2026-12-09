// Exercises the production C ABI without CoreCLR, UIKit, or managed filesystem APIs.
#include "ios_host.h"

#include <algorithm>
#include <cerrno>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fcntl.h>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>
#include <vector>

namespace fs = std::filesystem;

namespace {

void require(bool condition, const std::string& message) {
    if (!condition) throw std::runtime_error(message);
}

struct Workspace {
    fs::path root;
    Workspace() {
        char pattern[] = "/tmp/tml-library-inventory-XXXXXX";
        const char* created = mkdtemp(pattern);
        require(created != nullptr, "Cannot create test workspace");
        root = fs::canonical(created);
        require(chmod(root.c_str(), 0755) == 0, "Cannot set workspace traversal permissions");
    }
    ~Workspace() {
        std::error_code error;
        fs::remove_all(root, error);
    }
};

struct Inventory {
    void* handle;
    explicit Inventory(const fs::path& path) : handle(tml_ios_library_inventory_create(path.c_str())) {
        require(handle != nullptr, "Native inventory allocation failed");
    }
    ~Inventory() { tml_ios_library_inventory_destroy(handle); }
    Inventory(const Inventory&) = delete;
    Inventory& operator=(const Inventory&) = delete;
    std::string error() const { return tml_ios_library_inventory_error(handle); }
    int count() const { return tml_ios_library_inventory_count(handle); }
    std::vector<std::string> paths() const {
        require(count() >= 0 && error().empty(), "Unexpected inventory failure: " + error());
        std::vector<std::string> values;
        for (int index = 0; index < count(); ++index) {
            const char* value = tml_ios_library_inventory_path(handle, index);
            require(value != nullptr, "Missing inventory string");
            values.emplace_back(value);
        }
        return values;
    }
};

void write_file(const fs::path& path) {
    fs::create_directories(path.parent_path());
    std::ofstream stream(path);
    stream << "fixture";
    require(stream.good(), "Cannot create fixture " + path.string());
}

void expect_failed_inventory(const fs::path& path, const std::string& reason = "") {
    Inventory inventory(path);
    require(inventory.count() == -1 && !inventory.error().empty(), "Unreadable or invalid roots must report an error");
    require(reason.empty() || inventory.error().find(reason) != std::string::npos,
        "Unexpected error: " + inventory.error());
    require(tml_ios_library_inventory_path(inventory.handle, 0) == nullptr,
        "Failed inventories must not expose partial results");
}

void test_missing_and_invalid(const fs::path& root) {
    Inventory missing(root / "missing");
    require(missing.paths().empty(), "Missing Libraries must be an empty success");
    fs::create_directories(root / "empty");
    Inventory empty(root / "empty");
    require(empty.paths().empty(), "Empty Libraries must be an empty success");
    write_file(root / "file.dll");
    expect_failed_inventory(root / "file.dll");
    fs::create_directory_symlink(root / "empty", root / "linked-root");
    expect_failed_inventory(root / "linked-root");
    expect_failed_inventory(fs::path((root / "linked-root").string() + "/"));
    expect_failed_inventory(fs::path((root / "linked-root").string() + "/."));
    void* invalid = tml_ios_library_inventory_create(nullptr);
    require(tml_ios_library_inventory_count(invalid) == -1, "Null root must fail without throwing");
    require(std::strlen(tml_ios_library_inventory_error(invalid)) > 0, "Null root needs a useful error");
    tml_ios_library_inventory_destroy(invalid);
    require(tml_ios_library_inventory_count(nullptr) == -1, "Null handle must be distinguishable from an empty inventory");
    require(tml_ios_library_inventory_path(nullptr, 0) == nullptr, "Null handle cannot expose paths");
    tml_ios_library_inventory_destroy(nullptr);
    std::cout << "PASS missing, empty, invalid and symlink roots\n";
}

void test_discovery_and_lifetime(const fs::path& root) {
    const auto libraries = root / "Librarías 日本語";
    std::vector<std::string> expected;
    for (const auto& relative : {"z.dll", "A.DLL", "ref.dll", "ReLogic/1.0.0/ReLogic.dll", "música/日本語.dll"}) {
        const auto path = libraries / relative;
        write_file(path);
        expected.push_back(path.string());
    }
    write_file(libraries / "readme.txt");
    write_file(libraries / "not.dll.txt");
    write_file(libraries / "ref/skip.dll");
    write_file(libraries / "nested/ReF/skip-too.dll");
    const auto outside = root / "outside";
    write_file(outside / "outside.dll");
    fs::create_directory_symlink(outside, libraries / "external-link");
    fs::create_directory_symlink(libraries, libraries / "cycle");
    fs::create_symlink(outside / "outside.dll", libraries / "linked.dll");
    fs::create_symlink(outside / "missing", libraries / "dangling.dll");
    std::sort(expected.begin(), expected.end());
    Inventory inventory(libraries);
    require(inventory.paths() == expected, "DLL discovery/order/ref filtering/symlink filtering/UTF-8 paths differ");
    require(tml_ios_library_inventory_path(inventory.handle, -1) == nullptr &&
        tml_ios_library_inventory_path(inventory.handle, inventory.count()) == nullptr,
        "Out-of-range index must return null");
    const char* retained = tml_ios_library_inventory_path(inventory.handle, 0);
    const std::string retained_value(retained);
    const auto second = root / "second";
    write_file(second / "second.dll");
    {
        Inventory other(second);
        require(other.count() == 1, "Second independent inventory is incorrect");
        require(std::string(retained) == retained_value, "Another handle invalidated inventory strings");
    }
    require(std::string(retained) == retained_value, "Destroying another handle invalidated inventory strings");
    write_file(libraries / "added-after-snapshot.dll");
    require(inventory.paths() == expected, "Returned inventory must be immutable");
    std::cout << "PASS nested DLL discovery, deterministic order, UTF-8, exclusions and independent immutable handles\n";
}

void test_bounds_and_errors(const fs::path& root) {
    const auto deep = root / "deep";
    auto path = deep;
    for (int depth = 0; depth < 32; ++depth) path /= "d";
    write_file(path / "allowed.dll");
    {
        Inventory within_limit(deep);
        require(within_limit.count() == 1, "Depth limit rejected a supported directory");
    }
    write_file(path / "too-deep/rejected.dll");
    expect_failed_inventory(deep, "depth 32");

    // The limit counts all entries, including non-DLLs, so a malformed package
    // cannot force an unbounded walk while returning very few matching files.
    const auto crowded = root / "crowded";
    fs::create_directories(crowded);
    for (int index = 0; index < 65537; ++index) {
        const auto file = crowded / (std::to_string(index) + ".txt");
        const int descriptor = open(file.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
        require(descriptor >= 0, "Cannot create entry-limit fixture");
        close(descriptor);
    }
    expect_failed_inventory(crowded, "65536 entries");
    fs::remove_all(crowded);

    const auto unreadable = root / "unreadable";
    write_file(unreadable / "visible.dll");
    write_file(unreadable / "blocked/hidden.dll");
    const auto blocked = unreadable / "blocked";
    require(chmod(blocked.c_str(), 0000) == 0, "Cannot create permission fixture");
    bool passed = false;
    if (geteuid() == 0) {
        // Root can bypass mode bits. Exercise the same native code in an unprivileged child.
        std::cout.flush();
        pid_t child = fork();
        require(child >= 0, "Cannot fork permission test");
        if (child == 0) {
            if (setgid(65534) != 0 || setuid(65534) != 0) _exit(2);
            try { expect_failed_inventory(unreadable); _exit(0); }
            catch (...) { _exit(1); }
        }
        int status = 0;
        require(waitpid(child, &status, 0) == child, "Cannot wait for permission test");
        passed = WIFEXITED(status) && WEXITSTATUS(status) == 0;
    } else {
        try { expect_failed_inventory(unreadable); passed = true; }
        catch (...) { passed = false; }
    }
    require(chmod(blocked.c_str(), 0755) == 0, "Cannot restore permission fixture");
    require(passed, "Unreadable descendant must fail the entire inventory, without partial results");
    std::cout << "PASS depth and entry bounds, unreadable descendants, and error-only results\n";
}

void test_cache_cleanup(const fs::path& root) {
    const auto cache = root / "ios-nojit";
    const auto outside = root / "keep-outside";
    const std::string keep(64, 'a');
    const std::string old(64, 'b');
    const std::string linked(64, 'c');
    const std::string regular(64, 'd');
    const std::string staging = ".staging-" + std::string(12, 'a') + "-" + std::string(32, 'd');
    write_file(cache / keep / ".ready");
    write_file(cache / old / "nested/game.dll");
    write_file(cache / staging / "incomplete.dll");
    write_file(cache / "unknown-folder/file");
    write_file(cache / std::string(63, 'e') / "file");
    write_file(cache / regular);
    write_file(outside / "protected.txt");
    fs::create_directory_symlink(outside, cache / linked);
    fs::create_directory_symlink(outside, cache / old / "external-dir");
    fs::create_symlink(outside / "protected.txt", cache / old / "external-file");
    require(tml_ios_prune_preparation_caches(cache.c_str(), std::string(64, 'A').c_str()) == 0,
        "Pruning old real cache directories failed");
    require(fs::exists(cache / keep / ".ready") && !fs::exists(cache / old), "Prune removed current cache or retained old cache");
    require(fs::exists(cache / staging) && fs::exists(cache / "unknown-folder") &&
        fs::exists(cache / std::string(63, 'e')) && fs::is_regular_file(cache / regular),
        "Prune touched staging, unknown, or non-directory entries");
    require(fs::is_symlink(cache / linked) && fs::exists(outside / "protected.txt"),
        "Prune followed or removed a symlink cache");
    require(tml_ios_remove_preparation_cache(cache.c_str(), staging.c_str()) == 0 && !fs::exists(cache / staging),
        "Exact staging directory cleanup failed");
    require(tml_ios_remove_preparation_cache(cache.c_str(), linked.c_str()) == ELOOP,
        "Removing a symlink cache must be rejected");
    require(tml_ios_remove_preparation_cache(cache.c_str(), regular.c_str()) == ENOTDIR,
        "Removing a non-directory cache must be rejected");
    for (const auto& invalid : {std::string(""), std::string(".."), std::string("../keep-outside"),
        keep + "/../keep-outside", std::string(".staging-anything"), staging + "x",
        ".staging-" + std::string(12, 'g') + "-" + std::string(32, 'a'), std::string("/tmp")}) {
        require(tml_ios_remove_preparation_cache(cache.c_str(), invalid.c_str()) == EINVAL,
            "Unsafe child name was accepted: " + invalid);
    }
    require(tml_ios_prune_preparation_caches(cache.c_str(), "../outside") == EINVAL,
        "Invalid prune keep key was accepted");
    const auto linked_root = root / "linked-cache";
    fs::create_directory_symlink(cache, linked_root);
    for (const auto& suffix : {std::string(""), std::string("/"), std::string("/.")}) {
        const auto alias = linked_root.string() + suffix;
        require(tml_ios_remove_preparation_cache(alias.c_str(), keep.c_str()) == ELOOP &&
            tml_ios_prune_preparation_caches(alias.c_str(), keep.c_str()) == ELOOP,
            "Symlink root bypassed cleanup validation");
    }
    require(fs::exists(cache / keep / ".ready") && fs::exists(outside / "protected.txt"),
        "Unsafe cleanup changed protected content");
    require(tml_ios_remove_preparation_cache(cache.c_str(), keep.c_str()) == 0 && !fs::exists(cache / keep),
        "Explicit current cache removal failed");
    require(tml_ios_remove_preparation_cache(cache.c_str(), keep.c_str()) == 0,
        "Removing an absent validated child should succeed");
    require(tml_ios_remove_preparation_cache((root / "missing-cache").c_str(), keep.c_str()) == 0 &&
        tml_ios_prune_preparation_caches((root / "missing-cache").c_str(), keep.c_str()) == 0,
        "Missing cache roots should be a no-op");
    require(tml_ios_remove_preparation_cache(nullptr, keep.c_str()) == EINVAL &&
        tml_ios_remove_preparation_cache(cache.c_str(), nullptr) == EINVAL &&
        tml_ios_prune_preparation_caches(cache.c_str(), nullptr) == EINVAL &&
        tml_ios_remove_preparation_cache("/", keep.c_str()) == EINVAL,
        "Invalid cleanup arguments must return an error without throwing");
    const std::string deep_key(64, 'e');
    auto deep_cache = cache / deep_key;
    for (int depth = 0; depth < 33; ++depth) deep_cache /= "d";
    write_file(deep_cache / "too-deep");
    require(tml_ios_remove_preparation_cache(cache.c_str(), deep_key.c_str()) == EOVERFLOW,
        "Cache cleanup must have a bounded directory stack");
    std::cout << "PASS bounded child cleanup, prune selection, staging grammar, traversal and symlink safety\n";
}

} // namespace

int main() {
    try {
        Workspace workspace;
        test_missing_and_invalid(workspace.root / "roots");
        test_discovery_and_lifetime(workspace.root / "discovery");
        test_bounds_and_errors(workspace.root / "bounds");
        test_cache_cleanup(workspace.root / "cleanup");
        std::cout << "ALL NATIVE LIBRARY INVENTORY AND CACHE CLEANUP TESTS PASSED.\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "FAIL " << error.what() << '\n';
        return 1;
    }
}
