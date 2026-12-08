namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// One line in GeekAPI's log at its start saying which of the connected-accounts settings are loaded: yes or no, and how many token keys,
/// never a value. Then a warning for each old setting name still set (<see cref="PublishingPlatformSettings.LegacyNames"/>). Added on
/// 8 Dec 2026, when the Accounts page showed nothing connected and the log could not say what GeekAPI had loaded. The accounts themselves
/// are counted by GeekRepository at its own start (<c>ConnectedAccountsStartReport</c>), where they are kept.
/// </summary>
public sealed class PublishingSettingsStartReport(PublishingPlatformSettings settings, ILogger<PublishingSettingsStartReport> logger)
    : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Report(settings, logger);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static void Report(PublishingPlatformSettings settings, ILogger logger)
    {
        logger.LogInformation(
            "Connected accounts at GeekAPI's start: set up {Configured}; token keys loaded {KeysLoaded} ({KeyCount}); state key loaded {StateKeyLoaded}; "
            + "web app address set {AppUrlSet}; Meta app set {MetaApp}; Meta login configuration set {MetaLoginConfig}; LinkedIn Pages app set {LinkedInPages}; "
            + "LinkedIn profile app set {LinkedInProfile}; YouTube app set {YouTube}.",
            settings.Configured, settings.EncryptionKeys.Count > 0, settings.EncryptionKeys.Count, settings.StateKey is not null,
            settings.AppUrl is not null, settings.Meta.AppId is not null && settings.Meta.AppSecret is not null,
            settings.MetaLoginConfigId is not null, settings.LinkedInPages.Missing() is null, settings.LinkedInProfile.Missing() is null,
            settings.YouTube.Missing() is null);

        foreach (var legacy in settings.LegacyVariables)
        {
            switch (legacy.Use)
            {
                case LegacyUse.Read:
                    logger.LogWarning(
                        "{OldName} was read because {NewName} is not set. Rename it to {NewName} on GeekAPI; the old name is read only as a fallback.",
                        legacy.OldName, legacy.NewName, legacy.NewName);
                    break;
                case LegacyUse.SameAsNew:
                    logger.LogWarning(
                        "{OldName} is still set beside {NewName}, with the same value. It is not needed and can be removed from GeekAPI.",
                        legacy.OldName, legacy.NewName);
                    break;
                case LegacyUse.DiffersFromNew:
                    logger.LogWarning(
                        "{OldName} is set beside {NewName}, with a different value. {NewName} is used; for the token keys, the old setting's keys "
                        + "whose ids {NewName} lacks still open the tokens they sealed.",
                        legacy.OldName, legacy.NewName, legacy.NewName, legacy.NewName);
                    break;
                case LegacyUse.NotUsable:
                    logger.LogWarning(
                        "{OldName} is set and {NewName} is not, but reading {OldName} would leave the connected accounts half set up, so it was "
                        + "not read. Set {NewName} on GeekAPI.",
                        legacy.OldName, legacy.NewName, legacy.OldName, legacy.NewName);
                    break;
            }
        }
    }
}
