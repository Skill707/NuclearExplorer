import sys
import os
import base64
import bpy
import xml.etree.ElementTree as ET
from mathutils import Quaternion

args = sys.argv[sys.argv.index('--') + 1:]
source, target = args
root = ET.parse(source).getroot()
if root.tag != 'aircraft' or root.get('version') != '1':
    raise ValueError('Unsupported aircraft export')
bpy.ops.wm.read_factory_settings(use_empty=True)
images = []
for index, element in enumerate(root.find('textures') or []):
    path = os.path.join(os.path.dirname(source), 'texture_%d.png' % index)
    with open(path, 'wb') as stream:
        stream.write(base64.b64decode(element.text or ''))
    image = bpy.data.images.load(path, check_existing=False)
    image.name = element.get('name') or 'Texture'
    image.pack()
    images.append(image)
materials = []
for element in root.find('materials') or []:
    mat = bpy.data.materials.new(element.get('name') or 'Material')
    mat.use_nodes = True
    color = tuple(map(float, element.get('color', '1 1 1 1').split()))
    mat.diffuse_color = color
    nodes = mat.node_tree.nodes
    links = mat.node_tree.links
    shader = nodes.get('Principled BSDF')
    shader.inputs['Base Color'].default_value = color
    shader.inputs['Alpha'].default_value = color[3]
    texture_index = element.get('texture')
    if texture_index is not None:
        tex = nodes.new('ShaderNodeTexImage')
        tex.image = images[int(texture_index)]
        coord = nodes.new('ShaderNodeTexCoord')
        mapping = nodes.new('ShaderNodeMapping')
        sx, sy = map(float, element.get('uvScale', '1 1').split())
        ox, oy = map(float, element.get('uvOffset', '0 0').split())
        mapping.inputs['Scale'].default_value = (sx, sy, 1)
        mapping.inputs['Location'].default_value = (ox, oy, 0)
        links.new(coord.outputs['UV'], mapping.inputs['Vector'])
        links.new(mapping.outputs['Vector'], tex.inputs['Vector'])
        multiply = nodes.new('ShaderNodeMixRGB')
        multiply.blend_type = 'MULTIPLY'
        multiply.inputs[0].default_value = 1
        multiply.inputs[2].default_value = color
        links.new(tex.outputs['Color'], multiply.inputs[1])
        links.new(multiply.outputs[0], shader.inputs['Base Color'])
    materials.append(mat)
meshes = []
for element in root.find('meshes'):
    values = list(map(float, element.findtext('vertices').split()))
    indices = list(map(int, element.findtext('triangles').split()))
    if len(values) % 3 or len(indices) % 3:
        raise ValueError('Invalid aircraft mesh')
    vertices = list(zip(*[iter(values)] * 3))
    faces = list(zip(*[iter(indices)] * 3))
    mesh = bpy.data.meshes.new(element.get('name') or 'Mesh')
    mesh.from_pydata(vertices, [], faces)
    mesh.update()
    uv_values = list(map(float, (element.findtext('uv') or '').split()))
    if len(uv_values) == len(vertices) * 2:
        uv_layer = mesh.uv_layers.new(name='UVMap')
        for loop in mesh.loops:
            i = loop.vertex_index * 2
            uv_layer.data[loop.index].uv = uv_values[i:i + 2]
    groups = list(map(int, (element.findtext('groups') or '').split()))
    if len(groups) != len(mesh.polygons):
        raise ValueError('Submesh face count mismatch for ' + mesh.name)
    for polygon, group in zip(mesh.polygons, groups):
        polygon.material_index = group
    meshes.append(mesh)
objects = []
for element in root.find('nodes'):
    mesh_index = element.get('mesh')
    data = meshes[int(mesh_index)] if mesh_index is not None else None
    slots = element.findall('slot')
    if data is not None and slots:
        data = data.copy()
        for slot in slots:
            index = int(slot.text)
            data.materials.append(materials[index] if index >= 0 else None)
    obj = bpy.data.objects.new(element.get('name') or 'Object', data)
    bpy.context.scene.collection.objects.link(obj)
    parent = int(element.get('parent'))
    if parent >= 0:
        obj.parent = objects[parent]
    obj.location = tuple(map(float, element.get('position').split()))
    obj.rotation_mode = 'QUATERNION'
    obj.rotation_quaternion = Quaternion(tuple(map(float, element.get('rotation').split())))
    obj.scale = tuple(map(float, element.get('scale').split()))
    obj.hide_viewport = element.get('active') == '0'
    obj.hide_render = element.get('active') == '0'
    objects.append(obj)
bpy.ops.wm.save_as_mainfile(filepath=target)
print('NUCLEAR_EXPLORER_EXPORT objects=%d meshes=%d' % (len(objects), len(meshes)))
