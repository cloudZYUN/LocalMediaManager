using LocalMediaManager.Bridge;
using Xunit;

namespace LocalMediaManager.Bridge.Tests;

public sealed class CloudSubtitleTests
{
    [Fact]
    public void SrtConvertsToWebVtt()
    {
        string vtt = CloudSubtitleService.SrtToVtt("1\r\n00:00:01,250 --> 00:00:03,500\r\n你好\r\n\r\n");
        Assert.StartsWith("WEBVTT", vtt, StringComparison.Ordinal);
        Assert.Contains("00:00:01.250 --> 00:00:03.500", vtt, StringComparison.Ordinal);
        Assert.Contains("你好", vtt, StringComparison.Ordinal);
    }

    [Fact]
    public void SubtitleDecoderHandlesUtf16BomAndGb18030()
    {
        byte[] utf16 = System.Text.Encoding.Unicode.GetPreamble()
            .Concat(System.Text.Encoding.Unicode.GetBytes("中文字幕")).ToArray();
        Assert.Equal("中文字幕", CloudSubtitleService.DecodeSubtitle(utf16));
        byte[] gbk = System.Text.Encoding.GetEncoding("GB18030").GetBytes("中文字幕");
        Assert.Equal("中文字幕", CloudSubtitleService.DecodeSubtitle(gbk));
    }

    [Fact]
    public void AssDialogueConvertsToWebVtt()
    {
        string ass = """
            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            Dialogue: 0,0:00:01.25,0:00:03.50,Default,,0,0,0,,{\i1}日文{\i0}\N中文
            """;
        string vtt = CloudSubtitleService.AssToVtt(ass);
        Assert.StartsWith("WEBVTT", vtt, StringComparison.Ordinal);
        Assert.Contains("00:00:01.250 --> 00:00:03.500", vtt, StringComparison.Ordinal);
        Assert.Contains("日文", vtt, StringComparison.Ordinal);
        Assert.Contains("中文", vtt, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\i1", vtt, StringComparison.Ordinal);
    }
}
