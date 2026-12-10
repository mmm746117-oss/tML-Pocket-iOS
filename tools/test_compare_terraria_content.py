import tempfile
import unittest
from pathlib import Path

from compare_terraria_content import CHUNK_BYTES, compare


class ResourceComparisonTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.reference = Path(temporary.name, "reference")
        self.candidate = Path(temporary.name, "candidate")
        for directory in (self.reference, self.candidate):
            directory.mkdir()

    def test_inventory_and_large_file_difference(self):
        data = b"x" * (CHUNK_BYTES + 1)
        for directory in (self.reference, self.candidate):
            (directory / "tiles.xnb").write_bytes(data)
        self.assertTrue(compare(self.reference, self.candidate)["exactMatch"])
        (self.candidate / "tiles.xnb").write_bytes(data[:-1] + b"y")
        (self.reference / "audio.xwb").touch()
        (self.candidate / "extra.xsb").touch()
        (self.candidate / "program.exe").touch()
        report = compare(self.reference, self.candidate)
        self.assertFalse(report["exactMatch"])
        self.assertEqual(report["counts"], {"differentBytes": 1, "missing": 1, "extra": 1})
        self.assertEqual([entry["resource"] for entry in report["differences"]],
                         ["audio.xwb", "extra.xsb", "tiles.xnb"])

    def test_empty_reference(self):
        with self.assertRaises(ValueError):
            compare(self.reference, self.candidate)

    def test_prepared_mobile_inventory(self):
        for root, name, data in (
            (self.reference, "Sounds/Chat.xnb", b"sound"),
            (self.reference, "Images/Item_1.xnb", b"original"),
            (self.reference, "Misc/Effect.xnb", b"shader"),
            (self.reference, "TerrariaMusic.xgs", b"settings"),
            (self.candidate, "sound-effects/chat.xnb", b"sound"),
            (self.candidate, "artwork/Images/Item_1.xnb", b"converted"),
            (self.candidate, "music/TerrariaMusic.xgs", b"settings"),
            (self.candidate, "source/Unused.xnb", b"retained source"),
        ):
            path = root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)

        report = compare(self.reference, self.candidate, prepared_mobile=True)
        self.assertEqual(report["counts"], {"differentBytes": 1, "missing": 1, "identical": 2})
        self.assertEqual(report["differences"][-1], {"resource": "Misc/Effect.xnb", "status": "missing"})

    def test_symlink_rejection(self):
        (self.reference / "available.xnb").touch()
        try:
            (self.candidate / "redirect").symlink_to(self.reference, target_is_directory=True)
        except OSError:
            self.skipTest("Creating symbolic links is unavailable")
        with self.assertRaises(ValueError):
            compare(self.reference, self.candidate)


if __name__ == "__main__":
    unittest.main()
