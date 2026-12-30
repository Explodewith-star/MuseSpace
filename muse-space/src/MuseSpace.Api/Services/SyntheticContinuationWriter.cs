using System.Collections.Concurrent;

namespace MuseSpace.Api.Services;

// Runs inside the isolated author fixture. It accepts writer input and produces no draft or receipt.
internal sealed class SyntheticContinuationWriter
{
    internal sealed record Input(Guid SelectionId, string OfferSha256, string SystemPrompt, string UserPrompt);

    private readonly ConcurrentDictionary<Guid, Input> _inputs = new();

    internal bool TryCapture(Guid chapter, Input input) => _inputs.TryAdd(chapter, input);

    internal Input? Read(Guid chapter) => _inputs.GetValueOrDefault(chapter);
}
