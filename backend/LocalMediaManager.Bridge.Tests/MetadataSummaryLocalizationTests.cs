using LocalMediaManager.Bridge;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class MetadataSummaryLocalizationTests
{
    [Theory]
    [InlineData("Rating", "评分")]
    [InlineData("Director", "导演")]
    [InlineData("Preview", "预览图")]
    [InlineData("Overview", "简介")]
    [InlineData("Series", "系列")]
    [InlineData("Runtime", "时长")]
    [InlineData("Tags", "标签")]
    [InlineData("Actors", "演员")]
    [InlineData("Poster", "封面")]
    [InlineData("Cover", "封面")]
    public void InternalFieldNamesHaveChineseLabels(string field, string expected) =>
        Assert.Equal(expected, MetadataHealthRules.UserLabelFor(field));

    [Fact]
    public void PartialScrapeNoteNeverLeaksEnglishStatusOrFieldNames()
    {
        var completion = new MetadataCompletion(false, ["Rating", "Director"], [], ["Javinizer"], "部分来源失败");
        (string status, string? note) = MetadataSyncExecutor.ResolveScrapeStatus(null!, completion, null, [], "/media/demo.mp4");

        Assert.Equal("partial", status);
        Assert.NotNull(note);
        Assert.Contains("部分完成", note);
        Assert.Contains("评分", note);
        Assert.Contains("导演", note);
        Assert.DoesNotContain("partial", note);
        Assert.DoesNotContain("Rating", note);
        Assert.DoesNotContain("Director", note);
    }

    [Fact]
    public void CompletedSummaryUsesChineseImageLabels()
    {
        string summary = MetadataSyncExecutor.FormatSyncCompletedSummary(
            """{"AddedFields":["标题"],"ImagesDownloaded":3,"CreatedImageTypes":["Poster","Fanart","Preview"]}""", false);

        Assert.Contains("封面图", summary);
        Assert.Contains("背景图", summary);
        Assert.Contains("剧照", summary);
        Assert.DoesNotContain("Poster", summary);
        Assert.DoesNotContain("Preview", summary);
    }

    [Fact]
    public void LegacyGlobalCropFallsBackToSmartWithoutDiscardingPerMovieCrop()
    {
        MovieWallDisplaySettingsDto normalized = SettingsSaveCoordinator.NormalizeMovieWallDisplay(
            new("portrait", "medium", CoverCropMode: "Left"));
        Assert.Equal("AutoFace", normalized.CoverCropMode);

        Assert.Equal("Left", CoverCropService.ResolveEffectiveMode("Left", "AutoFace"));
        Assert.Equal("AutoFace", CoverCropService.ResolveEffectiveMode(null, "AutoFace"));
    }
}
