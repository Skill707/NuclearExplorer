using System.Collections;
using System.Reflection;
using UnityExplorer.Runtime;
using UniverseLib.UI;
using UniverseLib.UI.Models;

namespace UnityExplorer.UI.Panels
{
    /// <summary>
    /// Creates a runtime copy of an existing Nuclear Option aircraft definition.
    /// </summary>
    public class AircraftDuplicatorPanel : UEPanel
    {
        public override string Name => "Aircraft Duplicator";
        public override UIManager.Panels PanelType => UIManager.Panels.AircraftDuplicator;
        public override int MinWidth => 500;
        public override int MinHeight => 340;
        public override Vector2 DefaultAnchorMin => new(0.35f, 0.3f);
        public override Vector2 DefaultAnchorMax => new(0.65f, 0.7f);

        private Dropdown createdDropdown;
        private Dropdown prefabDropdown;
        private Text statusText;
        private readonly List<AircraftCatalog.Entry> createdAircraft = new();
        private readonly List<GameObject> exportedPrefabs = new();
        private bool refreshing;
        private AircraftCatalog.Entry pendingDelete;
        private float pendingDeleteUntil;
        private static readonly List<KeyValuePair<object, object>> hangarCopies = new();
        private static FieldInfo hangarAircraftField;
        private static bool hangarPatchInstalled;

        public AircraftDuplicatorPanel(UIBase owner) : base(owner) { }

        protected override void ConstructPanelContent()
        {
            GameObject createdRow = UIFactory.CreateHorizontalGroup(ContentRoot, "CreatedRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleLeft);
            UIFactory.CreateLabel(createdRow, "CreatedLabel", "Created aircraft", TextAnchor.MiddleLeft, Color.white, true, 14);
            GameObject createdObject = UIFactory.CreateDropdown(createdRow, "CreatedDropdown", out createdDropdown,
                "Select created aircraft", 14, _ => { pendingDelete = null; RefreshPrefabs(); });
            UIFactory.SetLayoutElement(createdObject, minHeight: 26, flexibleWidth: 999);

            GameObject inspectRow = UIFactory.CreateHorizontalGroup(ContentRoot, "InspectRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleCenter);
            ButtonRef inspectDefinition = UIFactory.CreateButton(inspectRow, "InspectDefinition", "Inspect definition");
            inspectDefinition.OnClick += () => InspectCreated(false);
            ButtonRef inspectParameters = UIFactory.CreateButton(inspectRow, "InspectParameters", "Inspect parameters");
            inspectParameters.OnClick += () => InspectCreated(true);
            ButtonRef inspectPrefab = UIFactory.CreateButton(inspectRow, "InspectPrefab", "Inspect prefab");
            inspectPrefab.OnClick += InspectCreatedPrefab;
            UIFactory.SetLayoutElement(inspectDefinition.Component.gameObject, minHeight: 28);
            UIFactory.SetLayoutElement(inspectParameters.Component.gameObject, minHeight: 28);
            UIFactory.SetLayoutElement(inspectPrefab.Component.gameObject, minHeight: 28);

            GameObject prefabRow = UIFactory.CreateHorizontalGroup(ContentRoot, "PrefabRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleCenter);
            GameObject prefabObject = UIFactory.CreateDropdown(prefabRow, "ExportedPrefabDropdown", out prefabDropdown,
                "Select exported prefab", 14, _ => { });
            UIFactory.SetLayoutElement(prefabObject, minHeight: 28, flexibleWidth: 999);
            ButtonRef inspectExport = UIFactory.CreateButton(prefabRow, "InspectExportedPrefab", "Inspect");
            inspectExport.OnClick += () => UseExportedPrefab(false);
            ButtonRef copyExport = UIFactory.CreateButton(prefabRow, "CopyExportedPrefab", "Copy reference");
            copyExport.OnClick += () => UseExportedPrefab(true);
            ButtonRef saveExports = UIFactory.CreateButton(prefabRow, "SaveExportedPrefabs", "Save prefabs");
            saveExports.OnClick += SaveSharedPrefabs;
            UIFactory.SetLayoutElement(inspectExport.Component.gameObject, minHeight: 28);
            UIFactory.SetLayoutElement(copyExport.Component.gameObject, minHeight: 28);
            UIFactory.SetLayoutElement(saveExports.Component.gameObject, minHeight: 28);

            GameObject manageRow = UIFactory.CreateHorizontalGroup(ContentRoot, "ManageRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleCenter);
            ButtonRef save = UIFactory.CreateButton(manageRow, "SaveAircraft", "Save changes", new Color(0.2f, 0.38f, 0.25f));
            save.OnClick += SaveCreated;
            ButtonRef delete = UIFactory.CreateButton(manageRow, "DeleteAircraft", "Delete aircraft", new Color(0.45f, 0.2f, 0.2f));
            delete.OnClick += DeleteCreated;
            UIFactory.SetLayoutElement(save.Component.gameObject, minHeight: 28);
            UIFactory.SetLayoutElement(delete.Component.gameObject, minHeight: 28);

            statusText = UIFactory.CreateLabel(ContentRoot, "Status", "", TextAnchor.UpperLeft,
                Color.white, true, 13);
            UIFactory.SetLayoutElement(statusText.gameObject, minHeight: 48, flexibleHeight: 1);
            RefreshAircraftList();
        }

        public override void SetActive(bool active)
        {
            bool wasEnabled = Enabled;
            base.SetActive(active);
            if (active && !wasEnabled && createdDropdown != null)
                RefreshAircraftList();
        }

        private static Type FindGameType(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(name, false);
                if (type != null)
                    return type;
            }
            return null;
        }

        private void RefreshAircraftList()
        {
            if (createdDropdown == null || refreshing)
                return;

            refreshing = true;
            try
            {
                AircraftCatalog.TryLoadAvailable();
                RefreshCreatedList();
                statusText.text = $"Loaded {createdAircraft.Count} saved aircraft copies.";
            }
            catch (Exception ex)
            {
                statusText.text = "Could not read the aircraft list: " + ex.Message;
            }
            finally
            {
                refreshing = false;
            }
        }

        internal void OnAircraftCreated(AircraftCatalog.Entry entry)
        {
            RefreshAircraftList();
            SelectCreated(entry);
            statusText.text = "Created and saved " + entry.RegisteredKey;
        }

        private void RefreshCreatedList()
        {
            if (createdDropdown == null) return;
            AircraftCatalog.Entry selected = SelectedCreated();
            createdAircraft.Clear();
            createdAircraft.AddRange(AircraftCatalog.Entries);
            var names = new List<string> { "Select created aircraft" };
            names.AddRange(createdAircraft.Select(e => GetString(e.Definition, "unitName", "Aircraft") + " [" + e.RegisteredKey + "]"));
            createdDropdown.ClearOptions();
            createdDropdown.AddOptions(names);
            createdDropdown.value = selected == null ? 0 : createdAircraft.IndexOf(selected) + 1;
            createdDropdown.RefreshShownValue();
            RefreshPrefabs();
        }

        private AircraftCatalog.Entry SelectedCreated()
        {
            if (createdDropdown == null) return null;
            int index = createdDropdown.value - 1;
            return index >= 0 && index < createdAircraft.Count ? createdAircraft[index] : null;
        }

        internal static void RefreshSharedPrefabs()
        {
            var panel = UIManager.GetPanel<AircraftDuplicatorPanel>(UIManager.Panels.AircraftDuplicator);
            panel?.RefreshPrefabs();
        }

        private void RefreshPrefabs()
        {
            if (prefabDropdown == null) return;
            GameObject selected = SelectedPrefab();
            exportedPrefabs.Clear();
            exportedPrefabs.AddRange(PrefabCatalog.Prefabs);
            var names = new List<string> { "Select exported prefab" };
            names.AddRange(exportedPrefabs.Select(prefab => prefab.name));
            prefabDropdown.ClearOptions();
            prefabDropdown.AddOptions(names);
            prefabDropdown.value = selected ? exportedPrefabs.IndexOf(selected) + 1 : 0;
            prefabDropdown.RefreshShownValue();
        }

        private GameObject SelectedPrefab()
        {
            int index = prefabDropdown == null ? -1 : prefabDropdown.value - 1;
            return index >= 0 && index < exportedPrefabs.Count ? exportedPrefabs[index] : null;
        }

        private void UseExportedPrefab(bool copy)
        {
            GameObject prefab = SelectedPrefab();
            if (!prefab) { statusText.text = "Select an exported prefab first."; return; }
            if (copy)
            {
                ClipboardPanel.Copy(prefab);
                statusText.text = "Prefab copied. Paste it into a field, then select Save changes.";
            }
            else InspectorManager.Inspect(prefab);
        }

        private void SaveSharedPrefabs()
        {
            try { PrefabCatalog.Save(); statusText.text = "Saved shared prefabs."; }
            catch (Exception ex) { statusText.text = "Could not save prefabs: " + (ex.InnerException?.Message ?? ex.Message); ExplorerCore.LogError(ex); }
        }

        private void SelectCreated(AircraftCatalog.Entry entry)
        {
            int index = createdAircraft.IndexOf(entry);
            createdDropdown.value = index + 1;
            createdDropdown.RefreshShownValue();
        }

        private void InspectCreated(bool parameters)
        {
            AircraftCatalog.Entry entry = SelectedCreated();
            if (entry == null) { statusText.text = "Select a created aircraft first."; return; }
            InspectorManager.Inspect(parameters ? entry.Parameters : entry.Definition);
            statusText.text = "Edit fields in Inspector, then select Save changes.";
        }

        private void InspectCreatedPrefab()
        {
            AircraftCatalog.Entry entry = SelectedCreated();
            if (entry == null) { statusText.text = "Select a created aircraft first."; return; }
            GameObject prefab = entry.Prefabs?.Copy(AircraftPrefabCopies.AircraftField);
            if (!prefab) { statusText.text = "Aircraft prefab is unavailable."; return; }
            InspectorManager.Inspect(prefab);
            statusText.text = "Edit the prefab in Inspector, then select Save changes.";
        }

        private void SaveCreated()
        {
            try
            {
                AircraftCatalog.Entry entry = SelectedCreated();
                AircraftCatalog.Save(entry);
                RefreshAircraftList();
                SelectCreated(entry);
                statusText.text = "Saved " + entry.RegisteredKey;
            }
            catch (Exception ex) { statusText.text = "Could not save: " + (ex.InnerException?.Message ?? ex.Message); ExplorerCore.LogError(ex); }
        }

        private void DeleteCreated()
        {
            try
            {
                AircraftCatalog.Entry entry = SelectedCreated();
                if (entry == null) { statusText.text = "Select a created aircraft first."; return; }
                if (!ReferenceEquals(entry, pendingDelete) || Time.realtimeSinceStartup > pendingDeleteUntil)
                {
                    pendingDelete = entry;
                    pendingDeleteUntil = Time.realtimeSinceStartup + 5f;
                    statusText.text = "Click Delete aircraft again within 5 seconds to delete " + entry.RegisteredKey;
                    return;
                }
                string key = entry.RegisteredKey;
                AircraftCatalog.Delete(entry);
                pendingDelete = null;
                RefreshAircraftList();
                statusText.text = "Deleted " + key;
            }
            catch (Exception ex) { pendingDelete = null; statusText.text = "Could not delete: " + (ex.InnerException?.Message ?? ex.Message); ExplorerCore.LogError(ex); }
        }

        internal static void EnsureHangarPatch()
        {
            if (hangarPatchInstalled)
                return;
            Type hangarType = FindGameType("Hangar");
            Type airbaseType = FindGameType("Airbase");
            if (hangarType == null || airbaseType == null)
                throw new InvalidOperationException("Airbase or Hangar type not found.");
            hangarAircraftField = hangarType.GetField("availableAircraft", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo addHangar = airbaseType.GetMethod("AddHangar", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { hangarType }, null);
            if (hangarAircraftField == null || addHangar == null || !hangarAircraftField.FieldType.IsArray)
                throw new InvalidOperationException("Cannot find the game's hangar aircraft list.");
            MethodInfo prefix = typeof(AircraftDuplicatorPanel).GetMethod(nameof(BeforeAddHangar), BindingFlags.NonPublic | BindingFlags.Static);
            ExplorerCore.Harmony.Patch(addHangar, new HarmonyLib.HarmonyMethod(prefix));
            hangarPatchInstalled = true;
        }

        internal static void RegisterHangarCopy(object source, object copy)
        {
            EnsureHangarPatch();
            hangarCopies.Add(new KeyValuePair<object, object>(source, copy));
            foreach (UnityEngine.Object hangar in RuntimeHelper.FindObjectsOfTypeAll(hangarAircraftField.DeclaringType))
                AddCopiesToHangar(hangar);
        }

        internal static void ClearHangarCopies()
        {
            foreach (var pair in hangarCopies.ToArray()) RemoveHangarCopy(pair.Value);
        }

        internal static void RemoveHangarCopy(object copy)
        {
            hangarCopies.RemoveAll(pair => ReferenceEquals(pair.Value, copy));
            if (hangarAircraftField == null) return;
            foreach (UnityEngine.Object hangar in RuntimeHelper.FindObjectsOfTypeAll(hangarAircraftField.DeclaringType))
            {
                if (!hangar) continue;
                Array existing = hangarAircraftField.GetValue(hangar) as Array;
                if (existing == null) continue;
                int count = 0;
                foreach (object aircraft in existing) if (!ReferenceEquals(aircraft, copy)) count++;
                if (count == existing.Length) continue;
                Array updated = Array.CreateInstance(hangarAircraftField.FieldType.GetElementType(), count);
                int index = 0;
                foreach (object aircraft in existing) if (!ReferenceEquals(aircraft, copy)) updated.SetValue(aircraft, index++);
                hangarAircraftField.SetValue(hangar, updated);
            }
        }

        private static void BeforeAddHangar(object __0)
        {
            try { AddCopiesToHangar(__0); }
            catch (Exception ex) { ExplorerCore.LogError("Could not add aircraft copies to hangar: " + ex); }
        }

        private static bool AddCopiesToHangar(object hangar)
        {
            if (hangar == null)
                return false;
            Array existing = hangarAircraftField.GetValue(hangar) as Array;
            if (existing == null)
                return false;
            List<object> additions = new();
            foreach (KeyValuePair<object, object> pair in hangarCopies)
            {
                bool hasSource = false, hasCopy = false;
                foreach (object aircraft in existing)
                {
                    if (ReferenceEquals(aircraft, pair.Key)) hasSource = true;
                    if (ReferenceEquals(aircraft, pair.Value)) hasCopy = true;
                }
                if (hasSource && !hasCopy && !additions.Contains(pair.Value))
                    additions.Add(pair.Value);
            }
            if (additions.Count == 0)
                return false;
            Array updated = Array.CreateInstance(hangarAircraftField.FieldType.GetElementType(), existing.Length + additions.Count);
            Array.Copy(existing, updated, existing.Length);
            for (int i = 0; i < additions.Count; i++)
                updated.SetValue(additions[i], existing.Length + i);
            hangarAircraftField.SetValue(hangar, updated);
            return true;
        }

        private static string GetString(object target, string fieldName, string fallback)
        {
            object value = target?.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);
            return string.IsNullOrEmpty(value as string) ? fallback : (string)value;
        }

    }
}
