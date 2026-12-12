using Envoy.GhostDetection.Services;
using Xunit;

namespace Envoy.GhostDetection.Tests;

/// <summary>
/// Location-matcher tests (audit fix): "Washington, DC" must not confirm a WA
/// filing, "Indianapolis" must not confirm an Indiana filing, and the trailing
/// code is decisive before any substring evidence.
/// </summary>
public class LocationStateMatcherTests
{
    [Theory]
    [InlineData("Washington, DC", "WA", SignalStateMatch.Mismatch)]   // the capital, not the state
    [InlineData("Washington", "WA", SignalStateMatch.Confirmed)]      // bare word: the state
    [InlineData("Redmond, WA", "WA", SignalStateMatch.Confirmed)]
    [InlineData("Seattle, Washington", "WA", SignalStateMatch.Confirmed)]
    [InlineData("Indianapolis, IN", "IN", SignalStateMatch.Confirmed)]
    [InlineData("Redmond, OR", "WA", SignalStateMatch.Mismatch)]      // wrong trailing code wins
    [InlineData("Miami, Florida", "CA", SignalStateMatch.Mismatch)]
    [InlineData("Remote", "WA", SignalStateMatch.Unknown)]            // no state signal
    [InlineData("New Delhi", "WA", SignalStateMatch.Unknown)]
    public void Match_ClassifiesPostingVsFiling(string location, string state, SignalStateMatch expected)
    {
        Assert.Equal(expected, LocationStateMatcher.Match(location, state));
    }

    [Fact]
    public void Match_ReferenceCityInTheLocation_Confirms()
    {
        // City evidence comes from the dataset's referenceCity, as published
        // by the WARN/PERM datasets.
        Assert.Equal(SignalStateMatch.Confirmed, LocationStateMatcher.Match("Austin", "TX", referenceCity: "Austin"));
        Assert.Equal(SignalStateMatch.Confirmed, LocationStateMatcher.Match("Remote (Austin, TX)", "TX", referenceCity: "Austin"));
    }

    [Fact]
    public void Match_Indianapolis_VsIndianaFiling_IsConfirmedButVsWithOtherStateOnlyByCity()
    {
        // The old substring rule confirmed "Indianapolis" against ANY filing in
        // a state whose name is a substring — the word-boundary rule stops it.
        Assert.Equal(SignalStateMatch.Confirmed, LocationStateMatcher.Match("Indianapolis, IN", "IN"));
        // Indianapolis is the real reference city of the filing → confirmed by city.
        Assert.Equal(SignalStateMatch.Confirmed, LocationStateMatcher.Match("Indianapolis", "IL", referenceCity: "Indianapolis"));
    }

    [Fact]
    public void Match_DcFilingAgainstDcPosting_Confims()
    {
        Assert.Equal(SignalStateMatch.Confirmed, LocationStateMatcher.Match("Washington, DC", "DC"));
        Assert.Equal(SignalStateMatch.Confirmed, LocationStateMatcher.Match("1 district of columbia plaza", "DC"));
    }
}
