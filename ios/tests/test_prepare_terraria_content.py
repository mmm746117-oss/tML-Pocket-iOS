import importlib.util
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import zipfile

spec = importlib.util.spec_from_file_location(
    "prepare", Path(__file__).resolve().parents[1] / "scripts" / "prepare_terraria_content.py"
)
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)


class PrepareTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.output = self.root / "result.zip"

    def fixture(self, root):
        images = root / "Content" / "Images"
        images.mkdir(parents=True)
        (images / "sample.xnb").write_bytes(b"XNBw\x05\x00\x0b\x00\x00\x00\x00")
        (images / "bad.exe").write_bytes(b"not included")
        return root

    def test_folder(self):
        source = self.fixture(self.root / "game")
        self.assertEqual(mod.prepare(source, self.output), 1)
        with zipfile.ZipFile(self.output) as z:
            self.assertEqual(z.namelist(), ["Content/Images/sample.xnb"])
        with self.assertRaises(ValueError):
            mod.prepare(source, self.output)

    def test_missing_content(self):
        source = self.root / "game"
        source.mkdir()
        with self.assertRaises(ValueError):
            mod.prepare(source, self.output)
        self.assertFalse(self.output.exists())

    def test_installer_dispatch_and_wrapper(self):
        wrapper = self.root / "installer.zip"
        with zipfile.ZipFile(wrapper, "w") as z:
            z.writestr("folder/setup_terraria.exe", b"synthetic installer")
            z.writestr("folder/setup_terraria-1.bin", b"synthetic companion")

        def fake_extract(exe, target, extractor):
            self.assertEqual(exe.name, "setup_terraria.exe")
            self.assertTrue(exe.with_name("setup_terraria-1.bin").exists())
            self.fixture(target / "app")

        with patch.object(mod, "extract_installer", side_effect=fake_extract):
            self.assertEqual(mod.prepare(wrapper, self.output), 1)

    def test_direct_exe_dispatch(self):
        exe = self.root / "setup_terraria.exe"
        exe.write_bytes(b"synthetic installer")
        with patch.object(mod, "extract_installer",
                          side_effect=lambda exe, target, tool: self.fixture(target)):
            self.assertEqual(mod.prepare(exe, self.output), 1)

    def test_unsafe_wrapper(self):
        wrapper = self.root / "bad.zip"
        with zipfile.ZipFile(wrapper, "w") as z:
            z.writestr("../setup.exe", b"bad")
        with self.assertRaises(ValueError):
            mod.prepare(wrapper, self.output)
        self.assertFalse(self.output.exists())

    def test_extraction_error_preserves_output_absence(self):
        exe = self.root / "setup_terraria.exe"
        exe.write_bytes(b"synthetic")
        with patch.object(mod, "extract_installer", side_effect=ValueError("unsupported installer")):
            with self.assertRaises(ValueError):
                mod.prepare(exe, self.output)
        self.assertFalse(self.output.exists())


if __name__ == "__main__":
    unittest.main()
