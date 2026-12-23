import base64
import bpy
import sys
import xml.etree.ElementTree as ET


def encode(text):
    return base64.b64encode(text.encode('utf-8')).decode('ascii')


args = sys.argv[sys.argv.index('--') + 1:]
mode = args[0]
result = ET.Element('result', mode=mode)
if mode == 'list':
    for obj in sorted(bpy.data.objects, key=lambda item: item.name.casefold()):
        if obj.type == 'MESH':
            ET.SubElement(result, 'object', name=encode(obj.name))
elif mode == 'mesh':
    name = base64.b64decode(args[1]).decode('utf-8')
    obj = bpy.data.objects.get(name)
    if obj is None or obj.type != 'MESH':
        raise ValueError('Mesh object not found: ' + name)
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
            raise ValueError('The selected object has no triangles: ' + name)
        ET.SubElement(result, 'positions').text = ' '.join(format(v, '.9g') for v in positions)
        ET.SubElement(result, 'normals').text = ' '.join(format(v, '.9g') for v in normals)
        ET.SubElement(result, 'uv').text = ' '.join(format(v, '.9g') for v in texcoords)
    finally:
        evaluated.to_mesh_clear()
else:
    raise ValueError('Unknown mode: ' + mode)
print('NUCLEAR_EXPLORER_BLEND_BEGIN')
print(ET.tostring(result, encoding='unicode'))
print('NUCLEAR_EXPLORER_BLEND_END')
