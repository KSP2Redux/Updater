using Ksp2Redux.Tools.Launcher.Models;
using Ksp2Redux.Tools.Launcher.ViewModels.Shared;

namespace Ksp2Redux.Tools.Launcher.Tests.ViewModels;

public class NewsItemViewModelTest
{
    [TestCase("<h2>What is new</h2><p>Faster   loading &amp; fixes.</p>\n<p>More <a href=\"x\">here</a>.</p>", "Faster loading & fixes. More here.")]
    [TestCase("<p>One line</p>", "One line")]
    [TestCase("One<style>p { color: red }</style>two<style>/* more */</style>three", "One two three")]
    [TestCase("<p style=\"color:red\">A <a href=\"x\">link</a>!</p><p>&lt;style&gt; in text</p>", "A link! <style> in text")]
    [TestCase("", "")]
    public void ToExcerpt_LeavesPlainTextWithoutHeadings(string html, string expected)
    {
        Assert.That(NewsItemViewModel.ToExcerpt(html), Is.EqualTo(expected));
    }

    [Test]
    public void Excerpt_OmitsStylesWithoutChangingTheArticle()
    {
        const string html = """
            <StYle type="text/css" media="screen">
                /* News styling */
                p > a { color: #123456; }
            </STYLE >
            <h2>Update</h2><p>Read <a href="https://example.com">more</a>.</p>
            """;
        var item = new NewsItemViewModel(new News { Content = html, Link = "https://example.com/post" });

        Assert.That(item.Excerpt, Is.EqualTo("Read more."));
        Assert.That(item.Content, Is.EqualTo(html));
        Assert.That(item.Link, Is.EqualTo("https://example.com/post"));
    }
}
