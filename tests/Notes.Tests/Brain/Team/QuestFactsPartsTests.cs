using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Brain.Team;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain.Team;

/// <summary>
/// Стадия подзадания у группы — путь по всему дереву карточек: у R — C1 и C2, у C2 — G1 и G2. Кто на G1, тот раньше того, кто на G2
/// (третий уровень), а не одна стадия «C2»; «одно из» у верхнего — каждое своим ключом, как раньше.
/// </summary>
public class QuestFactsPartsTests
{
    private static readonly QuestInfo R = new(60, "R", 0, QuestGoals.Parts, 0, [], []);
    private static readonly QuestInfo C1 = new(61, "C1", 60, QuestGoals.Kill, 100, [new QuestTarget(300, 5, 0)], []);
    private static readonly QuestInfo C2 = new(62, "C2", 60, QuestGoals.Parts, 0, [], []);
    private static readonly QuestInfo G1 = new(63, "G1", 62, QuestGoals.Kill, 100, [new QuestTarget(300, 5, 0)], []);
    private static readonly QuestInfo G2 = new(64, "G2", 62, QuestGoals.Kill, 100, [new QuestTarget(300, 5, 0)], []);

    private readonly Dictionary<int, QuestCard> _cards = new()
    {
        [60] = new QuestCard(R) { Parts = [C1, C2] },
        [62] = new QuestCard(C2) { Parts = [G1, G2] },
    };

    private QuestFacts On(string nick, params QuestInfo[] journal)
        => QuestFacts.Of(new FakeWorld { Name = nick, Quests = journal.ToList() }.Snapshot(),
            [new QuestPlanStep(QuestStepKind.Do, journal.Last(), null, "")], _ => true, new Dictionary<int, uint>(), [],
            id => _cards.TryGetValue(id, out var card) ? card : null, null);

    [Fact]
    public void Third_level_parts_ordered_by_full_path()
    {
        var g1 = On("Альфа", R, C2, G1);
        var g2 = On("Бета", R, C2, G2);
        var c1 = On("Гамма", R, C1);

        Assert.Equal(60, g1.Steps[0].Root);
        Assert.True(TeamStep.Compare(g1.Steps[0], g2.Steps[0]) < 0);
        Assert.True(TeamStep.Compare(c1.Steps[0], g1.Steps[0]) < 0);
        // Группа делает G1, пока кто-то на нём; ушедший на G2 ждёт
        var choice = TeamPlanner.Choose([g2, g1]);
        Assert.Equal(63, choice.Step!.Step.Quest);
        Assert.Equal("Бета сделал, Альфа нужен", string.Join(", ", choice.Step.Roles.Select(r => $"{r.Nick} {r.Name}")));
    }

    [Fact]
    public void Options_of_top_each_own_key()
    {
        _cards[60] = new QuestCard(R with { Options = [C1, C2] });

        Assert.Equal(61, On("Альфа", R, C1).Steps[0].Root);
        Assert.Equal(62, On("Бета", R, C2, G1).Steps[0].Root);
        // Под выбранным вариантом — тоже по дереву
        Assert.True(TeamStep.Compare(On("Бета", R, C2, G1).Steps[0], On("Гамма", R, C2, G2).Steps[0]) < 0);
    }
}
