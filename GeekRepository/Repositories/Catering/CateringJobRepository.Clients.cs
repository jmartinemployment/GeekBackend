using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// Clients (the portal): a person's sign-in as a client of the business, linked to one account. A request waits for staff; an invitation
/// for the same email makes the person active on its account at once. GeekAPI grants and removes the catering.client role in GeekOAuth.
/// </summary>
public sealed partial class CateringJobRepository
{
    public async Task<Result<CateringClientLogin>> ClientLoginAsync(string userId, CancellationToken ct = default)
    {
        var row = await db.ClientLogins.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
        return row is null
            ? Fail<CateringClientLogin>("You are not a client here yet.", CateringFailureCodes.NotFound)
            : Result<CateringClientLogin>.Success(await ClientOfAsync(row, ct));
    }

    /// <summary>Requests first (oldest first), then active clients by name; invitations not used, withdrawn or expired.</summary>
    public async Task<Result<CateringClientRoster>> ClientRosterAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var logins = await db.ClientLogins.AsNoTracking()
            .Where(x => x.Status == CateringClientStatuses.Pending || x.Status == CateringClientStatuses.Active).ToListAsync(ct);
        var invites = await db.ClientInvites.AsNoTracking()
            .Where(x => x.AcceptedAt == null && x.RevokedAt == null && x.ExpiresAt > now).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var names = await CustomerNamesAsync(logins.Select(x => x.CustomerId).Concat(invites.Select(x => x.CustomerId)), ct);
        var ordered = logins
            .OrderBy(x => x.Status == CateringClientStatuses.Pending ? 0 : 1)
            .ThenBy(x => x.Status == CateringClientStatuses.Pending ? x.CreatedAt.Ticks : 0)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => ToClient(x, names)).ToList();
        return Result<CateringClientRoster>.Success(new CateringClientRoster(ordered,
            invites.Select(x => new CateringClientInvite(x.Id, x.Email, x.Name, x.CustomerId, x.ContactId, names.GetValueOrDefault(x.CustomerId),
                Utc(x.ExpiresAt), Utc(x.CreatedAt))).ToList()));
    }

    /// <summary>
    /// The signed-in person joins the business. Already active: nothing changes. With an invitation for their email: active on its account,
    /// and the invitation is used. Otherwise a request waits for approval; a declined or removed person can't ask again on their own.
    /// </summary>
    public async Task<Result<CateringClientJoinResult>> JoinClientAsync(CateringClientJoinCommand command, CancellationToken ct = default)
    {
        if (CateringClients.Check(command) is { } refusal) return Fail<CateringClientJoinResult>(refusal, CateringFailureCodes.InvalidRequest);
        var email = CateringClients.Email(command.Email)!;
        var now = DateTime.UtcNow;
        var row = await db.ClientLogins.FirstOrDefaultAsync(x => x.UserId == command.UserId, ct);
        if (row is { Status: CateringClientStatuses.Active })
            return Result<CateringClientJoinResult>.Success(new CateringClientJoinResult(await ClientOfAsync(row, ct), true));

        CateringClientInviteRow? invite = null;
        if (!string.IsNullOrWhiteSpace(command.InviteTokenHash))
        {
            invite = await db.ClientInvites.FirstOrDefaultAsync(x => x.TokenHash == command.InviteTokenHash, ct);
            if (invite is null || invite.AcceptedAt is not null || invite.RevokedAt is not null || invite.ExpiresAt <= now)
                return Fail<CateringClientJoinResult>("That invitation was already used, withdrawn, or has expired. Ask for a new one.", CateringFailureCodes.Conflict);
            if (!string.Equals(invite.Email, email, StringComparison.OrdinalIgnoreCase))
                return Fail<CateringClientJoinResult>($"That invitation is for {invite.Email}. Sign in with that email address.", CateringFailureCodes.Conflict);
        }
        else if (row is { Status: CateringClientStatuses.Declined or CateringClientStatuses.Removed })
        {
            return Fail<CateringClientJoinResult>("Your access here was declined or ended. Contact the caterer.", CateringFailureCodes.Conflict);
        }

        if (row is null)
        {
            row = new CateringClientLoginRow { UserId = command.UserId, CreatedAt = now };
            db.ClientLogins.Add(row);
        }
        row.Email = email;
        row.Name = command.Name.Trim();
        row.Company = Blank(command.Company);
        row.Phone = Blank(command.Phone);
        if (invite is not null)
        {
            row.Status = CateringClientStatuses.Active;
            row.CustomerId = invite.CustomerId;
            row.ContactId = invite.ContactId;
            row.DecidedAt = now;
            row.DecidedBy = invite.CreatedBy;
            invite.AcceptedAt = now;
            invite.AcceptedBy = command.UserId;
        }
        else
        {
            row.Status = CateringClientStatuses.Pending;
        }
        await db.SaveChangesAsync(ct);
        return Result<CateringClientJoinResult>.Success(new CateringClientJoinResult(await ClientOfAsync(row, ct), invite is not null));
    }

    /// <summary>Approve (with the account), decline, or remove.</summary>
    public async Task<Result<CateringClientLogin>> DecideClientAsync(string userId, CateringClientDecisionCommand command, CancellationToken ct = default)
    {
        if (CateringClients.Check(command) is { } refusal) return Fail<CateringClientLogin>(refusal, CateringFailureCodes.InvalidRequest);
        var row = await db.ClientLogins.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (row is null) return Fail<CateringClientLogin>("That person is not a client here.", CateringFailureCodes.NotFound);
        if (command.Status == CateringClientStatuses.Active)
        {
            if (!await db.BooksCustomers.AsNoTracking().AnyAsync(x => x.CustomerId == command.CustomerId && !x.Archived, ct))
                return Fail<CateringClientLogin>("That account does not exist.", CateringFailureCodes.InvalidRequest);
            row.CustomerId = command.CustomerId!.Trim();
            row.ContactId = Blank(command.ContactId);
        }
        row.Status = command.Status;
        row.DecidedAt = DateTime.UtcNow;
        row.DecidedBy = Blank(command.By);
        await db.SaveChangesAsync(ct);
        return Result<CateringClientLogin>.Success(await ClientOfAsync(row, ct));
    }

    public async Task<Result<CateringClientInvite>> InviteClientAsync(CateringClientInviteCommand command, CancellationToken ct = default)
    {
        if (CateringClients.Check(command) is { } refusal) return Fail<CateringClientInvite>(refusal, CateringFailureCodes.InvalidRequest);
        if (!await db.BooksCustomers.AsNoTracking().AnyAsync(x => x.CustomerId == command.CustomerId && !x.Archived, ct))
            return Fail<CateringClientInvite>("That account does not exist.", CateringFailureCodes.InvalidRequest);
        var row = new CateringClientInviteRow
        {
            Id = Guid.NewGuid(),
            TokenHash = command.TokenHash,
            Email = CateringClients.Email(command.Email)!,
            Name = command.Name.Trim(),
            CustomerId = command.CustomerId.Trim(),
            ContactId = Blank(command.ContactId),
            ExpiresAt = Utc(command.ExpiresAt),
            CreatedAt = DateTime.UtcNow,
            CreatedBy = Blank(command.By),
        };
        db.ClientInvites.Add(row);
        await db.SaveChangesAsync(ct);
        var names = await CustomerNamesAsync([row.CustomerId], ct);
        return Result<CateringClientInvite>.Success(new CateringClientInvite(row.Id, row.Email, row.Name, row.CustomerId, row.ContactId,
            names.GetValueOrDefault(row.CustomerId), row.ExpiresAt, row.CreatedAt));
    }

    public async Task<Result<bool>> RevokeClientInviteAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.ClientInvites.FirstOrDefaultAsync(x => x.Id == id && x.AcceptedAt == null && x.RevokedAt == null, ct);
        if (row is null) return Fail<bool>("That invitation was already used or withdrawn.", CateringFailureCodes.NotFound);
        row.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Result<bool>.Success(true);
    }

    private async Task<CateringClientLogin> ClientOfAsync(CateringClientLoginRow row, CancellationToken ct)
    {
        var client = ToClient(row, await CustomerNamesAsync([row.CustomerId], ct));
        return row.CustomerId is { } customer && row.Status == CateringClientStatuses.Active
            ? client with { PayLater = await IsHouseAccountAsync(customer, ct) }
            : client;
    }

    private async Task<Dictionary<string, string>> CustomerNamesAsync(IEnumerable<string?> ids, CancellationToken ct)
    {
        var wanted = ids.OfType<string>().Distinct().ToList();
        if (wanted.Count == 0) return [];
        return await db.BooksCustomers.AsNoTracking().Where(x => wanted.Contains(x.CustomerId))
            .ToDictionaryAsync(x => x.CustomerId, x => x.Name, ct);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static CateringClientLogin ToClient(CateringClientLoginRow x, IReadOnlyDictionary<string, string> names) =>
        new(x.UserId, x.Email, x.Name, x.Company, x.Phone, x.Status, x.CustomerId, x.ContactId,
            x.CustomerId is null ? null : names.GetValueOrDefault(x.CustomerId), Utc(x.CreatedAt), x.DecidedAt is { } d ? Utc(d) : null, x.DecidedBy);
}
