using UnityEngine.EventSystems;
using System.Globalization;
using UnityExplorer.Inspectors;
using UnityExplorer.UI;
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
        private const int HistoryLimit = 100;
        private struct HistoryPose
        {
            internal Transform Transform;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal Vector3 Scale;
        }
        private sealed class HistoryChange
        {
            internal List<HistoryPose> Before;
            internal List<HistoryPose> After;
            internal Action UndoAction;
            internal Action RedoAction;
        }
        private readonly List<HistoryChange> undoHistory = new();
        private readonly List<HistoryChange> redoHistory = new();
        private List<HistoryPose> dragBefore;
        private DesignerAircraftPreview preview;
        private Transform selected;
        private Mode mode;
        private bool localSpace = true;
        private bool centerPivot;
        private bool connected;
        private DesignerSelectionGroup selection;
        private DesignerSelectionGroup dragSelection;
        private int dragAxis = -1;
        private int hoverAxis = -1;
        private Vector2 dragMouse;
        private Vector2 dragScreenDirection;
        private Vector3 dragWorldAxis;
        private float dragUnitsPerPixel;
        private float dragRingRadius;
        private float dragGizmoSize;
        private Quaternion dragFrame;
        private Vector3 dragPivot;
        private GameObject gizmoRoot;
        private Material lineMaterial;
        private readonly LineRenderer[] lines = new LineRenderer[3];
        private readonly ButtonRef[] modeButtons = new ButtonRef[3];
        private readonly InputFieldRef[,] valueInputs = new InputFieldRef[3, 3];
        private ButtonRef spaceButton;
        private ButtonRef pivotButton;
        private ButtonRef selectionButton;
        private Text status;
        private string message;
        private bool updateErrorReported;
        private bool replayingHistory;
        internal bool IsDragging => dragAxis >= 0;
        internal bool IsTyping => InputFieldFocused();
        internal Vector3 SelectedCenter => selected && selection != null ? selection.Center(selected) : preview.PreviewRoot.transform.position;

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
                    if (dragAxis >= 0 && InputManager.GetKeyDown(KeyCode.Escape))
                    {
                        dragSelection.Restore();
                        preview.SyncTransforms();
                        dragAxis = -1;
                        dragBefore = null;
                        message = "Transform cancelled";
                    }
                    if (InputManager.GetKeyDown(KeyCode.Alpha1)) SetMode(0);
                    if (InputManager.GetKeyDown(KeyCode.Alpha2)) SetMode(1);
                    if (InputManager.GetKeyDown(KeyCode.Alpha3)) SetMode(2);
                    bool control = InputManager.GetKey(KeyCode.LeftControl) || InputManager.GetKey(KeyCode.RightControl);
                    if (control && dragAxis < 0)
                    {
                        if (InputManager.GetKeyDown(KeyCode.Z)) Undo();
                        else if (InputManager.GetKeyDown(KeyCode.Y)) Redo();
                    }
                }
                if (!MouseInspector.Inspecting) HandleMouse();
                DrawGizmos();
                UpdateValues();
                UpdateStatus();
            }
            catch (Exception ex)
            {
                if (dragAxis >= 0 && dragSelection != null)
                {
                    try { dragSelection.Restore(); preview.SyncTransforms(); }
                    catch (Exception restoreError) { ExplorerCore.LogWarning("Could not restore designer transforms: " + restoreError); }
                    dragAxis = -1;
                    dragBefore = null;
                }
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
                else
                {
                    dragAxis = -1;
                    RecordChange(dragBefore);
                    dragBefore = null;
                }
                return;
            }
            hoverAxis = -1;
            if (selected && !PointerOverUI() && TryHitAxis(camera, mouse, out int hovered, out _, out _)) hoverAxis = hovered;
            if (!InputManager.GetMouseButtonDown(0) || PointerOverUI()) return;
            if (selected && TryHitAxis(camera, mouse, out int axis, out Vector2 direction, out float pixelLength))
            {
                dragAxis = axis;
                dragSelection = DesignerSelectionGroup.Create(preview, selected, connected);
                dragSelection.Capture();
                dragBefore = CaptureHistory();
                dragMouse = mouse;
                dragScreenDirection = direction;
                dragFrame = AxisOrientation();
                dragPivot = GizmoPosition();
                dragWorldAxis = dragFrame * Axes[axis];
                dragGizmoSize = GizmoSize(camera);
                dragUnitsPerPixel = dragGizmoSize / Mathf.Max(1f, pixelLength);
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
            RebuildSelection();
            message = null;
        }

        private void ApplyDrag(Vector2 mouse)
        {
            if (!selected) { dragAxis = -1; return; }
            float pixels = Vector2.Dot(mouse - dragMouse, dragScreenDirection);
            bool snap = InputManager.GetKey(KeyCode.LeftControl) || InputManager.GetKey(KeyCode.RightControl);
            if (mode == Mode.Translate)
            {
                float distance = pixels * dragUnitsPerPixel;
                if (snap) distance = Mathf.Round(distance / 0.1f) * 0.1f;
                dragSelection.Translate(dragWorldAxis * distance);
            }
            else if (mode == Mode.Rotate)
            {
                float degrees = pixels / dragRingRadius * Mathf.Rad2Deg;
                if (snap) degrees = Mathf.Round(degrees / 15f) * 15f;
                dragSelection.Rotate(Quaternion.AngleAxis(degrees, dragWorldAxis), dragPivot);
            }
            else
            {
                float factor = Mathf.Max(0.001f, 1f + pixels * dragUnitsPerPixel / Mathf.Max(0.0001f, dragGizmoSize));
                if (snap) factor = Mathf.Max(0.001f, Mathf.Round(factor * 10f) / 10f);
                Vector3 scale = Vector3.one;
                if (dragAxis == 0) scale.x = factor;
                else if (dragAxis == 1) scale.y = factor;
                else scale.z = factor;
                dragSelection.Scale(scale, dragFrame, dragPivot);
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
            Vector3 center = GizmoPosition();
            Quaternion orientation = AxisOrientation();
            for (int axis = 0; axis < 3; axis++)
            {
                if (mode == Mode.Rotate)
                {
                    for (int i = 0; i < RingSegments; i++)
                    {
                        Vector3 start = camera.WorldToScreenPoint(RingPoint(center, orientation, axis, size, i));
                        Vector3 end = camera.WorldToScreenPoint(RingPoint(center, orientation, axis, size, i + 1));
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
                    Vector3 end = camera.WorldToScreenPoint(center + orientation * Axes[axis] * size);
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
                Vector3.Distance(camera.transform.position, GizmoPosition()) * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) * 0.3f;
            return Mathf.Clamp(size, 0.05f, 100f);
        }

        private static Vector3 RingPoint(Vector3 center, Quaternion orientation, int axis, float size, int index)
        {
            float angle = 2f * Mathf.PI * index / RingSegments;
            Vector3 a = Axes[(axis + 1) % 3];
            Vector3 b = Axes[(axis + 2) % 3];
            return center + orientation * (a * Mathf.Cos(angle) + b * Mathf.Sin(angle)) * size;
        }

        private Quaternion AxisOrientation() => localSpace && selected ? selected.rotation : Quaternion.identity;

        private Vector3 GizmoPosition()
        {
            if (!selected) return Vector3.zero;
            return centerPivot && selection != null ? selection.Center(selected) : selected.position;
        }

        private void RebuildSelection()
        {
            selection = selected ? DesignerSelectionGroup.Create(preview, selected, connected) : null;
        }

        private void DrawGizmos()
        {
            Camera camera = Camera.main;
            bool visible = selected && camera;
            if (gizmoRoot.activeSelf != visible) gizmoRoot.SetActive(visible);
            if (!visible) return;
            float size = GizmoSize(camera);
            Vector3 center = dragAxis >= 0 && mode != Mode.Translate ? dragPivot : GizmoPosition();
            Quaternion orientation = dragAxis >= 0 ? dragFrame : AxisOrientation();
            for (int axis = 0; axis < 3; axis++)
            {
                LineRenderer line = lines[axis];
                bool highlighted = axis == (dragAxis >= 0 ? dragAxis : hoverAxis);
                SetLineColor(line, highlighted ? Color.yellow : Colors[axis]);
                SetLineWidth(line, size * (highlighted ? 0.022f : 0.014f));
                if (mode == Mode.Rotate)
                {
                    SetLineCount(line, RingSegments + 1);
                    for (int i = 0; i <= RingSegments; i++) line.SetPosition(i, RingPoint(center, orientation, axis, size, i));
                }
                else
                {
                    Vector3 direction = orientation * Axes[axis];
                    Vector3 side = orientation * Axes[(axis + 1) % 3];
                    Vector3 otherSide = orientation * Axes[(axis + 2) % 3];
                    Vector3 tip = center + direction * size;
                    float head = size * (mode == Mode.Scale ? 0.07f : 0.13f);
                    line.SetPosition(0, center);
                    if (mode == Mode.Scale)
                    {
                        SetLineCount(line, 7);
                        Vector3 p = tip - direction * head;
                        line.SetPosition(1, p + side * head + otherSide * head);
                        line.SetPosition(2, p - side * head + otherSide * head);
                        line.SetPosition(3, p - side * head - otherSide * head);
                        line.SetPosition(4, p + side * head - otherSide * head);
                        line.SetPosition(5, p + side * head + otherSide * head);
                        line.SetPosition(6, tip);
                    }
                    else
                    {
                        SetLineCount(line, 10);
                        line.SetPosition(1, tip);
                        line.SetPosition(2, tip - direction * head + side * head * 0.5f);
                        line.SetPosition(3, tip);
                        line.SetPosition(4, tip - direction * head - side * head * 0.5f);
                        line.SetPosition(5, tip);
                        line.SetPosition(6, tip - direction * head + otherSide * head * 0.5f);
                        line.SetPosition(7, tip);
                        line.SetPosition(8, tip - direction * head - otherSide * head * 0.5f);
                        line.SetPosition(9, tip);
                    }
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
            UIFactory.SetLayoutElement(toolbar, minWidth: 610, minHeight: 180, flexibleWidth: 9999, flexibleHeight: 9999);
            Image background = toolbar.AddComponent<Image>();
            background.color = new Color(0.06f, 0.06f, 0.06f, 1f);
            string[] labels = { "Translate [1]", "Rotate [2]", "Scale [3]" };
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                ButtonRef button = UIFactory.CreateButton(toolbar, "Mode" + i, labels[i]);
                PositionButton(button, 5f + 103f * i, -4f, 100f, 26f);
                button.OnClick += () => SetMode(index);
                modeButtons[i] = button;
            }
            ButtonRef save = UIFactory.CreateButton(toolbar, "SaveAircraft", "Save", new Color(0.2f, 0.38f, 0.25f));
            PositionButton(save, 502f, -4f, 103f, 26f);
            save.OnClick += () => Save();
            ButtonRef undo = UIFactory.CreateButton(toolbar, "Undo", "Undo");
            PositionButton(undo, 315f, -4f, 89f, 26f);
            undo.OnClick += Undo;
            ButtonRef redo = UIFactory.CreateButton(toolbar, "Redo", "Redo");
            PositionButton(redo, 408f, -4f, 89f, 26f);
            redo.OnClick += Redo;

            spaceButton = UIFactory.CreateButton(toolbar, "Space", "Local");
            PositionButton(spaceButton, 5f, -35f, 120f, 25f);
            spaceButton.OnClick += () => { if (dragAxis >= 0) return; localSpace = !localSpace; UpdateToggles(); };
            pivotButton = UIFactory.CreateButton(toolbar, "Pivot", "Pivot");
            PositionButton(pivotButton, 129f, -35f, 120f, 25f);
            pivotButton.OnClick += () => { if (dragAxis >= 0) return; centerPivot = !centerPivot; UpdateToggles(); };
            selectionButton = UIFactory.CreateButton(toolbar, "Selection", "Selected");
            PositionButton(selectionButton, 253f, -35f, 120f, 25f);
            selectionButton.OnClick += () => { if (dragAxis >= 0) return; connected = !connected; RebuildSelection(); UpdateToggles(); };
            ButtonRef inspect = UIFactory.CreateButton(toolbar, "InspectSelected", "Inspect");
            PositionButton(inspect, 377f, -35f, 120f, 25f);
            inspect.OnClick += () =>
            {
                if (!selected || !preview.TryGetPrefabTransform(selected, out Transform prefab) || !prefab)
                {
                    message = "Select an aircraft part first.";
                    return;
                }
                UIManager.ShowMenu = true;
                InspectorManager.Inspect(prefab.gameObject);
            };
            UpdateToggles();

            string[] rowNames = { "Position", "Rotation", "Scale" };
            string[] axisNames = { "X", "Y", "Z" };
            for (int row = 0; row < 3; row++)
            {
                Text label = UIFactory.CreateLabel(toolbar, "ValueLabel" + row, rowNames[row], TextAnchor.MiddleLeft, Color.white, true, 12);
                PositionRect((RectTransform)label.transform, 8f, -66f - row * 27f, 75f, 24f);
                label.raycastTarget = false;
                for (int axis = 0; axis < 3; axis++)
                {
                    int capturedRow = row, capturedAxis = axis;
                    float x = 86f + axis * 169f;
                    Text axisLabel = UIFactory.CreateLabel(toolbar, "ValueAxis" + row + axis, axisNames[axis], TextAnchor.MiddleCenter, Colors[axis], true, 12);
                    PositionRect((RectTransform)axisLabel.transform, x, -66f - row * 27f, 18f, 24f);
                    axisLabel.raycastTarget = false;
                    InputFieldRef input = UIFactory.CreateInputField(toolbar, "Value" + row + axis, "—");
                    PositionRect(input.Transform, x + 20f, -66f - row * 27f, 135f, 24f);
                    input.Component.textComponent.fontSize = 12;
                    input.Component.GetOnEndEdit().AddListener(value => ApplyInput(capturedRow, capturedAxis, value));
                    valueInputs[row, axis] = input;
                }
            }
            status = UIFactory.CreateLabel(toolbar, "DesignerStatus", "Click an aircraft part", TextAnchor.MiddleLeft, Color.white, true, 12);
            var statusRect = (RectTransform)status.transform;
            PositionRect(statusRect, 8f, -149f, 594f, 26f);
            status.raycastTarget = false;
        }

        private static void PositionRect(RectTransform rect, float x, float y, float width, float height)
        {
            rect.anchorMin = rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(x, y);
            rect.sizeDelta = new Vector2(width, height);
        }

        private static void PositionButton(ButtonRef button, float x, float y, float width, float height)
        {
            var rect = (RectTransform)button.Component.transform;
            PositionRect(rect, x, y, width, height);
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

        private void UpdateToggles()
        {
            if (spaceButton != null) spaceButton.ButtonText.text = localSpace ? "Local" : "Global";
            if (pivotButton != null) pivotButton.ButtonText.text = centerPivot ? "Center" : "Pivot";
            if (selectionButton != null) selectionButton.ButtonText.text = connected ? "Connected" : "Selected";
        }

        private Vector3 DisplayValues(int row)
        {
            if (row == 0) return localSpace ? preview.LocalPosition(selected) : selected.position;
            if (row == 1) return (localSpace ? preview.LocalRotation(selected) : selected.rotation).eulerAngles;
            return localSpace ? preview.LocalScale(selected) : selected.lossyScale;
        }

        private void UpdateValues()
        {
            for (int row = 0; row < 3; row++)
            {
                Vector3 values = selected ? DisplayValues(row) : Vector3.zero;
                for (int axis = 0; axis < 3; axis++)
                {
                    InputFieldRef input = valueInputs[row, axis];
                    if (input == null) continue;
                    input.Component.interactable = selected;
                    if (input.Component.isFocused) continue;
                    string text = selected ? AxisValue(values, axis).ToString("0.####", CultureInfo.InvariantCulture) : string.Empty;
                    if (input.Text != text) input.Text = text;
                }
            }
        }

        private void ApplyInput(int row, int axis, string text)
        {
            if (!selected || selection == null || dragAxis >= 0) return;
            if ((!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) &&
                !float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)) || float.IsNaN(value) || float.IsInfinity(value))
            {
                message = "Enter a valid number.";
                return;
            }
            DesignerSelectionGroup group = null;
            List<HistoryPose> before = null;
            try
            {
                before = CaptureHistory();
                Vector3 desired = WithAxis(DisplayValues(row), axis, value);
                group = DesignerSelectionGroup.Create(preview, selected, connected);
                group.Capture();
                if (row == 0)
                {
                    Vector3 world = localSpace ? preview.LocalPositionToWorld(selected, desired) : desired;
                    group.Translate(world - selected.position);
                }
                else if (row == 1)
                {
                    Quaternion requested = Quaternion.Euler(desired);
                    Quaternion world = localSpace ? preview.LocalRotationToWorld(selected, requested) : requested;
                    group.Rotate(world * Quaternion.Inverse(selected.rotation), GizmoPosition());
                }
                else
                {
                    float previousScale = AxisValue(DisplayValues(row), axis);
                    if (Mathf.Abs(previousScale) < 0.000001f) throw new InvalidOperationException("Cannot scale an axis from zero.");
                    float factor = value / previousScale;
                    if (factor <= 0f) throw new InvalidOperationException("Scale cannot cross zero in this tool.");
                    Vector3 factors = WithAxis(Vector3.one, axis, factor);
                    group.Scale(factors, AxisOrientation(), GizmoPosition());
                    if (localSpace)
                    {
                        Vector3 actual = preview.LocalScale(selected);
                        float actualAxis = AxisValue(actual, axis);
                        if (Mathf.Abs(actualAxis) < 0.000001f) throw new InvalidOperationException("Cannot scale an axis from zero.");
                        Vector3 local = selected.localScale;
                        selected.localScale = WithAxis(local, axis, AxisValue(local, axis) * value / actualAxis);
                    }
                    else DesignerSelectionGroup.SetWorldScale(selected, desired);
                }
                preview.SyncTransforms();
                RecordChange(before);
                message = null;
            }
            catch (Exception ex)
            {
                try { group?.Restore(); preview.SyncTransforms(); }
                catch (Exception restoreError) { ExplorerCore.LogWarning("Could not restore designer transforms: " + restoreError); }
                message = ex.InnerException?.Message ?? ex.Message;
                ExplorerCore.LogWarning("Could not apply designer value: " + ex);
            }
        }

        private List<HistoryPose> CaptureHistory()
        {
            var result = new List<HistoryPose>();
            foreach (var pair in preview.MappedTransforms)
            {
                Transform target = pair.Key;
                if (!target) throw new InvalidOperationException("An aircraft part was destroyed.");
                result.Add(new HistoryPose { Transform = target, Position = target.localPosition,
                    Rotation = target.localRotation, Scale = target.localScale });
            }
            return result;
        }

        private void RecordChange(List<HistoryPose> before)
        {
            if (before == null) return;
            List<HistoryPose> after = CaptureHistory();
            bool changed = false;
            for (int i = 0; i < before.Count; i++)
                if (before[i].Position != after[i].Position || before[i].Rotation != after[i].Rotation || before[i].Scale != after[i].Scale)
                { changed = true; break; }
            if (!changed) return;
            undoHistory.Add(new HistoryChange { Before = before, After = after });
            if (undoHistory.Count > HistoryLimit) undoHistory.RemoveAt(0);
            redoHistory.Clear();
        }

        internal bool TracksInspectorTarget(object target) => !replayingHistory && preview != null && preview.ContainsPrefabObject(target);

        internal bool IsComponentRemoved(Component component) => preview != null && preview.IsRemovedComponent(component);

        internal void DeleteInspectorComponent(Component component)
        {
            Action<bool> toggleView = preview.PrepareComponentRemoval(component);
            preview.SetComponentRemoved(component, toggleView, true);
            undoHistory.Add(new HistoryChange {
                UndoAction = () => preview.SetComponentRemoved(component, toggleView, false),
                RedoAction = () => preview.SetComponentRemoved(component, toggleView, true)
            });
            if (undoHistory.Count > HistoryLimit) undoHistory.RemoveAt(0);
            redoHistory.Clear();
            message = "Component removed";
        }

        internal void DeleteInspectorPart(GameObject target)
        {
            if (dragAxis >= 0) throw new InvalidOperationException("Finish moving the part first.");
            DesignerAircraftPreview.DeletedPart part = preview.DeletePart(target);
            selected = null;
            RebuildSelection();
            undoHistory.Add(new HistoryChange {
                UndoAction = () => preview.RestorePart(part),
                RedoAction = () => { preview.DetachPart(part); selected = null; RebuildSelection(); }
            });
            if (undoHistory.Count > HistoryLimit) undoHistory.RemoveAt(0);
            redoHistory.Clear();
            message = "Part removed";
        }

        internal void RecordInspectorChange(object target, object before, object after, Action<object> setter)
        {
            if (!TracksInspectorTarget(target) || Equals(before, after)) return;
            Action<object> apply = value =>
            {
                if (target is UnityEngine.Object unityTarget && !unityTarget)
                    throw new InvalidOperationException("The inspected object was destroyed.");
                setter(value);
                preview.RefreshPreviewTransform(target);
                preview.MarkChanged();
            };
            preview.RefreshPreviewTransform(target);
            preview.MarkChanged();
            undoHistory.Add(new HistoryChange { UndoAction = () => apply(before), RedoAction = () => apply(after) });
            if (undoHistory.Count > HistoryLimit) undoHistory.RemoveAt(0);
            redoHistory.Clear();
        }

        private void Undo() => ApplyHistory(undoHistory, redoHistory, true);
        private void Redo() => ApplyHistory(redoHistory, undoHistory, false);

        private void ApplyHistory(List<HistoryChange> source, List<HistoryChange> destination, bool undo)
        {
            if (dragAxis >= 0 || InputFieldFocused()) return;
            if (source.Count == 0) { message = undo ? "Nothing to undo" : "Nothing to redo"; return; }
            HistoryChange change = source[source.Count - 1];
            if (change.UndoAction != null)
            {
                try
                {
                    replayingHistory = true;
                    if (undo) change.UndoAction(); else change.RedoAction();
                    source.RemoveAt(source.Count - 1);
                    destination.Add(change);
                    message = undo ? "Undo" : "Redo";
                }
                catch (Exception ex)
                {
                    message = "History failed: " + (ex.InnerException?.Message ?? ex.Message);
                    ExplorerCore.LogWarning("Could not apply Inspector history: " + ex);
                }
                finally { replayingHistory = false; }
                return;
            }
            List<HistoryPose> target = undo ? change.Before : change.After;
            foreach (HistoryPose pose in target)
                if (!pose.Transform) { message = "History unavailable: an aircraft part was destroyed."; return; }
            List<HistoryPose> current = CaptureHistory();
            try
            {
                RestoreHistory(target);
                preview.SyncTransforms();
                source.RemoveAt(source.Count - 1);
                destination.Add(change);
                message = undo ? "Undo" : "Redo";
            }
            catch (Exception ex)
            {
                try { RestoreHistory(current); preview.SyncTransforms(); }
                catch (Exception restoreError) { ExplorerCore.LogWarning("Could not restore designer history: " + restoreError); }
                message = "History failed: " + (ex.InnerException?.Message ?? ex.Message);
                ExplorerCore.LogWarning("Could not apply designer history: " + ex);
            }
        }

        private static void RestoreHistory(List<HistoryPose> poses)
        {
            foreach (HistoryPose pose in poses)
            {
                pose.Transform.localPosition = pose.Position;
                pose.Transform.localRotation = pose.Rotation;
                pose.Transform.localScale = pose.Scale;
            }
        }

        private static float AxisValue(Vector3 value, int axis) => axis == 0 ? value.x : axis == 1 ? value.y : value.z;
        private static Vector3 WithAxis(Vector3 value, int axis, float number)
        {
            if (axis == 0) value.x = number;
            else if (axis == 1) value.y = number;
            else value.z = number;
            return value;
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

        internal void ReportError(string text)
        {
            message = text;
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            if (!status) return;
            string name = selected ? selected.name : "Click an aircraft part";
            string count = connected && selection != null ? "  [" + selection.PartCount + " parts]" : string.Empty;
            status.text = message ?? (name + count + (preview.HasUnsavedChanges ? "  • Unsaved" : ""));
        }

        private static bool PointerOverUI()
            => EventSystem.current && EventSystem.current.IsPointerOverGameObject();

        private static bool InputFieldFocused()
        {
            if (!EventSystem.current || !EventSystem.current.currentSelectedGameObject) return false;
            GameObject obj = EventSystem.current.currentSelectedGameObject;
            InputField input = obj.GetComponent<InputField>();
            if (input) return input.isFocused;
            Component tmp = obj.GetComponents<Component>().FirstOrDefault(component => component && component.GetType().FullName == "TMPro.TMP_InputField");
            return tmp && (bool)(tmp.GetType().GetProperty("isFocused")?.GetValue(tmp, null) ?? false);
        }

        private void OnDestroy()
        {
            if (gizmoRoot) UnityEngine.Object.Destroy(gizmoRoot);
            if (lineMaterial) UnityEngine.Object.Destroy(lineMaterial);
        }
    }

}
