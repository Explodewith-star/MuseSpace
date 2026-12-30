using Microsoft.AspNetCore.Mvc;
using MuseSpace.Api.Authorization;
using MuseSpace.Api.Services;
using MuseSpace.Application.Abstractions.Export;
using MuseSpace.Contracts.Common;
using MuseSpace.Contracts.Export;
using MuseSpace.Infrastructure.Persistence;

namespace MuseSpace.Api.Controllers;

/// <summary>
/// 项目导出（章节聚合 → md / txt）。仅同步内存内拼接，不入队。
/// </summary>
[ApiController]
[Route("api/projects/{projectId:guid}/export")]
[ProjectAccess]
public sealed class ProjectExportController(IChapterExportService exportService, MuseSpaceDbContext db,
    IConfiguration configuration, IWebHostEnvironment host) : ControllerBase
{
    /// <summary>
    /// 导出章节为 md / txt。返回 file stream。
    /// 查询参数：
    ///   format=md|txt，默认 md
    ///   from=起始章号（含），可省
    ///   to=结束章号（含），可省
    ///   storyOutlineId=目标大纲 ID，可省
    ///   chapterId=单章 ID，可省
    ///   onlyFinal=true|false，默认 true
    ///   includeDraft=true|false（仅 onlyFinal=false 时生效），默认 false
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Export(
        Guid projectId,
        [FromQuery] string? format,
        [FromQuery(Name = "from")] int? fromNumber,
        [FromQuery(Name = "to")] int? toNumber,
        [FromQuery] Guid? storyOutlineId,
        [FromQuery] Guid? chapterId,
        [FromQuery] bool onlyFinal = true,
        [FromQuery(Name = "includeDraft")] bool includeDraft = false,
        [FromQuery] bool preview = false,
        [FromQuery] string? previewVersion = null,
        CancellationToken cancellationToken = default)
    {
        var fmt = ParseFormat(format);
        if (fmt is null)
        {
            return BadRequest(ApiResponse<string>.Fail("不支持的导出格式，仅支持 md / txt"));
        }

        if (fromNumber is not null && toNumber is not null && fromNumber > toNumber)
        {
            return BadRequest(ApiResponse<string>.Fail("起始章号不能大于结束章号"));
        }

        var options = new ChapterExportOptions
        {
            Format = fmt.Value,
            StoryOutlineId = storyOutlineId,
            ChapterId = chapterId,
            FromNumber = fromNumber,
            ToNumber = toNumber,
            OnlyFinal = onlyFinal,
            IncludeDraftFallback = includeDraft,
        };

        AdoptedChapterExport? selection = null;
        if (ProtectedAuthorAdmission.IsHost(host.EnvironmentName))
        {
            if (chapterId is not Guid selectedChapter)
                return Conflict(ApiResponse<string>.Fail("此私有入口仅允许导出当前获准的单章采用版。"));
            var manuscripts = new ProtectedAuthorManuscriptController(db, configuration, host)
            {
                ControllerContext = ControllerContext
            };
            var read = await manuscripts.ReadForExport(projectId, selectedChapter, cancellationToken);
            if (read.Result is not OkObjectResult
                {
                    Value: ApiResponse<ProtectedAuthorManuscriptController.Manuscript>
                        { Data: { Version: { } version, Adoption: { } adopted } }
                })
                return read.Result ?? Conflict(ApiResponse<string>.Fail("当前采用版本待核，无法导出。"));
            selection = new(selectedChapter, adopted.Id, version.Content);
        }

        var result = await exportService.ExportAsync(projectId, options, cancellationToken, selection);
        if (result is null)
        {
            return NotFound(ApiResponse<string>.Fail("项目不存在"));
        }

        if (preview)
            return Ok(ApiResponse<ChapterExportPreview>.Ok(result.Preview!));

        if (previewVersion is not null && previewVersion != result.Preview?.Version)
            return Conflict(ApiResponse<string>.Fail("章节内容或范围已变化，请重新确认导出预览。"));

        if (result.ChapterCount == 0)
        {
            return BadRequest(ApiResponse<string>.Fail("该范围内没有可导出的章节"));
        }

        // 用 RFC 5987 编码避免中文文件名乱码
        var encodedFileName = Uri.EscapeDataString(result.FileName);
        Response.Headers["Content-Disposition"] =
            $"attachment; filename=\"{encodedFileName}\"; filename*=UTF-8''{encodedFileName}";

        return File(result.Content, result.ContentType);
    }

    private static ChapterExportFormat? ParseFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format)) return ChapterExportFormat.Markdown;
        return format.Trim().ToLowerInvariant() switch
        {
            "md" or "markdown" => ChapterExportFormat.Markdown,
            "txt" or "text" or "plain" => ChapterExportFormat.PlainText,
            _ => null,
        };
    }
}
