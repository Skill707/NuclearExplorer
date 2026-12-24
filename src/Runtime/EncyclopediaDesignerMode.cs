using UniverseLib.UI;
using UniverseLib.UI.Models;
using System.Collections;
using UnityExplorer.UI;
using UnityExplorer.UI.Panels;
using UniverseLib.UI.Panels;

namespace UnityExplorer.Runtime
{
    /// <summary>Temporarily hides the Encyclopedia UI while retaining its scene and camera.</summary>
    internal static class EncyclopediaDesignerMode
    {
        private sealed class CanvasState
        {
            internal CanvasGroup Group;
            internal bool Added;
            internal float Alpha;
            internal bool Interactable;
            internal bool BlocksRaycasts;
        }

        private static readonly List<CanvasState> hidden = new();
        private static GameObject overlay;
        private static bool active;
        private static DesignerTransformTool tool;
        private static DesignerCamera designerCamera;
        private static DesignerPanel panel;
        private static bool menuWasOpen;
        private static bool fromSelection;
        internal static DesignerAircraftPreview Preview { get; private set; }
        internal static DesignerTransformTool Tool => active && tool ? tool : null;

        internal static void InspectorEdit(object target, Func<object> getter, Action<object> setter, Action edit)
        {
            DesignerTransformTool current = Tool;
            if (!current || !current.TracksInspectorTarget(target)) { edit(); return; }
            object before = getter();
            edit();
            current.RecordInspectorChange(target, before, getter(), setter);
        }

        internal static void Enter(Component browser, AircraftCatalog.Entry aircraft)
        {
            if (active) return;
            if (!browser || aircraft == null) throw new InvalidOperationException("Select an aircraft copy first.");
            var canvases = FindEncyclopediaCanvases(browser);
            if (canvases.Count == 0) throw new InvalidOperationException("Encyclopedia UI canvas was not found.");
            Enter(browser, aircraft, canvases, false);
        }

        internal static void EnterSelection(Component menu, AircraftCatalog.Entry aircraft)
        {
            if (active) return;
            if (!menu || aircraft == null) throw new InvalidOperationException("Select an aircraft copy first.");
            var canvases = FindCanvases(menu, new[] { "aircraftName", "info", "flyButton", "aircraftInventoryMenu" });
            if (canvases.Count == 0) throw new InvalidOperationException("Aircraft selection UI canvas was not found.");
            Enter(menu, aircraft, canvases, true);
        }

        private static void Enter(Component browser, AircraftCatalog.Entry aircraft, List<Canvas> canvases, bool selection)
        {
            menuWasOpen = UIManager.ShowMenu;
            fromSelection = selection;

            try
            {
                Preview = selection ? DesignerAircraftPreview.CreateSelection(browser, aircraft) : DesignerAircraftPreview.Create(browser, aircraft);
                UIManager.ShowMenu = true;
                panel = new DesignerPanel(UIManager.UiBase);
                overlay = CreateOverlay();
                active = true;
                foreach (Canvas canvas in canvases)
                {
                    CanvasGroup group = canvas.GetComponent<CanvasGroup>();
                    bool added = !group;
                    if (added) group = canvas.gameObject.AddComponent<CanvasGroup>();
                    hidden.Add(new CanvasState { Group = group, Added = added, Alpha = group.alpha,
                        Interactable = group.interactable, BlocksRaycasts = group.blocksRaycasts });
                    group.alpha = 0f;
                    group.interactable = false;
                    group.blocksRaycasts = false;
                }
            }
            catch { Exit(); throw; }
        }

        internal static void Exit()
        {
            active = false;
            if (designerCamera) designerCamera.Release();
            designerCamera = null;
            tool = null;
            if (panel != null) { panel.Destroy(); panel = null; }
            if (!menuWasOpen) UIManager.ShowMenu = false;
            Preview?.Destroy();
            Preview = null;
            foreach (CanvasState state in hidden)
            {
                if (!state.Group) continue;
                state.Group.alpha = state.Alpha;
                state.Group.interactable = state.Interactable;
                state.Group.blocksRaycasts = state.BlocksRaycasts;
                if (state.Added) UnityEngine.Object.Destroy(state.Group);
            }
            hidden.Clear();
            GameObject oldOverlay = overlay;
            overlay = null;
            if (oldOverlay) UnityEngine.Object.Destroy(oldOverlay);
        }

        internal static void RequestExit()
        {
            Component browser = Preview?.Browser;
            AircraftCatalog.Entry aircraft = Preview?.Aircraft;
            bool selection = fromSelection;
            bool refresh = !selection || (Preview != null && Preview.SavedDuringSession);
            if (Preview != null)
            {
                try { Preview.DiscardChanges(); }
                catch (Exception ex)
                {
                    if (tool) tool.ReportError("Could not discard changes: " + (ex.InnerException?.Message ?? ex.Message));
                    ExplorerCore.LogError("Could not discard designer changes: " + ex);
                    return;
                }
            }
            Exit();
            if (refresh) RuntimeHelper.StartCoroutine(RefreshNextFrame(browser, aircraft, selection));
        }

        private static IEnumerator RefreshNextFrame(Component browser, AircraftCatalog.Entry aircraft, bool selection)
        {
            // Snapshot restoration schedules removed objects and components for destruction.
            // Wait until Unity has destroyed them before the Encyclopedia clones the prefab.
            yield return null;
            try
            {
                if (selection) AircraftSelectionEditButton.RefreshPreview(browser, aircraft);
                else RefreshEncyclopedia(browser, aircraft);
            }
            catch (Exception ex) { ExplorerCore.LogError("Could not refresh aircraft preview: " + ex); }
        }

        private static void RefreshEncyclopedia(Component browser, AircraftCatalog.Entry aircraft)
        {
            if (!browser || aircraft == null || !aircraft.Definition) return;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type type = browser.GetType();
            IList list = type.GetField("browseList", flags)?.GetValue(browser) as IList;
            FieldInfo indexField = type.GetField("index", flags);
            if (list == null || indexField == null) throw new MissingMemberException("Encyclopedia aircraft selection.");
            int index = (int)indexField.GetValue(browser);
            if (index < 0 || index >= list.Count || !ReferenceEquals(list[index], aircraft.Definition)) return;
            MethodInfo remove = type.GetMethod("RemoveUnit", flags, null, Type.EmptyTypes, null)
                ?? throw new MissingMethodException("EncyclopediaBrowser.RemoveUnit");
            MethodInfo spawn = type.GetMethods(flags).SingleOrDefault(method => method.Name == "SpawnAircraft" &&
                method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType.IsInstanceOfType(aircraft.Definition))
                ?? throw new MissingMethodException("EncyclopediaBrowser.SpawnAircraft");
            remove.Invoke(browser, null);
            spawn.Invoke(browser, new object[] { aircraft.Definition });
        }

        internal static void OverlayDestroyed(GameObject destroyed)
        {
            if (!active || !ReferenceEquals(overlay, destroyed)) return;
            try { Preview?.DiscardChanges(); }
            catch (Exception ex) { ExplorerCore.LogError("Could not discard designer changes: " + ex); }
            Exit();
        }

        private static List<Canvas> FindEncyclopediaCanvases(Component browser)
        {
            string[] fields = { "aircraftTab", "vehiclesTab", "shipsTab", "buildingsTab", "missilesTab",
                "unitName", "unitDescription", "descriptionPanel", "length", "width", "height", "cost", "rcsPanel" };
            return FindCanvases(browser, fields);
        }

        private static List<Canvas> FindCanvases(Component browser, string[] fields)
        {
            var result = new List<Canvas>();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            foreach (string name in fields)
            {
                object value = browser.GetType().GetField(name, flags)?.GetValue(browser);
                GameObject obj = value is Component component ? component.gameObject : value as GameObject;
                if (!obj) continue;
                Canvas canvas = obj.GetComponentInParent<Canvas>();
                if (!canvas) continue;
                for (Transform parent = canvas.transform.parent; parent; parent = parent.parent)
                {
                    Canvas parentCanvas = parent.GetComponent<Canvas>();
                    if (parentCanvas) canvas = parentCanvas;
                }
                if (!result.Contains(canvas)) result.Add(canvas);
            }
            return result;
        }

        private static GameObject CreateOverlay()
        {
            var root = new GameObject("NuclearExplorer_DesignerOverlay", typeof(RectTransform), typeof(Canvas),
                typeof(CanvasScaler), typeof(GraphicRaycaster));
            try
            {
                int uiLayer = LayerMask.NameToLayer("UI");
                if (uiLayer >= 0) root.layer = uiLayer;
                Canvas canvas = root.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 30000;
                CanvasScaler scaler = root.GetComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1280f, 720f);
                root.AddComponent<DesignerOverlayLifetime>();
                ButtonRef exit = UIFactory.CreateButton(root, "ExitDesigner", "Exit", new Color(0.2f, 0.2f, 0.2f, 0.95f));
                var rect = (RectTransform)exit.Component.transform;
                rect.anchorMin = rect.anchorMax = new Vector2(1f, 1f);
                rect.pivot = new Vector2(1f, 1f);
                rect.anchoredPosition = new Vector2(-16f, -4f);
                rect.sizeDelta = new Vector2(56f, 52f);
                exit.ButtonText.fontSize = 15;
                exit.ButtonText.raycastTarget = false;
                exit.OnClick += RequestExit;
                tool = root.AddComponent<DesignerTransformTool>();
                tool.Initialize(Preview, panel.ContentRoot);
                designerCamera = root.AddComponent<DesignerCamera>();
                designerCamera.Initialize(Preview, tool);
                root.AddComponent<DesignerHierarchy>().Initialize(Preview, tool, designerCamera);
                return root;
            }
            catch { UnityEngine.Object.Destroy(root); throw; }
        }
    }

    internal sealed class DesignerPanel : PanelBase
    {
        public DesignerPanel(UIBase owner) : base(owner) { }
        public override string Name => "Aircraft Designer";
        public override int MinWidth => 620;
        public override int MinHeight => 340;
        public override Vector2 DefaultAnchorMin => new Vector2(0.25f, 0.05f);
        public override Vector2 DefaultAnchorMax => new Vector2(0.75f, 0.35f);
        public override void SetDefaultSizeAndPosition()
        {
            Vector2 screen = DesignerWindowLayout.CanvasSize(Rect);
            const float width = 630f, height = 340f, margin = DesignerWindowLayout.Margin;
            float left = DesignerWindowLayout.SideBySide(screen.x)
                ? margin + DesignerWindowLayout.HierarchyWidth + margin +
                    (screen.x - (margin + DesignerWindowLayout.HierarchyWidth + margin) - width - margin) * 0.5f
                : Mathf.Max(margin, (screen.x - width) * 0.5f);
            Rect.anchorMin = Rect.anchorMax = Vector2.zero;
            Rect.pivot = Vector2.zero;
            Rect.sizeDelta = new Vector2(width, height);
            Rect.anchoredPosition = new Vector2(left, margin);
            LayoutRebuilder.ForceRebuildLayoutImmediate(Rect);
            Dragger.OnEndResize();
        }
        protected override PanelDragger CreatePanelDragger() => new UEPanelDragger(this);
        protected override void ConstructPanelContent() { }
        protected override void OnClosePanelClicked() => EncyclopediaDesignerMode.RequestExit();
    }

    internal static class DesignerWindowLayout
    {
        internal const float Margin = 12f;
        internal const float HierarchyWidth = 340f;
        internal static bool SideBySide(float width) => width >= HierarchyWidth + 630f + Margin * 3f;

        internal static Vector2 CanvasSize(RectTransform panel)
        {
            RectTransform parent = panel.parent as RectTransform;
            Vector2 size = parent ? parent.rect.size : Vector2.zero;
            float scale = UIManager.UICanvas ? Mathf.Max(0.01f, UIManager.UICanvas.scaleFactor) : 1f;
            if (size.x <= 1f) size.x = Screen.width / scale;
            if (size.y <= 1f) size.y = Screen.height / scale;
            return size;
        }
    }

    internal sealed class DesignerOverlayLifetime : MonoBehaviour
    {
        private void LateUpdate() => EncyclopediaDesignerMode.Preview?.Update();
        private void OnDestroy() => EncyclopediaDesignerMode.OverlayDestroyed(gameObject);
    }
}
