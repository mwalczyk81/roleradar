namespace RoleRadar.Tests.Contract.Identity;

/// <summary>A test clock for the Identity contract hosts (the in-repo FakeClock pattern). Starts at the real time so the cookie and token
/// handlers, which read the system clock, stay consistent with it, and moves only when a test says so.</summary>
internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public static TestClock StartingNow() => new(DateTimeOffset.UtcNow);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
