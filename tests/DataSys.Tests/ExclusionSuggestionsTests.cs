using DataSys.Core.Scan;

namespace DataSys.Tests;

/// <summary>排除规则辅助生成：勾选器未勾选条目 → 规则；年份范围 → 规则；追加去重。</summary>
public class ExclusionSuggestionsTests
{
    [Fact]
    public void 未勾选目录_生成根目录限定规则_已勾选不生成()
    {
        var rules = ExclusionSuggestions.RulesForUnchecked(
        [
            new PickEntry("202109110844", IsDir: true, Checked: false),
            new PickEntry("202610301120", IsDir: true, Checked: true),
            new PickEntry("说明.md", IsDir: false, Checked: true),
        ]);

        Assert.Equal(["202109110844/*"], rules);
    }

    [Fact]
    public void 未勾选文件_生成名字精确规则()
    {
        var rules = ExclusionSuggestions.RulesForUnchecked(
        [
            new PickEntry("内部台账.xlsx", IsDir: false, Checked: false),
        ]);

        Assert.Equal(["内部台账.xlsx"], rules);
    }

    [Fact]
    public void 只同步最近N年_时间戳样式_生成八问号规则()
    {
        var rules = ExclusionSuggestions.YearRangeRules(keepFromYear: 2026, timestampFolders: true, oldestYear: 2020);

        // 2020..2025 每年一条：12 位时间戳 = 年(4) + 后 8 位任意
        Assert.Equal(
        [
            "2020????????", "2021????????", "2022????????", "2023????????", "2024????????", "2025????????",
        ], rules);
    }

    [Fact]
    public void 只同步最近N年_年份样式_生成裸年份规则()
    {
        var rules = ExclusionSuggestions.YearRangeRules(keepFromYear: 2026, timestampFolders: false, oldestYear: 2023);

        Assert.Equal(["2023", "2024", "2025"], rules);
    }

    [Fact]
    public void 追加规则_与现有去重_保持原有顺序在前()
    {
        var merged = ExclusionSuggestions.AppendUnique(["*.tmp", "2021????????"], ["2021????????", "2022????????", "*.bak"]);

        Assert.Equal(["*.tmp", "2021????????", "2022????????", "*.bak"], merged);
    }

    [Fact]
    public void 年份范围起点晚于最旧年_不生成任何规则()
    {
        Assert.Empty(ExclusionSuggestions.YearRangeRules(keepFromYear: 2000, timestampFolders: true, oldestYear: 2020));
    }
}
