#if MONO
namespace UnityExplorer.Runtime
{
    /// <summary>Drives a Blender control bone from an existing game's rotor; never applies forces.</summary>
    public sealed class RotorArmatureController : MonoBehaviour
    {
        public Component rotorShaft;
        public BlenderRigLink armature;
        public string controlBoneName = "Control";

        // Directions in Blender bone-local axes. Scaling/sign can be adjusted per rig.
        public Vector3 pitchAxis = new Vector3(1f, 0f, 0f);
        public Vector3 rollAxis = new Vector3(0f, 0f, 1f);
        public Vector3 collectiveAxis = Vector3.zero;
        // Blender bone-local Y displacement at collective = 1, in Blender units.
        public float collectiveTravelDistance;

        private FieldInfo pitchField, rollField, collectiveField, cyclicTravelField, collectiveTravelField;
        private BlenderRigBone bone;
        private Quaternion neutralRotation, lastRotation = Quaternion.identity;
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
            if (!armature.SourceBones().TryGetValue(controlBoneName, out bone) || !bone)
                throw new InvalidOperationException("Armature bone not found: " + controlBoneName);
            neutralRotation = bone.inputRotation;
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
                if (!bone || bone.boneName != controlBoneName)
                {
                    if (!armature.SourceBones().TryGetValue(controlBoneName, out bone) || !bone)
                        throw new InvalidOperationException("Armature bone not found: " + controlBoneName);
                    neutralRotation = bone.inputRotation;
                    neutralPosition = bone.inputPosition;
                    lastOffset = Vector3.zero;
                    lastRotation = Quaternion.identity;
                }
                if (sourceTicks != armature.sourceTicks)
                {
                    neutralRotation = bone.inputRotation * Quaternion.Inverse(lastRotation);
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
            }
            catch (Exception ex)
            {
                failed = true;
                ExplorerCore.LogWarning("Rotor armature controller: " + (ex.InnerException?.Message ?? ex.Message));
            }
        }

        private void OnDisable() { initialized = false; failed = false; bone = null; }
    }
}
#endif
