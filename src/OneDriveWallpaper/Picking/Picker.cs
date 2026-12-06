// SPDX-License-Identifier: GPL-2.0-or-later
using System.Globalization;
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Picking;

public sealed record PickResult(long PhotoId, bool IsOnThisDay);

public sealed class Picker(IndexStore store, IRandomSource rng)
{
    /// <summary>Picks a photo; records nothing (callers call RecordShown). Only side effect: may start a new bag epoch.</summary>
    public PickResult? Pick(EligibilityRules rules, double pOnThisDay, DateOnly today, DateTimeOffset now,
        DateTimeOffset startOfToday, IReadOnlySet<long> busy) =>
        Pick(store.GetCandidates().Where(rules.IsEligible).ToList(), pOnThisDay, today, now, startOfToday, busy);

    /// <summary>As above, from an already filtered list of eligible candidates (callers cache it).</summary>
    public PickResult? Pick(IReadOnlyList<EligibleCandidate> eligible, double pOnThisDay, DateOnly today, DateTimeOffset now,
        DateTimeOffset startOfToday, IReadOnlySet<long> busy)
    {
        if (eligible.Count == 0) return null;

        if (rng.NextDouble() < pOnThisDay)
        {
            var recent = new HashSet<long>(store.GetShownSince(now - TimeSpan.FromDays(30)));
            recent.UnionWith(store.GetShownSince(startOfToday));
            recent.UnionWith(busy);

            var prior = eligible.Where(p => p.TakenDate.Year < today.Year && !recent.Contains(p.PhotoId)).ToList();
            var pool = prior.Where(p => SameMonthDay(p.TakenDate, today)).ToList();
            if (pool.Count == 0)
            {
                var week = ISOWeek.GetWeekOfYear(today.ToDateTime(TimeOnly.MinValue));
                pool = prior.Where(p => ISOWeek.GetWeekOfYear(p.TakenDate.ToDateTime(TimeOnly.MinValue)) == week).ToList();
            }
            if (pool.Count > 0) return new PickResult(pool[rng.Next(pool.Count)].PhotoId, true);
        }

        var shown = store.GetShownInEpoch();
        var fresh = eligible.Where(p => !shown.Contains(p.PhotoId) && !busy.Contains(p.PhotoId)).ToList();
        if (fresh.Count <= 0.2 * eligible.Count)
        {
            store.IncrementEpoch();
            var today0 = store.GetShownSince(startOfToday);
            fresh = eligible.Where(p => !busy.Contains(p.PhotoId) && !today0.Contains(p.PhotoId)).ToList();
        }
        if (fresh.Count == 0)
        {
            fresh = eligible.Where(p => !busy.Contains(p.PhotoId)).ToList();
            if (fresh.Count == 0) return null;
        }
        return new PickResult(fresh[rng.Next(fresh.Count)].PhotoId, false);
    }

    private static bool SameMonthDay(DateOnly taken, DateOnly today) =>
        (taken.Month == today.Month && taken.Day == today.Day)
        || (taken is { Month: 2, Day: 29 } && today is { Month: 2, Day: 28 } && !DateTime.IsLeapYear(today.Year));
}
