#if MONO
using System.Runtime.InteropServices;

namespace UnityExplorer.Runtime
{
    /// <summary>Loads Blender's legacy IK solver as a native library, without starting Blender.</summary>
    internal static class BlenderNativeIK
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateSegmentDelegate(int flags);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeSegmentDelegate(IntPtr segment);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetParentDelegate(IntPtr segment, IntPtr parent);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetTransformDelegate(IntPtr segment, float[] start, float[] rest, float[] basis, float length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetLimitDelegate(IntPtr segment, int axis, float min, float max);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetStiffnessDelegate(IntPtr segment, int axis, float value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GetBasisChangeDelegate(IntPtr segment, [Out] float[] matrix);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateSolverDelegate(IntPtr root);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeSolverDelegate(IntPtr solver);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AddGoalDelegate(IntPtr solver, IntPtr tip, float[] goal, float weight);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AddOrientationDelegate(IntPtr solver, IntPtr tip, float[] goal, float weight);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetPoleDelegate(IntPtr solver, IntPtr tip, float[] goal, float[] pole, float angle, int getAngle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SolveDelegate(IntPtr solver, float tolerance, int iterations);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr module);

        private static IntPtr module;
        private static string extractedFile;
        private static CreateSegmentDelegate createSegment;
        private static FreeSegmentDelegate freeSegment;
        private static SetParentDelegate setParent;
        private static SetTransformDelegate setTransform;
        private static SetLimitDelegate setLimit;
        private static SetStiffnessDelegate setStiffness;
        private static GetBasisChangeDelegate getBasisChange;
        private static CreateSolverDelegate createSolver;
        private static FreeSolverDelegate freeSolver;
        private static AddGoalDelegate addGoal;
        private static AddOrientationDelegate addOrientation;
        private static SetPoleDelegate setPole;
        private static SolveDelegate solve;

        internal sealed class Segment
        {
            internal int Parent, Flags;
            internal float[] Start, Rest, Basis;
            internal float Length;
            internal float[] Stiffness, Min, Max;
            internal int LimitMask;
        }

        internal sealed class Goal
        {
            internal int Tip;
            internal float[] Position, Orientation, Pole;
            internal float Weight, OrientationWeight, PoleAngle;
        }

        internal static float[][] Solve(IList<Segment> segments, IList<Goal> goals, int iterations)
        {
            EnsureLoaded();
            if (segments == null || segments.Count == 0) throw new InvalidDataException("The IK chain is empty.");
            var native = new IntPtr[segments.Count];
            IntPtr solver = IntPtr.Zero;
            try
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    Segment item = segments[i];
                    if (item.Parent >= i || item.Parent < -1 || (i == 0 && item.Parent != -1))
                        throw new InvalidDataException("The IK segment hierarchy is invalid.");
                    native[i] = createSegment(item.Flags);
                    if (native[i] == IntPtr.Zero) throw new InvalidOperationException("Could not create an IK segment.");
                    setParent(native[i], item.Parent < 0 ? IntPtr.Zero : native[item.Parent]);
                    setTransform(native[i], item.Start, item.Rest, item.Basis, item.Length);
                    for (int axis = 0; axis < 3; axis++)
                    {
                        if ((item.LimitMask & (1 << axis)) != 0) setLimit(native[i], axis, item.Min[axis], item.Max[axis]);
                        setStiffness(native[i], axis, item.Stiffness[axis]);
                    }
                }
                solver = createSolver(native[0]);
                if (solver == IntPtr.Zero) throw new InvalidOperationException("Could not create the IK solver.");
                foreach (Goal goal in goals)
                {
                    if (goal.Tip < 0 || goal.Tip >= native.Length) throw new InvalidDataException("The IK goal is invalid.");
                    if (goal.Position != null && goal.Weight != 0f)
                    {
                        if (goal.Pole != null) setPole(solver, native[goal.Tip], goal.Position, goal.Pole, goal.PoleAngle, 0);
                        addGoal(solver, native[goal.Tip], goal.Position, goal.Weight);
                    }
                    if (goal.Orientation != null && goal.OrientationWeight != 0f)
                        addOrientation(solver, native[goal.Tip], goal.Orientation, goal.OrientationWeight);
                }
                solve(solver, 0f, Math.Max(1, iterations));
                var changes = new float[native.Length][];
                for (int i = 0; i < native.Length; i++)
                {
                    changes[i] = new float[9];
                    getBasisChange(native[i], changes[i]);
                }
                return changes;
            }
            finally
            {
                if (solver != IntPtr.Zero) freeSolver(solver);
                foreach (IntPtr segment in native) if (segment != IntPtr.Zero) freeSegment(segment);
            }
        }

        private static void EnsureLoaded()
        {
            if (module != IntPtr.Zero) return;
            if (IntPtr.Size != 8 || Environment.OSVersion.Platform != PlatformID.Win32NT)
                throw new PlatformNotSupportedException("The Blender IK library requires 64-bit Windows.");
            string path = Path.Combine(Path.GetTempPath(), "NuclearExplorerIK-" + Guid.NewGuid().ToString("N") + ".dll");
            try
            {
                using (Stream source = typeof(BlenderNativeIK).Assembly.GetManifestResourceStream("NuclearExplorer.BlenderIK.Win64")
                    ?? throw new InvalidOperationException("The Blender IK library is missing from the mod."))
                using (var output = new FileStream(path, FileMode.CreateNew))
                {
                    byte[] buffer = new byte[8192]; int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0) output.Write(buffer, 0, count);
                }
                module = LoadLibraryW(path);
                if (module == IntPtr.Zero) throw new InvalidOperationException("Could not load the Blender IK library (Windows error " + Marshal.GetLastWin32Error() + ").");
                extractedFile = path;
                createSegment = Bind<CreateSegmentDelegate>("IK_CreateSegment");
                freeSegment = Bind<FreeSegmentDelegate>("IK_FreeSegment");
                setParent = Bind<SetParentDelegate>("IK_SetParent");
                setTransform = Bind<SetTransformDelegate>("IK_SetTransform");
                setLimit = Bind<SetLimitDelegate>("IK_SetLimit");
                setStiffness = Bind<SetStiffnessDelegate>("IK_SetStiffness");
                getBasisChange = Bind<GetBasisChangeDelegate>("IK_GetBasisChange");
                createSolver = Bind<CreateSolverDelegate>("IK_CreateSolver");
                freeSolver = Bind<FreeSolverDelegate>("IK_FreeSolver");
                addGoal = Bind<AddGoalDelegate>("IK_SolverAddGoal");
                addOrientation = Bind<AddOrientationDelegate>("IK_SolverAddGoalOrientation");
                setPole = Bind<SetPoleDelegate>("IK_SolverSetPoleVectorConstraint");
                solve = Bind<SolveDelegate>("IK_Solve");
            }
            catch
            {
                if (module != IntPtr.Zero) { FreeLibrary(module); module = IntPtr.Zero; }
                if (File.Exists(path)) File.Delete(path);
                extractedFile = null;
                throw;
            }
        }

        private static T Bind<T>(string name) where T : class
        {
            IntPtr address = GetProcAddress(module, name);
            if (address == IntPtr.Zero) throw new MissingMethodException("Blender IK", name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
        }

        internal static void Shutdown()
        {
            if (module != IntPtr.Zero) { FreeLibrary(module); module = IntPtr.Zero; }
            if (extractedFile != null) try { File.Delete(extractedFile); } catch { }
            extractedFile = null;
        }
    }
}
#endif
