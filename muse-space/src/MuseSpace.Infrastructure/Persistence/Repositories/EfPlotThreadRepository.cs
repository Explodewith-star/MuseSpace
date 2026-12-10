using Microsoft.EntityFrameworkCore;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;

namespace MuseSpace.Infrastructure.Persistence.Repositories;

public sealed class EfPlotThreadRepository : IPlotThreadRepository
{
    private readonly MuseSpaceDbContext _db;
    public EfPlotThreadRepository(MuseSpaceDbContext db) => _db = db;

    public async Task<List<PlotThread>> GetByProjectAsync(Guid projectId, CancellationToken ct = default)
        => await _db.PlotThreads.AsNoTracking()
            .Where(t => t.StoryProjectId == projectId)
            .OrderByDescending(t => t.UpdatedAt)
            .ToListAsync(ct);

    public Task<PlotThread?> GetByIdAsync(Guid projectId, Guid id, CancellationToken ct = default)
        => _db.PlotThreads.FirstOrDefaultAsync(t => t.StoryProjectId == projectId && t.Id == id, ct);

    public async Task<PlotThread> AddAsync(PlotThread thread, CancellationToken ct = default)
    {
        thread.CreatedAt = thread.UpdatedAt = DateTime.UtcNow;
        _db.PlotThreads.Add(thread);
        await _db.SaveChangesAsync(ct);
        return thread;
    }

    public async Task UpdateAsync(PlotThread thread, CancellationToken ct = default)
    {
        thread.UpdatedAt = DateTime.UtcNow;
        _db.PlotThreads.Update(thread);
        await _db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid projectId, Guid id, CancellationToken ct = default)
    {
        var item = await _db.PlotThreads.FirstOrDefaultAsync(
            t => t.StoryProjectId == projectId && t.Id == id, ct);
        if (item is null) return;
        _db.PlotThreads.Remove(item);
        await _db.SaveChangesAsync(ct);
    }

    /// <inheritdoc/>
    public Task<List<PlotThread>> GetVisibleToOutlineAsync(
        Guid projectId,
        Guid outlineId,
        Guid? chainId,
        CancellationToken ct = default) =>
        VisibleToOutline(projectId, outlineId, chainId).OrderByDescending(t => t.UpdatedAt).ToListAsync(ct);

    public Task<List<DraftExcludedPlotThread>> GetDraftScopeExclusionsAsync(
        Guid projectId, Guid outlineId, Guid? chainId, int limit, CancellationToken ct)
    {
        var visible = VisibleToOutline(projectId, outlineId, chainId);
        return _db.PlotThreads.AsNoTracking()
            .Where(t => t.StoryProjectId == projectId && !visible.Any(item => item.Id == t.Id))
            .OrderByDescending(t => t.UpdatedAt).ThenBy(t => t.Id)
            .Take(limit)
            .Select(t => new DraftExcludedPlotThread(t.Id, t.Title, t.Status, t.Visibility))
            .ToListAsync(ct);
    }

    private IQueryable<PlotThread> VisibleToOutline(Guid projectId, Guid outlineId, Guid? chainId) =>
        _db.PlotThreads.AsNoTracking()
            .Where(t => t.StoryProjectId == projectId
                // 忽略已回收/废弃的伏笔
                && t.Status != ForeshadowingStatus.PaidOff
                && t.Status != ForeshadowingStatus.Abandoned
                && (
                    // Project 级：全项目可见
                    t.Visibility == PlotThreadVisibility.Project
                    // Chain 级：仅当当前大纲属于某条故事链时，且 ChainId 一致才可见
                    // （chainId == null 表示查询大纲无故事链，不展示其他链的伏笔）
                    || (t.Visibility == PlotThreadVisibility.Chain
                        && chainId != null
                        && (t.ChainId == null || t.ChainId == chainId))
                    // ThisOutline 级：仅限埋设批次
                    || (t.Visibility == PlotThreadVisibility.ThisOutline && t.OutlineId == outlineId)
                    // 历史数据无 Visibility 字段（OutlineId/ChainId 均为 null）：视同 Project 级，不过滤
                    || (t.OutlineId == null && t.ChainId == null)
                ));
}

