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
/// SP2 BrakeFlap runtime. Each instance owns mutable brake state and one pipeline wrapper.
/// Complete all jobs and stop using the wrapper before disposal.
/// </summary>
[BurstCompile]
public sealed class BrakeFlap : IDisposable
{
    // The fields and update equations correspond to BrakeFlapScript.RuntimeData in SP2.
    private struct RuntimeData
    {
        public float BrakeDeflectionSpeed;
        public float CurrentBrakeDeflection;
        public float MaxBrakeDeflectionBottom;
        public float MaxBrakeDeflectionTop;
        public float MaxFlapDeflection;
        public float2 Range;
        public float2 StartPos;
    }

    private static readonly object FunctionLock = new object();
    private static ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate updateDelegate;
    private static FunctionPointer<ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate> updatePointer;
    private readonly List<IntPtr> allocations = new List<IntPtr>();
    private ControlSurfaceRuntimeUpdateFunction updateFunction;
    private bool wrapperCreated;
    private bool disposed;

    /// <param name="maxFlapDeflectionDegrees">Maximum normal surface deflection, in degrees.</param>
    /// <param name="maxBrakeTopDegrees">Maximum upper brake panel angle, in degrees.</param>
    /// <param name="maxBrakeBottomDegrees">Maximum lower brake panel angle, in degrees.</param>
    /// <param name="brakeDeflectionSpeed">Maximum change of normalized brake deployment per second.</param>
    /// <param name="spanRange">Surface span endpoints in SliceData.spanPosition coordinates.</param>
    /// <param name="startPos">Hinge coordinates at the span endpoints in SliceData.ZRange coordinates.</param>
    public unsafe BrakeFlap(float maxFlapDeflectionDegrees, float maxBrakeTopDegrees,
        float maxBrakeBottomDegrees, float brakeDeflectionSpeed, float2 spanRange, float2 startPos)
    {
        if (!math.isfinite(maxFlapDeflectionDegrees) || !math.isfinite(maxBrakeTopDegrees) ||
            !math.isfinite(maxBrakeBottomDegrees) || !math.isfinite(brakeDeflectionSpeed) ||
            !math.all(math.isfinite(spanRange)) || !math.all(math.isfinite(startPos)) ||
            spanRange.x == spanRange.y || brakeDeflectionSpeed < 0f ||
            maxBrakeTopDegrees < 0f || maxBrakeTopDegrees > 90f ||
            maxBrakeBottomDegrees < 0f || maxBrakeBottomDegrees > 90f ||
            maxBrakeTopDegrees + maxBrakeBottomDegrees == 0f)
            throw new ArgumentException("Brake flap geometry, angles or deployment speed are invalid; at least one brake angle must be positive.");

        FunctionPointer<ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate> pointer;
        lock (FunctionLock)
        {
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
            BrakeDeflectionSpeed = brakeDeflectionSpeed,
            CurrentBrakeDeflection = 0f,
            MaxBrakeDeflectionBottom = math.radians(maxBrakeBottomDegrees),
            MaxBrakeDeflectionTop = math.radians(maxBrakeTopDegrees),
            MaxFlapDeflection = math.radians(maxFlapDeflectionDegrees),
            Range = spanRange,
            StartPos = startPos
        }, allocations);
    }

    /// <summary>
    /// Connect two consecutive controls (flap, brake) and three consecutive transforms
    /// (main surface, upper panel, lower panel) to a contiguous range of slices.
    /// A separate BrakeFlap is required for each independently deployed surface.
    /// </summary>
    public ControlSurfaceRuntimeWrapper CreateWrapper(int sliceStart, int sliceCount, int controlStart,
        int transformStart, float firstSliceCoverage, float lastSliceCoverage)
    {
        if (disposed) throw new ObjectDisposedException(nameof(BrakeFlap));
        if (wrapperCreated) throw new InvalidOperationException("Each BrakeFlap instance owns one surface's deployment state.");
        if (sliceStart < 0 || sliceCount <= 0 || controlStart < 0 || transformStart < 0 ||
            !math.isfinite(firstSliceCoverage) || !math.isfinite(lastSliceCoverage) ||
            firstSliceCoverage < 0f || firstSliceCoverage > 1f || lastSliceCoverage < 0f || lastSliceCoverage > 1f)
            throw new ArgumentOutOfRangeException(nameof(sliceCount), "Indices and slice coverage are invalid.");
        var wrapper = ControlSurfaceRuntimeWrapper.Create(updateFunction, sliceStart, sliceCount, controlStart, 2,
            transformStart, 3, firstSliceCoverage, lastSliceCoverage);
        wrapperCreated = true;
        return wrapper;
    }

    [BurstCompile]
    [MonoPInvokeCallback(typeof(ControlSurfaceRuntimeUpdateFunction.RuntimeUpdateDelegate))]
    private static unsafe void UpdateRuntime(ref ControlSurfaceRuntimeArgs args, void* data)
    {
        // This must be a reference: SP2 retains CurrentBrakeDeflection between job executions.
        ref RuntimeData runtime = ref *(RuntimeData*)data;
        Update(ref args, ref runtime);
    }

    // Original BrakeFlapScript.RuntimeData.Update, preserving its aerodynamic equations.
    [BurstCompile]
    private static void Update(ref ControlSurfaceRuntimeArgs args, ref RuntimeData runtime)
    {
        float num = args.dt * runtime.BrakeDeflectionSpeed;
        runtime.CurrentBrakeDeflection = math.clamp(args.controls[1], runtime.CurrentBrakeDeflection - num, runtime.CurrentBrakeDeflection + num);
        float num2 = args.controls[0] * runtime.MaxFlapDeflection;
        float num3 = runtime.CurrentBrakeDeflection * runtime.MaxBrakeDeflectionTop;
        float num4 = runtime.CurrentBrakeDeflection * runtime.MaxBrakeDeflectionBottom;
        num2 += 0.6f * (num4 - num3);
        args.transforms[0] = RigidTransform.AxisAngle(math.right(), 0f - num2);
        args.transforms[1] = RigidTransform.AxisAngle(math.right(), num3);
        args.transforms[2] = RigidTransform.AxisAngle(math.right(), 0f - num4);
        ref readonly StandardPhysicsFunctions.FlapPhysics instance = ref StandardPhysicsFunctions.FlapPhysics.Instance;
        for (int i = 0; i < args.SliceCount; i++)
        {
            SliceData data = args.sliceData[i];
            SliceAeroData aero = args.sliceAero[i];
            SlicePolar value = args.slicePolar[i];
            float coverage = args.Coverage(i);
            float t = math.unlerp(runtime.Range.x, runtime.Range.y, data.spanPosition);
            float y = math.lerp(runtime.StartPos.x, runtime.StartPos.y, t) - data.ZRange.y;
            y = math.max(0f, y);
            float num5 = y / data.chordLength;
            instance.PlainFlapPhysics(num2, num5, coverage, in data, in aero, out float liftIncrement, out float clMaxIncrement);
            value.ApplyLiftIncrement(liftIncrement);
            value.ApplyCLMaxIncrement(clMaxIncrement);
            float liftLocation = StandardPhysicsFunctions.ComputePlainSplitFlapIncrementalLoadPressureLocation(num5);
            value.ApplyFlapMoment(liftIncrement, liftLocation);
            float num6 = math.sin(0.5f * (num4 + num3));
            float num7 = math.sin(0.5f * (runtime.MaxBrakeDeflectionTop + runtime.MaxBrakeDeflectionBottom));
            value.liftGradient *= 1f - 0.9f * math.saturate(num5 * 4f) * math.sqrt(math.saturate(num6 / num7));
            value.dragCurve.zeroLiftDrag += 1.4f * math.sqrt(num6 / num7) * y;
            args.slicePolar[i] = value;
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
