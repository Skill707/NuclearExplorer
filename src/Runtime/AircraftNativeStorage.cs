using System.Text;
using System.Xml.Linq;
using UnityExplorer.Helpers;

namespace UnityExplorer.Runtime
{
    /// <summary>Stores one aircraft as Unity .asset and .prefab files in its own directory.</summary>
    internal static class AircraftNativeStorage
    {
        internal const string DefinitionFile = "AircraftDefinition.asset";
        internal const string ParametersFile = "AircraftParameters.asset";
        private static readonly string[] PrefabFields = AircraftPrefabCopies.FieldNames;
        private static readonly string[] Files = { DefinitionFile, ParametersFile, "Aircraft.prefab", "StatusDisplay.prefab", "HUDExtras.prefab", "physicalHUDExtras.prefab" };
        private static string PrefabFile(string field) => field == AircraftPrefabCopies.AircraftField ? "Aircraft.prefab" : field + ".prefab";

        internal static string CreateDirectoryPath(string root, string name, string id)
        {
            ValidateId(id);
            var slug = new string((name ?? string.Empty).Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray()).Trim('_');
            if (string.IsNullOrEmpty(slug)) slug = "Aircraft";
            if (slug.Length > 48) slug = slug.Substring(0, 48).TrimEnd('_');
            string directory = Path.Combine(root, slug + "_" + id.Substring(0, 8));
            if (Directory.Exists(directory)) throw new IOException("Aircraft directory already exists: " + directory);
            return directory;
        }

        internal static void Write(string directory, string id, string sourceKey, XElement aircraftData, XElement prefabData)
        {
            ValidateId(id);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(sourceKey)) throw new ArgumentException("Aircraft storage metadata is missing.");
            XElement definition = aircraftData?.Element("definition") ?? throw new InvalidDataException("Aircraft definition is missing.");
            XElement parameters = aircraftData.Element("parameters") ?? throw new InvalidDataException("Aircraft parameters are missing.");
            if (prefabData == null || (string)prefabData.Attribute("version") != "1")
                throw new InvalidDataException("Aircraft prefab data is missing or unsupported.");

            var contents = new Dictionary<string, string>
            {
                { DefinitionFile, UnityYamlDataCodec.WriteAsset(id, sourceKey, "AircraftDefinition", definition) },
                { ParametersFile, UnityYamlDataCodec.WriteAsset(id, sourceKey, "AircraftParameters", parameters) }
            };
            foreach (string field in PrefabFields)
            {
                XElement prefab = prefabData.Elements("prefab").SingleOrDefault(p => (string)p.Attribute("field") == field)
                    ?? throw new InvalidDataException("Missing aircraft prefab: " + field);
                contents.Add(PrefabFile(field), UnityPrefabYamlCodec.WritePrefab(prefab));
            }

            Directory.CreateDirectory(directory);
            string transaction = Guid.NewGuid().ToString("N");
            var staged = new Dictionary<string, string>();
            var backups = new Dictionary<string, string>();
            var newFiles = new List<string>();
            try
            {
                foreach (string filename in Files)
                {
                    string temporary = Path.Combine(directory, ".nuclearexplorer-" + transaction + "-" + filename + ".tmp");
                    staged.Add(filename, temporary);
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                        writer.Write(contents[filename]);
                }
                foreach (string filename in Files)
                {
                    string target = Path.Combine(directory, filename);
                    if (File.Exists(target))
                    {
                        string backup = Path.Combine(directory, ".nuclearexplorer-" + transaction + "-" + filename + ".bak");
                        File.Replace(staged[filename], target, backup);
                        backups.Add(target, backup);
                    }
                    else
                    {
                        File.Move(staged[filename], target);
                        newFiles.Add(target);
                    }
                }
            }
            catch
            {
                foreach (string file in newFiles) if (File.Exists(file)) File.Delete(file);
                foreach (var pair in backups)
                {
                    if (!File.Exists(pair.Value)) continue;
                    if (File.Exists(pair.Key)) File.Replace(pair.Value, pair.Key, null);
                    else File.Move(pair.Value, pair.Key);
                }
                throw;
            }
            finally
            {
                foreach (string temporary in staged.Values) if (File.Exists(temporary)) File.Delete(temporary);
            }
            foreach (string backup in backups.Values) if (File.Exists(backup)) File.Delete(backup);
        }

        internal static XElement Read(string directory)
        {
            UnityYamlDataCodec.AssetData definition = UnityYamlDataCodec.ReadAsset(File.ReadAllText(Path.Combine(directory, DefinitionFile)));
            UnityYamlDataCodec.AssetData parameters = UnityYamlDataCodec.ReadAsset(File.ReadAllText(Path.Combine(directory, ParametersFile)));
            ValidateId(definition.AircraftId);
            if (definition.RecordType != "AircraftDefinition" || parameters.RecordType != "AircraftParameters" ||
                definition.AircraftId != parameters.AircraftId || definition.SourceKey != parameters.SourceKey ||
                definition.Data.Name.LocalName != "definition" || parameters.Data.Name.LocalName != "parameters")
                throw new InvalidDataException("Aircraft definition and parameters do not belong together.");
            var prefabs = new XElement("prefabCopies", new XAttribute("version", "1"));
            foreach (string field in PrefabFields)
            {
                string path = Path.Combine(directory, PrefabFile(field));
                // Aircraft saved by earlier releases do not yet have a unit prefab snapshot.
                if (field == AircraftPrefabCopies.AircraftField && !File.Exists(path)) continue;
                prefabs.Add(UnityPrefabYamlCodec.ReadPrefab(File.ReadAllText(path), field));
            }
            return new XElement("nuclearExplorerAircraft", new XAttribute("version", "1"),
                new XAttribute("id", definition.AircraftId), new XAttribute("sourceKey", definition.SourceKey),
                new XElement("aircraftData", new XAttribute("version", "1"), definition.Data, parameters.Data), prefabs);
        }

        internal static void Delete(string directory)
        {
            // Only files owned by NuclearExplorer are removed; other files in the directory are preserved.
            var backups = new Dictionary<string, string>();
            string transaction = Guid.NewGuid().ToString("N");
            try
            {
                foreach (string filename in Files)
                {
                    string path = Path.Combine(directory, filename);
                    if (!File.Exists(path)) continue;
                    string backup = Path.Combine(directory, ".nuclearexplorer-" + transaction + "-" + filename + ".bak");
                    File.Move(path, backup);
                    backups.Add(path, backup);
                }
            }
            catch
            {
                foreach (var pair in backups) if (File.Exists(pair.Value)) File.Move(pair.Value, pair.Key);
                throw;
            }
            foreach (string backup in backups.Values) File.Delete(backup);
            if (Directory.Exists(directory) && Directory.GetFileSystemEntries(directory).Length == 0) Directory.Delete(directory);
        }

        internal static void ValidateId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length != 32) throw new InvalidDataException("Invalid aircraft ID.");
            Guid parsed;
            try { parsed = new Guid(id); }
            catch (FormatException) { throw new InvalidDataException("Invalid aircraft ID."); }
            if (!string.Equals(parsed.ToString("N"), id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid aircraft ID.");
        }
    }
}
