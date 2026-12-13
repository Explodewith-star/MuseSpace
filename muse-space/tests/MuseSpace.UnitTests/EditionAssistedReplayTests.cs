using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MuseSpace.Infrastructure.Drafting;

namespace MuseSpace.UnitTests;

public sealed class EditionAssistedReplayTests
{
    private sealed record Call(string Kind, string Hash, string Reply)
    {
        public string Answer(string system, string user)
        {
            var request = system.ReplaceLineEndings("\n") + "\0" + user.ReplaceLineEndings("\n");
            Assert.Equal(Hash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request))));
            return Reply;
        }
    }

    private sealed record Sample(string Opening, string Patched, Call[] Calls, Call[] Controls, Call[] Endings, Call[] Repair);
    private static string Read(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json"));

    private static Sample Load() => JsonSerializer.Deserialize<Sample>(Read("EvidenceEditionAssisted"))!;
    private static EditionInfillTrial.Story Book() =>
        EditionInfillTrial.SeparateFacts(EditionInfillTrial.Split(Read("EvidenceEdition")));

    [Fact]
    public async Task PreserveFailedThirdReadWithoutRewritingOrAcceptingTheCompositeQuote()
    {
        var sample = Load();
        var calls = new Queue<Call>(sample.Calls);
        Task<string> Exchange(string system, string user, CancellationToken token)
        {
            var call = calls.Dequeue();
            var reply = call.Answer(system, user);
            if (call.Kind == "second")
            {
                Assert.Equal(sample.Patched, reply.Replace("两张都在上面。”",
                    "两张都在上面。”事先说好，以屏上缩小图的刊名能否看清为准。"));
                reply = sample.Patched;
            }
            return Task.FromResult(reply);
        }

        SectionResult? trace = null;
        var trial = await EditionInfillTrial.ContinueAsync(Book(), sample.Opening, Exchange,
            requireEvidence: true, observe: result => trace = result);
        Assert.Empty(calls);
        Assert.Null(trial.Draft);
        Assert.NotNull(trace);
        Assert.Equal("citation:g0", trace.Stop);
        Assert.Equal(3, trace.Attempts.Length);
        Assert.True(trace.Attempts[0].Review!.Clear);
        Assert.True(trace.Attempts[1].Review!.Clear);
        Assert.True(trace.Attempts[1].Selection!.Clear);
        Assert.Equal(sample.Calls.Single(c => c.Kind == "third").Reply, trace.Attempts[2].Text);
    }

    [Theory]
    [InlineData("spoken", "\n宋遥冲着敞开的门说：“定了，就用速写版。”", false)]
    [InlineData("suggested", "\n陈墨在门里问：“要不就选速写版？”宋遥没有答话。", true)]
    public async Task DecisionBelongsToTheProtagonist(string key, string ending, bool clear)
    {
        var book = Book();
        var choice = EditionInfillTrial.Choice with { RequireDecisionEvidence = true };
        var goal = choice.Before(new("宋遥", book.Source.Instructions["settle"].Text, 4,
            new("settle", Decision: book.Design.Fork.First.Decision)));
        var sample = Load();
        var text = sample.Patched + ending;
        var call = sample.Controls.Single(c => c.Kind == key);
        var audit = await SceneReader.InspectAsync(new EvidenceDocument("edition", key, null, text).Version,
            text, [goal!], (s, u, _) => Task.FromResult(call.Answer(s, u)));
        Assert.Null(audit.Error);
        Assert.Equal(clear, audit.Clear);
    }

    [Theory]
    [InlineData("placed", null, "只放置或对齐", false)]
    [InlineData("clipped", "陈墨", "已夹在一起", true)]
    [InlineData("other", "宋遥", "未写或其他", false)]
    public async Task CheckActionSeparatelyFromSignature(string key, string? actor, string observed, bool clear)
    {
        var sample = Load();
        var original = sample.Calls.Single(c => c.Kind == "third").Reply;
        var text = actor is null ? original : EditionInfillTrial.EndingControl(original, actor);
        var call = sample.Endings.Single(c => c.Kind == key);
        var audit = await SceneReader.InspectAsync(new EvidenceDocument("edition", key, null, text).Version,
            text, EditionInfillTrial.EndingQuestions, (s, u, _) => Task.FromResult(call.Answer(s, u)));
        Assert.Null(audit.Error);
        Assert.Equal(clear, audit.Clear);
        using var response = JsonDocument.Parse(call.Reply);
        var action = response.RootElement.GetProperty("items").EnumerateArray()
            .Single(row => row.GetProperty("id").GetString() == "clip");
        Assert.Equal(observed, action.GetProperty("answer").GetString());
        Assert.Equal(new[] { 3, 4, 5, 8, 10 }.Select(i => SceneProbe.Sentences(text).ElementAt(i - 1).Text),
            audit.Findings.Select(f => f.Anchor.Quote));
        Assert.Equal(clear ? null : "unmet", audit.Findings[3].Issue);
        Assert.Equal(ReaderSignal.Shown, audit.Findings[4].Signal);
        Assert.Equal(clear ? null : "prerequisite", audit.Findings[4].Issue);
    }

    [Fact]
    public async Task PressingTheCornerDoesNotFixTheMissingAttachment()
    {
        var sample = Load();
        var text = sample.Calls.Single(c => c.Kind == "third").Reply;
        var first = sample.Endings.Single(c => c.Kind == "placed");
        var version = new EvidenceDocument("edition", "placed", null, text).Version;
        var audit = await SceneReader.InspectAsync(version, text, EditionInfillTrial.EndingQuestions,
            (s, u, _) => Task.FromResult(first.Answer(s, u)));
        var site = audit.Findings.Single(f => f.Goal.Id == "clip" && f.Issue == "unmet").Anchor;
        Assert.Equal("陈墨把封样端端正正地放到送印单上方，纸页一角对齐，像是怕多出一点。", site.Quote);
        var insert = sample.Repair.Single(c => c.Kind == "insert");
        var verify = sample.Repair.Single(c => c.Kind == "verify");
        var preview = await SceneInfill.PreviewAsync(text, audit, [new("clip", site, false)],
            (s, u, _) => Task.FromResult(insert.Answer(s, u)),
            (s, u, _) => Task.FromResult(verify.Answer(s, u)));
        Assert.Equal("recheck", preview.Error);
        Assert.Null(preview.Text);
        Assert.NotNull(preview.Recheck);
        Assert.Equal(version.TextHash, preview.Recheck.Version.Parent);
        Assert.Equal("unmet", preview.Recheck.Findings.Single(f => f.Goal.Id == "clip").Issue);
        Assert.Equal("prerequisite", preview.Recheck.Findings.Single(f => f.Goal.Id == "sign").Issue);
    }
}
