using GeekApplication.Models.Catering;
using GeekRepository.Infrastructure.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 1.3: a recorded proof sets Delivered; the next local day completes the job when nothing is owed.</summary>
public class CateringCompletionTests
{
    [Fact]
    public void Delivered_and_completed_are_known_and_only_the_system_sets_them()
    {
        Assert.True(CateringJobStatuses.IsKnown(CateringJobStatuses.Delivered));
        Assert.True(CateringJobStatuses.IsKnown(CateringJobStatuses.Completed));
        Assert.Equal([CateringJobStatuses.Delivered, CateringJobStatuses.Completed], CateringJobStatuses.SetBySystem);
        Assert.True(CateringJobStatuses.IsOperations(CateringJobStatuses.Delivered));
        Assert.False(CateringJobStatuses.IsOperations(CateringJobStatuses.Completed));
    }

    [Fact]
    public void A_job_delivered_at_8pm_in_miami_completes_at_local_midnight()
    {
        // 8:00 pm EST on Dec 18 is 01:00 UTC on Dec 19; the next local day starts at 05:00 UTC on Dec 19.
        var delivered = new DateTime(2026, 12, 19, 1, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 12, 19, 5, 0, 0, DateTimeKind.Utc), CateringJobCompletion.CompletesAt("America/New_York", delivered));
    }

    [Fact]
    public void A_location_without_a_time_zone_has_no_completion_time()
    {
        Assert.Null(CateringJobCompletion.CompletesAt(null, DateTime.UtcNow));
        Assert.Null(CateringJobCompletion.CompletesAt("Eastern Standard Time", DateTime.UtcNow));
    }

    [Theory]
    [InlineData("delivered", 0, 0, true)]
    [InlineData("delivered", 0, -100, true)]
    [InlineData("delivered", 0, 100, false)]
    [InlineData("delivered", -1, 0, false)]
    [InlineData("out_for_delivery", 0, 0, false)]
    [InlineData("cancelled", 0, 0, false)]
    public void The_next_local_day_completes_a_paid_delivered_job_and_leaves_an_unpaid_one(string status, int minutesAfter, int dueCents, bool completes)
    {
        var at = new DateTime(2026, 12, 19, 5, 0, 0, DateTimeKind.Utc);
        Assert.Equal(completes, CateringProduction.Completes(status, at.AddMinutes(minutesAfter), at, dueCents));
    }
}
