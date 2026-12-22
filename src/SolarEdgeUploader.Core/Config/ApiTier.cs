namespace SolarEdgeUploader.Core.Config;

/// <summary>SolarEdge ONE developer-platform tiers.</summary>
public enum ApiTier { Free, BusinessStarter, BusinessGrowth, BusinessPro, Custom }

/// <summary>Monthly credit allowance and calls-per-minute ceiling of a tier.</summary>
public sealed record TierLimits(int MonthlyCredits, int CallsPerMinute)
{
    /// <summary>
    /// Published limits as of December 2026 (api-docs.solaredge.com, "Tiers and Rate Limits").
    /// Override with Budget.MonthlyCredits / Budget.CallsPerMinute if SolarEdge changes them.
    /// </summary>
    public static TierLimits For(ApiTier tier) => tier switch
    {
        ApiTier.Free => new(2_000, 10),
        ApiTier.BusinessStarter => new(20_000, 25),
        ApiTier.BusinessGrowth => new(100_000, 50),
        ApiTier.BusinessPro => new(400_000, 100),
        _ => new(2_000, 10), // Custom: overridden by MonthlyCredits / CallsPerMinute (validated)
    };

    /// <summary>The tier named by SolarEdge's credit balance (for example <c>BUSINESS_STARTER</c>), or null if unknown.</summary>
    public static ApiTier? Parse(string? solarEdgeTier) => solarEdgeTier?.Trim().ToUpperInvariant() switch
    {
        "FREE" => ApiTier.Free,
        "BUSINESS_STARTER" => ApiTier.BusinessStarter,
        "BUSINESS_GROWTH" => ApiTier.BusinessGrowth,
        "BUSINESS_PRO" => ApiTier.BusinessPro,
        _ => null,
    };
}
