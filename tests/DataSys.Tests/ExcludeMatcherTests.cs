using DataSys.Core.Scan;

namespace DataSys.Tests;

public class ExcludeMatcherTests
{
    [Theory]
    [InlineData("*.tmp", "a.tmp", true)]
    [InlineData("*.tmp", "sub/dir/b.tmp", true)]
    [InlineData("*.tmp", "a.txt", false)]
    [InlineData("*.datasync-tmp", "sub/.report.docx.datasync-tmp", true)]
    [InlineData("*.conflict-*", "报表.conflict-20261110-120000.xlsx", true)]
    [InlineData("build/*", "build/out.dll", true)]
    [InlineData("build/*", "src/build/out.dll", false)]
    [InlineData("~$*", "~$报告.docx", true)]
    [InlineData("thumbs.db", "sub/Thumbs.db", true)]
    [InlineData("thumbs.db", "sub/thumbs.db.bak", false)]
    public void 按模式判断相对路径是否被排除(string pattern, string relPath, bool expected)
    {
        var matcher = new ExcludeMatcher([pattern]);

        Assert.Equal(expected, matcher.IsExcluded(relPath));
    }

    [Fact]
    public void 空模式列表不排除任何路径()
    {
        var matcher = ExcludeMatcher.None;

        Assert.False(matcher.IsExcluded("anything.tmp"));
    }
}
