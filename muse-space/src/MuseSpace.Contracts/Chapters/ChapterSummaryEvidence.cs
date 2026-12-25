using System.Text.Json;
using System.Text;

namespace MuseSpace.Contracts.Chapters;

/// <summary>Independent review of the immutable, rendered body/summary pair.
/// The deterministic checks establish exact citation coordinates and role-token provenance.
/// They cannot decide whether arbitrary Chinese prose logically entails a paraphrase: the existing
/// independent SummaryGround model must evaluate semantic support, including subject and time/state.
/// </summary>
public sealed record ChapterSummaryEvidenceTrace(string Protocol, string BodySha256, string SummarySha256,
    string? Reply, string? ReplySha256, bool Passed, string? Failure);

public static class ChapterSummaryEvidence
{
    public const string Protocol = "summary-evidence-v1";
    private const int MaxReviewChars = 100_000;
    private const int MaxClaims = 128;
    private const int MaxExcerpts = 12;
    private const int MaxQuoteChars = 2048;

    /// <summary>Used in addition to the existing role-token writer instructions, no new Writer wire format.</summary>
    public const string WriterInstruction = """
        【摘要事实来源约束 summary-evidence-v1】
        先完整写作本章 scene_segments，再只依据同次生成、实际可渲染的正文写 summary_segments。
        摘要不是大纲的缩写，也不是从作者素材提取事实。即使计划、身份/动作卡、前文或参考资料提到某事，
        若本章实际正文未明确写出或未明确证实，就不得作为本章摘要中的既成事实。
        每个关键事实（人物身份、行动主体、人数/群体、物件、状态、位置、先后或原因）都要能指出本章正文原字证据；
        不得把只有一人具备的身份扩大为两人/全体，不得以称谓、职责、工作牌推断未写出的身份。
        明确区分已着手准备、开始实施、已完成、尚未完成，以及猜测/计划/承诺；描述结尾实际状态，
        不把尚未张贴、尚未搬出等具体状态泛化成什么都没开始，不把准备动作当成任务完成。
        摘要中角色姓名/别名仍只用合法 role_id token。提交前逐事实自查；没有明确正文证据就缩小断言或删去；
        不要为了摘要自查补写材料中的未发生事实。独立摘要审查只收到本章正文及摘要，不接收规划证据。
        """;

    /// <summary>Validate one immutable original review receipt; never derive or overwrite summary prose.</summary>
    public static ChapterSummaryEvidenceTrace Evaluate(string? raw, string body, string summary,
        IReadOnlyList<ChapterRoleTokenProtocol.RenderedRoleSpan> bodySpans,
        IReadOnlyList<ChapterRoleTokenProtocol.RenderedRoleSpan> summarySpans)
    {
        var bodySha=ChapterIdentityPolicy.SHA(body);
        var summarySha=ChapterIdentityPolicy.SHA(summary);
        // Keep a bounded original receipt; oversized/missing results are explicit failures, not replacements.
        var recorded=raw is {Length:<=MaxReviewChars}?raw:null;
        ChapterSummaryEvidenceTrace Result(string? reason)=>new(Protocol,bodySha,summarySha,recorded,
            recorded is null?null:ChapterIdentityPolicy.SHA(recorded),reason is null,reason);
        if(recorded is null||string.IsNullOrWhiteSpace(recorded))return Result("SUMMARY_EVIDENCE_UNAVAILABLE");
        if(string.IsNullOrWhiteSpace(body)||string.IsNullOrWhiteSpace(summary))return Result("SUMMARY_EVIDENCE_SOURCE_EMPTY");
        try
        {
            using var doc=JsonDocument.Parse(recorded,new JsonDocumentOptions{MaxDepth=12});
            var root=doc.RootElement;
            if(!Keys(root,"protocol","accurate","claims")||
                root.GetProperty("protocol").ValueKind!=JsonValueKind.String||root.GetProperty("protocol").GetString()!=Protocol||
                root.GetProperty("accurate").ValueKind is not (JsonValueKind.True or JsonValueKind.False)||
                root.GetProperty("claims").ValueKind!=JsonValueKind.Array)
                return Result("SUMMARY_EVIDENCE_ENVELOPE");
            var claims=root.GetProperty("claims");
            // A genuinely negative semantic audit remains HOLD regardless of any candidate correction.
            if(!root.GetProperty("accurate").GetBoolean())return Result("SUMMARY_EVIDENCE_UNSUPPORTED");
            if(claims.GetArrayLength() is <1 or >MaxClaims)return Result("SUMMARY_EVIDENCE_COVERAGE");
            var cursor=0;
            var known=bodySpans.Select(s=>s.RoleId).ToHashSet(StringComparer.Ordinal);
            foreach(var claim in claims.EnumerateArray())
            {
                if(!Keys(claim,"summaryStartUtf16","summaryLengthUtf16","summaryQuote","roleIds","evidence","finding")||
                    claim.GetProperty("finding").ValueKind!=JsonValueKind.String||claim.GetProperty("finding").GetString()!="supported"||
                    !ExactSpan(claim,"summaryStartUtf16","summaryLengthUtf16","summaryQuote",summary,out var start,out var length))
                    return Result("SUMMARY_EVIDENCE_CLAIM");
                if(start!=cursor)return Result("SUMMARY_EVIDENCE_COVERAGE");
                cursor=start+length;
                var mentioned=summarySpans.Where(s=>s.StartUtf16<cursor&&s.StartUtf16+s.LengthUtf16>start).ToArray();
                // No claim may divide any rendered role token; declared IDs must include all explicit roles.
                if(mentioned.Any(s=>s.StartUtf16<start||s.StartUtf16+s.LengthUtf16>cursor))
                    return Result("SUMMARY_EVIDENCE_ROLE_SPLIT");
                var ids=claim.GetProperty("roleIds");
                if(ids.ValueKind!=JsonValueKind.Array||ids.GetArrayLength()>64)return Result("SUMMARY_EVIDENCE_ROLES");
                var declared=new HashSet<string>(StringComparer.Ordinal);
                foreach(var id in ids.EnumerateArray())
                    if(id.ValueKind!=JsonValueKind.String||id.GetString() is not string role||!known.Contains(role)||!declared.Add(role))
                        return Result("SUMMARY_EVIDENCE_ROLES");
                if(mentioned.Any(s=>!declared.Contains(s.RoleId)))return Result("SUMMARY_EVIDENCE_ROLE_MISSING");
                var refs=claim.GetProperty("evidence");
                if(refs.ValueKind!=JsonValueKind.Array||refs.GetArrayLength() is <1 or >MaxExcerpts)
                    return Result("SUMMARY_EVIDENCE_EXCERPTS");
                var seen=new HashSet<(int,int)>();
                var cited=new HashSet<string>(StringComparer.Ordinal);
                foreach(var reference in refs.EnumerateArray())
                {
                    if(!Keys(reference,"startUtf16","lengthUtf16","quote")||
                       !ExactSpan(reference,"startUtf16","lengthUtf16","quote",body,out var b,out var n)||
                       !seen.Add((b,n)))
                        return Result("SUMMARY_EVIDENCE_BODY_SPAN");
                    foreach(var token in bodySpans.Where(s=>s.StartUtf16>=b&&s.StartUtf16+s.LengthUtf16<=b+n))
                        cited.Add(token.RoleId);
                }
                // Name/alias spelling in an evidence quote is insufficient; only actual canonical body tokens count.
                if(!declared.IsSubsetOf(cited))return Result("SUMMARY_EVIDENCE_ROLE_UNCITED");
                // A claim that relies on identified character spans cannot label itself as actorless.
                // Incidental additional roles in citations are legal; semantic actor/subject entailment
                // is still established by the independent reviewer, not substring matching.
                if(declared.Count==0&&cited.Count>0)return Result("SUMMARY_EVIDENCE_ROLE_MISSING");
            }
            if(cursor!=summary.Length)return Result("SUMMARY_EVIDENCE_COVERAGE");
            return Result(null);
        }
        catch(JsonException){return Result("SUMMARY_EVIDENCE_ENVELOPE");}
        catch(InvalidOperationException){return Result("SUMMARY_EVIDENCE_ENVELOPE");}
    }

    public static bool ValidateTrace(ChapterDraftTraceResponse? trace, ChapterIdentityPolicy? policy)
    {
        if(trace?.SummaryEvidence is not {Passed:true} proof||trace.RequiredSummaryEvidenceProtocol!=Protocol||
            policy is not {Version:2}||
            trace.OriginalWriterReply is not { } raw||trace.OriginalDraft is not { } body||
            trace.OriginalRenderedSummary is not { } summary||trace.OriginalWriterProtocol!=ChapterRoleTokenProtocol.Version||
            trace.OriginalWriterReplySha256!=ChapterIdentityPolicy.SHA(raw)||
            trace.OriginalDraftSha256!=ChapterIdentityPolicy.SHA(body)||
            trace.OriginalRenderedDraftSha256!=trace.OriginalDraftSha256||
            trace.OriginalRenderedSummarySha256!=ChapterIdentityPolicy.SHA(summary)||
            trace.OriginalStructuredBody is not { } structured||trace.OriginalStructuredBodySha256!=ChapterIdentityPolicy.SHA(structured))
            return false;
        var render=ChapterRoleTokenProtocol.Render(raw,policy);
        return render is {Valid:true,BodySpans:not null,SummarySpans:not null}&&render.StructuredBody==structured&&
            render.SceneText==body&&render.Summary==summary&&
            Evaluate(proof.Reply,body,summary,render.BodySpans,render.SummarySpans)==proof;
    }

    // The tracker can check receipt identity before SQL even on a failed review.
    // This is not a replacement for ValidateTrace's role-token/semantic evidence contract.
    public static bool ReceiptBound(ChapterDraftTraceResponse trace)
    {
        if(trace.RequiredSummaryEvidenceProtocol is not (null or Protocol))return false;
        if(trace.SummaryEvidence is not { } proof)return true;
        return trace.RequiredSummaryEvidenceProtocol==Protocol&&proof.Protocol==Protocol&&trace.OriginalDraft is not null&&
            trace.OriginalRenderedSummary is not null&&proof.BodySha256==trace.OriginalDraftSha256&&
            proof.SummarySha256==trace.OriginalRenderedSummarySha256&&
            proof.Passed==(proof.Failure is null)&&(!proof.Passed||proof.Reply is not null)&&
            (proof.Reply is null?proof.ReplySha256 is null:proof.Reply is {Length:<=MaxReviewChars}&&
                ChapterIdentityPolicy.SHA(proof.Reply)==proof.ReplySha256);
    }

    private static bool Keys(JsonElement element,params string[] expected)
    {
        if(element.ValueKind!=JsonValueKind.Object)return false;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in element.EnumerateObject())
            if(!expected.Contains(property.Name,StringComparer.Ordinal)||!seen.Add(property.Name))return false;
        return seen.Count==expected.Length;
    }

    private static bool ExactSpan(JsonElement element,string startProperty,string lengthProperty,string quoteProperty,
        string text,out int start,out int length)
    {
        start=0;length=0;
        var a=element.GetProperty(startProperty);var b=element.GetProperty(lengthProperty);var q=element.GetProperty(quoteProperty);
        if(a.ValueKind!=JsonValueKind.Number||!a.TryGetInt32(out start)||b.ValueKind!=JsonValueKind.Number||
            !b.TryGetInt32(out length)||start<0||length<1||length>MaxQuoteChars||start>text.Length||
            length>text.Length-start||q.ValueKind!=JsonValueKind.String||q.GetString() is not string quote||
            quote.Length!=length||string.IsNullOrWhiteSpace(quote)||
            quote.EnumerateRunes().Any(r=>r.Value==0xfffd))return false;
        var end=start+length;
        return !(start>0&&char.IsLowSurrogate(text[start])&&char.IsHighSurrogate(text[start-1]))&&
               !(end<text.Length&&char.IsLowSurrogate(text[end])&&char.IsHighSurrogate(text[end-1]))&&
               text.AsSpan(start,length).SequenceEqual(quote.AsSpan());
    }
}
