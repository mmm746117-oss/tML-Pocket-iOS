#include "ios_host.h"

#include <algorithm>
#include <cerrno>
#include <cstring>
#include <dirent.h>
#include <fcntl.h>
#include <filesystem>
#include <memory>
#include <new>
#include <stdexcept>
#include <string>
#include <string_view>
#include <system_error>
#include <sys/stat.h>
#include <unistd.h>
#include <utility>
#include <vector>

namespace {

constexpr unsigned kMaxDepth = 32;
constexpr size_t kMaxEntries = 65536;
constexpr size_t kMaxPathBytes = 16 * 1024 * 1024;

struct Inventory {
    std::vector<std::string> paths;
    std::string error;
};

class Descriptor {
public:
    explicit Descriptor(int value = -1) : value_(value) {}
    ~Descriptor() { if (value_ >= 0) close(value_); }
    Descriptor(const Descriptor&) = delete;
    Descriptor& operator=(const Descriptor&) = delete;
    int get() const { return value_; }
    int release() { return std::exchange(value_, -1); }
private:
    int value_;
};

class Directory {
public:
    explicit Directory(int descriptor) {
        stream_ = fdopendir(descriptor);
        if (!stream_) {
            const int error = errno;
            close(descriptor);
            throw std::system_error(error, std::generic_category(), "Cannot open directory stream");
        }
    }
    ~Directory() { if (stream_) closedir(stream_); }
    Directory(Directory&& other) noexcept : stream_(std::exchange(other.stream_, nullptr)) {}
    Directory(const Directory&) = delete;
    Directory& operator=(const Directory&) = delete;
    DIR* stream() const { return stream_; }
    int descriptor() const { return dirfd(stream_); }
private:
    DIR* stream_ = nullptr;
};

char lower_ascii(char value) {
    return value >= 'A' && value <= 'Z' ? static_cast<char>(value + ('a' - 'A')) : value;
}

bool equal_ascii(std::string_view left, std::string_view right) {
    return left.size() == right.size() && std::equal(left.begin(), left.end(), right.begin(),
        [](char a, char b) { return lower_ascii(a) == lower_ascii(b); });
}

bool is_hex(std::string_view value, size_t count) {
    return value.size() == count && std::all_of(value.begin(), value.end(), [](char digit) {
        return (digit >= '0' && digit <= '9') || (lower_ascii(digit) >= 'a' && lower_ascii(digit) <= 'f');
    });
}

bool is_cache_name(std::string_view name) {
    return is_hex(name, 64) ||
        (name.size() == 54 && name.substr(0, 9) == ".staging-" &&
         is_hex(name.substr(9, 12), 12) && name[21] == '-' && is_hex(name.substr(22), 32));
}

bool is_dot_entry(std::string_view name) { return name == "." || name == ".."; }

std::string absolute_root(const char* input) {
    if (!input || !*input) throw std::invalid_argument("Directory path is empty");
    auto path = std::filesystem::absolute(input).lexically_normal();
    // Remove trailing separators before lstat/open so a symlink cannot be hidden
    // by a trailing slash. Ancestor aliases such as iOS /var remain supported.
    while (path.has_relative_path() && path.filename().empty()) path = path.parent_path();
    if (!path.has_relative_path()) throw std::invalid_argument("Filesystem root is not a preparation directory");
    return path.string();
}

// The returned descriptor pins the chosen root. All following opens and removals
// are relative to it, with no-follow checks at each descendant directory.
int open_root(const std::string& path, bool& missing) {
    missing = false;
    struct stat status{};
    if (lstat(path.c_str(), &status) != 0) {
        if (errno == ENOENT) { missing = true; return -1; }
        throw std::system_error(errno, std::generic_category(), "Cannot inspect directory '" + path + "'");
    }
    if (S_ISLNK(status.st_mode))
        throw std::system_error(ELOOP, std::generic_category(), "Symlink directory roots are not allowed");
    if (!S_ISDIR(status.st_mode))
        throw std::system_error(ENOTDIR, std::generic_category(), "Expected directory '" + path + "'");
    int descriptor = open(path.c_str(), O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (descriptor < 0)
        throw std::system_error(errno, std::generic_category(), "Cannot read directory '" + path + "'");
    return descriptor;
}

struct InventoryFrame {
    Directory directory;
    std::string path;
    unsigned depth;
    InventoryFrame(Descriptor&& fd, std::string value, unsigned level)
        : directory(fd.release()), path(std::move(value)), depth(level) {}
};

void collect_inventory(Inventory& inventory, const char* input) {
    const auto root = absolute_root(input);
    bool missing = false;
    Descriptor root_fd(open_root(root, missing));
    if (missing) return;
    std::vector<InventoryFrame> stack;
    stack.reserve(kMaxDepth + 1);
    stack.emplace_back(std::move(root_fd), root, 0);
    size_t entries = 0;
    size_t path_bytes = 0;
    while (!stack.empty()) {
        auto& frame = stack.back();
        errno = 0;
        auto* entry = readdir(frame.directory.stream());
        if (!entry) {
            if (errno) throw std::system_error(errno, std::generic_category(), "Cannot enumerate '" + frame.path + "'");
            stack.pop_back();
            continue;
        }
        const std::string name(entry->d_name);
        if (is_dot_entry(name)) continue;
        if (++entries > kMaxEntries)
            throw std::runtime_error("Library inventory exceeded 65536 entries");
        struct stat status{};
        if (fstatat(frame.directory.descriptor(), name.c_str(), &status, AT_SYMLINK_NOFOLLOW) != 0)
            throw std::system_error(errno, std::generic_category(), "Cannot inspect library entry '" + name + "'");
        if (S_ISLNK(status.st_mode)) continue;
        if (S_ISDIR(status.st_mode)) {
            if (equal_ascii(name, "ref")) continue;
            if (frame.depth >= kMaxDepth)
                throw std::runtime_error("Library inventory exceeded directory depth 32");
            const auto child_path = frame.path + "/" + name;
            const auto child_depth = frame.depth + 1;
            Descriptor child(openat(frame.directory.descriptor(), name.c_str(),
                O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC));
            if (child.get() < 0)
                throw std::system_error(errno, std::generic_category(), "Cannot read library directory '" + child_path + "'");
            stack.emplace_back(std::move(child), child_path, child_depth);
        } else if (S_ISREG(status.st_mode) && name.size() >= 4 &&
                   equal_ascii(std::string_view(name).substr(name.size() - 4), ".dll")) {
            auto path = frame.path + "/" + name;
            if (path.size() + 1 > kMaxPathBytes - path_bytes)
                throw std::runtime_error("Library inventory exceeded 16 MiB of paths");
            path_bytes += path.size() + 1;
            inventory.paths.push_back(std::move(path));
        }
    }
    std::sort(inventory.paths.begin(), inventory.paths.end());
}

struct RemovalFrame {
    Directory directory;
    std::string name;
    RemovalFrame(Descriptor&& fd, std::string value) : directory(fd.release()), name(std::move(value)) {}
};

int remove_cache_at(int root_fd, const std::string& name, size_t& entries) {
    struct stat status{};
    if (fstatat(root_fd, name.c_str(), &status, AT_SYMLINK_NOFOLLOW) != 0)
        return errno == ENOENT ? 0 : errno;
    if (S_ISLNK(status.st_mode)) return ELOOP;
    if (!S_ISDIR(status.st_mode)) return ENOTDIR;
    Descriptor child(openat(root_fd, name.c_str(), O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC));
    if (child.get() < 0) return errno;
    std::vector<RemovalFrame> stack;
    stack.reserve(kMaxDepth + 1);
    stack.emplace_back(std::move(child), name);
    while (!stack.empty()) {
        auto& frame = stack.back();
        errno = 0;
        auto* entry = readdir(frame.directory.stream());
        if (!entry) {
            if (errno) return errno;
            const int parent = stack.size() > 1 ? stack[stack.size() - 2].directory.descriptor() : root_fd;
            if (unlinkat(parent, frame.name.c_str(), AT_REMOVEDIR) != 0 && errno != ENOENT) return errno;
            stack.pop_back();
            continue;
        }
        const std::string entry_name(entry->d_name);
        if (is_dot_entry(entry_name)) continue;
        if (++entries > kMaxEntries) return EOVERFLOW;
        if (fstatat(frame.directory.descriptor(), entry_name.c_str(), &status, AT_SYMLINK_NOFOLLOW) != 0) {
            if (errno == ENOENT) continue;
            return errno;
        }
        if (S_ISDIR(status.st_mode)) {
            if (stack.size() > kMaxDepth) return EOVERFLOW;
            Descriptor nested(openat(frame.directory.descriptor(), entry_name.c_str(),
                O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC));
            if (nested.get() < 0) return errno;
            stack.emplace_back(std::move(nested), entry_name);
        } else {
            // Unlink a symlink itself, never its target. All names came from readdir.
            if (unlinkat(frame.directory.descriptor(), entry_name.c_str(), 0) != 0 && errno != ENOENT) return errno;
        }
    }
    return 0;
}

int exception_code() {
    try { throw; }
    catch (const std::bad_alloc&) { return ENOMEM; }
    catch (const std::invalid_argument&) { return EINVAL; }
    catch (const std::system_error& error) { return error.code().value() ? error.code().value() : EIO; }
    catch (...) { return EIO; }
}

} // namespace

extern "C" {

__attribute__((visibility("default"))) void* tml_ios_library_inventory_create(const char* libraries_dir) {
    try {
        auto inventory = std::make_unique<Inventory>();
        try {
            collect_inventory(*inventory, libraries_dir);
        } catch (const std::exception& error) {
            inventory->paths.clear();
            inventory->error = error.what();
        } catch (...) {
            inventory->paths.clear();
            inventory->error = "Unknown native library inventory error";
        }
        return inventory.release();
    } catch (...) {
        return nullptr;
    }
}

__attribute__((visibility("default"))) int tml_ios_library_inventory_count(void* handle) {
    const auto* inventory = static_cast<const Inventory*>(handle);
    return !inventory || !inventory->error.empty() ? -1 : static_cast<int>(inventory->paths.size());
}

__attribute__((visibility("default"))) const char* tml_ios_library_inventory_path(void* handle, int index) {
    const auto* inventory = static_cast<const Inventory*>(handle);
    if (!inventory || !inventory->error.empty() || index < 0 || static_cast<size_t>(index) >= inventory->paths.size()) return nullptr;
    return inventory->paths[static_cast<size_t>(index)].c_str();
}

__attribute__((visibility("default"))) const char* tml_ios_library_inventory_error(void* handle) {
    const auto* inventory = static_cast<const Inventory*>(handle);
    return inventory ? inventory->error.c_str() : "Could not allocate native library inventory";
}

__attribute__((visibility("default"))) void tml_ios_library_inventory_destroy(void* handle) {
    delete static_cast<Inventory*>(handle);
}

__attribute__((visibility("default"))) int tml_ios_remove_preparation_cache(const char* no_jit_root, const char* cache_name) {
    try {
        if (!cache_name || !is_cache_name(cache_name)) return EINVAL;
        const auto root = absolute_root(no_jit_root);
        bool missing = false;
        Descriptor root_fd(open_root(root, missing));
        size_t entries = 0;
        return missing ? 0 : remove_cache_at(root_fd.get(), cache_name, entries);
    } catch (...) {
        return exception_code();
    }
}

__attribute__((visibility("default"))) int tml_ios_prune_preparation_caches(const char* no_jit_root, const char* keep_key) {
    try {
        if (!keep_key || !is_hex(keep_key, 64)) return EINVAL;
        const auto root = absolute_root(no_jit_root);
        bool missing = false;
        Descriptor root_fd(open_root(root, missing));
        if (missing) return 0;
        Directory directory(root_fd.release());
        std::vector<std::string> removable;
        size_t entries = 0;
        for (;;) {
            errno = 0;
            auto* entry = readdir(directory.stream());
            if (!entry) { if (errno) return errno; break; }
            const std::string name(entry->d_name);
            if (is_dot_entry(name)) continue;
            if (++entries > kMaxEntries) return EOVERFLOW;
            if (!is_hex(name, 64) || equal_ascii(name, keep_key)) continue;
            struct stat status{};
            if (fstatat(directory.descriptor(), name.c_str(), &status, AT_SYMLINK_NOFOLLOW) != 0) return errno;
            if (S_ISDIR(status.st_mode)) removable.push_back(name);
        }
        std::sort(removable.begin(), removable.end());
        for (const auto& name : removable) {
            // One budget covers the whole prune operation, including all cache trees.
            const int result = remove_cache_at(directory.descriptor(), name, entries);
            if (result) return result;
        }
        return 0;
    } catch (...) {
        return exception_code();
    }
}

} // extern "C"
