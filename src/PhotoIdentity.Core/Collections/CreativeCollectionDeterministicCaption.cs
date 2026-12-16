namespace PhotoIdentity.Core.Collections;

public static class CreativeCollectionDeterministicCaption
{
    public static string Build(
        CreativeCollectionCandidate candidate,
        IReadOnlyCollection<string>? peopleKeys)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        string provenance = candidate.Kind == CreativeCollectionCandidateKinds.DirectAnchor
            ? "Direct collection match"
            : "Context photo from the same inferred moment";

        string date = candidate.TakenAtLocal is DateTime taken
            ? $"captured {taken:yyyy-MM-dd}"
            : "capture date unavailable";

        int identifiedPeople = peopleKeys?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .Count() ?? 0;
        string people = identifiedPeople switch
        {
            0 => "no identified people recorded",
            1 => "1 identified person recorded",
            _ => $"{identifiedPeople} identified people recorded",
        };

        return $"{provenance} · {date} · {people}.";
    }
}
