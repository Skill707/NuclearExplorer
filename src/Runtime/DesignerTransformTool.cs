using UnityEngine.EventSystems;
using System.Globalization;
using System.Collections;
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
        private static bool snappingEnabled;
        private static readonly float[] snapSteps = { 0.1f, 15f, 0.1f };
        private struct HistoryPose
        {
            internal Transform Transform;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal Vector3 Scale;
            internal bool IsRigBone;
            internal Vector3 RigPosition, RigScale;
            internal Quaternion RigRotation;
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
        private DesignerViewMode viewMode;
        private Transform selected;
        private Mode mode;
        private bool localSpace = true;
        private bool centerPivot;
        private bool connected = true;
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
        private Material selectionMaterial;
        private Image originMarker, massMarker, liftMarker;
        private Sprite markerSprite;
        private Texture2D markerTexture;
        private Type selectionPartType;
        private readonly LineRenderer[] lines = new LineRenderer[3];
        private readonly ButtonRef[] modeButtons = new ButtonRef[3];
        private readonly InputFieldRef[,] valueInputs = new InputFieldRef[3, 3];
        private readonly InputFieldRef[] aeroValueInputs = new InputFieldRef[2];
        private GameObject aeroValueRow;
        private Component displayedAeroPart;
        private ButtonRef spaceButton;
        private ButtonRef pivotButton;
        private ButtonRef selectionButton;
        private ButtonRef snapButton;
        private readonly InputFieldRef[] snapInputs = new InputFieldRef[3];
        private readonly ButtonRef[] aeroButtons = new ButtonRef[4];
        private bool showMass, showLift, showAreas, showJoints;
        private bool selectedAeroOnly;
        private ButtonRef aeroScopeButton;
        private GameObject aeroOverlay;
        private GameObject aeroLineRoot;
        private readonly List<LineRenderer> aeroLines = new();
        private readonly DesignerMeshReadback meshReadback = new();
        private DesignerMeshPicker meshPicker;
        private bool pendingMeshPick;
        private Ray pendingMeshRay;
        private float pendingMeshStarted;
        private int pendingMeshHit, lastMeshHit;
        private Ray lastMeshRay;
        private Vector2 pendingMeshMouse, lastMeshMouse;
        private bool lastMeshPickValid;
        private readonly List<Vector2> aeroProjectionPoints = new();
        private sealed class WingPlanform
        {
            internal Vector3[] Corners;
            internal float NextUpdate, Area, Span, RootChord, TipChord;
        }
        private readonly Dictionary<Component, WingPlanform> wingPlanforms = new();
        private Component nextPlanformPart;
        private Type unitPartType, aeroPartType;
        private FieldInfo massField, massCenterField, wingAreaField, liftCenterField, liftNormalField;
        private FieldInfo aeroPart2NacaField;
        private FieldInfo jointsField, connectedPartField, jointAnchorField;
        private GameObject jointLegend;
        private sealed class VisualTarget
        {
            internal Image Image;
            internal Component Part;
            internal Transform View;
            internal object Joint;
        }
        private readonly List<VisualTarget> aeroTargets = new();
        private readonly List<VisualTarget> jointTargets = new();
        private sealed class BoneVisual { internal Image Marker; internal BlenderRigBone Bone; }
        private readonly List<BoneVisual> boneVisuals = new();
        private readonly List<LineRenderer> boneLines = new();
        private GameObject boneLineRoot;
        private BlenderRigBone[] cachedBones = new BlenderRigBone[0];
        private float nextBoneScan;
        private Text status;
        private string message;
        private bool updateErrorReported;
        private bool replayingHistory;
        internal bool IsDragging => dragAxis >= 0;
        internal bool IsTyping => InputFieldFocused();
        internal Transform Selected => selected;
        internal int SelectionRevision { get; private set; }
        internal Vector3 SelectedCenter => selected && selection != null ? selection.Center(selected) : preview.PreviewRoot.transform.position;

        internal void Initialize(DesignerAircraftPreview owner, GameObject overlay)
        {
            preview = owner ?? throw new ArgumentNullException(nameof(owner));
            viewMode = new DesignerViewMode(preview);
            meshPicker = new DesignerMeshPicker(preview, meshReadback);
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
                    if (pendingMeshPick && InputManager.GetKeyDown(KeyCode.Escape))
                    {
                        pendingMeshPick = false;
                        message = "Selection cancelled";
                    }
                    if (dragAxis >= 0 && InputManager.GetKeyDown(KeyCode.Escape))
                    {
                        dragSelection.Restore();
                        RestoreSelectedBoneInput(dragBefore);
                        preview.SyncTransforms();
                        dragAxis = -1;
                        dragBefore = null;
                        message = "Transform cancelled";
                    }
                    if (InputManager.GetKeyDown(KeyCode.Alpha1)) SetMode(0);
                    if (InputManager.GetKeyDown(KeyCode.Alpha2)) SetMode(1);
                    if (InputManager.GetKeyDown(KeyCode.Alpha3)) SetMode(2);
                    bool control = InputManager.GetKey(KeyCode.LeftControl) || InputManager.GetKey(KeyCode.RightControl);
                    bool alt = InputManager.GetKey(KeyCode.LeftAlt) || InputManager.GetKey(KeyCode.RightAlt);
                    if (!control && dragAxis < 0 && InputManager.GetKeyDown(KeyCode.H))
                    {
                        if (alt)
                        {
                            viewMode.ShowAll();
                            message = "Hidden parts shown";
                        }
                        else HideSelected();
                    }
                    if (alt && !control && dragAxis < 0 && InputManager.GetKeyDown(KeyCode.Z))
                    {
                        viewMode.SetXRay(!viewMode.XRay);
                        message = viewMode.XRay ? "X-Ray on" : "X-Ray off";
                    }
                    if (control && !alt && dragAxis < 0)
                    {
                        if (InputManager.GetKeyDown(KeyCode.Z)) Undo();
                        else if (InputManager.GetKeyDown(KeyCode.Y)) Redo();
                    }
                }
                viewMode.Update();
                if (!MouseInspector.Inspecting) HandleMouse();
                DrawGizmos();
                DrawSelection();
                DrawBones();
                meshReadback.Update();
                ProcessMeshPick();
                UpdateAeroOverlay();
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

        private void HideSelected()
        {
            if (!selected) { message = "Select a part first"; return; }
            string name = selected.name;
            if (viewMode.Hide(selected) == 0) { message = "No renderers to hide"; return; }
            pendingMeshPick = false;
            lastMeshPickValid = false;
            selected = null;
            RebuildSelection();
            message = "Hidden " + name + " (Alt+H to show)";
        }

        private void HandleMouse()
        {
            Camera camera = Camera.main;
            if (!camera) return;
            Vector2 mouse = InputManager.MousePosition;
            if (pendingMeshPick && InputManager.GetMouseButtonDown(0) && PointerOverUI()) pendingMeshPick = false;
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
            if (CanUseGizmo() && !PointerOverUI() && TryHitAxis(camera, mouse, out int hovered, out _, out _)) hoverAxis = hovered;
            if (!InputManager.GetMouseButtonDown(0) || PointerOverUI()) return;
            bool alternate = InputManager.GetKey(KeyCode.LeftAlt) || InputManager.GetKey(KeyCode.RightAlt);
            if (!alternate && CanUseGizmo() && TryHitAxis(camera, mouse, out int axis, out Vector2 direction, out float pixelLength))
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
            pendingMeshRay = camera.ScreenPointToRay(mouse);
            pendingMeshMouse = mouse;
            bool sameRay = lastMeshPickValid && (lastMeshMouse - mouse).sqrMagnitude <= 36f &&
                (lastMeshRay.origin - pendingMeshRay.origin).sqrMagnitude < 0.0001f &&
                Vector3.Dot(lastMeshRay.direction, pendingMeshRay.direction) > 0.99999f;
            pendingMeshHit = alternate && sameRay ? lastMeshHit + 1 : 0;
            pendingMeshStarted = Time.realtimeSinceStartup;
            pendingMeshPick = true;
            message = null;
        }

        private void ProcessMeshPick()
        {
            if (!pendingMeshPick) return;
            if (MouseInspector.Inspecting) { pendingMeshPick = false; return; }
            DesignerMeshPicker.Result result = meshPicker.Pick(pendingMeshRay, pendingMeshHit, out Transform target, out int hitCount);
            if (result == DesignerMeshPicker.Result.Loading)
            {
                if (Time.realtimeSinceStartup - pendingMeshStarted > 15f)
                { pendingMeshPick = false; message = "Mesh selection timed out."; }
                else message = "Loading mesh for selection…";
                return;
            }
            pendingMeshPick = false;
            if (result == DesignerMeshPicker.Result.Unavailable)
            { message = "Mesh data unavailable for selection."; return; }
            selected = result == DesignerMeshPicker.Result.Hit ? target : null;
            SelectionRevision++;
            lastMeshPickValid = result == DesignerMeshPicker.Result.Hit;
            if (lastMeshPickValid)
            {
                lastMeshRay = pendingMeshRay;
                lastMeshMouse = pendingMeshMouse;
                lastMeshHit = pendingMeshHit % hitCount;
            }
            RebuildSelection();
            message = pendingMeshHit > 0 && hitCount > 1 ? "Mesh " + (lastMeshHit + 1) + "/" + hitCount + ": " + selected.name : null;
        }

        private void ApplyDrag(Vector2 mouse)
        {
            if (!selected) { dragAxis = -1; return; }
            float pixels = Vector2.Dot(mouse - dragMouse, dragScreenDirection);
            bool snap = snappingEnabled || InputManager.GetKey(KeyCode.LeftControl) || InputManager.GetKey(KeyCode.RightControl);
            if (mode == Mode.Translate)
            {
                float distance = pixels * dragUnitsPerPixel;
                if (snap) distance = Mathf.Round(distance / snapSteps[0]) * snapSteps[0];
                dragSelection.Translate(dragWorldAxis * distance);
            }
            else if (mode == Mode.Rotate)
            {
                float degrees = pixels / dragRingRadius * Mathf.Rad2Deg;
                if (snap) degrees = Mathf.Round(degrees / snapSteps[1]) * snapSteps[1];
                dragSelection.Rotate(Quaternion.AngleAxis(degrees, dragWorldAxis), dragPivot);
            }
            else
            {
                float factor = Mathf.Max(0.001f, 1f + pixels * dragUnitsPerPixel / Mathf.Max(0.0001f, dragGizmoSize));
                if (snap) factor = Mathf.Max(0.001f, 1f + Mathf.Round((factor - 1f) / snapSteps[2]) * snapSteps[2]);
                Vector3 scale = Vector3.one;
                if (dragAxis == 0) scale.x = factor;
                else if (dragAxis == 1) scale.y = factor;
                else scale.z = factor;
                dragSelection.Scale(scale, dragFrame, dragPivot);
            }
            CaptureBoneEdit();
            preview.SyncTransforms();
            message = null;
        }

        private void CaptureBoneEdit()
        {
            BlenderRigBone bone = selected ? selected.GetComponent<BlenderRigBone>() : null;
            BlenderRigLink rig = bone ? bone.GetComponentInParent<BlenderRigLink>() : null;
            if (!bone || !rig) return;
            HistoryPose start = dragBefore != null ? dragBefore.FirstOrDefault(item => item.Transform == selected && item.IsRigBone) : default;
            if (dragAxis >= 0 && start.IsRigBone)
                rig.CaptureBoneEdit(bone, Matrix4x4.TRS(start.Position, start.Rotation, start.Scale),
                    Matrix4x4.TRS(start.RigPosition, start.RigRotation, start.RigScale));
            else rig.CaptureBoneEdit(bone);
        }

        private void RestoreSelectedBoneInput(List<HistoryPose> before)
        {
            if (before == null || !selected) return;
            HistoryPose saved = before.FirstOrDefault(item => item.Transform == selected && item.IsRigBone);
            if (!saved.IsRigBone) return;
            BlenderRigBone bone = selected.GetComponent<BlenderRigBone>();
            BlenderRigLink rig = bone ? bone.GetComponentInParent<BlenderRigLink>() : null;
            if (rig) rig.SetBoneInput(bone, saved.RigPosition, saved.RigRotation, saved.RigScale);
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

        private Quaternion AxisOrientation() => localSpace && selected ? selected.rotation : preview.GlobalAxes;

        private Vector3 GizmoPosition()
        {
            if (!selected) return Vector3.zero;
            if (selected.GetComponent<BlenderRigBone>()) return selected.position;
            return centerPivot && selection != null ? selection.Center(selected) : selected.position;
        }

        private void RebuildSelection()
        {
            selection = selected ? DesignerSelectionGroup.Create(preview, selected, connected) : null;
        }

        internal bool CanSelectInspectorTarget(object target)
            => preview != null && preview.TryGetInspectorPreviewTransform(target, out _);

        internal void SelectInspectorTarget(object target)
        {
            if (dragAxis >= 0 || preview == null || !preview.TryGetInspectorPreviewTransform(target, out Transform view)) return;
            SelectPreviewPart(view);
        }

        internal void SelectPreviewPart(Transform view)
        {
            if (dragAxis >= 0 || !view || preview == null || !preview.TryGetPrefabTransform(view, out _)) return;
            pendingMeshPick = false;
            lastMeshPickValid = false;
            selected = view;
            SelectionRevision++;
            RebuildSelection();
            message = null;
        }

        internal bool IsPartHidden(Transform view) => viewMode != null && view && viewMode.IsHidden(view);

        internal void TogglePartVisibility(Transform view)
        {
            if (dragAxis >= 0 || !view || viewMode == null) return;
            if (viewMode.IsHidden(view)) viewMode.Show(view);
            else if (viewMode.Hide(view) == 0) { message = "No renderers to hide"; return; }
            if (selected && viewMode.IsHidden(selected)) { selected = null; RebuildSelection(); }
            pendingMeshPick = false;
            lastMeshPickValid = false;
        }

        internal void InspectPreviewPart(Transform view)
        {
            if (!view || preview == null || !preview.TryGetPrefabTransform(view, out Transform prefab) || !prefab) return;
            UIManager.ShowMenu = true;
            InspectorManager.Inspect(prefab.gameObject);
        }

        private void DrawGizmos()
        {
            Camera camera = Camera.main;
            bool visible = CanUseGizmo() && camera;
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

        private bool CanUseGizmo()
        {
            if (!selected) return false;
            return true;
        }

        private void DrawBones()
        {
            Camera camera = Camera.main;
            if (!camera || !preview.PreviewRoot) return;
            if (Time.unscaledTime >= nextBoneScan)
            {
                nextBoneScan = Time.unscaledTime + 0.5f;
                cachedBones = preview.PreviewRoot.GetComponentsInChildren<BlenderRigBone>(true);
            }
            if (!boneLineRoot) boneLineRoot = new GameObject("NuclearExplorer_DesignerBoneLines");
            int count = 0;
            foreach (BlenderRigBone bone in cachedBones)
            {
                if (!bone || !bone.gameObject.activeInHierarchy || !preview.TryGetPrefabTransform(bone.transform, out _)) continue;
                LineRenderer line;
                BoneVisual visual;
                if (count < boneLines.Count) { line = boneLines[count]; visual = boneVisuals[count]; }
                else
                {
                    var obj = new GameObject("BoneLine" + count);
                    obj.transform.SetParent(boneLineRoot.transform, false);
                    line = obj.AddComponent<LineRenderer>();
                    line.useWorldSpace = true; line.sharedMaterial = lineMaterial;
                    boneLines.Add(line);
                    visual = new BoneVisual(); boneVisuals.Add(visual);
                }
                count++;
                Vector3 head = bone.transform.position;
                Vector3 tail = bone.transform.TransformPoint(Vector3.forward * bone.length);
                Color color = selected == bone.transform ? Color.yellow : new Color(0.3f, 0.8f, 1f);
                line.gameObject.SetActive(true);
                SetLineCount(line, 2); SetLineColor(line, color);
                SetLineWidth(line, Mathf.Clamp(Vector3.Distance(camera.transform.position, head) * 0.001f, 0.003f, 0.06f));
                line.SetPosition(0, head); line.SetPosition(1, tail);
                visual.Bone = bone;
                DrawMarker(ref visual.Marker, camera, (head + tail) * 0.5f, color, 12f);
                if (!visual.Marker) continue;
                visual.Marker.raycastTarget = true;
                DesignerVisualClick click = visual.Marker.GetComponent<DesignerVisualClick>();
                if (!click)
                {
                    click = visual.Marker.gameObject.AddComponent<DesignerVisualClick>();
                    BoneVisual captured = visual;
                    click.Click = () => { if (captured.Bone) SelectPreviewPart(captured.Bone.transform); };
                }
            }
            for (int i = count; i < boneLines.Count; i++)
            {
                if (boneLines[i]) boneLines[i].gameObject.SetActive(false);
                if (boneVisuals[i].Marker) boneVisuals[i].Marker.gameObject.SetActive(false);
            }
        }

        private void CreateGizmos()
        {
            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (!shader) throw new InvalidOperationException("The gizmo shader is unavailable.");
            lineMaterial = new Material(shader);
            lineMaterial.SetInt("_SrcBlend", 5);
            lineMaterial.SetInt("_DstBlend", 10);
            lineMaterial.SetInt("_ZWrite", 0);
            lineMaterial.SetInt("_ZTest", 8);
            lineMaterial.SetInt("_Cull", 0);
            lineMaterial.renderQueue = 4000;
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

        private void DrawSelection()
        {
            Camera camera = Camera.main;
            if (!selected || !camera || !selected.gameObject.activeInHierarchy)
            {
                HideMarker(originMarker);
                return;
            }
            DrawMarker(ref originMarker, camera, selected.position, new Color(1f, 0.45f, 0.03f), 12f);

            if (!selectionMaterial)
            {
                Shader shader = Shader.Find("Hidden/Internal-Colored");
                if (!shader) return;
                selectionMaterial = new Material(shader);
                selectionMaterial.SetColor("_Color", new Color(1f, 0.72f, 0.08f, 0.14f));
                selectionMaterial.SetInt("_SrcBlend", 5);
                selectionMaterial.SetInt("_DstBlend", 10);
                selectionMaterial.SetInt("_ZWrite", 0);
                selectionMaterial.SetInt("_ZTest", 4);
                selectionMaterial.SetInt("_Cull", 2);
                selectionMaterial.renderQueue = 3100;
            }
            if (selectionPartType == null)
                selectionPartType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnitPart", false)).FirstOrDefault(t => t != null);
            foreach (MeshFilter filter in selected.GetComponentsInChildren<MeshFilter>(true))
            {
                if (!filter || !filter.sharedMesh || !filter.gameObject.activeInHierarchy || !BelongsToSelectedPart(filter.transform)) continue;
                Renderer renderer = filter.GetComponent<Renderer>();
                if (!renderer || !renderer.enabled) continue;
                DrawSelectionMesh(filter.sharedMesh, filter.transform, renderer.gameObject.layer, camera);
            }
            foreach (SkinnedMeshRenderer renderer in selected.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!renderer || !renderer.sharedMesh || !renderer.enabled || !renderer.gameObject.activeInHierarchy || !BelongsToSelectedPart(renderer.transform)) continue;
                DrawSelectionMesh(renderer.sharedMesh, renderer.transform, renderer.gameObject.layer, camera);
            }
        }

        private bool BelongsToSelectedPart(Transform node)
        {
            if (selectionPartType == null) return true;
            for (Transform current = node; current && current != selected; current = current.parent)
                if (preview.TryGetPrefabTransform(current, out Transform source) && source)
                    foreach (Component part in source.GetComponents(selectionPartType))
                        if (part && !preview.IsRemovedComponent(part)) return false;
            return true;
        }

        private void DrawSelectionMesh(Mesh mesh, Transform target, int layer, Camera camera)
        {
            Matrix4x4 matrix = target.localToWorldMatrix;
            for (int i = 0; i < mesh.subMeshCount; i++)
                Graphics.DrawMesh(mesh, matrix, selectionMaterial, layer, camera, i);
        }

        private static void HideMarker(Image marker)
        {
            if (marker) marker.gameObject.SetActive(false);
        }

        private void DrawMarker(ref Image marker, Camera camera, Vector3 worldPosition, Color color, float size)
        {
            if (!UIManager.UIRoot || !UIManager.UICanvas) return;
            if (!aeroOverlay)
            {
                aeroOverlay = UIFactory.CreateUIObject("DesignerMarkers", UIManager.UIRoot);
                aeroOverlay.transform.SetAsFirstSibling();
                var overlay = (RectTransform)aeroOverlay.transform;
                overlay.anchorMin = Vector2.zero; overlay.anchorMax = Vector2.one;
                overlay.offsetMin = Vector2.zero; overlay.offsetMax = Vector2.zero;
                overlay.pivot = new Vector2(0.5f, 0.5f);
            }
            if (!markerSprite)
            {
                markerTexture = new Texture2D(32, 32, TextureFormat.RGBA32, false);
                var pixels = new Color32[32 * 32];
                for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++)
                {
                    float radius = Mathf.Sqrt((x - 15.5f) * (x - 15.5f) + (y - 15.5f) * (y - 15.5f));
                    byte alpha = (byte)(Mathf.Clamp01(15.5f - radius) * 255f);
                    pixels[y * 32 + x] = new Color32(255, 255, 255, alpha);
                }
                markerTexture.SetPixels32(pixels);
                markerTexture.Apply();
                markerSprite = Sprite.Create(markerTexture, new Rect(0, 0, 32, 32), new Vector2(0.5f, 0.5f));
            }
            if (!marker)
            {
                GameObject obj = UIFactory.CreateUIObject("DesignerMarker", aeroOverlay);
                marker = obj.AddComponent<Image>();
                marker.sprite = markerSprite;
                marker.raycastTarget = false;
                var rect = (RectTransform)obj.transform;
                rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
                rect.pivot = new Vector2(0.5f, 0.5f);
                rect.sizeDelta = new Vector2(size, size);
            }
            Vector3 screen = camera.WorldToScreenPoint(worldPosition);
            bool visible = screen.z > 0f && screen.x >= 0f && screen.x <= Screen.width && screen.y >= 0f && screen.y <= Screen.height;
            marker.gameObject.SetActive(visible);
            if (!visible) return;
            aeroOverlay.SetActive(true);
            if (RectTransformUtility.ScreenPointToLocalPointInRectangle((RectTransform)aeroOverlay.transform, screen,
                UIManager.UICanvas.worldCamera, out Vector2 position))
                ((RectTransform)marker.transform).anchoredPosition = position;
            marker.color = color;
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
            UIFactory.SetLayoutElement(toolbar, minWidth: 610, minHeight: 270, flexibleWidth: 9999, flexibleHeight: 9999);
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
            selectionButton = UIFactory.CreateButton(toolbar, "Selection", "Connected");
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
                Text label = UIFactory.CreateLabel(toolbar, "ValueLabel" + row, rowNames[row], TextAnchor.MiddleLeft, Color.white, true, 13);
                PositionRect((RectTransform)label.transform, 8f, -66f - row * 27f, 75f, 24f);
                label.raycastTarget = false;
                for (int axis = 0; axis < 3; axis++)
                {
                    int capturedRow = row, capturedAxis = axis;
                    float x = 86f + axis * 169f;
                    Text axisLabel = UIFactory.CreateLabel(toolbar, "ValueAxis" + row + axis, axisNames[axis], TextAnchor.MiddleCenter, Colors[axis], true, 13);
                    PositionRect((RectTransform)axisLabel.transform, x, -66f - row * 27f, 18f, 24f);
                    axisLabel.raycastTarget = false;
                    InputFieldRef input = UIFactory.CreateInputField(toolbar, "Value" + row + axis, "—");
                    PositionRect(input.Transform, x + 20f, -66f - row * 27f, 135f, 24f);
                    input.Component.textComponent.fontSize = 13;
                    input.Component.GetOnEndEdit().AddListener(value => ApplyInput(capturedRow, capturedAxis, value));
                    valueInputs[row, axis] = input;
                }
            }
            string[] aeroNames = { "CoM", "CoL (estimate)", "AeroPart areas", "Joints" };
            float[] aeroX = { 5f, 89f, 218f, 347f };
            float[] aeroWidth = { 80f, 125f, 125f, 80f };
            for (int i = 0; i < aeroNames.Length; i++)
            {
                int index = i;
                ButtonRef button = UIFactory.CreateButton(toolbar, "AeroDisplay" + i, aeroNames[i]);
                PositionButton(button, aeroX[i], -149f, aeroWidth[i], 25f);
                button.OnClick += () => ToggleAero(index);
                aeroButtons[i] = button;
            }
            UpdateAeroButtons();
            aeroScopeButton = UIFactory.CreateButton(toolbar, "AeroSelectedOnly", "Selected only");
            PositionButton(aeroScopeButton, 431f, -149f, 174f, 25f);
            aeroScopeButton.OnClick += () => { selectedAeroOnly = !selectedAeroOnly; UpdateAeroButtons(); };
            UpdateAeroButtons();
            jointLegend = UIFactory.CreateUIObject("JointLegend", toolbar);
            PositionRect((RectTransform)jointLegend.transform, 8f, -180f, 450f, 18f);
            Text parentLegend = UIFactory.CreateLabel(jointLegend, "Parent", "Parent →", TextAnchor.MiddleLeft, new Color(0.35f, 1f, 0.45f), true, 11);
            PositionRect((RectTransform)parentLegend.transform, 0f, 0f, 65f, 18f, false);
            Text childLegend = UIFactory.CreateLabel(jointLegend, "Child", "Child", TextAnchor.MiddleLeft, new Color(1f, 0.65f, 0.15f), true, 11);
            PositionRect((RectTransform)childLegend.transform, 65f, 0f, 48f, 18f, false);
            Text jointLabel = UIFactory.CreateLabel(jointLegend, "Joint", "● Joint (click) · grey: unknown", TextAnchor.MiddleLeft, new Color(0.85f, 0.55f, 1f), true, 11);
            PositionRect((RectTransform)jointLabel.transform, 115f, 0f, 280f, 18f, false);
            parentLegend.raycastTarget = childLegend.raycastTarget = jointLabel.raycastTarget = false;
            jointLegend.SetActive(false);

            snapButton = UIFactory.CreateButton(toolbar, "SnapToggle", "Snap");
            PositionButton(snapButton, 5f, -205f, 90f, 25f);
            snapButton.OnClick += () => { if (dragAxis >= 0) return; snappingEnabled = !snappingEnabled; UpdateSnapButton(); };
            string[] snapNames = { "Move", "Angle°", "Scale×" };
            for (int i = 0; i < snapNames.Length; i++)
            {
                int index = i;
                float x = 103f + 155f * i;
                Text label = UIFactory.CreateLabel(toolbar, "SnapLabel" + i, snapNames[i], TextAnchor.MiddleLeft, Color.white, true, 11);
                PositionRect((RectTransform)label.transform, x, -205f, 52f, 25f);
                label.raycastTarget = false;
                InputFieldRef input = UIFactory.CreateInputField(toolbar, "SnapStep" + i, "step");
                PositionRect(input.Transform, x + 53f, -205f, 88f, 25f);
                input.Component.textComponent.fontSize = 13;
                input.Text = snapSteps[i].ToString("G7", CultureInfo.InvariantCulture);
                input.Component.GetOnEndEdit().AddListener(value => SetSnapStep(index, value));
                snapInputs[i] = input;
            }
            UpdateSnapButton();
            status = UIFactory.CreateLabel(toolbar, "DesignerStatus", "Click an aircraft part", TextAnchor.MiddleLeft, Color.white, true, 12);
            var statusRect = (RectTransform)status.transform;
            PositionRect(statusRect, 8f, -235f, 594f, 26f);
            status.raycastTarget = false;

            aeroValueRow = UIFactory.CreateUIObject("AeroPartValues", toolbar);
            PositionRect((RectTransform)aeroValueRow.transform, 5f, -265f, 600f, 25f);
            string[] fieldNames = { "Mass", "WingArea" };
            for (int i = 0; i < fieldNames.Length; i++)
            {
                int index = i;
                float x = i * 295f;
                Text label = UIFactory.CreateLabel(aeroValueRow, fieldNames[i] + "Label", fieldNames[i], TextAnchor.MiddleLeft, Color.white, true, 13);
                PositionRect((RectTransform)label.transform, x, 0f, 80f, 24f, false);
                label.raycastTarget = false;
                InputFieldRef input = UIFactory.CreateInputField(aeroValueRow, fieldNames[i], "—");
                PositionRect(input.Transform, x + 85f, 0f, 190f, 24f, false);
                input.Component.textComponent.fontSize = 13;
                input.Component.GetOnEndEdit().AddListener(value => ApplyAeroValue(index, value));
                aeroValueInputs[i] = input;
            }
            aeroValueRow.SetActive(false);
        }

        private static void PositionRect(RectTransform rect, float x, float y, float width, float height, bool stretchWithToolbar = true)
        {
            rect.anchorMin = new Vector2(stretchWithToolbar ? x / 610f : 0f, 1f);
            rect.anchorMax = new Vector2(stretchWithToolbar ? (x + width) / 610f : 0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(stretchWithToolbar ? 0f : x, y);
            rect.sizeDelta = new Vector2(stretchWithToolbar ? 0f : width, height);
        }

        private static void PositionButton(ButtonRef button, float x, float y, float width, float height)
        {
            var rect = (RectTransform)button.Component.transform;
            PositionRect(rect, x, y, width, height);
            button.ButtonText.fontSize = 13;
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

        private void UpdateSnapButton()
        {
            if (snapButton == null) return;
            RuntimeHelper.SetColorBlock(snapButton.Component,
                snappingEnabled ? new Color(0.2f, 0.45f, 0.31f) : new Color(0.25f, 0.25f, 0.25f));
        }

        private void SetSnapStep(int index, string text)
        {
            if ((!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) &&
                 !float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)) ||
                float.IsNaN(value) || float.IsInfinity(value) || value < 0.000001f || value > 1000000f)
            {
                message = "Snap step must be between 0.000001 and 1000000.";
            }
            else
            {
                snapSteps[index] = value;
                message = null;
            }
            snapInputs[index].Text = snapSteps[index].ToString("G7", CultureInfo.InvariantCulture);
        }

        private void ToggleAero(int index)
        {
            if (index == 0) showMass = !showMass;
            else if (index == 1) showLift = !showLift;
            else if (index == 2) showAreas = !showAreas;
            else showJoints = !showJoints;
            UpdateAeroButtons();
            if (!showMass) HideMarker(massMarker);
            if (!showLift) HideMarker(liftMarker);
            if (!showAreas) HideVisualTargets(aeroTargets, 0);
            if (!showJoints) HideVisualTargets(jointTargets, 0);
            if (jointLegend) jointLegend.SetActive(showJoints);
            if (!showLift && !showAreas && !showJoints && aeroLineRoot) aeroLineRoot.SetActive(false);
        }

        private void UpdateAeroButtons()
        {
            bool[] values = { showMass, showLift, showAreas, showJoints };
            for (int i = 0; i < aeroButtons.Length; i++)
                if (aeroButtons[i] != null)
                    RuntimeHelper.SetColorBlock(aeroButtons[i].Component,
                        values[i] ? new Color(0.2f, 0.45f, 0.31f) : new Color(0.25f, 0.25f, 0.25f));
            if (aeroScopeButton != null)
                RuntimeHelper.SetColorBlock(aeroScopeButton.Component,
                    selectedAeroOnly ? new Color(0.2f, 0.45f, 0.31f) : new Color(0.25f, 0.25f, 0.25f));
        }

        private Component SelectedAeroPart()
        {
            if (!selected || aeroPartType == null || !preview.TryGetPrefabTransform(selected, out Transform source)) return null;
            for (Transform node = source; node && preview.ContainsPrefabObject(node); node = node.parent)
                foreach (Component part in node.GetComponents(aeroPartType))
                    if (part && !preview.IsRemovedComponent(part)) return part;
            return null;
        }

        private void EnsureAeroMetadata()
        {
            if (unitPartType != null) return;
            unitPartType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnitPart", false)).FirstOrDefault(t => t != null);
            aeroPartType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AeroPart", false)).FirstOrDefault(t => t != null);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            massField = unitPartType?.GetField("mass", flags);
            massCenterField = unitPartType?.GetField("centerOfMass", flags);
            wingAreaField = aeroPartType?.GetField("wingArea", flags);
            liftCenterField = aeroPartType?.GetField("centerOfLift", flags);
            liftNormalField = aeroPartType?.GetField("liftNormal", flags);
            if (massField == null || massCenterField == null || wingAreaField == null || liftCenterField == null || liftNormalField == null)
            {
                unitPartType = null;
                throw new InvalidOperationException("Aircraft mass or aerodynamic fields are unavailable.");
            }
        }

        private void EnsureJointMetadata()
        {
            if (jointsField != null && connectedPartField != null && jointAnchorField != null) return;
            Type jointType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("PartJoint", false)).FirstOrDefault(t => t != null);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            jointsField = aeroPartType?.GetField("joints", flags);
            connectedPartField = jointType?.GetField("connectedPart", flags);
            jointAnchorField = jointType?.GetField("anchor", flags);
            if (jointsField == null || connectedPartField == null || jointAnchorField == null)
                throw new InvalidOperationException("AeroPart joint fields are unavailable.");
        }

        private bool HasLiftProfile(Component part)
        {
            Type type = part.GetType();
            if (type.FullName != "NuclearExplorer.Rotor.AeroPart2") return true;
            if (aeroPart2NacaField == null)
                aeroPart2NacaField = type.GetField("NACA", BindingFlags.Instance | BindingFlags.Public)
                    ?? throw new MissingFieldException(type.FullName, "NACA");
            string code = (aeroPart2NacaField.GetValue(part) as string ?? string.Empty).Trim();
            if (code.StartsWith("NACA", StringComparison.OrdinalIgnoreCase)) code = code.Substring(4).Trim();
            if (code.Length != 4) return false;
            for (int i = 0; i < code.Length; i++)
                if (code[i] < '0' || code[i] > '9') return false;
            return code[2] != '0' || code[3] != '0';
        }

        private void UpdateAeroOverlay()
        {
            if (!showMass && !showLift && !showAreas && !showJoints) return;
            Camera camera = Camera.main;
            if (!camera || !UIManager.UIRootRect) return;
            EnsureAeroMetadata();
            if (showJoints) EnsureJointMetadata();
            Component selectedPart = selectedAeroOnly ? SelectedAeroPart() : null;
            nextPlanformPart = null;
            float earliestPlanform = float.PositiveInfinity;
            if (showAreas)
                foreach (var candidate in wingPlanforms)
                    if (candidate.Key && (!selectedAeroOnly || candidate.Key == selectedPart) && preview.ContainsPrefabObject(candidate.Key) && !preview.IsRemovedComponent(candidate.Key) &&
                        candidate.Value.NextUpdate <= Time.unscaledTime && candidate.Value.NextUpdate < earliestPlanform)
                    { nextPlanformPart = candidate.Key; earliestPlanform = candidate.Value.NextUpdate; }
            Vector3 massSum = Vector3.zero, liftSum = Vector3.zero;
            float totalMass = 0f, totalArea = 0f;
            int usedLines = 0, usedAeroTargets = 0, usedJointTargets = 0;
            foreach (var pair in preview.MappedTransforms)
            {
                Transform view = pair.Key, prefab = pair.Value;
                if (!view || !prefab) continue;
                foreach (Component part in prefab.GetComponents(unitPartType))
                {
                    if (!part || preview.IsRemovedComponent(part)) continue;
                    if (showMass)
                    {
                        float mass = (float)massField.GetValue(part);
                        Transform center = massCenterField.GetValue(part) as Transform;
                        if (mass > 0f && !float.IsNaN(mass) && !float.IsInfinity(mass) &&
                            TryPreviewPoint(center, view, Vector3.zero, out Vector3 point))
                        { massSum += point * mass; totalMass += mass; }
                    }
                    bool includedAero = aeroPartType.IsInstanceOfType(part) && (!selectedAeroOnly || part == selectedPart);
                    if ((showLift || showAreas) && includedAero)
                    {
                        float area = (float)wingAreaField.GetValue(part);
                        Transform normal = liftNormalField.GetValue(part) as Transform;
                        Vector3 offset = (Vector3)liftCenterField.GetValue(part);
                        if (!float.IsNaN(area) && !float.IsInfinity(area) && TryPreviewPoint(normal, view, offset, out Vector3 point))
                        {
                            bool liftActive = area > 0f && (!showLift || HasLiftProfile(part));
                            if (showLift && liftActive) { liftSum += point * area; totalArea += area; }
                            bool hiddenPart = viewMode.IsHidden(view);
                            if (showAreas && !hiddenPart)
                                DrawVisualTarget(aeroTargets, ref usedAeroTargets, camera, point,
                                    new Color(0.25f, 0.95f, 0.55f), part, view, null);
                            Transform liftView = view;
                            if (normal && !preview.TryGetPreviewTransform(normal, out liftView)) liftView = null;
                            if (liftView)
                            {
                                Vector3 direction = liftView.up.normalized;
                                if (showLift && !hiddenPart && liftActive)
                                    DrawLiftArrow(camera, ref usedLines, point, direction, liftView.right, area);
                                if (showAreas && !hiddenPart && GetCachedPlanform(part, view, liftView, point, out Vector3[] corners))
                                {
                                    DrawWingPlanform(camera, ref usedLines, corners);
                                }
                            }
                        }
                    }
                    if (showJoints && includedAero && !viewMode.IsHidden(view))
                        DrawPartJoints(camera, part, view, ref usedLines, ref usedJointTargets);
                }
            }
            if (showMass && totalMass > 0f) DrawMarker(ref massMarker, camera, massSum / totalMass, Color.yellow, 14f);
            else HideMarker(massMarker);
            if (showLift && totalArea > 0f) DrawMarker(ref liftMarker, camera, liftSum / totalArea, Color.cyan, 14f);
            else HideMarker(liftMarker);
            HideVisualTargets(aeroTargets, usedAeroTargets);
            HideVisualTargets(jointTargets, usedJointTargets);
            for (int i = usedLines; i < aeroLines.Count; i++) if (aeroLines[i]) aeroLines[i].gameObject.SetActive(false);
        }

        private bool GetCachedPlanform(Component part, Transform view, Transform lift, Vector3 origin, out Vector3[] corners)
        {
            if (!wingPlanforms.TryGetValue(part, out WingPlanform planform))
                wingPlanforms.Add(part, planform = new WingPlanform());
            if (part == nextPlanformPart)
            {
                planform.NextUpdate = Time.unscaledTime + 0.25f;
                if (TryGetWingPlanform(view, lift, origin, out Vector3[] world, out float area,
                    out float span, out float rootChord, out float tipChord))
                {
                    planform.Corners = new Vector3[world.Length];
                    for (int i = 0; i < world.Length; i++) planform.Corners[i] = view.InverseTransformPoint(world[i]);
                    planform.Area = area; planform.Span = span;
                    planform.RootChord = rootChord; planform.TipChord = tipChord;
                }
                else planform.Corners = null;
            }
            if (planform.Corners == null) { corners = null; return false; }
            corners = new Vector3[planform.Corners.Length];
            for (int i = 0; i < corners.Length; i++) corners[i] = view.TransformPoint(planform.Corners[i]);
            return true;
        }

        private bool TryPreviewPoint(Transform source, Transform fallback, Vector3 offset, out Vector3 position)
        {
            Transform target = fallback;
            if (source && (!preview.TryGetPreviewTransform(source, out target) || !target))
            { position = Vector3.zero; return false; }
            position = target.TransformPoint(offset);
            return true;
        }

        private void DrawVisualTarget(List<VisualTarget> pool, ref int used, Camera camera, Vector3 point,
            Color color, Component part, Transform view, object joint)
        {
            VisualTarget target;
            if (used < pool.Count) target = pool[used];
            else { target = new VisualTarget(); pool.Add(target); }
            used++;
            DrawMarker(ref target.Image, camera, point, color, joint == null ? 15f : 19f);
            if (!target.Image) return;
            target.Part = part; target.View = view; target.Joint = joint;
            target.Image.raycastTarget = true;
            DesignerVisualClick click = target.Image.GetComponent<DesignerVisualClick>();
            if (!click)
            {
                click = target.Image.gameObject.AddComponent<DesignerVisualClick>();
                VisualTarget captured = target;
                click.Click = () => OpenVisualTarget(captured);
            }
            if (showAreas && showJoints && target.Image.gameObject.activeSelf)
            {
                var rect = (RectTransform)target.Image.transform;
                rect.anchoredPosition += new Vector2(joint == null ? -9f : 9f, 0f);
            }
        }

        private static void HideVisualTargets(List<VisualTarget> pool, int first)
        {
            for (int i = first; i < pool.Count; i++) if (pool[i].Image) pool[i].Image.gameObject.SetActive(false);
        }

        private void OpenVisualTarget(VisualTarget target)
        {
            if (!target.Part || !target.View || !preview.ContainsPrefabObject(target.Part)) return;
            pendingMeshPick = false;
            lastMeshPickValid = false;
            selected = target.View;
            SelectionRevision++;
            RebuildSelection();
            UIManager.ShowMenu = true;
            if (target.Joint != null)
            {
                preview.RegisterInspectorObject(target.Joint, target.Part);
                InspectorManager.Inspect(target.Joint);
            }
            else InspectorManager.Inspect(target.Part);
            message = null;
        }

        private void DrawPartJoints(Camera camera, Component owner, Transform ownerView, ref int usedLines, ref int usedTargets)
        {
            var joints = jointsField.GetValue(owner) as IEnumerable;
            if (joints == null) return;
            foreach (object joint in joints)
            {
                if (joint == null) continue;
                Component connectedPart = connectedPartField.GetValue(joint) as Component;
                Transform anchor = jointAnchorField.GetValue(joint) as Transform;
                if (!connectedPart)
                    for (Transform node = owner.transform.parent; node; node = node.parent)
                    {
                        connectedPart = node.GetComponent(unitPartType);
                        if (connectedPart && !preview.IsRemovedComponent(connectedPart)) break;
                        connectedPart = null;
                    }
                Transform otherView = null;
                if (connectedPart && !preview.IsRemovedComponent(connectedPart))
                    preview.TryGetPreviewTransform(connectedPart.transform, out otherView);
                Vector3 jointPoint = ownerView.position;
                if (anchor && preview.TryGetPreviewTransform(anchor, out Transform anchorView) && anchorView)
                    jointPoint = anchorView.position;
                else if (otherView) jointPoint = (ownerView.position + otherView.position) * 0.5f;
                DrawVisualTarget(jointTargets, ref usedTargets, camera, jointPoint,
                    new Color(0.78f, 0.38f, 1f), owner, ownerView, joint);
                if (!otherView) continue;
                bool ownerIsChild = IsBelow(owner.transform, connectedPart.transform);
                bool otherIsChild = IsBelow(connectedPart.transform, owner.transform);
                if (!ownerIsChild && !otherIsChild)
                {
                    DrawJointSegment(camera, ref usedLines, ownerView.position, jointPoint, Color.gray);
                    DrawJointSegment(camera, ref usedLines, jointPoint, otherView.position, Color.gray);
                    continue;
                }
                Vector3 parent = ownerIsChild ? otherView.position : ownerView.position;
                Vector3 child = ownerIsChild ? ownerView.position : otherView.position;
                DrawJointSegment(camera, ref usedLines, parent, jointPoint, new Color(0.35f, 1f, 0.45f));
                DrawJointArrow(camera, ref usedLines, jointPoint, child, new Color(1f, 0.65f, 0.15f));
            }
        }

        private static bool IsBelow(Transform node, Transform ancestor)
        {
            for (Transform parent = node.parent; parent; parent = parent.parent) if (parent == ancestor) return true;
            return false;
        }

        private void DrawJointSegment(Camera camera, ref int used, Vector3 from, Vector3 to, Color color)
        {
            LineRenderer line = AcquireAeroLine(ref used, from, camera, color, 2);
            line.SetPosition(0, from); line.SetPosition(1, to);
        }

        private void DrawJointArrow(Camera camera, ref int used, Vector3 from, Vector3 to, Color color)
        {
            Vector3 delta = to - from;
            if (delta.sqrMagnitude < 0.0001f) { DrawJointSegment(camera, ref used, from, to, color); return; }
            Vector3 direction = delta.normalized;
            Vector3 side = Vector3.Cross(direction, camera.transform.forward).normalized;
            if (side.sqrMagnitude < 0.01f) side = Vector3.Cross(direction, camera.transform.up).normalized;
            float head = Mathf.Clamp(delta.magnitude * 0.18f, 0.05f, 0.5f);
            LineRenderer line = AcquireAeroLine(ref used, from, camera, color, 5);
            line.SetPosition(0, from); line.SetPosition(1, to);
            line.SetPosition(2, to - direction * head + side * head * 0.45f);
            line.SetPosition(3, to); line.SetPosition(4, to - direction * head - side * head * 0.45f);
        }

        private LineRenderer AcquireAeroLine(ref int used, Vector3 point, Camera camera, Color color, int count)
        {
            if (!aeroLineRoot) aeroLineRoot = new GameObject("NuclearExplorer_DesignerAeroLines");
            aeroLineRoot.SetActive(true);
            LineRenderer line;
            if (used < aeroLines.Count) line = aeroLines[used];
            else
            {
                var obj = new GameObject("AeroLine" + used);
                obj.transform.SetParent(aeroLineRoot.transform, false);
                line = obj.AddComponent<LineRenderer>();
                line.useWorldSpace = true;
                line.sharedMaterial = lineMaterial;
                aeroLines.Add(line);
            }
            used++;
            line.gameObject.SetActive(true);
            SetLineCount(line, count);
            SetLineColor(line, color);
            SetLineWidth(line, Mathf.Clamp(Vector3.Distance(camera.transform.position, point) * 0.0015f, 0.01f, 0.12f));
            return line;
        }

        private void DrawLiftArrow(Camera camera, ref int used, Vector3 point, Vector3 direction, Vector3 side, float area)
        {
            float length = Mathf.Clamp(Mathf.Sqrt(area) * 0.5f, 0.5f, 4f);
            Vector3 tip = point + direction * length;
            side = Vector3.ProjectOnPlane(side, direction).normalized;
            if (side.sqrMagnitude < 0.01f) side = Vector3.Cross(direction, camera.transform.forward).normalized;
            float head = length * 0.2f;
            LineRenderer line = AcquireAeroLine(ref used, point, camera, Color.cyan, 5);
            line.SetPosition(0, point);
            line.SetPosition(1, tip);
            line.SetPosition(2, tip - direction * head + side * head * 0.5f);
            line.SetPosition(3, tip);
            line.SetPosition(4, tip - direction * head - side * head * 0.5f);
        }

        private void DrawWingPlanform(Camera camera, ref int used, Vector3[] corners)
        {
            LineRenderer line = AcquireAeroLine(ref used, corners[0], camera, new Color(0.45f, 1f, 0.5f), 5);
            for (int i = 0; i < 5; i++) line.SetPosition(i, corners[i % 4]);
        }

        private bool TryGetWingPlanform(Transform part, Transform lift, Vector3 origin, out Vector3[] corners,
            out float area, out float span, out float rootChord, out float tipChord)
        {
            corners = null;
            area = span = rootChord = tipChord = 0f;
            Vector3 normal = lift.up.normalized;
            Vector3 xAxis = Vector3.ProjectOnPlane(lift.right, normal).normalized;
            if (xAxis.sqrMagnitude < 0.01f) return false;
            Vector3 yAxis = Vector3.Cross(normal, xAxis).normalized;
            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            aeroProjectionPoints.Clear();
            foreach (MeshFilter filter in part.GetComponentsInChildren<MeshFilter>(true))
                if (filter && filter.sharedMesh && BelongsToAeroPart(filter.transform, part))
                    AddMeshProjection(filter.sharedMesh, filter.transform, origin, xAxis, yAxis, ref minX, ref maxX);
            foreach (SkinnedMeshRenderer renderer in part.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (renderer && renderer.sharedMesh && BelongsToAeroPart(renderer.transform, part))
                    AddMeshProjection(renderer.sharedMesh, renderer.transform, origin, xAxis, yAxis, ref minX, ref maxX);
            span = maxX - minX;
            if (aeroProjectionPoints.Count == 0 || span < 0.0001f) return false;
            float minRoot = float.PositiveInfinity, maxRoot = float.NegativeInfinity;
            float minTip = float.PositiveInfinity, maxTip = float.NegativeInfinity;
            float rootReference = Vector3.Dot(preview.PreviewRoot.transform.position - origin, xAxis);
            bool rootAtMin = Mathf.Abs(rootReference - minX) <= Mathf.Abs(rootReference - maxX);
            float edgeWidth = span * 0.1f;
            foreach (Vector2 p in aeroProjectionPoints)
            {
                bool nearMin = p.x <= minX + edgeWidth;
                bool nearMax = p.x >= maxX - edgeWidth;
                if (rootAtMin ? nearMin : nearMax) { minRoot = Mathf.Min(minRoot, p.y); maxRoot = Mathf.Max(maxRoot, p.y); }
                if (rootAtMin ? nearMax : nearMin) { minTip = Mathf.Min(minTip, p.y); maxTip = Mathf.Max(maxTip, p.y); }
            }
            if (float.IsInfinity(minRoot) || float.IsInfinity(minTip)) return false;
            rootChord = maxRoot - minRoot;
            tipChord = maxTip - minTip;
            area = span * (rootChord + tipChord) * 0.5f;
            float rootX = rootAtMin ? minX : maxX, tipX = rootAtMin ? maxX : minX;
            corners = new[] { origin + xAxis * rootX + yAxis * minRoot, origin + xAxis * rootX + yAxis * maxRoot,
                origin + xAxis * tipX + yAxis * maxTip, origin + xAxis * tipX + yAxis * minTip };
            return true;
        }

        private bool BelongsToAeroPart(Transform node, Transform part)
        {
            for (Transform current = node; current && current != part; current = current.parent)
                if (preview.TryGetPrefabTransform(current, out Transform source) && source)
                    foreach (Component other in source.GetComponents(aeroPartType))
                        if (other && !preview.IsRemovedComponent(other)) return false;
            return true;
        }

        private void AddMeshProjection(Mesh mesh, Transform meshTransform, Vector3 origin, Vector3 xAxis, Vector3 yAxis,
            ref float minX, ref float maxX)
        {
            Vector3[] vertices = meshReadback.GetVertices(mesh);
            if (vertices == null || vertices.Length == 0) return;
            Matrix4x4 localToWorld = meshTransform.localToWorldMatrix;
            foreach (Vector3 vertex in vertices)
            {
                Vector3 relative = localToWorld.MultiplyPoint3x4(vertex) - origin;
                float x = Vector3.Dot(relative, xAxis), y = Vector3.Dot(relative, yAxis);
                if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y)) continue;
                minX = Mathf.Min(minX, x); maxX = Mathf.Max(maxX, x);
                aeroProjectionPoints.Add(new Vector2(x, y));
            }
        }

        private Vector3 DisplayValues(int row)
        {
            BlenderRigBone selectedBone = selected.GetComponent<BlenderRigBone>();
            if (localSpace && selectedBone)
                return row == 0 ? selectedBone.inputPosition : row == 1 ? selectedBone.inputRotation.eulerAngles : selectedBone.inputScale;
            if (row == 0) return localSpace ? preview.LocalPosition(selected) : preview.GlobalPosition(selected);
            if (row == 1)
            {
                return (localSpace ? preview.LocalRotation(selected) : preview.GlobalRotation(selected)).eulerAngles;
            }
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
            UpdateAeroValues();
        }

        private Component SelectedOwnAeroPart()
        {
            if (!selected || !preview.TryGetPrefabTransform(selected, out Transform source) || !source) return null;
            EnsureAeroMetadata();
            return source.GetComponents(aeroPartType).FirstOrDefault(part => part && !preview.IsRemovedComponent(part));
        }

        private void UpdateAeroValues()
        {
            Component part = SelectedOwnAeroPart();
            if (part != displayedAeroPart)
                foreach (InputFieldRef input in aeroValueInputs)
                    if (input.Component.isFocused) input.Component.DeactivateInputField();
            displayedAeroPart = part;
            if (aeroValueRow.activeSelf != (part != null)) aeroValueRow.SetActive(part != null);
            if (!part) return;
            FieldInfo[] fields = { massField, wingAreaField };
            for (int i = 0; i < fields.Length; i++)
            {
                InputFieldRef input = aeroValueInputs[i];
                if (input.Component.isFocused) continue;
                string value = ((float)fields[i].GetValue(part)).ToString("G9", CultureInfo.InvariantCulture);
                if (input.Text != value) input.Text = value;
            }
        }

        private void ApplyAeroValue(int index, string text)
        {
            Component part = displayedAeroPart;
            if (!part || part != SelectedOwnAeroPart()) return;
            if ((!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) &&
                 !float.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)) || float.IsNaN(value) || float.IsInfinity(value))
            {
                message = "Enter a valid number.";
                return;
            }
            FieldInfo field = index == 0 ? massField : wingAreaField;
            float before = (float)field.GetValue(part);
            if (before.Equals(value)) return;
            field.SetValue(part, value);
            RecordInspectorChange(part, before, value, updated => field.SetValue(part, updated));
            message = null;
        }

        private void ApplyInput(int row, int axis, string text)
        {
            if (!selected || selection == null || dragAxis >= 0) return;
            BlenderRigBone selectedBone = selected.GetComponent<BlenderRigBone>();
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
                if (selectedBone && localSpace)
                {
                    BlenderRigLink rig = selectedBone.GetComponentInParent<BlenderRigLink>();
                    if (!rig) throw new InvalidOperationException("The armature is unavailable.");
                    if (row == 2 && value <= 0f) throw new InvalidOperationException("Scale must be positive.");
                    rig.SetBoneInput(selectedBone, row == 0 ? desired : selectedBone.inputPosition,
                        row == 1 ? Quaternion.Euler(desired) : selectedBone.inputRotation,
                        row == 2 ? desired : selectedBone.inputScale);
                    preview.SyncTransforms(); RecordChange(before); message = null;
                    return;
                }
                group = DesignerSelectionGroup.Create(preview, selected, connected);
                group.Capture();
                if (row == 0)
                {
                    Vector3 world = localSpace ? preview.LocalPositionToWorld(selected, desired) : preview.GlobalPositionToWorld(desired);
                    group.Translate(world - selected.position);
                }
                else if (row == 1)
                {
                    Quaternion requested = Quaternion.Euler(desired);
                    Quaternion world = localSpace ? preview.LocalRotationToWorld(selected, requested) : preview.GlobalRotationToWorld(requested);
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
                CaptureBoneEdit();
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
                BlenderRigBone bone = target.GetComponent<BlenderRigBone>();
                result.Add(new HistoryPose { Transform = target, Position = target.localPosition,
                    Rotation = target.localRotation, Scale = target.localScale,
                    IsRigBone = bone, RigPosition = bone ? bone.inputPosition : Vector3.zero,
                    RigRotation = bone ? bone.inputRotation : Quaternion.identity, RigScale = bone ? bone.inputScale : Vector3.one });
            }
            return result;
        }

        private void RecordChange(List<HistoryPose> before)
        {
            if (before == null) return;
            List<HistoryPose> after = CaptureHistory();
            bool changed = false;
            for (int i = 0; i < before.Count; i++)
                if (before[i].IsRigBone ? before[i].RigPosition != after[i].RigPosition || before[i].RigRotation != after[i].RigRotation || before[i].RigScale != after[i].RigScale :
                    before[i].Position != after[i].Position || before[i].Rotation != after[i].Rotation || before[i].Scale != after[i].Scale)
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

        internal GameObject AddExportedPart(GameObject source, Transform destination = null)
        {
            if (dragAxis >= 0) throw new InvalidOperationException("Finish moving the part first.");
            Transform parent = destination ? destination : selected ? selected : preview.PreviewRoot.transform;
            GameObject imported = preview.AddExportedPart(source, parent);
            DesignerAircraftPreview.DeletedPart part = preview.DeletePart(imported);
            preview.RestorePart(part);
            undoHistory.Add(new HistoryChange {
                UndoAction = () => { preview.DetachPart(part); selected = null; RebuildSelection(); },
                RedoAction = () => preview.RestorePart(part)
            });
            if (undoHistory.Count > HistoryLimit) undoHistory.RemoveAt(0);
            redoHistory.Clear();
            if (preview.TryGetPreviewTransform(imported.transform, out Transform view)) SelectPreviewPart(view);
            message = "Part added; save the aircraft to keep it.";
            return imported;
        }

        internal void AddBlenderParts(List<BlendMeshRegistry.Part> parts)
        {
            if (parts == null || parts.Count == 0) throw new InvalidOperationException("The Blender hierarchy is empty.");
            var holder = new GameObject("NuclearExplorer_BlenderPartStaging");
            holder.SetActive(false);
            try
            {
                bool skinned = parts.Any(part => BlendMeshRegistry.IsSkinned(part.Mesh));
                if (skinned && (parts.Count != 1 || !BlendMeshRegistry.IsSkinned(parts[0].Mesh)))
                    throw new InvalidOperationException("Add each skinned mesh separately under its armature.");
                BlenderRigLink viewRig = skinned && selected ? selected.GetComponentInParent<BlenderRigLink>() : null;
                if (skinned && !viewRig) throw new InvalidOperationException("Select the matching armature or one of its bones before adding the mesh.");
                BlenderRigLink prefabRig = null;
                if (skinned && (!preview.TryGetPrefabTransform(viewRig.transform, out Transform rigPrefabTransform) ||
                    !(prefabRig = rigPrefabTransform.GetComponent<BlenderRigLink>())))
                    throw new InvalidOperationException("The matching prefab armature is unavailable.");
                if (skinned)
                {
                    BlendMeshRegistry.SkinBones(parts[0].Mesh, viewRig, viewRig.transform);
                    BlendMeshRegistry.SkinBones(parts[0].Mesh, prefabRig, prefabRig.transform);
                }
                Renderer reference = preview.PrefabRoot.GetComponentsInChildren<Renderer>(true).FirstOrDefault(item => item && item.sharedMaterial);
                if (!reference) throw new InvalidOperationException("The aircraft has no material for the new part.");
                Type aeroType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AeroPart", false)).FirstOrDefault(t => t != null)
                    ?? throw new TypeLoadException("AeroPart");
                Type jointType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("PartJoint", false)).FirstOrDefault(t => t != null)
                    ?? throw new TypeLoadException("PartJoint");
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo mass = aeroType.GetField("mass", flags) ?? throw new MissingFieldException("UnitPart.mass");
                FieldInfo area = aeroType.GetField("wingArea", flags) ?? throw new MissingFieldException("AeroPart.wingArea");
                FieldInfo joints = aeroType.GetField("joints", flags) ?? throw new MissingFieldException("AeroPart.joints");
                FieldInfo connected = jointType.GetField("connectedPart", flags) ?? throw new MissingFieldException("PartJoint.connectedPart");
                FieldInfo force = jointType.GetField("breakForce", flags) ?? throw new MissingFieldException("PartJoint.breakForce");
                FieldInfo torque = jointType.GetField("breakTorque", flags) ?? throw new MissingFieldException("PartJoint.breakTorque");
                var objects = new Dictionary<string, GameObject>(StringComparer.Ordinal);
                GameObject root = null;
                foreach (BlendMeshRegistry.Part part in parts)
                {
                    if (!part.Mesh || objects.ContainsKey(part.Name)) throw new InvalidOperationException("Invalid Blender mesh: " + part.Name);
                    GameObject parent = null;
                    if (part.Parent != null && !objects.TryGetValue(part.Parent, out parent)) throw new InvalidOperationException("Blender parent is missing: " + part.Parent);
                    var source = new GameObject(part.Name);
                    source.transform.SetParent(parent ? parent.transform : holder.transform, false);
                    source.transform.localPosition = parent ? part.Offset : Vector3.zero;
                    if (!parent) { if (root) throw new InvalidOperationException("The Blender hierarchy has multiple roots."); root = source; }
                    objects.Add(part.Name, source);
                    if (!skinned) source.AddComponent<MeshFilter>().sharedMesh = part.Mesh;
                    if (!BlendMeshRegistry.Describe(part.Mesh, out string blendFile, out string blendObject)) throw new InvalidOperationException("The Blender mesh source is unavailable.");
                    BlenderPartLink link = source.AddComponent<BlenderPartLink>();
                    link.file = blendFile; link.objectName = blendObject; link.parentObject = part.Parent; link.sourceOffset = part.Offset;
                    if (skinned)
                    {
                        var renderer = source.AddComponent<SkinnedMeshRenderer>();
                        renderer.sharedMesh = part.Mesh; renderer.sharedMaterial = reference.sharedMaterial;
                        BlendMeshRegistry.PositionSkin(source.transform, part.Mesh);
                    }
                    else source.AddComponent<MeshRenderer>().sharedMaterial = reference.sharedMaterial;
                    BoxCollider collider = source.AddComponent<BoxCollider>();
                    collider.center = part.Mesh.bounds.center;
                    Vector3 size = part.Mesh.bounds.size;
                    collider.size = new Vector3(Mathf.Max(0.01f, size.x), Mathf.Max(0.01f, size.y), Mathf.Max(0.01f, size.z));
                    Component aero = source.AddComponent(aeroType);
                    object joint = Activator.CreateInstance(jointType);
                    force.SetValue(joint, 100000f); torque.SetValue(joint, 100000f);
                    if (parent) connected.SetValue(joint, parent.GetComponent(aeroType));
                    Array jointArray = Array.CreateInstance(jointType, 1);
                    jointArray.SetValue(joint, 0); joints.SetValue(aero, jointArray);
                    mass.SetValue(aero, 100f); area.SetValue(aero, parent ? 0f : 1f);
                }
                if (!root) throw new InvalidOperationException("The Blender root is unavailable.");
                GameObject imported = AddExportedPart(root, skinned ? viewRig.transform : null);
                if (skinned)
                {
                    SkinnedMeshRenderer renderer = imported.GetComponent<SkinnedMeshRenderer>();
                    BlendMeshRegistry.BindSkin(renderer, prefabRig);
                    if (!preview.TryGetPreviewTransform(imported.transform, out Transform view)) throw new InvalidOperationException("The designer mesh is unavailable.");
                    BlendMeshRegistry.BindSkin(view.GetComponent<SkinnedMeshRenderer>(), viewRig);
                }
                message = "Blender parts added. Set mass and wing areas, then save.";
            }
            finally { UnityEngine.Object.Destroy(holder); }
        }

        internal void AddBlenderRig(BlenderRigDefinition rig, string file, string name, Transform destination)
        {
            if (rig == null) throw new ArgumentNullException(nameof(rig));
            var holder = new GameObject("NuclearExplorer_BlenderRigStaging");
            holder.SetActive(false);
            try
            {
                GameObject armature = BlenderRigPose.Create(rig, BlendMeshRegistry.RelativePath(file), name, holder.transform);
                BlenderRigLink armatureLink = armature.GetComponent<BlenderRigLink>();
                var bones = armatureLink.SourceBones();
                Renderer reference = preview.PrefabRoot.GetComponentsInChildren<Renderer>(true).FirstOrDefault(item => item && item.sharedMaterial);
                if (rig.ImportedMeshes != null && rig.ImportedMeshes.Count > 0 && !reference)
                    throw new InvalidOperationException("The aircraft has no material for the Blender meshes.");
                foreach (BlendMeshRegistry.Part part in rig.ImportedMeshes ?? new List<BlendMeshRegistry.Part>())
                {
                    Transform parent = armature.transform;
                    if (!string.IsNullOrEmpty(part.RigParentBone))
                        parent = bones.TryGetValue(part.RigParentBone, out BlenderRigBone bone) ? bone.transform
                            : throw new InvalidDataException("Missing Blender parent bone: " + part.RigParentBone);
                    var meshObject = new GameObject(part.Name);
                    meshObject.transform.SetParent(parent, false);
                    BlenderRigPose.Decompose(part.RigLocal, out Vector3 position, out Quaternion rotation, out Vector3 scale);
                    meshObject.transform.localPosition = position; meshObject.transform.localRotation = rotation; meshObject.transform.localScale = scale;
                    BlenderPartLink meshLink = meshObject.AddComponent<BlenderPartLink>();
                    meshLink.file = BlendMeshRegistry.RelativePath(file); meshLink.objectName = part.Name; meshLink.autoFitCollider = false;
                    if (BlendMeshRegistry.IsSkinned(part.Mesh))
                    {
                        SkinnedMeshRenderer skin = meshObject.AddComponent<SkinnedMeshRenderer>();
                        skin.sharedMesh = part.Mesh; skin.sharedMaterial = reference.sharedMaterial;
                        BlendMeshRegistry.BindSkin(skin, armatureLink);
                    }
                    else
                    {
                        meshObject.AddComponent<MeshFilter>().sharedMesh = part.Mesh;
                        meshObject.AddComponent<MeshRenderer>().sharedMaterial = reference.sharedMaterial;
                    }
                }
                AddExportedPart(armature, destination);
                message = "Armature and linked meshes added. Select a bone to edit it, then save.";
            }
            finally { UnityEngine.Object.Destroy(holder); }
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
                if (pose.IsRigBone)
                {
                    BlenderRigBone bone = pose.Transform.GetComponent<BlenderRigBone>();
                    BlenderRigLink rig = bone ? bone.GetComponentInParent<BlenderRigLink>() : null;
                    if (rig) rig.SetBoneInput(bone, pose.RigPosition, pose.RigRotation, pose.RigScale);
                    continue;
                }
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
            string measurements = "";
            if (showAreas && selected && aeroPartType != null && preview.TryGetPrefabTransform(selected, out Transform source))
            {
                for (Transform node = source; node; node = node.parent)
                {
                    Component part = node.GetComponent(aeroPartType);
                    if (!part || preview.IsRemovedComponent(part)) continue;
                    float wingArea = (float)wingAreaField.GetValue(part);
                    measurements = string.Format(CultureInfo.InvariantCulture, "  wingArea={0:0.###}", wingArea);
                    if (wingPlanforms.TryGetValue(part, out WingPlanform shape) && shape.Corners != null)
                        measurements += string.Format(CultureInfo.InvariantCulture, "  mesh≈{0:0.##}  span={1:0.##}  root={2:0.##}  tip={3:0.##}",
                            shape.Area, shape.Span, shape.RootChord, shape.TipChord);
                    break;
                }
            }
            string visibility = viewMode != null && viewMode.XRay ? "  [X-Ray]" : "";
            BlenderRigLink rig = selected ? selected.GetComponentInParent<BlenderRigLink>() : null;
            string rigMessage = rig && !string.IsNullOrEmpty(rig.Error) ? "Blender IK: " + rig.Error : null;
            status.text = rigMessage ?? message ?? (name + count + measurements + visibility + (preview.HasUnsavedChanges ? "  • Unsaved" : ""));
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
            viewMode?.Dispose();
            if (selectionMaterial) UnityEngine.Object.Destroy(selectionMaterial);
            if (aeroOverlay) UnityEngine.Object.Destroy(aeroOverlay);
            if (aeroLineRoot) UnityEngine.Object.Destroy(aeroLineRoot);
            if (boneLineRoot) UnityEngine.Object.Destroy(boneLineRoot);
            if (markerSprite) UnityEngine.Object.Destroy(markerSprite);
            if (markerTexture) UnityEngine.Object.Destroy(markerTexture);
            meshPicker?.Dispose();
            meshReadback.Dispose();
            if (gizmoRoot) UnityEngine.Object.Destroy(gizmoRoot);
            if (lineMaterial) UnityEngine.Object.Destroy(lineMaterial);
        }
    }

    internal sealed class DesignerVisualClick : MonoBehaviour, IPointerClickHandler
    {
        internal Action Click;
        public void OnPointerClick(PointerEventData eventData)
        {
            if (eventData.button == PointerEventData.InputButton.Left) Click?.Invoke();
        }
    }

}
