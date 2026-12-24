using System;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Assets.Scripts.Craft.Wings.Physics;

/// <summary>Host data for the original SP2 wing jobs. Arrays remain owned by the host.</summary>
public struct WingPhysicsFrame
{
    public NativeArray<WingInputData> WingData;
    public NativeArray<SliceData> Slices;
    public NativeArray<SliceAeroData> AeroData;
    public NativeArray<SlicePolar> Polars;
    public NativeArray<ControlSurfaceRuntimeWrapper> ControlSurfaces;
    public NativeArray<RigidTransform> BaseTransforms;
    public NativeArray<RigidTransform> InverseBaseTransforms;
    public NativeArray<RigidTransform> SurfaceTransforms;
    public NativeArray<float> Controls;
    public NativeArray<float3> WindVelocities;
    public NativeArray<ForceJacobian> SliceForces;
    public NativeArray<ForceJacobian> WingForce;
    public float DeltaTime;
    public bool WingFlipped;
    public float3 WingPosition;
    public float3x3 WingRotation;
    public float ForceScale;
    public float ViscousLiftDragMultiplier;
    public float LiftScale;
    public float ZeroLiftDragScale;
}

/// <summary>Schedules SP2's original jobs without the SP2 aircraft and scene managers.</summary>
public static class WingPhysicsPipeline
{
    public static JobHandle ScheduleWindSamplePoints(NativeArray<SliceData> slices,
        NativeArray<float3> queryPositions, JobHandle dependency = default)
    {
        if (!slices.IsCreated || slices.Length < 2 || !queryPositions.IsCreated || queryPositions.Length < 2)
            throw new ArgumentException("At least two slices and two wind sample positions are required.");
        var job = new ComputeWindSamplePointsJob { SliceData = slices, QueryPositions = queryPositions };
        return job.Schedule(dependency);
    }

    public static JobHandle Schedule(in WingPhysicsFrame frame, LiftingLineSolver solver, JobHandle dependency = default)
    {
        Validate(in frame);
        var polars = new GeneratePolarsJob {
            wingData = frame.WingData, sliceData = frame.Slices, sliceAero = frame.AeroData,
            slicePolars = frame.Polars, controlSurfaces = frame.ControlSurfaces,
            deltaTime = frame.DeltaTime, wingFlipped = frame.WingFlipped,
            baseTransforms = frame.BaseTransforms, inverseBaseTransforms = frame.InverseBaseTransforms,
            surfaceTransforms = frame.SurfaceTransforms, controls = frame.Controls, windVelocities = frame.WindVelocities
        };
        var evaluate = new EvaluateAndCollectJob {
            wingData = frame.WingData, sliceData = frame.Slices, sliceAero = frame.AeroData,
            slicePolars = frame.Polars, sliceOutputForces = frame.SliceForces, wingOutputForces = frame.WingForce,
            forceScale = frame.ForceScale, wingPosition = frame.WingPosition, wingRotation = frame.WingRotation,
            ViscousLiftDragMultiplier = frame.ViscousLiftDragMultiplier, LiftScale = frame.LiftScale,
            ZeroLiftDragScale = frame.ZeroLiftDragScale
        };
        dependency = polars.Schedule(dependency);
        if (solver != null)
            dependency = solver.Schedule(dependency, new WingPhysicsInputs(frame.Slices, frame.AeroData, frame.Polars, frame.WingData));
        return evaluate.Schedule(dependency);
    }

    private static void Validate(in WingPhysicsFrame frame)
    {
        if (!frame.WingData.IsCreated || frame.WingData.Length < 1 || !frame.Slices.IsCreated || frame.Slices.Length < 1 ||
            !frame.AeroData.IsCreated || frame.AeroData.Length < frame.Slices.Length ||
            !frame.Polars.IsCreated || frame.Polars.Length < frame.Slices.Length ||
            !frame.SliceForces.IsCreated || frame.SliceForces.Length < frame.Slices.Length ||
            !frame.WingForce.IsCreated || frame.WingForce.Length < 1 ||
            !frame.ControlSurfaces.IsCreated || !frame.BaseTransforms.IsCreated || !frame.InverseBaseTransforms.IsCreated ||
            !frame.SurfaceTransforms.IsCreated || !frame.Controls.IsCreated || !frame.WindVelocities.IsCreated || frame.WindVelocities.Length < 2)
            throw new ArgumentException("All wing arrays must be created and sized for the supplied slices and wind samples.");
    }
}
