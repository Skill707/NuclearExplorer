using System;
using System.Collections.Generic;
using AOT;
using Assets.Scripts.Craft.Wings.Runtime;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Assets.Scripts.Craft.Wings.Physics;

/// <summary>
/// Owns the runtime data for SP2's standard hinged control surface.
/// Complete all jobs and stop using its wrappers before disposing it.
/// </summary>
[BurstCompile]
public sealed class StandardFlap : IDisposable
{
    // Corresponds to StandardFlapScript.RuntimeData in SP2.
    private struct RuntimeData
    {
        public float MaxDeflection;
        public float2 Range;
        public float2 StartPos;
    }

    private static readonly object FunctionLock = new object();
    private static ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate updateDelegate;
    private static FunctionPointer<ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate> updatePointer;
    private readonly List<IntPtr> allocations = new List<IntPtr>();
    private ControlSurfaceRuntimeUpdateFunction updateFunction;
    private bool disposed;

    /// <param name="maxDeflectionDegrees">Maximum deflection for input 1, in degrees.</param>
    /// <param name="spanRange">Surface span coordinates in the same wing space as SliceData.spanPosition.</param>
    /// <param name="startPos">Hinge coordinates at each end, in the same wing space as SliceData.ZRange.</param>
    public unsafe StandardFlap(float maxDeflectionDegrees, float2 spanRange, float2 startPos)
    {
        if (!math.isfinite(maxDeflectionDegrees) || !math.all(math.isfinite(spanRange)) ||
            !math.all(math.isfinite(startPos)) || spanRange.x == spanRange.y)
            throw new ArgumentException("Flap geometry must be finite and its span range must have nonzero length.");

        FunctionPointer<ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate> pointer;
        lock (FunctionLock)
        {
            // The original lookup splines use SharedStatic and must be initialized before a job runs.
            FlapPhysicsInitialization.EnsureInitialized();
            if (!updatePointer.IsCreated)
            {
                updateDelegate = UpdateRuntime;
                updatePointer = BurstCompiler.CompileFunctionPointer<ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate>(updateDelegate);
            }
            pointer = updatePointer;
        }

        updateFunction = ControlSurfaceRuntimeUpdateFunction.Create(pointer, new RuntimeData
        {
            MaxDeflection = math.radians(maxDeflectionDegrees),
            Range = spanRange,
            StartPos = startPos
        }, allocations);
    }

    /// <summary>
    /// Connect one input, one surface transform and a contiguous range of wing slices to the pipeline.
    /// The host owns and must size all frame arrays for these indices.
    /// </summary>
    public ControlSurfaceRuntimeWrapper CreateWrapper(int sliceStart, int sliceCount, int controlIndex,
        int transformIndex, float firstSliceCoverage, float lastSliceCoverage)
    {
        if (disposed) throw new ObjectDisposedException(nameof(StandardFlap));
        if (sliceStart < 0 || sliceCount <= 0 || controlIndex < 0 || transformIndex < 0 ||
            !math.isfinite(firstSliceCoverage) || !math.isfinite(lastSliceCoverage) ||
            firstSliceCoverage < 0f || firstSliceCoverage > 1f || lastSliceCoverage < 0f || lastSliceCoverage > 1f)
            throw new ArgumentOutOfRangeException(nameof(sliceCount), "Indices and slice coverage are invalid.");
        return ControlSurfaceRuntimeWrapper.Create(updateFunction, sliceStart, sliceCount, controlIndex, 1,
            transformIndex, 1, firstSliceCoverage, lastSliceCoverage);
    }

    /// <summary>Apply the original SP2 standard flap calculation to one existing wing polar.</summary>
    public static void ApplyToPolar(float deflectionRadians, float surfaceFraction, float coverage,
        in SliceData data, in SliceAeroData aero, ref SlicePolar polar)
    {
        FlapPhysicsInitialization.EnsureInitialized();
        ApplyToPolarCore(deflectionRadians, surfaceFraction, coverage, in data, in aero, ref polar);
    }

    [BurstCompile]
    private static void ApplyToPolarCore(float deflectionRadians, float surfaceFraction, float coverage,
        in SliceData data, in SliceAeroData aero, ref SlicePolar polar)
    {
        ref readonly StandardPhysicsFunctions.FlapPhysics flap = ref StandardPhysicsFunctions.FlapPhysics.Instance;
        flap.PlainFlapPhysics(deflectionRadians, surfaceFraction, coverage, in data, in aero, out float liftIncrement, out float clMaxIncrement);
        polar.ApplyLiftIncrement(liftIncrement);
        polar.ApplyCLMaxIncrement(clMaxIncrement);
        float liftLocation = StandardPhysicsFunctions.ComputePlainSplitFlapIncrementalLoadPressureLocation(surfaceFraction);
        polar.ApplyFlapMoment(liftIncrement, liftLocation);
    }

    [BurstCompile]
    [MonoPInvokeCallback(typeof(ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate))]
    private static unsafe void UpdateRuntime(ref ControlSurfaceRuntimeArgs args, void* data)
    {
        RuntimeData runtime = *(RuntimeData*)data;
        Update(ref args, in runtime);
    }

    // Original StandardFlapScript.RuntimeData.Update: one mesh transform and all covered slices.
    [BurstCompile]
    private static void Update(ref ControlSurfaceRuntimeArgs args, in RuntimeData runtime)
    {
        float deflection = args.controls[0] * runtime.MaxDeflection;
        args.transforms[0] = RigidTransform.AxisAngle(math.right(), -deflection);
        for (int i = 0; i < args.SliceCount; i++)
        {
            SliceData data = args.sliceData[i];
            SliceAeroData aero = args.sliceAero[i];
            SlicePolar polar = args.slicePolar[i];
            float coverage = args.Coverage(i);
            float t = math.unlerp(runtime.Range.x, runtime.Range.y, data.spanPosition);
            float surfaceFraction = (math.lerp(runtime.StartPos.x, runtime.StartPos.y, t) - data.ZRange.y) / data.chordLength;
            ApplyToPolarCore(deflection, surfaceFraction, coverage, in data, in aero, ref polar);
            args.slicePolar[i] = polar;
        }
    }

    public unsafe void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (IntPtr allocation in allocations)
            UnsafeUtility.Free((void*)allocation, Allocator.Persistent);
        allocations.Clear();
        updateFunction = default;
    }
}
