using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;

namespace MuseSpace.Contracts.Chapters;

public sealed record ChapterCharacterIdentity([property:JsonRequired]string Name,[property:JsonRequired]string[] Aliases,[property:JsonRequired]string[] ForbiddenNames,[property:JsonRequired]bool Required)
{
    // No ID is accepted or serialized on a legacy v1 policy.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }
}
public sealed record ChapterIdentityRoleAction([property:JsonRequired]string Id,[property:JsonRequired]string ActorId,
    [property:JsonRequired]string Description,[property:JsonRequired]bool Required);
public sealed record ChapterIdentityPolicy([property:JsonRequired]int Version,[property:JsonRequired]ChapterCharacterIdentity[] Characters,[property:JsonRequired]string[] RequiredActions,[property:JsonRequired]string[] DeferredOrOptionalActions)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ChapterIdentityRoleAction[]? RoleActions { get; init; }
    private static readonly JsonSerializerOptions Wire=new(JsonSerializerDefaults.Web){Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow};
    public static bool Valid(ChapterIdentityPolicy? p)
    {
        if(p is not {Version:1 or 2,Characters:{Length:<=64},RequiredActions:{Length:<=32},DeferredOrOptionalActions:{Length:<=32}})return false;
        bool Name(string? s)=>s is {Length:>=1 and <=80} && s==s.Trim() && !s.Any(char.IsControl) && !s.EnumerateRunes().Any(r=>r.Value==0xFFFD) && !s.Contains('\uFFFD');
        bool Action(string? s)=>s is {Length:>=1 and <=500}&&s==s.Trim()&&!s.Any(char.IsControl);
        var all=new HashSet<string>(StringComparer.Ordinal); var forbidden=new HashSet<string>(StringComparer.Ordinal);
        foreach(var c in p.Characters)
        {
            if(c is null||!Name(c.Name)||c.Aliases is not {Length:<=12}||c.ForbiddenNames is not {Length:<=12}||
                !all.Add(c.Name)||c.Aliases.Any(a=>!Name(a)||!all.Add(a))||
                c.ForbiddenNames.Any(a=>!Name(a)||!forbidden.Add(a)))return false;
        }
        if(p.Version==1 && (p.RoleActions is not null||p.Characters.Any(c=>c.Id is not null)))return false;
        if(p.Version==2)
        {
            if(p.Characters.Length==0||p.RoleActions is not { Length:<=32 }||
               p.Characters.Any(c=>!OpaqueId(c.Id,'r'))||p.Characters.Select(c=>c.Id).Distinct(StringComparer.Ordinal).Count()!=p.Characters.Length)return false;
            var roles=p.Characters.ToDictionary(c=>c.Id!,StringComparer.Ordinal);
            var acts=new HashSet<string>(StringComparer.Ordinal);
            var descriptions=new HashSet<string>(p.RequiredActions.Concat(p.DeferredOrOptionalActions),StringComparer.Ordinal);
            foreach(var a in p.RoleActions)
                if(a is null||!OpaqueId(a.Id,'a')||!acts.Add(a.Id)||a.ActorId is null||
                   !roles.TryGetValue(a.ActorId,out var role)||!Action(a.Description)||!descriptions.Add(a.Description)||
                   a.Required&&!role.Required)return false;
            // Overlapping aliases for the SAME actor are allowed, distinct actors cannot share overlapping
            // spellings because free-text/identity provenance would be ambiguous.
            foreach(var x in p.Characters)
                foreach(var y in p.Characters.Where(c=>c.Id!=x.Id))
                    if(x.Aliases.Prepend(x.Name).Any(n=>y.Aliases.Prepend(y.Name).Any(m=>n.Contains(m,StringComparison.Ordinal)||m.Contains(n,StringComparison.Ordinal))))return false;
            if(all.Concat(forbidden).Any(ChapterRoleTokenProtocol.HasReservedMarker))return false;
        }
        return !all.Overlaps(forbidden)&& !all.Any(a=>forbidden.Any(f=>a.Contains(f,StringComparison.Ordinal)||f.Contains(a,StringComparison.Ordinal)))&&p.RequiredActions.All(Action)&&p.DeferredOrOptionalActions.All(Action)&&
            !p.RequiredActions.Intersect(p.DeferredOrOptionalActions,StringComparer.Ordinal).Any();
    }
    private static bool OpaqueId(string? id,char prefix)=>id is {Length:34}&&id[0]==prefix&&id[1]=='_'&&id[2..].All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public IEnumerable<string> RequiredRoleActionChecks()=> (RoleActions ?? []).Where(a=>a.Required)
        .Select(a=>$"动作 {a.Id} 必须由 {Characters.Single(c=>c.Id==a.ActorId).Name}（角色 {a.ActorId}）本人完成：{a.Description}；他人执行、仅在摘要中提及或只承诺未来执行不算完成。");
    public static string Serialize(ChapterIdentityPolicy p)=>Valid(p)?JsonSerializer.Serialize(p,Wire):throw new ArgumentException("INVALID_IDENTITY_POLICY");
    public static ChapterIdentityPolicy? Read(string? raw)
    {
        if(raw is null)return null;
        try{var p=JsonSerializer.Deserialize<ChapterIdentityPolicy>(raw,Wire);return Valid(p)&&Serialize(p!)==raw?p:null;}
        catch(JsonException){return null;}
    }
    public static string SHA(string canonical)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    public IEnumerable<string> RequiredIdentityChecks()=> Characters.Where(c=>c.Required).Select(c=>
        $"正文必须明确出现角色「{c.Name}」本人，并以实际姓名或批准别名（{string.Join("、",c.Aliases)}）识别其身份；地名、店名、标题、摘要或旁人同名不算本人出场。");
    public static IReadOnlyList<string> ValidateBody(ChapterIdentityPolicy policy,string body)
    {
        // Exact code-unit checks only. Never infer an unlisted person's identity or normalize manuscript characters.
        var issues=new List<string>();
        foreach(var c in policy.Characters)
        {
            if(c.Required&&!body.Contains(c.Name,StringComparison.Ordinal)&&!c.Aliases.Any(a=>body.Contains(a,StringComparison.Ordinal)))
                issues.Add("REQUIRED_IDENTITY_NOT_IN_BODY:"+c.Name);
            foreach(var f in c.ForbiddenNames)
                if(body.Contains(f,StringComparison.Ordinal))issues.Add("EXPLICIT_FORBIDDEN_IDENTITY_IN_BODY:"+f);
        }
        return issues;
    }
}
