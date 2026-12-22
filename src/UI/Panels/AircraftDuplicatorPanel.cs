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

        private Dropdown aircraftDropdown;
        private Dropdown createdDropdown;
        private InputFieldRef nameInput;
        private Text statusText;
        private readonly List<object> aircraftDefinitions = new();
        private readonly List<AircraftCatalog.Entry> createdAircraft = new();
        private bool refreshing;
        private AircraftCatalog.Entry pendingDelete;
        private float pendingDeleteUntil;
        private static readonly List<KeyValuePair<object, object>> hangarCopies = new();
        private static FieldInfo hangarAircraftField;
        private static bool hangarPatchInstalled;

        public AircraftDuplicatorPanel(UIBase owner) : base(owner) { }

        protected override void ConstructPanelContent()
        {
            Text help = UIFactory.CreateLabel(ContentRoot, "Description",
                "Create, edit and save aircraft copies. Changes are saved with Save.", TextAnchor.MiddleLeft, Color.white, true, 14);
            UIFactory.SetLayoutElement(help.gameObject, minHeight: 28, flexibleHeight: 0);

            GameObject aircraftRow = UIFactory.CreateHorizontalGroup(ContentRoot, "AircraftRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleLeft);
            UIFactory.CreateLabel(aircraftRow, "AircraftLabel", "Source aircraft", TextAnchor.MiddleLeft,
                Color.white, true, 14);
            GameObject dropdownObject = UIFactory.CreateDropdown(aircraftRow, "AircraftDropdown",
                out aircraftDropdown, "Select aircraft", 14, OnAircraftChanged);
            UIFactory.SetLayoutElement(dropdownObject, minHeight: 26, flexibleWidth: 999);

            GameObject nameRow = UIFactory.CreateHorizontalGroup(ContentRoot, "NameRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleLeft);
            UIFactory.CreateLabel(nameRow, "NameLabel", "New aircraft name", TextAnchor.MiddleLeft,
                Color.white, true, 14);
            nameInput = UIFactory.CreateInputField(nameRow, "NameInput", "Name for the copy");
            UIFactory.SetLayoutElement(nameInput.Component.gameObject, minHeight: 26, flexibleWidth: 999);

            GameObject buttonRow = UIFactory.CreateHorizontalGroup(ContentRoot, "ButtonRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleCenter);
            ButtonRef refresh = UIFactory.CreateButton(buttonRow, "RefreshAircraft", "Refresh aircraft list");
            refresh.OnClick += RefreshAircraftList;
            ButtonRef duplicate = UIFactory.CreateButton(buttonRow, "DuplicateAircraft", "Create registered copy",
                new Color(0.2f, 0.38f, 0.25f));
            duplicate.OnClick += CreateDuplicate;
            UIFactory.SetLayoutElement(refresh.Component.gameObject, minHeight: 28, minWidth: 145);
            UIFactory.SetLayoutElement(duplicate.Component.gameObject, minHeight: 28, minWidth: 170);

            GameObject createdRow = UIFactory.CreateHorizontalGroup(ContentRoot, "CreatedRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleLeft);
            UIFactory.CreateLabel(createdRow, "CreatedLabel", "Created aircraft", TextAnchor.MiddleLeft, Color.white, true, 14);
            GameObject createdObject = UIFactory.CreateDropdown(createdRow, "CreatedDropdown", out createdDropdown,
                "Select created aircraft", 14, _ => { pendingDelete = null; });
            UIFactory.SetLayoutElement(createdObject, minHeight: 26, flexibleWidth: 999);

            GameObject inspectRow = UIFactory.CreateHorizontalGroup(ContentRoot, "InspectRow", true, false,
                true, true, 4, new Vector4(4, 3, 4, 3), default, TextAnchor.MiddleCenter);
            ButtonRef inspectDefinition = UIFactory.CreateButton(inspectRow, "InspectDefinition", "Inspect definition");
            inspectDefinition.OnClick += () => InspectCreated(false);
            ButtonRef inspectParameters = UIFactory.CreateButton(inspectRow, "InspectParameters", "Inspect parameters");
            inspectParameters.OnClick += () => InspectCreated(true);
            UIFactory.SetLayoutElement(inspectDefinition.Component.gameObject, minHeight: 28);
            UIFactory.SetLayoutElement(inspectParameters.Component.gameObject, minHeight: 28);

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
            if (active && !wasEnabled && aircraftDropdown != null)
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
            if (aircraftDropdown == null || refreshing)
                return;

            refreshing = true;
            try
            {
                AircraftCatalog.TryLoadAvailable();
                int previousIndex = aircraftDropdown.value - 1;
                object previous = previousIndex >= 0 && previousIndex < aircraftDefinitions.Count
                    ? aircraftDefinitions[previousIndex] : null;
                aircraftDefinitions.Clear();
                Type encyclopediaType = FindGameType("Encyclopedia");
                object encyclopedia = encyclopediaType?.GetProperty("i", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
                IList definitions = encyclopediaType?.GetField("aircraft", BindingFlags.Public | BindingFlags.Instance)?.GetValue(encyclopedia) as IList;
                List<string> options = new() { "Select aircraft" };
                if (definitions != null)
                {
                    foreach (object definition in definitions)
                    {
                        if (definition == null)
                            continue;
                        aircraftDefinitions.Add(definition);
                        options.Add(GetString(definition, "unitName", "Unnamed aircraft"));
                    }
                }

                aircraftDropdown.ClearOptions();
                aircraftDropdown.AddOptions(options);
                int restoredIndex = previous == null ? -1 : aircraftDefinitions.IndexOf(previous);
                aircraftDropdown.value = restoredIndex + 1;
                aircraftDropdown.RefreshShownValue();
                RefreshCreatedList();
                statusText.text = definitions == null
                    ? "Encyclopedia is not loaded yet. Refresh after entering a scene."
                    : $"Loaded {aircraftDefinitions.Count} aircraft; {createdAircraft.Count} saved copies.";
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

        private void OnAircraftChanged(int index)
        {
            if (refreshing || index <= 0 || index > aircraftDefinitions.Count || nameInput == null)
                return;
            nameInput.Text = GetString(aircraftDefinitions[index - 1], "unitName", "Aircraft") + " Copy";
        }

        private void CreateDuplicate()
        {
            try
            {
                int selected = aircraftDropdown.value - 1;
                if (selected < 0 || selected >= aircraftDefinitions.Count)
                {
                    statusText.text = "Select a source aircraft first.";
                    return;
                }

                string newName = nameInput.Text?.Trim();
                if (string.IsNullOrEmpty(newName))
                {
                    statusText.text = "Enter a name for the new aircraft.";
                    return;
                }

                AircraftCatalog.Entry entry = AircraftCatalog.Create(aircraftDefinitions[selected], newName);
                RefreshAircraftList();
                SelectCreated(entry);
                statusText.text = $"Created and saved '{newName}' ({entry.RegisteredKey}).";
            }
            catch (Exception ex)
            {
                statusText.text = "Could not register aircraft copy: " + (ex.InnerException?.Message ?? ex.Message);
                ExplorerCore.LogError("Aircraft duplicator failed: " + ex);
            }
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
        }

        private AircraftCatalog.Entry SelectedCreated()
        {
            if (createdDropdown == null) return null;
            int index = createdDropdown.value - 1;
            return index >= 0 && index < createdAircraft.Count ? createdAircraft[index] : null;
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
