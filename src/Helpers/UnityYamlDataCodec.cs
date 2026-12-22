using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace UnityExplorer.Helpers
{
    /// <summary>
    /// Reads and writes the data-only ScriptableObject YAML used by NuclearAircraftData.
    /// This parser deliberately accepts only the fields of our own format, not arbitrary YAML tags.
    /// </summary>
    internal static class UnityYamlDataCodec
    {
        internal const string AircraftDataScriptGuid = "b0c2a4409bcf48d98f9066e3907ea36a";
        internal const string PrefabNodeScriptGuid = "4a62522f63a34956a1db0067361e2b1c";

        internal sealed class Record
        {
            internal int Depth;
            internal string Element;
            internal string Value;
            internal readonly List<KeyValuePair<string, string>> Attributes = new();
        }

        internal sealed class AssetData
        {
            internal string AircraftId;
            internal string SourceKey;
            internal string RecordType;
            internal XElement Data;
        }

        internal static string WriteAsset(string aircraftId, string sourceKey, string recordType, XElement data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            var output = new StringBuilder();
            output.Append("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n");
            output.Append("  m_ObjectHideFlags: 0\n  m_CorrespondingSourceObject: {fileID: 0}\n  m_PrefabInstance: {fileID: 0}\n");
            output.Append("  m_PrefabAsset: {fileID: 0}\n  m_GameObject: {fileID: 0}\n  m_Enabled: 1\n  m_EditorHideFlags: 0\n");
            output.Append("  m_Script: {fileID: 11500000, guid: ").Append(AircraftDataScriptGuid).Append(", type: 3}\n");
            output.Append("  m_Name: ").Append(Quote(recordType)).Append("\n  m_EditorClassIdentifier: \n");
            output.Append("  formatVersion: 1\n  aircraftId: ").Append(Quote(aircraftId));
            output.Append("\n  sourceKey: ").Append(Quote(sourceKey));
            output.Append("\n  recordType: ").Append(Quote(recordType)).Append('\n');
            WriteRecords(output, Flatten(data), "  ");
            return output.ToString();
        }

        internal static AssetData ReadAsset(string yaml)
        {
            if (yaml == null) throw new ArgumentNullException(nameof(yaml));
            string[] lines = NormalizeLines(yaml);
            string script = null, version = null, id = null, source = null, type = null;
            int recordsLine = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (Indent(line) != 2) continue;
                if (line.StartsWith("  m_Script:", StringComparison.Ordinal)) script = line;
                else if (line.StartsWith("  formatVersion:", StringComparison.Ordinal)) version = ScalarAfterColon(lines, ref i);
                else if (line.StartsWith("  aircraftId:", StringComparison.Ordinal)) id = ScalarAfterColon(lines, ref i);
                else if (line.StartsWith("  sourceKey:", StringComparison.Ordinal)) source = ScalarAfterColon(lines, ref i);
                else if (line.StartsWith("  recordType:", StringComparison.Ordinal)) type = ScalarAfterColon(lines, ref i);
                else if (line.StartsWith("  records:", StringComparison.Ordinal)) { recordsLine = i; break; }
            }
            if (script == null || script.IndexOf("guid: " + AircraftDataScriptGuid, StringComparison.OrdinalIgnoreCase) < 0 || version != "1")
                throw new InvalidDataException("Unsupported NuclearExplorer Unity asset.");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(source) || string.IsNullOrEmpty(type) || recordsLine < 0)
                throw new InvalidDataException("Incomplete aircraft asset metadata.");
            return new AssetData { AircraftId = id, SourceKey = source, RecordType = type, Data = Expand(ReadRecords(lines, recordsLine, 2)) };
        }

        internal static List<Record> Flatten(XElement root)
        {
            var result = new List<Record>();
            Flatten(root, 0, result);
            return result;
        }

        private static void Flatten(XElement element, int depth, List<Record> result)
        {
            if (depth > 128) throw new InvalidDataException("Aircraft data is nested too deeply.");
            var record = new Record { Depth = depth, Element = element.Name.LocalName,
                Value = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value).ToArray()) };
            foreach (XAttribute attribute in element.Attributes())
                record.Attributes.Add(new KeyValuePair<string, string>(attribute.Name.LocalName, attribute.Value));
            result.Add(record);
            foreach (XElement child in element.Elements()) Flatten(child, depth + 1, result);
        }

        internal static XElement Expand(IList<Record> records)
        {
            if (records == null || records.Count == 0) throw new InvalidDataException("Aircraft data is empty.");
            var stack = new List<XElement>();
            XElement root = null;
            foreach (Record record in records)
            {
                if (record.Depth < 0 || record.Depth > 128 || record.Depth > stack.Count || string.IsNullOrEmpty(record.Element))
                    throw new InvalidDataException("Invalid aircraft data hierarchy.");
                while (stack.Count > record.Depth) stack.RemoveAt(stack.Count - 1);
                var element = new XElement(record.Element);
                foreach (var attribute in record.Attributes) element.Add(new XAttribute(attribute.Key, attribute.Value));
                if (!string.IsNullOrEmpty(record.Value)) element.Add(new XText(record.Value));
                if (record.Depth == 0)
                {
                    if (root != null) throw new InvalidDataException("Aircraft data contains multiple roots.");
                    root = element;
                }
                else stack[record.Depth - 1].Add(element);
                stack.Add(element);
            }
            return root ?? throw new InvalidDataException("Aircraft data has no root.");
        }

        internal static void WriteRecords(StringBuilder output, IList<Record> records, string indentation)
        {
            output.Append(indentation).Append("records:");
            if (records.Count == 0) { output.Append(" []\n"); return; }
            output.Append('\n');
            foreach (Record record in records)
            {
                output.Append(indentation).Append("- depth: ").Append(record.Depth.ToString(CultureInfo.InvariantCulture)).Append('\n');
                output.Append(indentation).Append("  element: ").Append(Quote(record.Element)).Append('\n');
                output.Append(indentation).Append("  value: ").Append(Quote(record.Value)).Append('\n');
                output.Append(indentation).Append("  attributes:");
                if (record.Attributes.Count == 0) { output.Append(" []\n"); continue; }
                output.Append('\n');
                foreach (var attribute in record.Attributes)
                {
                    output.Append(indentation).Append("  - name: ").Append(Quote(attribute.Key)).Append('\n');
                    output.Append(indentation).Append("    value: ").Append(Quote(attribute.Value)).Append('\n');
                }
            }
        }

        internal static List<Record> ReadRecords(string[] lines, int start, int indent)
        {
            var records = new List<Record>();
            if (lines[start].TrimEnd().EndsWith("[]", StringComparison.Ordinal)) return records;
            Record current = null;
            string attributeName = null;
            bool inAttributes = false;
            for (int i = start + 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrEmpty(line.Trim())) continue;
                int spaces = Indent(line);
                if (spaces < indent || (spaces == indent && !line.TrimStart().StartsWith("-", StringComparison.Ordinal))) break;
                string content = line.TrimStart();
                if (spaces == indent && content.StartsWith("- depth:", StringComparison.Ordinal))
                {
                    current = new Record { Depth = int.Parse(ScalarAfterColon(lines, ref i), CultureInfo.InvariantCulture) };
                    records.Add(current);
                    inAttributes = false;
                    attributeName = null;
                }
                else if (current == null) throw new InvalidDataException("Invalid aircraft record list.");
                else if (spaces == indent + 2 && content.StartsWith("element:", StringComparison.Ordinal))
                    current.Element = ScalarAfterColon(lines, ref i);
                else if (spaces == indent + 2 && content.StartsWith("attributes:", StringComparison.Ordinal))
                    inAttributes = true;
                else if (spaces == indent + 2 && content.StartsWith("value:", StringComparison.Ordinal) && !inAttributes)
                    current.Value = ScalarAfterColon(lines, ref i);
                else if (spaces == indent + 2 && content.StartsWith("- name:", StringComparison.Ordinal) && inAttributes)
                    attributeName = ScalarAfterColon(lines, ref i);
                else if (spaces == indent + 4 && content.StartsWith("value:", StringComparison.Ordinal) && inAttributes && attributeName != null)
                {
                    current.Attributes.Add(new KeyValuePair<string, string>(attributeName, ScalarAfterColon(lines, ref i)));
                    attributeName = null;
                }
                else throw new InvalidDataException("Unsupported YAML record at line " + (i + 1));
            }
            return records;
        }

        internal static string Quote(string value)
        {
            var result = new StringBuilder("\"");
            foreach (char c in value ?? string.Empty)
            {
                switch (c)
                {
                    case '\\': result.Append("\\\\"); break;
                    case '"': result.Append("\\\""); break;
                    case '\n': result.Append("\\n"); break;
                    case '\r': result.Append("\\r"); break;
                    case '\t': result.Append("\\t"); break;
                    default:
                        if (char.IsControl(c)) result.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else result.Append(c);
                        break;
                }
            }
            return result.Append('"').ToString();
        }

        internal static string[] NormalizeLines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        internal static int Indent(string value) { int i = 0; while (i < value.Length && value[i] == ' ') i++; return i; }

        internal static string ScalarAfterColon(string[] lines, ref int index)
        {
            string line = lines[index];
            int colon = line.IndexOf(':');
            if (colon < 0) throw new InvalidDataException("Missing YAML scalar at line " + (index + 1));
            string raw = line.Substring(colon + 1).Trim();
            if (raw.Length == 0 || raw == "null" || raw == "~") return string.Empty;
            if (raw[0] == '\'')
            {
                if (raw.Length < 2 || raw[raw.Length - 1] != '\'') throw new InvalidDataException("Unsupported multiline single-quoted YAML string.");
                return raw.Substring(1, raw.Length - 2).Replace("''", "'");
            }
            if (raw[0] != '"') return raw;
            var value = new StringBuilder();
            bool escaped = false;
            for (int position = 1; position < raw.Length; position++)
            {
                char c = raw[position];
                if (!escaped)
                {
                    if (c == '"') return value.ToString();
                    if (c == '\\') { escaped = true; continue; }
                    value.Append(c);
                    continue;
                }
                escaped = false;
                switch (c)
                {
                    case 'n': value.Append('\n'); break;
                    case 'r': value.Append('\r'); break;
                    case 't': value.Append('\t'); break;
                    case '"': value.Append('"'); break;
                    case '\\': value.Append('\\'); break;
                    case 'u':
                        if (position + 4 >= raw.Length) throw new InvalidDataException("Incomplete YAML Unicode escape.");
                        value.Append((char)int.Parse(raw.Substring(position + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        position += 4;
                        break;
                    default: throw new InvalidDataException("Unsupported YAML escape: \\" + c);
                }
            }
            throw new InvalidDataException("Unsupported multiline double-quoted YAML string.");
        }
    }
}
