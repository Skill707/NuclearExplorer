#if MONO
namespace UnityExplorer.Runtime
{
    /// <summary>Drives a Blender control bone from an existing game's rotor; never applies forces.</summary>
    public sealed class RotorArmatureController : MonoBehaviour
    {
        public Component rotorShaft;
        public BlenderRigLink armature;
        public string controlBoneName = "Control";
        public string rotorBoneName;
        public string rotatingSwashBoneName;

        // Directions in Blender bone-local axes. Scaling/sign can be adjusted per rig.
        public Vector3 pitchAxis = new Vector3(1f, 0f, 0f);
        public Vector3 rollAxis = new Vector3(0f, 0f, 1f);
        public Vector3 collectiveAxis = Vector3.zero;
        // Blender bone-local Y displacement at collective = 1, in Blender units.
        public float collectiveTravelDistance;

        private FieldInfo pitchField, rollField, collectiveField, cyclicTravelField, collectiveTravelField, hubRotatorField;
        private BlenderRigBone bone, rotorBone, rotatingSwashBone;
        private Quaternion neutralRotation, lastRotation = Quaternion.identity;
        private Quaternion neutralRotorRotation, neutralSwashRotation, lastSpin = Quaternion.identity;
        private Vector3 neutralPosition, lastOffset;
        private long sourceTicks;
        private bool initialized, failed;

        private void Initialize()
        {
            if (!rotorShaft || rotorShaft.GetType().Name != "RotorShaft" || !armature)
                throw new InvalidOperationException("A RotorShaft and an armature are required.");
            Type type = rotorShaft.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            pitchField = type.GetField("swashPlatePitch", flags) ?? throw new MissingFieldException(type.FullName, "swashPlatePitch");
            rollField = type.GetField("swashPlateRoll", flags) ?? throw new MissingFieldException(type.FullName, "swashPlateRoll");
            collectiveField = type.GetField("swashPlateCollective", flags) ?? throw new MissingFieldException(type.FullName, "swashPlateCollective");
            cyclicTravelField = type.GetField("cyclicTravel", flags) ?? throw new MissingFieldException(type.FullName, "cyclicTravel");
            collectiveTravelField = type.GetField("collectiveTravel", flags) ?? throw new MissingFieldException(type.FullName, "collectiveTravel");
            hubRotatorField = type.GetField("hubRotator", flags) ?? throw new MissingFieldException(type.FullName, "hubRotator");
            var bones = armature.SourceBones();
            if (!bones.TryGetValue(controlBoneName, out bone) || !bone)
                throw new InvalidOperationException("Armature bone not found: " + controlBoneName);
            if (string.IsNullOrEmpty(rotorBoneName) || !bones.TryGetValue(rotorBoneName, out rotorBone) || !rotorBone)
                throw new InvalidOperationException("Rotor bone not found: " + rotorBoneName);
            if (string.IsNullOrEmpty(rotatingSwashBoneName) || !bones.TryGetValue(rotatingSwashBoneName, out rotatingSwashBone) || !rotatingSwashBone)
                throw new InvalidOperationException("Rotating swashplate bone not found: " + rotatingSwashBoneName);
            if (rotorBone == rotatingSwashBone || rotorBone == bone || rotatingSwashBone == bone)
                throw new InvalidOperationException("Control, rotor and rotating swashplate must be different bones.");
            neutralRotation = bone.inputRotation;
            neutralRotorRotation = rotorBone.inputRotation;
            neutralSwashRotation = rotatingSwashBone.inputRotation;
            lastSpin = Quaternion.identity;
            neutralPosition = bone.inputPosition;
            lastOffset = Vector3.zero;
            lastRotation = Quaternion.identity;
            sourceTicks = armature.sourceTicks;
            initialized = true;
        }

        private void LateUpdate()
        {
            if (failed) return;
            try
            {
                if (!initialized) Initialize();
                if (!bone || bone.boneName != controlBoneName || !rotorBone || rotorBone.boneName != rotorBoneName ||
                    !rotatingSwashBone || rotatingSwashBone.boneName != rotatingSwashBoneName)
                {
                    initialized = false;
                    Initialize();
                }
                if (sourceTicks != armature.sourceTicks)
                {
                    neutralRotation = bone.inputRotation * Quaternion.Inverse(lastRotation);
                    neutralRotorRotation = rotorBone.inputRotation * Quaternion.Inverse(lastSpin);
                    neutralSwashRotation = rotatingSwashBone.inputRotation * Quaternion.Inverse(lastSpin);
                    neutralPosition = bone.inputPosition - lastOffset;
                    sourceTicks = armature.sourceTicks;
                }
                float cyclicTravel = (float)cyclicTravelField.GetValue(rotorShaft);
                float collectiveTravel = (float)collectiveTravelField.GetValue(rotorShaft);
                float collective = (float)collectiveField.GetValue(rotorShaft);
                Vector3 angles = pitchAxis * ((float)pitchField.GetValue(rotorShaft) * cyclicTravel)
                    + rollAxis * ((float)rollField.GetValue(rotorShaft) * cyclicTravel)
                    + collectiveAxis * (collective * collectiveTravel);
                // Blender XYZ Euler converted to Unity's left-handed coordinate system.
                lastRotation = Quaternion.AngleAxis(-angles.z, Vector3.up)
                    * Quaternion.AngleAxis(-angles.y, Vector3.forward) * Quaternion.AngleAxis(-angles.x, Vector3.right);
                // Coordinate conversion maps Blender local Y to Unity local Z.
                lastOffset = Vector3.forward * (collective * collectiveTravelDistance);
                armature.SetBoneInput(bone, neutralPosition + lastOffset, neutralRotation * lastRotation, bone.inputScale);
                Transform hubRotator = hubRotatorField.GetValue(rotorShaft) as Transform;
                if (!hubRotator) throw new InvalidOperationException("The game rotor hub is unavailable.");
                // Unity hub local Y and Blender bone local Y (Unity Z) represent the same shaft axis.
                lastSpin = Quaternion.AngleAxis(hubRotator.localEulerAngles.y, Vector3.forward);
                armature.SetBoneInput(rotorBone, rotorBone.inputPosition, neutralRotorRotation * lastSpin, rotorBone.inputScale);
                armature.SetBoneInput(rotatingSwashBone, rotatingSwashBone.inputPosition, neutralSwashRotation * lastSpin, rotatingSwashBone.inputScale);
            }
            catch (Exception ex)
            {
                failed = true;
                ExplorerCore.LogWarning("Rotor armature controller: " + (ex.InnerException?.Message ?? ex.Message));
            }
        }

        private void OnDisable() { initialized = false; failed = false; bone = null; rotorBone = null; rotatingSwashBone = null; }
    }
}
#endif
