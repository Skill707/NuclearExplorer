using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace UnityExplorer.Runtime
{
    /// <summary>Reads evaluated Blender meshes and refreshes shared Unity meshes after a file save.</summary>
    internal static class BlendMeshRegistry
    {
        private sealed class Geometry { internal string Name, Parent, Armature, RigParentBone; internal Vector3 Offset; internal Vector3[] Vertices, Normals; internal Vector2[] UV; internal int[] Triangles; internal string[] Bones; internal BoneWeight[] Weights; internal Matrix4x4[] BindPoses; internal Matrix4x4 SkinLocal, RigLocal; }
        internal sealed class Part { internal string Name, Parent, RigParentBone; internal Vector3 Offset; internal Matrix4x4 RigLocal; internal Mesh Mesh; }
        internal sealed class BlendObject { internal string Name; internal bool IsArmature; }
        private sealed class Entry
        {
            internal string File, Object;
            internal string Parent;
            internal Vector3 Offset;
            internal Mesh Mesh;
            internal DateTime LastWrite, PendingWrite;
            internal bool Busy;
            internal Geometry Result;
            internal Geometry Current;
            internal string Error;
        }
        private sealed class ListRequest { internal List<BlendObject> Result; internal string Error; internal Action<List<BlendObject>, string> Callback; internal bool Done; }
        private sealed class MeshRequest { internal string File, Object, Error; internal DateTime Version; internal Geometry Result; internal Action<Mesh, string> Callback; internal bool Done; }
        private sealed class HierarchyRequest { internal string File, Error; internal DateTime Version; internal List<Geometry> Result; internal Action<List<Part>, string> Callback; internal bool Done; }
        private sealed class RigRequest { internal string File, Error, Data; internal List<Geometry> Meshes; internal long SourceTicks; internal Action<BlenderRigDefinition, string> Callback; internal bool Done; }
        private sealed class RigWatch { internal string File, Name; internal long AttemptTicks; internal float RetryAfter; internal bool Busy; internal BlenderRigDefinition Pending; }
        private static readonly List<Entry> entries = new();
        private static readonly List<ListRequest> requests = new();
        private static readonly List<MeshRequest> meshRequests = new();
        private static readonly List<HierarchyRequest> hierarchyRequests = new();
        private static readonly List<RigRequest> rigRequests = new();
        private static readonly Dictionary<string, RigWatch> rigWatches = new(StringComparer.Ordinal);
        private static readonly object gate = new();
        private static float nextScan;

        internal static string RelativePath(string file)
        {
            string root = Path.GetFullPath(AircraftCatalog.DirectoryPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(file);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !string.Equals(Path.GetExtension(full), ".blend", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The .blend file must be inside an aircraft folder.");
            return full.Substring(root.Length).Replace('\\', '/');
        }

        internal static string FullPath(string relative)
        {
            string full = Path.GetFullPath(Path.Combine(AircraftCatalog.DirectoryPath, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!string.Equals(RelativePath(full), relative.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid .blend path.");
            return full;
        }
        internal static bool Describe(Mesh mesh, out string file, out string name)
        {
            Entry entry = entries.FirstOrDefault(item => item.Mesh == mesh && mesh);
            file = entry?.File; name = entry?.Object;
            return entry != null;
        }

        internal static Mesh Load(string relative, string name)
        {
            string full = FullPath(relative);
            if (!string.Equals(RelativePath(full), relative.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid .blend path.");
            Entry existing = entries.FirstOrDefault(item => string.Equals(item.File, relative, StringComparison.OrdinalIgnoreCase) && item.Object == name && item.Mesh);
            if (existing != null) return existing.Mesh;
            DateTime version = File.GetLastWriteTimeUtc(full);
            Geometry data = ReadGeometry(full, name);
            var mesh = new Mesh { name = "Blender: " + name };
            Apply(mesh, data);
            entries.Add(new Entry { File = relative, Object = name, Mesh = mesh, Parent = data.Parent, Offset = data.Offset, Current = data, LastWrite = version });
            return mesh;
        }

        internal static void Preload(IEnumerable<XElement> references)
        {
            foreach (var group in references.GroupBy(item => (string)item.Attribute("file"), StringComparer.OrdinalIgnoreCase))
            {
                string relative = group.Key;
                if (string.IsNullOrEmpty(relative)) throw new InvalidDataException("Blender mesh file is missing.");
                string full = FullPath(relative);
                if (!string.Equals(RelativePath(full), relative.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid .blend path.");
                string[] names = group.Select(item => (string)item.Attribute("object")).Distinct(StringComparer.Ordinal)
                    .Where(name => !entries.Any(item => string.Equals(item.File, relative, StringComparison.OrdinalIgnoreCase) && item.Object == name && item.Mesh)).ToArray();
                if (names.Length == 0) continue;
                if (names.Any(string.IsNullOrEmpty)) throw new InvalidDataException("Blender object name is missing.");
                DateTime version = File.GetLastWriteTimeUtc(full);
                XElement data = RunBlender(full, "batch", string.Join("\0", names));
                var failures = data.Elements("error").Select(item => Decode((string)item.Attribute("message"))).ToArray();
                if (failures.Length > 0) throw new InvalidDataException("Could not load Blender objects: " + string.Join("; ", failures));
                var geometry = data.Elements("mesh").Select(ParseGeometry).ToDictionary(item => item.Name, StringComparer.Ordinal);
                foreach (string name in names)
                {
                    if (!geometry.TryGetValue(name, out Geometry item)) throw new InvalidDataException("Blender object is missing: " + name);
                    var mesh = new Mesh { name = "Blender: " + name };
                    Apply(mesh, item);
                    entries.Add(new Entry { File = relative, Object = name, Mesh = mesh, Parent = item.Parent, Offset = item.Offset, Current = item, LastWrite = version });
                }
            }
        }

        internal static void ListObjects(string file, Action<List<BlendObject>, string> callback)
        {
            RelativePath(file);
            var request = new ListRequest { Callback = callback };
            lock (gate) requests.Add(request);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    XElement data = RunBlender(file, "list", null);
                    request.Result = data.Elements("object").Select(x => new BlendObject {
                        Name = Decode((string)x.Attribute("name")), IsArmature = (string)x.Attribute("type") == "ARMATURE"
                    }).ToList();
                }
                catch (Exception ex) { request.Error = ex.Message; }
                lock (gate) request.Done = true;
            });
        }

        internal static void RequestMesh(string file, string name, Action<Mesh, string> callback)
        {
            string relative = RelativePath(file);
            Entry existing = entries.FirstOrDefault(item => string.Equals(item.File, relative, StringComparison.OrdinalIgnoreCase) && item.Object == name && item.Mesh);
            if (existing != null) { callback(existing.Mesh, null); return; }
            var request = new MeshRequest { File = relative, Object = name, Callback = callback };
            lock (gate) meshRequests.Add(request);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { request.Version = File.GetLastWriteTimeUtc(file); request.Result = ReadGeometry(file, name); }
                catch (Exception ex) { request.Error = ex.Message; }
                lock (gate) request.Done = true;
            });
        }

        internal static void RequestHierarchy(string file, string name, Action<List<Part>, string> callback)
        {
            string relative = RelativePath(file);
            var request = new HierarchyRequest { File = relative, Callback = callback };
            lock (gate) hierarchyRequests.Add(request);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    request.Version = File.GetLastWriteTimeUtc(file);
                    XElement data = RunBlender(file, "hierarchy", name);
                    request.Result = data.Elements("mesh").Select(ParseGeometry).ToList();
                    if (request.Result.Count == 0 || request.Result[0].Name != name) throw new InvalidDataException("Blender returned an invalid hierarchy.");
                }
                catch (Exception ex) { request.Error = ex.Message; request.Result = null; }
                lock (gate) request.Done = true;
            });
        }

        internal static void RequestRig(string file, string name, Action<BlenderRigDefinition, string> callback, bool includeMeshes = false)
        {
            string relative = RelativePath(file);
            var request = new RigRequest { File = relative, Callback = callback };
            lock (gate) rigRequests.Add(request);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    long before = File.GetLastWriteTimeUtc(file).Ticks;
                    XElement data = RunBlender(file, includeMeshes ? "rig_with_meshes" : "rig", name);
                    request.SourceTicks = File.GetLastWriteTimeUtc(file).Ticks;
                    if (request.SourceTicks != before) throw new IOException("The Blender file changed while it was being read.");
                    request.Data = (data.Element("rig") ?? throw new InvalidDataException("Blender returned no armature."))
                        .ToString(SaveOptions.DisableFormatting);
                    if (includeMeshes) request.Meshes = data.Elements("mesh").Select(ParseGeometry).ToList();
                }
                catch (Exception ex) { request.Error = ex.Message; }
                lock (gate) request.Done = true;
            });
        }

        internal static void Update()
        {
            List<ListRequest> finished;
            lock (gate) { finished = requests.Where(r => r.Done).ToList(); foreach (var r in finished) requests.Remove(r); }
            foreach (ListRequest request in finished) request.Callback?.Invoke(request.Result, request.Error);
            List<RigRequest> finishedRigs;
            lock (gate) { finishedRigs = rigRequests.Where(r => r.Done).ToList(); foreach (var r in finishedRigs) rigRequests.Remove(r); }
            foreach (RigRequest request in finishedRigs)
            {
                BlenderRigDefinition rig = null; string error = request.Error;
                if (request.Data != null)
                    try
                    {
                        rig = BlenderRigDefinition.Read(request.Data); rig.SourceTicks = request.SourceTicks;
                        if (request.Meshes != null)
                        {
                            rig.ImportedMeshes = new List<Part>();
                            foreach (Geometry geometry in request.Meshes)
                            {
                                Entry existing = entries.FirstOrDefault(item => string.Equals(item.File, request.File, StringComparison.OrdinalIgnoreCase) && item.Object == geometry.Name && item.Mesh);
                                Mesh mesh = existing?.Mesh;
                                if (!mesh)
                                {
                                    mesh = new Mesh { name = "Blender: " + geometry.Name };
                                    Apply(mesh, geometry);
                                    entries.Add(new Entry { File = request.File, Object = geometry.Name, Mesh = mesh, Parent = geometry.Parent, Offset = geometry.Offset, Current = geometry, LastWrite = new DateTime(request.SourceTicks, DateTimeKind.Utc) });
                                }
                                else if (existing.LastWrite.Ticks != request.SourceTicks)
                                {
                                    Apply(mesh, geometry); existing.Current = geometry; existing.LastWrite = new DateTime(request.SourceTicks, DateTimeKind.Utc);
                                    RefreshSkinBindings(existing);
                                }
                                rig.ImportedMeshes.Add(new Part { Name = geometry.Name, Mesh = mesh, RigLocal = geometry.RigLocal, RigParentBone = geometry.RigParentBone });
                            }
                        }
                    }
                    catch (Exception ex) { error = ex.Message; }
                request.Callback?.Invoke(rig, error);
            }
            ApplyRigUpdates();
            List<HierarchyRequest> finishedHierarchies;
            lock (gate) { finishedHierarchies = hierarchyRequests.Where(r => r.Done).ToList(); foreach (var r in finishedHierarchies) hierarchyRequests.Remove(r); }
            foreach (HierarchyRequest request in finishedHierarchies)
            {
                List<Part> parts = null; string error = request.Error;
                if (request.Result != null)
                    try
                    {
                        parts = new List<Part>();
                        foreach (Geometry geometry in request.Result)
                        {
                            Entry existing = entries.FirstOrDefault(item => string.Equals(item.File, request.File, StringComparison.OrdinalIgnoreCase) && item.Object == geometry.Name && item.Mesh);
                            Mesh mesh = existing?.Mesh;
                            if (!mesh)
                            {
                                mesh = new Mesh { name = "Blender: " + geometry.Name };
                                Apply(mesh, geometry);
                                entries.Add(new Entry { File = request.File, Object = geometry.Name, Mesh = mesh, Parent = geometry.Parent, Offset = geometry.Offset, Current = geometry, LastWrite = request.Version });
                            }
                            else if (existing.LastWrite != request.Version)
                            {
                                Apply(mesh, geometry);
                                existing.Current = geometry;
                                RefreshColliders(mesh);
                                existing.Parent = geometry.Parent; existing.Offset = geometry.Offset;
                                RefreshOffsets(existing);
                                existing.LastWrite = request.Version;
                            }
                            parts.Add(new Part { Name = geometry.Name, Parent = geometry.Parent, Offset = geometry.Offset, Mesh = mesh });
                        }
                    }
                    catch (Exception ex) { parts = null; error = ex.Message; }
                request.Callback?.Invoke(parts, error);
            }
            List<MeshRequest> finishedMeshes;
            lock (gate) { finishedMeshes = meshRequests.Where(r => r.Done).ToList(); foreach (var r in finishedMeshes) meshRequests.Remove(r); }
            foreach (MeshRequest request in finishedMeshes)
            {
                try
                {
                    if (request.Result == null) { request.Callback?.Invoke(null, request.Error); continue; }
                    Entry existing = entries.FirstOrDefault(item => string.Equals(item.File, request.File, StringComparison.OrdinalIgnoreCase) && item.Object == request.Object && item.Mesh);
                    Mesh mesh = existing?.Mesh;
                    if (!mesh)
                    {
                        mesh = new Mesh { name = "Blender: " + request.Object };
                        Apply(mesh, request.Result);
                        entries.Add(new Entry { File = request.File, Object = request.Object, Mesh = mesh, Parent = request.Result.Parent, Offset = request.Result.Offset, Current = request.Result, LastWrite = request.Version });
                    }
                    request.Callback?.Invoke(mesh, null);
                }
                catch (Exception ex) { request.Callback?.Invoke(null, ex.Message); }
            }
            foreach (Entry entry in entries.ToArray())
            {
                Geometry result = null; string error = null; DateTime version = default;
                lock (gate)
                {
                    if (!entry.Busy && entry.PendingWrite != default)
                    {
                        result = entry.Result; error = entry.Error; version = entry.PendingWrite;
                        entry.Result = null; entry.Error = null; entry.PendingWrite = default;
                    }
                }
                if (version == default) continue;
                if (result != null && entry.Mesh)
                {
                    try
                    {
                        Apply(entry.Mesh, result);
                        entry.Current = result;
                        RefreshSkinBindings(entry);
                        RefreshColliders(entry.Mesh);
                        entry.Parent = result.Parent; entry.Offset = result.Offset;
                        RefreshOffsets(entry);
                        entry.LastWrite = version;
                        ExplorerCore.Log("Blender mesh updated: " + entry.File + " / " + entry.Object);
                    }
                    catch (Exception ex) { entry.LastWrite = version; ExplorerCore.LogWarning("Could not update Blender mesh: " + ex); }
                }
                else { entry.LastWrite = version; ExplorerCore.LogWarning("Blender mesh update failed: " + error); }
            }
            if (Time.realtimeSinceStartup < nextScan) return;
            nextScan = Time.realtimeSinceStartup + 1f;
            ScanRigUpdates();
            foreach (Entry entry in entries.Where(item => item.Mesh && item.Current?.Bones != null)) RefreshSkinBindings(entry);
            foreach (var group in entries.Where(entry => entry.Mesh).GroupBy(entry => entry.File, StringComparer.OrdinalIgnoreCase).ToArray())
            {
                string path = FullPath(group.Key);
                if (!File.Exists(path)) continue;
                DateTime version = File.GetLastWriteTimeUtc(path);
                if (DateTime.UtcNow - version < TimeSpan.FromSeconds(1)) continue;
                Entry[] pending;
                lock (gate)
                {
                    if (group.Any(entry => entry.Busy || entry.PendingWrite != default)) continue;
                    pending = group.Where(entry => version != entry.LastWrite).ToArray();
                    if (pending.Length == 0) continue;
                    foreach (Entry entry in pending) entry.Busy = true;
                }
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var results = new Dictionary<string, Geometry>(StringComparer.Ordinal);
                    var errors = new Dictionary<string, string>(StringComparer.Ordinal);
                    string commonError = null;
                    try
                    {
                        XElement data = RunBlender(path, "batch", string.Join("\0", pending.Select(item => item.Object).ToArray()));
                        foreach (XElement node in data.Elements("mesh")) { Geometry geometry = ParseGeometry(node); results.Add(geometry.Name, geometry); }
                        foreach (XElement node in data.Elements("error"))
                            errors.Add(Decode((string)node.Attribute("name")), Decode((string)node.Attribute("message")));
                    }
                    catch (Exception ex) { commonError = ex.Message; }
                    lock (gate)
                        foreach (Entry entry in pending)
                        {
                            results.TryGetValue(entry.Object, out Geometry result);
                            errors.TryGetValue(entry.Object, out string error);
                            entry.Result = result; entry.Error = error ?? commonError ?? "Blender returned no mesh for " + entry.Object;
                            entry.PendingWrite = version; entry.Busy = false;
                        }
                });
            }
        }

        private static BlenderRigLink[] LoadedRigs()
            => Resources.FindObjectsOfTypeAll(typeof(BlenderRigLink)).OfType<BlenderRigLink>()
                .Where(link => link && !string.IsNullOrEmpty(link.file) && !string.IsNullOrEmpty(link.objectName) && !string.IsNullOrEmpty(link.rigData)).ToArray();

        private static string RigKey(string file, string name) => file.ToUpperInvariant() + "\n" + name;

        private static void ScanRigUpdates()
        {
            foreach (var group in LoadedRigs().GroupBy(link => RigKey(link.file, link.objectName), StringComparer.Ordinal))
            {
                BlenderRigLink first = group.First();
                if (!rigWatches.TryGetValue(group.Key, out RigWatch watch))
                    rigWatches.Add(group.Key, watch = new RigWatch { File = first.file, Name = first.objectName });
                if (watch.Busy || watch.Pending != null || Time.realtimeSinceStartup < watch.RetryAfter) continue;
                try
                {
                    string path = FullPath(watch.File);
                    if (!File.Exists(path)) continue;
                    DateTime version = File.GetLastWriteTimeUtc(path);
                    if (DateTime.UtcNow - version < TimeSpan.FromSeconds(1) || !group.Any(link => link.sourceTicks != version.Ticks)) continue;
                    if (watch.AttemptTicks == version.Ticks) continue;
                    watch.AttemptTicks = version.Ticks; watch.Busy = true;
                    RequestRig(path, watch.Name, (rig, error) =>
                    {
                        watch.Busy = false;
                        if (error != null)
                        {
                            watch.AttemptTicks = 0;
                            watch.RetryAfter = Time.realtimeSinceStartup + 5f;
                            ExplorerCore.LogWarning("Could not refresh Blender armature " + watch.Name + ": " + error);
                            return;
                        }
                        watch.Pending = rig;
                    });
                }
                catch (Exception ex) { watch.Busy = false; ExplorerCore.LogWarning("Could not watch Blender armature " + watch.Name + ": " + ex.Message); }
            }
        }

        private static void ApplyRigUpdates()
        {
            DesignerTransformTool tool = EncyclopediaDesignerMode.Tool;
            if (tool && (tool.IsDragging || tool.IsTyping)) return;
            foreach (RigWatch watch in rigWatches.Values.ToArray())
            {
                BlenderRigDefinition definition = watch.Pending;
                if (definition == null) continue;
                watch.Pending = null;
                string path = FullPath(watch.File);
                if (!File.Exists(path) || File.GetLastWriteTimeUtc(path).Ticks != definition.SourceTicks)
                { watch.AttemptTicks = 0; continue; }
                var rigs = LoadedRigs().Where(link => RigKey(link.file, link.objectName) == RigKey(watch.File, watch.Name) &&
                    link.sourceTicks != definition.SourceTicks).ToArray();
                var handled = new HashSet<BlenderRigLink>();
                DesignerAircraftPreview preview = EncyclopediaDesignerMode.Preview;
                bool failed = false;
                void Failed(Exception ex)
                {
                    failed = true;
                    ExplorerCore.LogWarning("Could not apply Blender armature update " + watch.Name + ": " + ex);
                    if (tool) tool.ReportError("Could not update armature: " + (ex.InnerException?.Message ?? ex.Message));
                }
                if (preview != null)
                    foreach (BlenderRigLink view in rigs)
                    {
                        if (!preview.TryGetPrefabTransform(view.transform, out Transform sourceTransform) || !sourceTransform) continue;
                        BlenderRigLink source = sourceTransform.GetComponent<BlenderRigLink>();
                        if (!source || RigKey(source.file, source.objectName) != RigKey(watch.File, watch.Name)) continue;
                        handled.Add(source); handled.Add(view);
                        try { preview.RefreshRig(source, view, definition); }
                        catch (Exception ex) { Failed(ex); }
                    }
                foreach (BlenderRigLink rig in rigs)
                {
                    if (!rig || handled.Contains(rig)) continue;
                    try
                    {
                        BlenderRigLink.SourceUpdate plan = rig.PrepareSourceUpdate(definition);
                        rig.ApplySourceUpdate(plan);
                    }
                    catch (Exception ex) { Failed(ex); }
                }
                if (failed)
                {
                    watch.AttemptTicks = 0;
                    watch.RetryAfter = Time.realtimeSinceStartup + 5f;
                }
                else
                    ExplorerCore.Log("Blender armature updated: " + watch.File + " / " + watch.Name);
            }
        }

        private static void Apply(Mesh mesh, Geometry data)
        {
            mesh.Clear();
            if (data.Vertices.Length > 65535)
            {
                PropertyInfo indexFormat = typeof(Mesh).GetProperty("indexFormat", BindingFlags.Public | BindingFlags.Instance)
                    ?? throw new InvalidOperationException("This Unity version cannot load a mesh with more than 65535 vertices.");
                indexFormat.SetValue(mesh, Enum.Parse(indexFormat.PropertyType, "UInt32"), null);
            }
            mesh.vertices = data.Vertices;
            mesh.normals = data.Normals;
            mesh.uv = data.UV;
            mesh.triangles = data.Triangles;
            if (data.Weights != null) { mesh.boneWeights = data.Weights; mesh.bindposes = data.BindPoses; }
            mesh.RecalculateBounds();
        }

        internal static bool IsSkinned(Mesh mesh) => entries.Any(entry => entry.Mesh == mesh && entry.Current?.Bones != null);

        internal static Transform[] SkinBones(Mesh mesh, BlenderRigLink rig, Transform identity)
        {
            Entry entry = entries.FirstOrDefault(item => item.Mesh == mesh && item.Current?.Bones != null)
                ?? throw new InvalidOperationException("The Blender skin data is unavailable.");
            Geometry data = entry.Current;
            if (!rig || rig.file != entry.File || rig.objectName != data.Armature)
                throw new InvalidOperationException("Select the matching Blender armature before adding this mesh: " + data.Armature);
            var found = rig.SourceBones();
            var bones = new Transform[data.Bones.Length + 1];
            for (int i = 0; i < data.Bones.Length; i++)
                bones[i] = found.TryGetValue(data.Bones[i], out BlenderRigBone bone) ? bone.transform
                    : throw new InvalidDataException("Missing skin bone: " + data.Bones[i]);
            bones[bones.Length - 1] = identity;
            return bones;
        }

        internal static void BindSkin(SkinnedMeshRenderer renderer, BlenderRigLink rig)
        {
            Transform[] bones = SkinBones(renderer.sharedMesh, rig, renderer.transform);
            renderer.bones = bones;
            renderer.rootBone = rig.transform;
            renderer.updateWhenOffscreen = true;
            Bounds bounds = renderer.sharedMesh.bounds; bounds.Expand(100f); renderer.localBounds = bounds;
        }

        internal static void PositionSkin(Transform transform, Mesh mesh)
        {
            Geometry data = entries.First(item => item.Mesh == mesh).Current;
            BlenderRigPose.Decompose(data.SkinLocal, out Vector3 position, out Quaternion rotation, out Vector3 scale);
            transform.localPosition = position; transform.localRotation = rotation; transform.localScale = scale;
        }

        private static void RefreshSkinBindings(Entry entry)
        {
            if (entry.Current?.Bones == null) return;
            foreach (SkinnedMeshRenderer renderer in Resources.FindObjectsOfTypeAll(typeof(SkinnedMeshRenderer)).OfType<SkinnedMeshRenderer>())
                if (renderer && renderer.sharedMesh == entry.Mesh)
                    try
                    {
                        BlenderRigLink rig = null;
                        // Templates are inactive; GetComponentInParent skips inactive ancestors.
                        for (Transform node = renderer.transform; node && !rig; node = node.parent)
                            rig = node.GetComponent<BlenderRigLink>();
                        BindSkin(renderer, rig);
                    }
                    catch (Exception ex) { ExplorerCore.LogWarning("Could not bind Blender skin " + entry.Object + ": " + ex.Message); }
        }

        private static void RefreshColliders(Mesh mesh)
        {
            foreach (UnityEngine.Object value in Resources.FindObjectsOfTypeAll(typeof(MeshFilter)))
            {
                MeshFilter filter = value as MeshFilter;
                if (!filter || filter.sharedMesh != mesh) continue;
                BlenderPartLink link = filter.GetComponent<BlenderPartLink>();
                if (!link || !link.autoFitCollider) continue;
                BoxCollider box = filter.GetComponent<BoxCollider>();
                if (box)
                {
                    box.center = mesh.bounds.center;
                    Vector3 size = mesh.bounds.size;
                    box.size = new Vector3(Mathf.Max(0.01f, size.x), Mathf.Max(0.01f, size.y), Mathf.Max(0.01f, size.z));
                }
            }
        }

        private static void RefreshOffsets(Entry entry)
        {
            DesignerAircraftPreview preview = EncyclopediaDesignerMode.Preview;
            foreach (UnityEngine.Object value in Resources.FindObjectsOfTypeAll(typeof(BlenderPartLink)))
            {
                BlenderPartLink link = value as BlenderPartLink;
                if (!link || link.file != entry.File || link.objectName != entry.Object) continue;
                bool isPrefab = false;
                foreach (AircraftCatalog.Entry aircraft in AircraftCatalog.Entries)
                {
                    GameObject root = aircraft.Prefabs?.Copy(AircraftPrefabCopies.AircraftField);
                    if (root && (link.transform == root.transform || link.transform.IsChildOf(root.transform))) { isPrefab = true; break; }
                }
                bool isPreview = preview != null && preview.TryGetPrefabTransform(link.transform, out _);
                if (isPrefab || isPreview) ApplyOffset(link, entry);
            }
        }

        internal static void RestoreOffset(BlenderPartLink link)
        {
            if (!link) return;
            Entry entry = entries.FirstOrDefault(item => item.File == link.file && item.Object == link.objectName && item.Mesh);
            if (entry != null) ApplyOffset(link, entry);
        }

        private static void ApplyOffset(BlenderPartLink link, Entry entry)
        {
            if (string.IsNullOrEmpty(link.parentObject) || link.parentObject != entry.Parent) return;
            Vector3 delta = entry.Offset - link.sourceOffset;
            if (delta.sqrMagnitude <= 0.0000000001f) return;
            link.transform.localPosition += delta;
            link.sourceOffset = entry.Offset;
        }

        private static Geometry ReadGeometry(string file, string name)
        {
            XElement data = RunBlender(file, "mesh", name);
            return ParseGeometry(data.Element("mesh") ?? throw new InvalidDataException("Blender returned no mesh."));
        }

        private static Geometry ParseGeometry(XElement data)
        {
            float[] p = ParseFloats((string)data.Element("positions")), n = ParseFloats((string)data.Element("normals")), uv = ParseFloats((string)data.Element("uv"));
            float[] offset = ParseFloats((string)data.Attribute("offset"));
            if (p.Length == 0 || p.Length % 9 != 0 || n.Length != p.Length || uv.Length != p.Length / 3 * 2 || offset.Length != 3)
                throw new InvalidDataException("Blender returned invalid mesh data.");
            int count = p.Length / 3;
            string parent = (string)data.Attribute("parent");
            var result = new Geometry { Name = Decode((string)data.Attribute("name")),
                Parent = string.IsNullOrEmpty(parent) ? null : Decode(parent),
                Offset = new Vector3(offset[0], offset[1], offset[2]), Vertices = new Vector3[count], Normals = new Vector3[count], UV = new Vector2[count], Triangles = new int[count] };
            string rigLocal = (string)data.Attribute("rig_local");
            if (!string.IsNullOrEmpty(rigLocal))
            {
                result.RigLocal = BlenderRigPose.Swap(BlenderRigPose.Matrix(ParseFloats(rigLocal)));
                string bone = (string)data.Attribute("rig_parent_bone");
                result.RigParentBone = string.IsNullOrEmpty(bone) ? null : Decode(bone);
            }
            for (int i = 0; i < count; i++)
            {
                result.Vertices[i] = new Vector3(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);
                result.Normals[i] = new Vector3(n[i * 3], n[i * 3 + 1], n[i * 3 + 2]);
                result.UV[i] = new Vector2(uv[i * 2], uv[i * 2 + 1]);
                result.Triangles[i] = i;
            }
            XElement skin = data.Element("skin");
            if (skin != null)
            {
                XElement[] bones = skin.Elements("bone").ToArray();
                float[] objectValues = ParseFloats((string)skin.Attribute("object_matrix"));
                float[] translation = ParseFloats((string)skin.Attribute("mesh_translation"));
                float[] weights = ParseFloats((string)skin.Element("weights"));
                if (objectValues.Length != 16 || translation.Length != 3 || weights.Length != count * 8)
                    throw new InvalidDataException("Invalid Blender skin data.");
                Matrix4x4 rigObject = BlenderRigPose.Swap(BlenderRigPose.Matrix(objectValues));
                Matrix4x4 meshPosition = Matrix4x4.TRS(new Vector3(translation[0], translation[2], translation[1]), Quaternion.identity, Vector3.one);
                result.SkinLocal = rigObject.inverse * meshPosition;
                result.Armature = Decode((string)skin.Attribute("armature"));
                result.Bones = bones.Select(b => Decode((string)b.Attribute("name"))).ToArray();
                result.BindPoses = new Matrix4x4[bones.Length + 1];
                for (int i = 0; i < bones.Length; i++)
                    result.BindPoses[i] = BlenderRigPose.Swap(BlenderRigPose.Matrix(ParseFloats((string)bones[i].Attribute("rest")))).inverse * result.SkinLocal;
                result.BindPoses[bones.Length] = Matrix4x4.identity;
                result.Weights = new BoneWeight[count];
                for (int i = 0; i < count; i++)
                {
                    int j = i * 8;
                    result.Weights[i] = new BoneWeight { boneIndex0 = (int)weights[j], weight0 = weights[j+1], boneIndex1 = (int)weights[j+2], weight1 = weights[j+3],
                        boneIndex2 = (int)weights[j+4], weight2 = weights[j+5], boneIndex3 = (int)weights[j+6], weight3 = weights[j+7] };
                }
            }
            return result;
        }

        private static float[] ParseFloats(string text) => (text ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();

        private static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));

        internal static string BlenderExecutable()
        {
            string blenderRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Blender Foundation");
            string executable = Directory.Exists(blenderRoot) ? Directory.GetDirectories(blenderRoot, "Blender *").OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase)
                .Select(x => Path.Combine(x, "blender.exe")).FirstOrDefault(File.Exists) : null;
            if (executable != null) return executable;

            // Steam normally places Blender beside Nuclear Option in the same library.
            DirectoryInfo gameDirectory = Directory.GetParent(Application.dataPath);
            string steamCommon = gameDirectory?.Parent?.FullName;
            if (!string.IsNullOrEmpty(steamCommon))
            {
                executable = Path.Combine(Path.Combine(steamCommon, "Blender"), "blender.exe");
                if (File.Exists(executable)) return executable;
            }

            // Also check Steam's default library when the game is installed elsewhere.
            string programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            if (!string.IsNullOrEmpty(programFilesX86))
            {
                executable = Path.Combine(Path.Combine(Path.Combine(Path.Combine(Path.Combine(programFilesX86,
                    "Steam"), "steamapps"), "common"), "Blender"), "blender.exe");
                if (File.Exists(executable)) return executable;
            }
            throw new FileNotFoundException("Blender was not found in Blender Foundation or the Steam library.");
        }

        internal static string ExtractScript(string resource, string prefix)
        {
            string script = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N") + ".py");
            try
            {
                using (Stream source = typeof(BlendMeshRegistry).Assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidOperationException("Blender script is missing: " + resource))
                using (var destination = new FileStream(script, FileMode.CreateNew))
                {
                    byte[] buffer = new byte[8192];
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0) destination.Write(buffer, 0, count);
                }
                return script;
            }
            catch { if (File.Exists(script)) File.Delete(script); throw; }
        }

        private static XElement RunBlender(string file, string mode, string objectName)
        {
            if (!File.Exists(file)) throw new FileNotFoundException("Blender file is missing.", file);
            string executable = BlenderExecutable();
            string script = ExtractScript("NuclearExplorer.BlendReader.py", "nuclearexplorer-blend-");
            try
            {
                string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(objectName ?? ""));
                var info = new ProcessStartInfo(executable, "-b -Y " + Quote(file) + " --python-exit-code 1 -P " + Quote(script) + " -- " + mode + " " + encoded)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var process = new Process { StartInfo = info })
                {
                    var errors = new StringBuilder();
                    process.ErrorDataReceived += (sender, eventArgs) => { if (eventArgs.Data != null) lock (errors) errors.AppendLine(eventArgs.Data); };
                    if (!process.Start()) throw new InvalidOperationException("Could not start Blender.");
                    process.BeginErrorReadLine();
                    string output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit();
                    if (process.ExitCode != 0) throw new InvalidOperationException("Blender could not read " + Path.GetFileName(file) + ": " + errors);
                    const string begin = "NUCLEAR_EXPLORER_BLEND_BEGIN", end = "NUCLEAR_EXPLORER_BLEND_END";
                    int start = output.LastIndexOf(begin, StringComparison.Ordinal), finish = output.LastIndexOf(end, StringComparison.Ordinal);
                    if (start < 0 || finish <= start) throw new InvalidDataException("Blender returned no mesh data.");
                    return XElement.Parse(output.Substring(start + begin.Length, finish - start - begin.Length).Trim());
                }
            }
            finally { if (File.Exists(script)) File.Delete(script); }
        }
        internal static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    public sealed class BlenderPartLink : MonoBehaviour
    {
        public string file;
        public string objectName;
        public string parentObject;
        public Vector3 sourceOffset;
        public bool autoFitCollider = true;
    }
}
