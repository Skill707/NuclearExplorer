using System.Collections;

namespace UnityExplorer.Runtime
{
    /// <summary>Finds the selected part and the outward branch of Nuclear Option part joints.</summary>
    internal sealed class DesignerSelectionGroup
    {
        private sealed class Pose
        {
            internal Transform Transform;
            internal bool Move;
            internal int Depth;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal Vector3 LocalScale;
            internal Vector3 WorldScale;
        }

        private readonly List<Transform> roots = new();
        private readonly List<Transform> protectedParts = new();
        private readonly List<Pose> poses = new();
        internal int PartCount { get; private set; }
        internal IEnumerable<Transform> Roots => roots;

        internal static DesignerSelectionGroup Create(DesignerAircraftPreview preview, Transform selected, bool connected)
        {
            var result = new DesignerSelectionGroup();
            if (!selected || !preview.TryGetPrefabTransform(selected, out Transform selectedSource)) return result;
            Type unitType = FindType("UnitPart");
            Type aeroType = FindType("AeroPart");
            Type jointType = FindType("PartJoint");
            var parts = new Dictionary<Component, Transform>();
            if (unitType != null)
                foreach (var pair in preview.MappedTransforms)
                    foreach (Component part in pair.Value.gameObject.GetComponents(unitType))
                        if (part && !preview.IsRemovedComponent(part) && !parts.ContainsKey(part)) parts.Add(part, pair.Key);

            Component selectedPart = unitType == null ? null : selectedSource.gameObject.GetComponent(unitType);
            if (selectedPart && preview.IsRemovedComponent(selectedPart)) selectedPart = null;

            var movingParts = new HashSet<Component>();
            if (selectedPart && parts.ContainsKey(selectedPart)) movingParts.Add(selectedPart);
            if (connected && selectedPart && aeroType != null && jointType != null)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo joints = aeroType.GetField("joints", flags);
                FieldInfo attached = jointType.GetField("connectedPart", flags);
                if (joints == null || attached == null) throw new MissingMemberException("AeroPart.joints / PartJoint.connectedPart");
                var children = new Dictionary<Component, List<Component>>();
                foreach (var pair in parts)
                {
                    if (!aeroType.IsInstanceOfType(pair.Key)) continue;
                    var connections = joints.GetValue(pair.Key) as IEnumerable;
                    if (connections == null) continue;
                    foreach (object connection in connections)
                    {
                        if (connection == null) continue;
                        Component other = attached.GetValue(connection) as Component;
                        if (!other || other == pair.Key || !parts.ContainsKey(other)) continue;
                        // Joints can link both ways and can cross to the other wing. Orient
                        // connections away from the aircraft root using the prefab hierarchy.
                        Component parent, child;
                        if (IsBelow(pair.Key.transform, other.transform)) { parent = other; child = pair.Key; }
                        else if (IsBelow(other.transform, pair.Key.transform)) { parent = pair.Key; child = other; }
                        else continue;
                        if (!children.TryGetValue(parent, out List<Component> list)) children.Add(parent, list = new List<Component>());
                        list.Add(child);
                    }
                }
                var queue = new Queue<Component>();
                queue.Enqueue(selectedPart);
                while (queue.Count != 0)
                {
                    Component parent = queue.Dequeue();
                    if (!children.TryGetValue(parent, out List<Component> list)) continue;
                    foreach (Component child in list)
                        if (movingParts.Add(child)) queue.Enqueue(child);
                }
            }

            var moving = new HashSet<Transform>();
            if (connected && selectedPart && parts.TryGetValue(selectedPart, out Transform partRoot))
            {
                foreach (Component part in movingParts) if (parts.TryGetValue(part, out Transform target)) moving.Add(target);
            }
            else moving.Add(selected);
            foreach (Transform target in moving)
                if (!moving.Any(other => other != target && IsBelow(target, other))) result.roots.Add(target);

            // Other physical parts nested under a moved object keep their world transform.
            foreach (var pair in parts)
            {
                Transform target = pair.Value;
                if (movingParts.Contains(pair.Key) && (connected || target == selected)) continue;
                if (!result.roots.Any(root => root != target && IsBelow(target, root))) continue;
                if (!result.protectedParts.Contains(target)) result.protectedParts.Add(target);
            }
            result.PartCount = connected && movingParts.Count > 0 ? movingParts.Count : 1;
            return result;
        }

        internal Vector3 Center(Transform selected)
        {
            bool found = false;
            Bounds bounds = default;
            var seen = new HashSet<Renderer>();
            foreach (Transform root in roots)
            {
                if (!root) continue;
                foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>())
                {
                    if (!renderer || !renderer.enabled || !seen.Add(renderer)) continue;
                    if (protectedParts.Any(part => renderer.transform == part || IsBelow(renderer.transform, part))) continue;
                    if (!found) { bounds = renderer.bounds; found = true; }
                    else bounds.Encapsulate(renderer.bounds);
                }
            }
            return found ? bounds.center : selected.position;
        }

        internal void Capture()
        {
            poses.Clear();
            foreach (Transform root in roots) AddPose(root, true);
            foreach (Transform part in protectedParts) AddPose(part, false);
            poses.Sort((a, b) => a.Depth.CompareTo(b.Depth));
        }

        internal void Restore()
        {
            foreach (Pose pose in poses)
            {
                if (!pose.Transform) continue;
                pose.Transform.position = pose.Position;
                pose.Transform.rotation = pose.Rotation;
                pose.Transform.localScale = pose.LocalScale;
            }
        }

        private void AddPose(Transform transform, bool move)
        {
            if (!transform) return;
            poses.Add(new Pose { Transform = transform, Move = move, Depth = Depth(transform), Position = transform.position,
                Rotation = transform.rotation, LocalScale = transform.localScale, WorldScale = transform.lossyScale });
        }

        internal void Translate(Vector3 delta) => Apply(delta, Quaternion.identity, Vector3.one, Quaternion.identity, Vector3.zero);
        internal void Rotate(Quaternion delta, Vector3 pivot) => Apply(Vector3.zero, delta, Vector3.one, Quaternion.identity, pivot);
        internal void Scale(Vector3 factors, Quaternion frame, Vector3 pivot) => Apply(Vector3.zero, Quaternion.identity, factors, frame, pivot);

        private void Apply(Vector3 translation, Quaternion rotation, Vector3 factors, Quaternion frame, Vector3 pivot)
        {
            Quaternion inverse = Quaternion.Inverse(frame);
            foreach (Pose pose in poses)
            {
                Transform target = pose.Transform;
                if (!target) throw new InvalidOperationException("A selected part was destroyed.");
                if (!pose.Move)
                {
                    target.position = pose.Position;
                    target.rotation = pose.Rotation;
                    if ((target.lossyScale - pose.WorldScale).sqrMagnitude > 0.0000000001f) SetWorldScale(target, pose.WorldScale);
                    continue;
                }
                Vector3 offset = inverse * (pose.Position - pivot);
                offset = Vector3.Scale(offset, factors);
                target.position = pivot + rotation * (frame * offset) + translation;
                target.rotation = rotation * pose.Rotation;
                if (factors == Vector3.one) target.localScale = pose.LocalScale;
                else
                {
                    Vector3 x = inverse * (pose.Rotation * Vector3.right);
                    Vector3 y = inverse * (pose.Rotation * Vector3.up);
                    Vector3 z = inverse * (pose.Rotation * Vector3.forward);
                    target.localScale = Vector3.Scale(pose.LocalScale, new Vector3(
                        Vector3.Scale(x, factors).magnitude, Vector3.Scale(y, factors).magnitude, Vector3.Scale(z, factors).magnitude));
                }
            }
        }

        internal static void SetWorldScale(Transform target, Vector3 desired)
        {
            Vector3 current = target.lossyScale;
            Vector3 local = target.localScale;
            local.x = ScaleComponent(local.x, current.x, desired.x);
            local.y = ScaleComponent(local.y, current.y, desired.y);
            local.z = ScaleComponent(local.z, current.z, desired.z);
            target.localScale = local;
        }

        private static float ScaleComponent(float local, float current, float desired)
        {
            if (Mathf.Abs(current) < 0.000001f)
            {
                if (Mathf.Abs(desired) < 0.000001f) return local;
                throw new InvalidOperationException("Cannot set world scale when the current world scale is zero.");
            }
            return local * desired / current;
        }

        private static int Depth(Transform node) { int value = 0; for (Transform parent = node.parent; parent; parent = parent.parent) value++; return value; }
        private static bool IsBelow(Transform node, Transform ancestor)
        {
            for (Transform parent = node.parent; parent; parent = parent.parent) if (parent == ancestor) return true;
            return false;
        }
        private static Type FindType(string name)
            => AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(name, false)).FirstOrDefault(type => type != null);
    }
}
