using Unity.Collections;

namespace Assets.Scripts.Craft.Wings.Physics;

/// <summary>Arrays supplied by the host in place of SP2's game-specific wing manager.</summary>
public readonly struct WingPhysicsInputs
{
    public NativeArray<SliceData> SliceData { get; }
    public NativeArray<SliceAeroData> SliceAeroData { get; }
    public NativeArray<SlicePolar> SlicePolars { get; }
    public NativeArray<WingInputData> WingInputData { get; }

    public WingPhysicsInputs(NativeArray<SliceData> slices, NativeArray<SliceAeroData> aero,
        NativeArray<SlicePolar> polars, NativeArray<WingInputData> wingInput)
    {
        SliceData = slices;
        SliceAeroData = aero;
        SlicePolars = polars;
        WingInputData = wingInput;
    }
}
