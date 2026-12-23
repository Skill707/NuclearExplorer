#if MONO
namespace UnityExplorer.Runtime
{
    /// <summary>A saved bone marker. The Control input is stored independently of the solved pose.</summary>
    public sealed class BlenderRigBone : MonoBehaviour
    {
        public string boneName;
        public float length;
        public bool isControl;
        public Quaternion restLocalRotation = Quaternion.identity;
        public Quaternion inputRotation = Quaternion.identity;
    }

    /// <summary>Evaluates an imported Blender armature in the game without a Blender process.</summary>
    public sealed class BlenderRigLink : MonoBehaviour
    {
        public string file;
        public string objectName;
        public string rigData;

        private BlenderRigDefinition definition;
        private BlenderRigBone[] bones;
        private BlenderRigBone control;
        private Quaternion observedControl;
        private bool hasObservedControl, dirty, initialized, failed;
        private string error;

        internal string Error => error;

        private void Update()
        {
            if (failed || string.IsNullOrEmpty(rigData)) return;
            try
            {
                if (!initialized) Initialize();
                CaptureExternalControl();
                if (!dirty) return;
                BlenderRigPose.Evaluate(definition, bones);
                observedControl = control.transform.localRotation;
                hasObservedControl = true;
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
            var found = new Dictionary<string, BlenderRigBone>(StringComparer.Ordinal);
            foreach (BlenderRigBone bone in GetComponentsInChildren<BlenderRigBone>(true))
            {
                if (!bone || bone.GetComponentInParent<BlenderRigLink>() != this) continue;
                if (string.IsNullOrEmpty(bone.boneName) || found.ContainsKey(bone.boneName))
                    throw new InvalidDataException("The saved armature contains duplicate or unnamed bones.");
                found.Add(bone.boneName, bone);
            }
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
                if (bone.isControl) control = bone;
            }
            if (!control || control.boneName != "Control") throw new InvalidDataException("The armature Control bone is unavailable.");
            int controlIndex = Array.IndexOf(bones, control);
            Matrix4x4 rest = BlenderRigPose.RestLocal(definition, controlIndex);
            BlenderRigPose.Decompose(rest, out _, out Quaternion restRotation, out _);
            control.restLocalRotation = restRotation;
            observedControl = control.transform.localRotation;
            hasObservedControl = true;
            dirty = true; initialized = true;
        }

        private void CaptureExternalControl()
        {
            if (!control) return;
            Quaternion current = BlenderRigPose.Normalize(control.transform.localRotation);
            if (hasObservedControl && Mathf.Abs(Quaternion.Dot(current, observedControl)) > 0.9999999f) return;
            CaptureControlEdit(control);
        }

        internal void CaptureControlEdit(BlenderRigBone bone)
        {
            if (!bone || !bone.isControl) return;
            bone.inputRotation = BlenderRigPose.Normalize(Quaternion.Inverse(bone.restLocalRotation) * bone.transform.localRotation);
            if (bone == control) { observedControl = bone.transform.localRotation; hasObservedControl = true; }
            dirty = true;
        }

        internal void SetControlInput(BlenderRigBone bone, Quaternion value)
        {
            if (!bone || !bone.isControl) return;
            bone.inputRotation = BlenderRigPose.Normalize(value);
            bone.transform.localRotation = bone.restLocalRotation * bone.inputRotation;
            if (bone == control) { observedControl = bone.transform.localRotation; hasObservedControl = true; }
            dirty = true;
        }

        private void OnDisable()
        {
            definition = null; bones = null; control = null;
            initialized = false; hasObservedControl = false; failed = false; error = null;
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

        private static Quaternion FromBlender(Quaternion value) => Normalize(new Quaternion(-value.x, -value.z, -value.y, value.w));
        private static Quaternion ToBlender(Quaternion value) => Normalize(new Quaternion(-value.x, -value.z, -value.y, value.w));

        private static Quaternion EulerXYZ(float x, float y, float z)
        {
            double cx = Math.Cos(x * 0.5), sx = Math.Sin(x * 0.5), cy = Math.Cos(y * 0.5), sy = Math.Sin(y * 0.5),
                cz = Math.Cos(z * 0.5), sz = Math.Sin(z * 0.5);
            return Normalize(new Quaternion((float)(sx * cy * cz - cx * sy * sz), (float)(cx * sy * cz + sx * cy * sz),
                (float)(cx * cy * sz - sx * sy * cz), (float)(cx * cy * cz + sx * sy * sz)));
        }

        private static Quaternion ApplyLimits(Quaternion unity, IList<BlenderRigDefinition.RotationLimit> limits)
        {
            if (limits.Count == 0) return unity;
            Quaternion q = ToBlender(unity);
            double x = Math.Atan2(2.0 * (q.w * q.x + q.y * q.z), 1.0 - 2.0 * (q.x * q.x + q.y * q.y));
            double y = Math.Asin(Math.Max(-1.0, Math.Min(1.0, 2.0 * (q.w * q.y - q.z * q.x))));
            double z = Math.Atan2(2.0 * (q.w * q.z + q.x * q.y), 1.0 - 2.0 * (q.y * q.y + q.z * q.z));
            var angles = new[] { x, y, z };
            foreach (BlenderRigDefinition.RotationLimit limit in limits)
                for (int axis = 0; axis < 3; axis++)
                    if (limit.Enabled[axis]) angles[axis] = Math.Max(limit.Min[axis], Math.Min(limit.Max[axis], angles[axis]));
            return FromBlender(EulerXYZ((float)angles[0], (float)angles[1], (float)angles[2]));
        }

        internal static void Evaluate(BlenderRigDefinition rig, BlenderRigBone[] bones)
        {
            if (bones == null || bones.Length != rig.Bones.Length) throw new InvalidDataException("The Blender bone hierarchy changed.");
            foreach (int index in rig.Order)
            {
                BlenderRigDefinition.Bone data = rig.Bones[index];
                BlenderRigBone marker = bones[index];
                if (!marker) throw new InvalidDataException("A Blender bone was destroyed: " + data.Name);
                Matrix4x4 basis = Swap(Matrix(data.Basis));
                Decompose(basis, out Vector3 translation, out Quaternion rotation, out Vector3 scale);
                if (marker.isControl) rotation = Normalize(marker.inputRotation);
                rotation = ApplyLimits(rotation, data.RotationLimits);
                Matrix4x4 local = RestLocal(rig, index) * Matrix4x4.TRS(translation, rotation, scale);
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
            link.file = relativeFile; link.objectName = armature; link.rigData = rig.Data;
            var made = new BlenderRigBone[rig.Bones.Length];
            foreach (int index in rig.Order)
            {
                BlenderRigDefinition.Bone item = rig.Bones[index];
                var obj = new GameObject(item.Name);
                obj.transform.SetParent(item.Parent < 0 ? root.transform : made[item.Parent].transform, false);
                BlenderRigBone marker = obj.AddComponent<BlenderRigBone>();
                marker.boneName = item.Name; marker.length = item.Length; marker.isControl = item.Name == "Control";
                Matrix4x4 rest = RestLocal(rig, index);
                Decompose(rest, out _, out Quaternion restRotation, out _);
                marker.restLocalRotation = restRotation;
                Matrix4x4 basis = Swap(Matrix(item.Basis));
                Decompose(basis, out _, out Quaternion input, out _);
                if (marker.isControl) marker.inputRotation = input;
                Decompose(rest * basis, out Vector3 position, out Quaternion rotation, out Vector3 scale);
                obj.transform.localPosition = position; obj.transform.localRotation = rotation; obj.transform.localScale = scale;
                made[index] = marker;
            }
            return root;
        }
    }
}
#endif
