#if MONO
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using UniverseLib;

namespace UnityExplorer.Runtime
{
    // Creates an editable geometry snapshot without changing the aircraft prefab.
    internal static class AircraftBlendExporter
    {
        private sealed class MeshData { internal Mesh Mesh; internal Vector3[] Vertices; internal Vector2[] UV; internal int[] Indices; }
        private sealed class ExportJob { internal string Error; internal volatile bool Done; }

        internal static void Start(AircraftCatalog.Entry entry)
        {
            try { RuntimeHelper.StartCoroutine(Export(entry)); }
            catch (Exception ex) { ExplorerCore.LogWarning("Could not start Aircraft.blend export: " + ex); }
        }

        private static IEnumerator Export(AircraftCatalog.Entry entry)
        {
            GameObject root = entry.Prefabs.Copy(AircraftPrefabCopies.AircraftField);
            string target = Path.Combine(entry.StorageDirectory, "Aircraft.blend");
            if (!root || File.Exists(target))
            {
                ExplorerCore.LogWarning("Aircraft.blend export skipped: aircraft is unavailable or the file already exists.");
                yield break;
            }
            Transform[] nodes = root.GetComponentsInChildren<Transform>(true);
            var nodeIds = new Dictionary<Transform, int>();
            var meshes = new List<MeshData>();
            var meshIds = new Dictionary<Mesh, int>();
            bool skinned = false;
            for (int i = 0; i < nodes.Length; i++)
            {
                nodeIds.Add(nodes[i], i);
                MeshFilter filter = nodes[i].GetComponent<MeshFilter>();
                SkinnedMeshRenderer skin = nodes[i].GetComponent<SkinnedMeshRenderer>();
                Mesh mesh = filter && filter.sharedMesh ? filter.sharedMesh : skin ? skin.sharedMesh : null;
                if (skin && mesh) skinned = true;
                if (mesh && !meshIds.ContainsKey(mesh)) { meshIds.Add(mesh, meshes.Count); meshes.Add(new MeshData { Mesh = mesh }); }
            }
            if (meshes.Count == 0) { ExplorerCore.LogWarning("Aircraft.blend export failed: no meshes found."); yield break; }
            var readback = new DesignerMeshReadback();
            try
            {
                foreach (MeshData item in meshes) { readback.GetVertices(item.Mesh); readback.GetTriangles(item.Mesh); readback.GetUV(item.Mesh); }
                float deadline = Time.realtimeSinceStartup + 120f;
                while (meshes.Any(item => readback.IsPending(item.Mesh)) && Time.realtimeSinceStartup < deadline)
                {
                    readback.Update();
                    yield return null;
                }
                string failure = null;
                foreach (MeshData item in meshes)
                {
                    item.Vertices = readback.GetVertices(item.Mesh);
                    item.Indices = readback.GetTriangles(item.Mesh);
                    item.UV = readback.GetUV(item.Mesh);
                    if (item.Vertices == null || item.Indices == null || item.Indices.Length == 0)
                    { failure = "Could not read mesh " + (item.Mesh ? item.Mesh.name : "(destroyed)"); break; }
                }
                if (failure != null) { ExplorerCore.LogWarning("Aircraft.blend export failed: " + failure); yield break; }
                foreach (MeshData item in meshes)
                    if (item.UV == null) ExplorerCore.LogWarning("Aircraft.blend: UV readback failed for " + item.Mesh.name);
                XDocument document = null;
                try { document = MakeDocument(nodes, nodeIds, meshes, meshIds); }
                catch (Exception ex) { failure = ex.Message; }
                if (failure != null) { ExplorerCore.LogWarning("Aircraft.blend export failed: " + failure); yield break; }
                string executable = null;
                try { executable = BlenderLocator.FindExecutable(); }
                catch (Exception ex) { failure = ex.Message; }
                if (failure != null) { ExplorerCore.LogWarning("Aircraft.blend export failed: " + failure); yield break; }
                var job = new ExportJob();
                ThreadPool.QueueUserWorkItem(_ => WriteBlend(document, target, executable, job));
                while (!job.Done) yield return null;
                if (job.Error != null) ExplorerCore.LogWarning("Aircraft.blend export failed: " + job.Error);
                else ExplorerCore.Log("Created Aircraft.blend: " + target + (skinned ? " (skinned meshes exported in bind pose)" : ""));
            }
            finally { readback.Dispose(); }
        }

        private static XDocument MakeDocument(Transform[] nodes, Dictionary<Transform, int> nodeIds, List<MeshData> meshes, Dictionary<Mesh, int> meshIds)
        {
            var root = new XElement("aircraft", new XAttribute("version", 1));
            var meshRoot = new XElement("meshes"); root.Add(meshRoot);
            foreach (MeshData item in meshes)
            {
                var positions = new StringBuilder();
                foreach (Vector3 p in item.Vertices) { Append(positions, p.x); Append(positions, p.z); Append(positions, p.y); }
                var indices = new StringBuilder();
                for (int i = 0; i + 2 < item.Indices.Length; i += 3)
                {
                    int a = item.Indices[i], b = item.Indices[i + 1], c = item.Indices[i + 2];
                    if (a < 0 || b < 0 || c < 0 || a >= item.Vertices.Length || b >= item.Vertices.Length || c >= item.Vertices.Length)
                        throw new InvalidOperationException("Invalid triangle index in " + item.Mesh.name);
                    indices.Append(a).Append(' ').Append(c).Append(' ').Append(b).Append(' ');
                }
                var uv = new StringBuilder();
                if (item.UV != null && item.UV.Length == item.Vertices.Length)
                    foreach (Vector2 v in item.UV) { Append(uv, v.x); Append(uv, v.y); }
                var groups = new StringBuilder();
                for (int i = 0; i < item.Mesh.subMeshCount; i++)
                {
                    if (item.Mesh.GetTopology(i) != MeshTopology.Triangles) continue;
                    MethodInfo indexCount = typeof(Mesh).GetMethod("GetIndexCount", new[] { typeof(int) }) ?? throw new NotSupportedException("Mesh index counts are unavailable.");
                    int count = checked((int)Convert.ToUInt32(indexCount.Invoke(item.Mesh, new object[] { i })));
                    for (int j = 0; j < count / 3; j++) groups.Append(i).Append(' ');
                }
                meshRoot.Add(new XElement("mesh", new XAttribute("name", item.Mesh.name), new XElement("vertices", positions.ToString()), new XElement("triangles", indices.ToString()), new XElement("uv", uv.ToString()), new XElement("groups", groups.ToString())));
            }
            var hidden = FindHiddenLods(nodes);
            var materialIds = new Dictionary<Material, int>();
            var textureIds = new Dictionary<Texture, int>();
            var materials = new XElement("materials"); var textures = new XElement("textures");
            root.Add(materials); root.Add(textures);
            var nodeRoot = new XElement("nodes"); root.Add(nodeRoot);
            for (int i = 0; i < nodes.Length; i++)
            {
                Transform t = nodes[i]; Vector3 p = t.localPosition, s = t.localScale; Quaternion q = t.localRotation;
                var node = new XElement("node", new XAttribute("name", t.name), new XAttribute("parent", i == 0 ? -1 : nodeIds[t.parent]),
                    new XAttribute("position", Values(p.x, p.z, p.y)), new XAttribute("rotation", Values(q.w, -q.x, -q.z, -q.y)),
                    new XAttribute("scale", Values(s.x, s.z, s.y)), new XAttribute("active", t.gameObject.activeSelf && !hidden.Contains(t) ? 1 : 0));
                MeshFilter filter = t.GetComponent<MeshFilter>(); SkinnedMeshRenderer skin = t.GetComponent<SkinnedMeshRenderer>();
                Mesh mesh = filter && filter.sharedMesh ? filter.sharedMesh : skin ? skin.sharedMesh : null;
                if (mesh) node.Add(new XAttribute("mesh", meshIds[mesh]));
                Renderer renderer = t.GetComponent<Renderer>();
                if (mesh && renderer)
                {
                    foreach (Material material in renderer.sharedMaterials)
                    {
                        if (!material) { node.Add(new XElement("slot", -1)); continue; }
                        if (!materialIds.TryGetValue(material, out int id))
                        {
                            id = materialIds.Count; materialIds.Add(material, id);
                            materials.Add(ExportMaterial(material, textureIds, textures));
                        }
                        node.Add(new XElement("slot", id));
                    }
                }
                nodeRoot.Add(node);
            }
            return new XDocument(root);
        }

        private static HashSet<Transform> FindHiddenLods(Transform[] nodes)
        {
            var result = new HashSet<Transform>(); var first = new HashSet<Renderer>(); var lower = new HashSet<Renderer>();
            foreach (Transform t in nodes)
            {
                if (Regex.IsMatch(t.name, @"(?:^|[_.\- ])LOD[1-9][0-9]*(?:$|[_.\- ])", RegexOptions.IgnoreCase)) result.Add(t);
                LODGroup group = t.GetComponent<LODGroup>();
                if (!group) continue;
                LOD[] lods = group.GetLODs();
                for (int i = 0; i < lods.Length; i++)
                    foreach (Renderer r in lods[i].renderers) if (r) { if (i == 0) first.Add(r); else lower.Add(r); }
            }
            foreach (Renderer r in lower) if (!first.Contains(r)) result.Add(r.transform);
            return result;
        }

        private static XElement ExportMaterial(Material material, Dictionary<Texture, int> ids, XElement textures)
        {
            Color color = material.HasProperty("_BaseColor") ? material.GetColor("_BaseColor") : material.HasProperty("_Color") ? material.GetColor("_Color") : Color.white;
            var result = new XElement("material", new XAttribute("name", material.name), new XAttribute("color", Values(color.r, color.g, color.b, color.a)));
            foreach (string property in new[] { "_BaseMap", "_MainTex", "_BaseColorMap" })
            {
                if (!material.HasProperty(property)) continue;
                Texture texture = material.GetTexture(property);
                if (!texture) continue;
                if (!ids.TryGetValue(texture, out int id))
                {
                    try
                    {
                        byte[] png = ReadTexture(texture);
                        id = ids.Count; ids.Add(texture, id);
                        textures.Add(new XElement("texture", new XAttribute("name", texture.name), Convert.ToBase64String(png)));
                    }
                    catch (Exception ex) { ExplorerCore.LogWarning("Aircraft.blend: could not export texture " + texture.name + ": " + (ex.InnerException?.Message ?? ex.Message)); break; }
                }
                Vector2 scale = material.GetTextureScale(property), offset = material.GetTextureOffset(property);
                result.Add(new XAttribute("texture", id), new XAttribute("uvScale", Values(scale.x, scale.y)), new XAttribute("uvOffset", Values(offset.x, offset.y)));
                break;
            }
            return result;
        }

        private static byte[] ReadTexture(Texture texture)
        {
            RenderTexture previous = RenderTexture.active;
            RenderTexture buffer = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGB32);
            Texture2D readable = null;
            try
            {
                Graphics.Blit(texture, buffer); RenderTexture.active = buffer;
                readable = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false);
                readable.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0); readable.Apply();
                Type image = Type.GetType("UnityEngine.ImageConversion, UnityEngine.ImageConversionModule")
                    ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnityEngine.ImageConversion", false)).FirstOrDefault(t => t != null);
                MethodInfo encode = image?.GetMethod("EncodeToPNG", new[] { typeof(Texture2D) });
                if (encode == null) throw new NotSupportedException("PNG encoder is unavailable.");
                return (byte[])encode.Invoke(null, new object[] { readable });
            }
            finally { RenderTexture.active = previous; if (readable) UnityEngine.Object.Destroy(readable); RenderTexture.ReleaseTemporary(buffer); }
        }
        private static void Append(StringBuilder builder, float value) { builder.Append(value.ToString("R", CultureInfo.InvariantCulture)).Append(' '); }
        private static string Values(params float[] values) => string.Join(" ", values.Select(v => v.ToString("R", CultureInfo.InvariantCulture)).ToArray());

        private static void WriteBlend(XDocument document, string target, string executable, ExportJob job)
        {
            string temporary = Path.Combine(Path.GetTempPath(), "NuclearExplorer-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temporary);
                string data = Path.Combine(temporary, "aircraft.xml"), script = Path.Combine(temporary, "export.py"), output = Path.Combine(temporary, "Aircraft.blend");
                document.Save(data);
                using (Stream input = typeof(AircraftBlendExporter).Assembly.GetManifestResourceStream("NuclearExplorer.AircraftBlendWriter.py") ?? throw new InvalidOperationException("Blender export script is missing."))
                using (Stream file = File.Create(script)) { byte[] buffer = new byte[8192]; int count; while ((count = input.Read(buffer, 0, buffer.Length)) > 0) file.Write(buffer, 0, count); }
                var info = new ProcessStartInfo { FileName = executable, Arguments = "--background --factory-startup --python \"" + script + "\" -- \"" + data + "\" \"" + output + "\"", UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
                using (Process process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Blender."))
                {
                    string stderr = null; var errorReader = new Thread(() => stderr = process.StandardError.ReadToEnd()); errorReader.Start();
                    string stdout = process.StandardOutput.ReadToEnd(); process.WaitForExit(); errorReader.Join();
                    if (process.ExitCode != 0 || !File.Exists(output)) throw new InvalidOperationException("Blender failed: " + stderr + " " + stdout);
                }
                if (!Directory.Exists(Path.GetDirectoryName(target))) throw new DirectoryNotFoundException("Aircraft folder no longer exists.");
                File.Move(output, target);
            }
            catch (Exception ex) { job.Error = ex.InnerException?.Message ?? ex.Message; }
            finally { try { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); } catch { } Thread.MemoryBarrier(); job.Done = true; }
        }
    }
}
#endif
