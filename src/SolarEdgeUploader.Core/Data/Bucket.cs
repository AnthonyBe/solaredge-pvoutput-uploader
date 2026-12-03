namespace SolarEdgeUploader.Core.Data;

/// <summary>
/// One SolarEdge 15-minute window, starting at <see cref="StartUtc"/>. Values are summed across the selected
/// inverters (energy, power) or averaged (voltage). Null = SolarEdge didn't report it.
/// </summary>
public sealed record Bucket
{
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(15);

    public required DateTimeOffset StartUtc { get; init; }
    public DateTimeOffset EndUtc => StartUtc + Length;

    /// <summary>Energy produced in the window (Wh).</summary>
    public double? EnergyWh { get; init; }

    /// <summary>Average AC output power over the window (W).</summary>
    public double? PowerW { get; init; }

    /// <summary>Average AC voltage over the window (V).</summary>
    public double? VoltageV { get; init; }

    /// <summary>Site consumption energy in the window (Wh), from the meters.</summary>
    public double? ConsumptionEnergyWh { get; init; }

    /// <summary>Average site consumption power (W), from the meters.</summary>
    public double? ConsumptionPowerW { get; init; }

    /// <summary>This bucket with any non-null value from <paramref name="newer"/> taking precedence.</summary>
    public Bucket MergeWith(Bucket newer) => this with
    {
        EnergyWh = newer.EnergyWh ?? EnergyWh,
        PowerW = newer.PowerW ?? PowerW,
        VoltageV = newer.VoltageV ?? VoltageV,
        ConsumptionEnergyWh = newer.ConsumptionEnergyWh ?? ConsumptionEnergyWh,
        ConsumptionPowerW = newer.ConsumptionPowerW ?? ConsumptionPowerW,
    };
}
