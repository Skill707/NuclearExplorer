using System;
using AOT;
using Assets.Scripts.Craft.Wings.Physics;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Assets.Scripts.Craft.Wings.Airfoils;

/// <summary>A four-digit NACA profile using the SP2 geometry and aerodynamic tables.</summary>
[BurstCompile]
public sealed class Naca4Profile : IAirfoil
{
    private struct RuntimeData
    {
        internal float camberHeight;
        internal float camberPos;
    }

    // The same table and interpolation as NACAFoils.NACA4Digit in SP2.
    private static readonly float3[] DesignParameters = {
        new float3(0.9f, 2.81f, -0.118f), new float3(0.8f, 1.8f, -0.184f),
        new float3(0.76f, 0.74f, -0.157f), new float3(0.75f, 0f, -0.187f),
        new float3(0.76f, -0.74f, -0.222f), new float3(0.8f, -1.6f, -0.266f)
    };
    private static readonly object FunctionLock = new object();
    private static RuntimeAirfoil.EvaluateAirfoilDelegate evaluationDelegate;
    private static FunctionPointer<RuntimeAirfoil.EvaluateAirfoilDelegate> evaluationPointer;
    private readonly float camberHeight, camberPosition, thicknessScale;
    private readonly StandardPhysicsFunctions.StandardAirfoilParams standardParameters;

    public string Designation { get; }
    public StandardPhysicsFunctions.StandardAirfoilParams StandardParameters => standardParameters;
    public float LeadingEdgeRadius => 1.1019f * thicknessScale * thicknessScale;

    public Naca4Profile(string designation)
    {
        string code = (designation ?? string.Empty).Trim();
        if (code.StartsWith("NACA", StringComparison.OrdinalIgnoreCase)) code = code.Substring(4).Trim();
        if (code.Length != 4 || code[0] < '0' || code[0] > '9' || code[1] < '0' || code[1] > '9' ||
            code[2] < '0' || code[2] > '9' || code[3] < '0' || code[3] > '9')
            throw new ArgumentException("A four-digit NACA designation is required, for example NACA2412.", nameof(designation));
        int thickness = (code[2] - '0') * 10 + code[3] - '0';
        if (thickness == 0) throw new ArgumentException("NACA4Digit: Cannot have a wing with zero thickness", nameof(designation));
        Designation = "NACA" + code;
        camberHeight = (code[0] - '0') * 0.01f;
        camberPosition = (code[1] - '0') * 0.1f;
        thicknessScale = thickness * 0.01f;
        standardParameters = StandardPhysicsFunctions.ComputeStandardAirfoilParameters(this);
    }

    public float2 SamplePoint(float x)
    {
        float thickness = 0f;
        float camber;
        if (x != 1f)
        {
            thickness = FourDigitThickness(x, thicknessScale);
            camber = TwoDigitCamber(x, camberHeight, camberPosition);
        }
        else camber = TwoDigitCamber(1.0089f, camberHeight, camberPosition);
        return math.float2(camber + thickness, camber - thickness);
    }

    public float WarpDensity(float x) => x * x;

    /// <summary>Calculates the original SP2 polar without allocating a runtime function pointer.</summary>
    public SlicePolar EvaluatePolar(float chordReynolds, float freeStreamMach)
    {
        var data = new RuntimeData { camberHeight = camberHeight, camberPos = camberPosition };
        EvaluateCore(chordReynolds, freeStreamMach, in data, in standardParameters, out SlicePolar polar);
        return polar;
    }

    /// <summary>Create a Burst-callable profile for SliceData.airfoil. Dispose only after all jobs finish.</summary>
    public unsafe Naca4RuntimeProfile CreateRuntimeProfile()
    {
        FunctionPointer<RuntimeAirfoil.EvaluateAirfoilDelegate> pointer;
        lock (FunctionLock)
        {
            if (!evaluationPointer.IsCreated)
            {
                evaluationDelegate = EvaluateRuntime;
                evaluationPointer = BurstCompiler.CompileFunctionPointer<RuntimeAirfoil.EvaluateAirfoilDelegate>(evaluationDelegate);
            }
            pointer = evaluationPointer;
        }
        void* data = UnsafeUtility.Malloc(UnsafeUtility.SizeOf<RuntimeData>(), UnsafeUtility.AlignOf<RuntimeData>(), Allocator.Persistent);
        if (data == null) throw new OutOfMemoryException("Could not allocate NACA profile data.");
        *(RuntimeData*)data = new RuntimeData { camberHeight = camberHeight, camberPos = camberPosition };
        return new Naca4RuntimeProfile(new RuntimeAirfoil { data = data, function = pointer, standardAirfoilParams = standardParameters });
    }

    [BurstCompile]
    [MonoPInvokeCallback(typeof(RuntimeAirfoil.EvaluateAirfoilDelegate))]
    private static void EvaluateRuntime(float chordReynolds, float freeStreamMach, in RuntimeAirfoil airfoil,
        in StandardPhysicsFunctions.StandardAirfoilParams parameters, out SlicePolar polar)
    {
        RuntimeData data = airfoil.GetData<RuntimeData>();
        EvaluateCore(chordReynolds, freeStreamMach, in data, in parameters, out polar);
    }

    [BurstCompile]
    private static void EvaluateCore(float chordReynolds, float freeStreamMach, in RuntimeData data,
        in StandardPhysicsFunctions.StandardAirfoilParams standardAirfoilParams, out SlicePolar polar)
    {
        float num = StandardPhysicsFunctions.ComputeStandardLiftGradient(in standardAirfoilParams, chordReynolds);
        float x = math.clamp(data.camberPos - 2f, 0f, 5f);
        float3 float5 = math.lerp(DesignParameters[(int)math.floor(x)], DesignParameters[(int)math.ceil(x)], math.frac(x));
        float5 *= data.camberHeight * 1.6666666f;
        float5.y *= math.radians(1f);
        float alphaZero = StandardPhysicsFunctions.AlphaZeroFromDesignParams(num, float5.x, float5.y);
        float2 float6 = StandardPhysicsFunctions.ComputeStandardMinMaxLift(in standardAirfoilParams, chordReynolds);
        polar = new SlicePolar
        {
            liftGradient = num,
            alphaZero = alphaZero,
            stallPositive = { liftMax = float6.y, stallSmoothness = float6.y / num * 0.2f },
            stallNegative = { liftMax = 0f - float6.x, stallSmoothness = float6.y / num * 0.2f },
            stalledNormalForceMax = 1.5f,
            zeroLiftMoment = 0f,
            aerodynamicCentre = standardAirfoilParams.aerodynamicCentre,
            additionalMoment = 0f
        };
        polar.dragCurve = new DragCurve
        {
            criticalAlphaPositive = polar.stallPositive.CalculateCriticalAngle(alphaZero, num),
            criticalAlphaNegative = polar.stallNegative.CalculateCriticalAngle(alphaZero, num),
            zeroLiftDrag = StandardPhysicsFunctions.ComputeStandardZeroLiftDrag(chordReynolds, freeStreamMach, in standardAirfoilParams),
            viscousDragDueToLift = 0.02f
        };
    }

    private static float FourDigitThickness(float x, float tc)
        => tc * (1.4845f * math.sqrt(x) + x * (-0.63f + x * (-1.758f + x * (1.4215f + x * -0.5075f))));

    private static float TwoDigitCamber(float x, float height, float pos)
    {
        if (x < pos)
        {
            float num = x / pos;
            return height * num * (2f - num);
        }
        float num2 = 1f - pos;
        return height * (1f + 2f * pos * (x - 1f) - x * x) / (num2 * num2);
    }
}

/// <summary>Owns the unmanaged data referenced by a NACA runtime profile.</summary>
public sealed class Naca4RuntimeProfile : IDisposable
{
    private unsafe void* data;
    private RuntimeAirfoil value;

    internal unsafe Naca4RuntimeProfile(RuntimeAirfoil profile) { value = profile; data = profile.data; }

    public unsafe RuntimeAirfoil Value => data != null ? value : throw new ObjectDisposedException(nameof(Naca4RuntimeProfile));

    public void ConfigureSlice(ref SliceData slice)
    {
        RuntimeAirfoil profile = Value;
        slice.airfoil = new InterpolatedRuntimeAirfoil { airfoilA = profile, t = 0f };
        slice.standardAirfoilParams = profile.standardAirfoilParams;
    }

    public unsafe void Dispose()
    {
        if (data == null) return;
        UnsafeUtility.Free(data, Allocator.Persistent);
        data = null;
        value = default;
    }
}
