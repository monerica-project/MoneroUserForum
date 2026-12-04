using MoneroUserForum.Web.Support;
using Xunit;

namespace MoneroUserForum.Tests;

public class DoublePostGuardTests
{
    [Fact]
    public void Same_post_twice_within_seconds_is_claimed_once()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var key = DoublePostGuard.Key(9101, "reply|77", "Hello there");
        Assert.True(DoublePostGuard.TryClaim(key, now));
        Assert.False(DoublePostGuard.TryClaim(key, now.AddSeconds(2)));
        Assert.False(DoublePostGuard.TryClaim(DoublePostGuard.Key(9101, "reply|77", "  Hello   there "), now.AddSeconds(3)));
    }

    [Fact]
    public void Different_text_place_or_member_is_not_a_duplicate()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(DoublePostGuard.TryClaim(DoublePostGuard.Key(9102, "reply|77", "One"), now));
        Assert.True(DoublePostGuard.TryClaim(DoublePostGuard.Key(9102, "reply|77", "Two"), now));
        Assert.True(DoublePostGuard.TryClaim(DoublePostGuard.Key(9102, "reply|78", "One"), now));
        Assert.True(DoublePostGuard.TryClaim(DoublePostGuard.Key(9103, "reply|77", "One"), now));
    }

    [Fact]
    public void Same_text_after_the_window_is_allowed()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var key = DoublePostGuard.Key(9104, "thread|hi", "Body");
        Assert.True(DoublePostGuard.TryClaim(key, now));
        Assert.True(DoublePostGuard.TryClaim(key, now + DoublePostGuard.Window));
    }
}
