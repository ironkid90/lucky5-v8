import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).with_name("deploy_scope.py").resolve()


class PushRangeTests(unittest.TestCase):
    def test_push_ranges(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)

            def git(*args):
                return subprocess.check_output(["git", *args], cwd=root, text=True).strip()

            def commit():
                git("add", "-A")
                git("-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                    "commit", "-qm", "fixture")
                return git("rev-parse", "HEAD")

            def classify(before, after):
                return subprocess.check_output([sys.executable, SCRIPT, before, after],
                                               cwd=root, text=True).strip()

            git("init", "-q")
            manifest = root / "package.json"
            manifest.write_text('{"dependencies":{"app":"1"}}')
            lock = root / "package-lock.json"
            packages = {"": {"dependencies": {"app": "1"}}, "node_modules/app": {"version": "1"}}

            def lockfile():
                lock.write_text(json.dumps({"lockfileVersion": 3, "packages": packages}))

            lockfile()
            (root / "app.cs").write_text("initial")
            base = commit()
            (root / "docs").mkdir()
            (root / "docs" / "guide.md").write_text("guide")
            docs = commit()
            self.assertEqual(classify(base, docs), "runtime=false")
            manifest.write_text('{"dependencies":{"app":"1"},"devDependencies":{"test":"1"}}')
            packages[""]["devDependencies"] = {"test": "1"}
            packages["node_modules/test"] = {"dev": True, "version": "1"}
            lockfile()
            tooling = commit()
            self.assertEqual(classify(base, tooling), "runtime=false")
            packages["node_modules/app"]["version"] = "2"
            lockfile()
            runtime = commit()
            self.assertEqual(classify(tooling, runtime), "runtime=true")
            (root / "app.cs").rename(root / "docs" / "old.cs")
            moved = commit()
            self.assertEqual(classify(runtime, moved), "runtime=true")
            self.assertEqual(classify(base, moved), "runtime=true")
            bad = subprocess.run([sys.executable, SCRIPT, "f" * 40, moved],
                                 cwd=root, capture_output=True)
            self.assertNotEqual(bad.returncode, 0)


if __name__ == "__main__":
    unittest.main()
