using GeekApplication.Models.Catering;
using GeekRepository.Infrastructure.Catering;

namespace GeekBackend.Tests.Catering;

public sealed class HaccpAndRemindersTests
{
    [Theory]
    [InlineData(38.5, null, 41.0, true)]
    [InlineData(41.0, null, 41.0, true)]
    [InlineData(44.2, null, 41.0, false)]
    [InlineData(135.0, 135.0, null, true)]
    [InlineData(165.0, 135.0, null, true)]
    [InlineData(128.0, 135.0, null, false)]
    [InlineData(85.0, null, null, false)]
    [InlineData(40.0, null, null, true)]
    [InlineData(142.0, null, null, true)]
    public void HaccpRules_EvaluatesSafeAndDangerZoneTemperatures(decimal tempF, double? minF, double? maxF, bool expectedSafe)
    {
        var actual = CateringHaccpRules.IsInSafeRange(
            tempF,
            minF is null ? null : (decimal)minF.Value,
            maxF is null ? null : (decimal)maxF.Value);
        Assert.Equal(expectedSafe, actual);
    }

    [Fact]
    public void HaccpRules_RequiresCorrectiveActionWhenOutOfRange()
    {
        var bad = new RecordHaccpLogCommand(CateringHaccpStages.KitchenHold, "Roast Chicken", 122m, TargetMinF: 135m);
        var err = CateringHaccpRules.Validate(bad, out var inRange);
        Assert.False(inRange);
        Assert.NotNull(err);
        Assert.Contains("corrective action", err, StringComparison.OrdinalIgnoreCase);

        var fixedCmd = bad with { CorrectiveAction = "Reheated to 165F before dispatch" };
        var err2 = CateringHaccpRules.Validate(fixedCmd, out var inRange2);
        Assert.False(inRange2);
        Assert.Null(err2);
    }

    [Fact]
    public void ReminderRules_ValidatesBounds()
    {
        var ok = new SaveCateringReminderRulesCommand(true, 72, 7, 24, 24);
        Assert.Null(ok.Validate());

        var bad = new SaveCateringReminderRulesCommand(true, 2, 7, 24, 24);
        Assert.NotNull(bad.Validate());
    }

    [Fact]
    public void CateringReminders_ComputesFutureReminderTimestampsAndSkipsPastOnes()
    {
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var deliverBy = now.AddHours(48);
        var serveEnd = deliverBy.AddHours(2);

        var schedule = CateringReminders.ComputeSchedule(deliverBy, serveEnd, 72, 7, 24, 24, now);
        // Headcount (72h before) and Deposit (7d before) are in the past; EventEve (24h before) and PostEvent (24h after) are future.
        Assert.Equal(2, schedule.Count);
        Assert.Contains(schedule, s => s.Kind == CateringReminders.EventEveKind && s.RunAt == deliverBy.AddHours(-24));
        Assert.Contains(schedule, s => s.Kind == CateringReminders.PostEventKind && s.RunAt == serveEnd.AddHours(24));
    }
}
