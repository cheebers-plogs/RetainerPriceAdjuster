using System;

namespace RetainerPriceAdjuster.Engine;

/// <summary>
/// The pure pricing decision. No UI, no game access - easy to reason about and test.
/// </summary>
public readonly record struct PriceDecision(bool Change, int? NewPrice, string? SkipReason);

public static class PriceRule
{
    public static PriceDecision Decide(int currentPrice, int lowestListingPrice, bool lowestIsOwnListing, Configuration cfg)
    {
        if (lowestListingPrice <= 0)
            return new(false, null, "no comparable listings found");

        if (lowestIsOwnListing)
            return new(false, null, "you are already the lowest seller");

        var target = lowestListingPrice - Math.Max(1, cfg.UndercutGil);

        if (target >= currentPrice)
            return new(false, null, $"already at or below the target price ({target:n0} gil)");

        if (target < cfg.MinPrice)
            return new(false, null, $"target {target:n0} gil is below the minimum price ({cfg.MinPrice:n0} gil)");

        if (target < currentPrice * (100 - cfg.MaxDropPercent) / 100)
            // NewPrice is set so the engine can offer approval instead of a plain skip.
            return new(false, target, $"would drop more than {cfg.MaxDropPercent}% in one step (lowest listing is {lowestListingPrice:n0} gil)");

        return new(true, target, null);
    }
}