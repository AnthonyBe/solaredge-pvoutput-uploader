using System.Text.Json.Serialization;

namespace SolarEdgeUploader.Core.SolarEdge;

/// <summary>
/// The developer account's credit balance for the current billing cycle, from <c>GET /accounts/credits</c> (API 2.3.0,
/// December 2026). The call costs no credits and still answers once the credits are used up. It's account-level, so it
/// includes calls made by any other app on the same developer account.
/// </summary>
public sealed record CreditBalance
{
    /// <summary>The plan, for example <c>BUSINESS_STARTER</c>.</summary>
    [JsonPropertyName("tier")] public string Tier { get; init; } = "";

    /// <summary>Credits for the cycle, including any granted by a mid-cycle upgrade. Null on per-device contracts.</summary>
    [JsonPropertyName("allocated")] public long? Allocated { get; init; }

    /// <summary>Credits used this cycle, including overage.</summary>
    [JsonPropertyName("consumed"), JsonRequired] public long Consumed { get; init; }

    /// <summary>Credits left before overage starts. Null on per-device contracts.</summary>
    [JsonPropertyName("remaining")] public long? Remaining { get; init; }

    /// <summary>Whether calls beyond the allocation are still served (and billed), up to <see cref="HardCap"/>.</summary>
    [JsonPropertyName("overageEnabled")] public bool OverageEnabled { get; init; }

    [JsonPropertyName("overage")] public long Overage { get; init; }

    /// <summary>The credit count at which calls are blocked. Null on per-device contracts.</summary>
    [JsonPropertyName("hardCap")] public long? HardCap { get; init; }

    [JsonPropertyName("cycleStart"), JsonRequired] public DateTimeOffset CycleStartUtc { get; init; }

    /// <summary>When credits renew.</summary>
    [JsonPropertyName("cycleEnd"), JsonRequired] public DateTimeOffset CycleEndUtc { get; init; }

    [JsonPropertyName("lastConsumptionDate")] public DateOnly? LastConsumptionDate { get; init; }

    /// <summary>The day the allocation runs out at this cycle's rate; after <see cref="CycleEndUtc"/> means it won't.</summary>
    [JsonPropertyName("projectedDepletionDate")] public DateOnly? ProjectedDepletionDate { get; init; }
}
