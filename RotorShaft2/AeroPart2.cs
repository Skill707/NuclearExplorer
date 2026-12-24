using System;
using System.Reflection;
using System.Collections.Generic;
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
        // A control surface points to the AeroPart2 whose polar it modifies.
        public AeroPart2 StandardFlapWing;
        private const float TestChordMetres = 1f;
        private string loadedNaca;
        private Naca4Profile profile;
        private bool errorReported;
        private readonly List<AeroPart2> standardFlaps = new List<AeroPart2>();
        private AeroPart2 registeredFlapWing;
        private ControlSurface flapController;
        private Transform flapVisual;
        private bool hasFlapAngle, flapGeometryReady;
        private float flapAngleDegrees, flapChordFraction, flapSpanCoverage;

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
            UpdateFlapRegistration();
            // A linked control surface changes its wing polar instead of producing a second force.
            if (StandardFlapWing) return;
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
                var slice = new SliceData
                {
                    chordLength = TestChordMetres,
                    spanWidth = area / TestChordMetres,
                    standardAirfoilParams = profile.StandardParameters
                };
                var aero = new SliceAeroData
                {
                    alpha = alpha,
                    effectiveAlpha = alpha,
                    freeStreamSpeed = speed,
                    freeStreamMach = mach,
                    reynoldsPerMeter = atmosphere.inverseKinematicViscosity * speed,
                    effectiveChordLength = TestChordMetres,
                    freeStreamDirection = new float3(localFlow.x, localFlow.y, localFlow.z)
                };
                foreach (AeroPart2 flap in standardFlaps)
                {
                    if (!flap || flap.IsDetached() || !flap.hasFlapAngle) continue;
                    flap.EnsureFlapGeometry(this);
                    float axisAlignment = Vector3.Dot(flap.flapVisual.right, lift.right);
                    if (Mathf.Abs(axisAlignment) < 0.1f)
                        throw new InvalidOperationException("The control surface hinge axis is not aligned with the wing span: " + flap.name);
                    // SP2 rotates its visual by -deflection around the span axis.
                    float deflection = -flap.flapAngleDegrees * Mathf.Deg2Rad * Mathf.Sign(axisAlignment);
                    StandardFlap.ApplyToPolar(deflection, flap.flapChordFraction, flap.flapSpanCoverage,
                        in slice, in aero, ref polar);
                }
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

        private void UpdateFlapRegistration()
        {
            if (registeredFlapWing == StandardFlapWing) return;
            if (registeredFlapWing) registeredFlapWing.standardFlaps.Remove(this);
            registeredFlapWing = null;
            hasFlapAngle = false;
            flapGeometryReady = false;
            if (!StandardFlapWing) return;
            if (StandardFlapWing == this)
            {
                ReportError(new InvalidOperationException("A control surface cannot reference itself as its wing."));
                return;
            }
            flapController = GetComponent<ControlSurface>();
            if (!flapController)
            {
                ReportError(new InvalidOperationException("A linked flap needs a ControlSurface component."));
                return;
            }
            registeredFlapWing = StandardFlapWing;
            if (!registeredFlapWing.standardFlaps.Contains(this)) registeredFlapWing.standardFlaps.Add(this);
        }

        internal void CaptureFlapAngle(ControlSurface surface, float degrees)
        {
            if (!StandardFlapWing || surface != flapController) return;
            flapAngleDegrees = degrees;
            hasFlapAngle = true;
        }

        private void EnsureFlapGeometry(AeroPart2 wing)
        {
            if (flapGeometryReady) return;
            if (!flapController) throw new InvalidOperationException("ControlSurface is missing from " + name);
            bool splitSurface = flapController.GetJobTransforms(out flapVisual, out _, out _);
            if (splitSurface) throw new InvalidOperationException("StandardFlap does not support split surfaces: " + name);
            if (!flapVisual || !wing.LiftNormal) throw new InvalidOperationException("Wing or flap transform is missing: " + name);
            if (!AeroFlapGeometry.TryMeasure(wing, this, flapVisual, out flapChordFraction, out flapSpanCoverage))
                throw new InvalidOperationException("Cannot determine wing and flap geometry for " + name);
            flapGeometryReady = true;
            Debug.Log("AeroPart2 StandardFlap '" + name + "' -> '" + wing.name +
                "': chord fraction=" + flapChordFraction.ToString("F3") + ", span coverage=" + flapSpanCoverage.ToString("F3"));
        }

        protected override void OnDestroy()
        {
            if (registeredFlapWing) registeredFlapWing.standardFlaps.Remove(this);
            base.OnDestroy();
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
