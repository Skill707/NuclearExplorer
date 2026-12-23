import base64
import bpy
import sys
import xml.etree.ElementTree as ET
from mathutils import Matrix


def encode(text):
    return base64.b64encode(text.encode('utf-8')).decode('ascii')


args = sys.argv[sys.argv.index('--') + 1:]
mode = args[0]
result = ET.Element('result', mode=mode)


def nearest_mesh_parent(obj):
    parent = obj.parent
    while parent is not None and parent.type != 'MESH':
        parent = parent.parent
    return parent


def add_mesh(parent, obj, parent_obj):
    node = ET.SubElement(parent, 'mesh', name=encode(obj.name), parent=encode(parent_obj.name) if parent_obj else '')
    offset = obj.matrix_world.translation - parent_obj.matrix_world.translation if parent_obj else (0.0, 0.0, 0.0)
    node.set('offset', ' '.join(format(v, '.9g') for v in (offset[0], offset[2], offset[1])))
    armatures = [m for m in obj.modifiers if m.type == 'ARMATURE' and m.show_viewport and m.object]
    if len(armatures) > 1:
        raise ValueError('Multiple armature modifiers are not supported: ' + obj.name)
    armature = armatures[0].object if armatures else None
    if armature and (armatures[0].use_deform_preserve_volume or armatures[0].vertex_group or not armatures[0].use_vertex_groups):
        raise ValueError('Unsupported armature modifier options on ' + obj.name)
    # Read the undeformed mesh, but retain other modifiers and vertex group weights.
    if armature:
        armatures[0].show_viewport = False
        bpy.context.view_layer.update()
    evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
    mesh = evaluated.to_mesh(preserve_all_data_layers=True, depsgraph=bpy.context.evaluated_depsgraph_get())
    try:
        mesh.calc_loop_triangles()
        uv = mesh.uv_layers.active.data if mesh.uv_layers.active else None
        transform = obj.matrix_world.to_3x3()
        normal_transform = transform.inverted_safe().transposed()
        mirrored = transform.determinant() < 0.0
        positions, normals, texcoords, weights = [], [], [], []
        bone_names = [b.name for b in armature.data.bones if b.use_deform] if armature else []
        bone_indices = {name: index for index, name in enumerate(bone_names)}
        groups = {g.index: bone_indices[g.name] for g in obj.vertex_groups if g.name in bone_indices}
        # Blender is Z-up and right-handed; the target frame is Y-up and left-handed.
        for triangle in mesh.loop_triangles:
            order = (triangle.loops[0], triangle.loops[1], triangle.loops[2]) if mirrored else (triangle.loops[0], triangle.loops[2], triangle.loops[1])
            for loop_index in order:
                loop = mesh.loops[loop_index]
                vertex = mesh.vertices[loop.vertex_index]
                p = transform @ vertex.co
                n = (normal_transform @ mesh.corner_normals[loop_index].vector).normalized()
                positions.extend((p.x, p.z, p.y))
                normals.extend((n.x, n.z, n.y))
                t = uv[loop_index].uv if uv else (0.0, 0.0)
                texcoords.extend((t[0], t[1]))
                if armature:
                    influences = sorted(((groups[g.group], g.weight) for g in vertex.groups if g.group in groups and g.weight > 0), key=lambda item: -item[1])
                    if len(influences) > 4:
                        raise ValueError('More than four bone weights on vertex of ' + obj.name)
                    total = sum(weight for _, weight in influences)
                    # A zero-weight vertex stays in mesh space through a dedicated identity bone.
                    if not influences:
                        influences = [(len(bone_names), 1.0)]
                        total = 1.0
                    influences += [(0, 0.0)] * (4 - len(influences))
                    weights.extend((index, weight / total) for index, weight in influences)
        if not positions:
            raise ValueError('The selected object has no triangles: ' + obj.name)
        ET.SubElement(node, 'positions').text = ' '.join(format(v, '.9g') for v in positions)
        ET.SubElement(node, 'normals').text = ' '.join(format(v, '.9g') for v in normals)
        ET.SubElement(node, 'uv').text = ' '.join(format(v, '.9g') for v in texcoords)
        if armature:
            skin = ET.SubElement(node, 'skin', armature=encode(armature.name), object_matrix=matrix(armature.matrix_world),
                                 mesh_translation=values(obj.matrix_world.translation))
            for name in bone_names:
                ET.SubElement(skin, 'bone', name=encode(name), rest=matrix(armature.data.bones[name].matrix_local))
            ET.SubElement(skin, 'weights').text = ' '.join(str(index) + ' ' + format(weight, '.9g') for index, weight in weights)
    finally:
        evaluated.to_mesh_clear()
        if armature:
            armatures[0].show_viewport = True
            bpy.context.view_layer.update()


def add_descendants(parent, obj, mesh_parent):
    if obj.type == 'MESH':
        add_mesh(parent, obj, mesh_parent)
        mesh_parent = obj
    for child in sorted(obj.children, key=lambda item: item.name.casefold()):
        add_descendants(parent, child, mesh_parent)


def values(items):
    return ' '.join(format(float(v), '.9g') for v in items)


def matrix(value):
    return values(value[row][column] for row in range(4) for column in range(4))


def add_rig(result, obj):
    if obj.pose.ik_solver != 'LEGACY':
        raise ValueError('Only Blender standard IK is supported: ' + obj.pose.ik_solver)
    bpy.context.view_layer.update()
    rig = ET.SubElement(result, 'rig', name=encode(obj.name), object_matrix=matrix(obj.matrix_world))
    for pose in obj.pose.bones:
        bone = pose.bone
        if not bone.use_inherit_rotation or bone.inherit_scale != 'FULL':
            raise ValueError('Unsupported bone inheritance on ' + bone.name)
        node = ET.SubElement(rig, 'bone', name=encode(bone.name), parent=encode(bone.parent.name) if bone.parent else '',
                             length=format(bone.length, '.9g'), rest=matrix(bone.matrix_local),
                             basis=matrix(pose.matrix_basis), ik_stretch=format(pose.ik_stretch, '.9g'),
                             ik_lock=values((int(pose.lock_ik_x), int(pose.lock_ik_y), int(pose.lock_ik_z))),
                             ik_limit=values((int(pose.use_ik_limit_x), int(pose.use_ik_limit_y), int(pose.use_ik_limit_z))),
                             ik_min=values((pose.ik_min_x, pose.ik_min_y, pose.ik_min_z)),
                             ik_max=values((pose.ik_max_x, pose.ik_max_y, pose.ik_max_z)),
                             ik_stiffness=values((pose.ik_stiffness_x, pose.ik_stiffness_y, pose.ik_stiffness_z)))
        for constraint in pose.constraints:
            if constraint.mute or constraint.influence == 0:
                continue
            if constraint.type == 'IK':
                if constraint.target != obj or not constraint.subtarget or constraint.subtarget not in obj.pose.bones:
                    raise ValueError('IK target must be a bone in the same armature: ' + bone.name)
                if constraint.influence != 1:
                    raise ValueError('Partial IK influence is not supported: ' + bone.name)
                if constraint.pole_target and (constraint.pole_target != obj or constraint.pole_subtarget not in obj.pose.bones):
                    raise ValueError('IK pole must be a bone in the same armature: ' + bone.name)
                ET.SubElement(node, 'ik', target=encode(constraint.subtarget), chain=str(constraint.chain_count),
                              iterations=str(constraint.iterations), tail=str(int(constraint.use_tail)),
                              location=str(int(constraint.use_location)), rotation=str(int(constraint.use_rotation)),
                              weight=format(constraint.weight, '.9g'), orientation_weight=format(constraint.orient_weight, '.9g'),
                              pole=encode(constraint.pole_subtarget) if constraint.pole_target else '',
                              pole_angle=format(constraint.pole_angle, '.9g'))
            # Only IK is imported. Other Blender constraints, including Limit Rotation,
            # do not constrain the game rig.


if mode == 'list':
    for obj in sorted(bpy.data.objects, key=lambda item: item.name.casefold()):
        if obj.type in ('MESH', 'ARMATURE'):
            ET.SubElement(result, 'object', name=encode(obj.name), type=obj.type)
elif mode == 'batch':
    names = base64.b64decode(args[1]).decode('utf-8').split('\0')
    for name in names:
        before = len(result)
        try:
            obj = bpy.data.objects.get(name)
            if obj is None or obj.type != 'MESH':
                raise ValueError('Mesh object not found: ' + name)
            add_mesh(result, obj, nearest_mesh_parent(obj))
        except Exception as error:
            for node in list(result)[before:]:
                result.remove(node)
            ET.SubElement(result, 'error', name=encode(name), message=encode(str(error)))
elif mode in ('mesh', 'hierarchy'):
    name = base64.b64decode(args[1]).decode('utf-8')
    obj = bpy.data.objects.get(name)
    if obj is None or obj.type != 'MESH':
        raise ValueError('Mesh object not found: ' + name)
    if mode == 'mesh':
        add_mesh(result, obj, nearest_mesh_parent(obj))
    else:
        add_descendants(result, obj, None)
elif mode == 'rig':
    name = base64.b64decode(args[1]).decode('utf-8')
    obj = bpy.data.objects.get(name)
    if obj is None or obj.type != 'ARMATURE':
        raise ValueError('Armature not found: ' + name)
    add_rig(result, obj)
elif mode == 'rig_with_meshes':
    name = base64.b64decode(args[1]).decode('utf-8')
    obj = bpy.data.objects.get(name)
    if obj is None or obj.type != 'ARMATURE':
        raise ValueError('Armature not found: ' + name)
    add_rig(result, obj)
    for child in sorted(bpy.data.objects, key=lambda item: item.name.casefold()):
        if child.type != 'MESH':
            continue
        ancestor = child.parent
        while ancestor is not None and ancestor != obj:
            ancestor = ancestor.parent
        if ancestor != obj and not any(m.type == 'ARMATURE' and m.show_viewport and m.object == obj for m in child.modifiers):
            continue
        add_mesh(result, child, None)
        node = result[-1]
        bone_name = child.parent_bone if child.parent == obj and child.parent_type == 'BONE' and node.find('skin') is None else ''
        parent_matrix = obj.matrix_world @ obj.pose.bones[bone_name].matrix if bone_name else obj.matrix_world
        node.set('rig_parent_bone', encode(bone_name) if bone_name else '')
        node.set('rig_local', matrix(parent_matrix.inverted_safe() @ Matrix.Translation(child.matrix_world.translation)))
else:
    raise ValueError('Unknown mode: ' + mode)
print('NUCLEAR_EXPLORER_BLEND_BEGIN')
print(ET.tostring(result, encoding='unicode'))
print('NUCLEAR_EXPLORER_BLEND_END')
