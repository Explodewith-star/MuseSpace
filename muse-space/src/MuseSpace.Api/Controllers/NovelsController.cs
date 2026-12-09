using System.Security.Cryptography;
using Hangfire;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuseSpace.Api.Authorization;
using MuseSpace.Application.Abstractions.Repositories;
using MuseSpace.Application.Abstractions.Storage;
using MuseSpace.Contracts.Common;
using MuseSpace.Contracts.Novels;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Jobs;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

[ApiController]
[Route("api/projects/{projectId:guid}/novels")]
public sealed class NovelsController : ControllerBase
{
    private const long MaxFileBytes = 50 * 1024 * 1024;
    private const long MaxRequestBytes = 52 * 1024 * 1024;
    private readonly INovelRepository _novelRepo;
    private readonly IAgentSuggestionRepository _suggestionRepo;
    private readonly IStorageService _storage;
    private readonly MuseSpaceDbContext _db;
    private readonly ILogger<NovelsController> _logger;

    public NovelsController(
        INovelRepository novelRepo,
        IAgentSuggestionRepository suggestionRepo,
        IStorageService storage,
        MuseSpaceDbContext db,
        ILogger<NovelsController> logger)
    {
        _novelRepo = novelRepo;
        _suggestionRepo = suggestionRepo;
        _storage = storage;
        _db = db;
        _logger = logger;
    }

    /// <summary>列出项目下所有已导入的小说</summary>
    [HttpGet]
    public async Task<ActionResult<ApiResponse<List<NovelResponse>>>> List(Guid projectId, CancellationToken ct)
    {
        var novels = await _novelRepo.GetByProjectAsync(projectId, ct);
        return Ok(ApiResponse<List<NovelResponse>>.Ok(novels.Select(ToResponse).ToList()));
    }

    /// <summary>上传并导入小说文件（支持 .txt / .md）</summary>
    [HttpPost]
    [ProjectAccess]
    [RequestSizeLimit(MaxRequestBytes)]
    public async Task<IActionResult> Upload(
        Guid projectId,
        IFormFile file,
        [FromQuery] string? title,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { message = "No file uploaded." });

        if (file.Length > MaxFileBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                ApiResponse<NovelResponse>.Fail("原著文件过大，单文件上限为 50 MiB。"));

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext is not ".txt" and not ".md")
            return BadRequest(new { message = "Only .txt and .md files are supported." });

        // IFormFile 已由框架缓冲，可直接读流计算摘要并保存，避免再创建整本原著的内存副本。
        await using (var stream = file.OpenReadStream())
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var projects = await _db.Database.SqlQuery<Guid>($"""
                SELECT "Id" FROM public.story_projects WHERE "Id" = {projectId} FOR NO KEY UPDATE
                """).ToListAsync(ct);
            if (projects.Count == 0)
                return NotFound(ApiResponse<NovelResponse>.Fail("Project not found"));

            var existing = await _novelRepo.GetByProjectAndHashAsync(projectId, hash, ct);
            if (existing is not null)
                return Conflict(ApiResponse<NovelResponse>.Fail("This file has already been imported for this project."));

            var novelId = Guid.NewGuid();
            var fileKey = $"raw/{novelId}{ext}";

            var novel = new Novel
            {
                Id = novelId,
                StoryProjectId = projectId,
                Title = title ?? Path.GetFileNameWithoutExtension(file.FileName),
                FileName = file.FileName,
                FileKey = fileKey,
                StorageId = _storage.StorageId,
                FileHash = hash,
                FileSize = file.Length,
                Status = NovelStatus.Pending,
                ProgressDone = 0,
                ProgressTotal = 0,
                LastError = null,
                StartedAt = null,
                FinishedAt = null,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            try
            {
                stream.Position = 0;
                await _storage.SaveAsync(fileKey, stream, ct);
                await _novelRepo.AddAsync(novel, ct);
            }
            catch
            {
                try
                {
                    await _storage.DeleteAsync(fileKey, CancellationToken.None);
                }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(cleanupError, "Could not remove incomplete upload {NovelId}", novelId);
                }
                throw;
            }
            await transaction.CommitAsync(ct);

            // Enqueue Hangfire job chain: Chunking → Embedding
            var jobId = BackgroundJob.Enqueue<ChunkNovelJob>(j => j.ExecuteAsync(novelId, null));
            BackgroundJob.ContinueJobWith<EmbedNovelJob>(jobId, j => j.ExecuteAsync(novelId, null));

            return Ok(ApiResponse<NovelResponse>.Ok(ToResponse(novel)));
        }
    }

    /// <summary>查询单个小说的导入状态（轮询 fallback）</summary>
    [HttpGet("{novelId:guid}/status")]
    public async Task<ActionResult<ApiResponse<NovelResponse>>> GetStatus(Guid projectId, Guid novelId, CancellationToken ct)
    {
        var novel = await _novelRepo.GetByIdAsync(novelId, ct);
        if (novel is null || novel.StoryProjectId != projectId)
            return NotFound(ApiResponse<NovelResponse>.Fail("Novel not found"));

        return Ok(ApiResponse<NovelResponse>.Ok(ToResponse(novel)));
    }

    /// <summary>删除小说及其切片、向量数据，以及本书产出的未应用建议</summary>
    [HttpDelete("{novelId:guid}")]
    [ProjectAccess]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(Guid projectId, Guid novelId, CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var novels = await _db.Database.SqlQuery<Guid>($"""
            SELECT "Id" FROM public.novels WHERE "Id" = {novelId} AND "StoryProjectId" = {projectId} FOR UPDATE
            """).ToListAsync(ct);
        if (novels.Count == 0)
            return NotFound(ApiResponse<bool>.Fail("Novel not found"));

        // 1. 清理本书产出的未应用建议（Applied 的已转为正式资产，保留）
        await _suggestionRepo.DeleteBySourceNovelIdAsync(novelId, ct);
        await _novelRepo.DeleteAsync(novelId, ct);
        await transaction.CommitAsync(ct);
        return Ok(ApiResponse<bool>.Ok(true));
    }

    private static NovelResponse ToResponse(Novel n) => new()
    {
        Id = n.Id,
        StoryProjectId = n.StoryProjectId,
        Title = n.Title,
        FileName = n.FileName,
        FileSize = n.FileSize,
        Status = n.Status.ToString(),
        TotalChunks = n.TotalChunks,
        ProgressDone = n.ProgressDone,
        ProgressTotal = n.ProgressTotal,
        LastError = n.LastError,
        StartedAt = n.StartedAt,
        FinishedAt = n.FinishedAt,
        CreatedAt = n.CreatedAt
    };
}
