namespace GeekApplication.Models.ContentCreator;

/// <summary>One of a person's own projects, as a list names it.</summary>
public sealed record GccOwnProjectDto(
    Guid Id,
    string Name,
    string? Topic,
    string Status,
    DateOnly StartDate,
    DateTime CreatedAtUtc);
