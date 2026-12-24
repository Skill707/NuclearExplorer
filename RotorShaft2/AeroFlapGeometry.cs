using UnityEngine;

namespace NuclearExplorer.Rotor
{
    /// <summary>Approximates flap chord and span coverage from the parts' mesh bounds.</summary>
    internal static class AeroFlapGeometry
    {
        private struct Extents
        {
            internal float MinX, MaxX, MinZ, MaxZ;
            internal bool HasPoint;

            internal void Add(Vector3 point)
            {
                if (!HasPoint)
                {
                    MinX = MaxX = point.x;
                    MinZ = MaxZ = point.z;
                    HasPoint = true;
                    return;
                }
                MinX = Mathf.Min(MinX, point.x); MaxX = Mathf.Max(MaxX, point.x);
                MinZ = Mathf.Min(MinZ, point.z); MaxZ = Mathf.Max(MaxZ, point.z);
            }
        }

        internal static bool TryMeasure(AeroPart2 wing, AeroPart2 flap, Transform flapVisual,
            out float chordFraction, out float spanCoverage)
        {
            chordFraction = spanCoverage = 0f;
            Transform basis = wing.LiftNormal;
            if (!basis) return false;
            var wingBounds = new Extents();
            var flapBounds = new Extents();
            Accumulate(wing.transform, wing.transform, basis, ref wingBounds);
            Accumulate(flapVisual, flap.transform, basis, ref flapBounds);
            float wingSpan = wingBounds.MaxX - wingBounds.MinX;
            // The wing mesh and the movable trailing surface may occupy separate geometry.
            float wingChord = Mathf.Max(wingBounds.MaxZ, flapBounds.MaxZ) - Mathf.Min(wingBounds.MinZ, flapBounds.MinZ);
            float flapChord = flapBounds.MaxZ - flapBounds.MinZ;
            float overlap = Mathf.Min(wingBounds.MaxX, flapBounds.MaxX) - Mathf.Max(wingBounds.MinX, flapBounds.MinX);
            if (!wingBounds.HasPoint || !flapBounds.HasPoint || !(wingSpan > 0.0001f) ||
                !(wingChord > 0.0001f) || !(flapChord > 0.0001f) || !(overlap > 0f)) return false;
            chordFraction = Mathf.Clamp01(flapChord / wingChord);
            spanCoverage = Mathf.Clamp01(overlap / wingSpan);
            return true;
        }

        private static void Accumulate(Transform root, Transform owner, Transform basis, ref Extents extents)
        {
            foreach (MeshFilter filter in root.GetComponentsInChildren<MeshFilter>(true))
                if (filter && filter.sharedMesh && BelongsTo(filter.transform, owner))
                    AddBounds(filter.sharedMesh.bounds, filter.transform, basis, ref extents);
            foreach (SkinnedMeshRenderer renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (renderer && renderer.sharedMesh && BelongsTo(renderer.transform, owner))
                    AddBounds(renderer.sharedMesh.bounds, renderer.transform, basis, ref extents);
        }

        private static bool BelongsTo(Transform node, Transform owner)
        {
            for (Transform current = node; current && current != owner; current = current.parent)
                if (current.GetComponent<AeroPart>()) return false;
            return true;
        }

        private static void AddBounds(Bounds bounds, Transform source, Transform basis, ref Extents extents)
        {
            Vector3 min = bounds.min, max = bounds.max;
            for (int i = 0; i < 8; i++)
            {
                Vector3 local = new Vector3((i & 1) == 0 ? min.x : max.x,
                    (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z);
                Vector3 point = basis.InverseTransformPoint(source.TransformPoint(local));
                if (float.IsNaN(point.x) || float.IsInfinity(point.x) ||
                    float.IsNaN(point.z) || float.IsInfinity(point.z)) continue;
                extents.Add(point);
            }
        }
    }
}
