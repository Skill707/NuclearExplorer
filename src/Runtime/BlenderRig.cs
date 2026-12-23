#if MONO
namespace UnityExplorer.Runtime
{
    /// <summary>A saved bone marker. Input pose is stored independently of the solved pose.</summary>
    public sealed class BlenderRigBone : MonoBehaviour
    {
        public string boneName;
        public float length;
        public Vector3 restLocalPosition;
        public Quaternion restLocalRotation = Quaternion.identity;
        public Vector3 restLocalScale = Vector3.one;
        public Vector3 inputPosition;
        public Quaternion inputRotation = Quaternion.identity;
        public Vector3 inputScale = Vector3.one;
    }

    /// <summary>Evaluates an imported Blender armature in the game without a Blender process.</summary>
    public sealed class BlenderRigLink : MonoBehaviour
    {
        public string file;
        public string objectName;
        public string rigData;
        public long sourceTicks;

        private BlenderRigDefinition definition;
        private BlenderRigBone[] bones;
        private sealed class BoneState
        {
            internal Matrix4x4 Solved, Input;
        }
        private readonly Dictionary<BlenderRigBone, BoneState> states = new();
        private bool dirty, initialized, failed;
        private string error;

        internal string Error => error;

        internal sealed class SourceUpdate
        {
            internal BlenderRigDefinition Definition;
            internal Dictionary<string, BlenderRigBone> Before, After;
            internal Vector3 RootPosition, RootScale;
            internal Quaternion RootRotation;
            internal Vector3[] Position, Scale, RestPosition, RestScale;
            internal Quaternion[] Rotation, RestRotation;
            internal Vector3[] LocalPosition, LocalScale;
            internal Quaternion[] LocalRotation;
        }

        private bool Owns(BlenderRigBone bone)
        {
            for (Transform node = bone.transform; node; node = node.parent)
            {
                BlenderRigLink owner = node.GetComponent<BlenderRigLink>();
                if (owner) return owner == this;
            }
            return false;
        }

        internal Dictionary<string, BlenderRigBone> SourceBones()
        {
            var result = new Dictionary<string, BlenderRigBone>(StringComparer.Ordinal);
            foreach (BlenderRigBone bone in GetComponentsInChildren<BlenderRigBone>(true))
                if (bone && Owns(bone))
                {
                    if (string.IsNullOrEmpty(bone.boneName) || result.ContainsKey(bone.boneName))
                        throw new InvalidDataException("The armature contains duplicate or unnamed bones.");
                    result.Add(bone.boneName, bone);
                }
            return result;
        }

        internal SourceUpdate PrepareSourceUpdate(BlenderRigDefinition next)
        {
            BlenderRigDefinition previous = BlenderRigDefinition.Read(rigData);
            var previousData = previous.Bones.ToDictionary(item => item.Name, StringComparer.Ordinal);
            var plan = new SourceUpdate { Definition = next, Before = SourceBones(),
                Position = new Vector3[next.Bones.Length], Rotation = new Quaternion[next.Bones.Length], Scale = new Vector3[next.Bones.Length],
                RestPosition = new Vector3[next.Bones.Length], RestRotation = new Quaternion[next.Bones.Length], RestScale = new Vector3[next.Bones.Length],
                LocalPosition = new Vector3[next.Bones.Length], LocalRotation = new Quaternion[next.Bones.Length], LocalScale = new Vector3[next.Bones.Length] };
            Matrix4x4 oldObject = BlenderRigPose.Swap(BlenderRigPose.Matrix(previous.ObjectMatrix));
            Matrix4x4 newObject = BlenderRigPose.Swap(BlenderRigPose.Matrix(next.ObjectMatrix));
            Matrix4x4 currentObject = Matrix4x4.TRS(transform.localPosition, transform.localRotation, transform.localScale);
            BlenderRigPose.Decompose(currentObject * oldObject.inverse * newObject, out plan.RootPosition, out plan.RootRotation, out plan.RootScale);
            for (int i = 0; i < next.Bones.Length; i++)
            {
                BlenderRigDefinition.Bone data = next.Bones[i];
                Matrix4x4 basis = BlenderRigPose.Swap(BlenderRigPose.Matrix(data.Basis));
                if (plan.Before.TryGetValue(data.Name, out BlenderRigBone existing) && previousData.TryGetValue(data.Name, out BlenderRigDefinition.Bone old))
                {
                    Matrix4x4 oldBasis = BlenderRigPose.Swap(BlenderRigPose.Matrix(old.Basis));
                    basis = basis * oldBasis.inverse * Input(existing);
                }
                BlenderRigPose.Decompose(basis, out plan.Position[i], out plan.Rotation[i], out plan.Scale[i]);
                Matrix4x4 rest = BlenderRigPose.RestLocal(next, i);
                BlenderRigPose.Decompose(rest, out plan.RestPosition[i], out plan.RestRotation[i], out plan.RestScale[i]);
                BlenderRigPose.Decompose(rest * basis, out plan.LocalPosition[i], out plan.LocalRotation[i], out plan.LocalScale[i]);
            }
            return plan;
        }

        internal void ApplySourceUpdate(SourceUpdate plan)
        {
            BlenderRigDefinition next = plan.Definition;
            var after = new Dictionary<string, BlenderRigBone>(StringComparer.Ordinal);
            foreach (int index in next.Order)
            {
                BlenderRigDefinition.Bone data = next.Bones[index];
                if (!plan.Before.TryGetValue(data.Name, out BlenderRigBone bone) || !bone)
                {
                    var obj = new GameObject(data.Name);
                    bone = obj.AddComponent<BlenderRigBone>();
                    bone.boneName = data.Name;
                }
                Transform parent = data.Parent < 0 ? transform : after[next.Bones[data.Parent].Name].transform;
                bone.transform.SetParent(parent, false);
                bone.gameObject.name = data.Name; bone.length = data.Length;
                bone.inputPosition = plan.Position[index]; bone.inputRotation = plan.Rotation[index]; bone.inputScale = plan.Scale[index];
                bone.restLocalPosition = plan.RestPosition[index]; bone.restLocalRotation = plan.RestRotation[index]; bone.restLocalScale = plan.RestScale[index];
                bone.transform.localPosition = plan.LocalPosition[index]; bone.transform.localRotation = plan.LocalRotation[index]; bone.transform.localScale = plan.LocalScale[index];
                after.Add(data.Name, bone);
            }
            foreach (var pair in plan.Before)
            {
                if (after.ContainsKey(pair.Key) || !pair.Value) continue;
                Transform removed = pair.Value.transform;
                for (int i = removed.childCount - 1; i >= 0; i--)
                {
                    Transform child = removed.GetChild(i);
                    BlenderRigBone childBone = child.GetComponent<BlenderRigBone>();
                    if (!childBone || !Owns(childBone)) child.SetParent(transform, true);
                }
            }
            foreach (var pair in plan.Before)
            {
                if (after.ContainsKey(pair.Key) || !pair.Value) continue;
                pair.Value.gameObject.SetActive(false);
                pair.Value.transform.SetParent(null, false);
                UnityEngine.Object.Destroy(pair.Value.gameObject);
            }
            transform.localPosition = plan.RootPosition; transform.localRotation = plan.RootRotation; transform.localScale = plan.RootScale;
            rigData = next.Data; sourceTicks = next.SourceTicks;
            definition = null; bones = null; states.Clear(); initialized = false; failed = false; error = null; dirty = true;
            plan.After = after;
        }

        private void Update()
        {
            if (failed || string.IsNullOrEmpty(rigData)) return;
            try
            {
                if (!initialized) Initialize();
                CaptureExternalChanges();
                if (!dirty) return;
                BlenderRigPose.Evaluate(definition, bones);
                foreach (BlenderRigBone bone in bones) RememberSolved(bone);
                dirty = false;
                error = null;
            }
            catch (Exception ex)
            {
                error = ex.InnerException?.Message ?? ex.Message;
                ExplorerCore.LogWarning("Blender armature " + objectName + ": " + ex);
                failed = true;
            }
        }

        private void Initialize()
        {
            definition = BlenderRigDefinition.Read(rigData);
            Dictionary<string, BlenderRigBone> found = SourceBones();
            if (found.Count != definition.Bones.Length) throw new InvalidDataException("The saved armature hierarchy does not match its Blender data.");
            bones = new BlenderRigBone[definition.Bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                BlenderRigDefinition.Bone data = definition.Bones[i];
                if (!found.TryGetValue(data.Name, out BlenderRigBone bone)) throw new InvalidDataException("Missing armature bone: " + data.Name);
                Transform expected = data.Parent < 0 ? transform : found[definition.Bones[data.Parent].Name].transform;
                if (bone.transform.parent != expected) throw new InvalidDataException("Incorrect armature bone parent: " + data.Name);
                bone.length = data.Length;
                bones[i] = bone;
                Matrix4x4 rest = BlenderRigPose.RestLocal(definition, i);
                BlenderRigPose.Decompose(rest, out bone.restLocalPosition, out bone.restLocalRotation, out bone.restLocalScale);
                RememberSolved(bone);
            }
            dirty = true; initialized = true;
        }

        private static Matrix4x4 Pose(Transform value)
            => Matrix4x4.TRS(value.localPosition, value.localRotation, value.localScale);

        private static Matrix4x4 Input(BlenderRigBone bone)
            => Matrix4x4.TRS(bone.inputPosition, bone.inputRotation, bone.inputScale);

        private void RememberSolved(BlenderRigBone bone)
        {
            if (!states.TryGetValue(bone, out BoneState state)) states.Add(bone, state = new BoneState());
            state.Solved = Pose(bone.transform);
            state.Input = Input(bone);
        }

        private void CaptureExternalChanges()
        {
            foreach (BlenderRigBone bone in bones)
            {
                if (!bone || !states.TryGetValue(bone, out BoneState state)) continue;
                Matrix4x4 current = Pose(bone.transform);
                Matrix4x4 input = Input(bone);
                for (int row = 0; row < 3; row++)
                    for (int column = 0; column < 4; column++)
                        if (Mathf.Abs(input[row, column] - state.Input[row, column]) > 0.00001f) dirty = true;
                bool changed = false;
                for (int row = 0; row < 3 && !changed; row++)
                    for (int column = 0; column < 4; column++)
                        if (Mathf.Abs(current[row, column] - state.Solved[row, column]) > 0.00001f) { changed = true; break; }
                if (changed) CaptureBoneEdit(bone);
            }
        }

        internal void CaptureBoneEdit(BlenderRigBone bone)
        {
            if (!bone) return;
            Matrix4x4 basis = states.TryGetValue(bone, out BoneState state)
                ? state.Input * state.Solved.inverse * Pose(bone.transform)
                : Matrix4x4.TRS(bone.restLocalPosition, bone.restLocalRotation, bone.restLocalScale).inverse * Pose(bone.transform);
            BlenderRigPose.Decompose(basis, out bone.inputPosition, out bone.inputRotation, out bone.inputScale);
            RememberSolved(bone);
            dirty = true;
        }

        internal void CaptureBoneEdit(BlenderRigBone bone, Matrix4x4 originalPose, Matrix4x4 originalInput)
        {
            if (!bone) return;
            Matrix4x4 basis = originalInput * originalPose.inverse * Pose(bone.transform);
            BlenderRigPose.Decompose(basis, out bone.inputPosition, out bone.inputRotation, out bone.inputScale);
            RememberSolved(bone);
            dirty = true;
        }

        internal void SetBoneInput(BlenderRigBone bone, Vector3 position, Quaternion rotation, Vector3 scale)
        {
            if (!bone) return;
            bone.inputPosition = position; bone.inputRotation = BlenderRigPose.Normalize(rotation); bone.inputScale = scale;
            Matrix4x4 local = Matrix4x4.TRS(bone.restLocalPosition, bone.restLocalRotation, bone.restLocalScale) * Input(bone);
            BlenderRigPose.Decompose(local, out Vector3 localPosition, out Quaternion localRotation, out Vector3 localScale);
            bone.transform.localPosition = localPosition; bone.transform.localRotation = localRotation; bone.transform.localScale = localScale;
            RememberSolved(bone);
            dirty = true;
        }

        private void OnDisable()
        {
            definition = null; bones = null; states.Clear();
            initialized = false; failed = false; error = null;
        }
    }

    internal static class BlenderRigPose
    {
        private static readonly int[] Axes = { 0, 2, 1, 3 };

        // Convert a right-handed Blender matrix into Unity's axes, or vice versa.
        internal static Matrix4x4 Swap(Matrix4x4 input)
        {
            var result = new Matrix4x4();
            for (int row = 0; row < 4; row++)
                for (int column = 0; column < 4; column++) result[row, column] = input[Axes[row], Axes[column]];
            return result;
        }

        internal static Matrix4x4 Matrix(float[] values)
        {
            if (values == null || values.Length != 16) throw new InvalidDataException("Invalid Blender bone matrix.");
            var result = new Matrix4x4();
            for (int row = 0; row < 4; row++)
                for (int column = 0; column < 4; column++) result[row, column] = values[row * 4 + column];
            return result;
        }

        internal static Matrix4x4 RestLocal(BlenderRigDefinition rig, int index)
        {
            BlenderRigDefinition.Bone bone = rig.Bones[index];
            Matrix4x4 rest = Matrix(bone.Rest);
            if (bone.Parent >= 0) rest = Matrix(rig.Bones[bone.Parent].Rest).inverse * rest;
            return Swap(rest);
        }

        internal static void Decompose(Matrix4x4 matrix, out Vector3 position, out Quaternion rotation, out Vector3 scale)
        {
            position = Position(matrix);
            Vector3 x = Column(matrix, 0), y = Column(matrix, 1), z = Column(matrix, 2);
            scale = new Vector3(x.magnitude, y.magnitude, z.magnitude);
            if (scale.x < 0.000001f || scale.y < 0.000001f || scale.z < 0.000001f)
                throw new InvalidDataException("A Blender bone has a zero scale.");
            x /= scale.x; y /= scale.y; z /= scale.z;
            if (Vector3.Dot(Vector3.Cross(x, y), z) < 0f) { x = -x; scale.x = -scale.x; }
            if (Mathf.Abs(Vector3.Dot(x, y)) > 0.001f || Mathf.Abs(Vector3.Dot(x, z)) > 0.001f || Mathf.Abs(Vector3.Dot(y, z)) > 0.001f)
                throw new InvalidDataException("A Blender bone has a shear transform that Unity cannot represent.");
            rotation = Normalize(Quaternion.LookRotation(z, y));
        }

        internal static Quaternion Normalize(Quaternion value)
        {
            float magnitude = Mathf.Sqrt(value.x * value.x + value.y * value.y + value.z * value.z + value.w * value.w);
            if (magnitude < 0.000001f) throw new InvalidDataException("A Blender bone has an invalid rotation.");
            return new Quaternion(value.x / magnitude, value.y / magnitude, value.z / magnitude, value.w / magnitude);
        }

        internal static void Evaluate(BlenderRigDefinition rig, BlenderRigBone[] bones)
        {
            if (bones == null || bones.Length != rig.Bones.Length) throw new InvalidDataException("The Blender bone hierarchy changed.");
            foreach (int index in rig.Order)
            {
                BlenderRigDefinition.Bone data = rig.Bones[index];
                BlenderRigBone marker = bones[index];
                if (!marker) throw new InvalidDataException("A Blender bone was destroyed: " + data.Name);
                Matrix4x4 local = RestLocal(rig, index) * Matrix4x4.TRS(marker.inputPosition, Normalize(marker.inputRotation), marker.inputScale);
                Decompose(local, out Vector3 position, out Quaternion localRotation, out Vector3 localScale);
                marker.transform.localPosition = position;
                marker.transform.localRotation = localRotation;
                marker.transform.localScale = localScale;
            }
            foreach (BlenderRigDefinition.Tree tree in rig.Trees) SolveTree(rig, bones, tree);
        }

        private static void SolveTree(BlenderRigDefinition rig, BlenderRigBone[] bones, BlenderRigDefinition.Tree tree)
        {
            Matrix4x4[] world = WorldMatrices(rig, bones);
            var segmentIndices = new Dictionary<int, int>();
            var segments = new List<BlenderNativeIK.Segment>();
            for (int i = 0; i < tree.Bones.Count; i++) segmentIndices.Add(tree.Bones[i], i);
            foreach (int index in tree.Bones)
            {
                BlenderRigDefinition.Bone data = rig.Bones[index];
                int parentIndex = -1;
                bool hasTreeParent = data.Parent >= 0 && segmentIndices.TryGetValue(data.Parent, out parentIndex);
                Matrix4x4 boneWorld = world[index];
                Matrix4x4 parentWorld = data.Parent < 0 ? Matrix4x4.identity : world[data.Parent];
                Vector3 start = Vector3.zero;
                if (hasTreeParent)
                {
                    Vector3 parentTail = parentWorld.MultiplyPoint3x4(new Vector3(0f, rig.Bones[data.Parent].Length, 0f));
                    start = Rotation(parentWorld).inverse.MultiplyVector(Position(boneWorld) - parentTail);
                }
                Matrix4x4 boneRotation = Rotation(boneWorld), parentRotation = Rotation(parentWorld);
                Matrix4x4 rest = Matrix(data.Rest);
                if (data.Parent >= 0) rest = Matrix(rig.Bones[data.Parent].Rest).inverse * rest;
                rest = Rotation(rest);
                Matrix4x4 basis = rest.inverse * parentRotation.inverse * boneRotation;
                segments.Add(new BlenderNativeIK.Segment {
                    Parent = hasTreeParent ? parentIndex : -1, Flags = data.Flags,
                    Start = Vector(start), Rest = Matrix3(rest), Basis = Matrix3(basis),
                    Length = data.Length * Column(boneWorld, 1).magnitude,
                    Stiffness = data.Stiffness, Min = data.Min, Max = data.Max, LimitMask = data.LimitMask
                });
            }
            int rootIndex = tree.Root;
            int rootParent = rig.Bones[rootIndex].Parent;
            Matrix4x4 rootFrame = rootParent < 0 ? Matrix4x4.identity : Rotation(world[rootParent]);
            Vector3 rootPosition = Position(world[rootIndex]);
            rootFrame[0, 3] = rootPosition.x; rootFrame[1, 3] = rootPosition.y; rootFrame[2, 3] = rootPosition.z;
            Matrix4x4 inverse = rootFrame.inverse;
            var goals = new List<BlenderNativeIK.Goal>();
            foreach (BlenderRigDefinition.Constraint goal in tree.Goals)
            {
                Matrix4x4 target = inverse * world[goal.Target];
                goals.Add(new BlenderNativeIK.Goal {
                    Tip = segmentIndices[goal.Tip], Position = goal.Location ? Vector(Position(target)) : null,
                    Orientation = goal.Rotation ? Matrix3(Rotation(target)) : null,
                    Pole = goal.Pole < 0 ? null : Vector(inverse.MultiplyPoint3x4(Position(world[goal.Pole]))),
                    Weight = goal.Weight, OrientationWeight = goal.OrientationWeight, PoleAngle = goal.PoleAngle
                });
            }
            float[][] changes = BlenderNativeIK.Solve(segments, goals, tree.Iterations);
            for (int i = 0; i < tree.Bones.Count; i++)
            {
                Matrix4x4 change = Matrix3FromColumns(changes[i]);
                Decompose(Swap(change), out _, out Quaternion rotation, out _);
                Transform target = bones[tree.Bones[i]].transform;
                target.localRotation = Normalize(target.localRotation * rotation);
            }
        }

        private static Matrix4x4[] WorldMatrices(BlenderRigDefinition rig, BlenderRigBone[] bones)
        {
            var world = new Matrix4x4[bones.Length];
            foreach (int index in rig.Order)
            {
                Transform target = bones[index].transform;
                Matrix4x4 local = Matrix4x4.TRS(target.localPosition, target.localRotation, target.localScale);
                int parent = rig.Bones[index].Parent;
                world[index] = parent < 0 ? local : world[parent] * local;
            }
            for (int i = 0; i < world.Length; i++) world[i] = Swap(world[i]);
            return world;
        }

        private static Matrix4x4 Rotation(Matrix4x4 matrix)
        {
            var result = Matrix4x4.identity;
            for (int column = 0; column < 3; column++)
            {
                Vector3 axis = Column(matrix, column);
                float length = axis.magnitude;
                if (length < 0.000001f) throw new InvalidDataException("An IK bone has a zero scale.");
                result[0, column] = axis.x / length; result[1, column] = axis.y / length; result[2, column] = axis.z / length;
            }
            return result;
        }

        private static float[] Matrix3(Matrix4x4 matrix)
        {
            var result = new float[9];
            for (int column = 0; column < 3; column++) for (int row = 0; row < 3; row++) result[column * 3 + row] = matrix[row, column];
            return result;
        }

        private static Matrix4x4 Matrix3FromColumns(float[] values)
        {
            var result = Matrix4x4.identity;
            for (int column = 0; column < 3; column++) for (int row = 0; row < 3; row++) result[row, column] = values[column * 3 + row];
            return result;
        }

        private static Vector3 Column(Matrix4x4 matrix, int column) => new Vector3(matrix[0, column], matrix[1, column], matrix[2, column]);
        private static Vector3 Position(Matrix4x4 matrix) => Column(matrix, 3);
        private static float[] Vector(Vector3 value) => new[] { value.x, value.y, value.z };

        internal static GameObject Create(BlenderRigDefinition rig, string relativeFile, string armature, Transform holder)
        {
            var root = new GameObject(armature);
            root.transform.SetParent(holder, false);
            Decompose(Swap(Matrix(rig.ObjectMatrix)), out Vector3 objectPosition, out Quaternion objectRotation, out Vector3 objectScale);
            root.transform.localPosition = objectPosition; root.transform.localRotation = objectRotation; root.transform.localScale = objectScale;
            var link = root.AddComponent<BlenderRigLink>();
            link.file = relativeFile; link.objectName = armature; link.rigData = rig.Data; link.sourceTicks = rig.SourceTicks;
            var made = new BlenderRigBone[rig.Bones.Length];
            foreach (int index in rig.Order)
            {
                BlenderRigDefinition.Bone item = rig.Bones[index];
                var obj = new GameObject(item.Name);
                obj.transform.SetParent(item.Parent < 0 ? root.transform : made[item.Parent].transform, false);
                BlenderRigBone marker = obj.AddComponent<BlenderRigBone>();
                marker.boneName = item.Name; marker.length = item.Length;
                Matrix4x4 rest = RestLocal(rig, index);
                Decompose(rest, out marker.restLocalPosition, out marker.restLocalRotation, out marker.restLocalScale);
                Matrix4x4 basis = Swap(Matrix(item.Basis));
                Decompose(basis, out marker.inputPosition, out marker.inputRotation, out marker.inputScale);
                Decompose(rest * basis, out Vector3 position, out Quaternion rotation, out Vector3 scale);
                obj.transform.localPosition = position; obj.transform.localRotation = rotation; obj.transform.localScale = scale;
                made[index] = marker;
            }
            return root;
        }
    }
}
#endif
