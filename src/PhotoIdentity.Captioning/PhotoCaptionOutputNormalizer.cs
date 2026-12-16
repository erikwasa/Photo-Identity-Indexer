using System.Text.RegularExpressions;

namespace PhotoIdentity.Captioning;

public static class PhotoCaptionOutputNormalizer
{
    public const int MaximumWords = 20;
    public const string InvalidFormatRiskCode = "caption-output-format";

    private static readonly char[] SentenceTerminators = ['.', '!', '?'];
    private static readonly char[] ClauseTerminators = [',', ';', ':', '–', '—'];

    public static bool TryNormalize(string rawContent, out string normalizedCaption)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawContent);

        string compact = Regex.Replace(rawContent.Trim(), @"\s+", " ");
        int sentenceEnd = compact.IndexOfAny(SentenceTerminators);
        if (sentenceEnd < 0)
        {
            normalizedCaption = string.Empty;
            return false;
        }

        string firstSentence = compact[..(sentenceEnd + 1)].Trim();
        if (WordCount(firstSentence) <= MaximumWords)
        {
            normalizedCaption = firstSentence;
            return true;
        }

        MatchCollection words = Regex.Matches(firstSentence, @"\S+");
        int boundedEnd = words[MaximumWords - 1].Index +
            words[MaximumWords - 1].Length;
        string boundedPrefix = firstSentence[..boundedEnd];
        int clauseEnd = boundedPrefix.LastIndexOfAny(ClauseTerminators);
        if (clauseEnd <= 0)
        {
            normalizedCaption = string.Empty;
            return false;
        }

        string clause = boundedPrefix[..clauseEnd].Trim();
        if (WordCount(clause) < 5)
        {
            normalizedCaption = string.Empty;
            return false;
        }

        normalizedCaption = clause.TrimEnd('.', '!', '?') + ".";
        return true;
    }

    private static int WordCount(string content) =>
        Regex.Matches(content, @"\S+").Count;
}
