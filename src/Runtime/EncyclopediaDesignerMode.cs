using UniverseLib.UI;
using UniverseLib.UI.Models;
using System.Collections;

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
        internal static DesignerAircraftPreview Preview { get; private set; }

        internal static void Enter(Component browser, AircraftCatalog.Entry aircraft)
        {
            if (active) return;
            if (!browser || aircraft == null) throw new InvalidOperationException("Select an aircraft copy first.");
            var canvases = FindEncyclopediaCanvases(browser);
            if (canvases.Count == 0) throw new InvalidOperationException("Encyclopedia UI canvas was not found.");

            try
            {
                Preview = DesignerAircraftPreview.Create(browser, aircraft);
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

        private static void RequestExit()
        {
            Component browser = Preview?.Browser;
            AircraftCatalog.Entry aircraft = Preview?.Aircraft;
            if (Preview != null)
            {
                try { Preview.SyncTransforms(); }
                catch (Exception ex) { ExplorerCore.LogError("Could not synchronize designer transforms: " + ex); return; }
            }
            Exit();
            try { RefreshEncyclopedia(browser, aircraft); }
            catch (Exception ex) { ExplorerCore.LogError("Could not refresh Encyclopedia aircraft: " + ex); }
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
            if (active && ReferenceEquals(overlay, destroyed)) Exit();
        }

        private static List<Canvas> FindEncyclopediaCanvases(Component browser)
        {
            string[] fields = { "aircraftTab", "vehiclesTab", "shipsTab", "buildingsTab", "missilesTab",
                "unitName", "unitDescription", "descriptionPanel", "length", "width", "height", "cost", "rcsPanel" };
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
                tool.Initialize(Preview, root);
                designerCamera = root.AddComponent<DesignerCamera>();
                designerCamera.Initialize(Preview, tool);
                return root;
            }
            catch { UnityEngine.Object.Destroy(root); throw; }
        }
    }

    internal sealed class DesignerOverlayLifetime : MonoBehaviour
    {
        private void LateUpdate() => EncyclopediaDesignerMode.Preview?.Update();
        private void OnDestroy() => EncyclopediaDesignerMode.OverlayDestroyed(gameObject);
    }
}
