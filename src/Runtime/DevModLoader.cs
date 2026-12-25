using System.Collections;
using HarmonyLib;

namespace UnityExplorer.Runtime;

/// <summary>Loads raw development bundles produced by Nuclear-Editor.</summary>
internal static class DevModLoader
{
    [Serializable]
    public sealed class Manifest
    {
        public string modName;
        public int schemaVersion;
        public string modVersion;
        public string gameVersion;
        public List<AssetPatch> Patches = new();
        public List<ModOperation> Ops = new();
        public List<AddressableOverride> Addressables = new();
    }

    [Serializable]
    private sealed class DevCodeManifest { public string[] assemblies; }

    [Serializable]
    public sealed class AssetPatch
    {
        public LocationRef GameAsset;
        public string SourceBundle;
        public List<LocationRef> PatchLocations = new();
    }

    [Serializable]
    public sealed class LocationRef
    {
        public string id;
        public AssetReference asset;
        public string hierarchyPath;
        public string componentType;
        public int componentIndex;
        public string memberPath;
    }

    [Serializable]
    public sealed class AssetReference
    {
        public string locator;
        public string name;
        public string type;
    }

    [Serializable]
    public sealed class AddressableOverride
    {
        public string guid;
        public string subObjectName;
        public string subObjectType;
        public AssetReference BundleAsset;
    }

    [Serializable]
    public sealed class ModOperation
    {
        public string opId;
        public string payloadJson;
    }

    [Serializable]
    public sealed class EncyclopediaPayload { public AssetReference[] entries; }

    [Serializable]
    public sealed class HintsPayload { public HintEntry[] hints; }

    [Serializable]
    public sealed class HintEntry { public string type; public string text; }

    [Serializable]
    public sealed class LoadingScreensPayload { public AssetReference[] imagesAssets; }

    [Serializable]
    public sealed class MissionsPayload
    {
        public AssetReference[] MissionAssets;
        public string[] MissionGroups;
    }

    [Serializable]
    public sealed class LegacyHangarPayload
    {
        public AssetReference BundleAsset;
        public string[] Hangars;
    }

    [Serializable]
    public sealed class FindHangarPayload
    {
        public string HangarKey;
        public string[] AircraftNames;
    }

    [Serializable]
    public sealed class AircraftHangarPayload
    {
        public string aircraftJsonKey;
        public HangarTarget[] hangars;
    }

    [Serializable]
    public sealed class HangarTarget { public string hangarUnitJsonKey; public string[] hangarNames; }

    [Serializable]
    public sealed class WeaponHardpointPayload
    {
        public string weaponJsonKey;
        public AircraftTarget[] aircraft;
    }

    [Serializable]
    public sealed class WeaponManagerPayload
    {
        public AssetReference bundleAsset;
        public WeaponManagerTarget[] weaponManagers;
    }

    [Serializable]
    public sealed class WeaponManagerTarget
    {
        public AssetReference gameAsset;
        public int[] hardpointSetIndices;
    }

    [Serializable]
    public sealed class AircraftTarget { public string aircraftJsonKey; public int[] hardpointIndices; }

    private sealed class LoadedMod
    {
        public string Path;
        public long LastWriteUtcTicks;
        public AssetBundle Bundle;
        public Manifest Manifest;
        public readonly List<UnityEngine.Object> RegisteredDefinitions = new();
        public readonly List<AddedEntry> AddedEntries = new();
    }

    private sealed class AddedEntry
    {
        public IList List;
        public object Value;
    }

    private sealed class HangarRule
    {
        public string UnitKey;
        public string HangarName;
        public object Aircraft;
    }

    private sealed class NamedHangarRule
    {
        public string UnitKey;
        public string HangarName;
        public string AircraftName;
    }

    private sealed class HintData
    {
        public string Type;
        public string Text;
    }

    private sealed class AppliedValue
    {
        public object Target;
        public string MemberPath;
        public object OriginalValue;
        public object ReplacementValue;
        public bool BundlePatch;
    }

    private static readonly List<LoadedMod> loadedMods = new();
    private static readonly List<AppliedValue> appliedValues = new();
    private static Type encyclopediaType;
    private static bool patchInstalled;
    private static bool reloading;
    private static bool reloadQueued;
    private static bool encyclopediaReloadPending;
    private static float nextScanTime;
    private static string observedFileSignature;
    private static string failedFileSignature;
    private static float fileSignatureStableSince;
    private static object currentEncyclopedia;
    private static readonly List<HangarRule> pendingHangars = new();
    private static readonly List<NamedHangarRule> pendingNamedHangars = new();
    private static readonly List<HintData> pendingHints = new();
    private static readonly List<UnityEngine.Object> pendingLoadingImages = new();
    private static readonly Dictionary<string, object> missionGroups = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, UnityEngine.Object> addressableAssets = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> loadedCodeHashes = new(StringComparer.OrdinalIgnoreCase);
    private static MethodInfo jsonDeserializeMethod;

    private const string BundleExtension = ".nxmodbundle";
    private const string ManifestAssetName = "patch_manifest";

    internal static string DirectoryPath => Path.Combine(ExplorerCore.ExplorerFolder, "DevMods");

    internal static void Initialize()
    {
        if (patchInstalled) return;
        encyclopediaType = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("Encyclopedia", false)).FirstOrDefault(t => t != null);
        MethodInfo afterLoad = encyclopediaType?.GetMethod("AfterLoad", BindingFlags.Instance | BindingFlags.NonPublic,
            null, Type.EmptyTypes, null);
        if (afterLoad == null) throw new MissingMethodException("Encyclopedia.AfterLoad()");
        ExplorerCore.Harmony.Patch(afterLoad, postfix: new HarmonyMethod(typeof(DevModLoader), nameof(AfterEncyclopediaLoad)));
        Type airbaseType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Airbase", false)).FirstOrDefault(t => t != null);
        MethodInfo addHangar = airbaseType?.GetMethod("AddHangar", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (addHangar != null)
            ExplorerCore.Harmony.Patch(addHangar, prefix: new HarmonyMethod(typeof(DevModLoader), nameof(BeforeAddHangar)));
        InstallOptionalHooks();
#if BIE5
        try { DevAddressables.Initialize(); }
        catch (Exception ex) { ExplorerCore.LogWarning("Dev addressables initialization failed: " + ex); }
#endif
        Directory.CreateDirectory(DirectoryPath);
        patchInstalled = true;
    }

    private static void InstallOptionalHooks()
    {
        Type hintDisplayType = ResolveType("HintsTipsDisplay");
        MethodInfo readHints = hintDisplayType?.GetMethod("ReadHints", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (readHints != null)
            ExplorerCore.Harmony.Patch(readHints, postfix: new HarmonyMethod(typeof(DevModLoader), nameof(AfterReadHints)));

        Type missionGroupType = ResolveType("NuclearOption.SavedMission.MissionGroup");
        Type resourceGroupType = missionGroupType?.GetNestedType("ResourceGroup", BindingFlags.Public | BindingFlags.NonPublic);
        ConstructorInfo resourceGroupConstructor = resourceGroupType?.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(ctor =>
            {
                ParameterInfo[] parameters = ctor.GetParameters();
                return parameters.Length == 2 && parameters[0].ParameterType == typeof(string);
            });
        if (resourceGroupConstructor != null)
            ExplorerCore.Harmony.Patch(resourceGroupConstructor, postfix: new HarmonyMethod(typeof(DevModLoader), nameof(AfterMissionGroupCreated)));

        Type loadingScreenType = ResolveType("LoadingScreen");
        MethodInfo onEnable = loadingScreenType?.GetMethod("OnEnable", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (onEnable != null)
            ExplorerCore.Harmony.Patch(onEnable, postfix: new HarmonyMethod(typeof(DevModLoader), nameof(AfterLoadingScreenEnabled)));
    }

    internal static void Update()
    {
        if (!patchInstalled || currentEncyclopedia == null || reloading || reloadQueued || Time.unscaledTime < nextScanTime) return;
        nextScanTime = Time.unscaledTime + 0.5f;
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            var paths = Directory.GetFiles(DirectoryPath, "*" + BundleExtension, SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            string signature = string.Join("|", paths.Select(path =>
            {
                FileInfo file = new FileInfo(path);
                return path + ":" + file.Length + ":" + file.LastWriteTimeUtc.Ticks;
            }).ToArray());
            if (!string.Equals(signature, observedFileSignature, StringComparison.Ordinal))
            {
                observedFileSignature = signature;
                fileSignatureStableSince = Time.unscaledTime;
                failedFileSignature = null;
            }
            bool changed = paths.Length != loadedMods.Count || paths.Any(path =>
            {
                var loaded = loadedMods.FirstOrDefault(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase));
                return loaded == null || File.GetLastWriteTimeUtc(path).Ticks != loaded.LastWriteUtcTicks;
            });
            if ((changed || encyclopediaReloadPending) && !string.Equals(signature, failedFileSignature, StringComparison.Ordinal) &&
                Time.unscaledTime - fileSignatureStableSince >= 1.5f)
            {
                if (paths.Length == 0 && loadedMods.Count == 0) Reload();
                else
                {
                    reloadQueued = true;
                    DevModStatus.Show("Updating dev mod...");
                    RuntimeHelper.StartCoroutine(ReloadWithStatus());
                }
            }
        }
        catch (Exception ex) { ExplorerCore.LogWarning("Dev mod scan failed: " + ex); }
    }

    private static IEnumerator ReloadWithStatus()
    {
        yield return null;
        try
        {
            Reload();
            DevModStatus.Show("Dev mod updated", duration: 3f);
        }
        catch (Exception ex)
        {
            failedFileSignature = observedFileSignature;
            ExplorerCore.LogWarning("Dev mod update failed: " + ex);
            DevModStatus.Show(ex.Message.StartsWith("Mod code changed.", StringComparison.Ordinal)
                ? "Mod code changed - restart game" : "Dev mod update failed - see log", error: true, duration: 8f);
        }
        finally { reloadQueued = false; }
    }

    private static void AfterEncyclopediaLoad(object __instance)
    {
        if (reloading) return;
        currentEncyclopedia = __instance;
#if BIE5
        try { DevAddressables.Initialize(); }
        catch (Exception ex) { ExplorerCore.LogWarning("Dev addressables initialization failed: " + ex); }
#endif
        encyclopediaReloadPending = true;
    }

    private static void Reload()
    {
        if (reloading) return;
        reloading = true;
        var replacements = new List<LoadedMod>();
        var newApplied = new List<AppliedValue>();
        var previousApplied = new List<AppliedValue>(appliedValues);
        var definitionChanges = new List<Action>();
        try
        {
            foreach (string path in Directory.GetFiles(DirectoryPath, "*" + BundleExtension, SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                long writeTicks = File.GetLastWriteTimeUtc(path).Ticks;
                var bundle = AssetBundle.LoadFromFile(path);
                if (!bundle) throw new InvalidDataException("Unity could not open dev bundle " + Path.GetFileName(path));
                try
                {
                    TextAsset text = bundle.LoadAsset<TextAsset>(ManifestAssetName);
                    if (!text) throw new InvalidDataException("Bundle has no patch_manifest: " + Path.GetFileName(path));
                    Manifest manifest = DeserializeJson<Manifest>(text.text);
                    if (manifest == null || IsBlank(manifest.modName))
                        throw new InvalidDataException("Invalid manifest in " + Path.GetFileName(path));
                    if (manifest.schemaVersion > 4)
                        throw new InvalidDataException("Unsupported dev manifest schema " + manifest.schemaVersion);
                    LoadModCode(bundle);
                    ExplorerCore.Log("Dev manifest " + manifest.modName + ": " + (manifest.Ops?.Count ?? 0) + " ops, " +
                        (manifest.Patches?.Count ?? 0) + " patches, " + (manifest.Addressables?.Count ?? 0) + " addressables.");
                    replacements.Add(new LoadedMod { Path = path, LastWriteUtcTicks = writeTicks, Bundle = bundle, Manifest = manifest });
                }
                catch { bundle.Unload(true); throw; }
            }

            foreach (LoadedMod mod in replacements)
                ApplyPatches(mod, replacements, newApplied);

            var previousIndices = new Dictionary<string, int>(StringComparer.Ordinal);
            var previousDefinitions = new Dictionary<string, UnityEngine.Object>(StringComparer.Ordinal);
            IList currentIndex = GetList(currentEncyclopedia, "IndexLookup");
            foreach (LoadedMod old in loadedMods)
            foreach (UnityEngine.Object definition in old.RegisteredDefinitions)
            {
                string key = GetStringMember(definition, "jsonKey");
                int slot = currentIndex.IndexOf(definition);
                if (!IsBlank(key) && slot >= 0) previousIndices[key] = slot;
                if (!IsBlank(key) && definition.GetType().Name == "AircraftDefinition") previousDefinitions[key] = definition;
            }
            RemoveRegistrations(currentEncyclopedia, loadedMods);
            RestoreValues(appliedValues, preserveBundlePatches: true);
            RegisterDefinitions(currentEncyclopedia, replacements, previousIndices, previousDefinitions, definitionChanges);
            AircraftCatalog.InvalidateAircraftCache(currentEncyclopedia);
            ApplyOperations(replacements, newApplied);
            ApplyPendingRulesToCurrentHangars(newApplied);
            Dictionary<string, UnityEngine.Object> newAddressableAssets = BuildAddressableAssets(replacements);
            RefreshActiveAircraftViews(loadedMods, replacements);
            // All references used by the registered definitions and prefabs are now resident.
            // Unload(false) releases the bundle file so Unity Editor can overwrite the dev output.
            foreach (LoadedMod old in loadedMods)
            {
                if (old.Bundle) old.Bundle.Unload(false);
                old.Bundle = null;
            }
            foreach (LoadedMod current in replacements)
            {
                if (current.Bundle) current.Bundle.Unload(false);
                current.Bundle = null;
            }
            appliedValues.Clear();
            appliedValues.AddRange(newApplied);
            addressableAssets.Clear();
            foreach (var entry in newAddressableAssets) addressableAssets.Add(entry.Key, entry.Value);
            loadedMods.Clear();
            loadedMods.AddRange(replacements);
            replacements.Clear();
            encyclopediaReloadPending = false;
            ExplorerCore.Log("Loaded " + loadedMods.Count + " NuclearEditor dev mod bundle(s), " + pendingHangars.Count + " hangar rules.");
        }
        catch
        {
            RestoreValues(newApplied);
            try { RemoveRegistrations(currentEncyclopedia, replacements); }
            catch (Exception cleanupError) { ExplorerCore.LogError("Dev mod candidate cleanup failed: " + cleanupError); }
            for (int i = definitionChanges.Count - 1; i >= 0; i--) definitionChanges[i]();
            foreach (LoadedMod candidate in replacements)
                if (candidate.Bundle) candidate.Bundle.Unload(true);
            try
            {
                if (loadedMods.Count > 0 && currentEncyclopedia != null)
                {
                    RegisterExistingDefinitions(currentEncyclopedia, loadedMods);
                    AircraftCatalog.InvalidateAircraftCache(currentEncyclopedia);
                    var restoredValues = new List<AppliedValue>();
                    ApplyOperations(loadedMods, restoredValues);
                    ApplyPendingRulesToCurrentHangars(restoredValues);
                    foreach (AppliedValue previous in previousApplied)
                        if (previous.Target != null && (!(previous.Target is UnityEngine.Object target) || target))
                            TrySetMember(previous.Target, previous.MemberPath, previous.ReplacementValue);
                    appliedValues.Clear();
                    appliedValues.AddRange(previousApplied);
                    appliedValues.AddRange(restoredValues);
                }
            }
            catch (Exception restoreError) { ExplorerCore.LogError("Dev mod rollback failed: " + restoreError); }
            throw;
        }
        finally { reloading = false; }
    }

    internal static bool TryGetAddressableAsset(string guid, out UnityEngine.Object asset)
        => addressableAssets.TryGetValue(guid ?? string.Empty, out asset) && asset;

    private static void LoadModCode(AssetBundle bundle)
    {
        TextAsset text = bundle.LoadAsset<TextAsset>("nx_code_manifest");
        if (!text) return;
        DevCodeManifest manifest = JsonUtility.FromJson<DevCodeManifest>(text.text);
        foreach (string path in manifest?.assemblies ?? new string[0])
        {
            TextAsset code = bundle.LoadAsset<TextAsset>(path);
            if (!code) throw new InvalidDataException("Mod assembly missing from bundle: " + path);
            byte[] bytes = code.bytes;
            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(bytes));
            string name = Path.GetFileName(path);
            if (loadedCodeHashes.TryGetValue(name, out string existing))
            {
                if (existing != hash) throw new InvalidOperationException("Mod code changed. Restart the game to load " + name);
                continue;
            }
            string assemblyName = name.EndsWith(".nxcode.bytes", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - ".nxcode.bytes".Length) : name;
            if (AppDomain.CurrentDomain.GetAssemblies().Any(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Mod assembly name is already loaded: " + assemblyName);
            Assembly loaded = Assembly.Load(bytes);
            if (!string.Equals(loaded.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Mod assembly name does not match: " + assemblyName);
            loadedCodeHashes.Add(name, hash);
            ExplorerCore.Log("Loaded dev mod code: " + assemblyName);
        }
    }

    internal static string[] GetAddressableGuids() => addressableAssets.Keys.ToArray();

    private static Dictionary<string, UnityEngine.Object> BuildAddressableAssets(List<LoadedMod> mods)
    {
        var assets = new Dictionary<string, UnityEngine.Object>(StringComparer.OrdinalIgnoreCase);
        foreach (LoadedMod mod in mods)
        foreach (AddressableOverride entry in mod.Manifest.Addressables ?? new List<AddressableOverride>())
        {
            if (entry == null || IsBlank(entry.guid) || entry.BundleAsset == null) continue;
            UnityEngine.Object asset = ResolveBundleAsset(mod, entry.BundleAsset);
            if (!asset) continue;
            if (!IsBlank(entry.subObjectName) && !string.Equals(asset.name, entry.subObjectName, StringComparison.Ordinal))
            {
                Type subObjectType = ResolveType(entry.subObjectType);
                UnityEngine.Object[] bundleObjects = null;
                if (mod.Bundle) bundleObjects = subObjectType == null ? mod.Bundle.LoadAllAssets() : mod.Bundle.LoadAllAssets(subObjectType);
                UnityEngine.Object subObject = bundleObjects?.FirstOrDefault(candidate => candidate && string.Equals(candidate.name, entry.subObjectName, StringComparison.Ordinal));
                if (subObject) asset = subObject;
            }
            if (!assets.ContainsKey(entry.guid)) assets.Add(entry.guid, asset);
            else ExplorerCore.LogWarning("Duplicate dev addressable GUID: " + entry.guid);
        }
        return assets;
    }

    private static void RegisterDefinitions(object encyclopedia, List<LoadedMod> mods, Dictionary<string, int> previousIndices,
        Dictionary<string, UnityEngine.Object> previousDefinitions, List<Action> definitionChanges)
    {
        if (encyclopedia == null) throw new InvalidOperationException("Encyclopedia is not ready.");
        int registeredCount = 0;
        IDictionary lookup = GetStaticDictionary("Encyclopedia", "Lookup");
        IDictionary weaponLookup = GetStaticDictionary("Encyclopedia", "WeaponLookup");
        IList index = GetList(encyclopedia, "IndexLookup");
        foreach (LoadedMod mod in mods)
        foreach (ModOperation operation in mod.Manifest.Ops ?? new List<ModOperation>())
        {
            ExplorerCore.Log("Dev mod " + mod.Manifest.modName + " manifest op: " + (operation?.opId ?? "<null>"));
            if (operation?.opId != "OpAddToEncyclopedia" || string.IsNullOrEmpty(operation.payloadJson)) continue;
            EncyclopediaPayload payload = DeserializeJson<EncyclopediaPayload>(operation.payloadJson);
            ExplorerCore.Log("Dev mod " + mod.Manifest.modName + " encyclopedia entries: " + (payload?.entries?.Length ?? 0));
            foreach (AssetReference reference in payload?.entries ?? new AssetReference[0])
            {
                UnityEngine.Object asset = ResolveBundleAsset(mod, reference);
                if (!asset)
                {
                    ExplorerCore.LogWarning("Dev mod " + mod.Manifest.modName + " definition asset not found in bundle: " + reference?.locator);
                    continue;
                }
                object definition = asset;
                string key = GetStringMember(definition, "jsonKey");
                if (IsBlank(key)) throw new InvalidDataException("Mod definition has no jsonKey: " + asset.name);
                if (previousDefinitions.TryGetValue(key, out UnityEngine.Object stable) && stable && stable.GetType() == asset.GetType())
                {
                    CopyAircraftDefinition(asset, stable, definitionChanges);
                    asset = stable;
                }
                IDictionary dictionary = asset.GetType().Name == "WeaponMount" ? weaponLookup : lookup;
                if (dictionary == null || dictionary.Contains(key)) throw new InvalidDataException("Duplicate or unavailable definition key: " + key);
                string listName = DefinitionListName(asset.GetType().Name);
                GetList(encyclopedia, listName).Add(asset);
                if (asset.GetType().Name == "WeaponMount")
                    asset.GetType().GetMethod("Initialize", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(asset, null);
                else
                    asset.GetType().GetMethod("CacheMass", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(asset, null);
                dictionary.Add(key, asset);
                PropertyInfo lookupIndex = ResolveType("INetworkDefinition")?.GetProperty("LookupIndex")
                    ?? throw new MissingMemberException("INetworkDefinition.LookupIndex");
                int slot = previousIndices.TryGetValue(key, out int previousSlot) && previousSlot < index.Count && index[previousSlot] == null
                    ? previousSlot : index.Count;
                lookupIndex.SetValue(asset, (int?)slot, null);
                if (slot == index.Count) index.Add(asset); else index[slot] = asset;
                mod.RegisteredDefinitions.Add(asset);
                registeredCount++;
            }
        }
        ExplorerCore.Log("Registered " + registeredCount + " dev definition(s) from " + mods.Count + " bundle(s).");
    }

    private static void CopyAircraftDefinition(UnityEngine.Object source, UnityEngine.Object target, List<Action> undo)
    {
        for (Type type = source.GetType(); type != null && type != typeof(ScriptableObject); type = type.BaseType)
        foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (field.IsStatic || field.IsInitOnly || field.IsNotSerialized ||
                (!field.IsPublic && !field.IsDefined(typeof(SerializeField), true))) continue;
            object oldValue = field.GetValue(target);
            object newValue = field.GetValue(source);
            undo.Add(() => field.SetValue(target, oldValue));
            field.SetValue(target, ReferenceEquals(newValue, source) ? target : newValue);
        }

        GameObject prefab = GetMember(target, "unitPrefab") as GameObject;
        Type unitType = ResolveType("Unit");
        FieldInfo definitionField = unitType == null ? null : FindField(unitType, "definition");
        if (prefab && definitionField != null)
            foreach (Component unit in prefab.GetComponentsInChildren(unitType, true))
                if (ReferenceEquals(definitionField.GetValue(unit), source))
                {
                    Component captured = unit;
                    undo.Add(() => { if (captured) definitionField.SetValue(captured, source); });
                    definitionField.SetValue(unit, target);
                }
    }

    private static void ApplyOperations(List<LoadedMod> mods, List<AppliedValue> applied)
    {
        pendingHangars.Clear();
        pendingNamedHangars.Clear();
        pendingHints.Clear();
        pendingLoadingImages.Clear();
        IDictionary lookup = GetStaticDictionary("Encyclopedia", "Lookup");
        IDictionary weaponLookup = GetStaticDictionary("Encyclopedia", "WeaponLookup");
        foreach (LoadedMod mod in mods)
        foreach (ModOperation operation in mod.Manifest.Ops ?? new List<ModOperation>())
        {
            if (string.IsNullOrEmpty(operation?.payloadJson)) continue;
            if (operation.opId == "OpAddAircraftToHangars")
            {
                AircraftHangarPayload payload = DeserializeJson<AircraftHangarPayload>(operation.payloadJson);
                if (payload == null || lookup == null || !lookup.Contains(payload.aircraftJsonKey))
                {
                    ExplorerCore.LogWarning("Dev hangar operation could not find aircraft jsonKey '" + payload?.aircraftJsonKey + "' in Encyclopedia.Lookup.");
                    continue;
                }
                object aircraft = lookup[payload.aircraftJsonKey];
                foreach (HangarTarget target in payload.hangars ?? new HangarTarget[0])
                    foreach (string name in target?.hangarNames ?? new string[0])
                        if (!IsBlank(target?.hangarUnitJsonKey) && !IsBlank(name))
                            pendingHangars.Add(new HangarRule { UnitKey = target.hangarUnitJsonKey, HangarName = CleanHangarName(name), Aircraft = aircraft });
            }
            else if (operation.opId == "OpAddWeaponToHardpoint")
            {
                WeaponHardpointPayload payload = DeserializeJson<WeaponHardpointPayload>(operation.payloadJson);
                if (payload == null || weaponLookup == null || !weaponLookup.Contains(payload.weaponJsonKey) || lookup == null) continue;
                object weapon = weaponLookup[payload.weaponJsonKey];
                foreach (AircraftTarget target in payload.aircraft ?? new AircraftTarget[0])
                {
                    if (target == null || !lookup.Contains(target.aircraftJsonKey)) continue;
                    object aircraft = lookup[target.aircraftJsonKey];
                    object prefab = GetMember(aircraft, "unitPrefab");
                    object manager = FindComponentInChildren(prefab, "WeaponManager");
                    Array sets = GetMember(manager, "hardpointSets") as Array;
                    foreach (int slot in target.hardpointIndices ?? new int[0])
                    {
                        if (sets == null || slot < 0 || slot >= sets.Length) continue;
                        object set = sets.GetValue(slot);
                        object optionsValue = GetMember(set, "weaponOptions");
                        IList options = optionsValue as IList;
                        if (options != null && !options.Contains(weapon))
                        {
                            options.Add(weapon);
                            mod.AddedEntries.Add(new AddedEntry { List = options, Value = weapon });
                        }
                    }
                }
            }
            else if (operation.opId == "OpAddWeaponMountToWeaponManager")
            {
                WeaponManagerPayload payload = DeserializeJson<WeaponManagerPayload>(operation.payloadJson);
                UnityEngine.Object weapon = ResolveBundleAsset(mod, payload?.bundleAsset);
                if (!weapon) continue;
                foreach (WeaponManagerTarget target in payload.weaponManagers ?? new WeaponManagerTarget[0])
                {
                    UnityEngine.Object managerAsset = ResolveGameAsset(target?.gameAsset);
                    object manager = managerAsset is Component component ? component : FindComponentInChildren(managerAsset, "WeaponManager");
                    Array sets = GetMember(manager, "hardpointSets") as Array;
                    foreach (int slot in target?.hardpointSetIndices ?? new int[0])
                    {
                        if (sets == null || slot < 0 || slot >= sets.Length) continue;
                        object set = sets.GetValue(slot);
                        if (GetMember(set, "weaponOptions") is IList options && !options.Contains(weapon))
                        {
                            options.Add(weapon);
                            mod.AddedEntries.Add(new AddedEntry { List = options, Value = weapon });
                        }
                    }
                }
            }
            else if (operation.opId == "OpAddHints")
            {
                HintsPayload payload = DeserializeJson<HintsPayload>(operation.payloadJson);
                foreach (HintEntry hint in payload?.hints ?? new HintEntry[0])
                    if (!IsBlank(hint?.text))
                        pendingHints.Add(new HintData { Type = mod.Manifest.modName + " - " + (IsBlank(hint.type) ? "Did you know?" : hint.type), Text = hint.text });
            }
            else if (operation.opId == "OpAddLoadingScreens")
            {
                LoadingScreensPayload payload = DeserializeJson<LoadingScreensPayload>(operation.payloadJson);
                foreach (AssetReference reference in payload?.imagesAssets ?? new AssetReference[0])
                {
                    UnityEngine.Object image = ResolveBundleAsset(mod, reference);
                    if (image && image.GetType().Name == "Sprite" && !pendingLoadingImages.Contains(image))
                        pendingLoadingImages.Add(image);
                }
            }
            else if (operation.opId == "OpAddMissions")
            {
                MissionsPayload payload = DeserializeJson<MissionsPayload>(operation.payloadJson);
                ApplyMissions(mod, payload, applied);
            }
            else if (operation.opId == "OpAddToHangar")
            {
                LegacyHangarPayload payload = DeserializeJson<LegacyHangarPayload>(operation.payloadJson);
                UnityEngine.Object aircraft = ResolveBundleAsset(mod, payload?.BundleAsset);
                if (aircraft)
                    foreach (string hangar in payload?.Hangars ?? new string[0])
                        AddNamedHangarRule(hangar, aircraft, null);
            }
            else if (operation.opId == "OpFindAircraftToHangar")
            {
                FindHangarPayload payload = DeserializeJson<FindHangarPayload>(operation.payloadJson);
                foreach (string aircraftName in payload?.AircraftNames ?? new string[0])
                    AddNamedHangarRule(payload?.HangarKey, null, aircraftName);
            }
            else if (operation.opId != "OpAddToEncyclopedia")
                ExplorerCore.LogWarning("Unsupported dev mod operation: " + operation.opId);
        }

        Type loadingScreenType = ResolveType("LoadingScreen");
        if (loadingScreenType != null)
            foreach (UnityEngine.Object loadingScreen in Resources.FindObjectsOfTypeAll(loadingScreenType))
                ApplyLoadingImages(loadingScreen, applied);
        Type hangarType = ResolveType("Hangar");
        if (hangarType != null)
            foreach (UnityEngine.Object hangar in Resources.FindObjectsOfTypeAll(hangarType))
                if (hangar is Component component && component.gameObject.scene.IsValid())
                    ApplyHangarRules(hangar, applied);
    }

    private static void ApplyMissions(LoadedMod mod, MissionsPayload payload, List<AppliedValue> applied)
    {
        if (payload?.MissionAssets == null || payload.MissionGroups == null) return;
        var assets = payload.MissionAssets.Select(reference => ResolveBundleAsset(mod, reference)).OfType<TextAsset>().ToArray();
        if (assets.Length == 0) return;
        foreach (string groupName in payload.MissionGroups)
        {
            if (IsBlank(groupName) || !missionGroups.TryGetValue(groupName, out object group)) continue;
            Array oldAssets = GetMember(group, "assets") as Array;
            Array oldNames = GetMember(group, "names") as Array;
            if (oldAssets == null || oldNames == null || oldNames.Length != oldAssets.Length) continue;
            Type keyType = oldNames.GetType().GetElementType();
            ConstructorInfo keyConstructor = keyType?.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(ctor =>
                {
                    ParameterInfo[] parameters = ctor.GetParameters();
                    return parameters.Length == 2 && parameters[0].ParameterType == typeof(string) && parameters[1].ParameterType.IsInstanceOfType(group);
                });
            if (keyConstructor == null) continue;
            var missing = assets.Where(asset => Array.IndexOf(oldAssets, asset) < 0).ToArray();
            if (missing.Length == 0) continue;
            Array nextAssets = Array.CreateInstance(oldAssets.GetType().GetElementType(), oldAssets.Length + missing.Length);
            Array nextNames = Array.CreateInstance(keyType, oldNames.Length + missing.Length);
            Array.Copy(oldAssets, nextAssets, oldAssets.Length);
            Array.Copy(oldNames, nextNames, oldNames.Length);
            for (int i = 0; i < missing.Length; i++)
            {
                nextAssets.SetValue(missing[i], oldAssets.Length + i);
                nextNames.SetValue(keyConstructor.Invoke(new object[] { missing[i].name, group }), oldNames.Length + i);
            }
            SetTracked(group, "assets", nextAssets, applied);
            SetTracked(group, "names", nextNames, applied);
        }
    }

    private static void ApplyLoadingImages(object loadingScreen, List<AppliedValue> applied)
    {
        Array oldImages = GetMember(loadingScreen, "images") as Array;
        if (oldImages == null) return;
        var missing = pendingLoadingImages.Where(image => Array.IndexOf(oldImages, image) < 0).ToArray();
        if (missing.Length == 0) return;
        Array nextImages = Array.CreateInstance(oldImages.GetType().GetElementType(), oldImages.Length + missing.Length);
        Array.Copy(oldImages, nextImages, oldImages.Length);
        for (int i = 0; i < missing.Length; i++) nextImages.SetValue(missing[i], oldImages.Length + i);
        SetTracked(loadingScreen, "images", nextImages, applied);
    }

    private static void SetTracked(object target, string memberPath, object replacement, List<AppliedValue> applied)
    {
        if (!TryGetMember(target, memberPath, out object original) || !TrySetMember(target, memberPath, replacement))
            throw new InvalidOperationException("Could not apply " + memberPath + " on " + target?.GetType().FullName);
        applied.Add(new AppliedValue { Target = target, MemberPath = memberPath, OriginalValue = original, ReplacementValue = replacement });
    }

    private static void AddNamedHangarRule(string hangarKey, object aircraft, string aircraftName)
    {
        if (IsBlank(hangarKey)) return;
        int separator = hangarKey.IndexOf("__", StringComparison.Ordinal);
        if (separator <= 0 || separator + 2 >= hangarKey.Length) return;
        pendingNamedHangars.Add(new NamedHangarRule { UnitKey = hangarKey.Substring(0, separator), HangarName = CleanHangarName(hangarKey.Substring(separator + 2)), AircraftName = aircraftName ?? GetStringMember(aircraft, "Name") });
        if (aircraft != null)
            pendingHangars.Add(new HangarRule { UnitKey = hangarKey.Substring(0, separator), HangarName = CleanHangarName(hangarKey.Substring(separator + 2)), Aircraft = aircraft });
    }

    private static void AfterMissionGroupCreated(object __instance, object[] __args)
    {
        if (__args == null || __args.Length == 0 || !(__args[0] is string name)) return;
        string key = string.Equals(name, "Free Flight", StringComparison.OrdinalIgnoreCase) ? "FreeFlight" : name;
        missionGroups[key] = __instance;
    }

    private static void AfterLoadingScreenEnabled(object __instance)
    {
        try { ApplyLoadingImages(__instance, appliedValues); }
        catch (Exception ex) { ExplorerCore.LogWarning("Dev loading-screen images failed: " + ex); }
    }

    private static void AfterReadHints(object __instance)
    {
        object hintsValue = GetMember(__instance, "listHints");
        if (!(hintsValue is IList hints)) return;
        Type hintType = hintsValue.GetType().GetGenericArguments().FirstOrDefault();
        if (hintType == null) return;
        foreach (HintData hint in pendingHints)
        {
            object entry = Activator.CreateInstance(hintType, true);
            TrySetMember(entry, "id", hints.Count + 1);
            TrySetMember(entry, "type", hint.Type);
            TrySetMember(entry, "text", hint.Text);
            hints.Add(entry);
        }
    }

    private static void RemoveRegistrations(object encyclopedia, List<LoadedMod> mods)
    {
        if (encyclopedia == null) return;
        IDictionary lookup = GetStaticDictionary("Encyclopedia", "Lookup");
        IDictionary weaponLookup = GetStaticDictionary("Encyclopedia", "WeaponLookup");
        IList index = GetList(encyclopedia, "IndexLookup");
        foreach (LoadedMod mod in mods)
        {
        foreach (var entry in mod.AddedEntries)
            entry.List?.Remove(entry.Value);
        mod.AddedEntries.Clear();
        foreach (UnityEngine.Object asset in mod.RegisteredDefinitions)
        {
            string key = GetStringMember(asset, "jsonKey");
            IDictionary dictionary = asset.GetType().Name == "WeaponMount" ? weaponLookup : lookup;
            if (dictionary != null && dictionary.Contains(key) && ReferenceEquals(dictionary[key], asset)) dictionary.Remove(key);
            string listName = DefinitionListName(asset.GetType().Name);
            (encyclopedia.GetType().GetField(listName, BindingFlags.Instance | BindingFlags.Public)?.GetValue(encyclopedia) as IList)?.Remove(asset);
            int position = index.IndexOf(asset);
            if (position >= 0) index[position] = null;
            if (asset.GetType().Name != "WeaponMount")
            {
                object massLookup = encyclopediaType.GetField("massLookup", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
                if (massLookup is IDictionary masses) masses.Remove(asset);
            }
        }
        }
        pendingHangars.Clear();
        pendingNamedHangars.Clear();
    }

    private static void RegisterExistingDefinitions(object encyclopedia, List<LoadedMod> mods)
    {
        IDictionary lookup = GetStaticDictionary("Encyclopedia", "Lookup");
        IDictionary weaponLookup = GetStaticDictionary("Encyclopedia", "WeaponLookup");
        IList index = GetList(encyclopedia, "IndexLookup");
        foreach (LoadedMod mod in mods)
        foreach (UnityEngine.Object asset in mod.RegisteredDefinitions)
        {
            string key = GetStringMember(asset, "jsonKey");
            IDictionary dictionary = asset.GetType().Name == "WeaponMount" ? weaponLookup : lookup;
            if (dictionary == null || dictionary.Contains(key)) continue;
            GetList(encyclopedia, DefinitionListName(asset.GetType().Name)).Add(asset);
            if (asset.GetType().Name == "WeaponMount")
                asset.GetType().GetMethod("Initialize", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(asset, null);
            else
                asset.GetType().GetMethod("CacheMass", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(asset, null);
            dictionary.Add(key, asset);
            PropertyInfo lookupIndex = ResolveType("INetworkDefinition")?.GetProperty("LookupIndex")
                ?? throw new MissingMemberException("INetworkDefinition.LookupIndex");
            int? oldSlot = (int?)lookupIndex.GetValue(asset, null);
            int slot = oldSlot.HasValue && oldSlot.Value >= 0 && oldSlot.Value < index.Count && index[oldSlot.Value] == null
                ? oldSlot.Value : index.Count;
            lookupIndex.SetValue(asset, (int?)slot, null);
            if (slot == index.Count) index.Add(asset); else index[slot] = asset;
        }
    }

    private static void RefreshActiveAircraftViews(List<LoadedMod> previous, List<LoadedMod> replacements)
    {
        var previousKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (LoadedMod mod in previous)
        foreach (UnityEngine.Object definition in mod.RegisteredDefinitions)
        {
            string key = GetStringMember(definition, "jsonKey");
            if (!IsBlank(key)) previousKeys.Add(key);
        }

        var replacementsByKey = new Dictionary<string, UnityEngine.Object>(StringComparer.Ordinal);
        foreach (LoadedMod mod in replacements)
        foreach (UnityEngine.Object definition in mod.RegisteredDefinitions)
        {
            string key = GetStringMember(definition, "jsonKey");
            if (!IsBlank(key) && previousKeys.Contains(key)) replacementsByKey[key] = definition;
        }
        if (replacementsByKey.Count == 0) return;
        RuntimeHelper.StartCoroutine(RefreshActiveAircraftViewsNextFrame(replacementsByKey));
    }

    private static IEnumerator RefreshActiveAircraftViewsNextFrame(Dictionary<string, UnityEngine.Object> replacementsByKey)
    {
        // Match Aircraft Designer: let the current Update finish before removing and respawning its preview.
        yield return null;
        RefreshActiveAircraftViews(replacementsByKey);
    }

    private static void RefreshActiveAircraftViews(Dictionary<string, UnityEngine.Object> replacementsByKey)
    {
        Type browserType = ResolveType("EncyclopediaBrowser");
        if (browserType != null)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo browseListField = browserType.GetField("browseList", flags);
            FieldInfo indexField = browserType.GetField("index", flags);
            MethodInfo removeUnit = browserType.GetMethod("RemoveUnit", flags, null, Type.EmptyTypes, null);
            MethodInfo spawnAircraft = browserType.GetMethods(flags).FirstOrDefault(method => method.Name == "SpawnAircraft" &&
                method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType.IsAssignableFrom(ResolveType("AircraftDefinition")));
            if (browseListField != null && indexField != null && removeUnit != null && spawnAircraft != null)
            {
                foreach (UnityEngine.Object found in RuntimeHelper.FindObjectsOfTypeAll(browserType))
                {
                    if (!(found is Component browser) || !browser || !browser.gameObject.activeInHierarchy) continue;
                    try
                    {
                        IList browseList = browseListField.GetValue(browser) as IList;
                        if (browseList == null) continue;
                        bool selectedChanged = false;
                        UnityEngine.Object selectedReplacement = null;
                        int selectedIndex = Convert.ToInt32(indexField.GetValue(browser));
                        for (int i = 0; i < browseList.Count; i++)
                        {
                            string key = GetStringMember(browseList[i], "jsonKey");
                            if (!replacementsByKey.TryGetValue(key ?? string.Empty, out UnityEngine.Object replacement)) continue;
                            browseList[i] = replacement;
                            if (i == selectedIndex)
                            {
                                selectedChanged = true;
                                selectedReplacement = replacement;
                            }
                        }

                        if (selectedChanged && selectedReplacement)
                        {
                            removeUnit.Invoke(browser, null);
                            spawnAircraft.Invoke(browser, new object[] { selectedReplacement });
                        }
                    }
                    catch (Exception ex)
                    {
                        ExplorerCore.LogWarning("Could not refresh Encyclopedia aircraft preview after dev update: " + (ex.InnerException ?? ex));
                    }
                }
            }
        }

        Type selectionType = ResolveType("AircraftSelectionMenu");
        if (selectionType == null) return;
        const BindingFlags selectionFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        FieldInfo selectedTypeField = selectionType.GetField("selectedType", selectionFlags);
        FieldInfo aircraftSelectionField = selectionType.GetField("aircraftSelection", selectionFlags);
        MethodInfo setSelectedType = selectionType.GetMethods(selectionFlags).FirstOrDefault(method => method.Name == "SetSelectedType" &&
            method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType.Name == "AircraftDefinition");
        if (selectedTypeField == null || aircraftSelectionField == null || setSelectedType == null) return;
        foreach (UnityEngine.Object found in RuntimeHelper.FindObjectsOfTypeAll(selectionType))
        {
            if (!(found is Component menu) || !menu || !menu.gameObject.activeInHierarchy) continue;
            try
            {
                // AircraftSelectionMenu builds its own list when the purchase screen opens.
                // Re-registering the definition does not update that snapshot. SetSelectedType
                // searches this list and immediately spawns its preview, so calling it first
                // leaves selectionIndex at -1 and destroys the preview update.
                IList aircraftSelection = aircraftSelectionField.GetValue(menu) as IList;
                if (aircraftSelection == null) continue;
                for (int i = 0; i < aircraftSelection.Count; i++)
                {
                    string itemKey = GetStringMember(aircraftSelection[i], "jsonKey");
                    if (replacementsByKey.TryGetValue(itemKey ?? string.Empty, out UnityEngine.Object itemReplacement))
                        aircraftSelection[i] = itemReplacement;
                }

                object inventory = selectionType.GetField("aircraftInventoryMenu", selectionFlags)?.GetValue(menu);
                if (inventory != null)
                {
                    Type inventoryType = inventory.GetType();
                    IList buttons = inventoryType.GetField("listAircraftButtons", selectionFlags)?.GetValue(inventory) as IList;
                    if (buttons != null)
                        foreach (object button in buttons)
                        {
                            if (button == null) continue;
                            FieldInfo definitionField = button.GetType().GetField("definition", selectionFlags);
                            string buttonKey = GetStringMember(definitionField?.GetValue(button), "jsonKey");
                            if (definitionField != null && replacementsByKey.TryGetValue(buttonKey ?? string.Empty, out UnityEngine.Object buttonReplacement))
                                definitionField.SetValue(button, buttonReplacement);
                        }
                }

                object selected = selectedTypeField.GetValue(menu);
                string key = GetStringMember(selected, "jsonKey");
                if (replacementsByKey.TryGetValue(key ?? string.Empty, out UnityEngine.Object replacement))
                {
                    // Keep the list slot stable; SetSelectedType can now resolve the new
                    // definition and rebuild the preview using the normal game code path.
                    setSelectedType.Invoke(menu, new object[] { replacement });
                }
                if (inventory != null)
                {
                    Type inventoryType = inventory.GetType();
                    object inventorySelected = inventoryType.GetField("selectedType", selectionFlags)?.GetValue(inventory);
                    string inventoryKey = GetStringMember(inventorySelected, "jsonKey");
                    if (replacementsByKey.TryGetValue(inventoryKey ?? string.Empty, out UnityEngine.Object inventoryReplacement))
                        inventoryType.GetMethod("SetSelectedType", selectionFlags)?.Invoke(inventory, new object[] { inventoryReplacement });
                }
            }
            catch (Exception ex)
            {
                ExplorerCore.LogWarning("Could not refresh aircraft selection preview after dev update: " + (ex.InnerException ?? ex));
            }
        }
    }

    private static void BeforeAddHangar(object __instance, object hangar)
        => ApplyHangarRules(hangar, appliedValues);

    private static void ApplyPendingRulesToCurrentHangars(List<AppliedValue> applied)
    {
        Type hangarType = ResolveType("Hangar");
        if (hangarType == null) return;
        foreach (UnityEngine.Object found in RuntimeHelper.FindObjectsOfTypeAll(hangarType))
        {
            if (!(found is Component hangar) || !hangar || !hangar.gameObject.scene.IsValid()) continue;
            try { ApplyHangarRules(hangar, applied); }
            catch (Exception ex) { ExplorerCore.LogWarning("Could not refresh existing hangar aircraft after dev update: " + ex); }
        }
    }

    private static void ApplyHangarRules(object hangar, List<AppliedValue> applied)
    {
        if (hangar == null) return;
        object unit = GetMember(hangar, "attachedUnit");
        object definition = GetMember(unit, "definition");
        string unitKey = GetStringMember(definition, "jsonKey");
        UnityEngine.Object unitObject = unit as UnityEngine.Object;
        UnityEngine.Object hangarObject = hangar as UnityEngine.Object;
        string unitName = unitObject ? unitObject.name : null;
        string hangarName = CleanHangarName(hangarObject ? hangarObject.name : null);
        foreach (var rule in pendingHangars)
        {
            if ((!string.Equals(unitKey, rule.UnitKey, StringComparison.Ordinal) && !string.Equals(unitName, rule.UnitKey, StringComparison.Ordinal)) ||
                !string.Equals(hangarName, rule.HangarName, StringComparison.OrdinalIgnoreCase)) continue;
            AddAircraftToHangar(hangar, rule.Aircraft, applied);
        }
        foreach (var rule in pendingNamedHangars)
        {
            if ((!string.Equals(unitKey, rule.UnitKey, StringComparison.Ordinal) && !string.Equals(unitName, rule.UnitKey, StringComparison.Ordinal)) ||
                !string.Equals(hangarName, rule.HangarName, StringComparison.OrdinalIgnoreCase) || IsBlank(rule.AircraftName)) continue;
            IList aircraftDefinitions = currentEncyclopedia == null ? null : GetList(currentEncyclopedia, "aircraft");
            object aircraft = aircraftDefinitions?.Cast<object>().FirstOrDefault(item =>
                string.Equals(GetStringMember(item, "Name"), rule.AircraftName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(GetStringMember(item, "name"), rule.AircraftName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(GetStringMember(item, "jsonKey"), rule.AircraftName, StringComparison.OrdinalIgnoreCase));
            if (aircraft != null) AddAircraftToHangar(hangar, aircraft, applied);
        }
    }

    private static void AddAircraftToHangar(object hangar, object aircraft, List<AppliedValue> applied)
    {
        if (aircraft == null) return;
        object available = GetMember(hangar, "availableAircraft");
        if (!(available is Array array) || Array.IndexOf(array, aircraft) >= 0) return;
        Array expanded = Array.CreateInstance(array.GetType().GetElementType(), array.Length + 1);
        Array.Copy(array, expanded, array.Length);
        expanded.SetValue(aircraft, array.Length);
        SetTracked(hangar, "availableAircraft", expanded, applied);
    }

    private static string DefinitionListName(string typeName) => typeName switch
    {
        "AircraftDefinition" => "aircraft", "VehicleDefinition" => "vehicles", "MissileDefinition" => "missiles",
        "BuildingDefinition" => "buildings", "ShipDefinition" => "ships", "SceneryDefinition" => "scenery",
        "WeaponMount" => "weaponMounts", _ => "otherUnits"
    };

    private static object FindComponentInChildren(object prefab, string typeName)
    {
        if (!(prefab is GameObject root)) return null;
        Type componentType = ResolveType(typeName);
        return componentType == null ? null : root.GetComponentInChildren(componentType, true);
    }

    private static IDictionary GetStaticDictionary(string typeName, string memberName)
    {
        Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(typeName, false)).FirstOrDefault(t => t != null);
        return type?.GetField(memberName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) as IDictionary;
    }

    private static IList GetList(object owner, string name)
        => owner?.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(owner) as IList
           ?? throw new MissingFieldException(owner?.GetType().FullName, name);

    private static object GetMember(object owner, string name)
    {
        if (owner == null) return null;
        FieldInfo field = FindField(owner.GetType(), name);
        if (field != null) return field.GetValue(owner);
        return owner.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(owner, null);
    }

    private static string GetStringMember(object owner, string name) => GetMember(owner, name) as string;
    private static bool IsBlank(string value) => string.IsNullOrEmpty(value) || value.Trim().Length == 0;
    private static string CleanHangarName(string value) => value?.Split(new[] { " (" }, 2, StringSplitOptions.None)[0] ?? string.Empty;

    private static void ApplyPatches(LoadedMod owner, List<LoadedMod> mods, List<AppliedValue> applied)
    {
        foreach (AssetPatch patch in owner.Manifest.Patches ?? new List<AssetPatch>())
        {
            if (patch?.GameAsset?.asset == null) continue;
            UnityEngine.Object source = string.IsNullOrEmpty(patch.SourceBundle)
                ? ResolveGameAsset(patch.GameAsset.asset)
                : ResolveBundleAsset(mods.FirstOrDefault(m => string.Equals(m.Bundle.name, patch.SourceBundle, StringComparison.OrdinalIgnoreCase)), patch.GameAsset.asset);
            if (!source) throw new InvalidDataException("Could not resolve patch source " + (patch.GameAsset.asset.name ?? patch.GameAsset.asset.locator));

            foreach (LocationRef location in patch.PatchLocations ?? new List<LocationRef>())
            {
                UnityEngine.Object targetAsset = ResolveBundleAsset(owner, location?.asset);
                UnityEngine.Object target = ResolveLocation(targetAsset, location);
                if (!target || IsBlank(location.memberPath))
                    throw new InvalidDataException("Invalid patch target " + location?.id);
                if (!TryApplyPatchLocation(target, location.memberPath, source, out object original, out object replacement))
                    throw new InvalidOperationException("Could not apply " + location.memberPath + " to " + target.GetType().FullName);
                applied.Add(new AppliedValue { Target = target, MemberPath = location.memberPath, OriginalValue = original, ReplacementValue = replacement, BundlePatch = true });
            }
        }
    }

    private static bool TryApplyPatchLocation(object target, string memberPath, UnityEngine.Object source, out object original, out object replacement)
    {
        original = null;
        replacement = source;
        if (target is Material material && memberPath.StartsWith("materialTexture::", StringComparison.Ordinal))
        {
            string propertyName = memberPath.Substring("materialTexture::".Length);
            if (!(source is Texture texture) || !material.HasProperty(propertyName)) return false;
            original = material.GetTexture(propertyName);
            material.SetTexture(propertyName, texture);
            return true;
        }
        if (target is Renderer renderer && (memberPath.StartsWith("sharedMaterials[", StringComparison.Ordinal) || memberPath.StartsWith("materials[", StringComparison.Ordinal)))
        {
            bool shared = memberPath.StartsWith("sharedMaterials[", StringComparison.Ordinal);
            int start = shared ? "sharedMaterials[".Length : "materials[".Length;
            int close = memberPath.IndexOf(']', start);
            if (close < 0 || !int.TryParse(memberPath.Substring(start, close - start), out int index) || !(source is Material replacementMaterial)) return false;
            Material[] materials = shared ? renderer.sharedMaterials : renderer.materials;
            if (index < 0 || index >= materials.Length) return false;
            original = materials[index];
            materials[index] = replacementMaterial;
            if (shared) renderer.sharedMaterials = materials; else renderer.materials = materials;
            return true;
        }
        if (memberPath == "rendererIndex" || memberPath == "m_RendererIndex")
        {
            if (!TryFindRendererIndex(source, out int rendererIndex) || !TryGetMember(target, "m_RendererIndex", out original)) return false;
            replacement = rendererIndex;
            return TrySetMember(target, "m_RendererIndex", rendererIndex);
        }
        if (memberPath.StartsWith("outputAudioMixerGroup", StringComparison.Ordinal))
        {
            int separator = memberPath.IndexOf("::", StringComparison.Ordinal);
            if (separator < 0 || separator + 2 >= memberPath.Length || !TryGetMember(target, memberPath.Substring(0, separator), out original)) return false;
            MethodInfo findGroups = source.GetType().GetMethod("FindMatchingGroups", new[] { typeof(string) });
            Array groups = findGroups?.Invoke(source, new object[] { memberPath.Substring(separator + 2) }) as Array;
            if (groups == null || groups.Length == 0) return false;
            replacement = groups.GetValue(0);
            return TrySetMember(target, memberPath.Substring(0, separator), replacement);
        }
        if (target is Material targetMaterial && memberPath == "shader" && source is Shader shader)
        {
            original = targetMaterial.shader;
            int queue = GetMaterialInt(targetMaterial, "rawRenderQueue", targetMaterial.renderQueue);
            string renderType = targetMaterial.GetTag("RenderType", false, string.Empty);
            targetMaterial.shader = shader;
            if (queue >= 0) targetMaterial.renderQueue = queue;
            if (renderType == "Transparent" || renderType == "TransparentCutout") targetMaterial.SetOverrideTag("RenderType", renderType);
            return true;
        }
        if (!TryGetMember(target, memberPath, out original) || !CanAssign(original, source)) return false;
        return TrySetMember(target, memberPath, source);
    }

    private static bool TryFindRendererIndex(UnityEngine.Object rendererAsset, out int index)
    {
        index = -1;
        Type graphicsSettings = ResolveType("UnityEngine.Rendering.GraphicsSettings");
        object pipeline = graphicsSettings?.GetProperty("currentRenderPipeline", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
        if (pipeline == null) return false;
        FieldInfo renderersField = FindField(pipeline.GetType(), "m_RendererDataList") ?? FindField(pipeline.GetType(), "m_RendererData");
        Array renderers = renderersField?.GetValue(pipeline) as Array;
        if (renderers == null) return false;
        for (int i = 0; i < renderers.Length; i++)
            if (ReferenceEquals(renderers.GetValue(i), rendererAsset)) { index = i; return true; }
        return false;
    }

    private static UnityEngine.Object ResolveGameAsset(AssetReference reference)
    {
        Type type = ResolveType(reference.type);
        if (type == null) return null;
        if (!string.IsNullOrEmpty(reference.locator))
        {
            UnityEngine.Object byPath = Resources.Load(reference.locator, type);
            if (byPath) return byPath;
        }
        string key = string.IsNullOrEmpty(reference.name) ? reference.locator : reference.name;
        foreach (UnityEngine.Object value in Resources.FindObjectsOfTypeAll(type))
            if (value && string.Equals(value.name, key, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }

    private static UnityEngine.Object ResolveBundleAsset(LoadedMod mod, AssetReference reference)
    {
        if (mod?.Bundle == null || reference == null) return null;
        Type type = ResolveType(reference.type);
        string locator = string.IsNullOrEmpty(reference.locator) ? reference.name : reference.locator;
        if (type == null || string.IsNullOrEmpty(locator)) return null;
        UnityEngine.Object value = mod.Bundle.LoadAsset(locator, type);
        if (value)
        {
            NormalizeBundleAssetShaders(value);
            return value;
        }
        foreach (UnityEngine.Object candidate in mod.Bundle.LoadAllAssets(type))
            if (candidate && string.Equals(candidate.name, reference.name, StringComparison.Ordinal))
            {
                NormalizeBundleAssetShaders(candidate);
                return candidate;
            }
        return null;
    }

    private static void NormalizeBundleAssetShaders(UnityEngine.Object asset)
    {
        try
        {
            if (asset is Material material)
                NormalizeMaterialShader(material);
            else if (asset is GameObject gameObject)
                foreach (Renderer renderer in gameObject.GetComponentsInChildren<Renderer>(true))
                    NormalizeRendererShaders(renderer);
            else if (asset is Renderer renderer)
                NormalizeRendererShaders(renderer);
            else if (asset is Component component)
                foreach (Renderer childRenderer in component.GetComponentsInChildren<Renderer>(true))
                    NormalizeRendererShaders(childRenderer);
        }
        catch (Exception ex) { ExplorerCore.LogWarning("Dev bundle shader normalization failed for " + asset.name + ": " + ex.Message); }
    }

    private static void NormalizeRendererShaders(Renderer renderer)
    {
        foreach (Material material in renderer.sharedMaterials)
            NormalizeMaterialShader(material);
    }

    private static void NormalizeMaterialShader(Material material)
    {
        if (!material || !material.shader) return;
        Shader runtimeShader = Shader.Find(material.shader.name);
        if (!runtimeShader || ReferenceEquals(material.shader, runtimeShader)) return;
        string[] keywords = material.shaderKeywords;
        int renderQueue = GetMaterialInt(material, "rawRenderQueue", material.renderQueue);
        MaterialGlobalIlluminationFlags giFlags = material.globalIlluminationFlags;
        bool enableInstancing = GetMaterialBool(material, "enableInstancing");
        bool doubleSidedGI = GetMaterialBool(material, "doubleSidedGI");
        material.shader = runtimeShader;
        material.shaderKeywords = keywords;
        material.renderQueue = renderQueue;
        material.globalIlluminationFlags = giFlags;
        SetMaterialProperty(material, "enableInstancing", enableInstancing);
        SetMaterialProperty(material, "doubleSidedGI", doubleSidedGI);
    }

    private static int GetMaterialInt(Material material, string name, int fallback)
        => material.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(material, null) is int value ? value : fallback;

    private static bool GetMaterialBool(Material material, string name)
        => material.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(material, null) is bool value && value;

    private static void SetMaterialProperty(Material material, string name, object value)
    {
        PropertyInfo propertyInfo = material.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (propertyInfo?.CanWrite == true) propertyInfo.SetValue(material, value, null);
    }

    private static UnityEngine.Object ResolveLocation(UnityEngine.Object root, LocationRef location)
    {
        if (!root || location == null) return null;
        if (string.IsNullOrEmpty(location.hierarchyPath) && string.IsNullOrEmpty(location.componentType)) return root;
        GameObject gameObject = root as GameObject;
        if (root is Component component) gameObject = component.gameObject;
        if (!gameObject) return null;
        Transform transform = string.IsNullOrEmpty(location.hierarchyPath) ? gameObject.transform : gameObject.transform.Find(location.hierarchyPath);
        if (!transform) return null;
        if (string.IsNullOrEmpty(location.componentType)) return transform.gameObject;
        Type componentType = ResolveType(location.componentType);
        if (componentType == null) return null;
        Component[] components = transform.GetComponents(componentType);
        return location.componentIndex >= 0 && location.componentIndex < components.Length ? components[location.componentIndex] : null;
    }

    private static Type ResolveType(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        Type result = Type.GetType(name);
        if (result != null) return result;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            if ((result = assembly.GetType(name, false)) != null) return result;
        return null;
    }

    private static bool TryGetMember(object target, string path, out object value)
    {
        if (path.StartsWith("outputAudioMixerGroup::", StringComparison.Ordinal))
            path = "outputAudioMixerGroup";
        if (target is Material material && path.StartsWith("materialTexture::", StringComparison.Ordinal))
        {
            string textureProperty = path.Substring("materialTexture::".Length);
            value = material.HasProperty(textureProperty) ? material.GetTexture(textureProperty) : null;
            return material.HasProperty(textureProperty);
        }
        value = target;
        foreach (string segment in path.Split('.'))
        {
            if (value == null) return false;
            string name = segment;
            int index = -1;
            int bracket = segment.IndexOf('[');
            if (bracket >= 0)
            {
                name = segment.Substring(0, bracket);
                int close = segment.IndexOf(']', bracket + 1);
                if (close < 0 || !int.TryParse(segment.Substring(bracket + 1, close - bracket - 1), out index)) return false;
            }
            if (!string.IsNullOrEmpty(name))
            {
                var field = FindField(value.GetType(), name);
                var property = value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field != null) value = field.GetValue(value);
                else if (property != null && property.CanRead) value = property.GetValue(value, null);
                else return false;
            }
            if (index >= 0)
            {
                if (!(value is IList list) || index >= list.Count) return false;
                value = list[index];
            }
        }
        return true;
    }

    private static bool TrySetMember(object target, string path, object newValue)
    {
        if (path.StartsWith("outputAudioMixerGroup::", StringComparison.Ordinal))
            path = "outputAudioMixerGroup";
        if (target is Material material && path.StartsWith("materialTexture::", StringComparison.Ordinal))
        {
            string textureProperty = path.Substring("materialTexture::".Length);
            if (!(newValue is Texture texture) || !material.HasProperty(textureProperty)) return false;
            material.SetTexture(textureProperty, texture);
            return true;
        }
        string[] segments = path.Split('.');
        if (segments.Length == 0) return false;
        object owner = target;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (!TryGetMember(owner, segments[i], out owner)) return false;
        }
        string final = segments[segments.Length - 1];
        int bracket = final.IndexOf('[');
        if (bracket >= 0)
        {
            string memberName = final.Substring(0, bracket);
            int close = final.IndexOf(']', bracket + 1);
            if (close < 0 || !int.TryParse(final.Substring(bracket + 1, close - bracket - 1), out int index)) return false;
            if (owner is Renderer renderer && (memberName == "sharedMaterials" || memberName == "materials"))
            {
                Material[] materials = memberName == "sharedMaterials" ? renderer.sharedMaterials : renderer.materials;
                if (materials == null || index < 0 || index >= materials.Length || !(newValue is Material replacement)) return false;
                materials[index] = replacement;
                if (memberName == "sharedMaterials") renderer.sharedMaterials = materials;
                else renderer.materials = materials;
                return true;
            }
            if (!string.IsNullOrEmpty(memberName) && !TryGetMember(owner, memberName, out owner)) return false;
            if (owner is Array array)
            {
                if (index < 0 || index >= array.Length) return false;
                array.SetValue(newValue, index);
                return true;
            }
            if (!(owner is IList list) || list.IsReadOnly || index < 0 || index >= list.Count) return false;
            list[index] = newValue;
            return true;
        }
        FieldInfo field = FindField(owner.GetType(), final);
        if (field != null) { field.SetValue(owner, newValue); return true; }
        PropertyInfo property = owner.GetType().GetProperty(final, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (property == null || !property.CanWrite) return false;
        property.SetValue(owner, newValue, null);
        return true;
    }

    private static FieldInfo FindField(Type type, string name)
    {
        for (Type current = type; current != null; current = current.BaseType)
        {
            FieldInfo field = current.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (field != null) return field;
        }
        return null;
    }

    private static T DeserializeJson<T>(string json)
    {
        if (jsonDeserializeMethod == null)
        {
            Type convertType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType("Newtonsoft.Json.JsonConvert", false))
                .FirstOrDefault(type => type != null);
            if (convertType == null)
            {
                try { convertType = Assembly.Load("Newtonsoft.Json").GetType("Newtonsoft.Json.JsonConvert", false); }
                catch { }
            }
            if (convertType == null) throw new InvalidOperationException("Newtonsoft.Json.JsonConvert is unavailable.");
            jsonDeserializeMethod = convertType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(method => method.Name == "DeserializeObject" && method.IsGenericMethodDefinition &&
                                          method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == typeof(string));
            if (jsonDeserializeMethod == null) throw new MissingMethodException(convertType.FullName, "DeserializeObject<T>(string)");
        }

        return (T)jsonDeserializeMethod.MakeGenericMethod(typeof(T)).Invoke(null, new object[] { json });
    }

    private static bool CanAssign(object original, object replacement)
    {
        if (replacement == null) return original == null || !original.GetType().IsValueType;
        Type targetType = original?.GetType();
        return targetType == null || targetType.IsInstanceOfType(replacement);
    }

    private static void RestoreAppliedValues() => RestoreValues(appliedValues);

    private static void RestoreValues(List<AppliedValue> values, bool preserveBundlePatches = false)
    {
        for (int i = values.Count - 1; i >= 0; i--)
        {
            AppliedValue value = values[i];
            if (preserveBundlePatches && value.BundlePatch) continue;
            if (value.Target != null && (!(value.Target is UnityEngine.Object unityTarget) || unityTarget))
                TrySetMember(value.Target, value.MemberPath, value.OriginalValue);
        }
        values.Clear();
    }

}
