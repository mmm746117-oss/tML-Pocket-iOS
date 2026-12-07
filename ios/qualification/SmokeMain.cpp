extern "C" int tml_converter_synthetic_smoke(const char *) noexcept;
int main(int argc, char **argv) {
    return argc == 2 ? tml_converter_synthetic_smoke(argv[1]) : 2;
}
