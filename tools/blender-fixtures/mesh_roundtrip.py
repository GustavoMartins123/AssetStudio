"""Run with Blender --background --factory-startup --python-exit-code 1 --python <file> -- generate|verify|compare ..."""

import math
from pathlib import Path
import sys

import bmesh
import bpy
from mathutils import Vector


def reopen(path):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    assert bpy.ops.import_scene.gltf(filepath=str(path), disable_bone_shape=True) == {'FINISHED'}
    obj, = [o for o in bpy.context.scene.objects if o.type == 'MESH']
    rig, = [o for o in bpy.context.scene.objects if o.type == 'ARMATURE']
    assert any(m.type == 'ARMATURE' and m.object == rig for m in obj.modifiers)
    assert len(rig.data.bones) == 5 and len(obj.vertex_groups) == 5
    assert len(obj.data.uv_layers) == 8
    return obj


def edit(source, dest):
    obj = reopen(source)
    obj.shape_key_clear()
    mesh = obj.data
    bm = bmesh.new()
    bm.from_mesh(mesh)
    bmesh.ops.dissolve_edges(bm, edges=[e for e in bm.edges if not e.is_boundary])
    bmesh.ops.subdivide_edges(bm, edges=list(bm.edges), cuts=8, use_grid_fill=True)
    bm.to_mesh(mesh)
    bm.free()
    for group in obj.vertex_groups:
        group.remove(list(range(len(mesh.vertices))))
    for v in mesh.vertices:
        x, y, _ = v.co
        v.co.z = .34 * math.sin(3 * x + 1.6 * y) + .18 * (y * y - x * x)
        v.co.x *= 1 - .14 * y
        v.co.y += .12 * x
        v.co.z += .12 * y
        weights = (.45, .25, .15, .10, .05) if x < 0 else (.5, .3, .2)
        for group, weight in enumerate(weights):
            obj.vertex_groups[group].add([v.index], weight, 'REPLACE')
    for poly in mesh.polygons:
        poly.use_smooth = True
    mesh.update()
    obj.shape_key_add(name="Basis")
    for name, sign in (("Lift", -1), ("Curl", 1)):
        shape = obj.shape_key_add(name=name, from_mix=False)
        for point in shape.data:
            d = sign * point.co.x + point.co.y - 1.15
            if d > 0:
                point.co.z += .48 * d
                point.co.x -= sign * .24 * d
    assert bpy.ops.export_scene.gltf(
        filepath=str(dest), export_format="GLB", export_animations=False,
        export_skins=True, export_all_influences=True, export_morph=True,
        export_try_sparse_sk=True, export_try_omit_sparse_sk=False) == {'FINISHED'}
    print("Blender", bpy.app.version_string, "wrote", dest)


def snapshot(obj):
    mesh = obj.data
    assert len(mesh.vertices) == 100 and len(mesh.polygons) == 162
    keys = mesh.shape_keys.key_blocks
    assert list(keys.keys()) == ["Basis", "Lift", "Curl"]
    rows = []
    for v in mesh.vertices:
        weights = [0.] * 5
        for inf in v.groups:
            weights[inf.group] = inf.weight
        rows.append([*v.co, *v.normal, *weights, *keys["Lift"].data[v.index].co,
                     *keys["Curl"].data[v.index].co])
    assert {sum(w > 0 for w in row[6:11]) for row in rows} == {3, 5}
    # Blender can permute vertices and rotate triangle corners on import.
    # Compare directed triangles using positions as the identity of each vertex.
    identities = [tuple(round(x, 5) for x in v.co) for v in mesh.vertices]
    assert len(set(identities)) == len(identities)
    faces = []
    for f in mesh.polygons:
        verts = [identities[v] for v in f.vertices]
        faces.append(min(tuple(verts[i:] + verts[:i]) for i in range(3)))
    uvs = sorted((identities[loop.vertex_index],
                  [n for uv in mesh.uv_layers for n in uv.data[loop.index].uv])
                 for loop in mesh.loops)
    return sorted(faces), sorted(rows, key=lambda r: tuple(round(n, 5) for n in r[:3])), uvs


def render(obj, path):
    scene = bpy.context.scene
    scene.render.engine = 'CYCLES'
    scene.cycles.device = 'CPU'
    scene.cycles.samples = 8
    scene.render.resolution_x, scene.render.resolution_y = 960, 720
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = 'PNG'
    scene.render.filepath = str(path)
    scene.world = bpy.data.worlds.new('Studio')
    scene.world.color = (.065, .078, .105)
    material = bpy.data.materials.new('Inspection')
    material.diffuse_color = (.08, .42, .56, 1)
    material.use_nodes = True
    bsdf = material.node_tree.nodes.get('Principled BSDF')
    if bsdf is not None:
        bsdf.inputs['Base Color'].default_value = (.08, .42, .56, 1)
        bsdf.inputs['Roughness'].default_value = .52
    obj.data.materials.clear()
    obj.data.materials.append(material)
    bpy.ops.object.camera_add(location=(2.6, -4.6, 3.35))
    scene.camera = bpy.context.object
    scene.camera.rotation_euler = (-scene.camera.location).to_track_quat('-Z', 'Y').to_euler()
    scene.camera.data.type = 'ORTHO'
    scene.camera.data.ortho_scale = 3.42
    for location, energy in [((-2., -1., 4.), 340.), ((1., 2., 3.), 155.)]:
        bpy.ops.object.light_add(type='AREA', location=location)
        lamp = bpy.context.object
        lamp.data.energy, lamp.data.size = energy, 3
        lamp.rotation_euler = (-Vector(location)).to_track_quat('-Z', 'Y').to_euler()
    bpy.ops.render.render(write_still=True)


def compare(source, output, *proof):
    snapshots = []
    for i, path in enumerate([source, output]):
        obj = reopen(path)
        snapshots.append(snapshot(obj))
        if proof:
            render(obj, proof[0] / ["blender-edited.png", "blender-reopened.png"][i])
    (faces_a, rows_a, uv_a), (faces_b, rows_b, uv_b) = snapshots
    assert faces_a == faces_b, "Triangle positions or winding changed"
    for a, b in zip(rows_a, rows_b, strict=True):
        assert all(abs(x - y) < (5e-4 if 3 <= i < 6 else 3e-5)
                   for i, (x, y) in enumerate(zip(a, b, strict=True))), (a, b)
    for (p, a), (q, b) in zip(uv_a, uv_b, strict=True):
        assert p == q and all(abs(x - y) < 3e-5 for x, y in zip(a, b, strict=True)), (p, a, q, b)
    print("PASS Blender", bpy.app.version_string, "vertices", len(rows_a), "faces", len(faces_a),
          "UV channels", len(uv_a[0][1]) // 2, "shapes Lift/Curl, influences 3/5")


def verify(path, proof):
    """Re-export the generated GLB in Blender and compare the real scene data."""
    proof.mkdir(parents=True, exist_ok=True)
    before_obj = reopen(path)
    before = snapshot(before_obj)
    render(before_obj, proof / "blender-imported.png")

    reexported = proof / "blender-reexport.glb"
    assert bpy.ops.export_scene.gltf(
        filepath=str(reexported), export_format="GLB", export_animations=False,
        export_skins=True, export_all_influences=True, export_morph=True,
        export_try_sparse_sk=True, export_try_omit_sparse_sk=False) == {'FINISHED'}
    after_obj = reopen(reexported)
    after = snapshot(after_obj)
    render(after_obj, proof / "blender-reopened.png")
    assert before[0] == after[0], "Triangle positions or winding changed in Blender re-export"
    for a, b in zip(before[1], after[1], strict=True):
        assert all(abs(x - y) < (5e-4 if 3 <= i < 6 else 3e-5)
                   for i, (x, y) in enumerate(zip(a, b, strict=True))), (a, b)
    for (p, a), (q, b) in zip(before[2], after[2], strict=True):
        assert p == q and all(abs(x - y) < 3e-5 for x, y in zip(a, b, strict=True)), (p, a, q, b)
    print("PASS Blender", bpy.app.version_string, "reopened", path,
          "vertices", len(after[1]), "faces", len(after[0]),
          "UV channels", len(after[2][0][1]) // 2,
          "shapes Lift/Curl, influences 3/5")


command, *args = sys.argv[sys.argv.index("--") + 1:]
{"generate": edit, "compare": compare, "verify": verify}[command](*map(Path, args))
