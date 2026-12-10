#include <string_view>
#include <cstdio>

extern "C" int tml_converter_synthetic_smoke(const char *) noexcept;
extern "C" int tml_inspect_ios_unity(const char *, const char *) noexcept;
extern "C" int tml_prepare_ios_sounds(const char *, const char *,
    int (*)(const char *, int, int, void *), void *, char *, size_t) noexcept;
extern "C" int tml_prepare_ios_art(const char *, const char *, const char *,
    int (*)(const char *, int, int, void *), void *, char *, size_t) noexcept;
extern "C" int tml_prepare_ios_music(const char *, const char *,
    int (*)(const char *, int, int, void *), void *, char *, size_t) noexcept;

int main(int argc, char **argv)
{
    if (argc == 2)
        return tml_converter_synthetic_smoke(argv[1]);
    if ((argc == 3 || argc == 4) && std::string_view(argv[1]) == "--inspect-owned-ios")
        return tml_inspect_ios_unity(argv[2], argc == 4 ? argv[3] : nullptr);
    if (argc == 4 && std::string_view(argv[1]) == "--prepare-ios-sounds") {
        char error[512]{};
        const int rc = tml_prepare_ios_sounds(argv[2], argv[3], nullptr, nullptr, error, sizeof(error));
        if (rc != 0) std::fprintf(stderr, "%s\n", error);
        return rc != 0;
    }
    if (argc == 5 && std::string_view(argv[1]) == "--prepare-ios-art") {
        char error[512]{};
        const int rc = tml_prepare_ios_art(argv[2], argv[3], argv[4], nullptr, nullptr, error, sizeof(error));
        if (rc != 0) std::fprintf(stderr, "%s\n", error);
        return rc != 0;
    }
    if (argc == 4 && std::string_view(argv[1]) == "--prepare-ios-music") {
        char error[512]{};
        const int rc = tml_prepare_ios_music(argv[2], argv[3], nullptr, nullptr, error, sizeof(error));
        if (rc != 0) std::fprintf(stderr, "%s\n", error);
        return rc != 0;
    }
    return 2;
}
