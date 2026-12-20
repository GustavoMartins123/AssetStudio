"""Blender -b --factory-startup --python-exit-code 1 --python animated_mesh.py -- exported.glb proof_directory"""
from pathlib import Path
import math
import sys
import bpy
from mathutils import Vector

FRAMES = (0, 6, 12, 18, 24)
SLOTS = ('Cobalt', 'Amber')


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def load(path):
    bpy.ops.wm.read_factory_settings(use_empty=True)
    require(bpy.ops.import_scene.gltf(filepath=str(path), disable_bone_shape=True) == {'FINISHED'}, 'GLB import failed')
    scene = bpy.context.scene
    cloth, = (o for o in scene.objects if o.type == 'MESH')
    rig, = (o for o in scene.objects if o.type == 'ARMATURE')
    require(cloth.parent == rig and any(m.type == 'ARMATURE' and m.object == rig for m in cloth.modifiers), 'No skin')
    require(len(rig.data.bones) == 2 and rig.data.bones['Tip'].parent == rig.data.bones['Mast'], 'Wrong hierarchy')
    require(tuple(s.name for s in cloth.material_slots) == SLOTS, 'Swapped materials')
    require(list(cloth.data.shape_keys.key_blocks.keys()) == ['Basis', 'Billow'], 'Wrong morph targets')
    require(rig.animation_data and rig.animation_data.action, 'No bone action')
    require(cloth.data.shape_keys.animation_data and cloth.data.shape_keys.animation_data.action, 'No morph action')
    require(scene.render.fps == 24 and scene.render.fps_base == 1, 'Expected 24 fps')
    return scene, cloth, rig


def samples(scene, cloth, rig):
    rows = []
    for frame in FRAMES:
        scene.frame_set(frame)
        t = 1 - abs(frame / 12 - 1)
        x = (rig.matrix_world @ rig.pose.bones['Tip'].head).x
        influence = cloth.data.shape_keys.key_blocks['Billow'].value
        print('BLENDER_SAMPLE', frame, 'X', x, 'Billow', influence)
        require(abs(x + .55 * t) < .0001 and abs(influence - t) < .0001, 'Incorrect joint or shape animation')
        baked = cloth.evaluated_get(bpy.context.evaluated_depsgraph_get())
        mesh = baked.to_mesh()
        try:
            require(len(mesh.polygons) == 280, 'Unexpected topology')
            for slot, name in enumerate(SLOTS):
                for face in mesh.polygons:
                    if face.material_index != slot:
                        continue
                    a, b, c = face.vertices
                    corners = []
                    # Blender Z-up -> glTF Y-up -> Unity left-handed; reverse triangle winding.
                    for i in (a, c, b):
                        p = baked.matrix_world @ mesh.vertices[i].co
                        corners.extend((-p.x, p.z, -p.y))
                    rows.append((frame, name, *corners))
        finally:
            baked.to_mesh_clear()
    return rows


def render(scene, frame, dest):
    scene.frame_set(frame)
    scene.render.engine = 'CYCLES'
    scene.cycles.device = 'CPU'
    scene.cycles.samples = 4
    scene.render.resolution_x = scene.render.resolution_y = 960
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = 'PNG'
    scene.render.filepath = str(dest)
    scene.world = bpy.data.worlds.new('Studio')
    scene.world.color = (.04, .06, .10)
    bpy.ops.object.camera_add(location=(0, 5, .55))
    camera = bpy.context.object
    scene.camera = camera
    camera.rotation_euler = Vector((0, -1, 0)).to_track_quat('-Z', 'Y').to_euler()
    camera.data.type = 'ORTHO'
    camera.data.ortho_scale = 2.12
    bpy.ops.object.light_add(type='AREA', location=(1.4, 3, 3.5))
    lamp = bpy.context.object
    lamp.data.energy = 225
    lamp.data.size = 3
    lamp.rotation_euler = (Vector((0, 0, 1)) - lamp.location).to_track_quat('-Z', 'Y').to_euler()
    bpy.ops.render.render(write_still=True)
    require(dest.stat().st_size > 12000, 'Empty Blender render')
    bpy.data.objects.remove(camera, do_unlink=True)
    bpy.data.objects.remove(lamp, do_unlink=True)


def main(source, out):
    out.mkdir(parents=True, exist_ok=True)
    scene, cloth, rig = load(source)
    before = samples(scene, cloth, rig)
    scene.frame_set(0)
    require(rig.parent is not None and rig.parent.name == 'Scene' and rig.name == 'Sail', 'Missing prefab root')
    for key in cloth.data.shape_keys.key_blocks:
        for point in key.data:
            point.co.x += .085 * math.sin(point.co.z * math.pi * 2)
    cloth.data.update()
    after = samples(scene, cloth, rig)
    require(any(abs(a[2] - b[2]) > .08 for a, b in zip(before, after, strict=True)), 'Mesh edit was lost')
    scene.frame_start = 0
    scene.frame_end = 24
    scene.frame_set(0)
    edited = out / 'sail-edited.glb'
    require(bpy.ops.export_scene.gltf(filepath=str(edited), export_format='GLB', export_animations=True,
        export_animation_mode='ACTIVE_ACTIONS', export_frame_range=True, export_force_sampling=True,
        export_skins=True, export_all_influences=True, export_morph=True, export_materials='EXPORT') == {'FINISHED'},
        'Blender export failed')
    scene, cloth, rig = load(edited)
    reopened = samples(scene, cloth, rig)
    def canonical(rows):
        def key(r):
            pts = [tuple(round(n, 4) for n in r[i:i+3]) for i in (2, 5, 8)]
            return r[:2], min(tuple(pts[k:] + pts[:k]) for k in range(3))
        return sorted(key(r) for r in rows)
    require(canonical(after) == canonical(reopened), 'Changed evaluated triangles after Blender reimport')
    with (out / 'samples.txt').open('w', encoding='ascii') as f:
        for row in reopened:
            print(*row, file=f)
    for frame in (0, 12):
        render(scene, frame, out / f'blender-{frame}.png')
    print('BLENDER_PASS', bpy.app.version_string, 'triangles', len(reopened), 'bones', len(rig.data.bones))


main(*map(Path, sys.argv[sys.argv.index('--') + 1:]))
