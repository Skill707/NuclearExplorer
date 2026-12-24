using System;
using Unity.Collections;

namespace Assets.Scripts.Craft.Wings.Physics;

/// <summary>Host-owned atmospheric samples for the original vortex calculation.</summary>
public readonly struct WingHumidityData
{
    public NativeArray<float> Altitude { get; }
    public NativeArray<float> Pressure { get; }
    public NativeArray<float> Temperature { get; }
    public NativeArray<float> DewPoint { get; }

    public WingHumidityData(NativeArray<float> altitude, NativeArray<float> pressure,
        NativeArray<float> temperature, NativeArray<float> dewPoint)
    {
        Altitude = altitude;
        Pressure = pressure;
        Temperature = temperature;
        DewPoint = dewPoint;
    }

    internal void Validate()
    {
        if (!Altitude.IsCreated || !Pressure.IsCreated || !Temperature.IsCreated || !DewPoint.IsCreated ||
            Altitude.Length == 0 || Pressure.Length != Altitude.Length || Temperature.Length != Altitude.Length || DewPoint.Length != Altitude.Length)
            throw new ArgumentException("Atmospheric sample arrays must be created, non-empty and have the same length.");
        for (int i = 1; i < Altitude.Length; i++)
            if (Altitude[i] <= Altitude[i - 1]) throw new ArgumentException("Atmospheric altitudes must be strictly increasing.");
    }
}
