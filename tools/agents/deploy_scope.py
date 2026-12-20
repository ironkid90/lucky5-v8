"""Print a GitHub job output for the complete before..after push diff."""
import json
import subprocess
import sys

TOOL_DIRS = ("docs/", ".agents/skills/", "tools/agents/", ".devcontainer/")
TOOL_FILES = {
    ".gitignore", ".github/copilot-instructions.md", "README.md", "AGENTS.md",
    "CLAUDE.md", "GEMINI.md", ".github/workflows/agent-toolkit.yml",
    ".github/workflows/deploy-cloud-run.yml", ".github/workflows/deploy-azure.yml",
}


def git(*args):
    return subprocess.check_output(["git", *args])


def runtime_manifest(revision, path):
    manifest = json.loads(git("show", f"{revision}:{path}"))
    if path == "package-lock.json":
        if manifest.get("lockfileVersion") != 3:
            raise ValueError("Unsupported npm lock format")
        packages = manifest["packages"]
        packages[""].pop("devDependencies", None)
        manifest["packages"] = {k: v for k, v in packages.items() if v.get("dev") is not True}
    else:
        manifest.pop("devDependencies", None)
        scripts = manifest.get("scripts", {})
        for task in ("test", "lint", "format:check"):
            scripts.pop(task, None)
    return manifest


def runtime_changed(before, after):
    # --no-renames includes both endpoints, even when a runtime file moves to docs.
    paths = git("diff", "--no-renames", "--name-only", "-z", before, after, "--")
    for raw in paths.split(b"\0"):
        if not raw:
            continue
        path = raw.decode("utf-8", "surrogateescape")
        if path in TOOL_FILES or path.startswith(TOOL_DIRS):
            continue
        if path in ("package.json", "package-lock.json"):
            if any(subprocess.run(["git", "cat-file", "-e", f"{ref}:{path}"],
                                  stderr=subprocess.DEVNULL).returncode for ref in (before, after)):
                return True
            if runtime_manifest(before, path) == runtime_manifest(after, path):
                continue
        return True
    return False


if __name__ == "__main__":
    import re
    refs = sys.argv[1:]
    if len(refs) != 2 or not all(re.fullmatch(r"[a-fA-F0-9]{40}", ref) for ref in refs):
        sys.exit("Expected the full before and after push SHAs")
    print("runtime=" + str(runtime_changed(*refs)).lower())
