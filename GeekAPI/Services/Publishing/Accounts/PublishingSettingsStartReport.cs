namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// One line in GeekAPI's log at its start saying which of the connected-accounts settings are loaded: yes or no, and how many token keys,
/// never a value. Then a warning for each old setting name still set (<see cref="PublishingPlatformSettings.LegacyNames"/>), and for
/// GeekSocial's own name when it was read in their place or left unread (<see cref="PublishingPlatformSettings.GeekSocialFallbackNames"/>). Added on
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
            + "LinkedIn profile app set {LinkedInProfile}; YouTube app set {YouTube}; Threads app set {Threads}; Instagram direct app set {InstagramDirect}.",
            settings.Configured, settings.EncryptionKeys.Count > 0, settings.EncryptionKeys.Count, settings.StateKey is not null,
            settings.AppUrl is not null, settings.Meta.AppId is not null && settings.Meta.AppSecret is not null,
            settings.MetaLoginConfigId is not null, settings.LinkedInPages.Missing() is null, settings.LinkedInProfile.Missing() is null,
            settings.YouTube.Missing() is null, settings.Threads.Missing() is null, settings.InstagramDirect.Missing() is null);

        // The addresses are not secret, and each must equal, character for character, one registered with the platform's app.
        if (settings.Configured)
        {
            logger.LogInformation(
                "Connected accounts return to these addresses, registered with each platform's app by the first GeekSocial app: {Callbacks}.",
                string.Join("; ", PublishingPlatformSettings.CallbackOf.Select(pair => $"{pair.Key} {settings.RedirectFor(pair.Key).AbsoluteUri}")));
        }

        foreach (var legacy in settings.LegacyVariables)
        {
            // The new name's old name, for GeekSocial's name: it is read only when neither of those is set.
            var oldName = PublishingPlatformSettings.LegacyNames.GetValueOrDefault(legacy.NewName, legacy.NewName);
            switch (legacy.Use)
            {
                case LegacyUse.Read when legacy.GeekSocials:
                    logger.LogWarning(
                        "{GeekSocialName} was read because {NewName} is not set, nor its old name {OldName}. {GeekSocialName} is GeekSocial's own "
                        + "setting and GeekSocial still reads it, so leave it set. Geek-Social-v2's connect needs a configuration that issues the "
                        + "person's own user access token: if GeekSocial's does not, set {NewName} on GeekAPI.",
                        legacy.OldName, legacy.NewName, oldName, legacy.OldName, legacy.NewName);
                    break;
                case LegacyUse.NotUsable when legacy.GeekSocials:
                    logger.LogWarning(
                        "{GeekSocialName} is set and {NewName} is not, nor its old name {OldName}, but reading {GeekSocialName} would leave the "
                        + "connected accounts half set up, so it was not read for them. GeekSocial still reads it; nothing changes for GeekSocial.",
                        legacy.OldName, legacy.NewName, oldName, legacy.OldName);
                    break;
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
