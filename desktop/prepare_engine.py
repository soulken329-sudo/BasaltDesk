"""Prepare a release-local venv. Reuse installed packages, then let pip check its requirements offline."""

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import sysconfig
from urllib.parse import urlparse
import venv

from pip._vendor.packaging.requirements import Requirement
from pip._vendor.packaging.tags import sys_tags
from pip._vendor.packaging.utils import canonicalize_name, parse_wheel_filename
from pip._vendor.packaging.version import Version


def run(args, **kwargs):
    return subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          encoding="utf-8", errors="replace", **kwargs)


def prepare(root, proxy, rate):
    target = root / ".venv"
    python = target / "Scripts" / "python.exe"
    source_site = Path(sysconfig.get_path("purelib"))
    if not (target / ".seeded").is_file():
        venv.EnvBuilder(with_pip=True).create(target)
        # Copy libraries, including native modules, between venvs of the same base interpreter.
        # The interpreter, pip launchers and activation scripts are created for the final path.
        shutil.copytree(source_site, target / "Lib" / "site-packages", dirs_exist_ok=True,
                        ignore=shutil.ignore_patterns("pip", "pip-*.dist-info", "__pycache__"))
        (target / ".seeded").touch()

    cache = root.parent.parent / "runtime" / "engine-wheels"
    cache.mkdir(parents=True, exist_ok=True)
    requirements = []
    for raw in (root / "requirements.txt").read_text(encoding="utf-8-sig").splitlines():
        line = raw.partition("#")[0].strip()
        if line:
            req = Requirement(line)
            if req.url:
                raise ValueError("The release requests a non-index dependency: " + req.name)
            requirements.append(str(req))

    pip = [str(python), "-I", "-X", "utf8", "-m", "pip", "--isolated", "--disable-pip-version-check"]
    tags = {tag: i for i, tag in enumerate(sys_tags())}
    fetched = set()
    while True:
        result = run(pip + ["install", "--no-input", "--no-index", "--find-links", str(cache)] + requirements)
        if result.returncode == 0:
            break
        # Pip resolves the dependencies. Supply any missing compatible wheel from the official index.
        missing = re.search(r"No matching distribution found for (.+)", result.stdout)
        if not missing:
            raise RuntimeError(result.stdout[-1200:])
        req = Requirement(missing.group(1).split(" (from ")[0].strip())
        if req.url or str(req) in fetched:
            raise RuntimeError(result.stdout[-1200:])
        fetched.add(str(req))
        fetch_wheel(req, cache, proxy, rate, tags)

    for args in [pip + ["check"], [str(python), "-I", "-X", "utf8", "-c",
                 "import os,sys; sys.path.insert(0, os.getcwd()); import serve.server"]]:
        result = run(args, cwd=root)
        if result.returncode:
            raise RuntimeError(result.stdout[-1200:])


def fetch_wheel(req, cache, proxy, rate, tags):
    curl = [str(Path(os.environ["SystemRoot"]) / "System32" / "curl.exe"),
            "--fail", "--silent", "--show-error", "--location", "--proto", "=https", "--proto-redir", "=https",
            "--proxy", proxy, "--noproxy", "", "--connect-timeout", "15", "--speed-time", "60", "--speed-limit", "1"]
    if rate:
        curl.extend(["--limit-rate", str(rate)])
    name = canonicalize_name(req.name)
    pins = [s.version for s in req.specifier if s.operator == "==" and "*" not in s.version]
    url = "https://pypi.org/pypi/" + name + ("/" + pins[0] if pins else "") + "/json"
    metadata = json.loads(subprocess.check_output(curl + [url]))
    groups = {pins[0]: metadata["urls"]} if pins else metadata["releases"]
    choices = []
    for version, files in groups.items():
        if not req.specifier.contains(version):
            continue
        for item in files:
            filename = item["filename"]
            if item.get("yanked") or not filename.endswith(".whl") or Path(filename).name != filename:
                continue
            package, release, _, supported = parse_wheel_filename(filename)
            if package != name or release != Version(version):
                continue
            if item.get("requires_python"):
                from pip._vendor.packaging.specifiers import SpecifierSet
                if not SpecifierSet(item["requires_python"]).contains(sys.version.split()[0]):
                    continue
            preference = min((tags[t] for t in supported if t in tags), default=None)
            if preference is not None:
                choices.append((release, -preference, filename, item))
    if not choices:
        raise RuntimeError("No compatible Windows wheel on PyPI for " + str(req))
    _, _, filename, item = max(choices, key=lambda option: option[:3])
    address = urlparse(item["url"])
    if address.scheme != "https" or address.hostname != "files.pythonhosted.org":
        raise ValueError("Unexpected PyPI download host")
    part = cache / (filename + ".part")
    subprocess.run(curl + ["--output", str(part), item["url"]], check=True)
    with part.open("rb") as handle:
        if hashlib.file_digest(handle, "sha256").hexdigest() != item["digests"]["sha256"]:
            raise ValueError("Wheel SHA-256 mismatch: " + filename)
    part.replace(cache / filename)


try:
    prepare(Path(sys.argv[1]), sys.argv[2], int(sys.argv[3]))
except Exception as error:
    sys.exit(str(error))
