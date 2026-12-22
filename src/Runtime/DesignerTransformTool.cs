using UnityEngine.EventSystems;
using UnityExplorer.Inspectors;
using UniverseLib.Input;
using UniverseLib.UI;
using UniverseLib.UI.Models;

namespace UnityExplorer.Runtime
{
    /// <summary>Local-axis transform handles for the static designer aircraft.</summary>
    internal sealed class DesignerTransformTool : MonoBehaviour
    {
        private enum Mode { Translate, Rotate, Scale }
        private static readonly Vector3[] Axes = { Vector3.right, Vector3.up, Vector3.forward };
        private static readonly Color[] Colors = { new Color(1f, 0.25f, 0.25f), new Color(0.25f, 1f, 0.25f), new Color(0.25f, 0.55f, 1f) };
        private const int RingSegments = 64;
        private DesignerAircraftPreview preview;
        private Transform selected;
        private Mode mode;
        private int dragAxis = -1;
        private Vector2 dragMouse;
        private Vector2 dragScreenDirection;
        private Vector3 dragWorldAxis;
        private Vector3 dragPosition;
        private Quaternion dragRotation;
        private Vector3 dragScale;
        private float dragUnitsPerPixel;
        private float dragRingRadius;
        private GameObject gizmoRoot;
        private Material lineMaterial;
        private readonly LineRenderer[] lines = new LineRenderer[3];
        private readonly ButtonRef[] modeButtons = new ButtonRef[3];
        private Text status;
        private string message;
        private bool updateErrorReported;

        internal void Initialize(DesignerAircraftPreview owner, GameObject overlay)
        {
            preview = owner ?? throw new ArgumentNullException(nameof(owner));
            CreateUI(overlay);
            CreateGizmos();
            SetMode(0);
        }

        private void Update()
        {
            if (preview == null || !preview.PreviewRoot) return;
            try
            {
                preview.SyncTransforms();
                if (updateErrorReported) message = null;
                updateErrorReported = false;
                if (!InputFieldFocused())
                {
                    if (InputManager.GetKeyDown(KeyCode.Alpha1)) SetMode(0);
                    if (InputManager.GetKeyDown(KeyCode.Alpha2)) SetMode(1);
                    if (InputManager.GetKeyDown(KeyCode.Alpha3)) SetMode(2);
                }
                if (!MouseInspector.Inspecting) HandleMouse();
                DrawGizmos();
                UpdateStatus();
            }
            catch (Exception ex)
            {
                message = ex.InnerException?.Message ?? ex.Message;
                if (!updateErrorReported) ExplorerCore.LogWarning("Designer tool: " + ex);
                updateErrorReported = true;
                UpdateStatus();
            }
        }

        private void HandleMouse()
        {
            Camera camera = Camera.main;
            if (!camera) return;
            Vector2 mouse = InputManager.MousePosition;
            if (dragAxis >= 0)
            {
                if (InputManager.GetMouseButton(0)) ApplyDrag(mouse);
                else dragAxis = -1;
                return;
            }
            if (!InputManager.GetMouseButtonDown(0) || PointerOverUI()) return;
            if (selected && TryHitAxis(camera, mouse, out int axis, out Vector2 direction, out float pixelLength))
            {
                dragAxis = axis;
                dragMouse = mouse;
                dragScreenDirection = direction;
                dragWorldAxis = selected.rotation * Axes[axis];
                dragPosition = selected.position;
                dragRotation = selected.rotation;
                dragScale = selected.localScale;
                dragUnitsPerPixel = GizmoSize(camera) / Mathf.Max(1f, pixelLength);
                dragRingRadius = Mathf.Max(1f, pixelLength);
                return;
            }
            Ray ray = camera.ScreenPointToRay(mouse);
            if (Physics.Raycast(ray, out RaycastHit hit, 10000f) && hit.collider)
            {
                Transform target = hit.collider.transform;
                while (target && !preview.TryGetPrefabTransform(target, out _)) target = target.parent;
                selected = target;
            }
            else selected = null;
            message = null;
        }

        private void ApplyDrag(Vector2 mouse)
        {
            if (!selected) { dragAxis = -1; return; }
            float pixels = Vector2.Dot(mouse - dragMouse, dragScreenDirection);
            if (mode == Mode.Translate) selected.position = dragPosition + dragWorldAxis * (pixels * dragUnitsPerPixel);
            else if (mode == Mode.Rotate)
            {
                float degrees = pixels / dragRingRadius * Mathf.Rad2Deg;
                selected.rotation = Quaternion.AngleAxis(degrees, dragWorldAxis) * dragRotation;
            }
            else
            {
                float factor = Mathf.Max(0.001f, 1f + pixels * dragUnitsPerPixel / Mathf.Max(0.0001f, GizmoSize(Camera.main)));
                Vector3 scale = dragScale;
                if (dragAxis == 0) scale.x = dragScale.x * factor;
                else if (dragAxis == 1) scale.y = dragScale.y * factor;
                else scale.z = dragScale.z * factor;
                selected.localScale = scale;
            }
            preview.SyncTransforms();
            message = null;
        }

        private bool TryHitAxis(Camera camera, Vector2 mouse, out int bestAxis, out Vector2 direction, out float pixelLength)
        {
            bestAxis = -1;
            direction = Vector2.right;
            pixelLength = 1f;
            float best = 12f;
            float size = GizmoSize(camera);
            Vector3 center = selected.position;
            for (int axis = 0; axis < 3; axis++)
            {
                if (mode == Mode.Rotate)
                {
                    for (int i = 0; i < RingSegments; i++)
                    {
                        Vector3 start = camera.WorldToScreenPoint(RingPoint(center, selected.rotation, axis, size, i));
                        Vector3 end = camera.WorldToScreenPoint(RingPoint(center, selected.rotation, axis, size, i + 1));
                        if (start.z <= 0f || end.z <= 0f) continue;
                        Vector2 segment = (Vector2)end - (Vector2)start;
                        if (segment.sqrMagnitude < 1f) continue;
                        float distance = DistanceToSegment(mouse, start, end);
                        if (distance >= best) continue;
                        best = distance; bestAxis = axis; direction = segment.normalized;
                        Vector3 screenCenter = camera.WorldToScreenPoint(center);
                        pixelLength = Mathf.Max(1f, ((Vector2)start - (Vector2)screenCenter).magnitude);
                    }
                }
                else
                {
                    Vector3 start = camera.WorldToScreenPoint(center);
                    Vector3 end = camera.WorldToScreenPoint(center + selected.rotation * Axes[axis] * size);
                    if (start.z <= 0f || end.z <= 0f) continue;
                    Vector2 segment = (Vector2)end - (Vector2)start;
                    if (segment.sqrMagnitude < 25f) continue;
                    // Leave the centre free so the selected part remains easy to click.
                    Vector2 from = (Vector2)start + segment * 0.2f;
                    float distance = DistanceToSegment(mouse, from, end);
                    if (distance >= best) continue;
                    best = distance; bestAxis = axis; direction = segment.normalized; pixelLength = segment.magnitude;
                }
            }
            return bestAxis >= 0;
        }

        private static float DistanceToSegment(Vector2 point, Vector2 start, Vector2 end)
        {
            Vector2 delta = end - start;
            float squared = delta.sqrMagnitude;
            if (squared < 0.0001f) return (point - start).magnitude;
            float t = Mathf.Clamp01(Vector2.Dot(point - start, delta) / squared);
            return (point - (start + delta * t)).magnitude;
        }

        private float GizmoSize(Camera camera)
        {
            if (!camera || !selected) return 1f;
            float size = camera.orthographic ? camera.orthographicSize * 0.3f :
                Vector3.Distance(camera.transform.position, selected.position) * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) * 0.3f;
            return Mathf.Clamp(size, 0.05f, 100f);
        }

        private static Vector3 RingPoint(Vector3 center, Quaternion orientation, int axis, float size, int index)
        {
            float angle = 2f * Mathf.PI * index / RingSegments;
            Vector3 a = Axes[(axis + 1) % 3];
            Vector3 b = Axes[(axis + 2) % 3];
            return center + orientation * (a * Mathf.Cos(angle) + b * Mathf.Sin(angle)) * size;
        }

        private void DrawGizmos()
        {
            Camera camera = Camera.main;
            bool visible = selected && camera;
            if (gizmoRoot.activeSelf != visible) gizmoRoot.SetActive(visible);
            if (!visible) return;
            float size = GizmoSize(camera);
            Vector3 center = selected.position;
            for (int axis = 0; axis < 3; axis++)
            {
                LineRenderer line = lines[axis];
                SetLineWidth(line, size * 0.012f);
                if (mode == Mode.Rotate)
                {
                    SetLineCount(line, RingSegments + 1);
                    for (int i = 0; i <= RingSegments; i++) line.SetPosition(i, RingPoint(center, selected.rotation, axis, size, i));
                }
                else
                {
                    Vector3 direction = selected.rotation * Axes[axis];
                    Vector3 side = selected.rotation * Axes[(axis + 1) % 3];
                    Vector3 tip = center + direction * size;
                    float head = mode == Mode.Scale ? 0.07f : 0.12f;
                    SetLineCount(line, 5);
                    line.SetPosition(0, center);
                    line.SetPosition(1, tip);
                    line.SetPosition(2, tip - direction * size * head + side * size * head * 0.5f);
                    line.SetPosition(3, tip);
                    line.SetPosition(4, tip - direction * size * head - side * size * head * 0.5f);
                }
            }
        }

        private void CreateGizmos()
        {
            Shader shader = Shader.Find("UI/Default");
            if (!shader) throw new InvalidOperationException("The gizmo shader is unavailable.");
            lineMaterial = new Material(shader);
            gizmoRoot = new GameObject("NuclearExplorer_DesignerGizmos");
            gizmoRoot.SetActive(false);
            for (int i = 0; i < lines.Length; i++)
            {
                var item = new GameObject("Axis_" + i);
                item.transform.SetParent(gizmoRoot.transform, false);
                LineRenderer line = item.AddComponent<LineRenderer>();
                line.useWorldSpace = true;
                line.sharedMaterial = lineMaterial;
                SetLineColor(line, Colors[i]);
                lines[i] = line;
            }
        }

        private static void SetLineCount(LineRenderer line, int count)
            => RequiredLineProperty("positionCount").SetValue(line, count, null);
        private static void SetLineWidth(LineRenderer line, float width)
        {
            RequiredLineProperty("startWidth").SetValue(line, width, null);
            RequiredLineProperty("endWidth").SetValue(line, width, null);
        }
        private static void SetLineColor(LineRenderer line, Color color)
        {
            RequiredLineProperty("startColor").SetValue(line, color, null);
            RequiredLineProperty("endColor").SetValue(line, color, null);
        }
        private static PropertyInfo RequiredLineProperty(string name)
            => typeof(LineRenderer).GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
                ?? throw new MissingMemberException("LineRenderer", name);

        private void CreateUI(GameObject overlay)
        {
            GameObject toolbar = UIFactory.CreateUIObject("DesignerTools", overlay);
            var rect = (RectTransform)toolbar.transform;
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(10f, -8f);
            rect.sizeDelta = new Vector2(450f, 74f);
            Image background = toolbar.AddComponent<Image>();
            background.color = new Color(0.12f, 0.12f, 0.12f, 0.9f);
            string[] labels = { "Translate [1]", "Rotate [2]", "Scale [3]" };
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                ButtonRef button = UIFactory.CreateButton(toolbar, "Mode" + i, labels[i]);
                PositionButton(button, 4f + 108f * i, -3f, 104f, 28f);
                button.OnClick += () => SetMode(index);
                modeButtons[i] = button;
            }
            ButtonRef save = UIFactory.CreateButton(toolbar, "SaveAircraft", "Save", new Color(0.2f, 0.38f, 0.25f));
            PositionButton(save, 330f, -3f, 115f, 28f);
            save.OnClick += () => Save();
            status = UIFactory.CreateLabel(toolbar, "DesignerStatus", "Click an aircraft part", TextAnchor.MiddleLeft, Color.white, true, 12);
            var statusRect = (RectTransform)status.transform;
            statusRect.anchorMin = statusRect.anchorMax = new Vector2(0f, 1f);
            statusRect.pivot = new Vector2(0f, 1f);
            statusRect.anchoredPosition = new Vector2(7f, -34f);
            statusRect.sizeDelta = new Vector2(436f, 33f);
            status.raycastTarget = false;
        }

        private static void PositionButton(ButtonRef button, float x, float y, float width, float height)
        {
            var rect = (RectTransform)button.Component.transform;
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(x, y);
            rect.sizeDelta = new Vector2(width, height);
            button.ButtonText.fontSize = 12;
            button.ButtonText.raycastTarget = false;
        }

        private void SetMode(int value)
        {
            if (dragAxis >= 0) return;
            mode = (Mode)value;
            for (int i = 0; i < modeButtons.Length; i++)
            {
                if (modeButtons[i] == null) continue;
                Color color = i == value ? new Color(0.2f, 0.45f, 0.31f) : new Color(0.25f, 0.25f, 0.25f);
                RuntimeHelper.SetColorBlock(modeButtons[i].Component, color);
            }
        }

        internal bool Save()
        {
            try
            {
                preview.Save();
                message = "Saved";
                UpdateStatus();
                return true;
            }
            catch (Exception ex)
            {
                message = "Save failed: " + (ex.InnerException?.Message ?? ex.Message);
                ExplorerCore.LogError("Could not save designer aircraft: " + ex);
                UpdateStatus();
                return false;
            }
        }

        private void UpdateStatus()
        {
            if (!status) return;
            string name = selected ? selected.name : "Click an aircraft part";
            status.text = message ?? (name + (preview.HasUnsavedChanges ? "  • Unsaved" : ""));
        }

        private static bool PointerOverUI()
            => EventSystem.current && EventSystem.current.IsPointerOverGameObject();

        private static bool InputFieldFocused()
        {
            if (!EventSystem.current || !EventSystem.current.currentSelectedGameObject) return false;
            GameObject obj = EventSystem.current.currentSelectedGameObject;
            if (obj.GetComponent<InputField>()) return true;
            return obj.GetComponents<Component>().Any(component => component && component.GetType().FullName == "TMPro.TMP_InputField");
        }

        private void OnDestroy()
        {
            if (gizmoRoot) UnityEngine.Object.Destroy(gizmoRoot);
            if (lineMaterial) UnityEngine.Object.Destroy(lineMaterial);
        }
    }
}
