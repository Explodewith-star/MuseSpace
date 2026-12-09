using System.Security.Cryptography;
using System.Text;

namespace MuseSpace.Domain.Entities;

public static class ChapterStoryText
{
    public static string? GetCurrent(Chapter chapter) =>
        !string.IsNullOrWhiteSpace(chapter.FinalText) ? chapter.FinalText : chapter.DraftText;

    public static string Fingerprint(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static bool Matches(Chapter chapter, string? sourceTextHash)
    {
        var text = GetCurrent(chapter);
        if (sourceTextHash is not null)
            return !string.IsNullOrWhiteSpace(text) && Fingerprint(text) == sourceTextHash;

        // Legacy rows have no source fingerprint. A differing final is known to supersede the draft.
        return string.IsNullOrWhiteSpace(chapter.FinalText) || chapter.FinalText == chapter.DraftText;
    }
}
