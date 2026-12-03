using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Restocker.Market;

internal sealed class PricingDecisionLog(string path, Action<string> warn)
{
    // ImGui redraws the same preview every frame. Record each distinct preview when it changes.
    private readonly Dictionary<(string, uint, uint, bool, int), string> previews = new();
    private const long MaxBytes = 20L * 1024 * 1024;

    internal void Append(string intent, uint world, uint item, bool hq, int q, long current, long floor, RepriceDecision d,
        string? retainer = null, int? slot = null, string? outcome = null)
    {
        var key = (intent, world, item, hq, q);
        var data = new { version = 1, intent, world, retainer, slot, outcome, item, hq, Q = q, current, floor, p = d.LotPrice == 0 ? (long?)null : d.LotPrice,
            baitBoundary = d.BaitBoundary, d.H, d.HValid, d.H30, own = d.Own, rule = d.Rule ?? RepriceRules.ReasonCode(d.Reason),
            reason = RepriceRules.ReasonCode(d.Reason), target = d.NewPrice, apply = d.Apply, weak = d.Weak, supported = d.Supported,
            d.PurchaseGroups, d.KnownBuyers, d.OwnSalesRemoved, d.DemandSupported, offers = d.Offers, observation = d.Observation,
            matchedPrice = d.MatchedPrice, matchedBait = d.MatchedBait,
            velocity = d.Velocity, tolerance = d.Tolerance, aheadUnits = d.AheadUnits, aheadMinutes = d.AheadMinutes,
            trigger = d.Trigger, repeatSeller = d.RepeatSeller };
        var preview = intent == "stock_preview";
        var fingerprint = preview ? JsonSerializer.Serialize(data) : "";
        if (preview && previews.GetValueOrDefault(key) == fingerprint) return;
        try
        {
            // Each row carries the observed board, so keep one rotated generation instead of growing forever.
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxBytes) File.Move(path, path + ".old", overwrite: true);
            File.AppendAllText(path, JsonSerializer.Serialize(new { utc = DateTime.UtcNow, decision = data }) + Environment.NewLine);
            if (preview) previews[key] = fingerprint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn($"[Restocky] Could not write pricing decision: {ex.Message}");
        }
    }
}
