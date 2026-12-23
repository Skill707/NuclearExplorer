using System.Text;
using System.Xml.Linq;
using UnityExplorer.Helpers;

namespace UnityExplorer.Runtime
{
    /// <summary>Shared, disk-backed prefab copies used by aircraft.</summary>
    internal static class PrefabCatalog
    {
        private static AircraftPrefabCopies copies;
        private static bool loaded;
        private static readonly List<Material> ownedMaterials = new();
        internal static AircraftPrefabCopies Copies => copies;
        internal static string DirectoryPath => Path.Combine(ExplorerCore.ExplorerFolder, "Prefabs");
        internal static IEnumerable<GameObject> Prefabs => copies == null
            ? Enumerable.Empty<GameObject>() : copies.Names.Select(copies.Copy).Where(value => value);

        internal static void Reset()
        {
            copies?.Destroy();
            foreach (Material material in ownedMaterials) if (material) UnityEngine.Object.Destroy(material);
            ownedMaterials.Clear();
            copies = null;
            loaded = false;
        }

        internal static void OwnMaterial(Material material) => ownedMaterials.Add(material);

        internal static void Load()
        {
            if (loaded) return;
            var library = AircraftPrefabCopies.CreateLibrary();
            copies = library;
            try
            {
                var snapshot = new XElement("prefabCopies", new XAttribute("version", "1"));
                if (Directory.Exists(DirectoryPath))
                {
                    foreach (string path in Directory.GetFiles(DirectoryPath, "*.prefab")
                        .Where(AircraftNativeStorage.IsExportFile).OrderBy(p => p, StringComparer.Ordinal))
                    {
                        string name = Path.GetFileNameWithoutExtension(path);
                        XElement prefab = UnityPrefabYamlCodec.ReadPrefab(File.ReadAllText(path), name);
                        XElement node = prefab.Element("node") ?? throw new InvalidDataException("Prefab root is missing: " + name);
                        if ((string)node.Attribute("exportSource") != "standalone")
                        {
                            ExplorerCore.LogWarning("Skipped prefab with unsupported storage format: " + name);
                            continue;
                        }
                        XElement transform = node.Elements("component").FirstOrDefault(component =>
                            ((string)component.Attribute("type") ?? string.Empty).StartsWith("UnityEngine.Transform,", StringComparison.Ordinal) ||
                            ((string)component.Attribute("type") ?? string.Empty).StartsWith("UnityEngine.RectTransform,", StringComparison.Ordinal))
                            ?? throw new InvalidDataException("Prefab Transform is missing: " + name);
                        bool isRect = ((string)transform.Attribute("type")).StartsWith("UnityEngine.RectTransform,", StringComparison.Ordinal);
                        library.AddStandaloneRoot(name, isRect);
                        snapshot.Add(prefab);
                    }
                }
                AircraftPrefabSnapshot.Read(snapshot, library, null, null);
                loaded = true;
            }
            catch { Reset(); throw; }
        }

        internal static GameObject Export(GameObject source)
        {
            ExplorerCore.Log("Prefab export: loading shared library.");
            Load();
            if (!source) throw new InvalidOperationException("Select a prefab first.");
            string name = "Prefab-" + Guid.NewGuid().ToString("N");
            ExplorerCore.Log("Prefab export: cloning " + name + ".");
            GameObject clone = copies.AddStandalone(name, source);
            try
            {
                ExplorerCore.Log("Prefab export: preparing cloned components.");
                RestoreSourceDefinitions(clone.transform);
                ClearExternalSceneReferences(clone);
                ExplorerCore.Log("Prefab export: saving shared library.");
                Save();
                ExplorerCore.Log("Prefab export: shared library saved.");
                return clone;
            }
            catch { copies.RemoveExport(name); throw; }
        }

        private static void ClearExternalSceneReferences(GameObject root)
        {
            var included = new HashSet<UnityEngine.Object>();
            foreach (Transform node in root.GetComponentsInChildren<Transform>(true))
            {
                included.Add(node.gameObject);
                foreach (Component component in node.GetComponents<Component>()) if (component) included.Add(component);
            }
            foreach (Transform node in root.GetComponentsInChildren<Transform>(true))
                foreach (Component component in node.GetComponents<Component>())
                {
                    if (!component) continue;
                    if (component is MonoBehaviour) AircraftDataSerializer.ClearExternalSceneReferences(component, included);
                    AircraftPrefabSnapshot.ClearExternalNativeReferences(component, included);
                }
        }

        private static void RestoreSourceDefinitions(Transform node)
        {
            Type unitType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Unit", false)).FirstOrDefault(t => t != null);
            FieldInfo definitionField = unitType?.GetField("definition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (definitionField != null)
            {
                foreach (Component unit in node.gameObject.GetComponents(unitType))
                {
                    AircraftCatalog.Entry entry = AircraftCatalog.FindByDefinition(definitionField.GetValue(unit));
                    if (entry != null) definitionField.SetValue(unit, AircraftCatalog.SourceDefinition(entry));
                }
            }
            for (int i = 0; i < node.childCount; i++) RestoreSourceDefinitions(node.GetChild(i));
        }

        internal static void AddReferences(AircraftDataSerializer.Context context)
        {
            if (copies != null) copies.AddExportReferences(context);
        }

        internal static void Save()
        {
            if (!loaded) throw new InvalidOperationException("Prefab library is not loaded.");
            ExplorerCore.Log("Prefab save: capturing hierarchy and components.");
            XElement snapshot = AircraftPrefabSnapshot.Write(copies, null, null);
            ExplorerCore.Log("Prefab save: encoding files.");
            var contents = snapshot.Elements("prefab").ToDictionary(
                item => (string)item.Attribute("field") + ".prefab", UnityPrefabYamlCodec.WritePrefab);
            Directory.CreateDirectory(DirectoryPath);
            string transaction = Guid.NewGuid().ToString("N");
            var staged = new Dictionary<string, string>();
            var backups = new Dictionary<string, string>();
            var created = new List<string>();
            try
            {
                ExplorerCore.Log("Prefab save: writing temporary files.");
                foreach (var item in contents)
                {
                    string temporary = Path.Combine(DirectoryPath, "." + transaction + "-" + item.Key + ".tmp");
                    staged.Add(item.Key, temporary);
                    File.WriteAllText(temporary, item.Value, new UTF8Encoding(false));
                }
                ExplorerCore.Log("Prefab save: replacing files.");
                foreach (var item in staged)
                {
                    string path = Path.Combine(DirectoryPath, item.Key);
                    if (File.Exists(path))
                    {
                        string backup = path + "." + transaction + ".bak";
                        File.Replace(item.Value, path, backup);
                        backups.Add(path, backup);
                    }
                    else { File.Move(item.Value, path); created.Add(path); }
                }
            }
            catch
            {
                foreach (string path in created) if (File.Exists(path)) File.Delete(path);
                foreach (var pair in backups)
                    if (File.Exists(pair.Value))
                    {
                        if (File.Exists(pair.Key)) File.Replace(pair.Value, pair.Key, null);
                        else File.Move(pair.Value, pair.Key);
                    }
                throw;
            }
            finally { foreach (string temporary in staged.Values) if (File.Exists(temporary)) File.Delete(temporary); }
            foreach (string backup in backups.Values) if (File.Exists(backup)) File.Delete(backup);
            ExplorerCore.Log("Prefab save: completed.");
        }
    }
}
