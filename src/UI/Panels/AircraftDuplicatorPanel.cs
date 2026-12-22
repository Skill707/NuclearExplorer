using System.Collections;
using System.Reflection;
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
        public override int MinWidth => 420;
        public override int MinHeight => 230;
        public override Vector2 DefaultAnchorMin => new(0.35f, 0.3f);
        public override Vector2 DefaultAnchorMax => new(0.65f, 0.7f);

        private Dropdown aircraftDropdown;
        private InputFieldRef nameInput;
        private Text statusText;
        private readonly List<object> aircraftDefinitions = new();
        private bool refreshing;
        private static readonly List<KeyValuePair<object, object>> hangarCopies = new();
        private static FieldInfo hangarAircraftField;
        private static bool hangarPatchInstalled;

        public AircraftDuplicatorPanel(UIBase owner) : base(owner) { }

        protected override void ConstructPanelContent()
        {
            Text help = UIFactory.CreateLabel(ContentRoot, "Description",
                "Create a registered runtime copy of an aircraft definition.", TextAnchor.MiddleLeft, Color.white, true, 14);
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
                statusText.text = definitions == null
                    ? "Encyclopedia is not loaded yet. Refresh after entering a scene."
                    : $"Loaded {aircraftDefinitions.Count} aircraft definitions. Copies are registered for this game session.";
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

                object source = aircraftDefinitions[selected];
                string newName = nameInput.Text?.Trim();
                if (string.IsNullOrEmpty(newName))
                {
                    statusText.text = "Enter a name for the new aircraft.";
                    return;
                }

                Type definitionType = source.GetType();
                Type encyclopediaType = FindGameType("Encyclopedia");
                object encyclopedia = encyclopediaType?.GetProperty("i", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
                IList definitions = encyclopediaType?.GetField("aircraft", BindingFlags.Public | BindingFlags.Instance)?.GetValue(encyclopedia) as IList;
                IDictionary lookup = encyclopediaType?.GetField("Lookup", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IDictionary;
                if (definitions == null || lookup == null)
                    throw new InvalidOperationException("Encyclopedia is not ready.");

                EnsureHangarPatch();

                string baseKey = "nuclearexplorer.custom." + MakeSlug(newName);
                string jsonKey = baseKey;
                int suffix = 2;
                while (lookup.Contains(jsonKey))
                    jsonKey = baseKey + "." + suffix++;

                UnityEngine.Object duplicate = UnityEngine.Object.Instantiate(source as UnityEngine.Object);
                if (duplicate == null || !definitionType.IsInstanceOfType(duplicate))
                    throw new InvalidOperationException("Unity could not clone this aircraft definition.");

                definitionType.GetField("unitName", BindingFlags.Public | BindingFlags.Instance).SetValue(duplicate, newName);
                definitionType.GetField("jsonKey", BindingFlags.Public | BindingFlags.Instance).SetValue(duplicate, jsonKey);
                definitions.Add(duplicate);

                // Rebuild the game's public lookup and network index lists from the now-extended encyclopedia.
                MethodInfo afterLoad = encyclopediaType.GetMethod("AfterLoad", BindingFlags.NonPublic | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (afterLoad == null)
                    throw new MissingMethodException("Encyclopedia.AfterLoad()");
                afterLoad.Invoke(encyclopedia, null);

                if (!lookup.Contains(jsonKey) || !ReferenceEquals(lookup[jsonKey], duplicate))
                    throw new InvalidOperationException("The game did not add the copy to Encyclopedia.Lookup.");

                hangarCopies.Add(new KeyValuePair<object, object>(source, duplicate));
                int updatedHangars = 0;
                foreach (UnityEngine.Object hangar in RuntimeHelper.FindObjectsOfTypeAll(hangarAircraftField.DeclaringType))
                    if (AddCopiesToHangar(hangar))
                        updatedHangars++;

                RefreshAircraftList();
                statusText.text = $"Registered '{newName}' as {jsonKey}. Added to {updatedHangars} loaded hangars. Available for this game session.";
            }
            catch (Exception ex)
            {
                statusText.text = "Could not register aircraft copy: " + (ex.InnerException?.Message ?? ex.Message);
                ExplorerCore.LogError("Aircraft duplicator failed: " + ex);
            }
        }

        private static void EnsureHangarPatch()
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

        private static string MakeSlug(string value)
        {
            char[] chars = value.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-')
                .ToArray();
            string slug = new string(chars).Trim('.', '-', '_');
            return string.IsNullOrEmpty(slug) ? "aircraft" : slug;
        }
    }
}
