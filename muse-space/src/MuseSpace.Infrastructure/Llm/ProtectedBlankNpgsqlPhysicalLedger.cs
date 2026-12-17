using System.Data;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace MuseSpace.Infrastructure.Llm;

/// <summary>
/// Dedicated, unregistered adapter. dataSource must use the separately provisioned new-meter
/// worker role; no default app database or provider is adopted. All mutable decisions live in
/// the guarded SQL transactions, not in this process. No connection is opened by construction.
/// </summary>
internal sealed class ProtectedBlankNpgsqlPhysicalLedger : IProtectedBlankPhysicalLedger
{
    private readonly NpgsqlDataSource source;
    private readonly Guid storage;
    private readonly Guid batch;
    private readonly string independentRouteProofSha;

    internal ProtectedBlankNpgsqlPhysicalLedger(NpgsqlDataSource source, Guid storage, Guid batch,
        string independentlyVerifiedRouteProofSha)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (storage == Guid.Empty || batch == Guid.Empty || !CanonicalHash(independentlyVerifiedRouteProofSha))
            throw new ArgumentException("A provisioned independent meter and provider proof are required.");
        this.source = source;
        this.storage = storage;
        this.batch = batch;
        independentRouteProofSha = independentlyVerifiedRouteProofSha;
    }

    public async Task<ProtectedBlankAttempt?> BeginAsync(ProtectedBlankAttemptBind exact, CancellationToken ct)
    {
        if (!Valid(exact)) return null;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var durability = new NpgsqlCommand("SET LOCAL synchronous_commit TO on", connection, transaction))
            await durability.ExecuteNonQueryAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT attempt_id, send_by FROM first_case_meter.begin_intent(@storage,@batch,@proof,@binding)",
            connection, transaction);
        Bind(command, exact);
        ProtectedBlankAttempt? attempt = null;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
                attempt = new ProtectedBlankAttempt(reader.GetGuid(0), exact,
                    new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero));
            if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Unexpected meter acknowledgement.");
        }
        if (attempt is null) return null;
        // If execution or COMMIT acknowledgement is uncertain, the sender receives no token.
        await transaction.CommitAsync(ct);
        return attempt;
    }

    public Task<bool> CompleteAsync(ProtectedBlankAttempt exact, ProtectedBlankSendReceipt receipt, CancellationToken ct)
        => receipt.InputTokens <= 0 || receipt.OutputTokens < 0 ||
            receipt.OutputTokens > exact.Binding.MaxOutputTokens || !CanonicalHash(receipt.ResponseSha256)
            ? Task.FromResult(false) : UpdateAsync(exact, receipt, ct);

    public async Task MarkUncertainAsync(ProtectedBlankAttempt exact, CancellationToken ct)
    {
        _ = await UpdateAsync(exact, receipt: null, ct);
    }

    private async Task<bool> UpdateAsync(ProtectedBlankAttempt exact, ProtectedBlankSendReceipt? receipt,
        CancellationToken ct)
    {
        if (exact.Id == Guid.Empty || !Valid(exact.Binding)) return false;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var durability = new NpgsqlCommand("SET LOCAL synchronous_commit TO on", connection, transaction))
            await durability.ExecuteNonQueryAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT first_case_meter.record_receipt(@storage,@batch,@proof,@binding,@attempt,@input,@output,@response)
            """, connection, transaction);
        Bind(command, exact.Binding);
        command.Parameters.AddWithValue("attempt", NpgsqlDbType.Uuid, exact.Id);
        command.Parameters.AddWithValue("input", NpgsqlDbType.Integer, (object?)receipt?.InputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("output", NpgsqlDbType.Integer, (object?)receipt?.OutputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("response", NpgsqlDbType.Text, (object?)receipt?.ResponseSha256 ?? DBNull.Value);
        var matched = await command.ExecuteScalarAsync(ct) is true;
        if (!matched) return false;
        await transaction.CommitAsync(ct);
        return true;
    }

    private void Bind(NpgsqlCommand cmd, ProtectedBlankAttemptBind b)
    {
        cmd.Parameters.AddWithValue("storage", NpgsqlDbType.Uuid, storage);
        cmd.Parameters.AddWithValue("batch", NpgsqlDbType.Uuid, batch);
        cmd.Parameters.AddWithValue("proof", NpgsqlDbType.Text, independentRouteProofSha);
        cmd.Parameters.AddWithValue("binding", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(new
        {
            run = b.Scope.RunId, task = b.Scope.TaskId, owner = b.Scope.OwnerId,
            project = b.Scope.ProjectId, chapter = b.Scope.ChapterId, projection = b.Scope.ProjectionSha256,
            slot = b.Slot, purpose = b.Purpose, model = b.Model, target = b.Target.AbsoluteUri,
            credential = b.ProviderCredentialSha256, payload = b.PayloadSha256, max_output = b.MaxOutputTokens,
        }));
    }

    private static bool Valid(ProtectedBlankAttemptBind b)
        => b.Scope.RunId != Guid.Empty && b.Scope.TaskId != Guid.Empty && b.Scope.OwnerId != Guid.Empty
            && b.Scope.ProjectId != Guid.Empty && b.Scope.ChapterId != Guid.Empty
            && CanonicalHash(b.Scope.ProjectionSha256) && CanonicalHash(b.PayloadSha256)
            && CanonicalHash(b.ProviderCredentialSha256)
            && b.MaxOutputTokens is > 0 and <= 20000 && !string.IsNullOrWhiteSpace(b.Model)
            && b.Target.IsAbsoluteUri && b.Target.Scheme == Uri.UriSchemeHttps && b.Target.UserInfo.Length == 0
            && b.Target.Query.Length == 0 && b.Target.Fragment.Length == 0
            && b.Target.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal)
            && ProtectedBlankPhysicalProfile.PurposeFor(b.Slot) is { } purpose && b.Purpose == purpose;

    private static bool CanonicalHash(string? hash)
        => hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            && hash.Any(c => c != '0');
}
