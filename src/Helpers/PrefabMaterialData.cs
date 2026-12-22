using System.Globalization;
using System.Xml.Linq;
using UnityExplorer.Runtime;

namespace UnityExplorer.Helpers
{
    /// <summary>Stores properties of runtime-created materials while leaving textures in the game.</summary>
    internal static class PrefabMaterialData
    {
        private static MethodInfo ShaderMethod(string name, params Type[] arguments)
            => typeof(Shader).GetMethod(name, BindingFlags.Instance | BindingFlags.Public, null, arguments, null)
                ?? throw new InvalidOperationException("Shader property inspection is unavailable: " + name);

        internal static XElement Write(Material material, AircraftDataSerializer.Context context)
        {
            if (context.Written.TryGetValue(material, out int existing))
                return new XElement("ref", new XAttribute("id", existing));
            int id = context.NextId++;
            context.Written.Add(material, id);
            Shader shader = material.shader;
            if (!shader) throw new InvalidDataException("Material has no shader: " + material.name);
            var result = new XElement("material", new XAttribute("id", id),
                new XAttribute("type", material.GetType().AssemblyQualifiedName),
                new XAttribute("name", material.name ?? string.Empty), new XAttribute("shader", shader.name),
                new XAttribute("renderQueue", material.renderQueue.ToString(CultureInfo.InvariantCulture)));
            var keywords = new XElement("keywords");
            foreach (string keyword in material.shaderKeywords) keywords.Add(new XElement("keyword", keyword));
            result.Add(keywords);

            int count = (int)ShaderMethod("GetPropertyCount").Invoke(shader, null);
            MethodInfo getName = ShaderMethod("GetPropertyName", typeof(int));
            MethodInfo getType = ShaderMethod("GetPropertyType", typeof(int));
            for (int i = 0; i < count; i++)
            {
                string name = (string)getName.Invoke(shader, new object[] { i });
                string kind = getType.Invoke(shader, new object[] { i }).ToString();
                var property = new XElement("property", new XAttribute("name", name), new XAttribute("kind", kind));
                object value;
                switch (kind)
                {
                    case "Color": value = material.GetColor(name); break;
                    case "Vector": value = material.GetVector(name); break;
                    case "Float":
                    case "Range": value = material.GetFloat(name); break;
                    case "Int": value = MaterialMethod("GetInteger", typeof(string)).Invoke(material, new object[] { name }); break;
                    case "Texture":
                        value = material.GetTexture(name);
                        property.Add(new XElement("scale", AircraftDataSerializer.WritePrefabValue(material.GetTextureScale(name), context)));
                        property.Add(new XElement("offset", AircraftDataSerializer.WritePrefabValue(material.GetTextureOffset(name), context)));
                        break;
                    default: throw new InvalidDataException("Unsupported shader property type: " + kind);
                }
                property.Add(new XElement("value", AircraftDataSerializer.WritePrefabValue(value, context)));
                result.Add(property);
            }
            return result;
        }

        internal static Material Read(XElement node, Type type, AircraftDataSerializer.Context context)
        {
            if (type != typeof(Material)) throw new InvalidDataException("Invalid material type.");
            string shaderName = (string)node.Attribute("shader");
            Shader shader = Shader.Find(shaderName);
            if (!shader) throw new InvalidDataException("Material shader is unavailable: " + shaderName);
            var material = new Material(shader) { name = (string)node.Attribute("name") ?? string.Empty };
            PrefabCatalog.OwnMaterial(material);
            int id = (int)node.Attribute("id");
            context.Read.Add(id, material);
            material.renderQueue = (int)node.Attribute("renderQueue");
            material.shaderKeywords = node.Element("keywords")?.Elements("keyword").Select(item => item.Value).ToArray() ?? new string[0];
            foreach (XElement property in node.Elements("property"))
            {
                string name = (string)property.Attribute("name");
                string kind = (string)property.Attribute("kind");
                XElement value = property.Element("value")?.Elements().FirstOrDefault()
                    ?? throw new InvalidDataException("Material property value is missing: " + name);
                switch (kind)
                {
                    case "Color": material.SetColor(name, (Color)AircraftDataSerializer.ReadPrefabValue(value, typeof(Color), context)); break;
                    case "Vector": material.SetVector(name, (Vector4)AircraftDataSerializer.ReadPrefabValue(value, typeof(Vector4), context)); break;
                    case "Float":
                    case "Range": material.SetFloat(name, (float)AircraftDataSerializer.ReadPrefabValue(value, typeof(float), context)); break;
                    case "Int": MaterialMethod("SetInteger", typeof(string), typeof(int)).Invoke(material,
                        new[] { (object)name, AircraftDataSerializer.ReadPrefabValue(value, typeof(int), context) }); break;
                    case "Texture":
                        material.SetTexture(name, (Texture)AircraftDataSerializer.ReadPrefabValue(value, typeof(Texture), context));
                        material.SetTextureScale(name, (Vector2)AircraftDataSerializer.ReadPrefabValue(property.Element("scale").Elements().First(), typeof(Vector2), context));
                        material.SetTextureOffset(name, (Vector2)AircraftDataSerializer.ReadPrefabValue(property.Element("offset").Elements().First(), typeof(Vector2), context));
                        break;
                    default: throw new InvalidDataException("Unsupported shader property type: " + kind);
                }
            }
            return material;
        }

        private static MethodInfo MaterialMethod(string name, params Type[] arguments)
            => typeof(Material).GetMethod(name, BindingFlags.Instance | BindingFlags.Public, null, arguments, null)
                ?? throw new InvalidOperationException("Material property access is unavailable: " + name);
    }
}
