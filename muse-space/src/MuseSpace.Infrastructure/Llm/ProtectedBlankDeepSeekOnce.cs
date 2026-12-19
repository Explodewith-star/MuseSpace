using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using MuseSpace.Infrastructure.Llm.Models;

namespace MuseSpace.Infrastructure.Llm;

public sealed record ProtectedBlankScope(Guid RunId, Guid TaskId, Guid OwnerId, Guid ProjectId,
    Guid ChapterId, string ProjectionSha256);
public sealed record ProtectedBlankAttemptBind(ProtectedBlankScope Scope, string Purpose, string Model,
    Uri Target, string PayloadSha256, int MaxOutputTokens, int Slot = 1,
    string? ProviderCredentialSha256 = null);
public sealed record ProtectedBlankAttempt(Guid Id, ProtectedBlankAttemptBind Binding, DateTimeOffset ExpiresAt);
public sealed record ProtectedBlankSendReceipt(int InputTokens, int OutputTokens, string ResponseSha256);

/// <summary>
/// Independent durable store, never an in-process counter. Begin commits a non-replayable send intent
/// and reserves per-purpose and total call / monetary capacity before acknowledging. It must reject
/// prior uncertainty/stale worker, insufficient allowance, scope/digest mismatch and duped leases.
/// Completion and uncertainty must be idempotent and monotonic for the same attempt, and unresolved
/// committed intent stays occupied across process restart even if MarkUncertain was unavailable.
/// </summary>
public interface IProtectedBlankPhysicalLedger
{
    Task<ProtectedBlankAttempt?> BeginAsync(ProtectedBlankAttemptBind exact, CancellationToken ct);
    Task<bool> CompleteAsync(ProtectedBlankAttempt exact, ProtectedBlankSendReceipt receipt, CancellationToken ct);
    Task MarkUncertainAsync(ProtectedBlankAttempt exact, CancellationToken ct);
}

internal static class ProtectedBlankPhysicalProfile
{
    // Absolute phase ordinals. An absent optional phase does not renumber the following phase.
    internal static string? PurposeFor(int slot) => slot switch
    {
        1 => "writer",
        2 or 3 => "semantic-review",
        4 => "targeted-repair",
        5 or 6 => "repair-review",
        7 => "summary",
        _ => null,
    };
}

// Safe to retain on a held task. No provider text or arbitrary finish strings cross this boundary.
internal sealed record WriterReceiptEvidence(ProtectedBlankSendReceipt Receipt, WriterFinish Finish, bool Done, bool Settled);

internal sealed record ProtectedBlankResponse(string Content, WriterReceiptEvidence Evidence);

internal sealed class ProtectedBlankPhysicalHoldException(WriterReceiptEvidence? evidence = null)
    : Exception("受保护模型结果未获确认，停止并对账，不得重发。")
{
    internal WriterReceiptEvidence? Evidence { get; } = evidence;
}

/// <summary>
/// Deliberately unregistered, protected Blank V2 only. Never pass an ordinary provider/key or wrap
/// the ordinary retry loop. An independently verified durable store and the exact new billed
/// endpoint/key are mandatory runtime dependencies. No production activation in this candidate.
/// </summary>
internal sealed class ProtectedBlankDeepSeekOnce
{
    private readonly IProtectedBlankPhysicalLedger ledger;
    private readonly Uri endpoint;
    private readonly string model;
    private readonly string bearer;
    private readonly Func<HttpMessageHandler> makeTransport;
    private readonly TimeProvider clock;

    internal ProtectedBlankDeepSeekOnce(IProtectedBlankPhysicalLedger ledger, Uri endpoint, string model,
        string isolatedBearer, TimeProvider clock)
        : this(ledger, endpoint, model, isolatedBearer, clock, FreshTransport) { }

    // Internal test seam only. Production does not use the ordinary HttpClient/handlers.
    internal ProtectedBlankDeepSeekOnce(IProtectedBlankPhysicalLedger ledger, Uri endpoint, string model,
        string isolatedBearer, TimeProvider clock, Func<HttpMessageHandler> makeTransport)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
            !endpoint.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(isolatedBearer))
            throw new ArgumentException("Protected model route is not independently configured.");
        this.ledger = ledger; this.endpoint = endpoint; this.model = model; bearer = isolatedBearer;
        this.makeTransport = makeTransport; this.clock = clock;
    }

    private static HttpMessageHandler FreshTransport() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        Credentials = null,
        PooledConnectionLifetime = TimeSpan.Zero,
    };

    internal Task<ProtectedBlankResponse> SendOnceAsync(ProtectedBlankScope scope, string purpose,
        ChatCompletionRequest request, CancellationToken ct)
        => SendOnceAsync(scope, purpose, slot: 1, request, ct);

    internal async Task<ProtectedBlankResponse> SendOnceAsync(ProtectedBlankScope scope, string purpose, int slot,
        ChatCompletionRequest request, CancellationToken ct)
    {
        if (scope.RunId == Guid.Empty || scope.TaskId == Guid.Empty || scope.OwnerId == Guid.Empty ||
            scope.ProjectId == Guid.Empty || scope.ChapterId == Guid.Empty ||
            scope.ProjectionSha256 is not { Length: 64 } || !scope.ProjectionSha256.All(Uri.IsHexDigit) ||
            ProtectedBlankPhysicalProfile.PurposeFor(slot) is not { } allowedPurpose ||
            purpose != allowedPurpose ||
            !string.Equals(request.Model, model, StringComparison.Ordinal) ||
            !request.Stream || request.StreamOptions?.IncludeUsage != true ||
            request.MaxTokens is not { } maxOutput || maxOutput is < 1 or > 20000)
            throw new ProtectedBlankPhysicalHoldException();

        var bytes = JsonSerializer.SerializeToUtf8Bytes(request);
        // The independently provisioned meter checks this exact restricted credential digest
        // before returning an intent. The raw bearer is never written to the meter.
        var exact = new ProtectedBlankAttemptBind(scope, purpose, model, endpoint, Hash(bytes), maxOutput, slot,
            Hash(System.Text.Encoding.UTF8.GetBytes(bearer)));
        ct.ThrowIfCancellationRequested();
        ProtectedBlankAttempt? attempt;
        try { attempt = await ledger.BeginAsync(exact, ct); }
        catch (Exception) { throw new ProtectedBlankPhysicalHoldException(); }
        // No outbound operation if commit/ACK is missing, expired, or belongs to another attempt.
        if (attempt is null || attempt.Id == Guid.Empty || attempt.Binding != exact ||
            attempt.ExpiresAt <= clock.GetUtcNow())
            throw new ProtectedBlankPhysicalHoldException();

        WriterReceiptEvidence? evidence = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var sendCt = deadline.Token;
            using var client = new HttpClient(makeTransport()) { Timeout = Timeout.InfiniteTimeSpan };
            using var sending = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(bytes),
            };
            sending.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            sending.Headers.ConnectionClose = true;
            sending.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            ct.ThrowIfCancellationRequested();
            if (attempt.ExpiresAt <= clock.GetUtcNow()) throw new ProtectedBlankPhysicalHoldException();
            // This is the only application-level transmission for the committed intent. No retry.
            using var reply = await client.SendAsync(sending, HttpCompletionOption.ResponseHeadersRead, sendCt);
            if (!reply.IsSuccessStatusCode ||
                !string.Equals(reply.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                throw new ProtectedBlankPhysicalHoldException();
            var result = await SseStreamReader.ReadApprovedBlankAsync(reply, sendCt);
            var receipt = new ProtectedBlankSendReceipt(result.PromptTokens, result.CompletionTokens,
                Hash(System.Text.Encoding.UTF8.GetBytes(result.Content)));
            evidence = new(receipt, result.Finish, result.Done, Settled: false);
            if (!result.Done || result.CompletionTokens > maxOutput || !await ledger.CompleteAsync(attempt, receipt, sendCt))
                throw new ProtectedBlankPhysicalHoldException();

            // Settlement accounts for the send, not editorial completeness. Never downgrade
            // a confirmed charge to uncertain, nor release a truncated response to the caller.
            evidence = evidence with { Settled = true };
            if (result.Finish != WriterFinish.Stop || result.CompletionTokens == 0 || string.IsNullOrWhiteSpace(result.Content))
                throw new ProtectedBlankPhysicalHoldException(evidence);
            return new(result.Content, evidence);
        }
        catch (ProtectedBlankPhysicalHoldException) when (evidence?.Settled == true) { throw; }
        catch (Exception)
        {
            // Even when settling acknowledgement is ambiguous, do not resend, do not return
            // partial text. The persisted intent remains blocked if the store is unavailable.
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await ledger.MarkUncertainAsync(attempt, cleanup.Token);
            }
            catch (Exception) { /* The begin intent, not this best-effort notice, is the fence. */ }
            throw new ProtectedBlankPhysicalHoldException(evidence);
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
