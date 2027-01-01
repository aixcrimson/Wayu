namespace Wayu.Tests;

public class TtsTextNormalizerTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData(" \0 \r\n\t", "")]
    [InlineData("\u0001-120  \t1v2  A/B", "minus 120 1 v 2 A or B")]
    [InlineData(" CT HP GG NT WP OK USA ACE", "C T H P G G N T W P OK USA ACE")]
    [InlineData("/ff", "")]
    [InlineData("!?…。", "")]
    [InlineData("wait…ready", "wait. ready")]
    [InlineData("first\n　／ff", "")]
    [InlineData("‘yes’—“go”", "'yes', \"go\"")]
    public void NormalizesBeforeSpeaking(string raw, string expected) =>
        Assert.Equal(expected, TtsTextNormalizer.Normalize(raw));


    [Fact]
    public void SplitsAtSentencesClausesAndWordsWithHardLimits()
    {
        string a = new('a', 100);
        string s = $"{a}. {a}, {a} {a} {a}";
        Assert.Equal([a+".", a+",", a+" "+a, a], TtsTextNormalizer.SplitChunks(s));
        Assert.Equal(["hit 1.5, total 1,000"], TtsTextNormalizer.SplitChunks("hit 1.5, total 1,000"));
        Assert.Equal(["ミッド2人。", "Bに1人！"], TtsTextNormalizer.SplitChunks("ミッド2人。Bに1人！"));
        string[] parts = TtsTextNormalizer.SplitChunks(new('x', 1500));
        Assert.Equal(4, parts.Length);
        Assert.All(parts, p => Assert.Equal(220, p.Length));
        Assert.Empty(TtsTextNormalizer.SplitChunks(" "));
    }
}
