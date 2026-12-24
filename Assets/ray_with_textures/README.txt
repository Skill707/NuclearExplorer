00ed9b18.glb + the 14 texture image(s) it references.

Keep the .glb and the .png files together in one folder - the model refers
to them by relative name, so Blender (File > Import > glTF 2.0) and other
viewers pick the textures up automatically.

The PNG file names are MGS4 texture strcodes. Search that code in the
texture toolkit to preview it, extract the exact DDS, or build a
replacement mod for it. textures.json (when present) lists each
texture's size, format, and whether it is a normal map.
