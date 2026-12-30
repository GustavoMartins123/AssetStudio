"""Join the managed source manifest with actual EGL logs, without inferring presentation."""
import argparse
import hashlib
import json
import re
from pathlib import Path


def read(path):
    data = path.read_bytes()
    return data.decode("utf-16" if data.startswith(b"\xff\xfe") else "utf-8-sig")


def parse(path, sources):
    log = read(path)
    profile, compiled, total, failures = re.search(
        r"^Summary (\w+) compiled=(\d+)/(\d+) failures=(\d+)", log, re.M
    ).groups()
    result = {"route": path.stem, "compiled": int(compiled), "total": int(total), "failures": int(failures)}
    for key in ["EGL", "Renderer", "Version", "Vendor", "Shading"]:
        result[key] = re.search("^" + key + " (.+)$", log, re.M)[1].strip()
    items = []
    previous = None
    for line in log.splitlines():
        kind, _, detail = line.partition(" ")
        if kind == "Compile":
            file, status = detail.split()
            previous = None
            if file not in sources:
                continue
            if file.split(".")[2] != profile:
                raise ValueError("Mismatched source profile in " + file)
            previous = dict(sources[file], compile=status, link="not-run", execute="not-run", readback=[])
            if status == "fail" and file.startswith("gap."):
                previous["restriction"] = "Required explicit offset rejected by compiler"
            items.append(previous)
        elif previous is not None:
            if kind in ("Link", "Execute"):
                name, status = detail.split()
                if not previous["file"].startswith(name + "."):
                    raise ValueError("Unexpected log record " + name)
                previous[kind.lower()] = status
            if kind in ("Pixels", "Buffer", "Layout", "Workgroup"):
                previous["readback"].append(line)
    if len(items) < int(total):
        raise ValueError("Missing fixture results in " + path.name)
    # The vertex stage is shared by all draws. Each fragment records the paired link.
    items[0]["link"] = items[0]["execute"] = "see-paired-programs"
    result["programs"] = items
    return result


def main():
    args = argparse.ArgumentParser()
    args.add_argument("revision")
    args.add_argument("sources", type=Path)
    args.add_argument("logs", nargs="+", type=Path)
    parsed = args.parse_args()
    manifest = json.loads(read(parsed.sources))
    sources = {}
    for item in manifest["results"]:
        file = item["file"]
        digest = hashlib.sha256((parsed.sources.parent / file).read_bytes()).hexdigest()
        sources[file] = dict(item, sha256=digest, emission="pass")
    report = dict(schema=1, revision=parsed.revision, workingTree=True, presentation="not-run",
                  observations=[parse(path, sources) for path in parsed.logs],
                  emissionOnly=[row for file, row in sources.items() if file.split(".")[2] in ("Hlsl", "Msl")])
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
