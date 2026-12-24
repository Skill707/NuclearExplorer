namespace Assets.Scripts.Craft.Wings.Physics;

// SP2's flap spline tables are shared by all surfaces and must remain allocated for jobs.
internal static class FlapPhysicsInitialization
{
    private static readonly object Sync = new object();
    private static bool initialized;

    internal static void EnsureInitialized()
    {
        lock (Sync)
        {
            if (initialized) return;
            StandardPhysicsFunctions.FlapPhysics.EnsureInit();
            initialized = true;
        }
    }
}
