using UnityExplorer.Inspectors;
using UniverseLib.UI;
using UniverseLib.Input;

namespace UnityExplorer.UI.Panels
{
    public class InspectorPanel : UEPanel
    {
        public static InspectorPanel Instance { get; private set; }

        public override string Name => "Inspector";
        public override UIManager.Panels PanelType => UIManager.Panels.Inspector;
        public override bool ShouldSaveActiveState => false;

        public override int MinWidth => 810;
        public override int MinHeight => 350;
        public override Vector2 DefaultAnchorMin => new(0.35f, 0.175f);
        public override Vector2 DefaultAnchorMax => new(0.8f, 0.925f);

        public GameObject NavbarHolder;
        public Dropdown MouseInspectDropdown;
        public GameObject ContentHolder;
        public RectTransform ContentRect;
        private UniverseLib.UI.Models.ButtonRef designerSelectButton;

        public static float CurrentPanelWidth => Instance.Rect.rect.width;
        public static float CurrentPanelHeight => Instance.Rect.rect.height;

        public InspectorPanel(UIBase owner) : base(owner)
        {
            Instance = this;
        }

        public override void Update()
        {
            var designer = UnityExplorer.Runtime.EncyclopediaDesignerMode.Tool;
            object target = InspectorManager.ActiveInspector?.Target;
            bool canSelect = designer && designer.CanSelectInspectorTarget(target);
            if (designerSelectButton != null && designerSelectButton.Component)
            {
                if (designerSelectButton.Component.gameObject.activeSelf != canSelect)
                    designerSelectButton.Component.gameObject.SetActive(canSelect);
                designerSelectButton.Component.interactable = canSelect && !designer.IsDragging;
            }
            if ((InputManager.GetKey(KeyCode.LeftControl) || InputManager.GetKey(KeyCode.RightControl)) &&
                InputManager.GetKeyDown(KeyCode.W) && InspectorManager.ActiveInspector != null)
            {
                InspectorManager.ActiveInspector.CloseInspector();
            }
            InspectorManager.Update();
        }

        public override void OnFinishResize()
        {
            base.OnFinishResize();

            InspectorManager.PanelWidth = this.Rect.rect.width;
            InspectorManager.OnPanelResized(Rect.rect.width);
        }

        protected override void ConstructPanelContent()
        {
            GameObject closeHolder = this.TitleBar.transform.Find("CloseHolder").gameObject;

            // Inspect under mouse dropdown on title bar

            GameObject mouseDropdown = UIFactory.CreateDropdown(closeHolder, "MouseInspectDropdown", out MouseInspectDropdown, "Mouse Inspect", 14,
                MouseInspector.OnDropdownSelect);
            UIFactory.SetLayoutElement(mouseDropdown, minHeight: 25, minWidth: 140);
            MouseInspectDropdown.options.Add(new Dropdown.OptionData("Mouse Inspect"));
            MouseInspectDropdown.options.Add(new Dropdown.OptionData("World"));
            MouseInspectDropdown.options.Add(new Dropdown.OptionData("UI"));
            mouseDropdown.transform.SetSiblingIndex(0);

            // add close all button to titlebar

            UniverseLib.UI.Models.ButtonRef closeAllBtn = UIFactory.CreateButton(closeHolder.gameObject, "CloseAllBtn", "Close All",
                new Color(0.3f, 0.2f, 0.2f));
            UIFactory.SetLayoutElement(closeAllBtn.Component.gameObject, minHeight: 25, minWidth: 80);
            closeAllBtn.Component.transform.SetSiblingIndex(closeAllBtn.Component.transform.GetSiblingIndex() - 1);
            closeAllBtn.OnClick += InspectorManager.CloseAllTabs;

            designerSelectButton = UIFactory.CreateButton(closeHolder.gameObject, "DesignerSelect", "Select",
                new Color(0.2f, 0.4f, 0.3f));
            UIFactory.SetLayoutElement(designerSelectButton.Component.gameObject, minHeight: 25, minWidth: 60);
            designerSelectButton.Component.transform.SetSiblingIndex(1);
            designerSelectButton.Component.gameObject.SetActive(false);
            designerSelectButton.OnClick += () =>
            {
                var tool = UnityExplorer.Runtime.EncyclopediaDesignerMode.Tool;
                if (tool) tool.SelectInspectorTarget(InspectorManager.ActiveInspector?.Target);
            };

            // this.UIRoot.GetComponent<Mask>().enabled = false;

            UIFactory.SetLayoutGroup<VerticalLayoutGroup>(this.ContentRoot, true, true, true, true, 4, padLeft: 5, padRight: 5);

            this.NavbarHolder = UIFactory.CreateGridGroup(this.ContentRoot, "Navbar", new Vector2(200, 22), new Vector2(4, 4),
                new Color(0.05f, 0.05f, 0.05f));
            //UIFactory.SetLayoutElement(NavbarHolder, flexibleWidth: 9999, minHeight: 0, preferredHeight: 0, flexibleHeight: 9999);
            NavbarHolder.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            this.ContentHolder = UIFactory.CreateVerticalGroup(this.ContentRoot, "ContentHolder", true, true, true, true, 0, default,
                new Color(0.1f, 0.1f, 0.1f));
            UIFactory.SetLayoutElement(ContentHolder, flexibleHeight: 9999);
            ContentRect = ContentHolder.GetComponent<RectTransform>();

            this.SetActive(false);
        }
    }
}
