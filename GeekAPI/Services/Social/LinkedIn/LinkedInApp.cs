namespace GeekAPI.Services.Social.LinkedIn;

/// <summary>
/// One LinkedIn developer app's settings, read once from environment variables on GeekAPI. A value that is missing is a
/// failure the person sees (not_configured) on the first call that needs it, never a default, so GeekAPI still boots
/// without them. GeekSocial has two apps, because LinkedIn lets an app that has the Community Management product (the
/// company Pages, <see cref="LinkedInOptions"/>) have no other, so the profile (<see cref="LinkedInMemberOptions"/>) needs
/// its own.
/// </summary>
public abstract class LinkedInApp
{
    public string? ClientId { get; init; }

    /// <summary>Proves the app at LinkedIn's token endpoint. It travels in a form body only and is never logged.</summary>
    public string? ClientSecret { get; init; }

    /// <summary>The scopes a sign-in asks for, in the order LinkedIn is asked for them.</summary>
    public abstract IReadOnlyList<string> AskedScopes { get; }

    /// <summary>What the app is for, as a failure names it.</summary>
    protected abstract string Name { get; }

    protected abstract string IdVariable { get; }

    protected abstract string SecretVariable { get; }

    /// <summary>The names of the variables that are not set, or null when all are.</summary>
    public string? Missing()
    {
        var missing = new List<string>();
        if (ClientId is null) missing.Add(IdVariable);
        if (ClientSecret is null) missing.Add(SecretVariable);
        return missing.Count == 0 ? null : $"{Name} is not configured: {string.Join(", ", missing)} is not set.";
    }

    protected static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
