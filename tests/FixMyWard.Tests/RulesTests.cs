using FixMyWard;
using Xunit;
public class RulesTests
{
    [Theory]
    [InlineData(Status.Submitted, Status.Acknowledged, true)]
    [InlineData(Status.Submitted, Status.Resolved, false)]
    [InlineData(Status.Resolved, Status.InProgress, true)]
    [InlineData(Status.Closed, Status.InProgress, false)]
    public void Transitions(Status a, Status b, bool ok) => Assert.Equal(ok, Rules.CanMove(a, b));

    [Fact] public void RejectsLocationOutsideSouthAfrica() => Assert.False(Rules.ValidLocation(51.5, -0.1));
    [Fact] public void NearbyPointsAreClose() => Assert.InRange(Rules.Metres(-26.2041, 28.0473, -26.2042, 28.0473), 10, 13);
    [Fact] public void RejectsNonImage() => Assert.Null(Rules.ImageExtension("hello"u8.ToArray()));
}
