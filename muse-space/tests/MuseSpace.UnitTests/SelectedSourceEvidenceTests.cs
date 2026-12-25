using System.Text.Json;
using System.Text.Json.Nodes;
using MuseSpace.Contracts.Chapters;
using MuseSpace.Infrastructure.Drafting.Steps;
using Xunit;

namespace MuseSpace.UnitTests;

public sealed class SelectedSourceEvidenceTests
{
    private const string Source="窗内老人只递出一页纸，并没有指向任何地点。残印全称是「北津寄函所」。";
    private static SelectedSourceEvidencePin MakePin() => new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),2,17,
        Guid.NewGuid(),Guid.NewGuid(),1,9,Guid.NewGuid(),SelectedSourceEvidenceValidator.Sha(Source));
    private static JsonObject Reply(SelectedSourceEvidenceValidator.Projection p)
    {
        var obj=JsonSerializer.SerializeToNode(new {
            policyVersion=1,candidateSha256=p.CandidateSha256,sourceFinalSha256=p.Pin.SourceFinalSha256,
            coverage=p.Units.Select(u=>new {index=u.Index,start=u.Start,length=u.Length,text=u.Text,
                 kind="new",verdict="compatible",reason="完全虚构的新线索",claims=Array.Empty<object>()})
        });
        return obj!.AsObject();
    }
    private static SelectedSourceEvidenceAudit Assess(string c,Action<JsonObject> edits)
    {
        var p=SelectedSourceEvidenceValidator.Build(MakePin(),c,Source)!;
        var raw=Reply(p);edits(raw);
        return SelectedSourceEvidenceValidator.Evaluate(p,c,Source,raw.ToJsonString());
    }
    private static void Prior(JsonObject raw,string claim,string source,string mode,string verdict="supported")
    {
        var row=raw["coverage"]!.AsArray()[0]!;
        row["kind"]="prior";row["verdict"]=verdict;
        row["claims"]=JsonSerializer.SerializeToNode(new[]{
            new {candidateStart=row["text"]!.GetValue<string>().IndexOf(claim,StringComparison.Ordinal),candidateQuote=claim,
                sourceStart=Source.IndexOf(source,StringComparison.Ordinal),sourceQuote=source,mode}});
    }

    [Fact] public void NewFindingPassesAndPersistedTypedAuditRevalidatesWithoutRaw()
    {
        const string c="她这时才查到磨坊。她把纸放回桌上。";
        var a=Assess(c,_=>{});
        Assert.Equal("PASS",a.State);
        Assert.True(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c,Source));
        Assert.False(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c+"新的旧事。",Source));
        Assert.False(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c,Source+"错版"));
        Assert.False(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin! with {SourceVersion=22},c,Source));
    }
    [Fact] public void BadFullQuoteHoldsEvenIfCorrectFullNameAppearsElsewhere()
    {
        const string c="前章印文全称是「北津寄函」。本章另抄下了「北津寄函所」。";
        var a=Assess(c,r=>Prior(r,"印文全称是「北津寄函」","残印全称是「北津寄函所」","complete_quote"));
        Assert.Equal("COMPLETE_QUOTE_MISMATCH",a.Reason);
    }
    [Fact] public void ExplicitPartialReadingOfSameInscriptionPasses()
    {
        const string c="印上只辨出「北津寄函」，末字未辨。";
        var a=Assess(c,r=>Prior(r,"只辨出「北津寄函」","残印全称是「北津寄函所」","partial_quote"));
        Assert.Equal("PASS",a.State);
        Assert.True(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c,Source));
        var cover=a.Coverage!.ToArray();
        cover[0]=cover[0] with {Claims=[cover[0].Claims[0] with {SourceStart=0}]};
        Assert.False(SelectedSourceEvidenceValidator.Revalidate(a with {Coverage=cover},a.Pin!,c,Source));
    }
    [Fact] public void InventedPriorCannotBeDisguisedAsNewOrWithNonexistentQuote()
    {
        const string c="前章老人早已指向磨坊。";
        Assert.Equal("SOURCE_ANCHOR_OR_CLASSIFICATION_INVALID",Assess(c,_=>{}).Reason);
        Assert.Equal("SOURCE_QUOTE_RANGE_INVALID",Assess(c,r=>Prior(r,"早已指向磨坊","老人指向磨坊","assertion")).Reason);
        Assert.Equal("SOURCE_NOT_SUPPORTED",Assess(c,r=>Prior(r,"早已指向磨坊","并没有指向任何地点","assertion","conflict")).Reason);
    }
    [Fact] public void ImplicitRecalledPointingRejectsMislabelAndUnrelatedOrNegatedCitations()
    {
        const string c="井的位置和老人隔窗指给他的地方对得上。";
        Assert.Equal("SOURCE_ANCHOR_OR_CLASSIFICATION_INVALID",Assess(c,_=>{}).Reason);
        Assert.Equal("SOURCE_NOT_SUPPORTED",Assess(c,r=>Prior(r,"老人隔窗指给他的地方","窗内老人只递出一页纸","assertion")).Reason);
        Assert.Equal("SOURCE_NOT_SUPPORTED",Assess(c,r=>Prior(r,"老人隔窗指给他的地方","指向任何地点","assertion")).Reason);
    }
    [Theory]
    [InlineData("印上清清楚楚，完整四字是「北津寄函」。","new")]
    [InlineData("印上清清楚楚，完整四字是「北津寄函」。","uncertain")]
    [InlineData("原文只有北津寄函四字。","new")]
    public void InscriptionCannotBeMislabelledAsNewOrUncertain(string c,string kind)
    {
        Assert.Equal("SOURCE_ANCHOR_OR_CLASSIFICATION_INVALID",Assess(c,r=>r["coverage"]!.AsArray()[0]!["kind"]=kind).Reason);
    }
    [Fact] public void RealNewDiscoveryLiveDialogueAndOpenQuestionAreNotRetroactiveAssertions()
    {
        const string c="这会儿他才在石井旁找到门，此前并不知道这里。她问：「我们在这里歇会儿？」老人是在隔窗指路吗？他没认出来。";
        var a=Assess(c,r=>{
          var row=r["coverage"]!.AsArray().Single(x=>x!["text"]!.GetValue<string>().Contains("指路吗"));
          row!["kind"]="uncertain";
        });
        Assert.Equal("PASS",a.State);
        Assert.True(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c,Source));
    }
    private static void UncertainRow(JsonObject raw) => raw["coverage"]!.AsArray()[0]!["kind"]="uncertain";

    [Theory]
    [InlineData("路从这里是否折回去，她辨不清，就先收起纸。")]
    [InlineData("窗格里是一块布还是影子，他看不清，也没伸手。")]
    [InlineData("如果只照灯下的角度看，可能会漏掉边缘的缺口。")]
    [InlineData("她列出三个解释，仍把这几条都保留。")]
    [InlineData("记下两种说法，没把其中一个划掉。")]
    [InlineData("问起这页的出处，先留空。")]
    [InlineData("朱痕的来历仍是空白。")]
    public void CurrentConservativeObservationPassesButOnlyWithSameTypedEvidence(string c)
    {
        var a=Assess(c,UncertainRow);
        Assert.Equal("PASS",a.State);
        Assert.True(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c,Source));
        Assert.False(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c+"多出一句。",Source));
    }

    [Theory]
    [InlineData("她原以为裂缝到这里就断掉，凑近才发现只是痕迹向下拐。")]
    [InlineData("若有人从对岸望过来，不一定看得见。")]
    [InlineData("他可能回来。")]
    [InlineData("空着就行。")]
    [InlineData("她记下两种说法，没有把其中一种划掉。")]
    public void PresentOrTentativeUnitUsesSameFactGateWithEitherLabel(string c)
    {
        foreach(var kind in new[]{"new","uncertain"})
        {
            var a=Assess(c,r=>r["coverage"]!.AsArray()[0]!["kind"]=kind);
            Assert.Equal("PASS",a.State);
            Assert.True(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c,Source));
        }
    }

    [Theory]
    [InlineData("此前他早已指给她石桥，只是来历先留空。")]
    [InlineData("那口井就是他指的，井的来历仍是空白。")]
    [InlineData("那口井就是他指的，至于来历是否清楚？")]
    [InlineData("她以为井下有路，但位置确实和老人指给她的地方对得上，是不是另有来历？")]
    [InlineData("印文全称是「北津寄函」，至于来历先留空。")]
    [InlineData("她拿不准失了什么，可前章印上的完整四字是「北津寄函」，是否还有别的字？")]
    public void PriorOrInscriptionNeedsEvidenceUnderEitherNonPriorLabel(string c)
    {
        foreach(var kind in new[]{"new","uncertain"})
            Assert.Equal("SOURCE_ANCHOR_OR_CLASSIFICATION_INVALID",
                Assess(c,r=>r["coverage"]!.AsArray()[0]!["kind"]=kind).Reason);
    }

    [Theory]
    [InlineData("老人是在隔窗指路吗？")]
    [InlineData("他是否指过后门？")]
    [InlineData("这是不是老人隔窗指给他的地方？")]
    public void OneBoundedQuestionWithoutPriorAssertionCanRemainUncertain(string c)
    {
        var a=Assess(c,UncertainRow);
        Assert.Equal("PASS",a.State);
        Assert.True(SelectedSourceEvidenceValidator.Revalidate(a,a.Pin!,c,Source));
    }

    [Theory]
    [InlineData("前章老人早已指向石桥，至于她是否认得路？")]
    [InlineData("他先前已经指过后门，钥匙是否在那里？")]
    [InlineData("前章老人早已指向石桥；钥匙是不是在那里？")]
    [InlineData("前章老人早已指向石桥：钥匙是不是在那里？")]
    [InlineData("前章老人早已指向石桥——钥匙是不是在那里？")]
    [InlineData("她提到「前章老人早已指向石桥」钥匙是不是在那里？")]
    [InlineData("老人先前已经指过后门之后她是否还认得那条路？")]
    [InlineData("前章老人早已指向石桥？")]
    [InlineData("那口井就是他指的，至于她是否认得路？")]
    [InlineData("印文全称是「北津寄函」是否还有别字？")]
    [InlineData("这是不是老人隔窗指给他的地方并且那里有没有灯？")]
    public void QuestionMustNotLicenseAPriorAssertionOrAnAmbiguousScope(string c)
    {
        foreach(var kind in new[]{"new","uncertain"})
            Assert.Equal("SOURCE_ANCHOR_OR_CLASSIFICATION_INVALID",
                Assess(c,r=>r["coverage"]!.AsArray()[0]!["kind"]=kind).Reason);
    }

    [Fact] public void RecalledPointingCannotUseAnUnrelatedOrClippedNegativeSource()
    {
        const string c="那口井就是他指的，井的来历仍是空白。";
        Assert.Equal("SOURCE_ANCHOR_OR_CLASSIFICATION_INVALID",Assess(c,_=>{}).Reason);
        Assert.Equal("SOURCE_NOT_SUPPORTED",Assess(c,r=>Prior(r,"那口井就是他指的","窗内老人只递出一页纸","assertion")).Reason);
        Assert.Equal("SOURCE_NOT_SUPPORTED",Assess(c,r=>Prior(r,"那口井就是他指的","指向任何地点","assertion")).Reason);
    }

    [Fact] public void CoverageAndScopeCannotBeOmittedOrBorrowed()
    {
        const string c="她折好纸。又吹熄了灯。";
        Assert.Equal("SCOPE_OR_COVERAGE_MISSING",Assess(c,r=>r["coverage"]!.AsArray().RemoveAt(1)).Reason);
        Assert.Equal("SCOPE_OR_COVERAGE_MISSING",Assess(c,r=>r["candidateSha256"]=new string('A',64)).Reason);
        Assert.Equal("SCOPE_OR_COVERAGE_MISSING",Assess(c,r=>r["coverage"]!.AsArray()[0]!["start"]=1).Reason);
        var p=SelectedSourceEvidenceValidator.Build(MakePin(),c,Source)!;
        Assert.Equal("HOLD",SelectedSourceEvidenceValidator.Evaluate(p,c,Source,"{").State);
        Assert.Equal("HOLD",SelectedSourceEvidenceValidator.Evaluate(p,c,Source,null).State);
    }
    [Fact] public void NoTicketProjectionForFirstOrOutOfBounds()
    {
        var pin=MakePin();
        Assert.Null(SelectedSourceEvidenceValidator.Build(pin with {ChapterNumber=1}, "本章。",Source));
        Assert.Null(SelectedSourceEvidenceValidator.Build(pin,"本章。",Source+new string('字',80001)));
    }
}
