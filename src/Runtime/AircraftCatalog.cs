using System.Collections;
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
            internal string StorageDirectory;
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
                // Encyclopedia.i logs an error before the game's asynchronous preload completes.
                if (GetLookup() == null) return;
                object encyclopedia = encyclopediaType.GetProperty("i", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
                if (encyclopedia != null)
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
                    PrefabCatalog.Reset();
                }

                PrefabCatalog.Load();
                Directory.CreateDirectory(DirectoryPath);
                foreach (string directory in Directory.GetDirectories(DirectoryPath).OrderBy(p => p, StringComparer.Ordinal))
                {
                    if (!File.Exists(Path.Combine(directory, AircraftNativeStorage.DefinitionFile))) continue;
                    try
                    {
                        XElement root = AircraftNativeStorage.Read(directory);
                        string id = RequiredAttribute(root, "id");
                        AircraftNativeStorage.ValidateId(id);
                        if (entries.Any(e => e.Id == id)) continue;
                        string sourceKey = RequiredAttribute(root, "sourceKey");
                        object source = GetSource(sourceKey);
                        Entry entry = MakeCopy(source, id, sourceKey);
                        entry.StorageDirectory = directory;
                        try
                        {
                            XElement snapshot = root.Element("prefabCopies");
                            entry.Prefabs = AircraftPrefabCopies.Create(entry.Definition, entry.Parameters, entry.Id);
                            Dictionary<string, UnityEngine.Object> exportedReferences =
                                AircraftPrefabSnapshot.Read(snapshot, entry.Prefabs, entry.Parameters, entry.Definition);
                            object sourceParameters = ParametersOf(source);
                            AircraftDataSerializer.Read(root.Element("aircraftData") ?? throw new InvalidDataException("Missing aircraft data."),
                                entry.Definition, entry.Parameters, source, sourceParameters, exportedReferences);
                            SetParameters(entry.Definition, entry.Parameters);
                            Field(entry.Definition, AircraftPrefabCopies.AircraftField).SetValue(entry.Definition, entry.Prefabs.Copy(AircraftPrefabCopies.AircraftField));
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
                        reportedFailures.Remove(directory);
                        ExplorerCore.Log("Loaded saved aircraft: " + entry.RegisteredKey);
                    }
                    catch (Exception ex)
                    {
                        if (reportedFailures.Add(directory))
                            ExplorerCore.LogWarning("Could not load aircraft folder '" + Path.GetFileName(directory) + "': " + (ex.InnerException?.Message ?? ex.Message));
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
                entry.StorageDirectory = AircraftNativeStorage.CreateDirectoryPath(DirectoryPath, name, entry.Id);
                Field(entry.Definition, "unitName").SetValue(entry.Definition, name);
                Field(entry.Definition, "jsonKey").SetValue(entry.Definition, key);
                entry.Prefabs = AircraftPrefabCopies.Create(entry.Definition, entry.Parameters, entry.Id);
                AssignPrefabHash(entry, encyclopedia);
                // Write first: a serialization failure must not leave a half-registered aircraft.
                WriteEntry(entry, original);
                try { Register(entry, original, encyclopedia); }
                catch { AircraftNativeStorage.Delete(entry.StorageDirectory); throw; }
                entries.Add(entry);
                AircraftBlendExporter.Start(entry);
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

        internal static object SourceDefinition(Entry entry) => GetSource(entry.SourceKey);

        internal static void AddGameResourceBaselines(AircraftDataSerializer.Context context)
        {
            object encyclopedia = GetEncyclopedia();
            IList originals = GetList(encyclopedia, "aircraft");
            foreach (object definition in originals)
            {
                if (!(definition is UnityEngine.Object asset) || !asset || FindByDefinition(definition) != null) continue;
                string key = GetKey(definition);
                if (string.IsNullOrEmpty(key)) continue;
                string path = "game-aircraft/" + Uri.EscapeDataString(key);
                AircraftDataSerializer.AddPrefabBaseline(context, definition, path + "/definition");
                object parameters = ParametersOf(definition);
                if (parameters != null) AircraftDataSerializer.AddPrefabBaseline(context, parameters, path + "/parameters");
                GameObject prefab = Field(definition, AircraftPrefabCopies.AircraftField).GetValue(definition) as GameObject;
                if (prefab) AircraftPrefabSnapshot.CollectBaseline(prefab.transform, path + "/prefab", context);
            }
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
            GameObject templatePrefab = entry.Prefabs?.Copy(AircraftPrefabCopies.AircraftField);
            Component templateUnit = templatePrefab && unitType != null ? templatePrefab.GetComponent(unitType) : null;
            if (unitType != null && unitDefinition != null)
                foreach (UnityEngine.Object unit in RuntimeHelper.FindObjectsOfTypeAll(unitType))
                    if (unit && !ReferenceEquals(unit, templateUnit) && ReferenceEquals(unitDefinition.GetValue(unit), entry.Definition))
                        throw new InvalidOperationException("This aircraft is still in use by a unit. Remove that unit before deleting the aircraft.");

            // A failed file deletion must leave the registered aircraft intact.
            AircraftNativeStorage.Delete(entry.StorageDirectory);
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
            AssignPrefabHash(entry, encyclopedia);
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

        private static void AssignPrefabHash(Entry entry, object encyclopedia)
        {
            Type identityType = FindType("Mirage.NetworkIdentity") ?? throw new TypeLoadException("Mirage.NetworkIdentity");
            Type unitDefinitionType = FindType("UnitDefinition") ?? throw new TypeLoadException("UnitDefinition");
            PropertyInfo prefabHash = identityType.GetProperty("PrefabHash", BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingMemberException("Mirage.NetworkIdentity.PrefabHash");
            FieldInfo unitPrefab = unitDefinitionType.GetField("unitPrefab", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingFieldException("UnitDefinition.unitPrefab");
            GameObject prefab = entry.Prefabs?.Copy(AircraftPrefabCopies.AircraftField);
            Component identity = prefab ? prefab.GetComponent(identityType) : null;
            if (!identity) throw new InvalidOperationException("The aircraft prefab has no network identity.");

            int hash = NetworkPrefabHash(entry.Id);
            if (hash == 0) throw new InvalidOperationException("The aircraft network hash cannot be zero.");
            foreach (string listName in new[] { "aircraft", "vehicles", "missiles", "buildings", "ships", "scenery", "otherUnits" })
                foreach (object definition in GetList(encyclopedia, listName))
                {
                    if (definition == null || ReferenceEquals(definition, entry.Definition)) continue;
                    GameObject otherPrefab = unitPrefab.GetValue(definition) as GameObject;
                    Component other = otherPrefab ? otherPrefab.GetComponent(identityType) : null;
                    if (other && other != identity && (int)prefabHash.GetValue(other, null) == hash)
                        throw new InvalidOperationException("Aircraft network hash conflicts with another prefab: " + hash);
                }
            prefabHash.SetValue(identity, hash, null);
        }

        internal static int NetworkPrefabHash(string id)
        {
            if (string.IsNullOrEmpty(id)) throw new InvalidDataException("Aircraft ID is missing.");
            uint value = 2166136261u;
            unchecked
            {
                foreach (char c in "NuclearExplorer:" + id.ToLowerInvariant()) value = (value ^ c) * 16777619u;
            }
            return unchecked((int)value);
        }

        private static void WriteEntry(Entry entry, object source)
        {
            if (entry.Prefabs == null) throw new InvalidOperationException("Aircraft prefab copies are not available.");
            var values = new Dictionary<string, GameObject>();
            XElement data;
            try
            {
                foreach (string name in entry.Prefabs.Names.Where(name => !AircraftPrefabCopies.IsExport(name)))
                {
                    object owner = AircraftPrefabCopies.Owner(entry.Definition, entry.Parameters, name);
                    FieldInfo field = Field(owner, name);
                    GameObject value = field.GetValue(owner) as GameObject;
                    GameObject owned = entry.Prefabs.Copy(name);
                    if (name == AircraftPrefabCopies.AircraftField && (!value || value != owned))
                        throw new InvalidOperationException("The aircraft prefab must reference its own copy.");
                    values.Add(name, value);
                    if (value && value == owned) field.SetValue(owner, entry.Prefabs.PreviousValue(name));
                }
                data = AircraftDataSerializer.Write(entry.Definition, entry.Parameters, source, ParametersOf(source), entry.Prefabs);
            }
            finally
            {
                foreach (var pair in values)
                {
                    object owner = AircraftPrefabCopies.Owner(entry.Definition, entry.Parameters, pair.Key);
                    Field(owner, pair.Key).SetValue(owner, pair.Value);
                }
            }
            XElement prefabData = AircraftPrefabSnapshot.Write(entry.Prefabs, entry.Parameters, entry.Definition);
            AircraftNativeStorage.Write(entry.StorageDirectory, entry.Id, entry.SourceKey, data, prefabData);
        }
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
