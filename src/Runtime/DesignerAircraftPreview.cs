using System.Collections;
using System.Xml.Linq;
using HarmonyLib;

namespace UnityExplorer.Runtime
{
    /// <summary>A non-simulated view of an aircraft's editable prefab.</summary>
    internal sealed class DesignerAircraftPreview
    {
        private static bool controlSurfaceAwakePatched;
        private static Type controlSurfaceType;
        private static readonly HashSet<Component> previewControlSurfaces = new();
        private readonly List<Component> ownedControlSurfaces = new();
        private readonly Dictionary<Transform, Transform> prefabTransforms = new();
        private readonly Dictionary<Transform, Transform> previewTransforms = new();
        private readonly Dictionary<Transform, TransformState> lastTransforms = new();
        private readonly Dictionary<Transform, BlenderRigBone> rigBones = new();
        private readonly Dictionary<object, Component> inspectorOwners = new();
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
        private readonly List<DeletedPart> deletedParts = new();
        private GameObject deletedHolder;
        private readonly Dictionary<Component, Action<bool>> removedComponents = new();

        internal bool IsRemovedComponent(Component component) => component && removedComponents.ContainsKey(component);

        internal Action<bool> PrepareComponentRemoval(Component component)
        {
            if (!component || component is Transform || !ContainsPrefabObject(component))
                throw new InvalidOperationException("Select a removable component on an aircraft part.");
            Action<bool> toggleView = null;
            if (previewTransforms.TryGetValue(component.transform, out Transform target) && target)
            {
                Type type = component.GetType();
                Component[] sourceComponents = component.gameObject.GetComponents(type);
                int index = Array.IndexOf(sourceComponents, component);
                Component[] viewComponents = target.gameObject.GetComponents(type);
                Component view = index >= 0 && index < viewComponents.Length ? viewComponents[index] : null;
                if (view is Renderer renderer) { bool enabled = renderer.enabled; toggleView = removed => renderer.enabled = removed ? false : enabled; }
                else if (view is Collider collider) { bool enabled = collider.enabled; toggleView = removed => collider.enabled = removed ? false : enabled; }
                else if (view is Light light) { bool enabled = light.enabled; toggleView = removed => light.enabled = removed ? false : enabled; }
            }
            return toggleView ?? (_ => { });
        }

        internal void SetComponentRemoved(Component component, Action<bool> toggleView, bool removed)
        {
            if (!component) throw new InvalidOperationException("The component is unavailable.");
            if (removed) removedComponents[component] = toggleView; else removedComponents.Remove(component);
            toggleView(removed);
            MarkChanged();
            foreach (var inspector in InspectorManager.Inspectors.OfType<UnityExplorer.Inspectors.GameObjectInspector>().ToArray())
                if (inspector.Target == component.gameObject) inspector.UpdateComponents();
        }

        internal sealed class DeletedPart
        {
            internal Transform Prefab, Preview, PrefabParent, PreviewParent;
            internal int PrefabIndex, PreviewIndex;
            internal readonly List<KeyValuePair<Transform, Transform>> Mapping = new();
        }
        private Vector3 initialRootPosition;
        private Quaternion initialRootRotation;
        private Vector3 initialRootScale;
        private Vector3 initialPrefabPosition;
        private Quaternion initialPrefabRotation;
        private Vector3 initialPrefabScale;
        private Vector3 spawnFramePosition;
        private Quaternion spawnFrameRotation;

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
        internal bool SavedDuringSession { get; private set; }
        internal Component Browser => browser;
        internal AircraftCatalog.Entry Aircraft => entry;

        internal bool TryGetPrefabTransform(Transform preview, out Transform prefab)
            => prefabTransforms.TryGetValue(preview, out prefab);
        internal bool TryGetPreviewTransform(Transform prefab, out Transform preview)
            => previewTransforms.TryGetValue(prefab, out preview);
        internal IEnumerable<KeyValuePair<Transform, Transform>> MappedTransforms => prefabTransforms;

        internal bool TryGetPrefabInspectorObject(object value, out object target)
        {
            target = null;
            GameObject gameObject = value is GameObject obj ? obj : value is Component component && component ? component.gameObject : null;
            if (!gameObject || !prefabTransforms.TryGetValue(gameObject.transform, out Transform prefab) || !prefab) return false;
            if (value is GameObject) { target = prefab.gameObject; return true; }
            if (!(value is Component viewComponent) || !viewComponent) return false;
            Type type = viewComponent.GetType();
            Component[] views = gameObject.GetComponents(type).Where(c => c && c.GetType() == type).ToArray();
            Component[] prefabs = prefab.GetComponents(type).Where(c => c && c.GetType() == type).ToArray();
            int index = Array.IndexOf(views, viewComponent);
            if (index < 0 || index >= prefabs.Length) return false;
            target = prefabs[index];
            return target != null;
        }

        internal bool TryGetInspectorPreviewTransform(object value, out Transform view)
        {
            view = null;
            if (value != null && inspectorOwners.TryGetValue(value, out Component owner)) value = owner;
            GameObject obj = value is GameObject go ? go : value is Component component && component ? component.gameObject : null;
            if (!obj || !PrefabRoot || !PreviewRoot) return false;
            Transform target = obj.transform;
            if (ContainsPrefabObject(obj))
                return previewTransforms.TryGetValue(target, out view) && view && view.IsChildOf(PreviewRoot.transform);
            if (target == PreviewRoot.transform || target.IsChildOf(PreviewRoot.transform))
            {
                view = target;
                return prefabTransforms.ContainsKey(target);
            }
            return false;
        }

        internal bool ContainsPrefabObject(object value)
        {
            if (value != null && inspectorOwners.TryGetValue(value, out Component owner)) value = owner;
            GameObject obj = value is GameObject go ? go : value is Component component && component ? component.gameObject : null;
            if (!obj || !PrefabRoot) return false;
            for (Transform node = obj.transform; node; node = node.parent)
                if (node == PrefabRoot.transform) return true;
            return false;
        }

        internal void RegisterInspectorObject(object value, Component owner)
        {
            if (value != null && owner && ContainsPrefabObject(owner)) inspectorOwners[value] = owner;
        }

        internal void RefreshPreviewTransform(object value)
        {
            Transform prefab = value is Transform transform ? transform : value is GameObject obj && obj ? obj.transform : null;
            if (!prefab || !previewTransforms.TryGetValue(prefab, out Transform target) || !target) return;
            if (target == PreviewRoot.transform)
            {
                target.position = initialRootPosition + initialRootRotation * (prefab.localPosition - initialPrefabPosition);
                target.rotation = initialRootRotation * (Quaternion.Inverse(initialPrefabRotation) * prefab.localRotation);
                target.localScale = new Vector3(ScaleRoot(initialRootScale.x, initialPrefabScale.x, prefab.localScale.x),
                    ScaleRoot(initialRootScale.y, initialPrefabScale.y, prefab.localScale.y),
                    ScaleRoot(initialRootScale.z, initialPrefabScale.z, prefab.localScale.z));
            }
            else
            {
                target.localPosition = prefab.localPosition;
                target.localRotation = prefab.localRotation;
                target.localScale = prefab.localScale;
            }
            lastTransforms[target] = Capture(target);
        }

        internal void MarkChanged() => HasUnsavedChanges = true;

        internal void RefreshRig(BlenderRigLink source, BlenderRigLink view, BlenderRigDefinition definition)
        {
            if (!source || !view || !TryGetPrefabTransform(view.transform, out Transform sourceRoot) || sourceRoot != source.transform)
                throw new InvalidOperationException("The designer armature mapping is unavailable.");
            SyncTransforms();
            BlenderRigLink.SourceUpdate sourcePlan = source.PrepareSourceUpdate(definition);
            BlenderRigLink.SourceUpdate viewPlan = view.PrepareSourceUpdate(definition);
            if (!sourcePlan.Before.Keys.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(
                viewPlan.Before.Keys.OrderBy(name => name, StringComparer.Ordinal)))
                throw new InvalidDataException("The designer and prefab armature hierarchies differ.");
            source.ApplySourceUpdate(sourcePlan);
            view.ApplySourceUpdate(viewPlan);
            foreach (var pair in viewPlan.Before)
            {
                if (viewPlan.After.ContainsKey(pair.Key)) continue;
                Transform oldView = pair.Value.transform;
                Transform oldSource = sourcePlan.Before[pair.Key].transform;
                prefabTransforms.Remove(oldView); previewTransforms.Remove(oldSource);
                lastTransforms.Remove(oldView); rigBones.Remove(oldView);
            }
            foreach (var pair in viewPlan.After)
            {
                Transform viewBone = pair.Value.transform;
                Transform sourceBone = sourcePlan.After[pair.Key].transform;
                if (!prefabTransforms.ContainsKey(viewBone))
                {
                    prefabTransforms.Add(viewBone, sourceBone); previewTransforms.Add(sourceBone, viewBone);
                    rigBones.Add(viewBone, pair.Value);
                    pair.Value.enabled = false;
                }
            }
            foreach (var pair in prefabTransforms)
                if (pair.Key && (pair.Key == view.transform || pair.Key.IsChildOf(view.transform)))
                    lastTransforms[pair.Key] = Capture(pair.Key);
            MarkChanged();
        }

        internal GameObject AddExportedPart(GameObject source, Transform parent)
        {
            if (!source || !parent || !TryGetPrefabTransform(parent, out Transform prefabParent) || !prefabParent)
                throw new InvalidOperationException("Select an aircraft part and an exported prefab.");
            MethodInfo instantiate = typeof(UnityEngine.Object).GetMethod("Instantiate", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(UnityEngine.Object), typeof(Transform), typeof(bool) }, null)
                ?? throw new MissingMethodException("UnityEngine.Object.Instantiate(Object, Transform, bool)");
            GameObject part = null, view = null, staging = null;
            var added = new Dictionary<Transform, Transform>();
            var reverse = new Dictionary<Transform, Transform>();
            try
            {
                part = instantiate.Invoke(null, new object[] { source, prefabParent, false }) as GameObject;
                if (!part) throw new InvalidOperationException("Could not copy the exported prefab.");
                part.name = source.name;
                PrefabCatalog.BindAircraftReferences(source, part, PrefabRoot);
                staging = new GameObject("NuclearExplorer_ImportStaging");
                staging.SetActive(false);
                view = instantiate.Invoke(null, new object[] { part, staging.transform, false }) as GameObject;
                if (!view) throw new InvalidOperationException("Could not create the designer view of the imported part.");
                view.name = source.name;
                view.SetActive(false);
                BuildMapping(view.transform, part.transform, added, reverse);
                var joints = new List<Component>();
                var bodies = new List<Component>();
                PrepareStatic(view.transform, joints, bodies);
                foreach (Component joint in joints) UnityEngine.Object.Destroy(joint);
                foreach (Component body in bodies) UnityEngine.Object.Destroy(body);
                view.transform.SetParent(parent, false);
                PrefabCatalog.BindAircraftReferences(source, view, PreviewRoot);
                view.transform.localPosition = part.transform.localPosition;
                view.transform.localRotation = part.transform.localRotation;
                view.transform.localScale = part.transform.localScale;
                foreach (var pair in added)
                {
                    prefabTransforms.Add(pair.Key, pair.Value);
                    previewTransforms.Add(pair.Value, pair.Key);
                    lastTransforms.Add(pair.Key, Capture(pair.Key));
                    BlenderRigBone bone = pair.Key.GetComponent<BlenderRigBone>();
                    if (bone) rigBones.Add(pair.Key, bone);
                }
                view.SetActive(part.activeSelf);
                DisablePreviewBehaviours(view.transform);
                MarkChanged();
                return part;
            }
            catch
            {
                foreach (var pair in added) { prefabTransforms.Remove(pair.Key); previewTransforms.Remove(pair.Value); lastTransforms.Remove(pair.Key); rigBones.Remove(pair.Key); }
                if (view) UnityEngine.Object.Destroy(view);
                if (part) UnityEngine.Object.Destroy(part);
                throw;
            }
            finally { if (staging) UnityEngine.Object.Destroy(staging); }
        }

        internal DeletedPart DeletePart(GameObject obj)
        {
            if (!obj || obj == PrefabRoot || !previewTransforms.TryGetValue(obj.transform, out Transform view) || !view)
                throw new InvalidOperationException("Select a removable aircraft part.");
            var part = new DeletedPart { Prefab = obj.transform, Preview = view, PrefabParent = obj.transform.parent,
                PreviewParent = view.parent, PrefabIndex = obj.transform.GetSiblingIndex(), PreviewIndex = view.GetSiblingIndex() };
            foreach (var pair in prefabTransforms)
                for (Transform node = pair.Value; node; node = node.parent)
                    if (node == part.Prefab) { part.Mapping.Add(pair); break; }
            if (!deletedHolder)
            {
                deletedHolder = new GameObject("NuclearExplorer_DesignerDeletedParts");
                deletedHolder.SetActive(false);
            }
            DetachPart(part);
            return part;
        }

        internal void DetachPart(DeletedPart part)
        {
            if (!part.Prefab || !part.Preview || !deletedHolder) throw new InvalidOperationException("The removed part is unavailable.");
            foreach (var pair in part.Mapping) { prefabTransforms.Remove(pair.Key); previewTransforms.Remove(pair.Value); }
            part.Prefab.SetParent(deletedHolder.transform, false);
            part.Preview.SetParent(deletedHolder.transform, false);
            if (!deletedParts.Contains(part)) deletedParts.Add(part);
            MarkChanged();
        }

        internal void RestorePart(DeletedPart part)
        {
            if (!part.Prefab || !part.Preview || !part.PrefabParent || !part.PreviewParent)
                throw new InvalidOperationException("The removed part or its parent is unavailable.");
            part.Prefab.SetParent(part.PrefabParent, false);
            part.Prefab.SetSiblingIndex(part.PrefabIndex);
            part.Preview.SetParent(part.PreviewParent, false);
            part.Preview.SetSiblingIndex(part.PreviewIndex);
            foreach (var pair in part.Mapping) { prefabTransforms.Add(pair.Key, pair.Value); previewTransforms.Add(pair.Value, pair.Key); }
            deletedParts.Remove(part);
            MarkChanged();
        }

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

        // Encyclopedia uses the spawn transform's position and orientation as a rigid
        // frame; its scale is not applied when the game spawns an aircraft.
        internal Quaternion GlobalAxes => spawnFrameRotation;
        internal Vector3 GlobalPosition(Transform target) => Quaternion.Inverse(spawnFrameRotation) * (target.position - spawnFramePosition);
        internal Quaternion GlobalRotation(Transform target) => Quaternion.Inverse(spawnFrameRotation) * target.rotation;
        internal Vector3 GlobalPositionToWorld(Vector3 value) => spawnFramePosition + spawnFrameRotation * value;
        internal Quaternion GlobalRotationToWorld(Quaternion value) => spawnFrameRotation * value;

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
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Transform spawn = browser.GetType().GetField("spawnTransform", flags)?.GetValue(browser) as Transform;
            if (!spawn) throw new InvalidOperationException("The Encyclopedia aircraft spawn transform is unavailable.");
            FieldInfo spawnOffsetField = entry.Definition.GetType().GetField("spawnOffset", flags)
                ?? throw new MissingFieldException("UnitDefinition.spawnOffset");
            FieldInfo restRotationField = entry.Definition.GetType().GetField("restRotation", flags)
                ?? throw new MissingFieldException("AircraftDefinition.restRotation");
            Vector3 spawnOffset = (Vector3)spawnOffsetField.GetValue(entry.Definition);
            Vector3 restRotation = (Vector3)restRotationField.GetValue(entry.Definition);
            Vector3 spawnPosition = spawn.position + Vector3.up * spawnOffset.y;
            Quaternion spawnRotation = spawn.rotation * Quaternion.Euler(restRotation);
            return Create(browser, entry, prefab, displayed, spawn, spawnPosition, spawnRotation);
        }

        internal static DesignerAircraftPreview CreateSelection(Component menu, AircraftCatalog.Entry entry)
        {
            if (!menu || entry == null || entry.Prefabs == null)
                throw new InvalidOperationException("Select an aircraft copy first.");
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            GameObject prefab = entry.Prefabs.Copy(AircraftPrefabCopies.AircraftField);
            Component aircraft = menu.GetType().GetField("previewAircraft", flags)?.GetValue(menu) as Component;
            Component airbase = menu.GetType().GetField("airbase", flags)?.GetValue(menu) as Component;
            Transform spawn = airbase ? airbase.GetType().GetField("aircraftSelectionTransform", flags)?.GetValue(airbase) as Transform : null;
            if (!prefab || !aircraft || !spawn) throw new InvalidOperationException("The aircraft selection preview is unavailable.");
            FieldInfo rotationField = entry.Definition.GetType().GetField("restRotation", flags)
                ?? throw new MissingFieldException("AircraftDefinition.restRotation");
            return Create(menu, entry, prefab, aircraft.gameObject, spawn, aircraft.transform.position,
                spawn.rotation * Quaternion.Euler((Vector3)rotationField.GetValue(entry.Definition)));
        }

        private static DesignerAircraftPreview Create(Component browser, AircraftCatalog.Entry entry, GameObject prefab,
            GameObject displayed, Transform spawn, Vector3 spawnPosition, Quaternion spawnRotation)
        {
            EnsureControlSurfaceAwakePatch();
            Vector3 prefabScale = prefab.transform.localScale;

            var result = new DesignerAircraftPreview { PrefabRoot = prefab, browser = browser, displayedAircraft = displayed, entry = entry,
                spawnFramePosition = spawn.position, spawnFrameRotation = spawn.rotation };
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
                result.PreviewRoot.transform.position = spawnPosition;
                result.PreviewRoot.transform.rotation = spawnRotation;
                result.PreviewRoot.transform.localScale = prefabScale;
                result.RefreshHiddenParts();
                result.PreviewRoot.SetActive(true);
                DisablePreviewBehaviours(result.PreviewRoot.transform);
                result.RestorePreviewHierarchy();
                result.PreviewRoot.transform.position = spawnPosition;
                result.PreviewRoot.transform.rotation = spawnRotation;
                result.PreviewRoot.transform.localScale = prefabScale;
                result.CaptureTransforms();
                result.savedPrefabSnapshot = AircraftPrefabSnapshot.Write(entry.Prefabs, entry.Parameters, entry.Definition);
                return result;
            }
            catch { result.Destroy(); throw; }
        }

        internal void Destroy()
        {
            if (deletedHolder) { UnityEngine.Object.Destroy(deletedHolder); deletedHolder = null; }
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
            foreach (Component component in ownedControlSurfaces) previewControlSurfaces.Remove(component);
            ownedControlSurfaces.Clear();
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
            rigBones.Clear();
            inspectorOwners.Clear();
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
            foreach (var pair in prefabTransforms)
            {
                lastTransforms.Add(pair.Key, Capture(pair.Key));
                BlenderRigBone bone = pair.Key.GetComponent<BlenderRigBone>();
                if (bone) rigBones.Add(pair.Key, bone);
            }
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
                rigBones.TryGetValue(preview, out BlenderRigBone bone);
                if (bone)
                {
                    // Save every bone's input independently from its IK-solved transform.
                    BlenderRigBone savedBone = prefab.GetComponent<BlenderRigBone>();
                    if (!savedBone) throw new InvalidOperationException("The prefab bone is unavailable.");
                    if (savedBone.inputPosition != bone.inputPosition || savedBone.inputRotation != bone.inputRotation ||
                        savedBone.inputScale != bone.inputScale || savedBone.restLocalPosition != bone.restLocalPosition ||
                        savedBone.restLocalRotation != bone.restLocalRotation || savedBone.restLocalScale != bone.restLocalScale)
                    {
                        savedBone.inputPosition = bone.inputPosition; savedBone.inputRotation = bone.inputRotation; savedBone.inputScale = bone.inputScale;
                        savedBone.restLocalPosition = bone.restLocalPosition; savedBone.restLocalRotation = bone.restLocalRotation; savedBone.restLocalScale = bone.restLocalScale;
                        HasUnsavedChanges = true;
                    }
                    lastTransforms[preview] = current;
                    continue;
                }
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
            SavedDuringSession = true;
            savedPrefabSnapshot = snapshot;
            HasUnsavedChanges = false;
        }

        internal void DiscardChanges()
        {
            if (entry == null || savedPrefabSnapshot == null) return;
            for (int i = deletedParts.Count - 1; i >= 0; i--) RestorePart(deletedParts[i]);
            removedComponents.Clear();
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

        private static void EnsureControlSurfaceAwakePatch()
        {
            if (controlSurfaceAwakePatched) return;
            Type type = FindType("ControlSurface") ?? throw new TypeLoadException("ControlSurface");
            MethodInfo awake = type.GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                ?? throw new MissingMethodException(type.FullName, "Awake");
            ExplorerCore.Harmony.Patch(awake, prefix: new HarmonyMethod(typeof(DesignerAircraftPreview), nameof(BeforeControlSurfaceAwake)));
            controlSurfaceType = type;
            controlSurfaceAwakePatched = true;
        }

        private static bool BeforeControlSurfaceAwake(Component __instance)
        {
            return !__instance || !previewControlSurfaces.Contains(__instance);
        }

        private static void DisablePreviewBehaviours(Transform node)
        {
            foreach (Component component in node.gameObject.GetComponents<Component>())
                if (component is Behaviour behaviour && !(component is Light) && !(component is Canvas) && !(component is BlenderRigLink))
                    behaviour.enabled = false;
            for (int i = 0; i < node.childCount; i++) DisablePreviewBehaviours(node.GetChild(i));
        }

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
                if (controlSurfaceType.IsInstanceOfType(component) && previewControlSurfaces.Add(component))
                    ownedControlSurfaces.Add(component);
                if (component is Behaviour behaviour && !(component is Light) && !(component is Canvas) && !(component is BlenderRigLink))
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
