using System.Collections;
using UnityExplorer.Inspectors;
using UnityExplorer.UI;
using UnityExplorer.UI.Panels;
using UniverseLib.UI;
using UniverseLib.UI.Models;
using UniverseLib.UI.ObjectPool;
using UniverseLib.UI.Panels;
using UniverseLib.UI.Widgets.ScrollView;

namespace UnityExplorer.Runtime
{
    /// <summary>A virtualized, searchable view of the current designer preview.</summary>
    internal sealed class DesignerHierarchy : MonoBehaviour, ICellPoolDataSource<DesignerHierarchyCell>
    {
        private struct Row
        {
            internal Transform Part;
            internal int Depth;
            internal bool HasChildren;
        }

        private DesignerAircraftPreview preview;
        private DesignerTransformTool tool;
        private DesignerCamera cameraController;
        private readonly List<Row> rows = new();
        private readonly HashSet<Transform> expanded = new();
        private ScrollPool<DesignerHierarchyCell> scroll;
        private Dropdown exportDropdown;
        private Dropdown blendFilesDropdown, blendObjectsDropdown;
        private readonly List<GameObject> exports = new();
        private readonly List<string> blendFiles = new();
        private readonly List<BlendMeshRegistry.BlendObject> blendObjects = new();
        private int blendScanGeneration;
        private bool refreshingBlendFiles;
        private DesignerHierarchyPanel panel;
        private GameObject body;
        private RectTransform singletonButtons;
        private ScrollRect singletonScroll;
        private readonly List<Component> singletons = new();
        private string filter = "";
        private int treeHash;
        private float nextRefresh;
        private bool ready;
        private Transform lastSelected;
        private int lastSelectionRevision;
        private Coroutine pendingReveal;

        public int ItemCount => rows.Count;

        internal void Initialize(DesignerAircraftPreview owner, DesignerTransformTool transformTool, DesignerCamera camera)
        {
            preview = owner;
            tool = transformTool;
            cameraController = camera;
            expanded.Add(preview.PreviewRoot.transform);

            if (UIManager.UiBase == null || !UIManager.UiBase.Panels.PanelHolder)
                throw new InvalidOperationException("UnityExplorer UI canvas is unavailable.");
            panel = new DesignerHierarchyPanel(UIManager.UiBase);
            body = UIFactory.CreateUIObject("HierarchyBody", panel.ContentRoot);
            UIFactory.SetLayoutElement(body, flexibleWidth: 9999, flexibleHeight: 9999, minHeight: 100);
            panel.Body = body;
            body.AddComponent<Image>().color = new Color(0.075f, 0.075f, 0.075f, 0.97f);
            InputFieldRef search = UIFactory.CreateInputField(body, "Search", "Search parts...");
            SetRect(search.Transform, new Vector2(0f, 1f), Vector2.one, new Vector2(6f, -34f), new Vector2(-6f, -5f));
            search.Component.textComponent.fontSize = 14;
            search.OnValueChanged += value => { filter = value?.Trim() ?? ""; Rebuild(true); };

            GameObject exportList = UIFactory.CreateDropdown(body, "ExportedPrefabs", out exportDropdown, "Exported prefabs", 12, null);
            SetRect((RectTransform)exportList.transform, new Vector2(0f, 1f), Vector2.one, new Vector2(6f, -66f), new Vector2(-104f, -37f));
            ButtonRef add = UIFactory.CreateButton(body, "AddExportedPrefab", "Add");
            SetRect((RectTransform)add.Component.transform, new Vector2(1f, 1f), Vector2.one, new Vector2(-98f, -66f), new Vector2(-54f, -37f));
            add.OnClick += AddExport;
            ButtonRef refresh = UIFactory.CreateButton(body, "RefreshExports", "↻");
            SetRect((RectTransform)refresh.Component.transform, new Vector2(1f, 1f), Vector2.one, new Vector2(-50f, -66f), new Vector2(-6f, -37f));
            refresh.OnClick += RefreshExports;
            RefreshExports();

            GameObject files = UIFactory.CreateDropdown(body, "BlenderFiles", out blendFilesDropdown, "Select .blend", 12, null);
            SetRect((RectTransform)files.transform, new Vector2(0f, 1f), Vector2.one, new Vector2(6f, -98f), new Vector2(-54f, -69f));
            ButtonRef refreshBlend = UIFactory.CreateButton(body, "RefreshBlendFiles", "↻");
            SetRect((RectTransform)refreshBlend.Component.transform, new Vector2(1f, 1f), Vector2.one, new Vector2(-50f, -98f), new Vector2(-6f, -69f));
            refreshBlend.OnClick += RefreshBlendFiles;
            GameObject objects = UIFactory.CreateDropdown(body, "BlenderObjects", out blendObjectsDropdown, "Select Blender object", 12, null);
            SetRect((RectTransform)objects.transform, new Vector2(0f, 1f), Vector2.one, new Vector2(6f, -130f), new Vector2(-54f, -101f));
            ButtonRef addBlend = UIFactory.CreateButton(body, "AddBlenderObject", "Add");
            SetRect((RectTransform)addBlend.Component.transform, new Vector2(1f, 1f), Vector2.one, new Vector2(-50f, -130f), new Vector2(-6f, -101f));
            addBlend.OnClick += AddBlendObject;
            blendFilesDropdown.onValueChanged.AddListener(_ => ScanBlendFile());
            RefreshBlendFiles();

            scroll = UIFactory.CreateScrollPool<DesignerHierarchyCell>(body, "Parts", out GameObject scrollRoot, out _, new Color(0.09f, 0.09f, 0.09f));
            SetRect((RectTransform)scrollRoot.transform, Vector2.zero, Vector2.one, new Vector2(4f, 40f), new Vector2(-4f, -135f));
            CreateSingletonButtons();
            RefreshSingletonButtons();
            Rebuild(false);
            scroll.Initialize(this);
            StartCoroutine(ReadyAfterLayout());
        }

        private void RefreshBlendFiles()
        {
            refreshingBlendFiles = true;
            try
            {
                string previous = SelectedBlendFile();
                blendFiles.Clear();
                string directory = preview.Aircraft.StorageDirectory;
                if (Directory.Exists(directory)) blendFiles.AddRange(Directory.GetFiles(directory, "*.blend").OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                blendFilesDropdown.ClearOptions();
                blendFilesDropdown.AddOptions(new[] { "Select .blend" }.Concat(blendFiles.Select(Path.GetFileName)).ToList());
                blendFilesDropdown.value = previous == null ? 0 : Math.Max(0, blendFiles.IndexOf(previous) + 1);
                blendFilesDropdown.RefreshShownValue();
            }
            finally { refreshingBlendFiles = false; }
            ScanBlendFile();
        }

        private string SelectedBlendFile()
        {
            int index = blendFilesDropdown == null ? -1 : blendFilesDropdown.value - 1;
            return index >= 0 && index < blendFiles.Count ? blendFiles[index] : null;
        }

        private void ScanBlendFile()
        {
            if (refreshingBlendFiles || !blendObjectsDropdown) return;
            int scan = ++blendScanGeneration;
            string file = SelectedBlendFile();
            blendObjects.Clear();
            blendObjectsDropdown.ClearOptions();
            blendObjectsDropdown.AddOptions(new List<string> { "Select Blender object" });
            blendObjectsDropdown.value = 0;
            blendObjectsDropdown.RefreshShownValue();
            if (file == null) return;
            tool.ReportError("Reading Blender objects...");
            try
            {
                BlendMeshRegistry.ListObjects(file, (items, error) =>
                {
                    if (!this || !tool || !blendObjectsDropdown || SelectedBlendFile() != file || scan != blendScanGeneration) return;
                    if (error != null)
                    {
                        blendObjectsDropdown.ClearOptions();
                        blendObjectsDropdown.AddOptions(new List<string> { "Could not read .blend" });
                        blendObjectsDropdown.RefreshShownValue();
                        tool.ReportError("Could not read .blend: " + error);
                        ExplorerCore.LogWarning("Could not read Blender objects from " + file + ": " + error);
                        return;
                    }
                    blendObjects.Clear(); blendObjects.AddRange(items);
                    blendObjectsDropdown.ClearOptions();
                    string placeholder = items.Count == 0 ? "No mesh or armature objects" : "Select Blender object";
                    blendObjectsDropdown.AddOptions(new[] { placeholder }.Concat(blendObjects.Select(item =>
                        item.IsArmature ? "[Armature] " + item.Name : "[Mesh] " + item.Name)).ToList());
                    blendObjectsDropdown.value = 0;
                    blendObjectsDropdown.RefreshShownValue();
                    tool.ReportError("Blender objects: " + items.Count);
                });
            }
            catch (Exception ex) { tool.ReportError("Could not read .blend: " + ex.Message); }
        }

        private void AddBlendObject()
        {
            string file = SelectedBlendFile();
            int index = blendObjectsDropdown.value - 1;
            if (file == null || index < 0 || index >= blendObjects.Count) { tool.ReportError("Select a .blend file and object first."); return; }
            BlendMeshRegistry.BlendObject item = blendObjects[index];
            string name = item.Name;
            if (item.IsArmature)
            {
                Transform destination = tool.Selected ? tool.Selected : preview.PreviewRoot.transform;
                tool.ReportError("Reading Blender armature...");
                try
                {
                    BlendMeshRegistry.RequestRig(file, name, (rig, error) =>
                    {
                        if (!this || !tool || !preview.PreviewRoot) return;
                        if (error != null) { tool.ReportError("Could not load armature: " + error); return; }
                        try
                        {
                            if (!destination || !preview.TryGetPrefabTransform(destination, out _))
                                throw new InvalidOperationException("The selected destination part is no longer available.");
                            tool.AddBlenderRig(rig, file, name, destination);
                            if (tool.Selected && tool.Selected.parent) expanded.Add(tool.Selected.parent);
                            Rebuild(false);
                        }
                        catch (Exception ex) { tool.ReportError("Could not add armature: " + (ex.InnerException?.Message ?? ex.Message)); ExplorerCore.LogWarning(ex); }
                    }, includeMeshes: true);
                }
                catch (Exception ex) { tool.ReportError("Could not load armature: " + ex.Message); }
                return;
            }
            tool.ReportError("Reading Blender mesh...");
            try
            {
                BlendMeshRegistry.RequestHierarchy(file, name, (parts, error) =>
                {
                    if (!this || !tool || !preview.PreviewRoot) return;
                    if (error != null) { tool.ReportError("Could not load Blender mesh: " + error); return; }
                    try
                    {
                        tool.AddBlenderParts(parts);
                        if (tool.Selected && tool.Selected.parent) expanded.Add(tool.Selected.parent);
                        Rebuild(false);
                    }
                    catch (Exception ex) { tool.ReportError("Could not add Blender part: " + (ex.InnerException?.Message ?? ex.Message)); ExplorerCore.LogWarning(ex); }
                });
            }
            catch (Exception ex) { tool.ReportError("Could not load Blender mesh: " + ex.Message); }
        }

        private void RefreshExports()
        {
            int previous = exportDropdown.value - 1;
            GameObject selected = previous >= 0 && previous < exports.Count ? exports[previous] : null;
            exports.Clear();
            exports.AddRange(PrefabCatalog.Prefabs);
            var names = new List<string> { "Select exported prefab" };
            names.AddRange(exports.Select(item => item.name));
            exportDropdown.ClearOptions();
            exportDropdown.AddOptions(names);
            exportDropdown.value = selected ? exports.IndexOf(selected) + 1 : 0;
            exportDropdown.RefreshShownValue();
        }

        private void AddExport()
        {
            try
            {
                int index = exportDropdown.value - 1;
                if (index < 0 || index >= exports.Count || !exports[index])
                    throw new InvalidOperationException("Select an exported prefab first.");
                tool.AddExportedPart(exports[index]);
                if (tool.Selected && tool.Selected.parent) expanded.Add(tool.Selected.parent);
                Rebuild(false);
            }
            catch (Exception ex)
            {
                string message = ex.InnerException?.Message ?? ex.Message;
                tool.ReportError("Could not add prefab: " + message);
                ExplorerCore.LogWarning("Could not add exported prefab: " + ex);
            }
        }

        private static void SetRect(RectTransform rect, Vector2 min, Vector2 max, Vector2 offsetMin, Vector2 offsetMax)
        {
            rect.anchorMin = min; rect.anchorMax = max;
            rect.offsetMin = offsetMin; rect.offsetMax = offsetMax;
        }

        private IEnumerator ReadyAfterLayout()
        {
            yield return null;
            yield return null;
            yield return null;
            ready = true;
            Rebuild(true);
        }

        private void Update()
        {
            if (!ready || panel == null || panel.Collapsed || preview == null || !preview.PreviewRoot) return;
            Transform currentSelection = tool ? tool.Selected : null;
            int selectionRevision = tool ? tool.SelectionRevision : 0;
            if (currentSelection != lastSelected || selectionRevision != lastSelectionRevision)
            {
                lastSelected = currentSelection;
                lastSelectionRevision = selectionRevision;
                if (pendingReveal != null) { StopCoroutine(pendingReveal); pendingReveal = null; }
                if (currentSelection)
                {
                    for (Transform ancestor = currentSelection.parent; ancestor; ancestor = ancestor.parent)
                    {
                        expanded.Add(ancestor);
                        if (ancestor == preview.PreviewRoot.transform) break;
                    }
                    Rebuild(false);
                    pendingReveal = StartCoroutine(RevealSelection(currentSelection));
                }
                else scroll.Refresh(true);
            }
            if (Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + 0.6f;
            RefreshSingletonButtons();
            Transform[] all = preview.PreviewRoot.GetComponentsInChildren<Transform>(true);
            int currentHash = CalculateHash(all);
            if (currentHash != treeHash) Rebuild(false, all);
            else scroll.Refresh(true);
        }

        private void CreateSingletonButtons()
        {
            GameObject bar = UIFactory.CreateUIObject("UniqueComponents", body);
            SetRect((RectTransform)bar.transform, Vector2.zero, new Vector2(1f, 0f), new Vector2(4f, 4f), new Vector2(-4f, 36f));
            ButtonRef left = UIFactory.CreateButton(bar, "PreviousComponents", "‹");
            SetRect((RectTransform)left.Component.transform, Vector2.zero, new Vector2(0f, 1f), Vector2.zero, new Vector2(22f, 0f));
            ButtonRef right = UIFactory.CreateButton(bar, "NextComponents", "›");
            SetRect((RectTransform)right.Component.transform, new Vector2(1f, 0f), Vector2.one, new Vector2(-22f, 0f), Vector2.zero);

            GameObject viewport = UIFactory.CreateUIObject("Viewport", bar);
            SetRect((RectTransform)viewport.transform, Vector2.zero, Vector2.one, new Vector2(24f, 0f), new Vector2(-24f, 0f));
            viewport.AddComponent<Image>().color = new Color(0.09f, 0.09f, 0.09f, 1f);
            viewport.AddComponent<RectMask2D>();
            singletonScroll = viewport.AddComponent<ScrollRect>();
            singletonScroll.horizontal = true;
            singletonScroll.vertical = false;
            singletonScroll.movementType = ScrollRect.MovementType.Clamped;
            singletonScroll.scrollSensitivity = 28f;
            singletonScroll.viewport = (RectTransform)viewport.transform;
            GameObject content = UIFactory.CreateUIObject("Content", viewport);
            singletonButtons = (RectTransform)content.transform;
            singletonButtons.anchorMin = new Vector2(0f, 0f);
            singletonButtons.anchorMax = new Vector2(0f, 1f);
            singletonButtons.pivot = new Vector2(0f, 0.5f);
            singletonButtons.offsetMin = singletonButtons.offsetMax = Vector2.zero;
            var layout = content.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = 3f;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = true;
            var fitter = content.AddComponent<ContentSizeFitter>();
            fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            singletonScroll.content = singletonButtons;
            left.OnClick += () => MoveSingletonButtons(-160f);
            right.OnClick += () => MoveSingletonButtons(160f);
        }

        private void MoveSingletonButtons(float amount)
        {
            if (!singletonScroll || !singletonButtons) return;
            float overflow = Mathf.Max(0f, singletonButtons.rect.width - singletonScroll.viewport.rect.width);
            if (overflow > 0f) singletonScroll.horizontalNormalizedPosition = Mathf.Clamp01(singletonScroll.horizontalNormalizedPosition + amount / overflow);
        }

        private void RefreshSingletonButtons()
        {
            if (!singletonButtons || preview == null || !preview.PrefabRoot) return;
            List<Component> found = preview.PrefabRoot.GetComponentsInChildren<Component>(true)
                .Where(component => component && preview.ContainsPrefabObject(component) && !preview.IsRemovedComponent(component))
                .GroupBy(component => component.GetType())
                .Where(group => group.Count() == 1)
                .Select(group => group.First())
                .OrderBy(component => component.GetType().Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(component => component.GetType().FullName, StringComparer.Ordinal)
                .ToList();
            if (found.Count == singletons.Count && found.SequenceEqual(singletons)) return;
            singletons.Clear();
            singletons.AddRange(found);
            for (int i = singletonButtons.childCount - 1; i >= 0; i--)
            {
                Transform child = singletonButtons.GetChild(i);
                child.SetParent(null, false);
                UnityEngine.Object.Destroy(child.gameObject);
            }
            var duplicateNames = new HashSet<string>(found.GroupBy(component => component.GetType().Name).Where(group => group.Count() > 1)
                .Select(group => group.Key));
            foreach (Component component in found)
            {
                Type type = component.GetType();
                string label = duplicateNames.Contains(type.Name) ? type.FullName : type.Name;
                ButtonRef button = UIFactory.CreateButton(singletonButtons.gameObject, "Inspect_" + type.FullName, label);
                button.ButtonText.fontSize = 12;
                button.ButtonText.raycastTarget = false;
                UIFactory.SetLayoutElement(button.Component.gameObject, minWidth: Mathf.Clamp(label.Length * 7 + 18, 64, 240), flexibleWidth: 0);
                button.OnClick += () => { if (component && preview.ContainsPrefabObject(component) && !preview.IsRemovedComponent(component)) InspectorManager.Inspect(component); };
            }
            LayoutRebuilder.ForceRebuildLayoutImmediate(singletonButtons);
            singletonScroll.horizontalNormalizedPosition = 0f;
        }

        private IEnumerator RevealSelection(Transform part)
        {
            yield return null;
            pendingReveal = null;
            if (!ready || !part || !tool || tool.Selected != part || panel == null || panel.Collapsed) yield break;
            int index = rows.FindIndex(row => row.Part == part);
            if (index < 0) yield break;
            foreach (CellInfo info in scroll)
            {
                if (info.dataIndex != index) continue;
                DesignerHierarchyCell cell = scroll.CellPool[info.cellIndex];
                if (!cell.Enabled) break;
                var cellCorners = new Vector3[4];
                var viewCorners = new Vector3[4];
                cell.Rect.GetWorldCorners(cellCorners);
                scroll.Viewport.GetWorldCorners(viewCorners);
                if (cellCorners[0].y >= viewCorners[0].y && cellCorners[1].y <= viewCorners[1].y) yield break;
                break;
            }
            scroll.JumpToIndex(index, null);
        }

        private static int CalculateHash(Transform[] all)
        {
            unchecked
            {
                int hash = 17;
                foreach (Transform node in all)
                    if (node) { hash = hash * 31 + node.GetInstanceID(); hash = hash * 31 + node.childCount; hash = hash * 31 + (node.name?.GetHashCode() ?? 0); }
                return hash;
            }
        }

        private void Rebuild(bool jumpToTop, Transform[] all = null)
        {
            if (preview == null || !preview.PreviewRoot) return;
            all = all ?? preview.PreviewRoot.GetComponentsInChildren<Transform>(true);
            treeHash = CalculateHash(all);
            var included = new HashSet<Transform>();
            if (filter.Length > 0)
            {
                foreach (Transform node in all)
                {
                    if (!node || node.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 || !preview.TryGetPrefabTransform(node, out _)) continue;
                    for (Transform ancestor = node; ancestor; ancestor = ancestor.parent)
                    {
                        included.Add(ancestor);
                        if (ancestor == preview.PreviewRoot.transform) break;
                    }
                }
                // Keep the current selection visible without discarding the search text.
                for (Transform node = tool ? tool.Selected : null; node; node = node.parent)
                {
                    included.Add(node);
                    if (node == preview.PreviewRoot.transform) break;
                }
            }
            rows.Clear();
            var pending = new Stack<Row>();
            pending.Push(new Row { Part = preview.PreviewRoot.transform, Depth = 0 });
            while (pending.Count > 0)
            {
                var item = pending.Pop();
                Transform part = item.Part;
                if (!part || !preview.TryGetPrefabTransform(part, out _) || (filter.Length > 0 && !included.Contains(part))) continue;
                bool hasChildren = false;
                for (int i = 0; i < part.childCount; i++)
                    if (preview.TryGetPrefabTransform(part.GetChild(i), out _)) { hasChildren = true; break; }
                rows.Add(new Row { Part = part, Depth = item.Depth, HasChildren = hasChildren });
                if (filter.Length == 0 && !expanded.Contains(part)) continue;
                for (int i = part.childCount - 1; i >= 0; i--) pending.Push(new Row { Part = part.GetChild(i), Depth = item.Depth + 1 });
            }
            if (ready) scroll.Refresh(true, jumpToTop);
        }

        public void OnCellBorrowed(DesignerHierarchyCell cell) => cell.Owner = this;

        public void SetCell(DesignerHierarchyCell cell, int index)
        {
            if (index < 0 || index >= rows.Count || !rows[index].Part)
            {
                cell.Index = -1;
                cell.Disable();
                return;
            }
            Row row = rows[index];
            cell.Index = index;
            cell.Set(row.Part, row.Depth, row.HasChildren, filter.Length > 0 || expanded.Contains(row.Part),
                tool && tool.Selected == row.Part, tool && tool.IsPartHidden(row.Part));
        }

        internal void Click(int index, int action)
        {
            if (index < 0 || index >= rows.Count || !tool) return;
            Row row = rows[index];
            if (!row.Part) return;
            if (action == 0)
            {
                if (!row.HasChildren || filter.Length > 0) return;
                if (!expanded.Add(row.Part)) expanded.Remove(row.Part);
                Rebuild(false);
            }
            else if (action == 1) tool.SelectPreviewPart(row.Part);
            else if (action == 2) tool.InspectPreviewPart(row.Part);
            else if (action == 3) { tool.SelectPreviewPart(row.Part); if (cameraController) cameraController.Focus(row.Part); }
            else if (action == 4) tool.TogglePartVisibility(row.Part);
            if (ready) scroll.Refresh(true);
        }

        private void OnDestroy()
        {
            if (scroll != null)
            {
                foreach (DesignerHierarchyCell cell in scroll.CellPool)
                {
                    cell.Owner = null;
                    Pool<DesignerHierarchyCell>.Return(cell);
                }
                scroll.CellPool.Clear();
                scroll.Destroy();
            }
            if (panel != null) { panel.Destroy(); panel = null; }
        }
    }

    internal sealed class DesignerHierarchyPanel : PanelBase
    {
        private float expandedHeight = 540f;
        internal GameObject Body;
        internal bool Collapsed { get; private set; }

        internal DesignerHierarchyPanel(UIBase owner) : base(owner) { }
        public override string Name => "Aircraft Hierarchy";
        public override int MinWidth => 300;
        public override int MinHeight => Collapsed ? 32 : 250;
        public override Vector2 DefaultAnchorMin => new Vector2(0.02f, 0.92f);
        public override Vector2 DefaultAnchorMax => DefaultAnchorMin;
        protected override PanelDragger CreatePanelDragger() => new UEPanelDragger(this);
        protected override void ConstructPanelContent() { }

        public override void SetDefaultSizeAndPosition()
        {
            Vector2 screen = DesignerWindowLayout.CanvasSize(Rect);
            const float top = 42f;
            float bottom = DesignerWindowLayout.SideBySide(screen.x) ? DesignerWindowLayout.Margin : 340f + DesignerWindowLayout.Margin * 2f;
            float height = Mathf.Clamp(screen.y - top - bottom, MinHeight, 540f);
            Rect.anchorMin = Rect.anchorMax = new Vector2(0f, 1f);
            Rect.pivot = new Vector2(0f, 1f);
            Rect.sizeDelta = new Vector2(DesignerWindowLayout.HierarchyWidth, height);
            Rect.anchoredPosition = new Vector2(DesignerWindowLayout.Margin, -top);
            LayoutRebuilder.ForceRebuildLayoutImmediate(Rect);
            Dragger.OnEndResize();
        }

        protected override void OnClosePanelClicked()
        {
            if (!Body) return;
            if (!Collapsed) expandedHeight = Mathf.Max(250f, Rect.rect.height);
            Collapsed = !Collapsed;
            Body.SetActive(!Collapsed);
            Rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, Collapsed ? 32f : expandedHeight);
            Transform close = TitleBar.transform.Find("CloseHolder/CloseButton");
            Text label = close ? close.GetComponentInChildren<Text>() : null;
            if (label) label.text = Collapsed ? "+" : "—";
            LayoutRebuilder.ForceRebuildLayoutImmediate(Rect);
            Dragger.OnEndResize();
        }
    }

    public sealed class DesignerHierarchyCell : ICell
    {
        internal DesignerHierarchy Owner;
        internal int Index = -1;
        private ButtonRef fold, name, inspect, focus, visibility;
        public float DefaultHeight => 27f;
        public GameObject UIRoot { get; set; }
        public RectTransform Rect { get; set; }
        public bool Enabled => UIRoot.activeSelf;
        public void Enable() => UIRoot.SetActive(true);
        public void Disable() => UIRoot.SetActive(false);

        public GameObject CreateContent(GameObject parent)
        {
            UIRoot = UIFactory.CreateHorizontalGroup(parent, "HierarchyRow", true, false, true, true, 2, default, new Color(0.11f, 0.11f, 0.11f));
            Rect = UIRoot.GetComponent<RectTransform>();
            UIFactory.SetLayoutElement(UIRoot, minWidth: 100, flexibleWidth: 9999, minHeight: 27, flexibleHeight: 0);
            fold = MakeButton("Expand", "▸", 23, 0);
            name = MakeButton("Name", "", 0, 1);
            name.ButtonText.alignment = TextAnchor.MiddleLeft;
            name.ButtonText.horizontalOverflow = HorizontalWrapMode.Wrap;
            name.ButtonText.verticalOverflow = VerticalWrapMode.Truncate;
            name.ButtonText.supportRichText = false;
            inspect = MakeButton("Inspect", "i", 26, 2);
            focus = MakeButton("FocusCamera", "◉", 28, 3);
            visibility = MakeButton("Visibility", "Hide", 42, 4);
            UIRoot.SetActive(false);
            return UIRoot;
        }

        private ButtonRef MakeButton(string objectName, string text, int width, int action)
        {
            ButtonRef button = UIFactory.CreateButton(UIRoot, objectName, text);
            UIFactory.SetLayoutElement(button.Component.gameObject, minWidth: width, flexibleWidth: width == 0 ? 9999 : 0, minHeight: 25);
            button.ButtonText.fontSize = 12;
            button.OnClick += () => { if (Owner) Owner.Click(Index, action); };
            return button;
        }

        internal void Set(Transform part, int depth, bool hasChildren, bool isExpanded, bool isSelected, bool isHidden)
        {
            fold.ButtonText.text = !hasChildren ? "" : isExpanded ? "▾" : "▸";
            fold.Component.interactable = hasChildren;
            name.ButtonText.text = new string(' ', Math.Min(depth, 12) * 2) + (part ? part.name : "");
            name.ButtonText.color = isHidden ? new Color(0.6f, 0.6f, 0.6f) : Color.white;
            RuntimeHelper.SetColorBlock(name.Component, isSelected ? new Color(0.2f, 0.4f, 0.3f) : new Color(0.18f, 0.18f, 0.18f));
            visibility.ButtonText.text = isHidden ? "Show" : "Hide";
        }
    }
}
