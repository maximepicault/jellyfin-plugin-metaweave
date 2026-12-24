#!/usr/bin/env python3
"""Checks that docs/architecture/code-map.md names every class file, page, script, test and stored file, and nothing gone.

Reads the Git index, so what is checked is what a commit would contain:  python3 tools/check-code-map.py
Called by .githooks/pre-commit. Prints what is missing and exits with 1; it can't judge the descriptions, only the names.
"""
import os
import re
import subprocess
import sys

MAP = "docs/architecture/code-map.md"
CODE_FOLDERS = ("Services/", "Api/", "Providers/", "ScheduledTasks/")
NOT_STORED = {"backup.json"}  # JSON names in the code that are not a file of the plugin's data folder


def git(*args):
    return subprocess.run(["git", *args], capture_output=True, text=True, encoding="utf-8", check=True).stdout


os.chdir(git("rev-parse", "--show-toplevel").strip())
files = git("ls-files").splitlines()
if MAP not in files:
    sys.exit(f"{MAP} is not in the Git index")
code_map = git("show", ":" + MAP)

# every C# file of the index in one call: "<sha> blob <size>\n<content>\n" for each
cs_files = [f for f in files if f.endswith(".cs")]
raw = subprocess.run(["git", "cat-file", "--batch"], input="".join(f":{f}\n" for f in cs_files).encode(),
                     capture_output=True, check=True).stdout
source, at = {}, 0
for f in cs_files:
    end = raw.index(b"\n", at)
    size = int(raw[at:end].split()[2])
    source[f] = raw[end + 1:end + 1 + size].decode("utf-8-sig")
    at = end + 1 + size + 1


def named(word):
    return re.search(r"(?<![\w.-])" + re.escape(word) + r"(?![\w-])", code_map) is not None


missing, gone = [], []
for f in files:
    folder, name = os.path.split(f)
    if f.endswith(".cs") and f.startswith(CODE_FOLDERS):
        types = re.findall(r"^(?: {4})?(?:public|internal)\s+(?:(?:static|sealed|abstract|partial|readonly)\s+)*"
                           r"(?:class|record struct|record|struct|interface|enum)\s+(\w+)", source[f], re.M)
        if not any(named(t) for t in [name[:-3], *types]):
            missing.append(f"class {name[:-3]} ({f})")
    elif (folder == "Configuration" and name.endswith(".html")) or (folder in ("theme", "web") and name.endswith(".js")):
        if not named(name):
            missing.append(f"page or script {f}")
    elif folder == "tools/ui-test" and name.endswith((".mjs", ".py", ".sh")) and not named(name):
        missing.append(f"test script {f}")
for stored in sorted(set(re.findall(r'"([a-z][a-z0-9-]*\.json)"', "\n".join(source.values()))) - NOT_STORED):
    if not named(stored):
        missing.append(f"stored file {stored}")

# names written in the map that nothing in the repository has any more
known_files = {os.path.basename(f) for f in files}
words = set(re.findall(r"\w+", "\n".join(source.values())))
for quoted in sorted(set(re.findall(r"`([^`\n]+)`", code_map))):
    if re.fullmatch(r"[\w./-]+\.(?:cs|mjs|py|sh|html|js|css)", quoted):
        if os.path.basename(quoted) not in known_files:
            gone.append(f"file {quoted}")
    elif re.fullmatch(r"(?:[A-Z][a-z0-9]+){2,}", quoted) and quoted not in words:
        gone.append(f"name {quoted}")

if missing:
    print(f"{MAP} does not name:\n  " + "\n  ".join(missing))
if gone:
    print(f"{MAP} still names, but the repository no longer has:\n  " + "\n  ".join(gone))
if missing or gone:
    if subprocess.run(["git", "diff", "--quiet", "--", MAP]).returncode:
        print(f"({MAP} has changes that are not staged: maybe they only need a `git add`)")
    sys.exit(1)
