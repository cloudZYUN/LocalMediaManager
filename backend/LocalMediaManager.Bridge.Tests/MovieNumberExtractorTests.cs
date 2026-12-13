using Xunit;
using System.Text.Json.Nodes;

namespace LocalMediaManager.Bridge.Tests;

public sealed class MovieNumberExtractorTests
{
    public static IEnumerable<object?[]> Cases => [
        ["ABC-123_UN.mp4", "ABC-123", "UncensoredSuffix", null],
        ["ABC-123-UN.mp4", "ABC-123", "UncensoredSuffix", null],
        ["ABC-123J.mp4", "ABC-123", "EditionSuffix", null],
        ["ABC-123-1.mp4", "ABC-123", "NumericPart", 1],
        ["ABC-123A.mp4", "ABC-123", "EditionSuffix", null],
        ["ABC-123B.mp4", "ABC-123", "EditionSuffix", null],
        ["ABC-123-C.mp4", "ABC-123", "EditionSuffix", null],
        ["ABC-123-4K.mp4", "ABC-123", "QualitySuffix", null],
        ["ABC-123-2K.mp4", "ABC-123", "QualitySuffix", null],
        ["ABC-123-U.mp4", "ABC-123", "UncensoredSuffix", null],
        ["ABC-123-UC.mp4", "ABC-123", "UncensoredSuffix", null],
        ["IBW-647z.mp4", "IBW-647Z", "OfficialSuffix", null],
        ["IBW-647z-C.mp4", "IBW-647Z", "OfficialSuffix", null],
        ["IBW-6470.mp4", "IBW-6470", "StandardSeparated", null],
        ["ABC-123CH.mp4", "ABC-123", "SubtitleSuffix", null],
        ["ABC-123C.mp4", "ABC-123", "EditionSuffix", null],
        ["ABC-123-AI.mp4", "ABC-123", "QualitySuffix", null],
        ["[4K][中文字幕] SONE-454.mp4", "SONE-454", "StandardSeparated", null],
        ["hhd800.com@SONE-454.mp4", "SONE-454", "StandardSeparated", null],
        ["SONE454.mp4", "SONE-454", "StandardCompact", null],
        ["SONE-454-CD1.mp4", "SONE-454", "CdPart", 1],
        ["FC2PPV1234567.mp4", "FC2-PPV-1234567", "Fc2Ppv", null],
        ["FC2-1202075.mp4", "FC2-PPV-1202075", "Fc2Ppv", null],
        ["1pondo-123456_789.mp4", "1PONDO-123456_789", "OnePondo", null],
        ["259LUXU1234.mp4", "259LUXU-1234", "Luxu", null],
        ["390JAC-234.mp4", "390JAC-234", "NumericStudioSeparated", null],
        ["435MFCS-087.mp4", "435MFCS-087", "NumericStudioSeparated", null],
        ["390jac234.mp4", "390JAC-234", "NumericStudioCompact", null],
        ["SEG-1274153949.mp4", "SEG-1274153949", "StandardSeparated", null],
        ["2.me@390JAC-234.mp4", "390JAC-234", "NumericStudioSeparated", null],
        ["CARIB-123456-789.mp4", "CARIB-123456-789", "Caribbean", null],
        ["HEYDOUGA-1234-567.mp4", "HEYDOUGA-1234-567", "Heydouga", null],
        ["WAAA-448+五星+娇小可爱清纯+持续输出+高颜值+小坂七香.mp4", "WAAA-448", "StandardSeparated", null],
        ["ABF-017+四星+高颜值.mp4", "ABF-017", "StandardSeparated", null],
        ["WAAA-448 - 五星 - 小坂七香.mp4", "WAAA-448", "StandardSeparated", null],
        ["WAAA-448_五星_小坂七香.mp4", "WAAA-448", "StandardSeparated", null],
        ["030416_512+四星+无码.mp4", "030416_512", "UncensoredDateThreeDigit", null],
        ["042018-644-四星+无码.mp4", "042018-644", "UncensoredDateThreeDigit", null],
        ["052615_086+三星+无码+白虎.mp4", "052615_086", "UncensoredDateThreeDigit", null],
        ["052615-885+四星+无码.mp4", "052615-885", "UncensoredDateThreeDigit", null],
        ["123014_01+0+四星+无码+白虎.mp4", "123014_01", "UncensoredDateTwoDigit", null],
        ["K1169+五星+无码.mp4", "K1169", "TokyoHot", null],
        ["N1424+0+四星+无码.mp4", "N1424", "TokyoHot", null],
        ["n0442.mp4", "N0442", "TokyoHot", null],
        ["C-2237.mp4", "C-2237", "SingleLetterSeparated", null],
        ["C-2258.mp4", "C-2258", "SingleLetterSeparated", null],
        ["ABF-089H+五星+娇小可爱清纯+高颜值.mp4", "ABF-089", "EditionSuffix", null],
        ["EBOD-00615H+四星+紧身裤.mp4", "EBOD-615", "EditionSuffix", null],
        ["KUF13045F.mp4", "KUF-13045", "EditionSuffix", null],
        ["SDMT506F.mp4", "SDMT-506", "EditionSuffix", null],
        ["1pondo-052615_086.mp4", "1PONDO-052615_086", "OnePondo", null],
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public void ExtractsConfiguredFormats(string source, string expected, string rule, int? part)
    {
        MovieNumberExtractionResult result = Create().Extract(source);

        Assert.Equal(source, result.OriginalFileName);
        Assert.Equal(expected, result.NormalizedNumber);
        Assert.Contains(rule, result.MatchedRule ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(part, result.PartIndex);
        Assert.True(result.Confidence >= 0.8);
    }

    [Theory]
    [InlineData("普通中文标题.mp4")]
    [InlineData("2026-07-23-test-video.mp4")]
    [InlineData("20260723_001.mp4")]
    [InlineData("V-2024.mp4")]
    [InlineData("Manhandled 4 (CD1).mp4")]
    [InlineData("NYAP-2P+四星.mp4")]
    [InlineData("AAAAAAAAAASTARS-638+五星.mp4")]
    [InlineData("OnlyFans - spacetrain76 (TRAIN37554).mp4")]
    [InlineData("OnlyFans.2023.Hope.Ryan.My.First.Big.Black.Cock.XXX.720p.HEVC.x265.PRT.mkv")]
    [InlineData("OnlyFans.24.01.27.ClarkandMartha.Messy.Creampie.Video.With.TribalBBC.XXX..MP4-P2P[XC].mp4")]
    [InlineData("Nubiles-Porn.16.06.09.Lucy.Doll.Naughty.Teen.Punished.XXX..MP4-KTR.mp4")]
    [InlineData("Blacked.19.09.02.Jia.Lissa.And.Stacy.Cruz.XXX.2160p.MP4-KTR.mp4")]
    [InlineData("KellyMadison.18.10.26.Samantha.Rone.Bum.Luck.XXX.SD.MP4-KLEENEX.mp4")]
    [InlineData("UnknownStudio.22.05.14.Jane.Doe.Title.1080p.mp4")]
    [InlineData("IndieBrand.2024.Summer.Special.1080p.mp4")]
    public void LeavesNonNumbersUnrecognized(string source)
    {
        MovieNumberExtractionResult result = Create().Extract(source);
        Assert.Null(result.NormalizedNumber);
        Assert.Equal(0, result.Confidence);
    }

    [Fact]
    public void LowersConfidenceForMultipleCandidates()
    {
        MovieNumberExtractionResult result = Create().Extract("SONE-454 ABW-001.mp4");
        Assert.True(result.Confidence < 0.7);
        Assert.Contains(result.Warnings, warning => warning.StartsWith("MultipleCandidates", StringComparison.Ordinal));
    }

    [Fact]
    public void PlusSeparatedUserTagsCannotIntroduceCompetingNumbers()
    {
        MovieNumberExtractionResult result = Create().Extract("ABF-017+四星+ABW-001.mp4");
        Assert.Equal("ABF-017", result.NormalizedNumber);
        Assert.DoesNotContain(result.Warnings, warning => warning.StartsWith("MultipleCandidates", StringComparison.Ordinal));
        Assert.True(result.Confidence >= Create().MinimumAutoSyncConfidence);
    }

    [Fact]
    public void ExtendsSuffixRulesByConfigurationOnly()
    {
        string sourceRules = FindRuleFile();
        string temporaryRules = Path.Combine(Path.GetTempPath(), $"lmm-number-rules-{Guid.NewGuid():N}.json");
        try {
            JsonNode root = JsonNode.Parse(File.ReadAllText(sourceRules))!;
            root["suffixRules"]!.AsArray().Add(new JsonObject {
                ["id"] = "FutureEditionSuffix",
                ["pattern"] = "(?i)^[\\s._-]*(?:SPECIALCUT)(?=$|[^A-Z0-9])",
            });
            File.WriteAllText(temporaryRules, root.ToJsonString());

            MovieNumberExtractionResult result = new MovieNumberExtractor(temporaryRules).Extract("ABC-123-SPECIALCUT.mp4");

            Assert.Equal("ABC-123", result.NormalizedNumber);
            Assert.Contains("FutureEditionSuffix", result.MatchedRule);
        } finally {
            if (File.Exists(temporaryRules)) File.Delete(temporaryRules);
        }
    }

    [Theory]
    [InlineData("259LUXU-752", "LUXU-752")]
    [InlineData("224DTSL-055", "DTSL-055")]
    [InlineData("FC2-PPV-4054910", "FC2-4054910")]
    public void ComparesProviderAliasesFromRuleLibrary(string expected, string actual)
    {
        Assert.True(Create().AreEquivalent(expected, actual));
    }

    [Fact]
    public void ProviderAliasComparisonDoesNotIgnoreDifferentSequenceNumbers()
    {
        Assert.False(Create().AreEquivalent("259LUXU-752", "259LUXU-1752"));
    }

    [Fact]
    public void AcceptsNumericStudioPrefixOmissionOnlyWithExactProviderExternalId()
    {
        MovieNumberExtractor extractor = Create();

        Assert.True(extractor.AreEquivalent("777YMYM-030", "YMYM-030", "777ymym-030"));
        Assert.False(extractor.AreEquivalent("777YMYM-030", "YMYM-030"));
        Assert.False(extractor.AreEquivalent("MD-0221", "BMD-221", "57bmd221"));
        Assert.False(extractor.AreEquivalent("MD-0221", "UMD-221", "125umd221"));
    }

    [Theory]
    [InlineData("[SSIS-123] 标题.mp4", "SSIS-123", null)]
    [InlineData("【ABP-456】中文标题.mp4", "ABP-456", null)]
    [InlineData("[forum-99] ABP-123.mp4", "ABP-123", null)]
    [InlineData("site.com.SSIS-123.XXX.mp4", "SSIS-123", null)]
    [InlineData("SSIS-2024-UNCENSORED.mp4", "SSIS-2024", null)]
    [InlineData("SSIS-123-2024.mp4", "SSIS-123", null)]
    [InlineData("SSIS-123-1080.mp4", "SSIS-123", null)]
    public void HandlesBracketsDomainsYearsAndResolutionNumbersWithoutFalsePartOrDrop(string source, string expected, int? expectedPart)
    {
        MovieNumberExtractionResult result = Create().Extract(source);
        Assert.Equal(expected, result.NormalizedNumber);
        Assert.Equal(expectedPart, result.PartIndex);
        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("MultipleCandidates", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Studio-2024-Title.mp4")]
    [InlineData("Vlog2024.mp4")]
    [InlineData("Studio2024.mp4")]
    [InlineData("91porn - WeiXiao-Ba (2022-01, 14m01s).mp4")]
    [InlineData("WeiXiao-Ba-2022-01.mp4")]
    [InlineData("fuliji.store@ww (93.mp4")]
    [InlineData("fuliji.store@ww (94.mp4")]
    [InlineData("fuliji.store@ww (100.mp4")]
    [InlineData("fuliji.store@ww (102.mp4")]
    [InlineData("fuliji.store@ww (103.mp4")]
    [InlineData("fuliji.store@ww (104.mp4")]
    [InlineData("fuliji.store@ww (107.mp4")]
    [InlineData("fuliji.store@ww (93).mp4")]
    [InlineData("fuliji.store@ww 93.mp4")]
    public void RejectsStudioAndYearFalsePositives(string source)
    {
        MovieNumberExtractionResult result = Create().Extract(source);
        Assert.Null(result.NormalizedNumber);
    }

    [Theory]
    [InlineData("cawb035ltx.mp4", "CAWB-035")]
    [InlineData("foo.com@[SONE-454].mp4", "SONE-454")]
    [InlineData("91CM-001.mp4", "91CM-001")]
    public void PreservesValidStandardCodesInsideOrNextToDomainsAndPrefixes(string source, string expected)
    {
        MovieNumberExtractionResult result = Create().Extract(source);
        Assert.Equal(expected, result.NormalizedNumber);
        Assert.True(result.Confidence >= Create().MinimumAutoSyncConfidence);
    }

    [Theory]
    [InlineData("FC2-PPV-123456", "FC2-PPV-123456")]
    [InlineData("fc2_ppv_7654321", "FC2-PPV-7654321")]
    [InlineData("FC-1586940", "FC2-PPV-1586940")]
    [InlineData("FC-PPV-1586940", "FC2-PPV-1586940")]
    [InlineData("FC1586940", "FC2-PPV-1586940")]
    [InlineData("FC-123", "FC-123")]
    [InlineData("300MIUM-001", "300MIUM-001")]
    [InlineData("259LUXU-1234", "259LUXU-1234")]
    [InlineData("h_237NACR-700", "NACR-700")]
    [InlineData("heyzo_hd_1364_full", "HEYZO-1364")]
    [InlineData("55T28-600", "T28-600")]
    [InlineData("C0930-KI240101", "C0930-KI240101")]
    public void NormalizerPreservesFc2PpvAndNumericStudioPrefixes(string input, string expected)
    {
        Assert.Equal(expected, MovieCodeNormalizer.Normalize(input));
    }

    [Theory]
    [InlineData("FC-1586940.mp4", "FC2-PPV-1586940", "FcPpvShorthand")]
    [InlineData("FC-PPV-1586940.mp4", "FC2-PPV-1586940", "FcPpvShorthand")]
    [InlineData("FC1586940.mp4", "FC2-PPV-1586940", "FcPpvShorthand")]
    [InlineData("FC-123.mp4", "FC-123", "StandardSeparated")]
    [InlineData("865URKN-01402.mp4", "865URKN-01402", "NumericStudioSeparated")]
    [InlineData("908JDH-007.mp4", "908JDH-007", "NumericStudioSeparated")]
    [InlineData("h_237NACR-700.mp4", "NACR-700", "StandardSeparated")]
    [InlineData("h_237nacr00700.mp4", "NACR-700", "StandardCompact")]
    [InlineData("HEYZO-1364.mp4", "HEYZO-1364", "Heyzo")]
    [InlineData("heyzo_hd_1364_full.mp4", "HEYZO-1364", "Heyzo")]
    [InlineData("T28-600.mp4", "T28-600", "AlphaNumericStudio")]
    [InlineData("55T28-600.mp4", "T28-600", "AlphaNumericStudio")]
    [InlineData("S2MBD-001.mp4", "S2MBD-001", "AlphaNumericStudio")]
    [InlineData("3DSVR-0123.mp4", "3DSVR-0123", "AlphaNumericStudio")]
    [InlineData("10musume-123014_01.mp4", "10MUSUME-123014_01", "TenMusume")]
    [InlineData("pacopacomama-030416_512.mp4", "PACO-030416_512", "Pacopacomama")]
    [InlineData("c0930-ki240101.mp4", "C0930-KI240101", "C0930Family")]
    [InlineData("h4610-ori-1234.mp4", "H4610-ORI1234", "C0930Family")]
    public void ExtractsExtendedStudioAndPlatformFormats(string source, string expected, string expectedRule)
    {
        MovieNumberExtractionResult result = Create().Extract(source);
        Assert.Equal(expected, result.NormalizedNumber);
        Assert.Contains(expectedRule, result.MatchedRule ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("MultipleCandidates", StringComparison.Ordinal));
        Assert.True(result.Confidence >= Create().MinimumAutoSyncConfidence);
    }

    [Theory]
    [InlineData("G3109.mp4")]
    public void KeepsCompactSingleLetterNonWhitelistUnrecognized(string source)
    {
        MovieNumberExtractionResult result = Create().Extract(source);
        Assert.Null(result.NormalizedNumber);
        Assert.Equal(0, result.Confidence);
    }

    [Fact]
    public void FallbackCandidatesAndEquivalenceHandleNumericPrefixesAndLeadingZerosSafely()
    {
        Assert.Equal(["IBW-647"], MovieNumberFallback.QueryCandidates("IBW-647"));
        Assert.Equal(["IBW-647", "IBW-647Z"], MovieNumberFallback.QueryCandidatesWithOfficialSuffix("IBW-647"));
        Assert.Equal(["IBW-647Z", "IBW-647"], MovieNumberFallback.QueryCandidatesWithOfficialSuffix("IBW-647Z"));
        Assert.True(MovieNumberFallback.AreOfficialSuffixEquivalent("IBW-647", "IBW-647Z"));
        Assert.False(MovieNumberFallback.AreOfficialSuffixEquivalent("IBW-647", "IBW-6470"));
        Assert.Equal(["865URKN-01402", "URKN-01402", "URKN-1402"], MovieNumberFallback.QueryCandidates("865URKN-01402"));
        Assert.Equal(["908JDH-007", "JDH-007"], MovieNumberFallback.QueryCandidates("908JDH-007"));
        Assert.Equal(["URKN-01402", "URKN-1402"], MovieNumberFallback.QueryCandidates("URKN-01402"));
        Assert.Equal(["ABP-123"], MovieNumberFallback.QueryCandidates("ABP-123"));
        Assert.Equal(["HEYZO-1364"], MovieNumberFallback.QueryCandidates("HEYZO-1364"));

        MovieNumberExtractor extractor = Create();
        Assert.True(extractor.AreEquivalent("865URKN-01402", "URKN-01402", "h_865urkn01402"));
        Assert.True(extractor.AreEquivalent("865URKN-01402", "URKN-01402", "https://www.javbus.com/URKN-01402"));
        Assert.True(extractor.AreEquivalent("865URKN-01402", "URKN-1402", "urkn01402"));
        Assert.True(extractor.AreEquivalent("908JDH-007", "JDH-007", "https://www.javbus.com/JDH-007"));
        Assert.True(extractor.AreEquivalent("908JDH-007", "JDH-007", "JDH-007"));
        Assert.False(extractor.AreEquivalent("908JDH-007", "JDH-008", "JDH-008"));
        Assert.False(extractor.AreEquivalent("908JDH-007", "XJDH-007", "XJDH-007"));
        Assert.True(extractor.AreEquivalent("FC2-PPV-1586940", "1586940"));
        Assert.True(extractor.AreEquivalent("FC2-PPV-1586940", "PPV-1586940"));
        Assert.False(extractor.AreEquivalent("FC2-PPV-1586940", "1586941"));
        Assert.False(extractor.AreEquivalent("IPX-991", "991"));
    }

    [Theory]
    [InlineData("FC2-PPV-1234567-1+无码+标题.mp4", "FC2-PPV-1234567", 1)]
    [InlineData("FC2-PPV-1234567-C-2+标题.mp4", "FC2-PPV-1234567", 2)]
    [InlineData("ABP-555-UC-cd2+无码+标题.mp4", "ABP-555", 2)]
    [InlineData("FC2-PPV-1234567+无码+标题-part1.mp4", "FC2-PPV-1234567", 1)]
    [InlineData("FC2-PPV-1234567 - 标题-cd2.mp4", "FC2-PPV-1234567", 2)]
    [InlineData("FC2-PPV-1234567+无码+系列第1集-1.mp4", "FC2-PPV-1234567", null)]
    public void SecondaryRecognitionExtractsCodeAttachedAndLegacyTailPartsWithoutFalseTitleNumber(string source, string expectedCode, int? expectedPart)
    {
        MovieNumberExtractionResult result = Create().Extract(source);
        Assert.Equal(expectedCode, result.NormalizedNumber);
        Assert.Equal(expectedPart, result.PartIndex);
    }

    [Fact]
    public void LongDotSeparatedPathologicalNamesDoNotTimeOutRegexEngine()
    {
        MovieNumberExtractor extractor = Create();
        string longRelease = "a.b.c.d.e.f.g.h.i.j.k.l.m.n.o.p.q.r.s.t.u.v.w.x.y.z.OnlyFans.24.01.27.Some.Very.Long.Release.With.Many.Dot.Tokens.XXX.1080p.HEVC.x265.mp4";
        string longDomain = "sub1.sub2.sub3.sub4.sub5.sub6.sub7.sub8.sub9.sub10.example.com@SONE-454.mp4";

        MovieNumberExtractionResult relResult = extractor.Extract(longRelease);
        MovieNumberExtractionResult domResult = extractor.Extract(longDomain);

        Assert.Null(relResult.NormalizedNumber);
        Assert.Equal("SONE-454", domResult.NormalizedNumber);
    }

    private static MovieNumberExtractor Create() => new(FindRuleFile());

    private static string FindRuleFile()
    {
        for (DirectoryInfo? current = new(AppContext.BaseDirectory); current is not null; current = current.Parent) {
            string file = Path.Combine(current.FullName, "backend", "LocalMediaManager.Bridge", "movie-number-rules.json");
            if (File.Exists(file)) return file;
        }
        throw new FileNotFoundException("movie-number-rules.json");
    }
}
