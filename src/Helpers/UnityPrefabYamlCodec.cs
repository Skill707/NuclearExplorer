using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace UnityExplorer.Helpers
{
    /// <summary>Writes an editable Unity prefab hierarchy and its data-only component records.</summary>
    internal static class UnityPrefabYamlCodec
    {
        private sealed class Node
        {
            internal long GameObjectId;
            internal long TransformId;
            internal long MetadataId;
            internal Node Parent;
            internal readonly List<Node> Children = new();
            internal XElement Data;
            internal bool Rect;
        }

        private sealed class Document
        {
            internal int ClassId;
            internal long FileId;
            internal string[] Lines;
        }

        private static readonly Regex Header = new Regex(@"^--- !u!(\d+) &(-?\d+)(?:\s+stripped)?\s*$", RegexOptions.Compiled);

        internal static string WritePrefab(XElement prefab)
        {
            if (prefab == null) throw new ArgumentNullException(nameof(prefab));
            string field = Required(prefab, "field");
            bool present = bool.Parse(Required(prefab, "present"));
            XElement rootData = prefab.Element("node");
            if (present && rootData == null) throw new InvalidDataException("Missing prefab root: " + field);
            if (!present) rootData = EmptyNode(field);

            long nextId = 100000;
            Node root = BuildNodes(rootData, null, ref nextId);
            var output = new StringBuilder("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n");
            WriteNode(output, root, field, present);
            return output.ToString();
        }

        private static Node BuildNodes(XElement data, Node parent, ref long nextId)
        {
            string id = Required(data, "id");
            XElement transform = data.Elements("component").FirstOrDefault(c =>
            {
                string type = (string)c.Attribute("type") ?? string.Empty;
                return type.StartsWith("UnityEngine.Transform,", StringComparison.Ordinal) ||
                    type.StartsWith("UnityEngine.RectTransform,", StringComparison.Ordinal);
            });
            if (transform == null) throw new InvalidDataException("Missing Transform in " + id);
            var node = new Node { GameObjectId = nextId++, TransformId = nextId++, MetadataId = nextId++,
                Parent = parent, Data = data, Rect = ((string)transform.Attribute("type")).StartsWith("UnityEngine.RectTransform,", StringComparison.Ordinal) };
            foreach (XElement child in data.Elements("node")) node.Children.Add(BuildNodes(child, node, ref nextId));
            return node;
        }

        private static void WriteNode(StringBuilder output, Node node, string field, bool present)
        {
            XElement data = node.Data;
            output.Append("--- !u!1 &").Append(node.GameObjectId).Append("\nGameObject:\n");
            WriteObjectHeader(output);
            output.Append("  serializedVersion: 6\n  m_Component:\n  - component: {fileID: ").Append(node.TransformId)
                .Append("}\n  - component: {fileID: ").Append(node.MetadataId).Append("}\n");
            output.Append("  m_Layer: ").Append(Required(data, "layer")).Append("\n  m_Name: ").Append(UnityYamlDataCodec.Quote(Required(data, "name")));
            output.Append("\n  m_TagString: ").Append(UnityYamlDataCodec.Quote(Required(data, "tag")));
            output.Append("\n  m_Icon: {fileID: 0}\n  m_NavMeshLayer: 0\n  m_StaticEditorFlags: 0\n  m_IsActive: ")
                .Append(bool.Parse(Required(data, "active")) ? "1\n" : "0\n");

            output.Append("--- !u!").Append(node.Rect ? "224" : "4").Append(" &").Append(node.TransformId)
                .Append(node.Rect ? "\nRectTransform:\n" : "\nTransform:\n");
            WriteObjectHeader(output);
            output.Append("  m_GameObject: {fileID: ").Append(node.GameObjectId).Append("}\n");
            if (!node.Rect) output.Append("  serializedVersion: 2\n");
            Quaternion rotation = ReadValue<Quaternion>(data, "localRotation");
            Vector3 position = ReadValue<Vector3>(data, "localPosition");
            Vector3 scale = ReadValue<Vector3>(data, "localScale");
            WriteQuaternion(output, "m_LocalRotation", rotation);
            WriteVector3(output, "m_LocalPosition", position);
            WriteVector3(output, "m_LocalScale", scale);
            output.Append("  m_ConstrainProportionsScale: 0\n  m_Children:");
            if (node.Children.Count == 0) output.Append(" []\n");
            else
            {
                output.Append('\n');
                foreach (Node child in node.Children) output.Append("  - {fileID: ").Append(child.TransformId).Append("}\n");
            }
            output.Append("  m_Father: {fileID: ").Append(node.Parent == null ? 0 : node.Parent.TransformId).Append("}\n");
            output.Append("  m_LocalEulerAnglesHint: {x: 0, y: 0, z: 0}\n");
            if (node.Rect)
            {
                WriteVector2(output, "m_AnchorMin", ReadValue<Vector2>(data, "anchorMin"));
                WriteVector2(output, "m_AnchorMax", ReadValue<Vector2>(data, "anchorMax"));
                Vector3 anchored = ReadValue<Vector3>(data, "anchoredPosition3D");
                WriteVector2(output, "m_AnchoredPosition", new Vector2(anchored.x, anchored.y));
                WriteVector2(output, "m_SizeDelta", ReadValue<Vector2>(data, "sizeDelta"));
                WriteVector2(output, "m_Pivot", ReadValue<Vector2>(data, "pivot"));
            }

            output.Append("--- !u!114 &").Append(node.MetadataId).Append("\nMonoBehaviour:\n");
            WriteObjectHeader(output);
            output.Append("  m_GameObject: {fileID: ").Append(node.GameObjectId).Append("}\n  m_Enabled: 1\n  m_EditorHideFlags: 0\n");
            output.Append("  m_Script: {fileID: 11500000, guid: ").Append(UnityYamlDataCodec.PrefabNodeScriptGuid).Append(", type: 3}\n");
            output.Append("  m_Name: \n  m_EditorClassIdentifier: \n  formatVersion: 1\n  prefabField: ").Append(UnityYamlDataCodec.Quote(field));
            output.Append("\n  nodeId: ").Append(UnityYamlDataCodec.Quote(Required(data, "id")));
            output.Append("\n  origin: ").Append(UnityYamlDataCodec.Quote((string)data.Attribute("origin") ?? string.Empty));
            output.Append("\n  present: ").Append(present ? "1\n" : "0\n");
            // Each component's original type and serialized fields stay in the editable proxy.
            var shallow = new XElement("node", data.Attributes(), data.Elements().Where(e => e.Name.LocalName != "node"));
            UnityYamlDataCodec.WriteRecords(output, UnityYamlDataCodec.Flatten(shallow), "  ");
            foreach (Node child in node.Children) WriteNode(output, child, field, present);
        }

        internal static XElement ReadPrefab(string yaml, string expectedField)
        {
            List<Document> documents = SplitDocuments(yaml);
            var objects = new Dictionary<long, Document>();
            var transforms = new Dictionary<long, Document>();
            var proxyByObject = new Dictionary<long, Document>();
            var transformByObject = new Dictionary<long, long>();
            foreach (Document document in documents)
            {
                if (document.ClassId == 1) objects.Add(document.FileId, document);
                else if (document.ClassId == 4 || document.ClassId == 224)
                {
                    transforms.Add(document.FileId, document);
                    transformByObject.Add(ReadReference(document, "m_GameObject"), document.FileId);
                }
                else if (document.ClassId == 114 && FieldLine(document, "m_Script")?.IndexOf(
                    "guid: " + UnityYamlDataCodec.PrefabNodeScriptGuid, StringComparison.OrdinalIgnoreCase) >= 0)
                    proxyByObject.Add(ReadReference(document, "m_GameObject"), document);
                else
                    throw new InvalidDataException("Unsupported component or nested prefab in " + expectedField + " (Unity class " + document.ClassId + "). Its data was not discarded.");
            }
            if (objects.Count == 0 || objects.Count != transforms.Count || objects.Count != proxyByObject.Count)
                throw new InvalidDataException("Each prefab object must have a Transform and a NuclearPrefabNode component.");

            var parents = new Dictionary<long, long>();
            var children = new Dictionary<long, List<long>>();
            foreach (var pair in transforms)
            {
                long parent = ReadReference(pair.Value, "m_Father");
                parents.Add(pair.Key, parent);
                children.Add(pair.Key, ReadChildren(pair.Value));
            }
            var roots = parents.Where(p => p.Value == 0).Select(p => p.Key).ToList();
            if (roots.Count != 1) throw new InvalidDataException("Prefab must have exactly one root.");

            var seen = new HashSet<long>();
            bool? present = null;
            XElement root = ReadNode(roots[0], expectedField, objects, transforms, transformByObject, proxyByObject,
                parents, children, seen, ref present);
            if (seen.Count != transforms.Count) throw new InvalidDataException("Prefab contains unreachable or cyclic objects.");
            var result = new XElement("prefab", new XAttribute("field", expectedField),
                new XAttribute("present", present == true ? "true" : "false"));
            if (present == true) result.Add(root);
            return result;
        }

        private static XElement ReadNode(long transformId, string expectedField, Dictionary<long, Document> objects,
            Dictionary<long, Document> transforms, Dictionary<long, long> transformByObject, Dictionary<long, Document> proxyByObject,
            Dictionary<long, long> parents, Dictionary<long, List<long>> children, HashSet<long> seen, ref bool? present)
        {
            if (!seen.Add(transformId) || !transforms.TryGetValue(transformId, out Document transform))
                throw new InvalidDataException("Invalid prefab transform hierarchy.");
            long objectId = ReadReference(transform, "m_GameObject");
            if (!objects.TryGetValue(objectId, out Document obj) || !proxyByObject.TryGetValue(objectId, out Document proxy) ||
                !transformByObject.TryGetValue(objectId, out long associated) || associated != transformId)
                throw new InvalidDataException("Prefab object is missing its data component.");
            if (ReadScalar(proxy, "formatVersion") != "1" || ReadScalar(proxy, "prefabField") != expectedField)
                throw new InvalidDataException("Prefab data component belongs to a different aircraft field.");
            bool nodePresent = ReadBool(ReadScalar(proxy, "present"));
            if (present == null) present = nodePresent;
            else if (present != nodePresent) throw new InvalidDataException("Prefab presence flags disagree.");
            int recordsLine = FindField(proxy, "records");
            if (recordsLine < 0) throw new InvalidDataException("Prefab data records are missing.");
            XElement node = UnityYamlDataCodec.Expand(UnityYamlDataCodec.ReadRecords(proxy.Lines, recordsLine, 2));
            if (node.Name.LocalName != "node" || Required(node, "id") != ReadScalar(proxy, "nodeId"))
                throw new InvalidDataException("Prefab node ID does not match its data.");

            node.SetAttributeValue("name", ReadScalar(obj, "m_Name"));
            node.SetAttributeValue("layer", int.Parse(ReadScalar(obj, "m_Layer"), CultureInfo.InvariantCulture));
            node.SetAttributeValue("tag", ReadScalar(obj, "m_TagString"));
            node.SetAttributeValue("active", ReadBool(ReadScalar(obj, "m_IsActive")) ? "true" : "false");
            Vector3 position = ReadVector3(transform, "m_LocalPosition");
            SetValue(node, "localPosition", position);
            SetValue(node, "localRotation", ReadQuaternion(transform, "m_LocalRotation"));
            SetValue(node, "localScale", ReadVector3(transform, "m_LocalScale"));
            if (transform.ClassId == 224)
            {
                SetValue(node, "anchorMin", ReadVector2(transform, "m_AnchorMin"));
                SetValue(node, "anchorMax", ReadVector2(transform, "m_AnchorMax"));
                SetValue(node, "pivot", ReadVector2(transform, "m_Pivot"));
                SetValue(node, "sizeDelta", ReadVector2(transform, "m_SizeDelta"));
                Vector2 anchored = ReadVector2(transform, "m_AnchoredPosition");
                SetValue(node, "anchoredPosition3D", new Vector3(anchored.x, anchored.y, position.z));
            }
            foreach (long child in children[transformId])
            {
                if (!parents.TryGetValue(child, out long parent) || parent != transformId)
                    throw new InvalidDataException("Prefab child and parent references disagree.");
                node.Add(ReadNode(child, expectedField, objects, transforms, transformByObject, proxyByObject, parents, children, seen, ref present));
            }
            return node;
        }

        private static List<Document> SplitDocuments(string yaml)
        {
            string[] lines = UnityYamlDataCodec.NormalizeLines(yaml ?? throw new ArgumentNullException(nameof(yaml)));
            var result = new List<Document>();
            int start = -1, classId = 0; long fileId = 0;
            for (int i = 0; i <= lines.Length; i++)
            {
                Match match = i == lines.Length ? null : Header.Match(lines[i]);
                if (i != lines.Length && !match.Success) continue;
                if (start >= 0) result.Add(new Document { ClassId = classId, FileId = fileId, Lines = lines.Skip(start).Take(i - start).ToArray() });
                if (i != lines.Length)
                {
                    classId = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    fileId = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    start = i + 1;
                }
            }
            return result;
        }

        private static List<long> ReadChildren(Document document)
        {
            int line = FindField(document, "m_Children");
            if (line < 0) throw new InvalidDataException("Prefab child list is missing.");
            var result = new List<long>();
            if (document.Lines[line].TrimEnd().EndsWith("[]", StringComparison.Ordinal)) return result;
            for (int i = line + 1; i < document.Lines.Length; i++)
            {
                string text = document.Lines[i];
                if (UnityYamlDataCodec.Indent(text) != 2 || !text.TrimStart().StartsWith("-", StringComparison.Ordinal)) break;
                result.Add(ParseReference(text));
            }
            return result;
        }

        private static string FieldLine(Document document, string name)
        {
            int index = FindField(document, name);
            return index < 0 ? null : document.Lines[index];
        }
        private static int FindField(Document document, string name)
        {
            for (int i = 0; i < document.Lines.Length; i++)
                if (document.Lines[i].StartsWith("  " + name + ":", StringComparison.Ordinal)) return i;
            return -1;
        }
        private static string ReadScalar(Document document, string name)
        {
            int index = FindField(document, name);
            if (index < 0) throw new InvalidDataException("Missing prefab field: " + name);
            return UnityYamlDataCodec.ScalarAfterColon(document.Lines, ref index);
        }
        private static long ReadReference(Document document, string name)
            => ParseReference(FieldLine(document, name) ?? throw new InvalidDataException("Missing prefab reference: " + name));
        private static long ParseReference(string line)
        {
            Match match = Regex.Match(line, @"\{\s*fileID\s*:\s*(-?\d+)\s*\}");
            if (!match.Success) throw new InvalidDataException("Invalid prefab reference: " + line);
            return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        private static bool ReadBool(string value) => value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        private static float ReadNumber(string text)
        {
            if (text == ".inf") return float.PositiveInfinity;
            if (text == "-.inf") return float.NegativeInfinity;
            if (text == ".nan") return float.NaN;
            return float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        private static Dictionary<string, float> ReadVector(Document document, string name)
        {
            string line = FieldLine(document, name) ?? throw new InvalidDataException("Missing prefab vector: " + name);
            int open = line.IndexOf('{'), close = line.LastIndexOf('}');
            if (open < 0 || close <= open) throw new InvalidDataException("Invalid prefab vector: " + name);
            var result = new Dictionary<string, float>();
            foreach (string part in line.Substring(open + 1, close - open - 1).Split(','))
            {
                string[] pair = part.Split(':');
                if (pair.Length != 2) throw new InvalidDataException("Invalid prefab vector: " + name);
                result.Add(pair[0].Trim(), ReadNumber(pair[1].Trim()));
            }
            return result;
        }
        private static Vector2 ReadVector2(Document document, string name) { var v = ReadVector(document, name); return new Vector2(v["x"], v["y"]); }
        private static Vector3 ReadVector3(Document document, string name) { var v = ReadVector(document, name); return new Vector3(v["x"], v["y"], v["z"]); }
        private static Quaternion ReadQuaternion(Document document, string name) { var v = ReadVector(document, name); return new Quaternion(v["x"], v["y"], v["z"], v["w"]); }
        private static string Number(float value) => float.IsPositiveInfinity(value) ? ".inf" : float.IsNegativeInfinity(value) ? "-.inf" : float.IsNaN(value) ? ".nan" : value.ToString("R", CultureInfo.InvariantCulture);
        private static void WriteVector2(StringBuilder output, string name, Vector2 v) => output.Append("  ").Append(name).Append(": {x: ").Append(Number(v.x)).Append(", y: ").Append(Number(v.y)).Append("}\n");
        private static void WriteVector3(StringBuilder output, string name, Vector3 v) => output.Append("  ").Append(name).Append(": {x: ").Append(Number(v.x)).Append(", y: ").Append(Number(v.y)).Append(", z: ").Append(Number(v.z)).Append("}\n");
        private static void WriteQuaternion(StringBuilder output, string name, Quaternion v) => output.Append("  ").Append(name).Append(": {x: ").Append(Number(v.x)).Append(", y: ").Append(Number(v.y)).Append(", z: ").Append(Number(v.z)).Append(", w: ").Append(Number(v.w)).Append("}\n");
        private static void WriteObjectHeader(StringBuilder output) => output.Append("  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n  m_PrefabAsset: {fileID: 0}\n");
        private static string Required(XElement value, string attr) => (string)value.Attribute(attr) ?? throw new InvalidDataException("Missing " + attr);
        private static T ReadValue<T>(XElement node, string name)
        {
            XElement property = node.Elements("property").FirstOrDefault(p => (string)p.Attribute("name") == name)
                ?? throw new InvalidDataException("Missing prefab property " + name);
            return (T)AircraftDataSerializer.ReadPrefabValue(property.Elements().First(), typeof(T), AircraftDataSerializer.CreatePrefabContext());
        }
        private static void SetValue(XElement node, string name, object value)
        {
            XElement property = node.Elements("property").FirstOrDefault(p => (string)p.Attribute("name") == name)
                ?? throw new InvalidDataException("Missing prefab property " + name);
            property.ReplaceNodes(AircraftDataSerializer.WritePrefabValue(value, AircraftDataSerializer.CreatePrefabContext()));
        }
        private static XElement EmptyNode(string field)
        {
            var node = new XElement("node", new XAttribute("id", field + ":0"), new XAttribute("name", field),
                new XAttribute("active", "false"), new XAttribute("layer", 0), new XAttribute("tag", "Untagged"),
                new XElement("component", new XAttribute("id", field + ":0:component:0"),
                    new XAttribute("type", typeof(Transform).AssemblyQualifiedName)));
            var context = AircraftDataSerializer.CreatePrefabContext();
            node.Add(new XElement("property", new XAttribute("name", "localPosition"), AircraftDataSerializer.WritePrefabValue(Vector3.zero, context)));
            node.Add(new XElement("property", new XAttribute("name", "localRotation"), AircraftDataSerializer.WritePrefabValue(Quaternion.identity, context)));
            node.Add(new XElement("property", new XAttribute("name", "localScale"), AircraftDataSerializer.WritePrefabValue(Vector3.one, context)));
            return node;
        }
    }
}
