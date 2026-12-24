using HarmonyLib;
using UniverseLib.UI;
using UniverseLib.UI.Models;

namespace UnityExplorer.Runtime
{
    /// <summary>Opens the designer for the selected custom aircraft in the purchase menu.</summary>
    internal static class AircraftSelectionEditButton
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static Type menuType;
        private static FieldInfo selectedField, titleField;
        private static MethodInfo setSelected;
        private static bool installed;

        internal static void Initialize()
        {
            if (installed) return;
            menuType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AircraftSelectionMenu", false)).FirstOrDefault(t => t != null);
            if (menuType == null) return;
            selectedField = menuType.GetField("selectedType", Flags);
            titleField = menuType.GetField("aircraftName", Flags);
            setSelected = menuType.GetMethod("SetSelectedType", Flags);
            MethodInfo spawn = menuType.GetMethod("SpawnPreview", Flags, null, Type.EmptyTypes, null);
            MethodInfo hide = menuType.GetMethod("HideSelection", Flags, null, Type.EmptyTypes, null);
            MethodInfo destroy = menuType.GetMethod("OnDestroy", Flags, null, Type.EmptyTypes, null);
            if (selectedField == null || titleField == null || setSelected == null || spawn == null || hide == null || destroy == null)
                throw new MissingMemberException("Aircraft selection menu fields or methods are unavailable.");
            ExplorerCore.Harmony.Patch(spawn, postfix: new HarmonyMethod(typeof(AircraftSelectionEditButton), nameof(AfterSpawn)));
            ExplorerCore.Harmony.Patch(hide, prefix: new HarmonyMethod(typeof(AircraftSelectionEditButton), nameof(BeforeHide)));
            ExplorerCore.Harmony.Patch(destroy, prefix: new HarmonyMethod(typeof(AircraftSelectionEditButton), nameof(BeforeHide)));
            installed = true;
            foreach (UnityEngine.Object item in RuntimeHelper.FindObjectsOfTypeAll(menuType))
                if (item is Component menu && menu && menu.gameObject.activeInHierarchy) UpdateButton(menu);
        }

        private static void AfterSpawn(object __instance)
        {
            try { UpdateButton(__instance as Component); }
            catch (Exception ex) { ExplorerCore.LogWarning("Could not update aircraft selection Edit button: " + ex); }
        }

        private static void BeforeHide(object __instance)
        {
            if (ReferenceEquals(EncyclopediaDesignerMode.Preview?.Browser, __instance))
                EncyclopediaDesignerMode.RequestExit();
        }

        private static void UpdateButton(Component menu)
        {
            if (!menu) return;
            Component title = titleField.GetValue(menu) as Component;
            RectTransform parent = title ? title.transform.parent as RectTransform : null;
            if (!parent) return;
            Transform existing = parent.Find("NuclearExplorer_SelectionEdit");
            ButtonRef button;
            if (existing) UnityEngine.Object.Destroy(existing.gameObject);
            button = UIFactory.CreateButton(parent.gameObject, "NuclearExplorer_SelectionEdit", "Edit", new Color(0.25f, 0.25f, 0.25f, 0.95f));
            button.Component.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            var rect = (RectTransform)button.Component.transform;
            rect.anchorMin = rect.anchorMax = new Vector2(1f, 0.5f);
            rect.pivot = new Vector2(1f, 0.5f);
            rect.anchoredPosition = new Vector2(-4f, 0f);
            rect.sizeDelta = new Vector2(56f, 22f);
            button.ButtonText.fontSize = 12;
            button.ButtonText.raycastTarget = false;
            button.OnClick += () => Enter(menu);
            button.Component.gameObject.SetActive(AircraftCatalog.FindByDefinition(selectedField.GetValue(menu) as UnityEngine.Object) != null);
            rect.SetAsLastSibling();
        }

        private static void Enter(Component menu)
        {
            try
            {
                if (!menu || !menu.gameObject.activeInHierarchy) return;
                var entry = AircraftCatalog.FindByDefinition(selectedField.GetValue(menu) as UnityEngine.Object)
                    ?? throw new InvalidOperationException("Designer Mode is available for aircraft copies only.");
                EncyclopediaDesignerMode.EnterSelection(menu, entry);
            }
            catch (Exception ex) { ExplorerCore.LogError("Could not enter Designer Mode from aircraft selection: " + ex); }
        }

        internal static void RefreshPreview(Component menu, AircraftCatalog.Entry aircraft)
        {
            if (!menu || !menu.gameObject.activeInHierarchy || aircraft == null || !aircraft.Definition ||
                !ReferenceEquals(selectedField.GetValue(menu), aircraft.Definition)) return;
            setSelected.Invoke(menu, new object[] { aircraft.Definition });
        }
    }
}
