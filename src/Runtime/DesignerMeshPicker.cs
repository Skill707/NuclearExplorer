namespace UnityExplorer.Runtime
{
    /// <summary>Raycasts against the rendered aircraft mesh without adding or querying colliders.</summary>
    internal sealed class DesignerMeshPicker : IDisposable
    {
        internal enum Result { Hit, Miss, Loading, Unavailable }
        private struct MeshHit { internal Transform Transform; internal float Distance; }
        private readonly DesignerAircraftPreview preview;
        private readonly DesignerMeshReadback readback;
        private Mesh bakedMesh;

        internal DesignerMeshPicker(DesignerAircraftPreview preview, DesignerMeshReadback readback)
        {
            this.preview = preview;
            this.readback = readback;
        }

        internal Result Pick(Ray ray, int requestedHit, out Transform selected, out int hitCount)
        {
            selected = null;
            hitCount = 0;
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

            float unavailableDistance = float.PositiveInfinity;
            var hits = new List<MeshHit>();
            foreach (Renderer renderer in candidates)
            {
                if (!renderer || !renderer.bounds.IntersectRay(ray, out float boundsDistance)) continue;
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
                float nearest = float.PositiveInfinity;
                for (int i = 0; i + 2 < triangles.Length; i += 3)
                {
                    int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                    if (a < 0 || b < 0 || c < 0 || a >= vertices.Length || b >= vertices.Length || c >= vertices.Length) continue;
                    if (IntersectTriangle(origin, direction, vertices[a], vertices[b], vertices[c], out float distance) && distance < nearest)
                        nearest = distance;
                }
                if (!float.IsPositiveInfinity(nearest)) hits.Add(new MeshHit { Transform = renderer.transform, Distance = nearest });
            }
            hits.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            var unique = new List<MeshHit>();
            var seen = new HashSet<Transform>();
            foreach (MeshHit candidate in hits)
                if (candidate.Transform && seen.Add(candidate.Transform)) unique.Add(candidate);
            hitCount = unique.Count;
            if (hitCount == 0) return float.IsPositiveInfinity(unavailableDistance) ? Result.Miss : Result.Unavailable;
            MeshHit hit = unique[Math.Max(0, requestedHit) % hitCount];
            // A missing nearer mesh could hide the apparent hit; do not select a wrong part.
            if (!float.IsPositiveInfinity(unavailableDistance) && unavailableDistance <= hit.Distance) return Result.Unavailable;
            selected = hit.Transform;
            return selected ? Result.Hit : Result.Miss;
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
