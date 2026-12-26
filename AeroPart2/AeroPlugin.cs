using BepInEx;
using HarmonyLib;
using NuclearOption.Jobs;
using UnityEngine;

namespace NuclearExplorer.Aero
{
    [BepInPlugin("com.nuclearexplorer.aero", "NuclearExplorer Aero", "1.0.0")]
    [BepInDependency("com.sinai.unityexplorer")]
    public sealed class AeroPlugin : BaseUnityPlugin
    {
        private void Awake()
        {
            var harmony = new Harmony("com.nuclearexplorer.aero");
            harmony.Patch(AccessTools.DeclaredMethod(typeof(AeroPart), "ApplyJobFields"),
                postfix: new HarmonyMethod(typeof(AeroPlugin), nameof(ShowAeroPartForce)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ControlSurface), "ApplyJobFields"),
                postfix: new HarmonyMethod(typeof(AeroPlugin), nameof(CaptureFlapDeflection)));
        }

        private static void CaptureFlapDeflection(ControlSurface __instance, ref PtrAllocation<ControlSurfaceFields> ___JobFields)
        {
            if (!___JobFields.IsCreated) return;
            AeroPart2 flap = __instance.GetComponent<AeroPart2>();
            if (!flap || !flap.StandardFlapWing) return;
            ref ControlSurfaceFields fields = ref ___JobFields.Ref();
            flap.CaptureFlapAngle(__instance, fields.currentPitch + fields.currentRoll + fields.currentYaw);
        }

        private static void ShowAeroPartForce(AeroPart __instance, ref PtrAllocation<AeroPartFields> ___JobFields)
        {
            if (!PlayerSettings.debugVis || __instance is AeroPart2 || !___JobFields.IsCreated || !__instance.rb) return;
            if (__instance.HasSimplePhysics() && __instance.IsDetached()) return;
            ref AeroPartFields fields = ref ___JobFields.Ref();
            if (fields.hasForce == JobForceType.NoForce) return;
            Vector3 point = __instance.HasSimplePhysics()
                ? __instance.LiftNormal.TransformPoint(__instance.CenterOfLift)
                : __instance.rb.worldCenterOfMass;
            AeroForceVisualization.Show(__instance, point, fields.force, false);
        }
    }
}
