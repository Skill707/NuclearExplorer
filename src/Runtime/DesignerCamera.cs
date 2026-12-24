using HarmonyLib;
using UnityEngine.EventSystems;
using UniverseLib.Input;

namespace UnityExplorer.Runtime
{
    /// <summary>Orbit, pan and zoom the Encyclopedia camera while designing.</summary>
    internal sealed class DesignerCamera : MonoBehaviour
    {
        private static DesignerCamera current;
        private static bool patched;
        private DesignerAircraftPreview preview;
        private DesignerTransformTool tool;
        private Component manager;
        private Camera camera;
        private Vector3 originalPosition;
        private Quaternion originalRotation;
        private bool originalOrthographic;
        private float originalOrthographicSize;
        private Vector3 target;
        private Vector2 previousMouse;
        private int dragButton = -1;
        private Transform pendingFocus;

        internal void Focus(Transform part)
        {
            if (!part) return;
            pendingFocus = part;
            if (manager && camera) ApplyPendingFocus();
        }

        private void ApplyPendingFocus()
        {
            if (!pendingFocus || !manager || !camera) return;
            Vector3 center = pendingFocus.position;
            Bounds bounds = new Bounds(center, Vector3.zero);
            bool found = false;
            foreach (Renderer renderer in pendingFocus.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || !renderer.gameObject.activeInHierarchy) continue;
                if (!found) { bounds = renderer.bounds; found = true; } else bounds.Encapsulate(renderer.bounds);
            }
            if (found) center = bounds.center;
            float radius = found ? Mathf.Max(0.5f, bounds.extents.magnitude) : 1f;
            target = center;
            float distance = Mathf.Clamp(radius / Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad * 0.5f) * 1.5f, 1f, 10000f);
            manager.transform.position = center - manager.transform.forward * distance;
            if (camera.orthographic) camera.orthographicSize = Mathf.Clamp(radius * 1.5f, 0.1f, 10000f);
            pendingFocus = null;
        }

        internal void Initialize(DesignerAircraftPreview aircraft, DesignerTransformTool transformTool)
        {
            preview = aircraft;
            tool = transformTool;
            if (!patched)
            {
                foreach (string name in new[] { "CameraEncyclopediaState", "CameraSelectionState" })
                {
                    Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, false)).FirstOrDefault(t => t != null)
                        ?? throw new TypeLoadException(name);
                    MethodInfo update = type.GetMethod("UpdateState", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        ?? throw new MissingMethodException(type.FullName, "UpdateState");
                    ExplorerCore.Harmony.Patch(update, prefix: new HarmonyMethod(typeof(DesignerCamera), nameof(BeforeCameraUpdate)));
                }
                patched = true;
            }
            current = this;
        }

        private static bool BeforeCameraUpdate(object __0)
        {
            if (!current || current.preview == null || !current.preview.PreviewRoot) return true;
            try { current.UpdateCamera(__0 as Component); return false; }
            catch (Exception ex)
            {
                ExplorerCore.LogWarning("Designer camera: " + ex);
                current.Release();
                return true;
            }
        }

        private void UpdateCamera(Component cameraManager)
        {
            if (!cameraManager) throw new InvalidOperationException("Camera manager is unavailable.");
            if (!manager)
            {
                manager = cameraManager;
                camera = Camera.main;
                if (!camera) throw new InvalidOperationException("Main camera is unavailable.");
                originalPosition = manager.transform.position;
                originalRotation = manager.transform.rotation;
                originalOrthographic = camera.orthographic;
                originalOrthographicSize = camera.orthographicSize;
                target = preview.PreviewRoot.transform.position;
                previousMouse = InputManager.MousePosition;
            }
            ApplyPendingFocus();
            Transform rig = manager.transform;
            Vector2 mouse = InputManager.MousePosition;
            Vector2 delta = mouse - previousMouse;
            previousMouse = mouse;
            bool overUI = EventSystem.current && EventSystem.current.IsPointerOverGameObject();
            if (dragButton >= 0 && !InputManager.GetMouseButton(dragButton)) dragButton = -1;
            if (dragButton < 0 && !overUI && !tool.IsDragging)
            {
                if (InputManager.GetMouseButtonDown(1)) dragButton = 1;
                else if (InputManager.GetMouseButtonDown(2)) dragButton = 2;
            }
            if (dragButton >= 0)
            {
                bool pan = dragButton == 2 || InputManager.GetKey(KeyCode.LeftShift) || InputManager.GetKey(KeyCode.RightShift);
                if (pan)
                {
                    float height = camera.orthographic ? camera.orthographicSize * 2f :
                        2f * Vector3.Distance(rig.position, target) * Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad * 0.5f);
                    Vector3 movement = (-rig.right * delta.x - rig.up * delta.y) * (height / Mathf.Max(1, Screen.height));
                    target += movement;
                    rig.position += movement;
                }
                else
                {
                    rig.RotateAround(target, Vector3.up, delta.x * 0.25f);
                    rig.RotateAround(target, rig.right, -delta.y * 0.25f);
                }
            }
            if (!overUI && dragButton < 0 && !tool.IsDragging)
            {
                float wheel = InputManager.MouseScrollDelta.y;
                if (Mathf.Abs(wheel) > 0.001f)
                {
                    float multiplier = Mathf.Exp(-Mathf.Clamp(wheel, -10f, 10f) * 0.12f);
                    Vector3 offset = rig.position - target;
                    float distance = Mathf.Clamp(offset.magnitude * multiplier, 0.05f, 10000f);
                    rig.position = target + offset.normalized * distance;
                    if (camera.orthographic) camera.orthographicSize = Mathf.Clamp(camera.orthographicSize * multiplier, 0.01f, 10000f);
                }
            }
            if (!tool.IsTyping && !tool.IsDragging)
            {
                if (InputManager.GetKeyDown(KeyCode.F))
                {
                    Vector3 focus = tool.SelectedCenter;
                    Vector3 shift = focus - target;
                    target = focus;
                    rig.position += shift;
                }
                if (InputManager.GetKeyDown(KeyCode.O))
                {
                    if (!camera.orthographic)
                        camera.orthographicSize = Mathf.Max(0.01f, Vector3.Distance(rig.position, target) * Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad * 0.5f));
                    camera.orthographic = !camera.orthographic;
                }
            }
        }

        internal void Release()
        {
            if (current == this) current = null;
            if (manager) { manager.transform.position = originalPosition; manager.transform.rotation = originalRotation; }
            if (camera) { camera.orthographic = originalOrthographic; camera.orthographicSize = originalOrthographicSize; }
            manager = null;
            camera = null;
        }

        private void OnDestroy() => Release();
    }
}
