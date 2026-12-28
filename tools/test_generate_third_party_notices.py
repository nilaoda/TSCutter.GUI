import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from generate_third_party_notices import (CLI_HARDWARE_SECTIONS, CLI_LINUX_MUSL_SECTIONS, CLI_LINUX_SECTIONS,
                                          CLI_SECTIONS, generate_notices, SEPARATOR)


class ThirdPartyNoticesTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.write("THIRD_PARTY_NOTICES.md", "\ufeffSummary / 声明\r\n")
        self.write("LICENSE", "Project GPL\n")
        self.write("THIRD_PARTY_LICENSES.txt", "\ufeffConsolidated licenses\r\n")
        self.output = self.root / "artifact/THIRD_PARTY_NOTICES.txt"

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(text.encode("utf-8"))
        return path

    def metadata(self, packs):
        return self.write("runtime-packs.json", "\ufeff" + json.dumps({"Items": {"ResolvedRuntimePack": packs}}))

    def test_consolidated_output_preserves_original_text_and_is_repeatable(self):
        self.write("design/reference/Original.cs.txt", "Excluded source")

        generate_notices(self.root, self.output)
        first = self.output.read_bytes()
        self.assertTrue(first.startswith("Summary / 声明\r\n".encode()))
        self.assertNotIn(b"\xef\xbb\xbf", first)
        self.assertIn(b"Consolidated licenses\r\n", first)
        self.assertIn(b"Project GPL\n", first)
        self.assertNotIn(b"Excluded", first)
        text = first.decode()
        titles = ["Third-party licenses", "TSCutter.GUI / FFmpegSharedLibraries — GPL v3"]
        positions = [text.index(f"{SEPARATOR}\n{title}\n{SEPARATOR}") for title in titles]
        self.assertEqual(positions, sorted(positions))
        generate_notices(self.root, self.output)
        self.assertEqual(first, self.output.read_bytes())

    def test_resolved_runtimes_are_appended_and_unknown_frameworks_are_ignored(self):
        self.write("runtime pack/LICENSE.TXT", "Actual runtime license\r\n")
        self.write("runtime pack/THIRD-PARTY-NOTICES.TXT", "Actual runtime notices\n")
        self.write("aspnet pack/LICENSE.txt", "ASP.NET Core license\n")
        self.write("aspnet pack/THIRD-PARTY-NOTICES.TXT", "ASP.NET Core notices\n")
        metadata = self.metadata([
            {"FrameworkName": "Custom.Framework", "PackageDirectory": "unused"},
            {"FrameworkName": "Microsoft.AspNetCore.App", "PackageDirectory": str(self.root / "aspnet pack")},
            {"FrameworkName": "Microsoft.NETCore.App", "PackageDirectory": str(self.root / "runtime pack")},
        ])
        def open_case_sensitive(path, *args, **kwargs):
            # Exercise Linux filename matching even on a case-insensitive host.
            if path.name not in {entry.name for entry in path.parent.iterdir()}:
                raise FileNotFoundError(path)
            return open(path, *args, **kwargs)

        with patch.object(Path, "open", open_case_sensitive):
            generate_notices(self.root, self.output, metadata)
        result = self.output.read_bytes()
        self.assertIn(b"Actual runtime license\r\n", result)
        self.assertIn(b"Actual runtime notices\n", result)
        self.assertIn(b"ASP.NET Core license\n", result)
        self.assertIn(b"ASP.NET Core notices\n", result)
        self.assertIn(b"Consolidated licenses\r\n", result)

    def test_incomplete_runtime_fails_without_overwriting_output(self):
        self.output.parent.mkdir()
        self.output.write_bytes(b"Existing output")
        missing_pack = {"FrameworkName": "Microsoft.NETCore.App", "PackageDirectory": str(self.root / "missing")}
        for packs, error in [([], ValueError), ([missing_pack, missing_pack], ValueError),
                             ([missing_pack], FileNotFoundError)]:
            with self.subTest(packs=packs):
                with self.assertRaises(error):
                    generate_notices(self.root, self.output, self.metadata(packs))
                self.assertEqual(b"Existing output", self.output.read_bytes())


    def licenses(self, name, titles, header="Header\r\n"):
        sections = "".join(f"\r\n\r\n{SEPARATOR}\r\n{title}\r\n{SEPARATOR}\r\n\r\n{title} text\r\n" for title in titles)
        return self.write(name, "﻿" + header + sections)

    def write_cli_inputs(self):
        self.licenses("THIRD_PARTY_LICENSES.txt", ["Avalonia/LICENSE.txt", *CLI_SECTIONS, *CLI_HARDWARE_SECTIONS,
                                                   *CLI_LINUX_SECTIONS])
        self.licenses("tools/musl-static/THIRD_PARTY_LICENSES.txt", ["bzip2 1.0.8/LICENSE", *CLI_LINUX_MUSL_SECTIONS])
        self.licenses("src/TSCutter.CLI/THIRD_PARTY_LICENSES.txt", ["FFmpegSharedLibraries: FreeType", "System.CommandLine"])
        self.write("src/TSCutter.CLI/THIRD_PARTY_NOTICES.md", "﻿CLI summary / 命令行声明\r\n")

    def titles(self, text):
        lines = text.splitlines()
        return [lines[index + 1] for index in range(len(lines) - 2)
                if lines[index] == SEPARATOR and lines[index + 2] == SEPARATOR]

    def test_cli_notices_contain_only_linked_components(self):
        self.write_cli_inputs()
        shared = ["FFmpegSharedLibraries: FreeType", "System.CommandLine",
                  "TSCutter.CLI / FFmpegSharedLibraries — GPL v3"]
        for product, expected in [
            ("cli", [*CLI_SECTIONS, *CLI_HARDWARE_SECTIONS, *shared]),
            ("cli-linux", [*CLI_SECTIONS, *CLI_LINUX_SECTIONS, *CLI_LINUX_MUSL_SECTIONS, *shared]),
        ]:
            with self.subTest(product=product):
                generate_notices(self.root, self.output, product=product)
                result = self.output.read_bytes()
                self.assertTrue(result.startswith("CLI summary / 命令行声明\r\n".encode()))
                self.assertNotIn(b"\xef\xbb\xbf", result)
                text = result.decode()
                self.assertEqual(expected, self.titles(text))
                self.assertIn("Opus 1.6.1/COPYING text\r\n", text)
                self.assertNotIn("Header", text)
                self.assertNotIn("Avalonia", text)
                self.assertNotIn("bzip2", text)

    def test_cli_notices_include_only_the_dotnet_runtime(self):
        self.write_cli_inputs()
        self.write("runtime pack/LICENSE.TXT", "Actual runtime license\r\n")
        self.write("runtime pack/THIRD-PARTY-NOTICES.TXT", "Actual runtime notices\n")
        metadata = self.metadata([
            {"FrameworkName": "Microsoft.AspNetCore.App", "PackageDirectory": str(self.root / "missing aspnet pack")},
            {"FrameworkName": "Microsoft.NETCore.App", "PackageDirectory": str(self.root / "runtime pack")},
        ])
        generate_notices(self.root, self.output, metadata, product="cli-linux")
        text = self.output.read_text(encoding="utf-8")
        self.assertEqual(["dotnet/LICENSE.txt", "dotnet/THIRD-PARTY-NOTICES.txt"], self.titles(text)[-2:])
        self.assertIn("Actual runtime notices\n", text)
        self.assertNotIn("aspnetcore", text)

    def test_missing_cli_section_fails_without_overwriting_output(self):
        self.write_cli_inputs()
        self.licenses("THIRD_PARTY_LICENSES.txt", CLI_SECTIONS[1:])
        self.output.parent.mkdir()
        self.output.write_bytes(b"Existing output")
        with self.assertRaisesRegex(ValueError, CLI_SECTIONS[0]):
            generate_notices(self.root, self.output, product="cli")
        self.assertEqual(b"Existing output", self.output.read_bytes())


if __name__ == "__main__":
    unittest.main()
