"""Check local New-Release output and optional rollback. Only use trusted local builds."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import zipfile


def digest(data):
    return hashlib.sha256(data).hexdigest().upper()


def require(ok, message):
    if not ok:
        raise ValueError(message)


def verify(directory, previous=None):
    root = Path(directory).resolve()
    raw = (root / "sequence-release.json").read_bytes()
    receipt = json.loads(raw)
    private = root / "private-protection-output" / "sequence"
    require(receipt["Format"] == 1, "unknown receipt")
    for filename, key in (("selected.json", "Selected"), ("previous.json", "Current")):
        require(digest((private / filename).read_bytes()) == receipt[key], key)
    if previous is None:
        report = (private / "comparison.json").read_bytes()
        result = json.loads(report)
        require(receipt["Action"] == "candidate" and not result["NeedsReview"]
                and digest(report) == receipt["ComparisonSha256"]
                and result["Candidate"] == receipt["Selected"]
                and result["Current"] == receipt["Current"], "comparison")
    else:
        before = json.loads(previous)
        require(receipt["Action"] == "rollback" and receipt["SourceReceiptSha256"] == digest(previous)
                and before["Selected"] == receipt["Current"]
                and before["Current"] == receipt["Selected"], "rollback link")
    archive = root / receipt["Archive"]
    require(archive.parent == root and digest(archive.read_bytes()) == receipt["ArchiveSha256"], "zip digest")
    install = root / "installation"
    files = {f.relative_to(install).as_posix(): f for f in install.rglob("*") if f.is_file()}
    with zipfile.ZipFile(archive) as package:
        seen = set()
        for item in package.infolist():
            if item.is_dir():
                continue
            name = item.filename.replace(chr(92), "/")
            require(name in files and name.lower() not in seen, "unexpected zip entry " + name)
            seen.add(name.lower())
            require(not name.lower().endswith((".db", ".jsonl.gz", ".sqlite", ".pdb"))
                    and not Path(name).name.lower().startswith(("trainrogue", "trainhunt", "private-", "comparison.",
                                                               "selected.", "previous.", "sequence-release.")), name)
            require(package.read(item) == files[name].read_bytes(), name)
        require(len(seen) == len(files), "incomplete installation")
    app = sys.argv[3] if len(sys.argv) > 3 else "WOWwow.Hardware.exe"
    probe = subprocess.run([install / app, "--verify-combat-model"], cwd=install,
                           check=True, capture_output=True, timeout=25, creationflags=subprocess.CREATE_NO_WINDOW)
    loaded = json.loads(probe.stdout)
    require(loaded["sequenceSha256"].upper() == receipt["Selected"], "embedded model")
    print(receipt["Action"], len(files), "files", loaded["sequenceSamples"], "samples", receipt["Selected"])
    return raw


if __name__ == "__main__":
    proof = verify(sys.argv[1])
    if len(sys.argv) > 2:
        verify(sys.argv[2], proof)
