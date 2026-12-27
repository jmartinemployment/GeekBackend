using System.Buffers.Text;
using System.Text;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using Microsoft.Extensions.Logging;
using static GeekBackend.Tests.Repurposing.PlatformTestKit;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// What keeps a connected account's secrets: settings that refuse to start half set or unreadable; a token protector whose ciphertext
/// opens only for its own workspace and account, refuses an altered one, and names a key it does not hold; a connect state that only
/// GeekAPI can sign, that expires, that only its own workspace and platform can finish, and that never carries the PKCE verifier; and
/// a sealed choice of accounts that no other workspace can open.
/// </summary>
public sealed class RepurposingPlatformSecretsTests
{
    private static readonly Guid Workspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b1");
    private static readonly Guid OtherWorkspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b2");
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 20, 0, 0, TimeSpan.Zero);

    // ----- Settings -----

    [Fact]
    public void Nothing_set_is_a_GeekAPI_where_nothing_can_be_connected()
    {
        var settings = Unconfigured();

        Assert.False(settings.Configured);
        Assert.Empty(settings.EncryptionKeys);
        Assert.Null(settings.StateKey);
    }

    [Fact]
    public void Everything_set_is_read_with_each_platforms_callback_on_the_web_app()
    {
        var settings = Configured();

        Assert.True(settings.Configured);
        Assert.Equal("a", Assert.Single(settings.EncryptionKeys).Id);
        Assert.Equal($"{AppUrl}/connect/youtube/callback", settings.RedirectFor(SocialAccountPlatforms.YouTube).AbsoluteUri);
        Assert.Equal($"{AppUrl}/connect/linkedin/callback", settings.RedirectFor(SocialAccountPlatforms.LinkedInOrganization).AbsoluteUri);
        Assert.Null(settings.MetaMissing());
    }

    /// <summary>
    /// The redirect addresses the first GeekSocial app registered with each platform's app (its src/lib/social/connect.ts and
    /// GeekBackend/docs/GEEK-SOCIAL-API.md), which stay registered as they are: Geek-Social-v2 must send exactly these.
    /// </summary>
    [Theory]
    [InlineData(SocialAccountPlatforms.Facebook, "https://geek-social.geekatyourspot.com/connect/meta/callback")]
    [InlineData(SocialAccountPlatforms.Instagram, "https://geek-social.geekatyourspot.com/connect/meta/callback")]
    [InlineData(SocialAccountPlatforms.InstagramDirect, "https://geek-social.geekatyourspot.com/connect/instagram/callback")]
    [InlineData(SocialAccountPlatforms.Threads, "https://geek-social.geekatyourspot.com/connect/threads/callback")]
    [InlineData(SocialAccountPlatforms.LinkedInOrganization, "https://geek-social.geekatyourspot.com/connect/linkedin/callback")]
    [InlineData(SocialAccountPlatforms.LinkedInMember, "https://geek-social.geekatyourspot.com/connect/linkedin-profile/callback")]
    [InlineData(SocialAccountPlatforms.YouTube, "https://geek-social.geekatyourspot.com/connect/youtube/callback")]
    public void Each_platform_returns_to_the_address_the_first_GeekSocial_app_registered(string platform, string registered)
    {
        foreach (var appUrl in new[] { "https://geek-social.geekatyourspot.com", "https://geek-social.geekatyourspot.com/" })
        {
            var settings = PublishingPlatformSettings.From(Env([.. Everything(), (PublishingPlatformSettings.AppUrlVariable, appUrl)]));
            Assert.Equal(registered, settings.RedirectFor(platform).AbsoluteUri);
        }
    }

    [Fact]
    public void Every_platform_Geek_Social_v2_connects_has_a_callback_and_Facebook_and_Instagram_share_Metas()
    {
        Assert.Equal(SocialAccountPlatforms.All.Order(StringComparer.Ordinal), PublishingPlatformSettings.CallbackOf.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["instagram", "linkedin", "linkedin-profile", "meta", "threads", "youtube"], PublishingPlatformSettings.Callbacks.Order(StringComparer.Ordinal));
        Assert.Equal(
            [SocialAccountPlatforms.Facebook, SocialAccountPlatforms.Instagram],
            PublishingPlatformSettings.CallbackOf.Where(pair => pair.Value == "meta").Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Throws<InvalidOperationException>(() => Configured().RedirectFor("myspace"));
    }

    [Theory]
    [InlineData(PublishingPlatformSettings.EncryptionKeyVariable)]
    [InlineData(PublishingPlatformSettings.StateKeyVariable)]
    [InlineData(PublishingPlatformSettings.AppUrlVariable)]
    public void Half_set_stops_the_start_and_names_what_is_missing(string unset)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PublishingPlatformSettings.From(Env([.. Everything(), (unset, null)])));

        Assert.Contains(unset, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(KeyA), ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("http://geek-social-v2.site.test")]
    [InlineData("https://geek-social-v2.site.test/?x=1")]
    [InlineData("https://user:pass@geek-social-v2.site.test")]
    public void An_app_address_that_is_not_the_web_apps_https_address_stops_the_start(string url)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            PublishingPlatformSettings.From(Env([.. Everything(), (PublishingPlatformSettings.AppUrlVariable, url)])));
        Assert.Contains(PublishingPlatformSettings.AppUrlVariable, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Plain_http_is_allowed_only_to_a_loopback_address_while_developing()
    {
        var settings = PublishingPlatformSettings.From(Env([.. Everything(), (PublishingPlatformSettings.AppUrlVariable, "http://localhost:3008")]));

        Assert.Equal("http://localhost:3008/connect/meta/callback", settings.RedirectFor(SocialAccountPlatforms.Facebook).AbsoluteUri);
    }

    [Theory]
    [InlineData("no-colon-here")]
    [InlineData("a:not base64!")]
    [InlineData("a:AAAA")]
    [InlineData("bad id:AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=")]
    [InlineData("a:AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=,a:AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=")]
    public void An_encryption_key_that_cannot_be_read_stops_the_start_without_repeating_it(string keys)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Configured(keys));

        Assert.Contains(PublishingPlatformSettings.EncryptionKeyVariable, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("AQIDBAUG", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_state_key_shorter_than_32_bytes_stops_the_start()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PublishingPlatformSettings.From(
            Env([.. Everything(), (PublishingPlatformSettings.StateKeyVariable, Convert.ToBase64String(new byte[16]))])));

        Assert.Contains(PublishingPlatformSettings.StateKeyVariable, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MetaOptions.AppSecretVariable)]
    [InlineData(LinkedInOptions.ClientIdVariable)]
    [InlineData(LinkedInMemberOptions.ClientSecretVariable)]
    [InlineData(YouTubeOptions.ClientIdVariable)]
    public void A_platform_app_with_only_one_of_its_two_variables_stops_the_start(string unset)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => PublishingPlatformSettings.From(Env([.. Everything(), (unset, null)])));

        Assert.Contains(unset, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_platform_with_neither_variable_is_only_not_set_up_and_its_variables_are_named()
    {
        var settings = PublishingPlatformSettings.From(Env([.. Everything(), (YouTubeOptions.ClientIdVariable, null), (YouTubeOptions.ClientSecretVariable, null)]));

        Assert.True(settings.Configured);
        Assert.Contains(YouTubeOptions.ClientIdVariable, settings.YouTube.Missing(), StringComparison.Ordinal);
    }

    [Fact]
    public void Metas_own_configuration_unset_leaves_Meta_not_set_up_and_set_without_Metas_app_stops_the_start()
    {
        var withoutConfig = PublishingPlatformSettings.From(Env([.. Everything(), (PublishingPlatformSettings.MetaLoginConfigVariable, null)]));
        Assert.Contains(PublishingPlatformSettings.MetaLoginConfigVariable, withoutConfig.MetaMissing(), StringComparison.Ordinal);

        var ex = Assert.Throws<InvalidOperationException>(() => PublishingPlatformSettings.From(
            Env([.. Everything(), (MetaOptions.AppIdVariable, null), (MetaOptions.AppSecretVariable, null)])));
        Assert.Contains(PublishingPlatformSettings.MetaLoginConfigVariable, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GeekSocials_half_set_apps_do_not_stop_a_start_where_nothing_can_be_connected()
    {
        var settings = PublishingPlatformSettings.From(Env((LinkedInOptions.ClientIdVariable, LinkedInId)));

        Assert.False(settings.Configured);
    }

    // ----- The names before 3 Dec 2026 (REPURPOSING_*) -----

    [Fact]
    public void The_old_names_are_read_when_the_new_ones_are_not_set()
    {
        var settings = PublishingPlatformSettings.From(Env([
            .. Everything(),
            (PublishingPlatformSettings.EncryptionKeyVariable, null), ("REPURPOSING_ENCRYPTION_KEY", $"a:{Convert.ToBase64String(KeyA)}"),
            (PublishingPlatformSettings.StateKeyVariable, null), ("REPURPOSING_STATE_KEY", Convert.ToBase64String(StateKey)),
            (PublishingPlatformSettings.MetaLoginConfigVariable, null), ("REPURPOSING_META_LOGIN_CONFIG_ID", MetaConfig),
        ]));

        Assert.True(settings.Configured);
        Assert.Equal("a", Assert.Single(settings.EncryptionKeys).Id);
        Assert.Equal(StateKey, settings.StateKey);
        Assert.Null(settings.MetaMissing());
        Assert.All(settings.LegacyVariables, legacy => Assert.Equal(LegacyUse.Read, legacy.Use));
        Assert.Equal(3, settings.LegacyVariables.Count);
    }

    [Fact]
    public void The_new_names_win_and_the_old_keys_with_other_ids_still_open_what_they_sealed()
    {
        var before = new PublishingTokenProtector(Configured($"old:{Convert.ToBase64String(KeyB)}"));
        var oldSealed = before.Seal(new SocialToken("PRIVATE-OLD"), Owner).Value!;

        var settings = PublishingPlatformSettings.From(Env([
            .. Everything($"new:{Convert.ToBase64String(KeyA)}"), ("REPURPOSING_ENCRYPTION_KEY", $"old:{Convert.ToBase64String(KeyB)}"),
        ]));
        var after = new PublishingTokenProtector(settings);

        Assert.Equal("PRIVATE-OLD", after.Open(oldSealed, Owner, null).Value!.Reveal());
        Assert.StartsWith("new.", after.Seal(new SocialToken("PRIVATE-NEW"), Owner).Value!, StringComparison.Ordinal);
        Assert.Equal(new LegacyVariable("REPURPOSING_ENCRYPTION_KEY", PublishingPlatformSettings.EncryptionKeyVariable, LegacyUse.DiffersFromNew),
            Assert.Single(settings.LegacyVariables));
    }

    [Fact]
    public void An_old_name_that_would_leave_the_settings_half_set_is_not_read_and_does_not_stop_the_start()
    {
        // Only the old Meta configuration is left, and Meta's app is not set: without the fallback, Meta was only not set up.
        var settings = PublishingPlatformSettings.From(Env([
            .. Everything(),
            (PublishingPlatformSettings.MetaLoginConfigVariable, null), ("REPURPOSING_META_LOGIN_CONFIG_ID", MetaConfig),
            (MetaOptions.AppIdVariable, null), (MetaOptions.AppSecretVariable, null),
        ]));

        Assert.True(settings.Configured);
        Assert.NotNull(settings.MetaMissing());
        Assert.Equal(LegacyUse.NotUsable, Assert.Single(settings.LegacyVariables).Use);
    }

    [Fact]
    public void The_start_report_says_what_is_loaded_as_yes_or_no_and_never_a_value()
    {
        var settings = PublishingPlatformSettings.From(Env([
            .. Everything(), (LinkedInMemberOptions.ClientIdVariable, null), (LinkedInMemberOptions.ClientSecretVariable, null),
            ("REPURPOSING_STATE_KEY", Convert.ToBase64String(KeyB)),
        ]));
        var log = new LoggedLines<PublishingSettingsStartReport>();

        PublishingSettingsStartReport.Report(settings, log);

        var lines = log.Lines;
        Assert.Contains(lines, line => line.Level == LogLevel.Information
            && line.Text.Contains("token keys loaded True (1)", StringComparison.Ordinal)
            && line.Text.Contains("LinkedIn profile app set False", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Level == LogLevel.Warning && line.Text.Contains("REPURPOSING_STATE_KEY", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Level == LogLevel.Information
            && line.Text.Contains($"facebook {AppUrl}/connect/meta/callback", StringComparison.Ordinal)
            && line.Text.Contains($"instagram {AppUrl}/connect/meta/callback", StringComparison.Ordinal)
            && line.Text.Contains($"linkedin_member {AppUrl}/connect/linkedin-profile/callback", StringComparison.Ordinal));
        foreach (var secret in new[] { Convert.ToBase64String(KeyA), Convert.ToBase64String(KeyB), Convert.ToBase64String(StateKey), MetaSecret, LinkedInSecret, GoogleSecret, MetaConfig })
            Assert.DoesNotContain(lines, line => line.Text.Contains(secret, StringComparison.Ordinal));
    }

    // ----- GeekSocial's own Meta login configuration (GEEK_SOCIAL_META_LOGIN_CONFIG_ID), the last fallback, 8 Dec 2026 -----

    private const string GeekSocialMetaConfigVariable = "GEEK_SOCIAL_META_LOGIN_CONFIG_ID";
    private const string GeekSocialMetaConfig = "PRIVATE-GEEK-SOCIAL-CONFIG";

    [Fact]
    public void GeekSocials_Meta_login_configuration_is_read_when_neither_the_new_nor_the_old_name_is_set()
    {
        var settings = PublishingPlatformSettings.From(Env([
            .. Everything(), (PublishingPlatformSettings.MetaLoginConfigVariable, null), (GeekSocialMetaConfigVariable, GeekSocialMetaConfig),
        ]));

        Assert.True(settings.Configured);
        Assert.Equal(GeekSocialMetaConfig, settings.MetaLoginConfigId);
        Assert.Null(settings.MetaMissing());
        Assert.Equal(
            new LegacyVariable(GeekSocialMetaConfigVariable, PublishingPlatformSettings.MetaLoginConfigVariable, LegacyUse.Read, GeekSocials: true),
            Assert.Single(settings.LegacyVariables));
    }

    [Fact]
    public void The_new_name_wins_over_GeekSocials_and_GeekSocials_is_not_reported_as_left_over()
    {
        // GeekSocial still reads its own name, so beside the new name it is neither read nor reported.
        var settings = PublishingPlatformSettings.From(Env([.. Everything(), (GeekSocialMetaConfigVariable, GeekSocialMetaConfig)]));

        Assert.Equal(MetaConfig, settings.MetaLoginConfigId);
        Assert.Empty(settings.LegacyVariables);
    }

    [Fact]
    public void The_old_name_wins_over_GeekSocials()
    {
        var settings = PublishingPlatformSettings.From(Env([
            .. Everything(),
            (PublishingPlatformSettings.MetaLoginConfigVariable, null), ("REPURPOSING_META_LOGIN_CONFIG_ID", MetaConfig),
            (GeekSocialMetaConfigVariable, GeekSocialMetaConfig),
        ]));

        Assert.Equal(MetaConfig, settings.MetaLoginConfigId);
        Assert.Equal(
            new LegacyVariable("REPURPOSING_META_LOGIN_CONFIG_ID", PublishingPlatformSettings.MetaLoginConfigVariable, LegacyUse.Read),
            Assert.Single(settings.LegacyVariables));
    }

    [Fact]
    public void GeekSocials_name_does_not_stop_a_start_where_nothing_can_be_connected()
    {
        // GeekSocial's configuration is set on GeekAPI and Geek-Social-v2's three are not. Read, it would stop the start with
        // "PUBLISHING_META_LOGIN_CONFIG_ID is set while PUBLISHING_ENCRYPTION_KEY, PUBLISHING_STATE_KEY and GEEK_SOCIAL_V2_APP_URL are not".
        var settings = PublishingPlatformSettings.From(Env(
            (MetaOptions.AppIdVariable, MetaAppId), (MetaOptions.AppSecretVariable, MetaSecret), (GeekSocialMetaConfigVariable, GeekSocialMetaConfig)));

        Assert.False(settings.Configured);
        Assert.Null(settings.MetaLoginConfigId);
        Assert.Equal(
            new LegacyVariable(GeekSocialMetaConfigVariable, PublishingPlatformSettings.MetaLoginConfigVariable, LegacyUse.NotUsable, GeekSocials: true),
            Assert.Single(settings.LegacyVariables));
    }

    [Fact]
    public void GeekSocials_name_without_Metas_app_is_not_read_and_the_old_names_that_start_today_still_are()
    {
        // Read, it would stop the start ("set while Meta's app is not"); the old token-key and state names still serve as they do today.
        var settings = PublishingPlatformSettings.From(Env([
            .. Everything(),
            (PublishingPlatformSettings.EncryptionKeyVariable, null), ("REPURPOSING_ENCRYPTION_KEY", $"a:{Convert.ToBase64String(KeyA)}"),
            (PublishingPlatformSettings.StateKeyVariable, null), ("REPURPOSING_STATE_KEY", Convert.ToBase64String(StateKey)),
            (PublishingPlatformSettings.MetaLoginConfigVariable, null), (GeekSocialMetaConfigVariable, GeekSocialMetaConfig),
            (MetaOptions.AppIdVariable, null), (MetaOptions.AppSecretVariable, null),
        ]));

        Assert.True(settings.Configured);
        Assert.Equal("a", Assert.Single(settings.EncryptionKeys).Id);
        Assert.Equal(StateKey, settings.StateKey);
        Assert.Null(settings.MetaLoginConfigId);
        Assert.NotNull(settings.MetaMissing());
        Assert.Equal(
            new[]
            {
                new LegacyVariable("REPURPOSING_ENCRYPTION_KEY", PublishingPlatformSettings.EncryptionKeyVariable, LegacyUse.Read),
                new LegacyVariable("REPURPOSING_STATE_KEY", PublishingPlatformSettings.StateKeyVariable, LegacyUse.Read),
                new LegacyVariable(GeekSocialMetaConfigVariable, PublishingPlatformSettings.MetaLoginConfigVariable, LegacyUse.NotUsable, GeekSocials: true),
            },
            settings.LegacyVariables);
    }

    [Fact]
    public void The_start_report_says_Meta_is_set_from_GeekSocials_name_names_the_variables_and_never_logs_a_value()
    {
        var read = PublishingPlatformSettings.From(Env([
            .. Everything(), (PublishingPlatformSettings.MetaLoginConfigVariable, null), (GeekSocialMetaConfigVariable, GeekSocialMetaConfig),
        ]));
        var unread = PublishingPlatformSettings.From(Env((GeekSocialMetaConfigVariable, GeekSocialMetaConfig)));
        var readLog = new LoggedLines<PublishingSettingsStartReport>();
        var unreadLog = new LoggedLines<PublishingSettingsStartReport>();

        PublishingSettingsStartReport.Report(read, readLog);
        PublishingSettingsStartReport.Report(unread, unreadLog);

        Assert.Contains(readLog.Lines, line => line.Level == LogLevel.Information
            && line.Text.Contains("Meta login configuration set True", StringComparison.Ordinal));
        Assert.Contains(readLog.Lines, line => line.Level == LogLevel.Warning && line.Text.StartsWith(
            $"{GeekSocialMetaConfigVariable} was read because {PublishingPlatformSettings.MetaLoginConfigVariable} is not set, "
            + "nor its old name REPURPOSING_META_LOGIN_CONFIG_ID.", StringComparison.Ordinal));
        Assert.Contains(unreadLog.Lines, line => line.Level == LogLevel.Information
            && line.Text.Contains("Meta login configuration set False", StringComparison.Ordinal));
        Assert.Contains(unreadLog.Lines, line => line.Level == LogLevel.Warning && line.Text.StartsWith(
            $"{GeekSocialMetaConfigVariable} is set and {PublishingPlatformSettings.MetaLoginConfigVariable} is not", StringComparison.Ordinal));

        // GeekSocial still reads its name: no line tells anyone to remove or rename it.
        var lines = readLog.Lines.Concat(unreadLog.Lines).ToList();
        Assert.DoesNotContain(lines, line => line.Text.Contains("can be removed", StringComparison.Ordinal) || line.Text.Contains("Rename", StringComparison.Ordinal));
        foreach (var secret in new[] { GeekSocialMetaConfig, MetaConfig, MetaSecret, Convert.ToBase64String(KeyA), Convert.ToBase64String(StateKey), LinkedInSecret, GoogleSecret })
            Assert.DoesNotContain(lines, line => line.Text.Contains(secret, StringComparison.Ordinal));
    }

    // ----- The token protector -----

    private static readonly TokenOwner Owner = new(Workspace, SocialAccountPlatforms.YouTube, "UC111");

    [Fact]
    public void A_token_round_trips_with_its_expiry_and_its_ciphertext_names_its_key_and_holds_no_token()
    {
        var protector = new PublishingTokenProtector(Configured());
        var expires = Now.AddHours(1);

        var sealedText = protector.Seal(new SocialToken("PRIVATE-ACCESS"), Owner);
        Assert.True(sealedText.IsSuccess, sealedText.Error);
        Assert.StartsWith("a.", sealedText.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", sealedText.Value, StringComparison.Ordinal);

        var opened = protector.Open(sealedText.Value, Owner, expires);
        Assert.True(opened.IsSuccess, opened.Error);
        Assert.Equal("PRIVATE-ACCESS", opened.Value!.Reveal());
        Assert.Equal(expires.UtcDateTime, opened.Value.ExpiresAt);

        Assert.NotEqual(sealedText.Value, protector.Seal(new SocialToken("PRIVATE-ACCESS"), Owner).Value);
    }

    [Theory]
    [InlineData("bbbbbbbb-0000-0000-0000-0000000000b2", "youtube", "UC111")]
    [InlineData("bbbbbbbb-0000-0000-0000-0000000000b1", "youtube", "UC222")]
    [InlineData("bbbbbbbb-0000-0000-0000-0000000000b1", "linkedin_member", "UC111")]
    public void A_token_moved_to_another_workspace_or_account_does_not_open(string workspace, string platform, string accountId)
    {
        var protector = new PublishingTokenProtector(Configured());
        var sealedText = protector.Seal(new SocialToken("PRIVATE-ACCESS"), Owner).Value!;

        var opened = protector.Open(sealedText, new TokenOwner(Guid.Parse(workspace), platform, accountId), null);

        Assert.False(opened.IsSuccess);
        Assert.Equal(SocialFailureCodes.EncryptionUnavailable, opened.ErrorCode);
        Assert.Contains("another", opened.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", opened.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void An_altered_ciphertext_does_not_open()
    {
        var protector = new PublishingTokenProtector(Configured());
        var sealedText = protector.Seal(new SocialToken("PRIVATE-ACCESS"), Owner).Value!;
        var bytes = Base64Url.DecodeFromChars(sealedText.AsSpan(2));
        bytes[^1] ^= 0x01;

        var opened = protector.Open($"a.{Base64Url.EncodeToString(bytes)}", Owner, null);

        Assert.Equal(SocialFailureCodes.EncryptionUnavailable, opened.ErrorCode);
        Assert.Contains("altered", opened.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-dot")]
    [InlineData("a.not*base64url")]
    [InlineData("a.AAAA")]
    public void Text_that_is_not_a_sealed_token_does_not_open(string text)
    {
        var opened = new PublishingTokenProtector(Configured()).Open(text, Owner, null);

        Assert.Equal(SocialFailureCodes.EncryptionUnavailable, opened.ErrorCode);
    }

    [Fact]
    public void A_key_id_the_settings_do_not_hold_fails_naming_the_key_and_what_to_do()
    {
        var sealedText = new PublishingTokenProtector(Configured($"old:{Convert.ToBase64String(KeyB)}")).Seal(new SocialToken("PRIVATE-ACCESS"), Owner).Value!;

        var opened = new PublishingTokenProtector(Configured()).Open(sealedText, Owner, null);

        Assert.Equal(SocialFailureCodes.EncryptionUnavailable, opened.ErrorCode);
        Assert.Contains("key old", opened.Error, StringComparison.Ordinal);
        Assert.Contains(PublishingPlatformSettings.EncryptionKeyVariable, opened.Error, StringComparison.Ordinal);
        Assert.Contains("connect the account again", opened.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_rotated_key_seals_new_tokens_while_the_old_one_still_opens_what_it_sealed()
    {
        var before = new PublishingTokenProtector(Configured($"old:{Convert.ToBase64String(KeyB)}"));
        var oldSealed = before.Seal(new SocialToken("PRIVATE-OLD"), Owner).Value!;

        var after = new PublishingTokenProtector(Configured($"new:{Convert.ToBase64String(KeyA)},old:{Convert.ToBase64String(KeyB)}"));

        Assert.Equal("PRIVATE-OLD", after.Open(oldSealed, Owner, null).Value!.Reveal());
        var newSealed = after.Seal(new SocialToken("PRIVATE-NEW"), Owner).Value!;
        Assert.StartsWith("new.", newSealed, StringComparison.Ordinal);
        Assert.Equal("PRIVATE-NEW", after.Open(newSealed, Owner, null).Value!.Reveal());
    }

    [Fact]
    public void Without_keys_nothing_is_sealed_or_opened_and_the_settings_are_named()
    {
        var protector = new PublishingTokenProtector(Unconfigured());

        Assert.Equal(StoreFailureCodes.NotConfigured, protector.Seal(new SocialToken("PRIVATE"), Owner).ErrorCode);
        Assert.Equal(StoreFailureCodes.NotConfigured, protector.Open("a.AAAA", Owner, null).ErrorCode);
    }

    // ----- The connect state -----

    private static ConnectStateSigner Signer(Clock clock, PublishingPlatformSettings? settings = null) => new(settings ?? Configured(), clock);

    [Fact]
    public void A_state_opens_for_its_own_workspace_and_platform_and_gives_the_verifier_whose_challenge_was_sent()
    {
        var clock = new Clock(Now);
        var issued = Signer(clock).Issue(Workspace, SocialAccountPlatforms.YouTube, pkce: true).Value!;

        var verifier = Signer(clock).Open(issued.State, Workspace, SocialAccountPlatforms.YouTube, pkce: true);

        Assert.True(verifier.IsSuccess, verifier.Error);
        Assert.Equal(43, verifier.Value!.Length);
        Assert.Equal(issued.CodeChallenge, ConnectStateSigner.ChallengeOf(verifier.Value));
        Assert.DoesNotContain(verifier.Value, issued.State, StringComparison.Ordinal);
        Assert.DoesNotContain(verifier.Value, Encoding.UTF8.GetString(Base64Url.DecodeFromChars(issued.State.Split('.')[0])), StringComparison.Ordinal);
    }

    [Fact]
    public void A_state_started_before_a_restart_still_opens_because_it_is_signed_with_the_configured_key()
    {
        var clock = new Clock(Now);
        var issued = new ConnectStateSigner(Configured(), clock).Issue(Workspace, SocialAccountPlatforms.Facebook, pkce: false).Value!;

        var reopened = new ConnectStateSigner(Configured(), clock).Open(issued.State, Workspace, SocialAccountPlatforms.Facebook, pkce: false);

        Assert.True(reopened.IsSuccess, reopened.Error);
        Assert.Null(reopened.Value);
        Assert.Null(issued.CodeChallenge);
    }

    [Fact]
    public void An_altered_state_or_one_signed_with_another_key_is_refused_as_not_GeekAPIs()
    {
        var clock = new Clock(Now);
        var issued = Signer(clock).Issue(Workspace, SocialAccountPlatforms.YouTube, pkce: true).Value!.State;
        var otherKey = PublishingPlatformSettings.From(Env([.. Everything(), (PublishingPlatformSettings.StateKeyVariable, Convert.ToBase64String(KeyB))]));
        var body = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(issued.Split('.')[0])).Replace(Workspace.ToString(), OtherWorkspace.ToString(), StringComparison.Ordinal);
        var forged = $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(body))}.{issued.Split('.')[1]}";

        foreach (var state in new[] { forged, issued + "x", "nonsense", "", issued.Split('.')[0] })
        {
            var opened = Signer(clock).Open(state, Workspace, SocialAccountPlatforms.YouTube, pkce: true);
            Assert.Equal(StoreFailureCodes.InvalidRequest, opened.ErrorCode);
            Assert.Contains("not one GeekAPI started", opened.Error, StringComparison.Ordinal);
        }

        Assert.Equal(StoreFailureCodes.InvalidRequest, Signer(clock, otherKey).Open(issued, Workspace, SocialAccountPlatforms.YouTube, pkce: true).ErrorCode);
    }

    [Fact]
    public void A_state_past_its_fifteen_minutes_is_refused_as_expired()
    {
        var clock = new Clock(Now);
        var issued = Signer(clock).Issue(Workspace, SocialAccountPlatforms.LinkedInMember, pkce: false).Value!.State;
        clock.Now = Now + ConnectStateSigner.Lifetime + TimeSpan.FromSeconds(1);

        var opened = Signer(clock).Open(issued, Workspace, SocialAccountPlatforms.LinkedInMember, pkce: false);

        Assert.Equal(StoreFailureCodes.InvalidRequest, opened.ErrorCode);
        Assert.Contains("expired", opened.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_state_started_from_another_workspace_is_refused_and_says_so()
    {
        var clock = new Clock(Now);
        var issued = Signer(clock).Issue(OtherWorkspace, SocialAccountPlatforms.YouTube, pkce: true).Value!.State;

        var opened = Signer(clock).Open(issued, Workspace, SocialAccountPlatforms.YouTube, pkce: true);

        Assert.Equal(StoreFailureCodes.Forbidden, opened.ErrorCode);
        Assert.Contains("another workspace", opened.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_state_started_for_another_platform_is_refused_and_names_it()
    {
        var clock = new Clock(Now);
        var issued = Signer(clock).Issue(Workspace, SocialAccountPlatforms.Facebook, pkce: false).Value!.State;

        var opened = Signer(clock).Open(issued, Workspace, SocialAccountPlatforms.Instagram, pkce: false);

        Assert.Equal(StoreFailureCodes.InvalidRequest, opened.ErrorCode);
        Assert.Contains("started for facebook", opened.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_state_key_no_state_is_issued_or_read()
    {
        var signer = Signer(new Clock(Now), Unconfigured());

        Assert.Equal(StoreFailureCodes.NotConfigured, signer.Issue(Workspace, SocialAccountPlatforms.YouTube, pkce: true).ErrorCode);
        Assert.Equal(StoreFailureCodes.NotConfigured, signer.Open("x.y", Workspace, SocialAccountPlatforms.YouTube, pkce: true).ErrorCode);
        Assert.Equal(StoreFailureCodes.NotConfigured, signer.PlatformOf("x.y", Workspace).ErrorCode);
    }

    // ----- The platform a state was started for, for Meta's one callback -----

    [Theory]
    [InlineData(SocialAccountPlatforms.Facebook)]
    [InlineData(SocialAccountPlatforms.Instagram)]
    public void A_states_platform_is_read_back_for_its_own_workspace(string platform)
    {
        var clock = new Clock(Now);
        var issued = Signer(clock).Issue(Workspace, platform, pkce: false).Value!.State;

        var read = Signer(clock).PlatformOf(issued, Workspace);

        Assert.True(read.IsSuccess, read.Error);
        Assert.Equal(platform, read.Value);
    }

    [Fact]
    public void A_states_platform_is_not_read_from_an_altered_expired_or_other_workspaces_state()
    {
        var clock = new Clock(Now);
        var issued = Signer(clock).Issue(Workspace, SocialAccountPlatforms.Facebook, pkce: false).Value!.State;
        // The platform written in the clear and the signature left as it was: the browser cannot turn a Facebook connect into Instagram's.
        var body = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(issued.Split('.')[0]))
            .Replace($"\"{SocialAccountPlatforms.Facebook}\"", $"\"{SocialAccountPlatforms.Instagram}\"", StringComparison.Ordinal);
        var forged = $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(body))}.{issued.Split('.')[1]}";

        foreach (var state in new[] { forged, issued + "x", "nonsense", "", null, issued.Split('.')[0] })
        {
            var read = Signer(clock).PlatformOf(state, Workspace);
            Assert.Equal(StoreFailureCodes.InvalidRequest, read.ErrorCode);
            Assert.Contains("not one GeekAPI started", read.Error, StringComparison.Ordinal);
        }

        Assert.Equal(StoreFailureCodes.Forbidden, Signer(clock).PlatformOf(issued, OtherWorkspace).ErrorCode);

        clock.Now = Now + ConnectStateSigner.Lifetime + TimeSpan.FromSeconds(1);
        var expired = Signer(clock).PlatformOf(issued, Workspace);
        Assert.Equal(StoreFailureCodes.InvalidRequest, expired.ErrorCode);
        Assert.Contains("expired", expired.Error, StringComparison.Ordinal);
    }

    // ----- The sealed choice -----

    private static readonly IReadOnlyList<ConnectOffer> TwoPages =
    [
        new(SocialAccountPlatforms.Facebook, "PAGE1", "Page One", new SocialToken("PRIVATE-PAGE-1"), null),
        new(SocialAccountPlatforms.Facebook, "PAGE2", "Page Two", new SocialToken("PRIVATE-PAGE-2", Now.UtcDateTime.AddDays(60)),
            new SocialToken("PRIVATE-REFRESH-2", Now.UtcDateTime.AddDays(365))),
    ];

    [Fact]
    public void A_choice_opens_for_its_workspace_and_platform_with_every_offer_and_token_and_holds_no_token_in_the_clear()
    {
        var clock = new Clock(Now);
        var sealedChoice = new ConnectChoiceSealer(Configured(), clock).Seal(Workspace, SocialAccountPlatforms.Facebook, TwoPages).Value!;

        Assert.Equal(Now + ConnectChoiceSealer.Lifetime, sealedChoice.ExpiresAt);
        Assert.DoesNotContain("PRIVATE", sealedChoice.Ticket, StringComparison.Ordinal);

        var opened = new ConnectChoiceSealer(Configured(), clock).Open(sealedChoice.Ticket, Workspace, SocialAccountPlatforms.Facebook);
        Assert.True(opened.IsSuccess, opened.Error);
        Assert.Equal(new[] { "PAGE1", "PAGE2" }, opened.Value!.Select(o => o.PlatformAccountId));
        Assert.Equal("PRIVATE-PAGE-1", opened.Value[0].AccessToken.Reveal());
        Assert.Null(opened.Value[0].AccessToken.ExpiresAt);
        Assert.Null(opened.Value[0].RefreshToken);
        Assert.Equal(Now.UtcDateTime.AddDays(60), opened.Value[1].AccessToken.ExpiresAt);
        Assert.Equal("PRIVATE-REFRESH-2", opened.Value[1].RefreshToken!.Reveal());
        Assert.Equal(Now.UtcDateTime.AddDays(365), opened.Value[1].RefreshToken!.ExpiresAt);
    }

    [Fact]
    public void A_choice_sealed_for_another_workspace_or_platform_or_altered_does_not_open()
    {
        var clock = new Clock(Now);
        var sealer = new ConnectChoiceSealer(Configured(), clock);
        var ticket = sealer.Seal(OtherWorkspace, SocialAccountPlatforms.Facebook, TwoPages).Value!.Ticket;
        var bytes = Base64Url.DecodeFromChars(ticket);
        bytes[20] ^= 0x01;

        Assert.Equal(StoreFailureCodes.InvalidRequest, sealer.Open(ticket, Workspace, SocialAccountPlatforms.Facebook).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, sealer.Open(ticket, OtherWorkspace, SocialAccountPlatforms.Instagram).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, sealer.Open(Base64Url.EncodeToString(bytes), OtherWorkspace, SocialAccountPlatforms.Facebook).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, sealer.Open("not-a-ticket", OtherWorkspace, SocialAccountPlatforms.Facebook).ErrorCode);
        Assert.True(sealer.Open(ticket, OtherWorkspace, SocialAccountPlatforms.Facebook).IsSuccess);
    }

    [Fact]
    public void A_choice_made_after_fifteen_minutes_is_refused_as_expired()
    {
        var clock = new Clock(Now);
        var sealer = new ConnectChoiceSealer(Configured(), clock);
        var ticket = sealer.Seal(Workspace, SocialAccountPlatforms.Facebook, TwoPages).Value!.Ticket;
        clock.Now = Now + ConnectChoiceSealer.Lifetime + TimeSpan.FromSeconds(1);

        var opened = sealer.Open(ticket, Workspace, SocialAccountPlatforms.Facebook);

        Assert.Equal(StoreFailureCodes.InvalidRequest, opened.ErrorCode);
        Assert.Contains("expired", opened.Error, StringComparison.Ordinal);
    }
}
