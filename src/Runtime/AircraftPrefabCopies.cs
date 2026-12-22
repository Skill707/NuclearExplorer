using System.Reflection;

namespace UnityExplorer.Runtime
{
    /// <summary>
    /// Holds inactive scene templates for the aircraft and HUD prefabs.
    /// Their activeSelf state is preserved so game-created instances behave like the originals.
    /// </summary>
    internal sealed class AircraftPrefabCopies
    {
        internal const string AircraftField = "unitPrefab";
        internal static readonly string[] FieldNames = { AircraftField, "StatusDisplay", "HUDExtras", "physicalHUDExtras" };

        private readonly Dictionary<string, GameObject> originals = new();
        private readonly Dictionary<string, GameObject> copies = new();
        private readonly Dictionary<string, GameObject> previousValues = new();
        private readonly Dictionary<UnityEngine.Object, string> origins = new();
        private readonly GameObject holder;

        private AircraftPrefabCopies(GameObject holder) { this.holder = holder; }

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

                foreach (string name in FieldNames)
                {
                    object owner = Owner(definition, parameters, name);
                    FieldInfo field = GetField(owner, name);
                    GameObject original = field.GetValue(owner) as GameObject;
                    result.previousValues.Add(name, original);
                    if (!original && name == "physicalHUDExtras")
                        original = FindPhysicalFallback(parameters);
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

        private static GameObject FindPhysicalFallback(object parameters)
        {
            string name = GetField(parameters, "aircraftName").GetValue(parameters) as string;
            if (string.IsNullOrEmpty(name)) return null;
            string resourceName = name + "_PhysicalHUDExtras";
            GameObject result = Resources.Load(resourceName, typeof(GameObject)) as GameObject;
            return result ? result : Resources.Load("PhysicalHUDExtras/" + resourceName, typeof(GameObject)) as GameObject;
        }

        private static FieldInfo GetField(object target, string name)
            => target.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingFieldException(target.GetType().FullName, name);
    }
}
