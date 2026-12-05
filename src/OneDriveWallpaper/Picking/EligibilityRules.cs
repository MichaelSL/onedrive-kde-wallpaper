// SPDX-License-Identifier: GPL-2.0-or-later
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Index;

namespace OneDriveWallpaper.Picking;

public sealed record EligibilityRules(
    bool RequireCameraInfo,
    IReadOnlyList<string> ExcludedPathPatterns,
    int MinLongEdgePx,
    OrientationFilter Orientation)
{
    // Keyed by the pattern list instance, so `with` (which replaces the list) never reuses stale regexes
    // and record equality is unaffected by evaluation.
    private static readonly ConditionalWeakTable<IReadOnlyList<string>, Regex[]> Compiled = new();

    public static EligibilityRules From(AppConfig c) =>
        new(c.RequireCameraInfo, c.ExcludedPathPatterns ?? [], c.MinLongEdgePx, c.Orientation);

    public bool IsEligible(EligibleCandidate p)
    {
        if (RequireCameraInfo && !p.HasCamera) return false;

        var path = "/" + p.RelPath;
        foreach (var re in Patterns())
            if (re.IsMatch(path)) return false;

        if (p.Width is int w && p.Height is int h)
        {
            if (MinLongEdgePx > 0 && Math.Max(w, h) < MinLongEdgePx) return false;
            if (Orientation == OrientationFilter.Landscape && h > w) return false;
            if (Orientation == OrientationFilter.Portrait && w > h) return false;
        }
        return true;
    }

    private Regex[] Patterns() => ExcludedPathPatterns is null ? [] : Compiled.GetValue(ExcludedPathPatterns, Compile);

    private static Regex[] Compile(IReadOnlyList<string> globs) => globs
        .Where(g => !string.IsNullOrWhiteSpace(g))
        .Select(g => new Regex(
            "^" + Regex.Escape(g).Replace("\\*", ".*").Replace("\\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline))
        .ToArray();
}
