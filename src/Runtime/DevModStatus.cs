using UniverseLib.UI;

namespace UnityExplorer.Runtime;

internal static class DevModStatus
{
    private static GameObject root;
    private static Text label;
    private static Image background;
    private static float hideAt;

    internal static void Show(string message, bool error = false, float duration = 0f)
    {
        if (!root) Create();
        label.text = message;
        background.color = error ? new Color(0.5f, 0.12f, 0.12f, 0.95f) : new Color(0.12f, 0.17f, 0.2f, 0.95f);
        root.SetActive(true);
        hideAt = duration > 0f ? Time.realtimeSinceStartup + duration : 0f;
    }

    internal static void Update()
    {
        if (root && root.activeSelf && hideAt > 0f && Time.realtimeSinceStartup >= hideAt)
            root.SetActive(false);
    }

    private static void Create()
    {
        root = new GameObject("NuclearExplorer_DevModStatus", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        UnityEngine.Object.DontDestroyOnLoad(root);
        Canvas canvas = root.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 32000;
        CanvasScaler scaler = root.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1280f, 720f);
        GameObject panel = new GameObject("Status", typeof(RectTransform), typeof(Image));
        panel.transform.SetParent(root.transform, false);
        RectTransform rect = (RectTransform)panel.transform;
        rect.anchorMin = rect.anchorMax = new Vector2(1f, 1f);
        rect.pivot = new Vector2(1f, 1f);
        rect.anchoredPosition = new Vector2(-16f, -16f);
        rect.sizeDelta = new Vector2(300f, 34f);
        background = panel.GetComponent<Image>();
        background.raycastTarget = false;
        label = UIFactory.CreateLabel(panel, "Label", "", TextAnchor.MiddleCenter, Color.white, true, 14);
        label.raycastTarget = false;
        label.rectTransform.anchorMin = Vector2.zero;
        label.rectTransform.anchorMax = Vector2.one;
        label.rectTransform.offsetMin = new Vector2(8f, 2f);
        label.rectTransform.offsetMax = new Vector2(-8f, -2f);
    }
}
