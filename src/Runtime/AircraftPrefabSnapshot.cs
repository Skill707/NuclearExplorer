using System.Collections;
using System.Globalization;
using System.Xml.Linq;
using UnityExplorer.Helpers;

namespace UnityExplorer.Runtime
{
    /// <summary>Stores edits to the cloned HUD object trees without serializing Unity instance IDs.</summary>
    internal static class AircraftPrefabSnapshot
    {
        private sealed class Node
        {
            internal string Id;
            internal Transform Transform;
            internal XElement Data;
        }

        private sealed class ComponentRecord
        {
            internal string Id;
            internal Component Component;
            internal XElement Data;
        }

        internal static XElement Write(AircraftPrefabCopies prefabs, object parameters, UnityEngine.Object definition)
        {
            var root = new XElement("prefabCopies", new XAttribute("version", "1"));
            var nodes = new List<Node>();
            var components = new List<ComponentRecord>();
            var context = AircraftDataSerializer.CreatePrefabContext();
            if (!ReferenceEquals(prefabs, PrefabCatalog.Copies)) PrefabCatalog.AddReferences(context);
            else if (prefabs.Names.Any()) AircraftCatalog.AddGameResourceBaselines(context);
            AircraftDataSerializer.AddPrefabObject(context, "aircraft:definition", definition);
            AircraftDataSerializer.AddPrefabObject(context, "aircraft:parameters", parameters as UnityEngine.Object);

            foreach (string fieldName in prefabs.Names.OrderBy(name => name, StringComparer.Ordinal))
            {
                GameObject copy = prefabs.Copy(fieldName);
                object owner = AircraftPrefabCopies.IsExport(fieldName) ? null : AircraftPrefabCopies.Owner(definition, parameters, fieldName);
                GameObject value = owner == null || fieldName != AircraftPrefabCopies.AircraftField
                    ? copy : Field(owner, fieldName).GetValue(owner) as GameObject;
                if (fieldName == AircraftPrefabCopies.AircraftField && value && value != copy)
                    throw new InvalidOperationException(fieldName + " must reference its own copy or be empty before saving.");
                var prefab = new XElement("prefab", new XAttribute("field", fieldName), new XAttribute("present", value ? "true" : "false"));
                root.Add(prefab);
                if (value) CollectLive(value.transform, fieldName + ":0", prefab, prefabs, nodes, components, context);
                if (AircraftPrefabCopies.IsExport(fieldName))
                    prefab.Element("node").SetAttributeValue("exportSource", prefabs.Source(fieldName));
                GameObject original = prefabs.Original(fieldName);
                if (original) CollectBaseline(original.transform, fieldName + ":0", context);
            }

            foreach (Node node in nodes) WriteNodeValues(node, context);
            foreach (ComponentRecord component in components)
            {
                WriteComponentValues(component, context);
                if (ReferenceEquals(prefabs, PrefabCatalog.Copies)) PrefabCatalog.WriteAircraftBindings(component.Component, component.Data);
            }
            return root;
        }

        internal static Dictionary<string, UnityEngine.Object> Read(XElement root, AircraftPrefabCopies prefabs, object parameters, UnityEngine.Object definition, bool removeUntracked = false)
        {
            if (root == null) throw new InvalidDataException("Missing prefab snapshots.");
            if ((string)root.Attribute("version") != "1") throw new InvalidDataException("Unsupported prefab snapshot version.");
            BlendMeshRegistry.Preload(root.Descendants("blendMesh"));

            var context = AircraftDataSerializer.CreatePrefabContext();
            if (!ReferenceEquals(prefabs, PrefabCatalog.Copies)) PrefabCatalog.AddReferences(context);
            else if (prefabs.Names.Any()) AircraftCatalog.AddGameResourceBaselines(context);
            var originalObjects = new Dictionary<string, UnityEngine.Object>();
            var used = new HashSet<UnityEngine.Object>();
            var nodes = new List<Node>();
            var components = new List<ComponentRecord>();
            var previousObjects = new List<UnityEngine.Object>();
            AircraftDataSerializer.AddPrefabObject(context, "aircraft:definition", definition);
            AircraftDataSerializer.AddPrefabObject(context, "aircraft:parameters", parameters as UnityEngine.Object);

            foreach (string fieldName in prefabs.Names.OrderBy(name => name, StringComparer.Ordinal))
            {
                GameObject copy = prefabs.Copy(fieldName);
                if (removeUntracked && copy) CollectObjects(copy.transform, previousObjects);
                bool hasSnapshot = root.Elements("prefab").Any(p => (string)p.Attribute("field") == fieldName);
                if (copy && hasSnapshot) CollectOriginObjects(copy.transform, prefabs, originalObjects);
                GameObject original = prefabs.Original(fieldName);
                if (original) CollectBaseline(original.transform, fieldName + ":0", context);
            }

            foreach (string fieldName in prefabs.Names.OrderBy(name => name, StringComparer.Ordinal))
            {
                XElement prefab = root.Elements("prefab").SingleOrDefault(p => (string)p.Attribute("field") == fieldName)
                    ?? throw new InvalidDataException("Missing prefab snapshot: " + fieldName);
                object owner = AircraftPrefabCopies.IsExport(fieldName) ? null : AircraftPrefabCopies.Owner(definition, parameters, fieldName);
                bool present = bool.Parse((string)prefab.Attribute("present") ?? "false");
                GameObject copy = prefabs.Copy(fieldName);
                if (!present)
                {
                    if (fieldName == AircraftPrefabCopies.AircraftField) throw new InvalidDataException("The aircraft prefab cannot be empty.");
                    throw new InvalidDataException("Exported prefab cannot be empty.");
                }
                if (!copy) throw new InvalidDataException("Original prefab is unavailable: " + fieldName);
                XElement data = prefab.Element("node") ?? throw new InvalidDataException("Missing prefab root: " + fieldName);
                RestoreStructure(data, null, copy, originalObjects, used, nodes, components);
                if (owner != null) Field(owner, fieldName).SetValue(owner, copy);
            }

            foreach (Node node in nodes)
                AircraftDataSerializer.AddPrefabObject(context, node.Id + ":gameObject", node.Transform.gameObject);
            foreach (ComponentRecord component in components)
                AircraftDataSerializer.AddPrefabObject(context, component.Id, component.Component);

            foreach (Node node in nodes) ReadNodeValues(node, context);
            foreach (ComponentRecord component in components)
            {
                ReadComponentValues(component, context);
                if (ReferenceEquals(prefabs, PrefabCatalog.Copies)) PrefabCatalog.ReadAircraftBindings(component.Component, component.Data);
            }
            if (!ReferenceEquals(prefabs, PrefabCatalog.Copies))
                foreach (ComponentRecord component in components)
                    if (component.Component is BlenderPartLink link) BlendMeshRegistry.RestoreOffset(link);

            // Remove original nodes/components deliberately removed from the edited template.
            // The holder is inactive, so these operations cannot activate gameplay scripts.
            foreach (var pair in originalObjects)
            {
                if (!pair.Value || used.Contains(pair.Value)) continue;
                if (pair.Value is Transform) continue;
                if (pair.Value is Component component && component.gameObject && !used.Contains(component.gameObject)) continue;
                UnityEngine.Object.Destroy(pair.Value);
            }
            if (removeUntracked)
                foreach (UnityEngine.Object value in previousObjects)
                {
                    if (!value || used.Contains(value) || value is Transform) continue;
                    if (value is Component component && component.gameObject && !used.Contains(component.gameObject)) continue;
                    UnityEngine.Object.Destroy(value);
                }
            var exported = new Dictionary<string, UnityEngine.Object>();
            foreach (Node node in nodes)
                if (AircraftPrefabCopies.IsExport(node.Id)) exported.Add(node.Id + ":gameObject", node.Transform.gameObject);
            foreach (ComponentRecord component in components)
                if (AircraftPrefabCopies.IsExport(component.Id)) exported.Add(component.Id, component.Component);
            return exported;
        }

        private static void CollectObjects(Transform node, List<UnityEngine.Object> objects)
        {
            objects.Add(node.gameObject);
            foreach (Component component in node.gameObject.GetComponents<Component>())
                if (component) objects.Add(component);
            for (int i = 0; i < node.childCount; i++) CollectObjects(node.GetChild(i), objects);
        }

        private static void CollectLive(Transform transform, string id, XElement parent, AircraftPrefabCopies prefabs,
            List<Node> nodes, List<ComponentRecord> components, AircraftDataSerializer.Context context)
        {
            if (!transform) throw new InvalidDataException("A prefab object was destroyed.");
            var data = new XElement("node", new XAttribute("id", id));
            AddOrigin(data, prefabs.OriginOf(transform.gameObject));
            parent.Add(data);
            nodes.Add(new Node { Id = id, Transform = transform, Data = data });
            AircraftDataSerializer.AddPrefabObject(context, id + ":gameObject", transform.gameObject);

            Component[] list = transform.gameObject.GetComponents<Component>();
            for (int i = 0; i < list.Length; i++)
            {
                Component component = list[i];
                if (!component) throw new InvalidDataException("A prefab contains a missing component: " + transform.name);
                if (EncyclopediaDesignerMode.Preview != null && ReferenceEquals(prefabs, EncyclopediaDesignerMode.Preview.Aircraft?.Prefabs)
                    && EncyclopediaDesignerMode.Preview.IsRemovedComponent(component)) continue;
                string componentId = id + ":component:" + i.ToString(CultureInfo.InvariantCulture);
                var componentData = new XElement("component", new XAttribute("id", componentId),
                    new XAttribute("type", component.GetType().AssemblyQualifiedName));
                AddOrigin(componentData, prefabs.OriginOf(component));
                data.Add(componentData);
                components.Add(new ComponentRecord { Id = componentId, Component = component, Data = componentData });
                AircraftDataSerializer.AddPrefabObject(context, componentId, component);
            }
            for (int i = 0; i < transform.childCount; i++)
                CollectLive(transform.GetChild(i), id + "/" + i.ToString(CultureInfo.InvariantCulture), data, prefabs, nodes, components, context);
        }

        internal static void CollectBaseline(Transform transform, string path, AircraftDataSerializer.Context context)
        {
            Component[] list = transform.gameObject.GetComponents<Component>();
            for (int i = 0; i < list.Length; i++)
            {
                Component component = list[i];
                if (!component) continue;
                string componentPath = path + ":component:" + i.ToString(CultureInfo.InvariantCulture);
                if (component is MonoBehaviour)
                    AircraftDataSerializer.AddPrefabBaseline(context, component, componentPath);
                foreach (PropertyInfo property in NativeProperties(component))
                    AircraftDataSerializer.AddPrefabBaselineValue(context, property.GetValue(component, null), componentPath + ":property:" + property.Name);
            }
            for (int i = 0; i < transform.childCount; i++)
                CollectBaseline(transform.GetChild(i), path + "/" + i.ToString(CultureInfo.InvariantCulture), context);
        }

        private static void WriteNodeValues(Node node, AircraftDataSerializer.Context context)
        {
            GameObject obj = node.Transform.gameObject;
            node.Data.Add(new XAttribute("name", obj.name ?? string.Empty), new XAttribute("active", obj.activeSelf),
                new XAttribute("layer", obj.layer), new XAttribute("tag", obj.tag));
            WriteProperty(node.Data, "localPosition", node.Transform.localPosition, context);
            WriteProperty(node.Data, "localRotation", node.Transform.localRotation, context);
            WriteProperty(node.Data, "localScale", node.Transform.localScale, context);
            if (node.Transform is RectTransform rect)
            {
                WriteProperty(node.Data, "anchorMin", rect.anchorMin, context);
                WriteProperty(node.Data, "anchorMax", rect.anchorMax, context);
                WriteProperty(node.Data, "pivot", rect.pivot, context);
                WriteProperty(node.Data, "sizeDelta", rect.sizeDelta, context);
                WriteProperty(node.Data, "anchoredPosition3D", rect.anchoredPosition3D, context);
            }
        }

        private static void WriteComponentValues(ComponentRecord record, AircraftDataSerializer.Context context)
        {
            if (record.Component is MonoBehaviour)
                record.Data.Add(AircraftDataSerializer.WritePrefabMembers(record.Component, context));
            foreach (PropertyInfo property in NativeProperties(record.Component))
            {
                try { WriteProperty(record.Data, property.Name, property.GetValue(record.Component, null), context); }
                catch (Exception ex) { throw new InvalidDataException("Cannot save " + record.Component.GetType().FullName + "." + property.Name + ": " + ex.Message, ex); }
            }
        }

        private static Transform RestoreStructure(XElement data, Transform parent, GameObject root,
            Dictionary<string, UnityEngine.Object> originals, HashSet<UnityEngine.Object> used,
            List<Node> nodes, List<ComponentRecord> components)
        {
            string id = Required(data, "id");
            string origin = (string)data.Attribute("origin");
            GameObject obj = parent == null ? root : FindOriginal<GameObject>(originals, origin);
            if (parent != null && origin != null && !obj)
                throw new InvalidDataException("Original prefab object is missing: " + origin);
            XElement transformData = data.Elements("component").FirstOrDefault(c =>
            {
                Type t = ResolveType((string)c.Attribute("type"));
                return t != null && typeof(Transform).IsAssignableFrom(t);
            }) ?? throw new InvalidDataException("Missing transform in prefab: " + id);
            Type transformType = ResolveType(Required(transformData, "type"));
            if (obj && obj.transform.GetType() != transformType)
                throw new InvalidDataException("Prefab transform type changed: " + id);
            if (!obj)
            {
                if (transformType != typeof(Transform) && transformType != typeof(RectTransform))
                    throw new InvalidDataException("Unsupported transform type: " + transformType);
                obj = transformType == typeof(RectTransform)
                    ? new GameObject("NuclearExplorer_node", typeof(RectTransform)) : new GameObject("NuclearExplorer_node");
                obj.SetActive(false);
            }
            if (parent != null) obj.transform.SetParent(parent, false);
            if (!used.Add(obj)) throw new InvalidDataException("Duplicate prefab node origin: " + origin);
            nodes.Add(new Node { Id = id, Transform = obj.transform, Data = data });

            foreach (XElement componentData in data.Elements("component"))
            {
                string componentId = Required(componentData, "id");
                string componentOrigin = (string)componentData.Attribute("origin");
                Type type = ResolveType(Required(componentData, "type"));
                if (type == null || !typeof(Component).IsAssignableFrom(type))
                    throw new InvalidDataException("Unknown prefab component type: " + (string)componentData.Attribute("type"));
                Component component = typeof(Transform).IsAssignableFrom(type)
                    ? obj.transform : FindOriginal<Component>(originals, componentOrigin);
                if (componentOrigin != null && !component)
                    throw new InvalidDataException("Original prefab component is missing: " + componentOrigin);
                if (component && (component.gameObject != obj || component.GetType() != type))
                    throw new InvalidDataException("Prefab component no longer matches: " + componentId);
                if (!component)
                {
                    // RequireComponent may have already added a component for an earlier item.
                    component = obj.GetComponents(type).Cast<Component>().FirstOrDefault(c => c && !used.Contains(c) && c.GetType() == type);
                    if (!component) component = obj.AddComponent(type);
                }
                if (!component || !used.Add(component)) throw new InvalidDataException("Could not restore component: " + componentId);
                components.Add(new ComponentRecord { Id = componentId, Component = component, Data = componentData });
            }

            int sibling = 0;
            foreach (XElement child in data.Elements("node"))
            {
                Transform restoredChild = RestoreStructure(child, obj.transform, null, originals, used, nodes, components);
                restoredChild.SetSiblingIndex(sibling++);
            }
            return obj.transform;
        }

        private static void CollectOriginObjects(Transform node, AircraftPrefabCopies prefabs, Dictionary<string, UnityEngine.Object> result)
        {
            string gameObjectOrigin = prefabs.OriginOf(node.gameObject);
            if (gameObjectOrigin != null) result.Add(gameObjectOrigin, node.gameObject);
            foreach (Component component in node.gameObject.GetComponents<Component>())
            {
                if (!component) continue;
                string origin = prefabs.OriginOf(component);
                if (origin != null) result.Add(origin, component);
            }
            for (int i = 0; i < node.childCount; i++) CollectOriginObjects(node.GetChild(i), prefabs, result);
        }

        private static void ReadNodeValues(Node node, AircraftDataSerializer.Context context)
        {
            GameObject obj = node.Transform.gameObject;
            obj.name = Required(node.Data, "name");
            obj.layer = (int)node.Data.Attribute("layer");
            obj.tag = Required(node.Data, "tag");
            node.Transform.localPosition = (Vector3)ReadProperty(node.Data, "localPosition", typeof(Vector3), context);
            node.Transform.localRotation = (Quaternion)ReadProperty(node.Data, "localRotation", typeof(Quaternion), context);
            node.Transform.localScale = (Vector3)ReadProperty(node.Data, "localScale", typeof(Vector3), context);
            if (node.Transform is RectTransform rect)
            {
                rect.anchorMin = (Vector2)ReadProperty(node.Data, "anchorMin", typeof(Vector2), context);
                rect.anchorMax = (Vector2)ReadProperty(node.Data, "anchorMax", typeof(Vector2), context);
                rect.pivot = (Vector2)ReadProperty(node.Data, "pivot", typeof(Vector2), context);
                rect.sizeDelta = (Vector2)ReadProperty(node.Data, "sizeDelta", typeof(Vector2), context);
                rect.anchoredPosition3D = (Vector3)ReadProperty(node.Data, "anchoredPosition3D", typeof(Vector3), context);
            }
            obj.SetActive((bool)node.Data.Attribute("active"));
        }

        private static void ReadComponentValues(ComponentRecord record, AircraftDataSerializer.Context context)
        {
            XElement fields = record.Data.Element("fields");
            if (fields != null)
            {
                if (!(record.Component is MonoBehaviour)) throw new InvalidDataException("Prefab component is not a script: " + record.Id);
                AircraftDataSerializer.ReadPrefabMembers(fields, record.Component, context);
            }
            IEnumerable<PropertyInfo> properties = NativeProperties(record.Component);
            if (IsType(record.Component, "UnityEngine.MeshCollider"))
            {
                // Unity rejects a trigger while its mesh collider is still concave.
                // Restore convex/mesh before enabling the saved trigger state.
                PropertyInfo trigger = record.Component.GetType().GetProperty("isTrigger", BindingFlags.Instance | BindingFlags.Public);
                if (trigger != null && trigger.CanWrite && FindProperty(record.Data, "isTrigger") != null)
                    trigger.SetValue(record.Component, false, null);
                properties = properties.OrderBy(p => p.Name == "convex" ? 0 : p.Name == "sharedMesh" ? 1 : p.Name == "isTrigger" ? 3 : 2);
            }
            foreach (PropertyInfo property in properties)
            {
                XElement element = FindProperty(record.Data, property.Name);
                if (element == null) continue;
                try { property.SetValue(record.Component, AircraftDataSerializer.ReadPrefabValue(element.Elements().First(), property.PropertyType, context), null); }
                catch (Exception ex) { throw new InvalidDataException("Cannot restore " + record.Component.GetType().FullName + "." + property.Name + ": " + ex.Message, ex); }
            }
        }

        private static IEnumerable<PropertyInfo> NativeProperties(Component component)
        {
            // Unity's native components do not expose their serialized fields through reflection.
            // These properties cover the editable state of common HUD renderers and canvases.
            var names = new List<string>();
            if (component is Behaviour) names.Add("enabled");
            if (component is Renderer) names.AddRange(new[] { "enabled", "sharedMaterials", "sortingLayerID", "sortingOrder" });
            if (component is Canvas) names.AddRange(new[] { "renderMode", "pixelPerfect", "overrideSorting", "sortingLayerID", "sortingOrder", "targetDisplay" });
            if (component is CanvasGroup) names.AddRange(new[] { "alpha", "interactable", "blocksRaycasts", "ignoreParentGroups" });
            if (component is Camera) names.AddRange(new[] { "fieldOfView", "orthographic", "orthographicSize", "nearClipPlane", "farClipPlane", "depth", "cullingMask" });
            if (component is AudioSource) names.AddRange(new[] { "clip", "volume", "pitch", "loop", "playOnAwake", "mute", "priority", "panStereo", "spatialBlend", "dopplerLevel", "minDistance", "maxDistance", "rolloffMode" });
            if (component is Light) names.AddRange(new[] { "color", "intensity", "range", "spotAngle", "type", "shadows", "cullingMask" });
            if (IsType(component, "UnityEngine.MeshFilter")) names.Add("sharedMesh");
            if (IsType(component, "UnityEngine.SkinnedMeshRenderer")) names.AddRange(new[] { "sharedMesh", "rootBone", "bones", "updateWhenOffscreen", "quality" });
            if (IsType(component, "UnityEngine.Rigidbody")) names.AddRange(new[] { "mass", "drag", "angularDrag", "useGravity", "isKinematic", "interpolation", "collisionDetectionMode", "constraints" });
            if (IsType(component, "UnityEngine.Collider")) names.AddRange(new[] { "enabled", "isTrigger", "sharedMaterial", "contactOffset" });
            if (IsType(component, "UnityEngine.BoxCollider")) names.AddRange(new[] { "center", "size" });
            if (IsType(component, "UnityEngine.SphereCollider")) names.AddRange(new[] { "center", "radius" });
            if (IsType(component, "UnityEngine.CapsuleCollider")) names.AddRange(new[] { "center", "radius", "height", "direction" });
            if (IsType(component, "UnityEngine.MeshCollider")) names.AddRange(new[] { "convex", "sharedMesh" });
            if (IsType(component, "UnityEngine.Animator")) names.AddRange(new[] { "avatar", "runtimeAnimatorController", "applyRootMotion", "updateMode", "cullingMode" });
            foreach (string name in names.Distinct())
            {
                PropertyInfo property = component.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                if (property != null && property.CanRead && property.CanWrite && property.GetIndexParameters().Length == 0)
                    yield return property;
            }
        }

        internal static void ClearExternalNativeReferences(Component component, HashSet<UnityEngine.Object> included)
        {
            foreach (PropertyInfo property in NativeProperties(component))
            {
                Type type = property.PropertyType;
                if (!typeof(UnityEngine.Object).IsAssignableFrom(type) &&
                    !(type.IsArray && typeof(UnityEngine.Object).IsAssignableFrom(type.GetElementType()))) continue;
                object value = property.GetValue(component, null);
                object cleaned = AircraftDataSerializer.ClearExternalValue(value, included, new HashSet<object>());
                if (!ReferenceEquals(value, cleaned) || type.IsArray) property.SetValue(component, cleaned, null);
            }
        }

        private static bool IsType(Component component, string fullName)
        {
            for (Type type = component.GetType(); type != null; type = type.BaseType)
                if (type.FullName == fullName) return true;
            return false;
        }

        private static void WriteProperty(XElement parent, string name, object value, AircraftDataSerializer.Context context)
            => parent.Add(new XElement("property", new XAttribute("name", name), AircraftDataSerializer.WritePrefabValue(value, context)));
        private static object ReadProperty(XElement parent, string name, Type type, AircraftDataSerializer.Context context)
            => AircraftDataSerializer.ReadPrefabValue((FindProperty(parent, name) ?? throw new InvalidDataException("Missing property " + name)).Elements().First(), type, context);
        private static XElement FindProperty(XElement parent, string name) => parent.Elements("property").FirstOrDefault(p => (string)p.Attribute("name") == name);
        private static void AddOrigin(XElement element, string origin) { if (origin != null) element.Add(new XAttribute("origin", origin)); }
        private static string Required(XElement element, string name) => (string)element.Attribute(name) ?? throw new InvalidDataException("Missing " + name);
        private static T FindOriginal<T>(Dictionary<string, UnityEngine.Object> originals, string origin) where T : UnityEngine.Object
            => origin != null && originals.TryGetValue(origin, out UnityEngine.Object value) ? value as T : null;
        private static Type ResolveType(string name) => name == null ? null : Type.GetType(name, false);
        private static FieldInfo Field(object parameters, string name) => parameters.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingFieldException(parameters.GetType().FullName, name);
    }
}
