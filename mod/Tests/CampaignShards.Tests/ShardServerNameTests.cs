// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Имя сервера шарда в браузере серверов (J58, CLAUDE.md SH44): «<подлодка> 0001», лимит ванили 60 символов.
using CampaignShards;
using Xunit;

public class ShardServerNameTests
{
    private const int VanillaMax = 60; // NetConfig.ServerNameMaxLength (gh:Barotrauma/BarotraumaShared/SharedSource/Networking/NetConfig.cs:13)

    [Theory]
    [InlineData(1, "0001")]
    [InlineData(2, "0002")]
    [InlineData(42, "0042")]
    [InlineData(9999, "9999")]
    [InlineData(65535, "65535")]
    public void SuffixIsFourDigits(int shard, string expected) => Assert.Equal(expected, ShardServerName.Suffix((ushort)shard));

    [Fact]
    public void SubmarineThenShardNumber()
    {
        Assert.Equal("Humpback 0001", ShardServerName.Format("Humpback", 1, VanillaMax));
        Assert.Equal("Humpback 0002", ShardServerName.Format("  Humpback ", 2, VanillaMax));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoSubmarineNoName(string? sub) => Assert.Null(ShardServerName.Format(sub, 1, VanillaMax));

    [Fact]
    public void LongSubmarineIsCutNumberStays()
    {
        string name = ShardServerName.Format(new string('A', 100), 7, VanillaMax)!;
        Assert.Equal(VanillaMax, name.Length);
        Assert.EndsWith(" 0007", name);
        Assert.Equal(new string('A', VanillaMax - 5) + " 0007", name);
    }

    [Fact]
    public void ExactFitIsNotCut()
    {
        string sub = new string('B', VanillaMax - 5);
        Assert.Equal(sub + " 0001", ShardServerName.Format(sub, 1, VanillaMax));
    }

    [Fact]
    public void CutDoesNotSplitSurrogatePairOrLeaveSpace()
    {
        // 54 символа + эмодзи (2 char) на границе: пара не режется пополам
        string sub = new string('C', VanillaMax - 6) + "😀" + "tail";
        string name = ShardServerName.Format(sub, 1, VanillaMax)!;
        Assert.Equal(new string('C', VanillaMax - 6) + " 0001", name);
        Assert.Equal("Ab 0003", ShardServerName.Format("Ab   cdef", 3, 7));
    }

    [Fact]
    public void TinyLimitKeepsNumber() => Assert.Equal("0001", ShardServerName.Format("Humpback", 1, 4));
}
