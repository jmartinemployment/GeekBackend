namespace GeekApplication.Models.Catering;

public static class CateringHaccpStages
{
    public const string KitchenHold = "kitchen_hold";
    public const string Dispatch = "dispatch";
    public const string Delivery = "delivery";

    public static bool IsKnown(string? stage) => stage is KitchenHold or Dispatch or Delivery;
}

public static class CateringHaccpRules
{
    public const decimal ColdMaxF = 41.0m;
    public const decimal HotMinF = 135.0m;

    /// <summary>
    /// Evaluates whether a temperature reading is inside safe food-holding thresholds.
    /// When explicit bounds are omitted, falls back to standard US Food Code danger-zone bounds (<= 41 F or >= 135 F).
    /// </summary>
    public static bool IsInSafeRange(decimal tempF, decimal? targetMinF, decimal? targetMaxF)
    {
        if (targetMinF is not null && tempF < targetMinF.Value) return false;
        if (targetMaxF is not null && tempF > targetMaxF.Value) return false;
        if (targetMinF is null && targetMaxF is null)
            return tempF <= ColdMaxF || tempF >= HotMinF;
        return true;
    }

    public static string? Validate(RecordHaccpLogCommand command, out bool isInRange)
    {
        isInRange = true;
        if (!CateringHaccpStages.IsKnown(command.Stage))
            return "Stage must be kitchen_hold, dispatch, or delivery.";
        if (string.IsNullOrWhiteSpace(command.ItemLabel) || command.ItemLabel.Trim().Length > 160)
            return "Item label is required (at most 160 characters).";
        if (command.TempF < -40m || command.TempF > 500m)
            return "Temperature must be between -40 F and 500 F.";
        if (command.TargetMinF is not null && command.TargetMaxF is not null && command.TargetMinF > command.TargetMaxF)
            return "Minimum target temperature cannot exceed maximum target temperature.";
        isInRange = IsInSafeRange(command.TempF, command.TargetMinF, command.TargetMaxF);
        if (!isInRange && string.IsNullOrWhiteSpace(command.CorrectiveAction))
            return "Temperature is in the danger zone. Enter the corrective action taken.";
        if (command.CorrectiveAction is { Length: > 500 })
            return "Corrective action is at most 500 characters.";
        return null;
    }
}

public sealed record CateringHaccpLog(
    Guid Id,
    Guid FulfillmentId,
    string Stage,
    string ItemLabel,
    decimal TempF,
    decimal? TargetMinF,
    decimal? TargetMaxF,
    bool IsInRange,
    string? CorrectiveAction,
    string? RecordedBy,
    DateTime RecordedAt);

public sealed record RecordHaccpLogCommand(
    string Stage,
    string ItemLabel,
    decimal TempF,
    decimal? TargetMinF = null,
    decimal? TargetMaxF = null,
    string? CorrectiveAction = null,
    string? RecordedBy = null,
    DateTime? RecordedAt = null);

public sealed record CateringReminderRules(
    bool Enabled,
    int HeadcountHoursBefore,
    int DepositDaysBefore,
    int EventEveHoursBefore,
    int PostEventHoursAfter,
    DateTime UpdatedAt)
{
    public static CateringReminderRules Default(DateTime now) =>
        new(false, 72, 7, 24, 24, now);
}

public sealed record SaveCateringReminderRulesCommand(
    bool Enabled,
    int HeadcountHoursBefore,
    int DepositDaysBefore,
    int EventEveHoursBefore,
    int PostEventHoursAfter)
{
    public string? Validate()
    {
        if (HeadcountHoursBefore is < 12 or > 336) return "Headcount reminder must be between 12 and 336 hours before the event.";
        if (DepositDaysBefore is < 1 or > 90) return "Deposit reminder must be between 1 and 90 days before the event.";
        if (EventEveHoursBefore is < 4 or > 168) return "Event-eve reminder must be between 4 and 168 hours before the event.";
        if (PostEventHoursAfter is < 4 or > 168) return "Post-event follow-up must be between 4 and 168 hours after the event.";
        return null;
    }
}
