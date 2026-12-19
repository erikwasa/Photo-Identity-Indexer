using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PhotoIdentity.Web.Layout;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>Synthetic, no-PostgreSQL checks of the primary "Videos" link.</summary>
public sealed class VideosPrimaryNavigationTests
{
    [Fact]
    public async Task Link_is_hidden_when_the_video_library_is_off()
    {
        string html = await RenderAsync(enabled: false, "videos");
        Assert.DoesNotContain("<a", html);
    }

    [Fact]
    public async Task Link_is_shown_and_not_highlighted_elsewhere_when_enabled()
    {
        string html = await RenderAsync(enabled: true, "search");
        Assert.Contains("href=\"/videos\"", html);
        Assert.Contains(">Videos</a>", html);
        Assert.Contains("class=\"primary-link\"", html);
        Assert.DoesNotContain("aria-current", html);
    }

    [Theory]
    [InlineData("videos")]
    [InlineData("videos/0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("videos/0f8fad5b-d9cb-469f-a165-70867728950e/faces")]
    [InlineData("video-search")]
    [InlineData("video-search?q=beach")]
    public async Task Link_is_highlighted_on_every_video_route(string path)
    {
        string html = await RenderAsync(enabled: true, path);
        Assert.Contains("class=\"primary-link active\"", html);
        Assert.Contains("aria-current=\"page\"", html);
    }

    [Theory]
    [InlineData("", "", true)]
    [InlineData("search", "", false)]
    [InlineData("search?q=x", "search", true)]
    [InlineData("searchable", "search", false)]
    [InlineData("slideshows/abc", "slideshows", true)]
    [InlineData("slideshow-collections", "slideshows", false)]
    [InlineData("videos-other", "videos", false)]
    public void Section_matching_is_exact_or_below(string path, string section, bool expected) =>
        Assert.Equal(expected, AppSurfaceNavigation.IsActive(path, section));

    private static async Task<string> RenderAsync(bool enabled, string currentPath)
    {
        await using ServiceProvider services = new ServiceCollection()
            .AddLogging().BuildServiceProvider();
        await using HtmlRenderer renderer = new(services,
            services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<VideosNavLink>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(VideosNavLink.Enabled)] = enabled,
                    [nameof(VideosNavLink.CurrentPath)] = currentPath,
                }));
            return output.ToHtmlString();
        });
    }
}
