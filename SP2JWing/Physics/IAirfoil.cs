using Unity.Mathematics;

namespace Assets.Scripts.Craft.Wings.Airfoils;

/// <summary>The profile data used by the original aerodynamic parameter calculation.</summary>
public interface IAirfoil
{
    float LeadingEdgeRadius { get; }
    float2 SamplePoint(float x);
}
