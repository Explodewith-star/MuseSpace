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

    private sealed record Sample(string Opening, string Patched, Call[] Calls, Call[] Controls);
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
}
