using System.Collections;
using HarmonyLib;
using UnityExplorer.UI;
using UnityExplorer.UI.Panels;
using UniverseLib.UI;
using UniverseLib.UI.Models;

namespace UnityExplorer.Runtime
{
    /// <summary>Adds aircraft copying to Nuclear Option's Encyclopedia card.</summary>
    internal static class EncyclopediaCopyButton
    {
        private static Type aircraftType;
        private static FieldInfo nameLabelField;
        private static FieldInfo browseListField;
        private static FieldInfo indexField;
        private static FieldInfo modeField;
        private static ButtonRef copyButton;
        private static ButtonRef inspectDefinitionButton;
        private static ButtonRef inspectParametersButton;
        private static ButtonRef inspectPrefabButton;
        private static ButtonRef editButton;
        private static Component currentBrowser;
        private static UnityEngine.Object selectedAircraft;
        private static bool installed;

        internal static void Initialize()
        {
            if (installed) return;
            Type browserType = FindType("EncyclopediaBrowser");
            aircraftType = FindType("AircraftDefinition");
            Type unitType = FindType("UnitDefinition");
            if (browserType == null || aircraftType == null || unitType == null) return;

            const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            nameLabelField = browserType.GetField("unitName", fields);
            browseListField = browserType.GetField("browseList", fields);
            indexField = browserType.GetField("index", fields);
            modeField = browserType.GetField("mode", fields);
            MethodInfo display = browserType.GetMethod("DisplayUnitInfo", fields, null, new[] { unitType }, null);
            if (nameLabelField == null || browseListField == null || indexField == null || modeField == null || display == null)
                throw new MissingMemberException("Could not locate the Encyclopedia aircraft card.");

            ExplorerCore.Harmony.Patch(display, postfix: new HarmonyMethod(typeof(EncyclopediaCopyButton), nameof(AfterDisplayUnitInfo)));
            installed = true;

            // Late initialization can happen after the Encyclopedia has already opened.
            foreach (UnityEngine.Object browser in RuntimeHelper.FindObjectsOfTypeAll(browserType))
            {
                var component = browser as Component;
                if (!component || !component.gameObject.activeInHierarchy) continue;
                IList list = browseListField.GetValue(browser) as IList;
                int index = (int)indexField.GetValue(browser);
                if (list != null && index >= 0 && index < list.Count)
                    UpdateButton(component, list[index]);
            }
        }

        private static void AfterDisplayUnitInfo(object __instance, object __0)
        {
            try { UpdateButton(__instance as Component, __0); }
            catch (Exception ex) { ExplorerCore.LogWarning("Could not update Encyclopedia copy button: " + ex); }
        }

        private static void UpdateButton(Component browser, object definition)
        {
            if (!browser) return;
            Component title = nameLabelField.GetValue(browser) as Component;
            RectTransform titleParent = title ? title.transform.parent as RectTransform : null;
            if (!titleParent) return;

            if (copyButton == null || !copyButton.Component || inspectDefinitionButton == null || !inspectDefinitionButton.Component ||
                inspectParametersButton == null || !inspectParametersButton.Component || inspectPrefabButton == null || !inspectPrefabButton.Component ||
                editButton == null || !editButton.Component || !ReferenceEquals(currentBrowser, browser) ||
                copyButton.Component.transform.parent != titleParent)
            {
                if (copyButton != null && copyButton.Component)
                    UnityEngine.Object.Destroy(copyButton.Component.gameObject);
                if (inspectDefinitionButton != null && inspectDefinitionButton.Component)
                    UnityEngine.Object.Destroy(inspectDefinitionButton.Component.gameObject);
                if (inspectParametersButton != null && inspectParametersButton.Component)
                    UnityEngine.Object.Destroy(inspectParametersButton.Component.gameObject);
                if (inspectPrefabButton != null && inspectPrefabButton.Component)
                    UnityEngine.Object.Destroy(inspectPrefabButton.Component.gameObject);
                if (editButton != null && editButton.Component)
                    UnityEngine.Object.Destroy(editButton.Component.gameObject);
                copyButton = CreateCardButton(titleParent, "NuclearExplorer_CreateAircraftCopy", "Copy", -160f, 56f,
                    new Color(0.22f, 0.3f, 0.28f, 0.95f));
                inspectDefinitionButton = CreateCardButton(titleParent, "NuclearExplorer_InspectDefinition", "Inspect D", -104f, 54f,
                    new Color(0.25f, 0.25f, 0.25f, 0.95f));
                inspectParametersButton = CreateCardButton(titleParent, "NuclearExplorer_InspectParameters", "Inspect P", -42f, 60f,
                    new Color(0.25f, 0.25f, 0.25f, 0.95f));
                inspectPrefabButton = CreateCardButton(titleParent, "NuclearExplorer_InspectPrefab", "Inspect Prefab", -42f, 86f,
                    new Color(0.25f, 0.25f, 0.25f, 0.95f));
                // Place the extra button above the card so it does not overlap the title or description.
                ((RectTransform)inspectPrefabButton.Component.transform).anchoredPosition = new Vector2(-42f, 26f);
                editButton = CreateCardButton(titleParent, "NuclearExplorer_DesignerEdit", "Edit", 0f, 84f,
                    new Color(0.25f, 0.25f, 0.25f, 0.95f));
                var editRect = (RectTransform)editButton.Component.transform;
                editRect.anchorMin = editRect.anchorMax = new Vector2(0f, 1f);
                editRect.pivot = new Vector2(0f, 1f);
                editRect.anchoredPosition = new Vector2(32f, -2f);
                copyButton.OnClick += CreateCopy;
                inspectDefinitionButton.OnClick += () => InspectAircraft(false);
                inspectParametersButton.OnClick += () => InspectAircraft(true);
                inspectPrefabButton.OnClick += InspectPrefab;
                editButton.OnClick += EnterDesigner;
                currentBrowser = browser;
            }

            bool isAircraft = definition is UnityEngine.Object asset && asset && aircraftType.IsInstanceOfType(definition)
                && Convert.ToInt32(modeField.GetValue(browser)) == 0;
            selectedAircraft = isAircraft ? (UnityEngine.Object)definition : null;
            copyButton.Component.gameObject.SetActive(isAircraft);
            inspectDefinitionButton.Component.gameObject.SetActive(isAircraft);
            inspectParametersButton.Component.gameObject.SetActive(isAircraft);
            inspectPrefabButton.Component.gameObject.SetActive(isAircraft);
            bool isCopy = isAircraft && AircraftCatalog.FindByDefinition(selectedAircraft) != null;
            editButton.Component.gameObject.SetActive(isCopy);
            copyButton.Component.interactable = isAircraft && AircraftCatalog.FindByDefinition(selectedAircraft) == null;
            copyButton.ButtonText.text = "Copy";
            if (isAircraft)
            {
                copyButton.Component.transform.SetAsLastSibling();
                inspectDefinitionButton.Component.transform.SetAsLastSibling();
                inspectParametersButton.Component.transform.SetAsLastSibling();
                inspectPrefabButton.Component.transform.SetAsLastSibling();
                editButton.Component.transform.SetAsLastSibling();
            }
        }

        private static void EnterDesigner()
        {
            if (!currentBrowser || !selectedAircraft) return;
            try
            {
                IList list = browseListField.GetValue(currentBrowser) as IList;
                int index = (int)indexField.GetValue(currentBrowser);
                if (list == null || index < 0 || index >= list.Count || !ReferenceEquals(list[index], selectedAircraft))
                    throw new InvalidOperationException("The displayed aircraft changed. Select it again.");
                AircraftCatalog.Entry entry = AircraftCatalog.FindByDefinition(selectedAircraft)
                    ?? throw new InvalidOperationException("Designer Mode is available for aircraft copies only.");
                EncyclopediaDesignerMode.Enter(currentBrowser, entry);
            }
            catch (Exception ex) { ExplorerCore.LogError("Could not enter Designer Mode: " + ex); }
        }

        private static void InspectPrefab()
        {
            if (!currentBrowser || !selectedAircraft) return;
            try
            {
                IList list = browseListField.GetValue(currentBrowser) as IList;
                int index = (int)indexField.GetValue(currentBrowser);
                if (list == null || index < 0 || index >= list.Count || !ReferenceEquals(list[index], selectedAircraft))
                    throw new InvalidOperationException("The displayed aircraft changed. Select it again.");
                GameObject prefab = selectedAircraft.GetType().GetField("unitPrefab", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(selectedAircraft) as GameObject;
                if (!prefab) throw new InvalidOperationException("Aircraft prefab is unavailable.");
                UIManager.ShowMenu = true;
                InspectorManager.Inspect(prefab);
            }
            catch (Exception ex) { ExplorerCore.LogError("Could not inspect aircraft prefab: " + ex); }
        }

        private static ButtonRef CreateCardButton(RectTransform parent, string objectName, string text, float rightOffset, float width, Color color)
        {
            ButtonRef button = UIFactory.CreateButton(parent.gameObject, objectName, text, color);
            button.Component.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            var rect = (RectTransform)button.Component.transform;
            rect.anchorMin = rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(1f, 1f);
            rect.anchoredPosition = new Vector2(rightOffset, -2f);
            rect.sizeDelta = new Vector2(width, 26f);
            button.ButtonText.fontSize = 10;
            button.ButtonText.raycastTarget = false;
            return button;
        }

        private static void InspectAircraft(bool parameters)
        {
            if (!currentBrowser || !selectedAircraft) return;
            try
            {
                IList list = browseListField.GetValue(currentBrowser) as IList;
                int index = (int)indexField.GetValue(currentBrowser);
                if (list == null || index < 0 || index >= list.Count || !ReferenceEquals(list[index], selectedAircraft))
                    throw new InvalidOperationException("The displayed aircraft changed. Select it again.");
                object target = parameters
                    ? selectedAircraft.GetType().GetField("aircraftParameters", BindingFlags.Public | BindingFlags.Instance)?.GetValue(selectedAircraft)
                    : selectedAircraft;
                if (target == null) throw new InvalidOperationException("Aircraft parameters are unavailable.");
                UIManager.ShowMenu = true;
                InspectorManager.Inspect(target);
            }
            catch (Exception ex) { ExplorerCore.LogError("Could not inspect aircraft: " + ex); }
        }

        private static void CreateCopy()
        {
            if (!currentBrowser || !selectedAircraft || copyButton == null || !copyButton.Component) return;
            try
            {
                // Confirm that the card has not changed since the button was updated.
                IList list = browseListField.GetValue(currentBrowser) as IList;
                int index = (int)indexField.GetValue(currentBrowser);
                if (list == null || index < 0 || index >= list.Count || !ReferenceEquals(list[index], selectedAircraft))
                    throw new InvalidOperationException("The displayed aircraft changed. Select it again.");

                string sourceName = selectedAircraft.GetType().GetField("unitName", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(selectedAircraft) as string;
                AircraftDuplicatorPanel duplicator = null;
                if (UIManager.UIPanels.TryGetValue(UIManager.Panels.AircraftDuplicator, out UEPanel panel))
                    duplicator = panel as AircraftDuplicatorPanel;
                string baseName = (string.IsNullOrEmpty(sourceName) ? "Aircraft" : sourceName) + " Copy";
                string name = baseName;
                int suffix = 2;
                while (AircraftCatalog.Entries.Any(entry => string.Equals(
                    entry.Definition.GetType().GetField("unitName", BindingFlags.Public | BindingFlags.Instance)?.GetValue(entry.Definition) as string,
                    name, StringComparison.OrdinalIgnoreCase)))
                    name = baseName + " " + suffix++;

                AircraftCatalog.Entry copy = AircraftCatalog.Create(selectedAircraft, name);
                copyButton.ButtonText.text = "Created";
                ExplorerCore.Log("Created aircraft from Encyclopedia: " + copy.RegisteredKey);
                // Once saved, report creation as successful even if a UI refresh fails.
                try
                {
                    // Keep the current card and index unchanged; the new copy is available when browsing onward.
                    if (!list.Contains(copy.Definition)) list.Add(copy.Definition);
                    duplicator?.OnAircraftCreated(copy);
                }
                catch (Exception ex) { ExplorerCore.LogWarning("Aircraft was created, but refreshing the UI failed: " + ex); }
            }
            catch (Exception ex)
            {
                copyButton.ButtonText.text = "Failed";
                ExplorerCore.LogError("Could not create aircraft from Encyclopedia: " + ex);
            }
        }

        private static Type FindType(string name)
            => AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(name, false)).FirstOrDefault(type => type != null);
    }
}
