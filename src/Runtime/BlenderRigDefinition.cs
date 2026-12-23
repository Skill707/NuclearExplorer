#if MONO
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace UnityExplorer.Runtime
{
    /// <summary>Data extracted from a .blend; it is also saved inside the aircraft prefab.</summary>
    internal sealed class BlenderRigDefinition
    {
        internal sealed class RotationLimit { internal bool[] Enabled; internal float[] Min, Max; }
        internal sealed class Constraint
        {
            internal int Tip, Target, Pole, Chain, Iterations;
            internal bool Tail, Location, Rotation;
            internal float Weight, OrientationWeight, PoleAngle;
        }
        internal sealed class Bone
        {
            internal string Name, ParentName;
            internal int Parent, Flags, LimitMask;
            internal float Length, Stretch;
            internal float[] Rest, Basis, Min, Max, Stiffness;
            internal readonly List<RotationLimit> RotationLimits = new();
            internal readonly List<Constraint> Constraints = new();
        }
        internal sealed class Tree
        {
            internal int Root, Iterations;
            internal readonly List<int> Bones = new();
            internal readonly List<Constraint> Goals = new();
        }

        internal string Data, Name;
        internal float[] ObjectMatrix;
        internal Bone[] Bones;
        internal int[] Order;
        internal List<Tree> Trees;

        internal static BlenderRigDefinition Read(string data)
        {
            XElement root = XElement.Parse(data);
            if (root.Name != "rig") throw new InvalidDataException("Invalid Blender armature data.");
            var result = new BlenderRigDefinition {
                Data = data, Name = Decode((string)root.Attribute("name")), ObjectMatrix = Numbers((string)root.Attribute("object_matrix"), 16)
            };
            XElement[] elements = root.Elements("bone").ToArray();
            result.Bones = new Bone[elements.Length];
            var indices = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < elements.Length; i++)
            {
                XElement node = elements[i];
                string parent = (string)node.Attribute("parent");
                float[] locks = Numbers((string)node.Attribute("ik_lock"), 3);
                float[] limits = Numbers((string)node.Attribute("ik_limit"), 3);
                var bone = new Bone {
                    Name = Decode((string)node.Attribute("name")), ParentName = string.IsNullOrEmpty(parent) ? null : Decode(parent),
                    Length = Number((string)node.Attribute("length")), Stretch = Number((string)node.Attribute("ik_stretch")),
                    Rest = Numbers((string)node.Attribute("rest"), 16), Basis = Numbers((string)node.Attribute("basis"), 16),
                    Min = Numbers((string)node.Attribute("ik_min"), 3), Max = Numbers((string)node.Attribute("ik_max"), 3),
                    Stiffness = Numbers((string)node.Attribute("ik_stiffness"), 3)
                };
                if (string.IsNullOrEmpty(bone.Name) || bone.Length <= 0f || indices.ContainsKey(bone.Name))
                    throw new InvalidDataException("Invalid or duplicate Blender bone: " + bone.Name);
                for (int axis = 0; axis < 3; axis++)
                {
                    if (locks[axis] == 0f) bone.Flags |= 1 << axis;
                    if (limits[axis] != 0f) bone.LimitMask |= 1 << axis;
                }
                foreach (XElement limit in node.Elements("limit_rotation"))
                {
                    float[] enabled = Numbers((string)limit.Attribute("enabled"), 3);
                    bone.RotationLimits.Add(new RotationLimit { Enabled = enabled.Select(value => value != 0f).ToArray(),
                        Min = Numbers((string)limit.Attribute("minimum"), 3), Max = Numbers((string)limit.Attribute("maximum"), 3) });
                }
                indices.Add(bone.Name, i);
                result.Bones[i] = bone;
            }
            if (!indices.ContainsKey("Control")) throw new InvalidDataException("The armature has no Control bone.");
            for (int i = 0; i < elements.Length; i++)
            {
                Bone bone = result.Bones[i];
                bone.Parent = bone.ParentName == null ? -1 : Index(indices, bone.ParentName);
                foreach (XElement node in elements[i].Elements("ik"))
                {
                    string pole = (string)node.Attribute("pole");
                    bone.Constraints.Add(new Constraint {
                        Tip = i, Target = Index(indices, Decode((string)node.Attribute("target"))),
                        Pole = string.IsNullOrEmpty(pole) ? -1 : Index(indices, Decode(pole)),
                        Chain = (int)node.Attribute("chain"), Iterations = (int)node.Attribute("iterations"),
                        Tail = (string)node.Attribute("tail") == "1", Location = (string)node.Attribute("location") == "1",
                        Rotation = (string)node.Attribute("rotation") == "1", Weight = Number((string)node.Attribute("weight")),
                        OrientationWeight = Number((string)node.Attribute("orientation_weight")), PoleAngle = Number((string)node.Attribute("pole_angle"))
                    });
                }
            }
            result.Order = SortBones(result.Bones);
            result.Trees = BuildTrees(result.Bones);
            return result;
        }

        private static int[] SortBones(Bone[] bones)
        {
            var order = new List<int>(); var visiting = new HashSet<int>(); var visited = new HashSet<int>();
            void Visit(int index)
            {
                if (visited.Contains(index)) return;
                if (!visiting.Add(index)) throw new InvalidDataException("Cyclic Blender bone hierarchy.");
                if (bones[index].Parent >= 0) Visit(bones[index].Parent);
                visiting.Remove(index); visited.Add(index); order.Add(index);
            }
            for (int i = 0; i < bones.Length; i++) Visit(i);
            return order.ToArray();
        }

        private static List<Tree> BuildTrees(Bone[] bones)
        {
            var trees = new List<Tree>();
            foreach (Bone bone in bones)
                foreach (Constraint goal in bone.Constraints)
                {
                    int tip = !goal.Tail && bones[goal.Tip].Parent >= 0 ? bones[goal.Tip].Parent : goal.Tip;
                    goal.Tip = tip;
                    var chain = new List<int>();
                    for (int current = tip; current >= 0 && (goal.Chain == 0 || chain.Count < goal.Chain); current = bones[current].Parent)
                    {
                        chain.Add(current);
                        if (chain.Count > 255) throw new InvalidDataException("The IK chain is too long.");
                    }
                    chain.Reverse();
                    if (chain.Count == 0) throw new InvalidDataException("The IK chain is empty.");
                    Tree tree = trees.FirstOrDefault(item => item.Root == chain[0] && !item.Goals.Any(old => chain.Contains(old.Tip)));
                    if (tree == null) { tree = new Tree { Root = chain[0] }; trees.Add(tree); }
                    tree.Iterations = Math.Max(tree.Iterations, goal.Iterations);
                    foreach (int index in chain)
                    {
                        if (bones[index].Stretch > 0f) throw new InvalidDataException("IK stretch is not supported: " + bones[index].Name);
                        if (!tree.Bones.Contains(index)) tree.Bones.Add(index);
                    }
                    tree.Goals.Add(goal);
                }
            var sorted = new List<Tree>();
            var pending = new List<Tree>(trees);
            while (pending.Count > 0)
            {
                Tree next = pending.FirstOrDefault(candidate => !pending.Any(other => other != candidate &&
                    candidate.Goals.Any(goal => IsUnderTree(goal.Target, other, bones) ||
                        (goal.Pole >= 0 && IsUnderTree(goal.Pole, other, bones)))));
                if (next == null) throw new InvalidDataException("The Blender IK targets form a dependency cycle.");
                pending.Remove(next); sorted.Add(next);
            }
            return sorted;
        }

        private static bool IsUnderTree(int bone, Tree tree, Bone[] bones)
        {
            for (int index = bone; index >= 0; index = bones[index].Parent) if (tree.Bones.Contains(index)) return true;
            return false;
        }

        private static int Index(Dictionary<string, int> indices, string name)
            => indices.TryGetValue(name, out int index) ? index : throw new InvalidDataException("Missing Blender bone: " + name);
        private static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value ?? ""));
        private static float Number(string value)
        {
            float result = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (float.IsNaN(result) || float.IsInfinity(result)) throw new InvalidDataException("Non-finite Blender armature value.");
            return result;
        }
        private static float[] Numbers(string value, int count)
        {
            float[] values = (value ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(Number).ToArray();
            if (values.Length != count) throw new InvalidDataException("Invalid Blender armature matrix or vector.");
            return values;
        }
    }
}
#endif
