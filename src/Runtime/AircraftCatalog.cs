using System.Collections;
using System.Xml;
using System.Xml.Linq;
using HarmonyLib;
using UnityExplorer.Helpers;
using UnityExplorer.UI.Panels;

namespace UnityExplorer.Runtime
{
    /// <summary>Owns saved aircraft definitions and registers them with Nuclear Option.</summary>
    internal static class AircraftCatalog
    {
        internal sealed class Entry
        {
            internal string Id;
            internal string SourceKey;
            internal string RegisteredKey;
            internal UnityEngine.Object Definition;
            internal UnityEngine.Object Parameters;
            internal AircraftPrefabCopies Prefabs;
        }

        private static readonly List<Entry> entries = new();
        private static Type encyclopediaType;
        private static Type aircraftType;
        private static object currentEncyclopedia;
        private static bool patchInstalled;
        private static bool loading;
        private static readonly HashSet<string> reportedFailures = new(StringComparer.Ordinal);

        internal static IList<Entry> Entries => entries.AsReadOnly();
        internal static string DirectoryPath => Path.Combine(ExplorerCore.ExplorerFolder, "Aircraft");

        internal static Entry FindByDefinition(object definition)
            => entries.FirstOrDefault(e => ReferenceEquals(e.Definition, definition));

        internal static Entry FindByKey(string key)
            => key == null ? null : entries.FirstOrDefault(e => string.Equals(e.RegisteredKey, key, StringComparison.Ordinal));

        internal static void Initialize()
        {
            if (patchInstalled) return;
            encyclopediaType = FindType("Encyclopedia");
            aircraftType = FindType("AircraftDefinition");
            if (encyclopediaType == null || aircraftType == null) return;
            MethodInfo afterLoad = encyclopediaType.GetMethod("AfterLoad", BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null);
            if (afterLoad == null) throw new MissingMethodException("Encyclopedia.AfterLoad()");
            ExplorerCore.Harmony.Patch(afterLoad, postfix: new HarmonyMethod(typeof(AircraftCatalog), nameof(AfterEncyclopediaLoad)));
            patchInstalled = true;
        }

        internal static void TryLoadAvailable()
        {
            Initialize();
            if (!patchInstalled || loading) return;
            try
            {
                object encyclopedia = encyclopediaType.GetProperty("i", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
                if (encyclopedia != null && GetLookup() != null)
                    LoadFor(encyclopedia);
            }
            catch (Exception ex)
            {
                ExplorerCore.LogWarning("Could not load saved aircraft: " + (ex.InnerException?.Message ?? ex.Message));
            }
        }

        private static void AfterEncyclopediaLoad(object __instance)
        {
            try { LoadFor(__instance); }
            catch (Exception ex) { ExplorerCore.LogError("Could not load saved aircraft: " + ex); }
        }

        private static void LoadFor(object encyclopedia)
        {
            if (loading) return;
            loading = true;
            try
            {
                if (!ReferenceEquals(currentEncyclopedia, encyclopedia))
                {
                    AircraftDuplicatorPanel.ClearHangarCopies();
                    foreach (Entry oldEntry in entries) oldEntry.Prefabs?.Destroy();
                    entries.Clear();
                    reportedFailures.Clear();
                    currentEncyclopedia = encyclopedia;
                }

                Directory.CreateDirectory(DirectoryPath);
                foreach (string file in Directory.GetFiles(DirectoryPath, "*.aircraft.xml").OrderBy(p => p, StringComparer.Ordinal))
                {
                    try
                    {
                        XElement root = ReadFile(file);
                        string id = RequiredAttribute(root, "id");
                        ValidateId(id, file);
                        if (entries.Any(e => e.Id == id)) continue;
                        string sourceKey = RequiredAttribute(root, "sourceKey");
                        object source = GetSource(sourceKey);
                        Entry entry = MakeCopy(source, id, sourceKey);
                        try
                        {
                            object sourceParameters = ParametersOf(source);
                            AircraftDataSerializer.Read(root.Element("aircraftData") ?? throw new InvalidDataException("Missing aircraft data."),
                                entry.Definition, entry.Parameters, source, sourceParameters);
                            SetParameters(entry.Definition, entry.Parameters);
                            entry.Prefabs = AircraftPrefabCopies.Create(entry.Parameters, entry.Id);
                            AircraftPrefabSnapshot.Read(root.Element("prefabCopies"), entry.Prefabs, entry.Parameters, entry.Definition);
                            Register(entry, source, encyclopedia);
                            entries.Add(entry);
                        }
                        catch
                        {
                            entry.Prefabs?.Destroy();
                            UnityEngine.Object.Destroy(entry.Definition);
                            UnityEngine.Object.Destroy(entry.Parameters);
                            throw;
                        }
                        reportedFailures.Remove(file);
                        ExplorerCore.Log("Loaded saved aircraft: " + entry.RegisteredKey);
                    }
                    catch (Exception ex)
                    {
                        if (reportedFailures.Add(file))
                            ExplorerCore.LogWarning("Could not load aircraft file '" + Path.GetFileName(file) + "': " + (ex.InnerException?.Message ?? ex.Message));
                    }
                }
            }
            finally { loading = false; }
        }

        internal static Entry Create(object selected, string name)
        {
            if (selected == null || !aircraftType.IsInstanceOfType(selected))
                throw new InvalidOperationException("Select an aircraft.");
            if (string.IsNullOrEmpty(name)) throw new InvalidOperationException("Enter a name.");
            object encyclopedia = GetEncyclopedia();
            IDictionary lookup = GetLookup() ?? throw new InvalidOperationException("Encyclopedia is not ready.");
            Entry selectedEntry = entries.FirstOrDefault(e => ReferenceEquals(e.Definition, selected));
            if (selectedEntry != null)
                throw new InvalidOperationException("Copies of custom aircraft cannot be created.");
            string sourceKey = GetKey(selected);
            object original = GetSource(sourceKey);
            string baseKey = "nuclearexplorer.custom." + MakeSlug(name);
            string key = baseKey;
            for (int suffix = 2; lookup.Contains(key); suffix++) key = baseKey + "." + suffix;

            Entry entry = MakeCopy(selected, Guid.NewGuid().ToString("N"), sourceKey);
            try
            {
                Field(entry.Definition, "unitName").SetValue(entry.Definition, name);
                Field(entry.Definition, "jsonKey").SetValue(entry.Definition, key);
                entry.Prefabs = AircraftPrefabCopies.Create(entry.Parameters, entry.Id);
                // Write first: a serialization failure must not leave a half-registered aircraft.
                WriteEntry(entry, original);
                try { Register(entry, original, encyclopedia); }
                catch { File.Delete(PathFor(entry.Id)); throw; }
                entries.Add(entry);
                return entry;
            }
            catch
            {
                entry.Prefabs?.Destroy();
                UnityEngine.Object.Destroy(entry.Definition);
                UnityEngine.Object.Destroy(entry.Parameters);
                throw;
            }
        }

        internal static void Save(Entry entry)
        {
            RequireManaged(entry);
            object original = GetSource(entry.SourceKey);
            IDictionary lookup = GetLookup();
            string key = GetKey(entry.Definition);
            if (string.IsNullOrEmpty(key) || key.Trim().Length == 0) throw new InvalidOperationException("The aircraft JSON key cannot be empty.");
            if (lookup.Contains(key) && !ReferenceEquals(lookup[key], entry.Definition))
                throw new InvalidOperationException("The aircraft JSON key is already in use: " + key);
            object currentParameters = ParametersOf(entry.Definition);
            if (!ReferenceEquals(currentParameters, entry.Parameters))
                throw new InvalidOperationException("The aircraftParameters reference was changed. Restore the copy's parameters before saving.");
            WriteEntry(entry, original);
            if (!string.Equals(key, entry.RegisteredKey, StringComparison.Ordinal))
            {
                lookup.Remove(entry.RegisteredKey);
                lookup.Add(key, entry.Definition);
                entry.RegisteredKey = key;
            }
            InvalidateAircraftCache(GetEncyclopedia());
        }

        internal static void Delete(Entry entry)
        {
            RequireManaged(entry);
            object encyclopedia = GetEncyclopedia();
            IDictionary lookup = GetLookup();
            IList aircraft = GetList(encyclopedia, "aircraft");
            IList index = GetList(encyclopedia, "IndexLookup");
            Type unitType = FindType("Unit");
            FieldInfo unitDefinition = unitType?.GetField("definition", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (unitType != null && unitDefinition != null)
                foreach (UnityEngine.Object unit in RuntimeHelper.FindObjectsOfTypeAll(unitType))
                    if (unit && ReferenceEquals(unitDefinition.GetValue(unit), entry.Definition))
                        throw new InvalidOperationException("This aircraft is still in use by a unit. Remove that unit before deleting the aircraft.");

            // A failed file deletion must leave the registered aircraft intact.
            File.Delete(PathFor(entry.Id));
            AircraftDuplicatorPanel.RemoveHangarCopy(entry.Definition);
            if (lookup.Contains(entry.RegisteredKey) && ReferenceEquals(lookup[entry.RegisteredKey], entry.Definition))
                lookup.Remove(entry.RegisteredKey);
            aircraft.Remove(entry.Definition);
            // Keep every other network index stable for the lifetime of the current session.
            int indexOfEntry = index.IndexOf(entry.Definition);
            if (indexOfEntry >= 0) index[indexOfEntry] = null;
            FieldInfo massField = encyclopediaType.GetField("massLookup", BindingFlags.NonPublic | BindingFlags.Static);
            (massField?.GetValue(null) as IDictionary)?.Remove(entry.Definition);
            InvalidateAircraftCache(encyclopedia);
            entries.Remove(entry);
            entry.Prefabs?.Destroy();
            UnityEngine.Object.Destroy(entry.Definition);
            UnityEngine.Object.Destroy(entry.Parameters);
        }

        private static Entry MakeCopy(object source, string id, string sourceKey)
        {
            var sourceObject = source as UnityEngine.Object;
            var sourceParameters = ParametersOf(source) as UnityEngine.Object;
            if (!sourceObject || !sourceParameters) throw new InvalidOperationException("Source aircraft has no parameters.");
            UnityEngine.Object definition = UnityEngine.Object.Instantiate(sourceObject);
            if (!definition) throw new InvalidOperationException("Could not copy aircraft definition.");
            UnityEngine.Object parameters = null;
            try
            {
                parameters = UnityEngine.Object.Instantiate(sourceParameters);
                if (!parameters) throw new InvalidOperationException("Could not copy aircraft parameters.");
                SetParameters(definition, parameters);
                return new Entry { Id = id, SourceKey = sourceKey, Definition = definition, Parameters = parameters };
            }
            catch { UnityEngine.Object.Destroy(definition); if (parameters) UnityEngine.Object.Destroy(parameters); throw; }
        }

        private static void Register(Entry entry, object source, object encyclopedia)
        {
            IDictionary lookup = GetLookup() ?? throw new InvalidOperationException("Encyclopedia lookup is not ready.");
            IList aircraft = GetList(encyclopedia, "aircraft");
            IList index = GetList(encyclopedia, "IndexLookup");
            string key = GetKey(entry.Definition);
            if (string.IsNullOrEmpty(key) || key.Trim().Length == 0 || lookup.Contains(key))
                throw new InvalidOperationException("Aircraft key is empty or already in use: " + key);
            Type networkDefinition = FindType("INetworkDefinition");
            PropertyInfo lookupIndex = networkDefinition?.GetProperty("LookupIndex");
            if (lookupIndex == null) throw new MissingMemberException("INetworkDefinition.LookupIndex");
            AircraftDuplicatorPanel.EnsureHangarPatch();
            AircraftSpawnBinding.Initialize();
            try
            {
                lookupIndex.SetValue(entry.Definition, (int?)index.Count, null);
                index.Add(entry.Definition);
                aircraft.Add(entry.Definition);
                lookup.Add(key, entry.Definition);
                entry.Definition.GetType().GetMethod("CacheMass", BindingFlags.Public | BindingFlags.Instance)?.Invoke(entry.Definition, null);
                InvalidateAircraftCache(encyclopedia);
                AircraftDuplicatorPanel.RegisterHangarCopy(source, entry.Definition);
                entry.RegisteredKey = key;
            }
            catch
            {
                AircraftDuplicatorPanel.RemoveHangarCopy(entry.Definition);
                if (lookup.Contains(key) && ReferenceEquals(lookup[key], entry.Definition)) lookup.Remove(key);
                aircraft.Remove(entry.Definition);
                int at = index.IndexOf(entry.Definition);
                if (at >= 0) index.RemoveAt(at);
                throw;
            }
        }

        private static void WriteEntry(Entry entry, object source)
        {
            if (entry.Prefabs == null) throw new InvalidOperationException("Aircraft prefab copies are not available.");
            var values = new Dictionary<string, GameObject>();
            XElement data;
            try
            {
                foreach (string name in AircraftPrefabCopies.FieldNames)
                {
                    FieldInfo field = Field(entry.Parameters, name);
                    GameObject value = field.GetValue(entry.Parameters) as GameObject;
                    GameObject owned = entry.Prefabs.Copy(name);
                    if (value && value != owned)
                        throw new InvalidOperationException(name + " must reference this aircraft's prefab copy or be empty.");
                    values.Add(name, value);
                    field.SetValue(entry.Parameters, value ? entry.Prefabs.PreviousValue(name) : null);
                }
                data = AircraftDataSerializer.Write(entry.Definition, entry.Parameters, source, ParametersOf(source));
            }
            finally
            {
                foreach (var pair in values) Field(entry.Parameters, pair.Key).SetValue(entry.Parameters, pair.Value);
            }
            XElement prefabData = AircraftPrefabSnapshot.Write(entry.Prefabs, entry.Parameters, entry.Definition);
            var document = new XDocument(new XElement("nuclearExplorerAircraft", new XAttribute("version", "1"),
                new XAttribute("id", entry.Id), new XAttribute("sourceKey", entry.SourceKey), data, prefabData));
            Directory.CreateDirectory(DirectoryPath);
            string path = PathFor(entry.Id);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
                    document.Save(writer);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static XElement ReadFile(string path)
        {
            var settings = new XmlReaderSettings { ProhibitDtd = true, XmlResolver = null };
            using (var reader = XmlReader.Create(path, settings))
            {
                XElement root = XDocument.Load(reader).Root;
                if (root == null || root.Name != "nuclearExplorerAircraft" || (string)root.Attribute("version") != "1")
                    throw new InvalidDataException("Unsupported aircraft file.");
                return root;
            }
        }

        private static void ValidateId(string id, string path)
        {
            Guid parsed;
            try { parsed = new Guid(id); }
            catch (FormatException) { throw new InvalidDataException("Invalid aircraft file ID."); }
            if (id.Length != 32 || !string.Equals(parsed.ToString("N"), id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(path), id + ".aircraft.xml", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid aircraft file ID.");
        }
        private static string PathFor(string id) => Path.Combine(DirectoryPath, id + ".aircraft.xml");
        private static string RequiredAttribute(XElement element, string name) => (string)element.Attribute(name) ?? throw new InvalidDataException("Missing " + name);
        private static void RequireManaged(Entry entry) { if (entry == null || !entries.Contains(entry)) throw new InvalidOperationException("Select a created aircraft."); }
        private static object GetSource(string key)
        {
            IDictionary lookup = GetLookup();
            if (lookup == null || !lookup.Contains(key) || !aircraftType.IsInstanceOfType(lookup[key]))
                throw new InvalidOperationException("Source aircraft is unavailable: " + key);
            return lookup[key];
        }
        private static object GetEncyclopedia() => currentEncyclopedia ?? throw new InvalidOperationException("Encyclopedia is not loaded.");
        private static IDictionary GetLookup() => encyclopediaType?.GetField("Lookup", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IDictionary;
        private static IList GetList(object target, string field) => target.GetType().GetField(field, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target) as IList ?? throw new MissingFieldException(target.GetType().FullName, field);
        private static FieldInfo Field(object obj, string name) => obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance) ?? throw new MissingFieldException(obj.GetType().FullName, name);
        private static object ParametersOf(object obj) => Field(obj, "aircraftParameters").GetValue(obj);
        private static void SetParameters(object obj, object value) => Field(obj, "aircraftParameters").SetValue(obj, value);
        private static string GetKey(object obj) => Field(obj, "jsonKey").GetValue(obj) as string;
        private static void InvalidateAircraftCache(object encyclopedia) => encyclopediaType.GetField("aircraftAndVehiclesCache", BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(encyclopedia, null);
        private static Type FindType(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).FirstOrDefault(t => t != null);
        private static string MakeSlug(string value)
        {
            string slug = new string(value.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-').ToArray()).Trim('.', '-', '_');
            return string.IsNullOrEmpty(slug) ? "aircraft" : slug;
        }
    }
}
