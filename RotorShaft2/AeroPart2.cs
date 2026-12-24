using System;
using System.Reflection;
using Assets.Scripts.Craft.Wings.Airfoils;
using Assets.Scripts.Craft.Wings.Physics;
using Unity.Mathematics;
using UnityEngine;

namespace NuclearExplorer.Rotor
{
    /// <summary>An AeroPart whose optional aerodynamic forces are calculated by SP2JWing.</summary>
    public sealed class AeroPart2 : AeroPart
    {
        public string NACA = "0000";
        private const float TestChordMetres = 1f;
        private string loadedNaca;
        private Naca4Profile profile;
        private bool errorReported;

        private static readonly MethodInfo GameAeroInitialize = typeof(AeroPart).GetMethod(
            "AeroPart_OnInitialize", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeof(AeroPart).FullName, "AeroPart_OnInitialize");

        protected override void Awake()
        {
            base.Awake();
            // Base Awake subscribes this exact private handler, which registers the force job.
            // Remove only this part's handler; the rest of AeroPart initialization remains intact.
            var handler = (Action)Delegate.CreateDelegate(typeof(Action), this, GameAeroInitialize);
            parentUnit.onInitialize -= handler;
            enabled = true;
        }

        private void FixedUpdate()
        {
            string designation = (NACA ?? string.Empty).Trim();
            if (designation != loadedNaca)
            {
                loadedNaca = designation;
                profile = null;
                errorReported = false;
                if (designation != "0000")
                {
                    try { profile = new Naca4Profile(designation); }
                    catch (ArgumentException ex) { ReportError(ex); }
                }
            }
            if (profile == null || !(parentUnit is Aircraft aircraft) || parentUnit.remoteSim || !rb || !LiftNormal) return;

            try
            {
                float area = GetWingArea();
                if (!(area > 0f)) return;
                Transform lift = LiftNormal;
                Vector3 point = lift.TransformPoint(CenterOfLift);
                Vector3 velocity = rb.GetPointVelocity(point) - aircraft.GetWindVelocity();
                float speed = velocity.magnitude;
                if (speed < 0.01f) return;
                var atmosphere = Atmosphere.ISA(GetAltitude());
                float reynolds = atmosphere.Re(speed, TestChordMetres);
                float mach = speed / atmosphere.speedOfSound;
                if (!(reynolds > 0f) || float.IsInfinity(reynolds) || float.IsNaN(mach) || float.IsInfinity(mach))
                    throw new InvalidOperationException("Atmosphere produced invalid Reynolds or Mach values.");

                Vector3 localFlow = lift.InverseTransformDirection(-velocity / speed);
                float alpha = Mathf.Atan2(localFlow.y, -localFlow.z);
                SlicePolar polar = profile.EvaluatePolar(reynolds, mach);
                var wing = new WingInputData { atmosphere = atmosphere };
                var slice = new SliceData { spanWidth = area / TestChordMetres };
                var aero = new SliceAeroData
                {
                    alpha = alpha,
                    effectiveAlpha = alpha,
                    freeStreamSpeed = speed,
                    freeStreamMach = mach,
                    effectiveChordLength = TestChordMetres,
                    freeStreamDirection = new float3(localFlow.x, localFlow.y, localFlow.z)
                };
                RuntimeFunctions.EvaluatePolar(in wing, in slice, in polar, in aero, out ForceJacobian output);
                Vector3 force = lift.TransformDirection(new Vector3(output.force.x, output.force.y, output.force.z));
                Vector3 torque = lift.TransformDirection(new Vector3(output.torque.x, output.torque.y, output.torque.z));
                if (!IsFinite(force) || !IsFinite(torque)) throw new InvalidOperationException("SP2JWing produced a non-finite force or moment.");
                rb.AddForceAtPosition(force, point);
                rb.AddTorque(torque);
                AeroForceVisualization.Show(this, point, force, true);
            }
            catch (Exception ex) { ReportError(ex); }
        }

        private void ReportError(Exception error)
        {
            if (errorReported) return;
            errorReported = true;
            Debug.LogError("AeroPart2 '" + name + "' NACA '" + loadedNaca + "': " + error);
        }

        private static bool IsFinite(Vector3 value) =>
            !float.IsNaN(value.x) && !float.IsInfinity(value.x) &&
            !float.IsNaN(value.y) && !float.IsInfinity(value.y) &&
            !float.IsNaN(value.z) && !float.IsInfinity(value.z);
    }
}
