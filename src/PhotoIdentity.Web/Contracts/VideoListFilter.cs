namespace PhotoIdentity.Web.Contracts;

/// <summary>The Videos page filters as they travel in the URL (#1068).</summary>
public static class VideoListFilter
{
    public const string Playable = "playable";
    public const string Faces = "faces";

    /// <summary>"?playable=true&amp;faces=true" with only the filters that are on; empty when none are.</summary>
    public static string Query(bool playable, bool faces) => (playable, faces) switch
    {
        (true, true) => $"?{Playable}=true&{Faces}=true",
        (true, false) => $"?{Playable}=true",
        (false, true) => $"?{Faces}=true",
        _ => ""
    };
}
