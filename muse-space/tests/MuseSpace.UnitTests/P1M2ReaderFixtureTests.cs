using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MuseSpace.UnitTests;

public sealed class P1M2ReaderFixtureTests
{
    private static JsonDocument Read(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)));

    [Fact]
    public void SeparateInputAndAnswerFilesBindTenFrozenSyntheticTexts()
    {
        using var input = Read("P1M2ReaderInputs.json");
        using var key = Read("P1M2ReaderAnswers.json");
        var rows = input.RootElement.EnumerateArray().ToArray();
        var answers = key.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("id").GetString()!);
        Assert.Equal(10, rows.Length);
        Assert.Equal(10, answers.Count);
        Assert.Equal(10, rows.Select(row => row.GetProperty("id").GetString()).Distinct().Count());
        Assert.Equal(10, rows.Select(row => row.GetProperty("body").GetString()).Distinct().Count());

        foreach (var row in rows)
        {
            Assert.Equal(new[] { "body", "id", "question" }, row.EnumerateObject().Select(p => p.Name).Order().ToArray());
            var id = row.GetProperty("id").GetString()!;
            var body = row.GetProperty("body").GetString()!;
            var question = row.GetProperty("question").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(question));
            var answer = answers[id];
            var evidence = answer.GetProperty("quote").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(evidence));
            var first = body.IndexOf(evidence, StringComparison.Ordinal);
            Assert.True(first >= 0);
            Assert.Equal(first, body.LastIndexOf(evidence, StringComparison.Ordinal));
            Assert.Equal(answer.GetProperty("sha256").GetString(),
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant());
        }

        var pairs = rows.GroupBy(row => row.GetProperty("id").GetString()![..^1]).ToArray();
        Assert.Equal(5, pairs.Length);
        foreach (var pair in pairs)
        {
            Assert.Equal(2, pair.Count());
            Assert.Single(pair.Select(row => row.GetProperty("question").GetString()).Distinct());
            Assert.Equal(2, pair.Select(row =>
                answers[row.GetProperty("id").GetString()!].GetProperty("expected").GetString()).Distinct().Count());
        }
    }
}
