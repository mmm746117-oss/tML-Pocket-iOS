#include <string_view>

extern "C" int tml_converter_synthetic_smoke(const char *) noexcept;
extern "C" int tml_inspect_ios_unity(const char *, const char *) noexcept;

int main(int argc, char **argv)
{
    if (argc == 2)
        return tml_converter_synthetic_smoke(argv[1]);
    if ((argc == 3 || argc == 4) && std::string_view(argv[1]) == "--inspect-owned-ios")
        return tml_inspect_ios_unity(argv[2], argc == 4 ? argv[3] : nullptr);
    return 2;
}
