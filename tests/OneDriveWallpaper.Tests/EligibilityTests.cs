// SPDX-License-Identifier: GPL-2.0-or-later
using OneDriveWallpaper.Config;
using OneDriveWallpaper.Index;
using OneDriveWallpaper.Picking;
using Xunit;

namespace OneDriveWallpaper.Tests;

public sealed class EligibilityTests
{
    private static EligibleCandidate C(string path = "2020/01/01/a.jpg", int? w = 4000, int? h = 3000, bool cam = true) =>
        new(1, "i", path, new DateOnly(2020, 1, 1), w, h, cam);

    private static EligibilityRules R(bool cam = false, string[]? patterns = null, int min = 0, OrientationFilter o = OrientationFilter.Any) =>
        new(cam, patterns ?? [], min, o);

    [Fact]
    public void No_camera_excluded_when_required()
    {
        Assert.False(R(cam: true).IsEligible(C(cam: false)));
        Assert.True(R(cam: true).IsEligible(C(cam: true)));
        Assert.True(R(cam: false).IsEligible(C(cam: false)));
    }

    [Fact]
    public void Path_patterns_case_insensitive_glob()
    {
        var r = R(patterns: ["*/Screenshots/*", "*/WhatsApp*/*"]);
        Assert.False(r.IsEligible(C("2020/01/01/Screenshots/x.png")));
        Assert.False(r.IsEligible(C("2020/01/01/screenshots/x.png")));
        Assert.False(r.IsEligible(C("Screenshots/x.png")));
        Assert.False(r.IsEligible(C("2020/WhatsApp Images/x.jpg")));
        Assert.True(r.IsEligible(C("2020/01/01/a.jpg")));
        Assert.True(R(patterns: ["a?c.jpg"]).IsEligible(C("x/abbc.jpg")));
        Assert.False(R(patterns: ["*/a?c.jpg"]).IsEligible(C("x/abc.jpg")));
        Assert.True(R(patterns: ["*/a.b"]).IsEligible(C("x/aXb")));
    }

    [Fact]
    public void Null_patterns_treated_as_empty()
    {
        var r = EligibilityRules.From(new AppConfig { ExcludedPathPatterns = null! });
        Assert.True(r.IsEligible(C()));
    }

    [Fact]
    public void Min_long_edge_uses_max_of_width_height()
    {
        var r = R(min: 1600);
        Assert.True(r.IsEligible(C(w: 1000, h: 1600)));
        Assert.True(r.IsEligible(C(w: 1600, h: 100)));
        Assert.False(r.IsEligible(C(w: 1599, h: 1599)));
        Assert.True(R(min: 0).IsEligible(C(w: 10, h: 10)));
        Assert.True(R(min: -5).IsEligible(C(w: 10, h: 10)));
    }

    [Fact]
    public void Unknown_dimensions_are_eligible()
    {
        var r = R(min: 1600, o: OrientationFilter.Portrait);
        Assert.True(r.IsEligible(C(w: null, h: null)));
        Assert.True(r.IsEligible(C(w: 4000, h: null)));
        Assert.True(r.IsEligible(C(w: null, h: 10)));
    }

    [Fact]
    public void Orientation_filter()
    {
        var land = C(w: 4000, h: 3000);
        var port = C(w: 3000, h: 4000);
        var sq = C(w: 3000, h: 3000);
        Assert.True(R(o: OrientationFilter.Any).IsEligible(port));
        Assert.True(R(o: OrientationFilter.Landscape).IsEligible(land));
        Assert.False(R(o: OrientationFilter.Landscape).IsEligible(port));
        Assert.True(R(o: OrientationFilter.Landscape).IsEligible(sq));
        Assert.True(R(o: OrientationFilter.Portrait).IsEligible(port));
        Assert.False(R(o: OrientationFilter.Portrait).IsEligible(land));
        Assert.True(R(o: OrientationFilter.Portrait).IsEligible(sq));
    }

    [Fact]
    public void With_new_patterns_uses_new_patterns()
    {
        var a = R(patterns: ["*/Screenshots/*"]);
        var p = C("2020/Screenshots/x.png");
        Assert.False(a.IsEligible(p));
        var b = a with { ExcludedPathPatterns = ["*/Other/*"] };
        Assert.True(b.IsEligible(p));
        Assert.False(b.IsEligible(C("2020/Other/x.png")));
    }

    [Fact]
    public void Equality_independent_of_evaluation()
    {
        string[] pats = ["*/Screenshots/*"];
        var a = R(patterns: pats);
        var b = R(patterns: pats);
        a.IsEligible(C());
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void Regex_metacharacters_in_patterns_are_literal()
    {
        var r = R(patterns: ["*/a(b)+[c].jpg"]);
        Assert.False(r.IsEligible(C("x/a(b)+[c].jpg")));
        Assert.True(r.IsEligible(C("x/abc.jpg")));
        Assert.True(r.IsEligible(C("x/abbc.jpg")));
    }
}
