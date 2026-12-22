namespace UnityExplorer.Runtime
{
    /// <summary>Raycasts against the rendered aircraft mesh without adding or querying colliders.</summary>
    internal sealed class DesignerMeshPicker : IDisposable
    {
        internal enum Result { Hit, Miss, Loading, Unavailable }
        private readonly DesignerAircraftPreview preview;
        private readonly DesignerMeshReadback readback;
        private readonly Type unitPartType;
        private Mesh bakedMesh;

        internal DesignerMeshPicker(DesignerAircraftPreview preview, DesignerMeshReadback readback)
        {
            this.preview = preview;
            this.readback = readback;
            unitPartType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnitPart", false)).FirstOrDefault(t => t != null);
        }

        internal Result Pick(Ray ray, out Transform selected)
        {
            selected = null;
            if (!preview.PreviewRoot) return Result.Miss;
            Renderer[] renderers = preview.PreviewRoot.GetComponentsInChildren<Renderer>(true);
            var candidates = new List<Renderer>();
            bool loading = false;
            foreach (Renderer renderer in renderers)
            {
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy || !renderer.isVisible) continue;
                if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer)) continue;
                if (!renderer.bounds.IntersectRay(ray, out float _)) continue;
                if (!preview.TryGetPrefabTransform(renderer.transform, out Transform source) || !source) continue;
                if (renderer is SkinnedMeshRenderer skinned)
                {
                    if (skinned.sharedMesh) candidates.Add(renderer);
                    continue;
                }
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (!filter || !filter.sharedMesh) continue;
                Mesh mesh = filter.sharedMesh;
                candidates.Add(renderer);
                readback.GetVertices(mesh);
                readback.GetTriangles(mesh);
                if (readback.IsPending(mesh)) loading = true;
            }
            if (loading) return Result.Loading;

            float nearest = float.PositiveInfinity, unavailableDistance = float.PositiveInfinity;
            Transform hit = null;
            foreach (Renderer renderer in candidates)
            {
                if (!renderer || !renderer.bounds.IntersectRay(ray, out float boundsDistance)) continue;
                if (boundsDistance > nearest) continue;
                Vector3[] vertices;
                int[] triangles;
                if (renderer is SkinnedMeshRenderer skinned)
                {
                    try
                    {
                        if (!bakedMesh) bakedMesh = new Mesh();
                        bakedMesh.Clear();
                        skinned.BakeMesh(bakedMesh);
                        vertices = bakedMesh.vertices;
                        triangles = bakedMesh.triangles;
                    }
                    catch (Exception ex)
                    {
                        ExplorerCore.LogWarning("Could not read skinned mesh for selection: " + ex.Message);
                        unavailableDistance = Mathf.Min(unavailableDistance, boundsDistance);
                        continue;
                    }
                }
                else
                {
                    MeshFilter filter = renderer.GetComponent<MeshFilter>();
                    Mesh mesh = filter ? filter.sharedMesh : null;
                    vertices = readback.GetVertices(mesh);
                    triangles = readback.GetTriangles(mesh);
                    if (vertices == null || triangles == null)
                    {
                        unavailableDistance = Mathf.Min(unavailableDistance, boundsDistance);
                        continue;
                    }
                }
                Matrix4x4 inverse = renderer.transform.worldToLocalMatrix;
                Vector3 origin = inverse.MultiplyPoint3x4(ray.origin);
                Vector3 direction = inverse.MultiplyVector(ray.direction);
                for (int i = 0; i + 2 < triangles.Length; i += 3)
                {
                    int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                    if (a < 0 || b < 0 || c < 0 || a >= vertices.Length || b >= vertices.Length || c >= vertices.Length) continue;
                    if (IntersectTriangle(origin, direction, vertices[a], vertices[b], vertices[c], out float distance) && distance < nearest)
                    {
                        nearest = distance;
                        hit = renderer.transform;
                    }
                }
            }
            // A missing nearer mesh could hide the apparent hit; do not select a wrong part.
            if (!float.IsPositiveInfinity(unavailableDistance) && unavailableDistance <= nearest) return Result.Unavailable;
            if (!hit) return Result.Miss;
            selected = ResolvePart(hit);
            return selected ? Result.Hit : Result.Miss;
        }

        private Transform ResolvePart(Transform target)
        {
            Transform fallback = target;
            for (Transform node = target; node; node = node.parent)
            {
                if (!preview.TryGetPrefabTransform(node, out Transform source) || !source) break;
                if (unitPartType == null) continue;
                foreach (Component part in source.GetComponents(unitPartType))
                    if (part && !preview.IsRemovedComponent(part)) return node;
            }
            return fallback;
        }

        private static bool IntersectTriangle(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c, out float distance)
        {
            distance = 0f;
            Vector3 edge1 = b - a, edge2 = c - a;
            Vector3 p = Vector3.Cross(direction, edge2);
            float determinant = Vector3.Dot(edge1, p);
            if (Mathf.Abs(determinant) < 0.0000001f) return false;
            float inverse = 1f / determinant;
            Vector3 offset = origin - a;
            float u = Vector3.Dot(offset, p) * inverse;
            if (u < 0f || u > 1f) return false;
            Vector3 q = Vector3.Cross(offset, edge1);
            float v = Vector3.Dot(direction, q) * inverse;
            if (v < 0f || u + v > 1f) return false;
            distance = Vector3.Dot(edge2, q) * inverse;
            return distance >= 0f && !float.IsNaN(distance) && !float.IsInfinity(distance);
        }

        public void Dispose()
        {
            if (bakedMesh) UnityEngine.Object.Destroy(bakedMesh);
            bakedMesh = null;
        }
    }
}
