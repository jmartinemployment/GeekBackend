using GeekApplication.Storage;
using GeekRepository.Infrastructure.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>P1.5 retention: unset keeps everything; a period reaches only delivery proof photos and signatures of the file's own business.</summary>
public class CateringFileRetentionTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(90, true)]
    [InlineData(CateringFileKeys.MaxRetentionDays, true)]
    [InlineData(0, false)]
    [InlineData(-30, false)]
    [InlineData(CateringFileKeys.MaxRetentionDays + 1, false)]
    public void Retention_is_empty_or_a_whole_number_of_days(int? days, bool valid) =>
        Assert.Equal(valid, CateringFileKeys.IsValidRetention(days));

    [Fact]
    public void Retention_reaches_proof_photos_and_signatures_but_never_menu_photos_or_logos()
    {
        Assert.Contains("proof", CateringFileKeys.Expiring);
        Assert.Contains("signature", CateringFileKeys.Expiring);
        Assert.DoesNotContain("menu", CateringFileKeys.Expiring);
        Assert.DoesNotContain("logo", CateringFileKeys.Expiring);
    }

    private static CateringScheduledJob Expire(Guid business, string key) =>
        new(Guid.NewGuid(), business, CateringFileExpiryHandler.JobKind, $$"""{"Key":"{{key}}"}""", DateTime.UtcNow, 1);

    private static CateringFileExpiryHandler Handler() =>
        new(null!, null!, TimeProvider.System, new CateringStorageSettings("b", "us-east-1", "k", "s", null));

    [Fact]
    public async Task The_expiry_step_refuses_a_menu_photo_or_logo()
    {
        var business = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler().HandleAsync(Expire(business, $"{business:N}/menu/a.jpg"), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler().HandleAsync(Expire(business, $"{business:N}/logo/a.png"), default));
    }

    [Fact]
    public async Task The_expiry_step_refuses_another_businesss_file()
    {
        var mine = Guid.NewGuid();
        var theirs = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler().HandleAsync(Expire(mine, $"{theirs:N}/proof/a.jpg"), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler().HandleAsync(Expire(mine, $"{mine:N}/../{theirs:N}/proof/a.jpg"), default));
    }
}
