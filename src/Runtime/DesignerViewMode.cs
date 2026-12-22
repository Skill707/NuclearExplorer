namespace UnityExplorer.Runtime
{
    /// <summary>Temporary visibility and X-Ray settings for the Designer preview only.</summary>
    internal sealed class DesignerViewMode : IDisposable
    {
        private readonly DesignerAircraftPreview preview;
        private readonly Dictionary<Renderer, bool> hidden = new();
        private readonly HashSet<Transform> hiddenRoots = new();
        private readonly Dictionary<Renderer, Material[]> originalMaterials = new();
        private readonly Dictionary<Material, Material> transparentMaterials = new();
        private Material emptyMaterial;
        private Shader transparentShader;
        private float nextRefresh;
        internal bool XRay { get; private set; }
        internal int HiddenCount => hiddenRoots.Count;

        internal DesignerViewMode(DesignerAircraftPreview preview) { this.preview = preview; }

        internal int Hide(Transform target)
        {
            if (!target) return 0;
            int count = 0;
            foreach (Renderer renderer in target.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer) continue;
                if (!hidden.ContainsKey(renderer)) hidden.Add(renderer, renderer.enabled);
                renderer.enabled = false;
                count++;
            }
            if (count > 0) hiddenRoots.Add(target);
            return count;
        }

        internal bool IsHidden(Transform target)
        {
            for (Transform node = target; node; node = node.parent)
                if (hiddenRoots.Contains(node)) return true;
            return false;
        }

        internal void Show(Transform target)
        {
            if (!target) return;
            // An inherited hide must be removed at its source for this part to become visible.
            for (Transform node = target; node; node = node.parent) hiddenRoots.Remove(node);
            foreach (Renderer renderer in hidden.Keys.ToArray())
            {
                if (!renderer) { hidden.Remove(renderer); continue; }
                if (IsHidden(renderer.transform)) continue;
                if (!IsRemovedPreviewComponent(renderer)) renderer.enabled = hidden[renderer];
                hidden.Remove(renderer);
            }
        }

        internal void ShowAll()
        {
            foreach (var pair in hidden)
                if (pair.Key && !IsRemovedPreviewComponent(pair.Key)) pair.Key.enabled = pair.Value;
            hidden.Clear();
            hiddenRoots.Clear();
        }

        private bool IsRemovedPreviewComponent(Renderer view)
        {
            if (!preview.TryGetPrefabTransform(view.transform, out Transform source) || !source) return false;
            Type type = view.GetType();
            Component[] views = view.gameObject.GetComponents(type);
            Component[] originals = source.gameObject.GetComponents(type);
            int index = Array.IndexOf(views, view);
            return index >= 0 && index < originals.Length && preview.IsRemovedComponent(originals[index]);
        }

        internal void SetXRay(bool enabled)
        {
            if (enabled == XRay) return;
            if (enabled)
            {
                transparentShader = FindTransparentShader();
                if (!transparentShader) throw new InvalidOperationException("A supported transparent shader is unavailable.");
                try { ApplyXRay(); XRay = true; }
                catch { RestoreMaterials(); throw; }
            }
            else
            {
                XRay = false;
                RestoreMaterials();
            }
        }

        internal void Update()
        {
            if (!XRay || Time.unscaledTime < nextRefresh) return;
            nextRefresh = Time.unscaledTime + 1f;
            ApplyXRay();
        }

        private static Shader FindTransparentShader()
        {
            foreach (string name in new[] { "Unlit/Transparent", "Universal Render Pipeline/Unlit", "Hidden/Internal-Colored" })
            {
                Shader shader = Shader.Find(name);
                if (shader && shader.isSupported) return shader;
            }
            return null;
        }

        private void ApplyXRay()
        {
            if (!preview.PreviewRoot) return;
            foreach (Renderer renderer in preview.PreviewRoot.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer)) || originalMaterials.ContainsKey(renderer)) continue;
                Material[] source = renderer.sharedMaterials;
                var replacement = new Material[source.Length];
                for (int i = 0; i < source.Length; i++) replacement[i] = TransparentMaterial(source[i]);
                originalMaterials.Add(renderer, source);
                renderer.sharedMaterials = replacement;
            }
        }

        private Material TransparentMaterial(Material source)
        {
            if (source && transparentMaterials.TryGetValue(source, out Material cached) && cached) return cached;
            if (!source && emptyMaterial) return emptyMaterial;
            var material = new Material(transparentShader);
            Color color = Color.white;
            if (source)
            {
                if (source.HasProperty("_BaseColor")) color = source.GetColor("_BaseColor");
                else if (source.HasProperty("_Color")) color = source.GetColor("_Color");
                string textureProperty = source.HasProperty("_BaseMap") ? "_BaseMap" :
                    source.HasProperty("_MainTex") ? "_MainTex" : null;
                Texture texture = textureProperty == null ? null : source.GetTexture(textureProperty);
                if (texture && material.HasProperty("_BaseMap")) CopyTexture(source, material, textureProperty, "_BaseMap", texture);
                if (texture && material.HasProperty("_MainTex")) CopyTexture(source, material, textureProperty, "_MainTex", texture);
            }
            color.a = Mathf.Clamp01(color.a) * 0.25f;
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
            if (material.HasProperty("_Color")) material.SetColor("_Color", color);
            if (material.HasProperty("_Surface")) material.SetFloat("_Surface", 1f);
            if (material.HasProperty("_Blend")) material.SetFloat("_Blend", 0f);
            if (material.HasProperty("_SrcBlend")) material.SetInt("_SrcBlend", 5);
            if (material.HasProperty("_DstBlend")) material.SetInt("_DstBlend", 10);
            if (material.HasProperty("_ZWrite")) material.SetInt("_ZWrite", 0);
            material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            material.SetOverrideTag("RenderType", "Transparent");
            material.renderQueue = 3000;
            if (source) transparentMaterials.Add(source, material); else emptyMaterial = material;
            return material;
        }

        private static void CopyTexture(Material source, Material target, string sourceProperty, string targetProperty, Texture texture)
        {
            target.SetTexture(targetProperty, texture);
            target.SetTextureScale(targetProperty, source.GetTextureScale(sourceProperty));
            target.SetTextureOffset(targetProperty, source.GetTextureOffset(sourceProperty));
        }

        private void RestoreMaterials()
        {
            foreach (var pair in originalMaterials)
                if (pair.Key) pair.Key.sharedMaterials = pair.Value;
            originalMaterials.Clear();
            foreach (Material material in transparentMaterials.Values)
                if (material) UnityEngine.Object.Destroy(material);
            transparentMaterials.Clear();
            if (emptyMaterial) UnityEngine.Object.Destroy(emptyMaterial);
            emptyMaterial = null;
        }

        public void Dispose()
        {
            ShowAll();
            XRay = false;
            RestoreMaterials();
        }
    }
}
