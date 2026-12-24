using System;
using NuclearOption.DebugScripts;
using UnityEngine;

namespace NuclearExplorer.Rotor
{
    /// <summary>Displays the actual force applied by an AeroPart using the game's debug arrows.</summary>
    public sealed class AeroForceVisualization : MonoBehaviour
    {
        private const float MetresPerNewton = 0.0005f; // The same scale used by SwashRotor debug forces.
        private static bool visualizationFailed;
        private Transform arrow;
        private float lastSampleTime;

        internal static void Show(AeroPart part, Vector3 point, Vector3 force, bool sp2)
        {
            if (!PlayerSettings.debugVis || !part || visualizationFailed) return;
            try
            {
                var visual = part.GetComponent<AeroForceVisualization>();
                if (!visual) visual = part.gameObject.AddComponent<AeroForceVisualization>();
                visual.Display(point, force, sp2);
            }
            catch (Exception ex)
            {
                visualizationFailed = true;
                Debug.LogError("AeroPart force visualization failed: " + ex);
            }
        }

        private void Display(Vector3 point, Vector3 force, bool sp2)
        {
            lastSampleTime = Time.time;
            float magnitude = force.magnitude;
            if (float.IsNaN(magnitude) || float.IsInfinity(magnitude) || magnitude < 0.001f)
            {
                if (arrow) arrow.gameObject.SetActive(false);
                return;
            }
            if (!GameAssets.i || !GameAssets.i.debugArrow) return;
            if (DebugVis.Create(ref arrow, GameAssets.i.debugArrow.transform))
            {
                var renderer = arrow.GetComponent<MeshRenderer>();
                if (renderer) renderer.material.SetColor("_EmissionColor", sp2 ? Color.cyan : Color.yellow);
            }
            arrow.gameObject.SetActive(true);
            arrow.position = point;
            arrow.rotation = Quaternion.LookRotation(force / magnitude);
            arrow.localScale = new Vector3(0.5f, 0.5f, magnitude * MetresPerNewton);
        }

        private void Update()
        {
            if (arrow && (!PlayerSettings.debugVis || Time.time - lastSampleTime > Time.fixedDeltaTime * 3f))
                arrow.gameObject.SetActive(false);
        }

        private void OnDestroy()
        {
            if (arrow) Destroy(arrow.gameObject);
        }
    }
}
