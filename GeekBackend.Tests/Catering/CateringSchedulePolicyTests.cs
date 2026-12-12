using GeekRepository.Infrastructure.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>P1.4: the scheduler sleeps until the earliest step, never on a fixed timer, and backs off a failing step.</summary>
public class CateringSchedulePolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void With_nothing_pending_it_sleeps_until_a_notification()
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, CateringSchedulePolicy.SleepUntil(null, Now));
    }

    [Fact]
    public void It_sleeps_exactly_until_the_earliest_step_and_not_at_all_when_one_is_due()
    {
        Assert.Equal(TimeSpan.FromMinutes(90), CateringSchedulePolicy.SleepUntil(Now.AddMinutes(90), Now));
        Assert.Equal(TimeSpan.Zero, CateringSchedulePolicy.SleepUntil(Now.AddSeconds(-1), Now));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 8)]
    [InlineData(20, 360)]
    public void A_failed_step_retries_after_doubling_minutes_at_most_six_hours(int attempts, double minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), CateringSchedulePolicy.RetryAfter(attempts));
}
