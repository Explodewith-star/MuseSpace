using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuseSpace.Contracts.Chapters;

/// <summary>
/// Explicit author-confirmed first-chapter role protocol. No search/replace of prose is performed.
/// A role spelling has provenance only when rendered from a verified token. Arbitrary invented
/// people and semantic actor mistakes still require independent semantic/human review.
/// </summary>
public static partial class ChapterRoleTokenProtocol
{
    public const string Version = "identity-role-v1";
    private const int MaxParts = 2048;
    private const int MaxText = 100_000;
    public sealed record RenderedRoleSpan(string RoleId,int StartUtf16,int LengthUtf16);
    public sealed record Result(bool Valid, string? StructuredBody, string? SceneText, string? Summary, string? Error,
        IReadOnlyList<RenderedRoleSpan>? BodySpans=null, IReadOnlyList<RenderedRoleSpan>? SummarySpans=null);

    public static bool HasReservedMarker(string text) =>
        OpaqueMarker().IsMatch(text)||text.Contains("{{role",StringComparison.OrdinalIgnoreCase)||
        text.Contains("<role",StringComparison.OrdinalIgnoreCase)||text.Contains("role_id",StringComparison.Ordinal);
    [GeneratedRegex(@"(?:r|a)_[0-9A-Fa-f]{32}",RegexOptions.CultureInvariant)]
    private static partial Regex OpaqueMarker();

    public static string? ExactStructuredBody(string raw)
    {
        if(raw.Length>400_000)return null;
        try
        {
            using var doc=JsonDocument.Parse(raw,new JsonDocumentOptions{MaxDepth=12});
            if(doc.RootElement.ValueKind!=JsonValueKind.Object)return null;
            var slices=doc.RootElement.EnumerateObject().Where(x=>x.NameEquals("scene_segments")).ToArray();
            return slices.Length==1&&slices[0].Value.ValueKind==JsonValueKind.Array?slices[0].Value.GetRawText():null;
        }
        catch(JsonException){return null;}
    }

    /// <summary>The exact raw scene_segments JSON slice is returned even when strict rendering fails, if unambiguous.</summary>
    public static Result Render(string raw, ChapterIdentityPolicy policy)
    {
        if(policy.Version!=2||!ChapterIdentityPolicy.Valid(policy))return new(false,null,null,null,"INVALID_ROLE_CONTRACT");
        if(raw.Length>400_000)return new(false,null,null,null,"ROLE_ENVELOPE_TOO_LARGE");
        string? structured=null;
        try
        {
            using var doc=JsonDocument.Parse(raw,new JsonDocumentOptions{MaxDepth=12});
            var root=doc.RootElement;
            if(root.ValueKind==JsonValueKind.Object)
            {
                var slices=root.EnumerateObject().Where(x=>x.NameEquals("scene_segments")).ToArray();
                if(slices.Length==1&&slices[0].Value.ValueKind==JsonValueKind.Array)structured=slices[0].Value.GetRawText();
            }
            if(!ObjectKeys(root,"protocol","scene_segments","summary_segments","characters_appeared")||
               !root.TryGetProperty("protocol",out var version)||version.ValueKind!=JsonValueKind.String||version.GetString()!=Version)
                return new(false,structured,null,null,"ROLE_ENVELOPE_INVALID");
            var used=new HashSet<string>(StringComparer.Ordinal);
            var scene=RenderSegments(root.GetProperty("scene_segments"),policy,used);
            if(scene.Error is not null)return new(false,structured,null,null,scene.Error);
            if(policy.Characters.Any(x=>x.Required&&!used.Contains(x.Id!)))return new(false,structured,null,null,"REQUIRED_ROLE_NOT_TOKENIZED_IN_BODY");
            var appeared=root.GetProperty("characters_appeared");
            if(appeared.ValueKind!=JsonValueKind.Array||appeared.GetArrayLength()>64)return new(false,structured,null,null,"ROLE_APPEARANCE_LIST_INVALID");
            var observed=new HashSet<string>(StringComparer.Ordinal);
            foreach(var member in appeared.EnumerateArray())
                if(member.ValueKind!=JsonValueKind.String||member.GetString() is not string id||!observed.Add(id))
                    return new(false,structured,null,null,"ROLE_APPEARANCE_LIST_INVALID");
            if(!observed.SetEquals(used))return new(false,structured,null,null,"ROLE_APPEARANCE_LIST_MISMATCH");
            var summaryUsed=new HashSet<string>(StringComparer.Ordinal);
            var summary=RenderSegments(root.GetProperty("summary_segments"),policy,summaryUsed);
            if(summary.Error is not null)return new(false,structured,null,null,summary.Error);
            if(!summaryUsed.IsSubsetOf(used))return new(false,structured,null,null,"SUMMARY_ROLE_NOT_IN_BODY");
            return new(true,structured,scene.Text,summary.Text,null,scene.Spans,summary.Spans);
        }
        catch(JsonException){return new(false,structured,null,null,"ROLE_ENVELOPE_INVALID");}
        catch(InvalidOperationException){return new(false,structured,null,null,"ROLE_ENVELOPE_INVALID");}
        catch(KeyNotFoundException){return new(false,structured,null,null,"ROLE_ENVELOPE_INVALID");}
    }

    // All names/aliases in final text need an actual role-token span of the same actor. Inspect the
    // concatenated output to reject tricks which split a spelling or reserved marker between text parts.
    private static (string? Text,string? Error,IReadOnlyList<RenderedRoleSpan>? Spans) RenderSegments(JsonElement segments,ChapterIdentityPolicy policy,HashSet<string> used)
    {
        if(segments.ValueKind!=JsonValueKind.Array||segments.GetArrayLength() is <1 or >MaxParts)return (null,"ROLE_SEGMENTS_INVALID",null);
        var roles=policy.Characters.ToDictionary(c=>c.Id!,StringComparer.Ordinal);
        var output=new StringBuilder();
        var spans=new List<RenderedRoleSpan>();
        foreach(var part in segments.EnumerateArray())
        {
            if(ObjectKeys(part,"text"))
            {
                var v=part.GetProperty("text");
                if(v.ValueKind!=JsonValueKind.String||v.GetString() is not string text||text.Length==0||
                   text.EnumerateRunes().Any(r=>r.Value==0xfffd)||text.Any(c=>char.IsControl(c)&&c is not '\r' and not '\n' and not '\t'))
                    return (null,"ROLE_TEXT_INVALID",null);
                output.Append(text);
            }
            else if(ObjectKeys(part,"role_id","variant"))
            {
                var id=part.GetProperty("role_id");var selection=part.GetProperty("variant");
                if(id.ValueKind!=JsonValueKind.String||id.GetString() is not string key||!roles.TryGetValue(key,out var role)||
                   selection.ValueKind!=JsonValueKind.String||selection.GetString() is not string variant)
                    return (null,"ROLE_TOKEN_UNKNOWN",null);
                string spelling;
                if(variant=="canonical")spelling=role.Name;
                else if(variant.StartsWith("alias:",StringComparison.Ordinal)&&int.TryParse(variant[6..],NumberStyles.None,CultureInfo.InvariantCulture,out var i)&&
                    variant=="alias:"+i.ToString(CultureInfo.InvariantCulture)&&i>=0&&i<role.Aliases.Length)spelling=role.Aliases[i];
                else return (null,"ROLE_VARIANT_UNAUTHORIZED",null);
                spans.Add(new(key,output.Length,spelling.Length));used.Add(key);output.Append(spelling);
            }
            else return (null,"ROLE_SEGMENT_SHAPE_INVALID",null);
            if(output.Length>MaxText)return (null,"ROLE_TEXT_TOO_LARGE",null);
        }
        var result=output.ToString();
        if(string.IsNullOrWhiteSpace(result)||HasReservedMarker(result))return (null,"ROLE_MARKER_LEAK_OR_EMPTY",null);
        foreach(var role in policy.Characters)
        {
            if(role.ForbiddenNames.Any(n=>result.Contains(n,StringComparison.Ordinal)))return (null,"ROLE_FORBIDDEN_SPELLING",null);
            foreach(var name in role.Aliases.Prepend(role.Name))
            {
                for(var i=result.IndexOf(name,StringComparison.Ordinal);i>=0;i=result.IndexOf(name,i+1,StringComparison.Ordinal))
                    if(!spans.Any(s=>s.RoleId==role.Id&&i>=s.StartUtf16&&i+name.Length<=s.StartUtf16+s.LengthUtf16))
                        return (null,"ROLE_SPELLING_OUTSIDE_TOKEN",null);
            }
        }
        return (result,null,spans);
    }
    private static bool ObjectKeys(JsonElement value,params string[] expected)
    {
        if(value.ValueKind!=JsonValueKind.Object)return false;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in value.EnumerateObject())
            if(!expected.Contains(property.Name,StringComparer.Ordinal)||!seen.Add(property.Name))return false;
        return seen.Count==expected.Length;
    }
}
