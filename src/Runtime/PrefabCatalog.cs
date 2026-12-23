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
        private sealed class AircraftBinding
        {
            internal string Owner, Field, TargetType;
            internal int ComponentIndex;
            internal bool GameObject;
        }
        private static readonly Dictionary<Component, List<AircraftBinding>> aircraftBindings = new();
        internal static AircraftPrefabCopies Copies => copies;
        internal static string DirectoryPath => Path.Combine(ExplorerCore.ExplorerFolder, "Prefabs");
        internal static IEnumerable<GameObject> Prefabs => copies == null
            ? Enumerable.Empty<GameObject>() : copies.Names.Select(copies.Copy).Where(value => value);

        internal static void Reset()
        {
            copies?.Destroy();
            foreach (Material material in ownedMaterials) if (material) UnityEngine.Object.Destroy(material);
            ownedMaterials.Clear();
            aircraftBindings.Clear();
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
                CaptureAircraftBindings(source, clone);
                RestoreSourceDefinitions(clone.transform);
                ClearExternalSceneReferences(clone);
                ExplorerCore.Log("Prefab export: saving shared library.");
                Save();
                ExplorerCore.Log("Prefab export: shared library saved.");
                return clone;
            }
            catch { ForgetBindings(clone.transform); copies.RemoveExport(name); throw; }
        }

        private static void CaptureAircraftBindings(GameObject source, GameObject clone)
        {
            Type unitType = FindType("Unit");
            if (unitType == null) throw new TypeLoadException("Unit");
            Component unit = source.GetComponentInParent(unitType);
            if (!unit)
            {
                Type partType = FindType("UnitPart");
                Component part = partType == null ? null : source.GetComponentInParent(partType);
                FieldInfo field = partType?.GetField("parentUnit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                unit = part && field != null ? field.GetValue(part) as Component : null;
            }
            if (!unit || unit.transform == source.transform || unit.transform.IsChildOf(source.transform)) return;
            CaptureAircraftBindings(clone.transform, unit.gameObject);
        }

        private static void CaptureAircraftBindings(Transform node, GameObject aircraft)
        {
            foreach (Component component in node.GetComponents<Component>())
            {
                if (!(component is MonoBehaviour)) continue;
                foreach (FieldInfo field in AircraftDataSerializer.SerializableFields(component.GetType(), null))
                {
                    if (!typeof(UnityEngine.Object).IsAssignableFrom(field.FieldType)) continue;
                    UnityEngine.Object value = field.GetValue(component) as UnityEngine.Object;
                    if (!value) continue;
                    var binding = new AircraftBinding { Owner = field.DeclaringType.FullName, Field = field.Name };
                    if (value == aircraft) binding.GameObject = true;
                    else if (value is Component target && target.gameObject == aircraft)
                    {
                        binding.TargetType = target.GetType().AssemblyQualifiedName;
                        binding.ComponentIndex = Array.IndexOf(aircraft.GetComponents(target.GetType()), target);
                    }
                    else continue;
                    if (!aircraftBindings.TryGetValue(component, out List<AircraftBinding> list)) aircraftBindings.Add(component, list = new List<AircraftBinding>());
                    list.Add(binding);
                }
            }
            for (int i = 0; i < node.childCount; i++) CaptureAircraftBindings(node.GetChild(i), aircraft);
        }

        internal static void WriteAircraftBindings(Component component, XElement data)
        {
            if (!aircraftBindings.TryGetValue(component, out List<AircraftBinding> bindings)) return;
            foreach (AircraftBinding binding in bindings)
                data.Add(new XElement("aircraftBinding", new XAttribute("owner", binding.Owner), new XAttribute("field", binding.Field),
                    new XAttribute("gameObject", binding.GameObject), new XAttribute("type", binding.TargetType ?? ""),
                    new XAttribute("index", binding.ComponentIndex)));
        }

        internal static void ReadAircraftBindings(Component component, XElement data)
        {
            var bindings = data.Elements("aircraftBinding").Select(item => new AircraftBinding {
                Owner = (string)item.Attribute("owner"), Field = (string)item.Attribute("field"),
                GameObject = (bool)item.Attribute("gameObject"), TargetType = (string)item.Attribute("type"),
                ComponentIndex = (int)item.Attribute("index") }).ToList();
            if (bindings.Count > 0) aircraftBindings[component] = bindings;
        }

        internal static void BindAircraftReferences(GameObject source, GameObject clone, GameObject aircraft)
        {
            BindAircraftReferences(source.transform, clone.transform, aircraft);
            Type partType = FindType("UnitPart");
            Type unitType = FindType("Unit");
            if (partType == null || unitType == null) throw new TypeLoadException("Unit / UnitPart");
            Component aircraftUnit = aircraft.GetComponent(unitType);
            if (!aircraftUnit) throw new InvalidOperationException("The destination aircraft has no Unit component.");
            Type aircraftType = FindType("Aircraft") ?? throw new TypeLoadException("Aircraft");
            Component aircraftComponent = aircraft.GetComponent(aircraftType);
            if (!aircraftComponent) throw new InvalidOperationException("The destination aircraft has no Aircraft component.");
            foreach (MonoBehaviour component in clone.GetComponentsInChildren<MonoBehaviour>(true))
                if (component) AircraftDataSerializer.BindAircraftFields(component, aircraftType, aircraftComponent);
            FieldInfo parentUnit = partType.GetField("parentUnit", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new MissingFieldException("UnitPart.parentUnit");
            foreach (Component part in clone.GetComponentsInChildren(partType, true))
            {
                Component unit = parentUnit.GetValue(part) as Component;
                if (!unit || !(unit.transform == clone.transform || unit.transform.IsChildOf(clone.transform))) parentUnit.SetValue(part, aircraftUnit);
            }
            BindRotorAndJoints(clone, aircraft, partType);
        }

        private static void BindRotorAndJoints(GameObject clone, GameObject aircraft, Type partType)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type rotorType = FindType("RotorShaft");
            Type aircraftType = FindType("Aircraft");
            if (rotorType == null || aircraftType == null) throw new TypeLoadException("RotorShaft / Aircraft");
            FieldInfo rotorAircraft = rotorType.GetField("aircraft", flags) ?? throw new MissingFieldException("RotorShaft.aircraft");
            Component destinationAircraft = aircraft.GetComponent(aircraftType);
            foreach (Component rotor in clone.GetComponentsInChildren(rotorType, true))
                if (!(rotorAircraft.GetValue(rotor) is UnityEngine.Object value) || !value)
                {
                    if (!destinationAircraft) throw new InvalidOperationException("The destination aircraft has no Aircraft component for a rotor.");
                    rotorAircraft.SetValue(rotor, destinationAircraft);
                }

            Type aeroType = FindType("AeroPart");
            Type jointType = FindType("PartJoint");
            if (aeroType == null || jointType == null) throw new TypeLoadException("AeroPart / PartJoint");
            FieldInfo jointsField = aeroType.GetField("joints", flags) ?? throw new MissingFieldException("AeroPart.joints");
            FieldInfo connected = jointType.GetField("connectedPart", flags) ?? throw new MissingFieldException("PartJoint.connectedPart");
            foreach (Component part in clone.GetComponentsInChildren(aeroType, true))
            {
                Transform parent = part.transform.parent;
                // The game's Awake handles direct UnitPart parents itself.
                if (!parent || parent.GetComponent(partType)) continue;
                Component nearest = null;
                for (Transform node = parent; node; node = node.parent)
                {
                    nearest = node.GetComponent(partType);
                    if (nearest || node == aircraft.transform) break;
                }
                var joints = jointsField.GetValue(part) as System.Collections.IEnumerable;
                if (joints == null) continue;
                foreach (object joint in joints)
                {
                    if (joint == null) throw new InvalidOperationException("The imported part contains an empty joint: " + part.name);
                    if (connected.GetValue(joint) is UnityEngine.Object existing && existing) continue;
                    if (!nearest) throw new InvalidOperationException("Select a parent connected to a UnitPart before adding " + part.name + ".");
                    connected.SetValue(joint, nearest);
                }
            }
        }

        private static void BindAircraftReferences(Transform source, Transform clone, GameObject aircraft)
        {
            Component[] sourceComponents = source.GetComponents<Component>();
            Component[] clonedComponents = clone.GetComponents<Component>();
            if (sourceComponents.Length != clonedComponents.Length || source.childCount != clone.childCount)
                throw new InvalidOperationException("The exported prefab hierarchy changed during import.");
            for (int i = 0; i < sourceComponents.Length; i++)
            {
                Component original = sourceComponents[i], target = clonedComponents[i];
                if (!original || !target || original.GetType() != target.GetType())
                    throw new InvalidOperationException("The exported prefab components changed during import.");
                if (!aircraftBindings.TryGetValue(original, out List<AircraftBinding> bindings)) continue;
                foreach (AircraftBinding binding in bindings)
                {
                    FieldInfo field = AircraftDataSerializer.SerializableFields(target.GetType(), null)
                        .FirstOrDefault(f => f.DeclaringType.FullName == binding.Owner && f.Name == binding.Field)
                        ?? throw new MissingFieldException(binding.Owner, binding.Field);
                    UnityEngine.Object value = aircraft;
                    if (!binding.GameObject)
                    {
                        Type type = Type.GetType(binding.TargetType, false);
                        Component[] components = type == null ? new Component[0] : aircraft.GetComponents(type);
                        value = binding.ComponentIndex >= 0 && binding.ComponentIndex < components.Length ? components[binding.ComponentIndex] : null;
                        if (!value || !field.FieldType.IsInstanceOfType(value))
                            throw new InvalidOperationException("Destination aircraft has no matching component for " + binding.Owner + "." + binding.Field + ".");
                    }
                    field.SetValue(target, value);
                }
            }
            for (int i = 0; i < source.childCount; i++) BindAircraftReferences(source.GetChild(i), clone.GetChild(i), aircraft);
        }

        private static void ForgetBindings(Transform node)
        {
            foreach (Component component in node.GetComponents<Component>()) if (component) aircraftBindings.Remove(component);
            for (int i = 0; i < node.childCount; i++) ForgetBindings(node.GetChild(i));
        }

        private static Type FindType(string name)
            => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).FirstOrDefault(t => t != null);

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
