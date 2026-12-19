namespace PhotoIdentity.Web.Layout;

public static class AppSurfaceNavigation
{
    public const string FullAppPath = "/";
    public const string SlideshowsPath = "/slideshows";

    /// <summary>Base-relative path sections that belong to the Videos primary link.</summary>
    public static readonly string[] VideoSections = ["videos", "video-search"];

    /// <summary>
    /// True when a base-relative path (as from NavigationManager.ToBaseRelativePath)
    /// is one of the sections or below it. The empty section matches only the root.
    /// </summary>
    public static bool IsActive(string relativePath, params string[] sections)
    {
        string path = relativePath.Split('?', '#')[0].Trim('/');
        foreach (string section in sections)
        {
            if (string.Equals(path, section, StringComparison.OrdinalIgnoreCase) ||
                (section.Length > 0 &&
                 path.StartsWith(section + "/", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }
}
