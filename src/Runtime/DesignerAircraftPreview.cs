using System.Collections;
using System.Xml.Linq;

namespace UnityExplorer.Runtime
{
    /// <summary>A non-simulated view of an aircraft's editable prefab.</summary>
    internal sealed class DesignerAircraftPreview
    {
        private readonly Dictionary<Transform, Transform> prefabTransforms = new();
        private readonly Dictionary<Transform, Transform> previewTransforms = new();
        private readonly Dictionary<Transform, TransformState> lastTransforms = new();
        private readonly List<ComponentState> hiddenComponents = new();
        private readonly HashSet<Component> hiddenSet = new();
        private readonly List<RigidbodyState> frozenBodies = new();
        private readonly HashSet<Component> frozenSet = new();
        private GameObject holder;
        private Component browser;
        private GameObject displayedAircraft;
        private float nextScan;
        private AircraftCatalog.Entry entry;
        private XElement savedPrefabSnapshot;
        private Vector3 initialRootPosition;
        private Quaternion initialRootRotation;
        private Vector3 initialRootScale;
        private Vector3 initialPrefabPosition;
        private Quaternion initialPrefabRotation;
        private Vector3 initialPrefabScale;

        private struct TransformState
        {
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal Vector3 Scale;
        }

        private sealed class ComponentState
        {
            internal Component Component;
            internal PropertyInfo Property;
            internal object Value;
        }

        private sealed class RigidbodyState
        {
            internal Component Body;
            internal PropertyInfo Kinematic;
            internal PropertyInfo Gravity;
            internal PropertyInfo Collisions;
            internal PropertyInfo Velocity;
            internal PropertyInfo AngularVelocity;
            internal bool WasKinematic;
            internal bool HadGravity;
            internal bool HadCollisions;
            internal object PreviousVelocity;
            internal object PreviousAngularVelocity;
        }

        internal GameObject PrefabRoot { get; private set; }
        internal GameObject PreviewRoot { get; private set; }
        internal bool HasUnsavedChanges { get; private set; }
        internal Component Browser => browser;
        internal AircraftCatalog.Entry Aircraft => entry;

        internal bool TryGetPrefabTransform(Transform preview, out Transform prefab)
            => prefabTransforms.TryGetValue(preview, out prefab);
        internal bool TryGetPreviewTransform(Transform prefab, out Transform preview)
            => previewTransforms.TryGetValue(prefab, out preview);
        internal IEnumerable<KeyValuePair<Transform, Transform>> MappedTransforms => prefabTransforms;

        internal Vector3 LocalPosition(Transform target) => target == PreviewRoot.transform
            ? initialPrefabPosition + Quaternion.Inverse(initialRootRotation) * (target.position - initialRootPosition)
            : target.localPosition;
        internal Quaternion LocalRotation(Transform target) => target == PreviewRoot.transform
            ? initialPrefabRotation * (Quaternion.Inverse(initialRootRotation) * target.rotation)
            : target.localRotation;
        internal Vector3 LocalScale(Transform target) => target == PreviewRoot.transform
            ? new Vector3(ScaleRoot(initialPrefabScale.x, initialRootScale.x, target.localScale.x),
                ScaleRoot(initialPrefabScale.y, initialRootScale.y, target.localScale.y),
                ScaleRoot(initialPrefabScale.z, initialRootScale.z, target.localScale.z))
            : target.localScale;
        internal Vector3 LocalPositionToWorld(Transform target, Vector3 value) => target == PreviewRoot.transform
            ? initialRootPosition + initialRootRotation * (value - initialPrefabPosition)
            : target.parent ? target.parent.TransformPoint(value) : value;
        internal Quaternion LocalRotationToWorld(Transform target, Quaternion value) => target == PreviewRoot.transform
            ? initialRootRotation * (Quaternion.Inverse(initialPrefabRotation) * value)
            : target.parent ? target.parent.rotation * value : value;

        internal static DesignerAircraftPreview Create(Component browser, AircraftCatalog.Entry entry)
        {
            if (!browser || entry == null || entry.Prefabs == null)
                throw new InvalidOperationException("The aircraft copy is unavailable.");
            GameObject prefab = entry.Prefabs.Copy(AircraftPrefabCopies.AircraftField);
            if (!prefab) throw new InvalidOperationException("The aircraft prefab is unavailable.");
            FieldInfo field = browser.GetType().GetField("spawnedUnitObject", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new MissingFieldException("EncyclopediaBrowser.spawnedUnitObject");
            GameObject displayed = field.GetValue(browser) as GameObject;
            if (!displayed) throw new InvalidOperationException("The Encyclopedia aircraft is unavailable.");

            var result = new DesignerAircraftPreview { PrefabRoot = prefab, browser = browser, displayedAircraft = displayed, entry = entry };
            try
            {
                result.holder = new GameObject("NuclearExplorer_DesignerStaging");
                result.holder.SetActive(false);
                MethodInfo instantiate = typeof(UnityEngine.Object).GetMethod("Instantiate", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(UnityEngine.Object), typeof(Transform), typeof(bool) }, null)
                    ?? throw new MissingMethodException("UnityEngine.Object.Instantiate(Object, Transform, bool)");
                result.PreviewRoot = instantiate.Invoke(null, new object[] { prefab, result.holder.transform, false }) as GameObject;
                if (!result.PreviewRoot) throw new InvalidOperationException("Could not create the designer aircraft.");
                result.PreviewRoot.name = prefab.name + " [Designer]";
                result.PreviewRoot.SetActive(false);
                BuildMapping(result.PreviewRoot.transform, prefab.transform, result.prefabTransforms, result.previewTransforms);
                var joints = new List<Component>();
                var rigidbodies = new List<Component>();
                result.PrepareStatic(result.PreviewRoot.transform, joints, rigidbodies);
                // The designer view is static. Without rigidbodies, a raycast identifies the
                // hit collider's own transform instead of an ancestor rigidbody's transform.
                foreach (Component joint in joints) UnityEngine.Object.Destroy(joint);
                foreach (Component body in rigidbodies) UnityEngine.Object.Destroy(body);
                result.PreviewRoot.transform.SetParent(null, true);
                UnityEngine.Object.Destroy(result.holder);
                result.holder = null;
                result.PreviewRoot.transform.position = displayed.transform.position;
                result.PreviewRoot.transform.rotation = displayed.transform.rotation;
                result.PreviewRoot.transform.localScale = displayed.transform.lossyScale;
                result.RefreshHiddenParts();
                result.PreviewRoot.SetActive(true);
                result.RestorePreviewHierarchy();
                result.CaptureTransforms();
                result.savedPrefabSnapshot = AircraftPrefabSnapshot.Write(entry.Prefabs, entry.Parameters, entry.Definition);
                return result;
            }
            catch { result.Destroy(); throw; }
        }

        internal void Destroy()
        {
            if (PreviewRoot)
            {
                PreviewRoot.SetActive(false);
                UnityEngine.Object.Destroy(PreviewRoot);
                PreviewRoot = null;
            }
            if (holder)
            {
                holder.SetActive(false);
                UnityEngine.Object.Destroy(holder);
                holder = null;
            }
            foreach (ComponentState state in hiddenComponents)
            {
                if (!state.Component) continue;
                try { state.Property.SetValue(state.Component, state.Value, null); }
                catch (Exception ex) { ExplorerCore.LogWarning("Could not restore Encyclopedia aircraft component: " + ex.Message); }
            }
            foreach (RigidbodyState state in frozenBodies)
            {
                if (!state.Body) continue;
                try
                {
                    state.Kinematic.SetValue(state.Body, state.WasKinematic, null);
                    state.Gravity.SetValue(state.Body, state.HadGravity, null);
                    state.Collisions.SetValue(state.Body, state.HadCollisions, null);
                    if (!state.WasKinematic)
                    {
                        state.Velocity.SetValue(state.Body, state.PreviousVelocity, null);
                        state.AngularVelocity.SetValue(state.Body, state.PreviousAngularVelocity, null);
                    }
                }
                catch (Exception ex) { ExplorerCore.LogWarning("Could not restore Encyclopedia aircraft physics: " + ex.Message); }
            }
            hiddenComponents.Clear();
            hiddenSet.Clear();
            frozenBodies.Clear();
            frozenSet.Clear();
            browser = null;
            displayedAircraft = null;
            PrefabRoot = null;
            PreviewRoot = null;
            prefabTransforms.Clear();
            previewTransforms.Clear();
            lastTransforms.Clear();
            entry = null;
        }

        private void CaptureTransforms()
        {
            Transform previewRoot = PreviewRoot.transform;
            Transform prefabRoot = PrefabRoot.transform;
            initialRootPosition = previewRoot.position;
            initialRootRotation = previewRoot.rotation;
            initialRootScale = previewRoot.localScale;
            initialPrefabPosition = prefabRoot.localPosition;
            initialPrefabRotation = prefabRoot.localRotation;
            initialPrefabScale = prefabRoot.localScale;
            foreach (var pair in prefabTransforms) lastTransforms.Add(pair.Key, Capture(pair.Key));
        }

        private void RestorePreviewHierarchy()
        {
            foreach (var pair in prefabTransforms)
            {
                Transform preview = pair.Key;
                Transform prefab = pair.Value;
                if (!preview || !prefab || preview == PreviewRoot.transform) continue;
                if (!prefab.parent || !previewTransforms.TryGetValue(prefab.parent, out Transform expectedParent) || !expectedParent)
                    throw new InvalidOperationException("Cannot find the prefab parent for " + prefab.name + ".");
                if (preview.parent != expectedParent) preview.SetParent(expectedParent, false);
                preview.localPosition = prefab.localPosition;
                preview.localRotation = prefab.localRotation;
                preview.localScale = prefab.localScale;
            }
        }

        internal void SyncTransforms()
        {
            foreach (var pair in prefabTransforms)
            {
                Transform preview = pair.Key;
                Transform prefab = pair.Value;
                if (!preview || !prefab) throw new InvalidOperationException("An aircraft object was destroyed; its transform cannot be saved.");
                if (preview != PreviewRoot.transform)
                {
                    if (!prefab.parent || !previewTransforms.TryGetValue(prefab.parent, out Transform expectedParent) || !expectedParent)
                        throw new InvalidOperationException("Cannot find the prefab parent for " + prefab.name + ".");
                    if (preview.parent != expectedParent)
                    {
                        // Some game components detach parts when the preview becomes active.
                        // Keep the editable view aligned with the prefab, without saving that detachment.
                        TransformState previous = lastTransforms[preview];
                        preview.SetParent(expectedParent, false);
                        preview.localPosition = previous.Position;
                        preview.localRotation = previous.Rotation;
                        preview.localScale = previous.Scale;
                    }
                }
                TransformState current = Capture(preview);
                TransformState last = lastTransforms[preview];
                if (current.Position == last.Position && current.Rotation == last.Rotation && current.Scale == last.Scale) continue;
                if (preview == PreviewRoot.transform)
                {
                    prefab.localPosition = initialPrefabPosition + Quaternion.Inverse(initialRootRotation) * (preview.position - initialRootPosition);
                    prefab.localRotation = initialPrefabRotation * (Quaternion.Inverse(initialRootRotation) * preview.rotation);
                    prefab.localScale = new Vector3(ScaleRoot(initialPrefabScale.x, initialRootScale.x, preview.localScale.x),
                        ScaleRoot(initialPrefabScale.y, initialRootScale.y, preview.localScale.y),
                        ScaleRoot(initialPrefabScale.z, initialRootScale.z, preview.localScale.z));
                }
                else
                {
                    prefab.localPosition = preview.localPosition;
                    prefab.localRotation = preview.localRotation;
                    prefab.localScale = preview.localScale;
                }
                lastTransforms[preview] = current;
                HasUnsavedChanges = true;
            }
        }

        internal void Save()
        {
            SyncTransforms();
            XElement snapshot = AircraftPrefabSnapshot.Write(entry.Prefabs, entry.Parameters, entry.Definition);
            AircraftCatalog.Save(entry);
            savedPrefabSnapshot = snapshot;
            HasUnsavedChanges = false;
        }

        internal void DiscardChanges()
        {
            if (entry == null || savedPrefabSnapshot == null) return;
            AircraftPrefabSnapshot.Read(savedPrefabSnapshot, entry.Prefabs, entry.Parameters, entry.Definition, true);
            HasUnsavedChanges = false;
        }

        private static TransformState Capture(Transform transform)
            => new TransformState { Position = transform.localPosition, Rotation = transform.localRotation, Scale = transform.localScale };

        private static float ScaleRoot(float prefab, float initial, float current)
        {
            if (Mathf.Abs(initial) < 0.000001f)
            {
                if (Mathf.Abs(current) < 0.000001f) return prefab;
                throw new InvalidOperationException("Cannot scale an aircraft root with a zero initial scale.");
            }
            return prefab * current / initial;
        }

        internal void Update()
        {
            try
            {
                foreach (RigidbodyState state in frozenBodies)
                {
                    if (!state.Body) continue;
                    if (!(bool)state.Kinematic.GetValue(state.Body, null)) state.Kinematic.SetValue(state.Body, true, null);
                    if ((bool)state.Gravity.GetValue(state.Body, null)) state.Gravity.SetValue(state.Body, false, null);
                }
                if (Time.unscaledTime < nextScan) return;
                nextScan = Time.unscaledTime + 1f;
                RefreshHiddenParts();
            }
            catch (Exception ex) { ExplorerCore.LogWarning("Could not hide an Encyclopedia aircraft part: " + ex.Message); }
        }

        private void RefreshHiddenParts()
        {
            if (!browser || !displayedAircraft) return;
            var visited = new HashSet<Transform>();
            HideDisplayed(displayedAircraft.transform, visited);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var spawnedParts = browser.GetType().GetField("spawnedParts", flags)?.GetValue(browser) as IEnumerable;
            if (spawnedParts != null)
                foreach (object item in spawnedParts)
                    if (item is Transform part && part) HideDisplayed(part, visited);

            Type unitType = FindType("Unit");
            Component unit = unitType == null ? null : displayedAircraft.GetComponent(unitType);
            if (unit) FreezeBody(unitType.GetField("<rb>k__BackingField", flags)?.GetValue(unit) as Component);
            var partLookup = unit ? unitType.GetField("partLookup", flags)?.GetValue(unit) as IEnumerable : null;
            Type partType = FindType("UnitPart");
            if (partLookup != null)
                foreach (object item in partLookup)
                    if (item is Component part && part)
                    {
                        HideDisplayed(part.transform, visited);
                        if (partType != null) FreezeBody(partType.GetField("rb", flags)?.GetValue(part) as Component);
                    }

            Type aircraftType = FindType("Aircraft");
            Component aircraft = aircraftType == null ? null : displayedAircraft.GetComponent(aircraftType);
            if (aircraft)
                foreach (string name in new[] { "cockpitRenderers", "exteriorRenderers" })
                {
                    var renderers = aircraftType.GetField(name, flags)?.GetValue(aircraft) as IEnumerable;
                    if (renderers == null) continue;
                    foreach (object item in renderers)
                        if (item is Component renderer && renderer) HideComponent(renderer);
                }
        }

        private void HideDisplayed(Transform node, HashSet<Transform> visited)
        {
            if (!node || !visited.Add(node)) return;
            foreach (Component component in node.gameObject.GetComponents<Component>())
                if (component) HideComponent(component);
            for (int i = 0; i < node.childCount; i++) HideDisplayed(node.GetChild(i), visited);
        }

        private void HideComponent(Component component)
        {
            if (IsType(component, "UnityEngine.Rigidbody")) { FreezeBody(component); return; }
            bool renderer = component is Renderer;
            if (!renderer && !(component is Light) && !(component is Canvas) && !IsType(component, "UnityEngine.Collider")) return;
            string propertyName = renderer ? "forceRenderingOff" : "enabled";
            PropertyInfo property = component.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public)
                ?? throw new MissingMemberException(component.GetType().FullName, propertyName);
            if (hiddenSet.Add(component))
                hiddenComponents.Add(new ComponentState { Component = component, Property = property, Value = property.GetValue(component, null) });
            property.SetValue(component, renderer, null);
        }

        private void FreezeBody(Component body)
        {
            if (!body || !frozenSet.Add(body)) return;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            Type type = body.GetType();
            PropertyInfo Required(string name) => type.GetProperty(name, flags) ?? throw new MissingMemberException(type.FullName, name);
            var state = new RigidbodyState { Body = body, Kinematic = Required("isKinematic"), Gravity = Required("useGravity"),
                Collisions = Required("detectCollisions"), Velocity = Required("linearVelocity"), AngularVelocity = Required("angularVelocity") };
            state.WasKinematic = (bool)state.Kinematic.GetValue(body, null);
            state.HadGravity = (bool)state.Gravity.GetValue(body, null);
            state.HadCollisions = (bool)state.Collisions.GetValue(body, null);
            state.PreviousVelocity = state.Velocity.GetValue(body, null);
            state.PreviousAngularVelocity = state.AngularVelocity.GetValue(body, null);
            frozenBodies.Add(state);
            state.Gravity.SetValue(body, false, null);
            state.Collisions.SetValue(body, false, null);
            state.Kinematic.SetValue(body, true, null);
        }

        private static Type FindType(string name)
            => AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetType(name, false)).FirstOrDefault(type => type != null);

        private static void BuildMapping(Transform preview, Transform prefab, Dictionary<Transform, Transform> result,
            Dictionary<Transform, Transform> reverse)
        {
            if (preview.childCount != prefab.childCount) throw new InvalidOperationException("The prefab hierarchy changed while creating the designer view.");
            result.Add(preview, prefab);
            reverse.Add(prefab, preview);
            for (int i = 0; i < preview.childCount; i++) BuildMapping(preview.GetChild(i), prefab.GetChild(i), result, reverse);
        }

        private void PrepareStatic(Transform node, List<Component> joints, List<Component> rigidbodies)
        {
            foreach (Component component in node.gameObject.GetComponents<Component>())
            {
                if (!component) continue;
                if (component is Behaviour behaviour && !(component is Light) && !(component is Canvas))
                    behaviour.enabled = false;
                if (IsType(component, "UnityEngine.Rigidbody"))
                {
                    SetProperty(component, "useGravity", false);
                    SetProperty(component, "isKinematic", true);
                    SetProperty(component, "detectCollisions", true);
                    rigidbodies.Add(component);
                }
                if (IsType(component, "UnityEngine.Joint")) joints.Add(component);
                if (IsType(component, "UnityEngine.ParticleSystem")) StopParticles(component);
            }
            for (int i = 0; i < node.childCount; i++) PrepareStatic(node.GetChild(i), joints, rigidbodies);
        }

        private static void StopParticles(Component particle)
        {
            PropertyInfo main = particle.GetType().GetProperty("main", BindingFlags.Instance | BindingFlags.Public)
                ?? throw new MissingMemberException("ParticleSystem.main");
            object module = main.GetValue(particle, null);
            PropertyInfo playOnAwake = module.GetType().GetProperty("playOnAwake", BindingFlags.Instance | BindingFlags.Public)
                ?? throw new MissingMemberException("ParticleSystem.MainModule.playOnAwake");
            playOnAwake.SetValue(module, false, null);
            MethodInfo stop = particle.GetType().GetMethod("Stop", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null)
                ?? throw new MissingMethodException("ParticleSystem.Stop()");
            stop.Invoke(particle, null);
        }

        private static void SetProperty(Component component, string name, object value)
        {
            PropertyInfo property = component.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public)
                ?? throw new MissingMemberException(component.GetType().FullName, name);
            property.SetValue(component, value, null);
        }

        private static bool IsType(Component component, string name)
        {
            for (Type type = component.GetType(); type != null; type = type.BaseType)
                if (type.FullName == name) return true;
            return false;
        }
    }
}
