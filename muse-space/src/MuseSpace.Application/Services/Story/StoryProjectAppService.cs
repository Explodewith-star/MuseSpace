using Mapster;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Contracts.Story;
using MuseSpace.Domain.Entities;

namespace MuseSpace.Application.Services.Story;

public sealed class StoryProjectAppService
{
    private readonly IStoryProjectRepository _repository;

    public StoryProjectAppService(IStoryProjectRepository repository)
        => _repository = repository;

    public async Task<StoryProjectResponse> CreateAsync(CreateStoryProjectRequest request, Guid? userId, CancellationToken cancellationToken = default)
    {
        var project = request.Adapt<StoryProject>();
        if (project.OutlineType == "直线番外") project.OutlineType = "支线番外";
        project.Id = Guid.NewGuid();
        project.UserId = userId;
        project.CreatedAt = DateTime.UtcNow;
        project.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveAsync(project, cancellationToken);
        return project.Adapt<StoryProjectResponse>();
    }

    public async Task<StoryProjectResponse?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var project = await _repository.GetByIdAsync(id, cancellationToken);
        return project?.Adapt<StoryProjectResponse>();
    }

    public async Task<StoryProjectResponse?> UpdateAsync(Guid id, UpdateStoryProjectRequest request, CancellationToken cancellationToken = default)
    {
        var project = await _repository.GetByIdAsync(id, cancellationToken);
        if (project is null) return null;
        if (!string.IsNullOrWhiteSpace(request.Name)) project.Name = request.Name.Trim();
        if (request.Description is not null) project.Description = request.Description.Trim();
        if (request.Genre is not null) project.Genre = request.Genre.Trim();
        if (request.NarrativePerspective is not null) project.NarrativePerspective = request.NarrativePerspective.Trim();
        if (request.OutlineType is not null)
            project.OutlineType = request.OutlineType.Trim() == "直线番外" ? "支线番外" : request.OutlineType.Trim();
        project.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveAsync(project, cancellationToken);
        return project.Adapt<StoryProjectResponse>();
    }

    public async Task<List<StoryProjectResponse>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        var projects = await _repository.GetAllAsync(cancellationToken);
        return projects.Adapt<List<StoryProjectResponse>>();
    }

    public async Task<List<StoryProjectResponse>> GetByUserIdAsync(Guid? userId, CancellationToken cancellationToken = default)
    {
        var projects = await _repository.GetByUserIdAsync(userId, cancellationToken);
        return projects.Adapt<List<StoryProjectResponse>>();
    }
}
