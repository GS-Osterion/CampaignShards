// Код написан ИИ: Claude (Anthropic) по постановке Lenin40k.
// Отметка «Остаться на станции» (J115, SH47): на одно ближайшее отплытие; без второй подлодки и не у станции — отказ; снятие —
// снимает. Отплытие здесь — как SplitAgent.OnBeforeLevelLoading: план по отметкам, затем отметки сняты при любом исходе.
using CampaignShards;
using Xunit;

public sealed class SplitMarksTests
{
    private const string Main = "Humpback";

    private static SplitPlan? Depart(SplitMarks marks, IReadOnlyCollection<string> owned)
    {
        var cands = owned.Where(s => s != Main).ToList();
        string? sub = marks.StaySub ?? (cands.Count == 1 ? cands[0] : null);
        SplitMember Member(string key, bool owner) => new(key, key, marks.Stays(key), true, owner, owner, 50, owner ? 0 : 1);
        try { return marks.Any ? SplitRule.Decide([Member("host", true), Member("ama", false)], sub, owned, Main, out _) : null; }
        finally { marks.Clear(); }
    }

    [Fact]
    public void OwnerScenario_MarkWithoutSecondSub_RefusedAndNeverRevivedAfterBuyingOne()
    {
        var marks = new SplitMarks();
        string[] one = [Main];
        // Одна подлодка: отметку поставить нельзя (окно не даёт, сервер отказывает).
        Assert.False(marks.Mark("ama", true, "", atStation: true, candidates: []));
        Assert.False(marks.Stays("ama"));
        Assert.Null(Depart(marks, one));

        // Вернулись, купили вторую — отплытие без новой отметки: разделения нет.
        string[] two = [Main, "Orca"];
        Assert.False(marks.Stays("ama"));
        Assert.Null(Depart(marks, two));
    }

    [Fact]
    public void Mark_LastsOneDeparture_EvenWhenThatDepartureDidNotSplit()
    {
        var marks = new SplitMarks();
        string[] two = [Main, "Orca"];
        Assert.True(marks.Mark("ama", true, "", atStation: true, candidates: ["Orca"]));
        // На этом отплытии «ama» на борту — ванильное отплытие, но отметка всё равно снята.
        Assert.True(marks.Stays("ama"));
        try { Assert.Null(SplitRule.Decide([new("ama", "ama", marks.Stays("ama"), true, OnBoard: true, false, 50, 1)], "Orca", two, Main, out _)); }
        finally { marks.Clear(); }
        Assert.False(marks.Stays("ama"));
        Assert.Null(Depart(marks, two));
    }

    [Fact]
    public void Mark_WithSecondSub_SplitsOnce()
    {
        var marks = new SplitMarks();
        string[] two = [Main, "Orca"];
        Assert.True(marks.Mark("ama", true, "", atStation: true, candidates: ["Orca"]));
        var plan = Depart(marks, two);
        Assert.NotNull(plan);
        Assert.Equal(["ama"], plan!.Stayers.Select(m => m.Name));
        Assert.Equal("Orca", plan.StaySub);
        Assert.False(marks.Any);
        Assert.Null(Depart(marks, two));
    }

    [Fact]
    public void Unmark_RemovesMark_AndDepartureDoesNotSplit()
    {
        var marks = new SplitMarks();
        Assert.True(marks.Mark("ama", true, "Orca", atStation: true, candidates: ["Orca"]));
        Assert.True(marks.Stays("ama"));
        Assert.True(marks.Mark("ama", false, "", atStation: true, candidates: ["Orca"]));
        Assert.False(marks.Stays("ama"));
        Assert.False(marks.Any);
        Assert.Equal("Orca", marks.StaySub);   // выбор подлодки — общий, снятие отметки его не трогает
        Assert.Null(Depart(marks, [Main, "Orca"]));
    }

    [Fact]
    public void Mark_NotAtStation_Refused_UnmarkAlwaysWorks()
    {
        var marks = new SplitMarks();
        Assert.False(marks.Mark("ama", true, "", atStation: false, candidates: ["Orca"]));
        Assert.False(marks.Stays("ama"));
        Assert.True(marks.Mark("ama", false, "", atStation: false, candidates: []));
    }

    [Fact]
    public void Prune_SecondSubSold_MarksAndChoiceGone()
    {
        var marks = new SplitMarks();
        Assert.True(marks.Mark("ama", true, "Orca", atStation: true, candidates: ["Orca"]));
        marks.Prune(["Orca"]);
        Assert.True(marks.Stays("ama"));
        marks.Prune([]);
        Assert.False(marks.Stays("ama"));
        Assert.Null(marks.StaySub);
    }

    [Fact]
    public void StaySub_UnknownSubIgnored()
    {
        var marks = new SplitMarks();
        Assert.True(marks.Mark("ama", true, "Ghost", atStation: true, candidates: ["Orca"]));
        Assert.Null(marks.StaySub);
    }
}
