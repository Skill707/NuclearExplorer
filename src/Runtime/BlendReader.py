import base64
import bpy
import sys
import xml.etree.ElementTree as ET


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
    evaluated = obj.evaluated_get(bpy.context.evaluated_depsgraph_get())
    mesh = evaluated.to_mesh(preserve_all_data_layers=True, depsgraph=bpy.context.evaluated_depsgraph_get())
    try:
        mesh.calc_loop_triangles()
        uv = mesh.uv_layers.active.data if mesh.uv_layers.active else None
        transform = obj.matrix_world.to_3x3()
        normal_transform = transform.inverted_safe().transposed()
        mirrored = transform.determinant() < 0.0
        positions, normals, texcoords = [], [], []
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
        if not positions:
            raise ValueError('The selected object has no triangles: ' + obj.name)
        ET.SubElement(node, 'positions').text = ' '.join(format(v, '.9g') for v in positions)
        ET.SubElement(node, 'normals').text = ' '.join(format(v, '.9g') for v in normals)
        ET.SubElement(node, 'uv').text = ' '.join(format(v, '.9g') for v in texcoords)
    finally:
        evaluated.to_mesh_clear()


def add_descendants(parent, obj, mesh_parent):
    if obj.type == 'MESH':
        add_mesh(parent, obj, mesh_parent)
        mesh_parent = obj
    for child in sorted(obj.children, key=lambda item: item.name.casefold()):
        add_descendants(parent, child, mesh_parent)


if mode == 'list':
    for obj in sorted(bpy.data.objects, key=lambda item: item.name.casefold()):
        if obj.type == 'MESH':
            ET.SubElement(result, 'object', name=encode(obj.name))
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
else:
    raise ValueError('Unknown mode: ' + mode)
print('NUCLEAR_EXPLORER_BLEND_BEGIN')
print(ET.tostring(result, encoding='unicode'))
print('NUCLEAR_EXPLORER_BLEND_END')
