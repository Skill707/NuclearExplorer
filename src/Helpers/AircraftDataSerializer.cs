using System.Collections;
using System.Globalization;
using System.Runtime.Serialization;
using System.Xml.Linq;
using UnityExplorer.Runtime;

namespace UnityExplorer.Helpers
{
    /// <summary>Serializes the Unity-serialized fields of two ScriptableObjects.
    /// Unity assets are references; the source definition provides stable paths for its assets.</summary>
    internal static class AircraftDataSerializer
    {
        private sealed class IdentityComparer : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        internal sealed class Context
        {
            internal readonly Dictionary<object, string> Baseline = new(new IdentityComparer());
            internal readonly Dictionary<string, UnityEngine.Object> BaselineByPath = new();
            internal readonly Dictionary<object, int> Written = new(new IdentityComparer());
            internal readonly Dictionary<int, object> Read = new();
            internal readonly Dictionary<object, string> LocalObjects = new(new IdentityComparer());
            internal readonly Dictionary<string, UnityEngine.Object> LocalById = new();
            internal bool PrefabSerialization;
            internal int NextId = 1;
        }

        internal static Context CreatePrefabContext() => new Context { PrefabSerialization = true };

        internal static void AddPrefabObject(Context context, string id, UnityEngine.Object value)
        {
            if (!value) return;
            context.LocalObjects.Add(value, id);
            context.LocalById.Add(id, value);
        }

        internal static void AddPrefabBaseline(Context context, object component, string path)
        {
            var seen = new HashSet<object>(new IdentityComparer());
            seen.Add(component);
            foreach (FieldInfo field in SerializableFields(component.GetType(), null))
                if (IsUnitySerializedFieldType(field.FieldType))
                    CollectBaseline(field.GetValue(component), path + "/" + Escape(field.DeclaringType.FullName) + ":" + Escape(field.Name), context, seen);
        }

        internal static void AddPrefabBaselineValue(Context context, object value, string path)
            => CollectBaseline(value, path, context, new HashSet<object>(new IdentityComparer()));

        internal static void ClearExternalSceneReferences(object component, HashSet<UnityEngine.Object> included)
        {
            var visited = new HashSet<object>(new IdentityComparer());
            ClearExternalMembers(component, included, visited);
        }

        private static void ClearExternalMembers(object value, HashSet<UnityEngine.Object> included, HashSet<object> visited)
        {
            if (value == null || (!value.GetType().IsValueType && !visited.Add(value))) return;
            foreach (FieldInfo field in SerializableFields(value.GetType(), null))
            {
                if (!IsUnitySerializedFieldType(field.FieldType)) continue;
                object oldValue = field.GetValue(value);
                object newValue = ClearExternalValue(oldValue, included, visited);
                if (!ReferenceEquals(oldValue, newValue) || field.FieldType.IsValueType) field.SetValue(value, newValue);
            }
        }

        internal static object ClearExternalValue(object value, HashSet<UnityEngine.Object> included, HashSet<object> visited)
        {
            if (value == null) return null;
            if (value is UnityEngine.Object asset)
                return asset && !included.Contains(asset) && IsSceneObject(asset) ? null : value;
            Type type = value.GetType();
            if (IsScalar(type) || NativeValueProperties(type) != null) return value;
            if (value is IList list)
            {
                if (!visited.Add(value)) return value;
                for (int i = 0; i < list.Count; i++) list[i] = ClearExternalValue(list[i], included, visited);
                return value;
            }
            ClearExternalMembers(value, included, visited);
            return value;
        }

        internal static void BindAircraftFields(object component, Type aircraftType, UnityEngine.Object aircraft)
        {
            if (aircraftType == null || !aircraft || !aircraftType.IsInstanceOfType(aircraft))
                throw new InvalidOperationException("The destination Aircraft is unavailable.");
            BindAircraftMembers(component, aircraftType, aircraft, new HashSet<object>(new IdentityComparer()));
        }

        private static void BindAircraftMembers(object value, Type aircraftType, UnityEngine.Object aircraft, HashSet<object> visited)
        {
            if (value == null || (!value.GetType().IsValueType && !visited.Add(value))) return;
            foreach (FieldInfo field in SerializableFields(value.GetType(), null))
            {
                if (!IsUnitySerializedFieldType(field.FieldType)) continue;
                object oldValue = field.GetValue(value);
                object newValue = BindAircraftValue(oldValue, field.FieldType, aircraftType, aircraft, visited);
                if (!ReferenceEquals(oldValue, newValue) || field.FieldType.IsValueType) field.SetValue(value, newValue);
            }
        }

        private static object BindAircraftValue(object value, Type declaredType, Type aircraftType, UnityEngine.Object aircraft, HashSet<object> visited)
        {
            if (aircraftType.IsAssignableFrom(declaredType))
            {
                if (!declaredType.IsInstanceOfType(aircraft))
                    throw new InvalidOperationException("The destination aircraft is not compatible with " + declaredType.FullName + ".");
                return aircraft;
            }
            if (value == null || value is UnityEngine.Object) return value;
            Type type = value.GetType();
            if (IsScalar(type) || NativeValueProperties(type) != null) return value;
            if (value is IList list)
            {
                if (!visited.Add(value)) return value;
                Type elementType = declaredType.IsArray ? declaredType.GetElementType() :
                    declaredType.IsGenericType ? declaredType.GetGenericArguments()[0] : null;
                if (elementType == null) return value;
                for (int i = 0; i < list.Count; i++) list[i] = BindAircraftValue(list[i], elementType, aircraftType, aircraft, visited);
                return value;
            }
            BindAircraftMembers(value, aircraftType, aircraft, visited);
            return value;
        }

        internal static XElement WritePrefabMembers(object component, Context context)
        {
            var root = new XElement("fields");
            foreach (FieldInfo field in SerializableFields(component.GetType(), null))
            {
                if (!IsUnitySerializedFieldType(field.FieldType)) continue;
                var element = new XElement("field", new XAttribute("owner", field.DeclaringType.FullName), new XAttribute("name", field.Name));
                try { element.Add(WriteValue(field.GetValue(component), context)); }
                catch (Exception ex) { throw new InvalidDataException("Cannot save " + field.DeclaringType.FullName + "." + field.Name + ": " + ex.Message, ex); }
                root.Add(element);
            }
            return root;
        }

        internal static void ReadPrefabMembers(XElement root, object component, Context context)
            => ReadMembers(root, component, context, null);

        internal static XElement WritePrefabValue(object value, Context context) => WriteValue(value, context);
        internal static object ReadPrefabValue(XElement value, Type type, Context context) => ReadValue(value, type, context);

        internal static XElement Write(object definition, object parameters, object sourceDefinition, object sourceParameters, AircraftPrefabCopies prefabs)
        {
            var context = CreateContext(sourceDefinition, sourceParameters);
            PrefabCatalog.AddReferences(context);
            return new XElement("aircraftData", new XAttribute("version", "1"),
                WriteRoot("definition", definition, context, "aircraftParameters"),
                WriteRoot("parameters", parameters, context, null));
        }

        internal static void Read(XElement data, object definition, object parameters, object sourceDefinition, object sourceParameters,
            IDictionary<string, UnityEngine.Object> exportedReferences)
        {
            if ((string)data.Attribute("version") != "1")
                throw new InvalidDataException("Unsupported aircraft data version.");
            var context = CreateContext(sourceDefinition, sourceParameters);
            PrefabCatalog.AddReferences(context);
            foreach (var pair in exportedReferences) AddPrefabObject(context, pair.Key, pair.Value);
            ReadMembers(Required(data, "definition"), definition, context, "aircraftParameters");
            ReadMembers(Required(data, "parameters"), parameters, context, null);
        }

        private static Context CreateContext(object definition, object parameters)
        {
            var context = new Context();
            var seen = new HashSet<object>(new IdentityComparer());
            CollectBaselineMembers(definition, "definition", context, seen, "aircraftParameters");
            CollectBaselineMembers(parameters, "parameters", context, seen, null);
            return context;
        }

        private static void CollectBaselineMembers(object target, string path, Context context, HashSet<object> seen, string excluded)
        {
            if (target == null || (!target.GetType().IsValueType && !seen.Add(target)))
                return;
            foreach (FieldInfo field in SerializableFields(target.GetType(), excluded))
            {
                if (context.PrefabSerialization && !IsUnitySerializedFieldType(field.FieldType)) continue;
                CollectBaseline(field.GetValue(target), path + "/" + Escape(field.DeclaringType.FullName) + ":" + Escape(field.Name), context, seen);
            }
        }

        private static void CollectBaseline(object value, string path, Context context, HashSet<object> seen)
        {
            if (value == null)
                return;
            if (value is UnityEngine.Object asset)
            {
                if (!asset)
                    return;
                if (!context.Baseline.ContainsKey(asset))
                    context.Baseline.Add(asset, path);
                context.BaselineByPath[path] = asset;
                return;
            }
            Type type = value.GetType();
            if (IsScalar(type))
                return;
            if (value is IList list)
            {
                if (!seen.Add(value)) return;
                for (int i = 0; i < list.Count; i++)
                    CollectBaseline(list[i], path + "/" + i.ToString(CultureInfo.InvariantCulture), context, seen);
                return;
            }
            CollectBaselineMembers(value, path, context, seen, null);
        }

        private static XElement WriteRoot(string name, object value, Context context, string excluded)
        {
            if (value == null) throw new InvalidDataException("Missing " + name + ".");
            var root = new XElement(name);
            WriteMembers(root, value, context, excluded);
            return root;
        }

        private static void WriteMembers(XElement root, object value, Context context, string excluded)
        {
            foreach (FieldInfo field in SerializableFields(value.GetType(), excluded))
            {
                if (context.PrefabSerialization && !IsUnitySerializedFieldType(field.FieldType)) continue;
                var element = new XElement("field", new XAttribute("owner", field.DeclaringType.FullName), new XAttribute("name", field.Name));
                try { element.Add(WriteValue(field.GetValue(value), context)); }
                catch (Exception ex) { throw new InvalidDataException("Cannot save " + field.DeclaringType.FullName + "." + field.Name + ": " + ex.Message, ex); }
                root.Add(element);
            }
        }

        private static XElement WriteValue(object value, Context context)
        {
            if (value == null || value is UnityEngine.Object unityValue && !unityValue)
                return new XElement("null");
            Type type = value.GetType();
            if (value is UnityEngine.Object asset)
            {
                if (context.LocalObjects.TryGetValue(asset, out string localId))
                    return new XElement("local", new XAttribute("id", localId));
                if (asset is Mesh blendMesh && BlendMeshRegistry.Describe(blendMesh, out string blendFile, out string blendObject))
                    return new XElement("blendMesh", new XAttribute("type", type.AssemblyQualifiedName),
                        new XAttribute("file", blendFile), new XAttribute("object", blendObject));
                if (context.PrefabSerialization && asset is Material material &&
                    !context.Baseline.ContainsKey(material) &&
                    (material.name ?? string.Empty).EndsWith(" (Instance)", StringComparison.Ordinal))
                    return PrefabMaterialData.Write(material, context);
                var node = new XElement("asset", new XAttribute("type", type.AssemblyQualifiedName),
                    new XAttribute("description", AircraftResourceReference.Describe(asset)));
                if (context.Baseline.TryGetValue(asset, out string path))
                    node.Add(new XAttribute("source", path));
                else
                {
                    if (context.PrefabSerialization && IsSceneObject(asset))
                        throw new InvalidDataException("A prefab references an object outside its saved prefab hierarchy: " + asset.name);
                    // Never write an identifier which would resolve to a different loaded resource.
                    if (!ReferenceEquals(AircraftResourceReference.Resolve(type, AircraftResourceReference.Describe(asset)), asset))
                        throw new InvalidDataException("Resource reference cannot be identified uniquely: " + asset.name);
                }
                return node;
            }
            if (IsScalar(type))
                return new XElement("scalar", new XAttribute("type", type.AssemblyQualifiedName), ScalarToString(value, type));

            string[] properties = NativeValueProperties(type);
            if (properties != null)
            {
                var node = new XElement("native", new XAttribute("type", type.AssemblyQualifiedName));
                foreach (string name in properties)
                {
                    PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                    if (property == null || !property.CanRead || !property.CanWrite)
                        throw new NotSupportedException("Unity property unavailable: " + type.FullName + "." + name);
                    node.Add(new XElement("property", new XAttribute("name", name), WriteValue(property.GetValue(value, null), context)));
                }
                return node;
            }

            int id = 0;
            if (!type.IsValueType)
            {
                if (context.Written.TryGetValue(value, out id))
                    return new XElement("ref", new XAttribute("id", id));
                id = context.NextId++;
                context.Written.Add(value, id);
            }
            if (value is IList list)
            {
                if (type.IsArray && type.GetArrayRank() != 1)
                    throw new NotSupportedException("Multidimensional arrays are not supported.");
                var node = new XElement("list", new XAttribute("type", type.AssemblyQualifiedName), new XAttribute("id", id));
                foreach (object item in list)
                    node.Add(new XElement("item", WriteValue(item, context)));
                return node;
            }
            if (value is IEnumerable)
                throw new NotSupportedException("Unsupported collection type: " + type.FullName);
            if (!type.IsValueType && !type.IsSerializable)
                throw new NotSupportedException("Non-serializable managed type: " + type.FullName);
            var result = new XElement("object", new XAttribute("type", type.AssemblyQualifiedName));
            if (id != 0) result.Add(new XAttribute("id", id));
            WriteMembers(result, value, context, null);
            return result;
        }

        private static void ReadMembers(XElement root, object target, Context context, string excluded)
        {
            var fields = SerializableFields(target.GetType(), excluded).ToDictionary(f => f.DeclaringType.FullName + "\n" + f.Name);
            foreach (XElement fieldNode in root.Elements("field"))
            {
                string owner = (string)fieldNode.Attribute("owner");
                string name = (string)fieldNode.Attribute("name");
                if (!fields.TryGetValue(owner + "\n" + name, out FieldInfo field))
                    throw new InvalidDataException("Saved field is missing: " + owner + "." + name);
                XElement child = fieldNode.Elements().FirstOrDefault() ?? throw new InvalidDataException("Missing value for " + name);
                try { field.SetValue(target, ReadValue(child, field.FieldType, context)); }
                catch (Exception ex) { throw new InvalidDataException("Cannot restore " + owner + "." + name + ": " + ex.Message, ex); }
            }
        }

        private static object ReadValue(XElement node, Type expected, Context context)
        {
            string kind = node.Name.LocalName;
            if (kind == "null")
            {
                if (expected.IsValueType && Nullable.GetUnderlyingType(expected) == null)
                    throw new InvalidDataException("Null for a value type.");
                return null;
            }
            if (kind == "ref")
            {
                int refId = (int)node.Attribute("id");
                if (!context.Read.TryGetValue(refId, out object referenced) || !expected.IsInstanceOfType(referenced))
                    throw new InvalidDataException("Invalid managed reference " + refId);
                return referenced;
            }
            if (kind == "local")
            {
                string id = (string)node.Attribute("id");
                if (id == null || !context.LocalById.TryGetValue(id, out UnityEngine.Object local) || !local || !expected.IsInstanceOfType(local))
                    throw new InvalidDataException("Invalid local prefab reference: " + id);
                return local;
            }
            Type type = Type.GetType((string)node.Attribute("type"), false);
            if (type == null || (!expected.IsAssignableFrom(type) && Nullable.GetUnderlyingType(expected) != type))
                throw new InvalidDataException("Invalid or unavailable type: " + (string)node.Attribute("type"));
            if (kind == "blendMesh")
            {
                if (type != typeof(Mesh)) throw new InvalidDataException("Invalid Blender mesh type.");
                return BlendMeshRegistry.Load((string)node.Attribute("file"), (string)node.Attribute("object"));
            }
            if (kind == "material") return PrefabMaterialData.Read(node, type, context);
            if (kind == "asset")
            {
                if (!typeof(UnityEngine.Object).IsAssignableFrom(type)) throw new InvalidDataException("Invalid asset type.");
                string source = (string)node.Attribute("source");
                string description = (string)node.Attribute("description");
                if (source != null && context.BaselineByPath.TryGetValue(source, out UnityEngine.Object original)
                    && original && original.GetType() == type && AircraftResourceReference.Describe(original) == description)
                    return original;
                return AircraftResourceReference.Resolve(type, description);
            }
            if (kind == "scalar")
            {
                if (!IsScalar(type)) throw new InvalidDataException("Invalid scalar type.");
                return ScalarFromString(node.Value, type);
            }
            if (kind == "native")
            {
                string[] properties = NativeValueProperties(type);
                if (properties == null) throw new InvalidDataException("Unsupported Unity native value.");
                object native = Activator.CreateInstance(type);
                foreach (string name in properties)
                {
                    PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                    XElement item = node.Elements("property").FirstOrDefault(p => (string)p.Attribute("name") == name);
                    if (property == null || !property.CanWrite || item == null)
                        throw new InvalidDataException("Missing Unity property " + type.FullName + "." + name);
                    property.SetValue(native, ReadValue(item.Elements().First(), property.PropertyType, context), null);
                }
                return native;
            }
            if (kind == "list")
            {
                if (!typeof(IList).IsAssignableFrom(type)) throw new InvalidDataException("Invalid list type.");
                var items = node.Elements("item").ToList();
                Type itemType = type.IsArray ? type.GetElementType() : type.IsGenericType ? type.GetGenericArguments()[0] : typeof(object);
                IList list = type.IsArray ? Array.CreateInstance(itemType, items.Count) : (IList)Activator.CreateInstance(type);
                RegisterReadId(node, list, context);
                for (int i = 0; i < items.Count; i++)
                {
                    object item = ReadValue(items[i].Elements().First(), itemType, context);
                    if (type.IsArray) list[i] = item; else list.Add(item);
                }
                return list;
            }
            if (kind != "object" || typeof(UnityEngine.Object).IsAssignableFrom(type) || (!type.IsValueType && !type.IsSerializable))
                throw new InvalidDataException("Invalid serialized object type.");
            object result;
            if (type.IsValueType) result = Activator.CreateInstance(type);
            else
            {
                ConstructorInfo constructor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null);
                result = constructor != null ? constructor.Invoke(null) : FormatterServices.GetUninitializedObject(type);
            }
            RegisterReadId(node, result, context);
            ReadMembers(node, result, context, null);
            return result;
        }

        private static void RegisterReadId(XElement node, object value, Context context)
        {
            XAttribute id = node.Attribute("id");
            if (id != null && (int)id != 0) context.Read.Add((int)id, value);
        }

        internal static IEnumerable<FieldInfo> SerializableFields(Type type, string excluded)
        {
            for (Type current = type; current != null && current != typeof(object) && current != typeof(UnityEngine.Object)
                && current != typeof(ScriptableObject); current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    if (field.IsStatic || field.IsInitOnly || field.IsNotSerialized || field.Name == excluded)
                        continue;
                    bool serialized = field.IsPublic || field.GetCustomAttributes(false).Any(a =>
                        a.GetType().FullName == "UnityEngine.SerializeField" || a.GetType().FullName == "UnityEngine.SerializeReference");
                    if (serialized) yield return field;
                }
            }
        }

        private static bool IsScalar(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal);
        private static bool IsUnitySerializedFieldType(Type type)
        {
            if (type == null || typeof(Delegate).IsAssignableFrom(type) || typeof(IDictionary).IsAssignableFrom(type)) return false;
            if (typeof(UnityEngine.Object).IsAssignableFrom(type)) return true;
            if (type.IsArray) return type.GetArrayRank() == 1 && IsUnitySerializedFieldType(type.GetElementType());
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                return IsUnitySerializedFieldType(type.GetGenericArguments()[0]);
            if (typeof(IEnumerable).IsAssignableFrom(type) && type != typeof(string)) return false;
            return IsScalar(type) || type.IsValueType ||
                type.IsSerializable || NativeValueProperties(type) != null;
        }
        private static string[] NativeValueProperties(Type type)
        {
            if (type.FullName == "UnityEngine.AnimationCurve") return new[] { "keys", "preWrapMode", "postWrapMode" };
            if (type.FullName == "UnityEngine.Keyframe") return new[] { "time", "value", "inTangent", "outTangent", "inWeight", "outWeight", "weightedMode" };
            if (type.FullName == "UnityEngine.Gradient") return new[] { "colorKeys", "alphaKeys", "mode" };
            if (type.FullName == "UnityEngine.RectOffset") return new[] { "left", "right", "top", "bottom" };
            if (type.FullName == "UnityEngine.LayerMask") return new[] { "value" };
            return null;
        }
        internal static bool IsSceneObject(UnityEngine.Object asset)
        {
            GameObject gameObject = asset as GameObject;
            if (!gameObject && asset is Component component) gameObject = component.gameObject;
            if (!gameObject) return false;
            PropertyInfo sceneProperty = gameObject.GetType().GetProperty("scene", BindingFlags.Instance | BindingFlags.Public);
            object scene = sceneProperty?.GetValue(gameObject, null);
            MethodInfo isValid = scene?.GetType().GetMethod("IsValid", BindingFlags.Instance | BindingFlags.Public,
                null, Type.EmptyTypes, null);
            if (isValid == null) throw new InvalidDataException("Cannot determine whether a referenced GameObject belongs to a scene.");
            return (bool)isValid.Invoke(scene, null);
        }
        private static string ScalarToString(object value, Type type) => type == typeof(char)
            ? ((int)(char)value).ToString(CultureInfo.InvariantCulture)
            : type.IsEnum ? Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            : type == typeof(float) ? ((float)value).ToString("R", CultureInfo.InvariantCulture)
            : type == typeof(double) ? ((double)value).ToString("R", CultureInfo.InvariantCulture)
            : Convert.ToString(value, CultureInfo.InvariantCulture);
        private static object ScalarFromString(string value, Type type) => type == typeof(string) ? value
            : type == typeof(char) ? (object)(char)int.Parse(value, CultureInfo.InvariantCulture)
            : type.IsEnum ? Enum.ToObject(type, long.Parse(value, CultureInfo.InvariantCulture))
            : Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
        private static string Escape(string value) => Uri.EscapeDataString(value);
        private static XElement Required(XElement parent, string name) => parent.Element(name) ?? throw new InvalidDataException("Missing " + name);
    }
}
