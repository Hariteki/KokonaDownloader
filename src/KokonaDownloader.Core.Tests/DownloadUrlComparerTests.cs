using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

public class DownloadUrlComparerTests
{
    [Theory]
    [InlineData("https://example.org/A.zip", "https://example.org/a.zip", false)]
    [InlineData("https://example.org/get?id=AbC", "https://example.org/get?id=abc", false)]
    [InlineData("https://example.org?Id=AbC", "https://example.org?id=AbC", false)]
    [InlineData("https://example.org/A.zip", " HTTPS://EXAMPLE.ORG/A.zip ", true)]
    [InlineData("http://example.org/A.zip", "https://example.org/A.zip", false)]
    [InlineData("ftp://User@host/file", "ftp://user@host/file", false)]
    [InlineData("ftp://User@host/File", "ftp://User@HOST/File", true)]
    public void DuplicateCheckPreservesPathAndQuery(string existing, string next, bool duplicate)
    {
        var urls = new HashSet<string>(DownloadUrlComparer.Instance) { existing };
        Assert.Equal(duplicate, urls.Contains(next));
    }
}
