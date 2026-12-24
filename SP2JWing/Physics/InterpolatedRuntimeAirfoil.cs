namespace Assets.Scripts.Craft.Wings.Physics;

public struct InterpolatedRuntimeAirfoil
{
	public RuntimeAirfoil airfoilA;

	public RuntimeAirfoil airfoilB;

	public float t;

	public void Evaluate(float chordReynolds, float freeStreamMach, in StandardPhysicsFunctions.StandardAirfoilParams standardParams, out SlicePolar polar)
	{
		airfoilA.function.Invoke(chordReynolds, freeStreamMach, in airfoilA, in standardParams, out polar);
		if (t > 0f)
		{
			airfoilB.function.Invoke(chordReynolds, freeStreamMach, in airfoilB, in standardParams, out var polar2);
			polar = SlicePolar.Lerp(polar, polar2, t);
		}
	}
}
