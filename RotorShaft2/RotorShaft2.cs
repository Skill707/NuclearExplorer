using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using UnityExplorer.Runtime;

namespace NuclearExplorer.Rotor
{
    [BepInPlugin("com.nuclearexplorer.rotor", "NuclearExplorer Rotor", "1.0.0")]
    [BepInDependency("com.sinai.unityexplorer")]
    public sealed class RotorPlugin : BaseUnityPlugin
    {
        private void Awake()
        {
            var harmony = new Harmony("com.nuclearexplorer.rotor");
            harmony.Patch(AccessTools.Method(typeof(SwashRotor), "SetPitch"), prefix: new HarmonyMethod(typeof(RotorPlugin), nameof(SetPitch)));
            harmony.Patch(AccessTools.Method(typeof(SwashRotor), "GetDistanceFromAxis"), prefix: new HarmonyMethod(typeof(RotorPlugin), nameof(Distance)));
            harmony.Patch(AccessTools.Method(typeof(SwashRotor), "SampleForces"),
                transpiler: new HarmonyMethod(typeof(RotorPlugin), nameof(UseRotorPlane)));
        }
        private static bool SetPitch(SwashRotor __instance)
        {
            if (!RotorShaft2.TryGetOwner(__instance, out RotorShaft2 shaft)) return true;
            shaft.SampleArmature();
            return false;
        }
        private static bool Distance(SwashRotor __instance, ref float __result)
        {
            if (!RotorShaft2.TryGetOwner(__instance, out RotorShaft2 shaft)) return true;
            __result = shaft.BladeRadius(__instance);
            return false;
        }
        private static IEnumerable<CodeInstruction> UseRotorPlane(IEnumerable<CodeInstruction> instructions)
        {
            var right = AccessTools.PropertyGetter(typeof(Transform), "right");
            var replacement = AccessTools.DeclaredMethod(typeof(RotorPlugin), nameof(HingeRightInRotorPlane));
            var code = instructions.ToList();
            int count = code.Count(item => (item.opcode == OpCodes.Call || item.opcode == OpCodes.Callvirt) && Equals(item.operand, right));
            if (count != 2) throw new InvalidOperationException("Unexpected SwashRotor.SampleForces geometry; rotor-plane patch was not installed.");
            foreach (CodeInstruction instruction in code)
            {
                if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) || !Equals(instruction.operand, right))
                {
                    yield return instruction;
                    continue;
                }
                var loadBlade = new CodeInstruction(OpCodes.Ldarg_0);
                loadBlade.labels.AddRange(instruction.labels);
                loadBlade.blocks.AddRange(instruction.blocks);
                yield return loadBlade;
                yield return new CodeInstruction(OpCodes.Call, replacement);
            }
        }
        private static Vector3 HingeRightInRotorPlane(Transform hinge, SwashRotor blade)
        {
            if (!RotorShaft2.TryGetOwner(blade, out RotorShaft2 shaft)) return hinge.right;
            Vector3 axis = shaft.transform.up;
            Vector3 radial = Vector3.ProjectOnPlane(hinge.forward, axis);
            if (radial.sqrMagnitude < 0.00000001f) throw new InvalidOperationException("Blade direction is parallel to the rotor axis.");
            return Vector3.Cross(axis, radial).normalized;
        }
    }

    public sealed class RotorShaft2 : RotorShaft
    {
        public BlenderRigLink armature;
        public string controlBoneName;
        public string rotorBoneName;
        public string rotatingSwashBoneName;
        public string[] bladeHingeNames;
        public float collectiveTravelDistance;
        public Vector3 pitchAxis = new Vector3(1, 0, 0), rollAxis = new Vector3(0, 0, 1), collectiveAxis = Vector3.zero;

        private static readonly MethodInfo GameAwake = AccessTools.DeclaredMethod(typeof(RotorShaft), "Awake");
        private static readonly MethodInfo GameUpdate = AccessTools.DeclaredMethod(typeof(RotorShaft), "Update");
        private static readonly MethodInfo GameFixedUpdate = AccessTools.DeclaredMethod(typeof(RotorShaft), "FixedUpdate");
        private static readonly MethodInfo RigInput = AccessTools.DeclaredMethod(typeof(BlenderRigLink), "SetBoneInput");
        private static readonly MethodInfo RigUpdate = AccessTools.DeclaredMethod(typeof(BlenderRigLink), "Update");
        private static readonly PropertyInfo RigError = AccessTools.DeclaredProperty(typeof(BlenderRigLink), "Error");
        private static readonly FieldInfo Rotors = AccessTools.Field(typeof(RotorShaft), "rotors");
        private static readonly FieldInfo Hub = AccessTools.Field(typeof(RotorShaft), "hubRotator");
        private static readonly FieldInfo Pitch = AccessTools.Field(typeof(RotorShaft), "swashPlatePitch");
        private static readonly FieldInfo Roll = AccessTools.Field(typeof(RotorShaft), "swashPlateRoll");
        private static readonly FieldInfo Collective = AccessTools.Field(typeof(RotorShaft), "swashPlateCollective");
        private static readonly FieldInfo CyclicTravel = AccessTools.Field(typeof(RotorShaft), "cyclicTravel");
        private static readonly FieldInfo CollectiveTravel = AccessTools.Field(typeof(RotorShaft), "collectiveTravel");
        private static readonly Dictionary<SwashRotor, RotorShaft2> Owners = new Dictionary<SwashRotor, RotorShaft2>();
        private BlenderRigBone control, rotor, swash;
        private SwashRotor[] blades;
        private Quaternion controlNeutral, rotorNeutral, swashNeutral;
        private Quaternion lastTilt = Quaternion.identity, lastSpin = Quaternion.identity;
        private Vector3 positionNeutral, lastOffset;
        private long sourceTicks;
        private float lastSampleAngle = float.NaN, lastPitch, lastRoll, lastCollective;
        private bool ready, failed;

        internal static bool TryGetOwner(SwashRotor blade, out RotorShaft2 shaft) => Owners.TryGetValue(blade, out shaft) && shaft;
        private BlenderRigBone Bone(string name)
        {
            var found = armature.GetComponentsInChildren<BlenderRigBone>(true).Where(b => b && b.boneName == name && b.GetComponentInParent<BlenderRigLink>() == armature).ToArray();
            if (found.Length != 1) throw new InvalidOperationException("Expected one bone: " + name);
            return found[0];
        }
        private void Awake() { if (enabled) InitializeRotor(); }
        private void OnEnable() { if (!ready && !failed) InitializeRotor(); }
        private void InitializeRotor()
        {
            if (ready || failed) return;
            try
            {
                if (!armature || bladeHingeNames == null || bladeHingeNames.Length != 5 || bladeHingeNames.Any(string.IsNullOrEmpty) || bladeHingeNames.Distinct().Count() != 5)
                    throw new InvalidOperationException("RotorShaft2 needs an armature and five distinct hinge bones.");
                control = Bone(controlBoneName); rotor = Bone(rotorBoneName); swash = Bone(rotatingSwashBoneName);
                if (control == rotor || control == swash || rotor == swash)
                    throw new InvalidOperationException("Control, rotor and swashplate must be different bones.");
                var hinges = bladeHingeNames.Select(Bone).ToArray();
                var original = (SwashRotor[])Rotors.GetValue(this);
                if (original == null || original.Length != 5 || original.Any(b => !b || !b.hinge) || original.Distinct().Count() != 5)
                    throw new InvalidOperationException("Expected five distinct configured blades.");
                if (!(Hub.GetValue(this) as Transform)) throw new InvalidOperationException("The game rotor hub is missing.");
                if (!armature.transform.IsChildOf(transform)) throw new InvalidOperationException("The armature must be attached to the rotor shaft.");
                blades = original;
                controlNeutral = control.inputRotation; rotorNeutral = rotor.inputRotation; swashNeutral = swash.inputRotation;
                positionNeutral = control.inputPosition;
                sourceTicks = armature.sourceTicks;
                for (int i = 0; i < blades.Length; i++)
                {
                    Transform target = hinges[i].transform;
                    if (blades[i].hinge.parent != target) throw new InvalidOperationException("Blade is not attached to its configured hinge: " + bladeHingeNames[i]);
                }
                foreach (SwashRotor blade in blades) Owners.Add(blade, this);
                GameAwake.Invoke(this, null);
                ready = true;
            }
            catch (Exception ex)
            {
                if (blades != null) foreach (SwashRotor blade in blades)
                    if (blade && Owners.TryGetValue(blade, out RotorShaft2 owner) && owner == this) Owners.Remove(blade);
                Fail(ex);
            }
        }
        internal float BladeRadius(SwashRotor blade)
        {
            Vector3 axis = rotor.transform.TransformDirection(Vector3.forward).normalized;
            return Vector3.ProjectOnPlane(blade.hinge.position - rotor.transform.position, axis).magnitude;
        }
        internal void SampleArmature()
        {
            if (!ready || failed) return;
            try
            {
                Transform hub = (Transform)Hub.GetValue(this);
                if (!hub) throw new InvalidOperationException("The game rotor hub is unavailable.");
                if (sourceTicks != armature.sourceTicks) RefreshArmature();
                float angle = hub.localEulerAngles.y, pitch = (float)Pitch.GetValue(this), roll = (float)Roll.GetValue(this), collective = (float)Collective.GetValue(this);
                if (angle == lastSampleAngle && pitch == lastPitch && roll == lastRoll && collective == lastCollective) return;
                Vector3 angles = pitchAxis * (pitch * (float)CyclicTravel.GetValue(this)) + rollAxis * (roll * (float)CyclicTravel.GetValue(this)) + collectiveAxis * (collective * (float)CollectiveTravel.GetValue(this));
                lastTilt = Quaternion.AngleAxis(-angles.z, Vector3.up) * Quaternion.AngleAxis(-angles.y, Vector3.forward) * Quaternion.AngleAxis(-angles.x, Vector3.right);
                lastSpin = Quaternion.AngleAxis(angle, Vector3.forward);
                lastOffset = Vector3.forward * (collective * collectiveTravelDistance);
                RigInput.Invoke(armature, new object[] { control, positionNeutral + lastOffset, controlNeutral * lastTilt, control.inputScale });
                RigInput.Invoke(armature, new object[] { rotor, rotor.inputPosition, rotorNeutral * lastSpin, rotor.inputScale });
                RigInput.Invoke(armature, new object[] { swash, swash.inputPosition, swashNeutral * lastSpin, swash.inputScale });
                RigUpdate.Invoke(armature, null);
                string error = RigError.GetValue(armature, null) as string;
                if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
                lastSampleAngle = angle; lastPitch = pitch; lastRoll = roll; lastCollective = collective;
            }
            catch (Exception ex) { Fail(ex); throw; }
        }
        private void RefreshArmature()
        {
            BlenderRigBone nextControl = Bone(controlBoneName), nextRotor = Bone(rotorBoneName), nextSwash = Bone(rotatingSwashBoneName);
            controlNeutral = nextControl == control ? nextControl.inputRotation * Quaternion.Inverse(lastTilt) : nextControl.inputRotation;
            positionNeutral = nextControl == control ? nextControl.inputPosition - lastOffset : nextControl.inputPosition;
            rotorNeutral = nextRotor == rotor ? nextRotor.inputRotation * Quaternion.Inverse(lastSpin) : nextRotor.inputRotation;
            swashNeutral = nextSwash == swash ? nextSwash.inputRotation * Quaternion.Inverse(lastSpin) : nextSwash.inputRotation;
            control = nextControl; rotor = nextRotor; swash = nextSwash;
            Vector3 axis = rotor.transform.TransformDirection(Vector3.forward).normalized;
            for (int i = 0; i < blades.Length; i++)
            {
                Transform target = Bone(bladeHingeNames[i]).transform;
                if (blades[i].hinge.parent == target) continue;
                Vector3 radial = Vector3.ProjectOnPlane(target.position - rotor.transform.position, axis).normalized;
                if (radial.sqrMagnitude < 0.0001f) throw new InvalidOperationException("A blade hinge lies on the shaft axis.");
                blades[i].hinge.SetParent(target, false);
                blades[i].hinge.localPosition = Vector3.zero;
                blades[i].hinge.rotation = Quaternion.LookRotation(radial, axis);
            }
            sourceTicks = armature.sourceTicks;
            lastSampleAngle = float.NaN;
        }
        private void Update() { if (ready && !failed) try { GameUpdate.Invoke(this, null); } catch (Exception ex) { Fail(ex); } }
        private void FixedUpdate() { if (ready && !failed) try { GameFixedUpdate.Invoke(this, null); } catch (Exception ex) { Fail(ex); } }
        private void LateUpdate() { SampleArmature(); }
        private void OnDestroy() { if (blades != null) foreach (SwashRotor blade in blades) if (blade) Owners.Remove(blade); }
        private void Fail(Exception ex) { if (!failed) Debug.LogError("RotorShaft2: " + (ex.InnerException ?? ex)); failed = true; }
    }
}
