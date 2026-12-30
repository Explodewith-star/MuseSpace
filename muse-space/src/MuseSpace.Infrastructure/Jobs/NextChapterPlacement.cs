using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
using MuseSpace.Domain.Enums;
using MuseSpace.Infrastructure.Persistence;
using MuseSpace.Infrastructure.Llm;

namespace MuseSpace.Infrastructure.Jobs;

/// <summary>Restricted private adapter behind the existing ordinary chapter-create product action.
/// It has no model, queue, adoption, or update operation.</summary>
public static class NextChapterPlacement
{
    public const int MaxRequestBytes = 32_768;
    public static readonly object ContextScope = new();

    public static void AssertMarkDirectory() => _ = MarkRoot();

    private static string MarkRoot()
    {
        var path = Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_PLACEMENT_MARKS");
        var proofs = Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_PUBLICATION_PROOFS");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(proofs) ||
            path == proofs || path.StartsWith(proofs + "/", StringComparison.Ordinal) ||
            proofs.StartsWith(path + "/", StringComparison.Ordinal))
            throw new LocalDotHoldException();
        LocalDotPhases.VerifyPrivateDirectory(path);
        return path;
    }

    private sealed record RolePlacementPin(Guid Owner,Guid Project,Guid Outline,int Number,Guid Chapter,Guid PreviousChapter,
        Guid PreviousTask,uint PreviousVersion,string PreviousFinalSha,Guid SelectionId);
    private static string RoleMark(Scope pin)=>RoleMark(pin.Project,pin.Outline,pin.Number);
    private static string RoleMark(Guid project,Guid outline,int number)=>Path.Combine(MarkRoot(),
        FormattableString.Invariant($"role-placement.{project:D}.{outline:D}.{number}.attempt"));
    public static async Task<bool> VerifyRoleChildAsync(MuseSpaceDbContext db,Guid owner,Guid project,Guid outline,
        Guid chapter,int number,CancellationToken ct)
    {
        if(number==1)return true;
        try
        {
            var mark=LocalDotPhases.Read<RolePlacementPin>(RoleMark(project,outline,number),8192);
            if(mark is null||mark.Owner!=owner||mark.Project!=project||mark.Outline!=outline||mark.Number!=number||mark.Chapter!=chapter)return false;
            var prev=await db.Chapters.AsNoTracking().SingleOrDefaultAsync(c=>c.StoryProjectId==project&&c.StoryOutlineId==outline&&c.Number==number-1,ct);
            return prev is not null&&prev.Id==mark.PreviousChapter&&prev.LastDraftTaskId==mark.PreviousTask&&prev.Version==mark.PreviousVersion&&
                prev.FinalText is {Length:>0} body&&ChapterStoryText.Fingerprint(body)==mark.PreviousFinalSha&&
                await StagedDerivedPublication.ReadRoleSelectionIdAsync(db,owner,project,outline,prev.Id,ct)==mark.SelectionId;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or LocalDotHoldException or JsonException or InvalidOperationException){return false;}
    }
    public static bool MatchesRoleRequest(Scope pin,RoleNextPlacementRequest req) =>
        req.ExpectedSelectionId!=Guid.Empty&&req.ExpectedTaskId==pin.PreviousTask&&req.ExpectedChapterVersion==pin.PreviousVersion&&
        string.Equals(req.ExpectedDraftHash,pin.PreviousFinalSha,StringComparison.OrdinalIgnoreCase)&&
        MatchesPlan(pin,new CreateChapterRequest{Number=pin.Number,StoryOutlineId=pin.Outline,Title=req.Title,Goal=req.Goal,Summary=req.Summary});
    public static bool AcceptsRoleWire(JsonElement value,Scope pin)
    {
        if(value.ValueKind!=JsonValueKind.Object)return false;
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in value.EnumerateObject())if(!names.Add(p.Name))return false;
        if(!names.SetEquals(new[]{"expectedTaskId","expectedChapterVersion","expectedDraftHash","expectedSelectionId","title","goal","summary"}))return false;
        try{return value.Deserialize<RoleNextPlacementRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) is { } req&&MatchesRoleRequest(pin,req);}
        catch(JsonException){return false;}
    }
    internal static void ReservePlacement(Scope pin)
    {
        var file = Path.Combine(MarkRoot(), FormattableString.Invariant(
            $"placement.{pin.Project:D}.{pin.Outline:D}.{pin.Number}.attempt"));
        // Closed permanently for this project/outline/number, even if the DB outcome becomes unknown.
        LocalDotPhases.Publish(file, JsonSerializer.SerializeToUtf8Bytes(new
        {
            pin.Owner, pin.Project, pin.Outline, pin.Number, pin.PreviousChapter, pin.PreviousTask, pin.PreviousVersion,
            pin.PreviousFinalSha, pin.TitleSha, pin.GoalSha, pin.SummarySha, pendingOrUnknown = true,
        }));
    }
    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal)
        { "number", "storyOutlineId", "title", "goal", "summary" };

    public sealed record Scope(Guid Owner, Guid Project, Guid Outline, Guid PreviousChapter, Guid PreviousTask,
        int Number, uint PreviousVersion, string PreviousFinalSha, string TitleSha, string GoalSha, string SummarySha,
        string DatabaseRole, string DatabaseName, DateTimeOffset ExpiresUtc);

    public static Scope? ReadScope(bool enabled, Func<string, string?> get, DateTimeOffset now)
    {
        if (!enabled) return null;
        Guid Id(string n) => Guid.TryParseExact(get(n), "D", out var id) && id != Guid.Empty
            ? id : throw new InvalidOperationException("Invalid placement id.");
        string Sha(string n) => get(n) is { Length: 64 } v && v.All(Uri.IsHexDigit)
            ? v.ToUpperInvariant() : throw new InvalidOperationException("Invalid placement hash pin.");
        string Identifier(string n) => get(n) is { Length: > 0 and <= 63 } v
            && v.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? v
                : throw new InvalidOperationException("Invalid private database pin.");
        var expiry = get("ExpiresUtc");
        if (!int.TryParse(get("Number"), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number is < 2 or > 8
            || !uint.TryParse(get("PreviousVersion"), NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version == 0
            || expiry is null || !expiry.EndsWith('Z')
            || !DateTimeOffset.TryParse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until)
            || until <= now || until > now.AddMinutes(10))
            throw new InvalidOperationException("Invalid bounded placement window.");
        return new(Id("Owner"), Id("Project"), Id("Outline"), Id("PreviousChapter"), Id("PreviousTask"),
            number, version, Sha("PreviousFinalSha256"), Sha("TitleSha256"), Sha("GoalSha256"), Sha("SummarySha256"),
            Identifier("DatabaseRole"), Identifier("DatabaseName"), until);
    }

    internal static bool MatchesPlan(Scope p, CreateChapterRequest? request) => request is not null
        && request.Number == p.Number && request.StoryOutlineId == p.Outline
        && Field(request.Title, 500, p.TitleSha) && Field(request.Goal, 8000, p.GoalSha) && Field(request.Summary, 16000, p.SummarySha)
        && request.Conflict is null && request.EmotionCurve is null && request.KeyCharacterIds is null
        && request.MustIncludePoints is null && request.AllowedRevealLevel is null;

    private static bool Field(string? v, int maximum, string pin) =>
        v is { Length: > 0 } && v.Length <= maximum && !string.IsNullOrWhiteSpace(v) && !v.Contains((char)0)
        && ChapterStoryText.Fingerprint(v) == pin;

    // Used before the existing Create DTO binder. The exact original bytes are then returned to the normal product binder.
    public static bool AcceptsWire(JsonElement value, Scope pin)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!Keys.Contains(property.Name) || !names.Add(property.Name)) return false;
        if (!names.SetEquals(Keys) || value.GetProperty("number").ValueKind != JsonValueKind.Number
            || !value.GetProperty("number").TryGetInt32(out var n)
            || value.GetProperty("storyOutlineId").ValueKind != JsonValueKind.String
            || !value.GetProperty("storyOutlineId").TryGetGuid(out var o)) return false;
        string? Get(string name)
        {
            var x = value.GetProperty(name);
            return x.ValueKind == JsonValueKind.String ? x.GetString() : null;
        }
        return MatchesPlan(pin, new CreateChapterRequest
        {
            Number = n, StoryOutlineId = o, Title = Get("title"), Goal = Get("goal"), Summary = Get("summary"),
        });
    }

    public static async Task<ChapterResponse?> PlaceAsync(MuseSpaceDbContext db, Scope pin, Guid owner,
        Guid project, CreateChapterRequest request, CancellationToken ct, Guid? roleSelection=null,bool nativeRole=false)
    {
        var roleLane=roleSelection is not null;
        if(nativeRole&&(!roleLane||!NativeFirstCaseApproval.IsRoleAdmission(owner,project,pin.Outline,pin.PreviousChapter,pin.Number-1)))return null;
        if(roleLane&&!nativeRole&&!LocalIdentityPolicyPin.RoleLifecycleMatches(owner,project,pin.Outline))return null;
        if (owner != pin.Owner || project != pin.Project || DateTimeOffset.UtcNow >= pin.ExpiresUtc || !MatchesPlan(pin, request))
            return null;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // Check the role used by the actual transaction. Runtime must not have inherited rights or any chapter update.
        var role = await db.Database.SqlQuery<string>($"""
            SELECT current_user::text AS "Value" WHERE current_database()={pin.DatabaseName} AND session_user=current_user
            AND inet_server_addr()=inet '127.0.0.1'
            AND EXISTS (SELECT 1 FROM pg_roles r WHERE r.rolname=current_user AND NOT
                (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
                AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid))
            AND EXISTS (SELECT 1 FROM pg_database d WHERE d.datname=current_database()
                AND NOT pg_has_role(current_user,d.datdba,'MEMBER'))
            AND NOT (has_database_privilege(current_database(),'CREATE,TEMP') OR
                EXISTS (SELECT 1 FROM pg_namespace n WHERE n.nspname IN ('public','hangfire','memory')
                    AND (has_schema_privilege(n.oid,'CREATE') OR pg_has_role(current_user,n.nspowner,'MEMBER'))))
            AND NOT (has_table_privilege('public.chapters','INSERT,UPDATE,DELETE,TRUNCATE')
                OR has_any_column_privilege('public.chapters','UPDATE'))
            AND NOT EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid='public.chapters'::regclass
                AND a.attnum>0 AND NOT a.attisdropped
                AND has_column_privilege(a.attrelid,a.attnum,'INSERT') IS DISTINCT FROM
                    (a.attname IN ('Id','StoryProjectId','StoryOutlineId','Number','Title','Goal','Summary','Status','KeyCharacterIds','MustIncludePoints') OR ({roleLane} AND a.attname IN ('IdentityPolicyJson','IdentityPolicyStale'))))
            AND NOT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE c.relkind IN ('r','p','f') AND n.nspname IN ('public','hangfire','memory')
                    AND c.oid <> 'public.chapters'::regclass AND
                    (has_table_privilege(c.oid,'INSERT,UPDATE,DELETE,TRUNCATE') OR has_any_column_privilege(c.oid,'INSERT,UPDATE')))
            AND NOT EXISTS (SELECT 1 FROM pg_trigger t WHERE t.tgrelid='public.chapters'::regclass
                AND NOT t.tgisinternal AND t.tgenabled <> 'D')
            AND EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid='public.chapters'::regclass
                AND i.indisunique AND i.indisvalid AND i.indisready AND i.indimmediate AND i.indnkeyatts=2 AND i.indpred IS NULL
                AND pg_get_indexdef(i.indexrelid,1,false)='"StoryOutlineId"'
                AND pg_get_indexdef(i.indexrelid,2,false)='"Number"')
            """).SingleOrDefaultAsync(ct);
        if (role != pin.DatabaseRole) return null;

        var outline = await (from o in db.StoryOutlines.AsNoTracking()
             join p in db.StoryProjects.AsNoTracking() on o.StoryProjectId equals p.Id
             where p.Id == project && p.UserId == owner && o.Id == pin.Outline
                    && o.Mode == GenerationMode.Original && o.PreviousOutlineId == null && o.SourceNovelId == null
             select o.Id).SingleOrDefaultAsync(ct);
        if (outline != pin.Outline ||
            await db.StoryOutlines.AsNoTracking().CountAsync(o => o.StoryProjectId == project, ct) != 1) return null;

        var before = await db.Chapters.AsNoTracking().Where(c => c.StoryProjectId == project)
            .OrderBy(c => c.Number).ToListAsync(ct);
        if (before.Count != pin.Number - 1) return null;
        for (var i = 0; i < before.Count; i++)
        {
            var c = before[i];
            if (c.StoryOutlineId != pin.Outline || c.Number != i + 1 ||
                !await StagedDerivedPublication.IsSelectedAsync(db, owner, project, pin.Outline, c.Id, ct))
                return null;
        }
        var previous = before[^1];
        if (previous.Id != pin.PreviousChapter || previous.LastDraftTaskId != pin.PreviousTask
            || previous.Version != pin.PreviousVersion || string.IsNullOrWhiteSpace(previous.FinalText)
            || ChapterStoryText.Fingerprint(previous.FinalText) != pin.PreviousFinalSha
            || DateTimeOffset.UtcNow >= pin.ExpiresUtc) return null;

        var id = Guid.NewGuid();
        ChapterIdentityPolicy? inherited=null;
        if(roleLane)
        {
            if(ChapterIdentityPolicy.Read(previous.IdentityPolicyJson) is not {Version:2} p||
                await StagedDerivedPublication.ReadRoleSelectionIdAsync(db,owner,project,pin.Outline,previous.Id,ct)!=roleSelection) return null;
            inherited=new ChapterIdentityPolicy(2,p.Characters.Select(c=>c with {Required=false}).ToArray(),[],[]){RoleActions=[]};
            var mark=new RolePlacementPin(owner,project,pin.Outline,pin.Number,id,previous.Id,pin.PreviousTask,pin.PreviousVersion,pin.PreviousFinalSha,roleSelection!.Value);
            LocalDotPhases.Publish(RoleMark(pin),JsonSerializer.SerializeToUtf8Bytes(mark,new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        else if(ChapterIdentityPolicy.Read(previous.IdentityPolicyJson)?.Version==2) return null;
        ReservePlacement(pin);

        // Use exactly the permitted columns and empty lists. Neither a broad EF Save nor any legacy default outline creation runs.
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.Transaction = tx.GetDbTransaction();
        cmd.CommandText = """
            INSERT INTO public.chapters ("Id","StoryProjectId","StoryOutlineId","Number","Title","Goal","Summary","Status","KeyCharacterIds","MustIncludePoints")
            VALUES (@id,@project,@outline,@number,@title,@goal,@summary,@status,ARRAY[]::uuid[],ARRAY[]::text[])
            RETURNING "Id", xmin, "Status", "DraftText", "FinalText", "DraftSummary", "LastDraftTaskId", "ContractSnapshot"
            """;
        if(roleLane)
            cmd.CommandText = """
            INSERT INTO public.chapters ("Id","StoryProjectId","StoryOutlineId","Number","Title","Goal","Summary","Status","KeyCharacterIds","MustIncludePoints","IdentityPolicyJson","IdentityPolicyStale")
            VALUES (@id,@project,@outline,@number,@title,@goal,@summary,@status,ARRAY[]::uuid[],ARRAY[]::text[],@identity,true)
            RETURNING "Id", xmin, "Status", "DraftText", "FinalText", "DraftSummary", "LastDraftTaskId", "ContractSnapshot"
            """;
        void Bind(string name, object value)
        {
            var p = cmd.CreateParameter(); p.ParameterName = name; p.Value = value; cmd.Parameters.Add(p);
        }
        if(inherited is not null)Bind("identity",ChapterIdentityPolicy.Serialize(inherited));
        Bind("id", id); Bind("project", project); Bind("outline", pin.Outline); Bind("number", pin.Number);
        Bind("title", request.Title!); Bind("goal", request.Goal!); Bind("summary", request.Summary!);
        Bind("status", (int)ChapterStatus.Planned);
        uint version;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct) || reader.GetGuid(0) != id || reader.GetInt32(2) != (int)ChapterStatus.Planned
                || !Enumerable.Range(3, 5).All(reader.IsDBNull)) return null;
            version = reader.GetFieldValue<uint>(1);
            if (version == 0 || await reader.ReadAsync(ct)) return null;
        }

        if (DateTimeOffset.UtcNow >= pin.ExpiresUtc) return null;
        await tx.CommitAsync(ct);
        return new ChapterResponse { Id = id, StoryProjectId = project, StoryOutlineId = pin.Outline,
            Number = pin.Number, Title = request.Title, Goal = request.Goal, Summary = request.Summary,
            Status = (int)ChapterStatus.Planned, AdoptionVersion = version,
            RoleContinuationEnabled=roleLane,FirstCaseNativeDraft=nativeRole,FirstCaseNativeRoleEvidence=nativeRole,IdentityPolicy=inherited,IdentityPolicyStale=roleLane,
            IdentityPolicySha256=inherited is null?null:ChapterIdentityPolicy.SHA(ChapterIdentityPolicy.Serialize(inherited)) };
    }
}
