using Dapper;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;

using static GeekRepository.Repositories.Repurposing.RepurposingDb;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// geek_repurposing.connect_choices over Dapper (plan, Step 6 "Connecting"): a sign-in's offer of several accounts, held while its
/// tenant chooses. The offer is ciphertext GeekAPI sealed and alone opens; this store keeps it, hands it back to its tenant only, and
/// never reads it. Each call first deletes the choices that have lapsed, so the table empties itself without a timer, and taking a
/// choice deletes it, so it is made once.
/// </summary>
public sealed class ConnectChoiceRepository(IDbConnectionFactory db) : IConnectChoiceStore
{
    /// <summary>How far ahead a choice may lapse. GeekAPI's offers last 15 minutes; the table refuses any longer than this.</summary>
    internal static readonly TimeSpan LongestHold = TimeSpan.FromHours(1);

    /// <summary>The longest sealed offer kept: 1 MiB, well over a thousand accounts' worth.</summary>
    public const int LongestSealedOffers = 1_048_576;

    internal const string Columns = """
        id AS Id,
        tenant_id AS TenantId,
        platform AS Platform,
        sealed_offers AS SealedOffers,
        expires_at AS ExpiresAt,
        created_at AS CreatedAt
        """;

    private const string DeleteLapsed = "DELETE FROM geek_repurposing.connect_choices WHERE expires_at <= now();";

    private const string Gone = "No choice of accounts has that id: it was made already, or it lapsed 15 minutes after the sign-in. Connect again.";

    public async Task<Result<HeldConnectChoice>> HoldAsync(Guid tenantId, HoldConnectChoiceCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<HeldConnectChoice>("A tenant is required.");
        if (HoldProblem(command) is { } problem) return Invalid<HeldConnectChoice>(problem);

        await using var conn = await OpenAsync(db, ct);
        await conn.ExecuteAsync(new CommandDefinition(DeleteLapsed, cancellationToken: ct));
        var row = await conn.QuerySingleOrDefaultAsync<ChoiceRow>(new CommandDefinition($"""
            INSERT INTO geek_repurposing.connect_choices (tenant_id, platform, sealed_offers, expires_at)
            SELECT @tenantId, @Platform, @SealedOffers, @ExpiresAt
             WHERE @ExpiresAt > now() AND @ExpiresAt <= now() + @longest
            RETURNING {Columns};
            """,
            new { tenantId, command.Platform, command.SealedOffers, ExpiresAt = command.ExpiresAt.ToUniversalTime(), longest = LongestHold },
            cancellationToken: ct));
        return row is null
            ? Invalid<HeldConnectChoice>($"A choice lapses after it is held and within {LongestHold.TotalHours:0} hour of it; this one would not.")
            : Result<HeldConnectChoice>.Success(row.ToModel());
    }

    public async Task<Result<HeldConnectChoice>> GetAsync(Guid tenantId, Guid choiceId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || choiceId == Guid.Empty) return Invalid<HeldConnectChoice>("A tenant and a choice are required.");

        await using var conn = await OpenAsync(db, ct);
        await conn.ExecuteAsync(new CommandDefinition(DeleteLapsed, cancellationToken: ct));
        var row = await conn.QuerySingleOrDefaultAsync<ChoiceRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_repurposing.connect_choices WHERE id = @choiceId AND tenant_id = @tenantId;",
            new { tenantId, choiceId }, cancellationToken: ct));
        return row is null ? NotFound<HeldConnectChoice>(Gone) : Result<HeldConnectChoice>.Success(row.ToModel());
    }

    public async Task<Result<HeldConnectChoice>> TakeAsync(Guid tenantId, Guid choiceId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || choiceId == Guid.Empty) return Invalid<HeldConnectChoice>("A tenant and a choice are required.");

        await using var conn = await OpenAsync(db, ct);
        await conn.ExecuteAsync(new CommandDefinition(DeleteLapsed, cancellationToken: ct));
        var row = await conn.QuerySingleOrDefaultAsync<ChoiceRow>(new CommandDefinition(
            $"DELETE FROM geek_repurposing.connect_choices WHERE id = @choiceId AND tenant_id = @tenantId RETURNING {Columns};",
            new { tenantId, choiceId }, cancellationToken: ct));
        return row is null ? NotFound<HeldConnectChoice>(Gone) : Result<HeldConnectChoice>.Success(row.ToModel());
    }

    public static string? HoldProblem(HoldConnectChoiceCommand? command)
    {
        if (command is null) return "A choice is required.";
        if (!SocialAccountPlatforms.All.Contains(command.Platform)) return $"A platform is one of {string.Join(", ", SocialAccountPlatforms.All)}.";
        if (Blank(command.SealedOffers)) return "The sealed offer is required.";
        if (command.SealedOffers.Length > LongestSealedOffers) return $"A sealed offer is at most {LongestSealedOffers} characters.";
        if (command.ExpiresAt == default) return "When the choice lapses is required.";
        return null;
    }

    private sealed class ChoiceRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public string Platform { get; init; } = "";
        public string SealedOffers { get; init; } = "";
        public DateTime ExpiresAt { get; init; }
        public DateTime CreatedAt { get; init; }

        public HeldConnectChoice ToModel() => new(Id, TenantId, Platform, SealedOffers, Utc(ExpiresAt), Utc(CreatedAt));
    }
}
