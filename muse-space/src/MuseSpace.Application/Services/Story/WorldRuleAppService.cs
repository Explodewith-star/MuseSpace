using Mapster;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Contracts.WorldRules;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Application.Services.Story;

public sealed class WorldRuleAppService
{
    private readonly IWorldRuleRepository _repository;

    public WorldRuleAppService(IWorldRuleRepository repository)
        => _repository = repository;

    public async Task<WorldRuleResponse> CreateAsync(Guid projectId, CreateWorldRuleRequest request, CancellationToken cancellationToken = default)
    {
        var rule = request.Adapt<WorldRule>();
        rule.Id = Guid.NewGuid();
        rule.StoryProjectId = projectId;
        if (rule.RuleKind == "Truth") rule.WriterVisible = false; // 真相规则仅供评审
        await _repository.SaveAsync(projectId, rule, cancellationToken);
        return rule.Adapt<WorldRuleResponse>();
    }

    public async Task<List<WorldRuleResponse>> GetByProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var rules = await _repository.GetByProjectAsync(projectId, cancellationToken);
        return rules.Adapt<List<WorldRuleResponse>>();
    }

    public async Task<WorldRuleResponse?> GetByIdAsync(Guid projectId, Guid ruleId, CancellationToken cancellationToken = default)
    {
        var rule = await _repository.GetByIdAsync(projectId, ruleId, cancellationToken);
        return rule?.Adapt<WorldRuleResponse>();
    }

    public async Task<bool> DeleteAsync(Guid projectId, Guid ruleId, CancellationToken cancellationToken = default)
    {
        var existing = await _repository.GetByIdAsync(projectId, ruleId, cancellationToken);
        if (existing is null) return false;
        await _repository.DeleteAsync(projectId, ruleId, cancellationToken);
        return true;
    }

    public async Task<WorldRuleResponse?> UpdateAsync(Guid projectId, Guid ruleId, UpdateWorldRuleRequest request, CancellationToken cancellationToken = default)
    {
        var existing = await _repository.GetByIdAsync(projectId, ruleId, cancellationToken);
        if (existing is null) return null;

        if (request.Title is not null) existing.Title = request.Title;
        if (request.Description is not null) existing.Description = request.Description;
        if (request.Category is not null) existing.Category = request.Category;
        if (request.Priority.HasValue) existing.Priority = request.Priority.Value;
        if (request.IsHardConstraint.HasValue) existing.IsHardConstraint = request.IsHardConstraint.Value;
        if (request.WriterVisible.HasValue) existing.WriterVisible = request.WriterVisible.Value;
        if (request.RuleKind is not null) existing.RuleKind = request.RuleKind;
        if (request.Boundary is not null) existing.Boundary = request.Boundary;
        if (request.Exceptions is not null) existing.Exceptions = request.Exceptions;
        if (request.IsLocked.HasValue) existing.IsLocked = request.IsLocked.Value;
        if (request.ForbiddenPhrases is not null) existing.ForbiddenPhrases = request.ForbiddenPhrases;
        if (existing.RuleKind == "Truth") existing.WriterVisible = false;

        await _repository.SaveAsync(projectId, existing, cancellationToken);
        return existing.Adapt<WorldRuleResponse>();
    }
}
