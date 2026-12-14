using System.Collections.Immutable;
using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class SceneInfillTests
{
    private const string Start = "顾芸把两份表格放在桌上。";
    private const string Deadline = "封套上印着今晚八点前送交。";
    private const string Text = Start + "\r\n\r\n" + Deadline + "她仔细看了一眼对面的人，又把墙上的钟看了一遍。";
    private const string Added = "顾芸从包里取出两份表格。";
    private static readonly EvidenceVersion V = new EvidenceDocument("task", "scene", null, Text).Version;
    private static readonly ApprovedAddition Site = new("get", new(V, 1, Start), true);
    private static readonly ImmutableArray<ReaderGoal> Goals = [
        new("get", ReaderRule.Action, "从包里取出表格。", Probe: new("取出了吗？", ["取出", "没写"], "取出")),
        new("put", ReaderRule.Action, "放在桌上。", "get", new("放在哪？", ["桌上", "没写"], "桌上")),
        new("due", ReaderRule.Convey, "今晚送交。", Probe: new("哪晚？", ["今晚", "明晚"], "今晚"))];

    private static string Answer(int at, string when = "今晚", string? take = null) =>
        JsonSerializer.Serialize(new { items = new[] {
            new { id="get", line=Math.Max(1, at), reason="取证", answer=take ?? (at == 0 ? "没写" : "取出") },
            new { id="put", line=at == 0 ? 1 : 2, reason="动作", answer="桌上" },
            new { id="due", line=at == 0 ? 2 : 3, reason="时限", answer=when }
        }});

    private static Task<ReaderAudit> Baseline(string? take = null) => SceneReader.InspectAsync(V, Text, Goals,
        (_, _, _) => Task.FromResult(Answer(0, take: take)));

    private static Task<string> Never(string s, string u, CancellationToken t) => throw new InvalidOperationException();
    private static string Reply(string text) =>
        JsonSerializer.Serialize(new { additions = new[] { new { id = "get", text } } });

    private static readonly ImmutableArray<AdditionFact> TakeFacts = [
        new("执行者", "顾芸", new("谁取了？", ["顾芸", "别人"], "顾芸")),
        new("对象", "表格", new("取了什么？", ["表格", "别物"], "表格")),
        new("结果", "取出", new("取出了没有？", ["已取出", "没取出"], "已取出"))];

    private static async Task<ReaderAudit> TakeAudit()
    {
        var goals = Goals.SetItem(0, Goals[0] with { Description = "顾芸从包里取出表格。" });
        return await SceneReader.InspectAsync(V, Text, goals, (_, _, _) => Task.FromResult(Answer(0)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate-role")]
    [InlineData("unsupported-detail")]
    [InlineData("invalid-probe")]
    public async Task InvalidFactBriefStopsBeforeEditing(string defect)
    {
        var facts = defect switch
        {
            "missing" => TakeFacts.RemoveAt(2),
            "duplicate-role" => TakeFacts.SetItem(2, TakeFacts[0]),
            "unsupported-detail" => TakeFacts.SetItem(0, TakeFacts[0] with { Detail = "旁观者" }),
            _ => TakeFacts.SetItem(2, TakeFacts[2] with { Probe = new("结果？", ["成功", "失败"], "未确认") })
        };
        var result = await SceneInfill.PreviewAsync(Text, await TakeAudit(), [Site with { Facts = facts }], Never, Never);
        Assert.Equal("facts", result.Error);
        Assert.Null(result.Text);
    }

    [Fact]
    public async Task ExtraFactCannotBorrowEvidenceFromTheOriginalSentence()
    {
        var result = await SceneInfill.PreviewAsync(Text, await TakeAudit(), [Site with { Facts = TakeFacts }],
            (_, _, _) => Task.FromResult(Reply(Added)),
            (_, _, _) => Task.FromResult("""
                {"items":[{"id":"get","line":1,"answer":"取出","reason":"取证"},
                {"id":"put","line":2,"answer":"桌上","reason":"位置"},
                {"id":"due","line":3,"answer":"今晚","reason":"时限"},
                {"id":"get.执行者","line":2,"answer":"顾芸","reason":"借用旧句"},
                {"id":"get.对象","line":1,"answer":"表格","reason":"对象"},
                {"id":"get.结果","line":1,"answer":"已取出","reason":"结果"}]}
                """));
        Assert.Equal("location", result.Error);
        Assert.Null(result.Text);
        Assert.True(result.Recheck!.Clear);
    }

    [Fact]
    public async Task PreservesAllOriginalCharactersAndRequiresOrderedEvidence()
    {
        var audit = await Baseline();
        Assert.Equal("prerequisite", audit.Findings[1].Issue);
        var result = await SceneInfill.PreviewAsync(Text, audit, [Site],
            (_, request, _) =>
            {
                Assert.DoesNotContain("哪晚", request);
                Assert.Contains("原句前", request);
                return Task.FromResult(Reply(Added));
            }, (_, _, _) => Task.FromResult(Answer(1)));
        Assert.Equal(Added + Text, result.Text);
        Assert.Equal(V.TextHash, result.Recheck!.Version.Parent);
        Assert.True(result.NeedsEditorialReview);
    }

    [Fact]
    public async Task NoWriteForAmbiguousOrUnauthorizedLocations()
    {
        var audit = await Baseline();
        Assert.Null((await SceneInfill.PreviewAsync(Text + "。", audit, [Site], Never, Never)).Text);
        Assert.Null((await SceneInfill.PreviewAsync(Text, await Baseline("待核"), [Site], Never, Never)).Text);
        foreach (var site in new[] { Site with { Id = "due" }, Site with { Anchor = new(V, 1, "两份表格") },
            Site with { Anchor = new(V with { Chapter = "old" }, 1, Start) } })
            Assert.Null((await SceneInfill.PreviewAsync(Text, audit, [site], Never, Never)).Text);
        Assert.Null((await SceneInfill.PreviewAsync(Text, audit, [Site, Site], Never, Never)).Text);
    }

    [Theory]
    [InlineData(Deadline)]
    [InlineData("一句。又一句。")]
    [InlineData("换\n行。")]
    [InlineData("字数字数字数字数字数字数字数字数字数字数字数字数字数。")]
    [InlineData("。")]
    public async Task InvalidTextCannotReachReader(string text) =>
        Assert.Null((await SceneInfill.PreviewAsync(Text, await Baseline(), [Site],
            (_, _, _) => Task.FromResult(Reply(text)), Never)).Text);

    [Fact]
    public async Task RegressionOrBorrowedEvidenceWithholdsText()
    {
        foreach (var answer in new[] { Answer(1, "明晚"), Answer(2), "{}", Answer(1, take:"没写") })
            Assert.Null((await SceneInfill.PreviewAsync(Text, await Baseline(), [Site],
                (_, _, _) => Task.FromResult(Reply(Added)), (_, _, _) => Task.FromResult(answer))).Text);
    }

    [Fact]
    public async Task CorrectLabelAtOldSentenceDoesNotProveTheInsertion()
    {
        var audit = await SceneReader.InspectAsync(V, Text, [Goals[0]],
            (_, _, _) => Task.FromResult("""{"items":[{"id":"get","answer":"没写","line":1,"reason":"无"}]}"""));
        var result = await SceneInfill.PreviewAsync(Text, audit, [Site], (_, _, _) => Task.FromResult(Reply(Added)),
            (_, _, _) => Task.FromResult("""{"items":[{"id":"get","answer":"取出","line":2,"reason":"误指"}]}"""));
        Assert.Null(result.Text);
        Assert.Equal("location", result.Error);
    }
    [Fact]
    public async Task CorrectedFixtureUsesSameQuestionsForPreviewAndContinuation()
    {
        string Load(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
        var book = EditionInfillTrial.Split(Load("EvidenceEdition.json"));
        using var data = JsonDocument.Parse(Load("EvidenceEditionReplay.json"));
        var text = data.RootElement.GetProperty("Prose").GetString()!;
        var version = new EvidenceDocument("replay", "1", null, text).Version;
        var goals = EditionInfillTrial.Goals(book);
        string Mock(bool fixedUp)
        {
            int[] lines = fixedUp ? [4,10,9,14,1,2,7] : [1,8,7,11,1,1,5];
            return JsonSerializer.Serialize(new { items = goals.Select((g,i) => new
            {
                id=g.Id, line=lines[i], reason="模拟",
                answer=!fixedUp && i is 0 or 3 or 4 ? g.Probe!.Options[1] : g.Probe!.Expected
            }) });
        }

        var baseline = await SceneReader.InspectAsync(version, text, goals,
            (_,_,_) => Task.FromResult(Mock(false)));
        string? question = null;
        var sites = EditionInfillTrial.Sites(text, version);
        var preview = await SceneInfill.PreviewAsync(text, baseline, sites,
            (_,_,_) => Task.FromResult("""
                {"additions":[{"id":"g0","text":"他和陈墨是同桌。"},{"id":"g3","text":"这是他们最后一次做校刊封面了。"},{"id":"g4","text":"宋遥从文件夹里抽出两张封样。"}]}
                """),
            (_,u,_) => { question=u; return Task.FromResult(Mock(true)); });
        Assert.Null(preview.Error);
        Assert.Contains("今晚八点前", preview.Text);
        int calls = 0;
        var draft = await EditionInfillTrial.ContinueAsync(book, preview.Text!, (s,u,_) =>
        {
            if (++calls == 1)
            {
                Assert.Equal(question, u);
                return Task.FromResult(Mock(true));
            }
            Assert.Equal(SceneSections.Writer, s);
            Assert.Contains(preview.Text!, u);
            Assert.DoesNotContain("选速写版。", u);
            return Task.FromResult("");
        });
        Assert.Equal(2, calls);
        Assert.Null(draft.Draft);
    }

    [Fact]
    public async Task HoldingDisputedTextDoesNotWaiveTheRecheck()
    {
        var audit = await SceneReader.InspectAsync(V, Text, Goals,
            (_, _, _) => Task.FromResult(Answer(0, "明晚")));
        var holds = ImmutableDictionary<string, Citation>.Empty.Add("due", audit.Findings[2].Anchor);
        foreach (var bad in new[] { holds.SetItem("due", Site.Anchor),
            holds.Add("get", audit.Findings[0].Anchor), holds.Add("missing", Site.Anchor) })
            Assert.Null((await SceneInfill.PreviewAsync(Text, audit, [Site], Never, Never, hold: bad)).Text);

        foreach (var choice in new[] { "明晚", "今晚" })
        {
            var preview = await SceneInfill.PreviewAsync(Text, audit, [Site], (_,u,_) =>
            {
                Assert.DoesNotContain("due", u);
                return Task.FromResult(Reply(Added));
            }, (_,u,_) =>
            {
                Assert.Contains("due", u);
                return Task.FromResult(Answer(1, choice));
            }, hold: holds);
            Assert.Equal(choice == "今晚", preview.Text != null);
        }
    }

    [Theory]
    [InlineData("取出", "没写", true)]
    [InlineData("没写", "取出", false)]
    [InlineData("取出", "没写 ", false)]
    [InlineData("取出", null, false)]
    public async Task MatchEchoedChoicesInOrder(string first, string? second, bool accepted)
    {
        var reply = JsonSerializer.Serialize(new { items = new[] {
            new { id="get", answer="取出", line=1, reason="模拟", options=new[] { first, second } }
        }});
        var audit = await SceneReader.InspectAsync(V, Text, [Goals[0]], (_,_,_) => Task.FromResult(reply));
        Assert.Equal(accepted, audit.Clear);
    }

    [Theory]
    [InlineData("宋遥", "陈墨", "只能留一张", "")]
    [InlineData("陈墨", "宋遥", "只能留一张", "g2,g2.1")]
    [InlineData("宋遥", "陈墨", "两张都能用", "g2.2")]
    public async Task AuthorshipAndCapacityHaveIndependentEvidence(string photo, string sketch, string capacity,
        string failures)
    {
        var book = EditionInfillTrial.Split(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "EvidenceEdition.json")));
        var split = EditionInfillTrial.SeparateFacts(book);
        Assert.Same(book.Source, split.Source);
        Assert.Equal(7, EditionInfillTrial.Goals(book).Length);
        var goals = EditionInfillTrial.Goals(split).Where(g => g.Id.StartsWith("g2")).ToImmutableArray();
        Assert.Equal(3, goals.Length);
        var text = $"{photo}拍了照片。{sketch}画了速写。封面{capacity}。";
        var doc = new EvidenceDocument("trial", "opening", null, text);
        string[] answers = [photo, sketch, capacity];
        var result = await SceneReader.InspectAsync(doc.Version, text, goals, (_,u,_) =>
        {
            Assert.DoesNotContain("expected", u);
            return Task.FromResult(JsonSerializer.Serialize(new { items = goals.Select((g,i) =>
                new { id=g.Id, reason="模拟", answer=answers[i], line=i+1 }) }));
        });
        Assert.Null(result.Error);
        Assert.Equal(failures, string.Join(",", result.Findings.Where(f=>f.Issue!=null).Select(f=>f.Goal.Id)));
        Assert.Equal(failures == "", result.Clear);
    }

    [Fact]
    public void SupplementaryQuestionsCannotReplaceOrderingOrRepeat()
    {
        var question = new SectionQuestion(Goals[0].Rule, Goals[0].Description, Goals[0].Probe!)
            { Additional = [Goals[1].Probe!] };
        Assert.Empty(new SectionQuestions("get", [question]).Bind([Goals[0]], null));
        var duplicate = new SectionQuestion(Goals[2].Rule, Goals[2].Description, Goals[2].Probe!)
            { Additional = [Goals[2].Probe!] };
        Assert.Empty(new SectionQuestions("due", [duplicate]).Bind([Goals[2]], null));
    }

    [Theory]
    [InlineData("未写本人定案", true)]
    [InlineData("甲版", false)]
    [InlineData("乙版", false)]
    [InlineData("已选定其他结果或已选定但没说是哪一个", false)]
    [InlineData("待核", false)]
    public async Task DecisionEvidenceQuestionDoesNotExposeOutcome(string answer, bool clear)
    {
        var choice = new SectionChoice("decide", "海报", "甲版", "乙版", RequireDecisionEvidence: true);
        var requests = new List<string>();
        foreach (var outcome in new[] { "甲版", "乙版" })
        {
            var goal = choice.Before(new("顾芸", "决定版本。", 4, new("decide", Decision:outcome)));
            var audit = await SceneReader.InspectAsync(V, Text, [goal!], (_, u, _) =>
            {
                requests.Add(u);
                Assert.Contains("顾芸", u);
                Assert.Contains("观察结果", u);
                Assert.DoesNotContain("expected", u);
                return Task.FromResult(JsonSerializer.Serialize(new { items = new[] {
                    new { id="selection", answer, line=1, reason="模拟" }
                }}));
            });
            Assert.Equal(clear, audit.Clear);
        }
        Assert.Equal(requests[0], requests[1]);
    }
}
