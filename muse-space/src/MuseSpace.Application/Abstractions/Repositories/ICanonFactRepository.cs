using MuseSpace.Domain.Entities;

namespace MuseSpace.Application.Abstractions.Repositories;

public interface ICanonFactRepository
{
    Task<List<CanonFact>> GetByProjectAsync(Guid projectId, CancellationToken ct = default);
    Task<List<CanonFact>> GetByOutlineAsync(Guid projectId, Guid storyOutlineId, CancellationToken ct = default);
    Task<List<CanonFact>> GetActiveAsync(Guid projectId, CancellationToken ct = default);
    Task<List<CanonFact>> GetActiveByOutlineAsync(Guid projectId, Guid storyOutlineId, CancellationToken ct = default);
    Task<List<DraftExcludedFact>> GetDraftScopeExclusionsAsync(
        Guid projectId, Guid storyOutlineId, int limit, CancellationToken ct);
    Task<List<CanonFact>> GetLockedAsync(Guid projectId, CancellationToken ct = default);
    Task<List<CanonFact>> GetLockedByOutlineAsync(Guid projectId, Guid storyOutlineId, CancellationToken ct = default);
    Task<CanonFact?> GetByIdAsync(Guid projectId, Guid id, CancellationToken ct = default);
    Task<CanonFact?> GetByKeyAsync(Guid projectId, string factType, string factKey, CancellationToken ct = default);
    Task<CanonFact?> GetByKeyAsync(Guid projectId, Guid storyOutlineId, string factType, string factKey, CancellationToken ct = default);
    Task<CanonFact> AddAsync(CanonFact fact, CancellationToken ct = default);
    Task UpdateAsync(CanonFact fact, CancellationToken ct = default);
    Task DeleteAsync(Guid projectId, Guid id, CancellationToken ct = default);
}

public sealed record DraftExcludedFact(Guid Id, string FactType, string FactKey, bool OtherOutline);
