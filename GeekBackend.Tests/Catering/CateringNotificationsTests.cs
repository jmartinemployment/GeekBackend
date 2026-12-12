using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 2.1: one feed per business, newest first, with a read mark per person.</summary>
public class CateringNotificationsTests
{
    private static CateringFrameRepository Store() => new(
        new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(Guid.NewGuid())),
        CateringTenant.For(Guid.NewGuid()),
        TimeProvider.System);

    [Fact]
    public async Task A_payment_recorded_by_one_person_is_unread_for_another_until_they_open_it()
    {
        var store = Store();
        var job = Guid.NewGuid();
        var added = await store.AddNotificationAsync(new AddCateringNotificationCommand(
            CateringNotificationTypes.PaymentRecorded, "Payment recorded", "$25.00 deposit · Acme Corp", job, "ana"));
        Assert.True(added.IsSuccess, added.Error);

        var ana = (await store.NotificationsAsync("ana", 20)).Value!;
        Assert.Equal(0, ana.Unread);
        Assert.True(Assert.Single(ana.Items).Read);

        var ben = (await store.NotificationsAsync("ben", 20)).Value!;
        Assert.Equal(1, ben.Unread);
        var row = Assert.Single(ben.Items);
        Assert.False(row.Read);
        Assert.Equal(job, row.JobId);

        var opened = (await store.MarkReadAsync(new MarkCateringNotificationsReadCommand("ben", row.Id))).Value!;
        Assert.Equal(0, opened.Unread);
        Assert.Equal(1, (await store.NotificationsAsync("cara", 20)).Value!.Unread);
    }

    [Fact]
    public async Task The_feed_is_newest_first_and_mark_all_read_clears_the_count()
    {
        var store = Store();
        await store.AddNotificationAsync(new AddCateringNotificationCommand(CateringNotificationTypes.StorefrontOrder, "Storefront order placed", "12 guests · Dana", null, null));
        await Task.Delay(5);
        await store.AddNotificationAsync(new AddCateringNotificationCommand(CateringNotificationTypes.PaymentRecorded, "Payment recorded", null, null, null));

        var feed = (await store.NotificationsAsync("ben", 20)).Value!;
        Assert.Equal(["Payment recorded", "Storefront order placed"], feed.Items.Select(x => x.Title));
        Assert.Equal(2, feed.Unread);
        Assert.Equal(0, (await store.MarkReadAsync(new MarkCateringNotificationsReadCommand("ben", null))).Value!.Unread);
        Assert.Equal(CateringFailureCodes.InvalidRequest,
            (await store.AddNotificationAsync(new AddCateringNotificationCommand("made_up", "x", null, null, null))).ErrorCode);
        Assert.Equal(CateringFailureCodes.NotFound,
            (await store.MarkReadAsync(new MarkCateringNotificationsReadCommand("ben", Guid.NewGuid()))).ErrorCode);
    }

    [Fact]
    public async Task Search_needs_two_characters()
    {
        var empty = await Store().SearchAsync("a");
        Assert.Same(CateringSearchResults.Empty, empty.Value);
    }
}
