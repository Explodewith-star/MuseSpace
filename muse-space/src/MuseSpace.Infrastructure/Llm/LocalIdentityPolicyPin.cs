using MuseSpace.Contracts.Chapters;
using MuseSpace.Domain.Entities;
namespace MuseSpace.Infrastructure.Llm;
public static class LocalIdentityPolicyPin
{
    public static bool RolePrototypeEnabled => LocalDotPhases.Enabled && !NativeFirstCaseApproval.IsConfigured &&
        Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_ROLE_TOKEN_V1")=="true";
    private static Guid? Pin(string key) => Guid.TryParseExact(Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_ROLE_LIFECYCLE_"+key),"D",out var id)&&id!=Guid.Empty?id:null;
    public static bool RoleLifecycleRequested => Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_ROLE_LIFECYCLE")=="true";
    public static bool RoleLifecycleEnabled => !NativeFirstCaseApproval.IsConfigured &&
        Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_ROLE_LIFECYCLE")=="true" &&
        Pin("OWNER") is not null && Pin("PROJECT") is not null && Pin("OUTLINE") is not null;
    public static bool RoleLifecycleMatches(Guid owner,Guid project,Guid outline) =>
        RoleLifecycleEnabled&&Pin("OWNER")==owner&&Pin("PROJECT")==project&&Pin("OUTLINE")==outline&&
        NativeFirstCaseApproval.PreparedIds(project).Outline!=outline;
    public static bool NativeRoleExecution(Guid project,Guid outline,Guid chapter,int number)
    {
        if(!NativeFirstCaseApproval.IsConfigured||!LocalDotPhases.Enabled||RoleLifecycleRequested)return false;
        try
        {
            var scope=LocalDotPhases.ReadScope();
            var a=NativeFirstCaseApproval.ReadConfigured(scope);
            return a.RoleProtocol&&a.Value.ProjectId==project&&a.Value.OutlineId==outline&&a.Value.ChapterId==chapter&&
                a.Value.ChapterNumber==number&&NativeFirstCaseApproval.PreparedIds(project)==(a.Value.BranchId,outline);
        }
        catch(LocalDotHoldException){return false;}
    }
    public static bool NativeRoleSetupMatches(Guid owner,Guid project,Guid outline,Guid chapter)
    {
        bool PinIs(string key,Guid expected)=>Guid.TryParseExact(Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_NATIVE_ROLE_SETUP_"+key),"D",out var id)&&id!=Guid.Empty&&id==expected;
        return !LocalDotPhases.Enabled&&!NativeFirstCaseApproval.IsConfigured&&!RoleLifecycleRequested&&NativeFirstCaseApproval.PreparedIds(project).Outline==outline&&
            Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_NATIVE_ROLE_SETUP")=="true"&&
            PinIs("OWNER",owner)&&PinIs("PROJECT",project)&&PinIs("OUTLINE",outline)&&PinIs("CHAPTER",chapter);
    }
    public static bool NativeRoleAuthority(Guid owner,Guid project,Guid outline,Guid chapter,int number)
        => NativeRoleSetupMatches(owner,project,outline,chapter)||
           NativeRoleExecution(project,outline,chapter,number)&&LocalDotPhases.ReadScope()?.Owner==owner||
           NativeFirstCaseApproval.IsRoleAdmission(owner,project,outline,chapter,number);
    public static bool RoleLifecycleExecution(Guid project,Guid outline,Guid chapter,int number)
    {
        if(NativeFirstCaseApproval.IsConfigured) return NativeRoleExecution(project,outline,chapter,number);
        if(!RoleLifecycleEnabled||!LocalDotPhases.Enabled) return false;
        var scope=LocalDotPhases.ReadScope();
        return scope is not null&&RoleLifecycleMatches(scope.Owner,project,outline)&&scope.Project==project&&scope.Outline==outline&&scope.Chapter==chapter&&scope.Number==number&&number is >=1 and <=8;
    }
    public static bool RoleWriterAllowed(Guid project,Guid outline,Guid chapter,int number,string? continuityPolicy) =>
        continuityPolicy==NativeFirstCaseApproval.Policy ? NativeRoleExecution(project,outline,chapter,number) :
        continuityPolicy is null&&RolePrototypeEnabled&&
            (RoleLifecycleExecution(project,outline,chapter,number)||!RoleLifecycleRequested&&number==1);
    public static bool SetupMatches(Guid owner,Guid project,Guid chapter) =>
        !LocalDotPhases.Enabled&&!NativeFirstCaseApproval.IsConfigured&&
        Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_ROLE_TOKEN_SETUP")=="true"&&
        Guid.TryParse(Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_ROLE_TOKEN_SETUP_OWNER"),out var scopedOwner)&&scopedOwner!=Guid.Empty&&scopedOwner==owner&&
        Guid.TryParse(Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_ROLE_TOKEN_SETUP_PROJECT"),out var scopedProject)&&scopedProject!=Guid.Empty&&scopedProject==project&&
        Guid.TryParse(Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_ROLE_TOKEN_SETUP_CHAPTER"),out var scopedChapter)&&scopedChapter!=Guid.Empty&&scopedChapter==chapter;
    public static bool Matches(Chapter c)
    {
        if(c.IdentityPolicyStale)return false;
        var policy=ChapterIdentityPolicy.Read(c.IdentityPolicyJson);
        if(c.IdentityPolicyJson is not null&&policy is null)return false;
        if(NativeFirstCaseApproval.IsConfigured&&policy?.Version==2)
        {
            if(!NativeRoleExecution(c.StoryProjectId,c.StoryOutlineId,c.Id,c.Number))return false;
            return NativeFirstCaseApproval.ReadConfigured(LocalDotPhases.ReadScope()).Value.IdentityPolicySha256==ChapterIdentityPolicy.SHA(c.IdentityPolicyJson!);
        }
        var required=Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_REQUIRE_IDENTITY");
        var sha=Environment.GetEnvironmentVariable("MUSESPACE_LOCAL_DOT_IDENTITY_SHA256");
        if(policy?.Version==2&&(!RolePrototypeEnabled||(!RoleLifecycleExecution(c.StoryProjectId,c.StoryOutlineId,c.Id,c.Number)&&(RoleLifecycleRequested||c.Number!=1))||required!="true"||sha is null))return false;
        if(required is null&&sha is null)return true;
        // Ordinary scoped M4 opt-in, exact pin; never infer or silently downgrade.
        return required=="true"&&policy is not null&&sha is not null&&sha==ChapterIdentityPolicy.SHA(c.IdentityPolicyJson!);
    }
}
