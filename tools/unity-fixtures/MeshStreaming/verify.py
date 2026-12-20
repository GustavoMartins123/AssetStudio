"""Verify the official streamed mesh in an external Unity 6000.5.10f1 validation project.

Use a dedicated external project. The probe and its shader are installed under Assets.
Run with --help for required paths. Only a successful run creates the requested output
directory. On failure the sibling .pending-* directory keeps the diagnostic logs.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import uuid

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
FIXTURES = ROOT / "AssetStudio.Tests" / "Fixtures"
BUNDLE = FIXTURES / "Unity/6000.5/mesh-streaming/stream.bundle"
GLB = FIXTURES / "Blender/real-roundtrip/blender_roundtrip_sparse.glb"
CAB = "CAB-0f99854a950d1b101c1d0e1168faa2ba"
WAVE = "2411503459358046244"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def geometry_only(glb):
    """Use just the attributes present on the official wave. Keep Blender's BIN chunk intact."""
    length, = struct.unpack_from("<I", glb, 12)
    doc = json.loads(glb[20:20 + length])
    source = doc["meshes"][0]["primitives"][0]
    attrs = {key: source["attributes"][key] for key in ("POSITION", "NORMAL", "TEXCOORD_0")}
    doc["meshes"] = [{"primitives": [{"attributes": attrs, "indices": source["indices"]}]}]
    doc["nodes"] = [{"mesh": 0}]
    doc["scenes"] = [{"nodes": [0]}]
    doc.pop("skins")
    header = json.dumps(doc, separators=(",", ":")).encode()
    header += b" " * (-len(header) % 4)
    data = glb[20 + length:]
    return struct.pack("<4sIII4s", b"glTF", 2, 20 + len(header) + len(data), len(header), b"JSON") + header + data


def oracle(glb):
    """Decode Blender independently of AssetStudio. Convert winding, handedness and UV origin."""
    magic, version, size, length, tag = struct.unpack_from("<4sIII4s", glb)
    require((magic, version, size, tag) == (b"glTF", 2, len(glb), b"JSON"), "Invalid GLB")
    doc = json.loads(glb[20:20 + length])
    blob = glb[28 + length:]
    mesh, = doc["meshes"]
    primitive, = mesh["primitives"]
    fields = primitive["attributes"]
    accessors = doc["accessors"]
    views = doc["bufferViews"]

    def read(view_index, fmt, offset, vertex):
        view = views[view_index]
        start = offset + vertex * view.get("byteStride", struct.calcsize(fmt))
        require(start + struct.calcsize(fmt) <= view["byteLength"], "GLB exceeds view")
        return struct.unpack_from(fmt, blob, view.get("byteOffset", 0) + start)

    def row(index, vertex):
        a = accessors[index]
        require(vertex < a["count"], "GLB exceeds accessor")
        width = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4, "MAT4": 16}[a["type"]]
        fmt = "<" + str(width) + {5121: "B", 5123: "H", 5126: "f"}[a["componentType"]]
        return read(a["bufferView"], fmt, a.get("byteOffset", 0), vertex)

    def sparse(index):
        a = accessors[index]
        require("bufferView" not in a and a["type"] == "VEC3" and a["componentType"] == 5126,
                "Expected sparse Blender float3 target")
        sparse_data = a["sparse"]
        indices = sparse_data["indices"]
        values = sparse_data["values"]
        fmt = {5121: "<B", 5123: "<H", 5125: "<I"}[indices["componentType"]]
        result = {}
        for i in range(sparse_data["count"]):
            v, = read(indices["bufferView"], fmt, indices.get("byteOffset", 0), i)
            require(v < a["count"] and v not in result, "Invalid sparse index")
            result[v] = read(values["bufferView"], "<3f", values.get("byteOffset", 0), i)
        return result

    count = accessors[fields["POSITION"]]["count"]
    index_count = accessors[primitive["indices"]]["count"]
    require((count, index_count) == (100, 486), "Wrong Blender fixture")
    preserve = "skins" not in doc
    geometry, uvs, indices, normals = bytearray(), bytearray(), bytearray(), bytearray()
    for v in range(count):
        for name in ("POSITION", "NORMAL"):
            x, y, z = row(fields[name], v)
            if preserve and name == "NORMAL":
                normals.extend(struct.pack("<4e", -x, y, z, 0))
            else:
                geometry.extend(struct.pack("<3f", -x, y, z))
        for i in range(1 if preserve else 8):
            u, t = row(fields[f"TEXCOORD_{i}"], v)
            flipped, = struct.unpack("<f", struct.pack("<f", 1 - t))
            uvs.extend(struct.pack("<2e" if preserve else "<2f", u, flipped))
    for i in range(0, index_count, 3):
        for k in (i, i + 2, i + 1):
            indices.extend(struct.pack("<H", row(primitive["indices"], k)[0]))
    data = bytearray(hashlib.sha256(glb).digest())
    for buf in ((geometry, normals, uvs, indices) if preserve else (geometry, uvs, indices)):
        data.extend(hashlib.sha256(buf).digest())
    if preserve:
        return data
    skin, = doc["skins"]
    for i in range(len(skin["joints"])):
        for k, x in enumerate(row(skin["inverseBindMatrices"], i)):
            data.extend(struct.pack("<f", -x if (k // 4 == 0) != (k % 4 == 0) else x))
    for v in range(count):
        joints = row(fields["JOINTS_0"], v) + row(fields["JOINTS_1"], v)
        weights = row(fields["WEIGHTS_0"], v) + row(fields["WEIGHTS_1"], v)
        pairs = [(joint, weight) for joint, weight in zip(joints, weights) if weight > 0]
        data.append(len(pairs))
        for pair in pairs:
            data.extend(struct.pack("<Bf", *pair))
    for target in primitive["targets"]:
        deltas = [sparse(target[key]) for key in ("POSITION", "NORMAL")]
        vertices = sorted(set(deltas[0]) | set(deltas[1]))
        data.extend(struct.pack("<I", len(vertices)))
        for v in vertices:
            data.extend(struct.pack("<I", v))
            for d in deltas:
                x, y, z = d.get(v, (0, 0, 0))
                data.extend(struct.pack("<3f", -x, y, z))
    return data


def check_run(bundle, log, returncode, preserve):
    require(returncode == 0, f"Unity exited with {returncode}, see {log}")
    text = log.read_text(encoding="utf-8", errors="replace")
    require(not re.search(r"(?im)^(?:Crash!!!|Native Crash Reporting|Fatal error|Aborting batchmode|"
                          r".*Unhandled Exception|.*AccessViolationException|.*Stacktrace of threads)", text),
            f"Unity reported a crash in {log}")
    digest = hashlib.sha256(bundle.read_bytes()).hexdigest()
    details = ("STREAM_EXACT wave stream=2 ", "STREAM_PRESERVED strides=12,8,4") if preserve else (
        "STREAM_POSES wave matrices=5 components=80 errors=0",
        "STREAM_SKIN wave influences=400 verticesWith3=50 verticesWith5=50 verified",
        "STREAM_MORPH shape=Lift deltas=26 verified", "STREAM_MORPH shape=Curl deltas=32 verified")
    for marker in (f"STREAM_BEGIN unity=6000.5.10f1 file={bundle} sha256={digest}",
                   "STREAM_EXACT wave stream=0 ", "STREAM_EXACT wave stream=1 ", "STREAM_EXACT wave stream=-1 ",
                   *details,
                   f"STREAM_PASS {bundle}", "Exiting batchmode successfully now!"):
        require(marker in text, f"Missing '{marker}' in {log}")
    png = bundle.with_suffix(".png").read_bytes()
    require(png.startswith(b"\x89PNG\r\n\x1a\n") and struct.unpack_from(">II", png, 16) == (1280, 960),
            "Invalid render")
    render = hashlib.sha256(png).hexdigest()
    match = re.search(r"STREAM_RENDER foreground=(\d+) width=1280 height=960 sha256=([a-f0-9]+)", text)
    require(match and 12288 < int(match[1]) < 1167360 and match[2] == render, "Empty or mismatched render")
    return render


def run(args):
    project, output = args.project.resolve(), args.output.resolve()
    require(not project.is_relative_to(ROOT) and not output.is_relative_to(ROOT),
            "Unity projects and proof output must be outside the repository")
    require(not output.exists(), "Use a new proof directory")
    version = (project / "ProjectSettings/ProjectVersion.txt").read_text()
    require("m_EditorVersion: 6000.5.10f1" in version, "Expected Unity 6000.5.10f1")
    # Some clean exits leave an unlocked UnityLockfile. Windows denies access
    # to an active editor's exclusive handle. Never delete or break that lock.
    lock = project / "Temp/UnityLockfile"
    if lock.exists():
        with lock.open("rb"):
            pass
    for filename, folder in (("VerifyStreamedBundle.cs", "Editor"), ("ValidateStreamedMesh.shader", "")):
        dest = (project / "Assets" / folder / filename).resolve()
        require(dest.is_relative_to(project), "Probe destination outside project")
        dest.parent.mkdir(exist_ok=True, parents=True)
        if not dest.exists() or dest.read_bytes() != (HERE / filename).read_bytes():
            shutil.copyfile(HERE / filename, dest)
    pending = output.with_name(f".pending-{output.name}-{uuid.uuid4().hex}")
    pending.mkdir()
    print(f"Proof workspace {pending}", flush=True)
    reference = pending / "expected.bin"
    source = GLB
    if args.preserve:
        source = pending / "wave-attributes.glb"
        source.write_bytes(geometry_only(GLB.read_bytes()))
    reference.write_bytes(oracle(source.read_bytes()))
    images = set()
    for mode in ("none", "lz4", "lz4hc"):
        folder = pending / mode
        bundle = folder / "stream.bundle"
        command = [args.cli.resolve(), "edit-mesh", BUNDLE, WAVE, source, folder, "--entry", CAB,
                   "--streamed", "--compression", mode]
        if args.migrate:
            command.extend(["--ress-file", "migrated.resS"])
        subprocess.run(command, check=True, timeout=args.timeout)
        log = folder / "proof.log"
        env = dict(os.environ, MESH_PROOF_FILE=str(bundle), MESH_PROOF_ORACLE=str(reference),
                   MESH_PROOF_PRESERVE=str(int(args.preserve)),
                   MESH_PROOF_SOURCE=hashlib.sha256(source.read_bytes()).hexdigest())
        result = subprocess.run([args.unity.resolve(), "-batchmode", "-quit", "-force-d3d11", "-projectPath",
                                 project, "-executeMethod", "VerifyStreamedBundle.Run", "-logFile", log,
                                 "-silent-crashes"], env=env, timeout=args.timeout,
                                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        images.add(check_run(bundle, log, result.returncode, args.preserve))
        require(len(images) == 1, "Render differs between compression modes")
        print(f"Verified {mode} {next(iter(images))}", flush=True)
    pending.rename(output)
    print(f"Passed {output}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("cli", "unity", "project", "output"):
        parser.add_argument("--" + option, required=True, type=Path)
    parser.add_argument("--migrate", action="store_true", help="Move the mesh to migrated.resS in every bundle")
    parser.add_argument("--preserve", action="store_true", help="Test unchanged channel layout with Blender positions, normals and UV0")
    parser.add_argument("--timeout", type=int, default=240)
    run(parser.parse_args())
