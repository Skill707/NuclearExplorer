using System.Reflection;
using UnityExplorer.Helpers;

namespace UnityExplorer.Runtime
{
    /// <summary>
    /// Holds inactive scene templates for the aircraft and HUD prefabs.
    /// Their activeSelf state is preserved so game-created instances behave like the originals.
    /// </summary>
    internal sealed class AircraftPrefabCopies
    {
        internal const string AircraftField = "unitPrefab";
        internal static bool IsExport(string name) => name != null && name.StartsWith("Prefab-", StringComparison.Ordinal);

        private readonly Dictionary<string, GameObject> originals = new();
        private readonly Dictionary<string, GameObject> copies = new();
        private readonly Dictionary<string, GameObject> previousValues = new();
        private readonly Dictionary<string, string> sources = new();
        private readonly Dictionary<UnityEngine.Object, string> origins = new();
        private readonly GameObject holder;

        private AircraftPrefabCopies(GameObject holder) { this.holder = holder; }

        internal IEnumerable<string> Names => originals.Keys;

        internal static AircraftPrefabCopies CreateLibrary()
        {
            var holder = new GameObject("NuclearExplorer_SharedPrefabs");
            holder.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(holder);
            return new AircraftPrefabCopies(holder);
        }

        internal static AircraftPrefabCopies Create(object definition, object parameters, string id)
        {
            if (definition == null) throw new ArgumentNullException(nameof(definition));
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));
            var holder = new GameObject("NuclearExplorer_Prefabs_" + id);
            holder.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(holder);
            var result = new AircraftPrefabCopies(holder);
            try
            {
                // Using the parent overload is important: an active prefab must never receive Awake
                // or OnEnable while we are creating an editable template.
                MethodInfo instantiate = typeof(UnityEngine.Object).GetMethod("Instantiate", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(UnityEngine.Object), typeof(Transform), typeof(bool) }, null);
                if (instantiate == null)
                    throw new MissingMethodException("UnityEngine.Object.Instantiate(Object, Transform, bool)");

                foreach (string name in new[] { AircraftField })
                {
                    object owner = Owner(definition, parameters, name);
                    FieldInfo field = GetField(owner, name);
                    GameObject original = field.GetValue(owner) as GameObject;
                    result.previousValues.Add(name, original);
                    result.originals.Add(name, original);
                    if (!original)
                    {
                        if (name == AircraftField) throw new InvalidOperationException("Source aircraft prefab is unavailable.");
                        result.copies.Add(name, null);
                        continue;
                    }

                    GameObject clone = instantiate.Invoke(null, new object[] { original, holder.transform, false }) as GameObject;
                    if (!clone) throw new InvalidOperationException("Could not copy " + name + ".");
                    clone.name = original.name;
                    result.copies.Add(name, clone);
                    result.RecordOrigins(clone.transform, name + ":0");
                    if (name == AircraftField) BindDefinition(clone, definition);
                    field.SetValue(owner, clone);
                }
                return result;
            }
            catch
            {
                foreach (var pair in result.previousValues)
                {
                    object owner = Owner(definition, parameters, pair.Key);
                    GetField(owner, pair.Key).SetValue(owner, pair.Value);
                }
                UnityEngine.Object.Destroy(holder);
                throw;
            }
        }

        internal GameObject Original(string field) => originals[field];
        internal GameObject Copy(string field) => copies[field];
        internal GameObject PreviousValue(string field) => previousValues[field];
        internal string OriginOf(UnityEngine.Object value) => value && origins.TryGetValue(value, out string id) ? id : null;
        internal string Source(string name) => sources.TryGetValue(name, out string source) ? source : null;

        internal GameObject AddStandalone(string name, GameObject source)
        {
            if (!IsExport(name) || !source) throw new InvalidOperationException("Invalid prefab export.");
            if (originals.ContainsKey(name)) throw new InvalidOperationException("Prefab export already exists: " + name);
            MethodInfo instantiate = typeof(UnityEngine.Object).GetMethod("Instantiate", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(UnityEngine.Object), typeof(Transform), typeof(bool) }, null)
                ?? throw new MissingMethodException("UnityEngine.Object.Instantiate(Object, Transform, bool)");
            GameObject clone = instantiate.Invoke(null, new object[] { source, holder.transform, false }) as GameObject;
            if (!clone) throw new InvalidOperationException("Could not copy prefab: " + source.name);
            clone.name = source.name;
            originals.Add(name, null);
            copies.Add(name, clone);
            sources.Add(name, "standalone");
            return clone;
        }

        internal void AddStandaloneRoot(string name, bool rectTransform)
        {
            if (!IsExport(name) || originals.ContainsKey(name)) throw new InvalidOperationException("Invalid prefab ID: " + name);
            var root = rectTransform ? new GameObject(name, typeof(RectTransform)) : new GameObject(name);
            root.SetActive(false);
            root.transform.SetParent(holder.transform, false);
            originals.Add(name, null);
            copies.Add(name, root);
            sources.Add(name, "standalone");
        }

        internal void RemoveExport(string name)
        {
            if (!IsExport(name) || !copies.TryGetValue(name, out GameObject clone)) return;
            if (clone) UnityEngine.Object.Destroy(clone);
            originals.Remove(name);
            copies.Remove(name);
            sources.Remove(name);
        }

        internal void AddExportReferences(AircraftDataSerializer.Context context)
        {
            foreach (string name in Names.Where(IsExport))
                AddExportReferences(context, Copy(name).transform, name + ":0");
        }

        private static void AddExportReferences(AircraftDataSerializer.Context context, Transform node, string id)
        {
            AircraftDataSerializer.AddPrefabObject(context, id + ":gameObject", node.gameObject);
            Component[] components = node.gameObject.GetComponents<Component>();
            for (int i = 0; i < components.Length; i++)
                if (components[i]) AircraftDataSerializer.AddPrefabObject(context, id + ":component:" + i, components[i]);
            for (int i = 0; i < node.childCount; i++)
                AddExportReferences(context, node.GetChild(i), id + "/" + i);
        }

        internal static object Owner(object definition, object parameters, string name)
            => name == AircraftField ? definition : parameters;

        private static void BindDefinition(GameObject prefab, object definition)
        {
            Type unit = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Unit", false)).FirstOrDefault(t => t != null);
            FieldInfo field = unit?.GetField("definition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Component component = unit == null ? null : prefab.GetComponent(unit);
            if (field == null || !component) throw new InvalidOperationException("Aircraft prefab has no Unit definition component.");
            field.SetValue(component, definition);
        }

        private void RecordOrigins(Transform node, string path)
        {
            origins.Add(node.gameObject, path + ":gameObject");
            Component[] components = node.gameObject.GetComponents<Component>();
            for (int i = 0; i < components.Length; i++)
                if (components[i]) origins.Add(components[i], path + ":component:" + i);
            for (int i = 0; i < node.childCount; i++)
                RecordOrigins(node.GetChild(i), path + "/" + i);
        }

        internal void Destroy()
        {
            if (holder) UnityEngine.Object.Destroy(holder);
        }

        private static FieldInfo GetField(object target, string name)
            => target.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingFieldException(target.GetType().FullName, name);
    }
}
