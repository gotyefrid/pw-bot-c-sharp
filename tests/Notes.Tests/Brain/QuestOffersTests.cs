using System.Linq;
using Notes.Core.Brain;
using Notes.Core.Calls;
using Notes.Core.Settings;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Brain;

/// <summary>«Доступные» как у окна игры: кандидаты по уровню + проверка игры, без «не брать».</summary>
public class QuestOffersTests
{
    private static QuestInfo Quest(int id, string name) => new(id, name, 0, QuestGoals.Kill, 3518, [], []) { GiverNpc = 3518 };

    private readonly FakeWorld _world = new()
    {
        // Сохранённый список игры устарел: сданное 970 ещё там
        AvailableQuests = [Quest(970, "Сданное")],
        QuestCandidates = [Quest(970, "Сданное"), Quest(730, "Испытание силы"), Quest(2222, "Рудокоп")],
    };

    private readonly QuestSettings _settings = new() { SkipNames = ["Рудокоп"] };

    [Fact]
    public void Takes_what_game_allows_and_not_skipped()
    {
        var takeable = QuestOffers.Takeable(_world.Snapshot(), ids => CallResult.Done with { Values = [5, 0, 0] }, _settings, out var problem);

        Assert.Null(problem);
        Assert.Equal([730], takeable!.Select(q => q.Id));
    }

    [Fact]
    public void Check_failed_falls_back_to_game_list_with_reason()
    {
        var takeable = QuestOffers.Takeable(_world.Snapshot(), _ => CallResult.Refused("нет в профиле"), _settings, out var problem);

        Assert.Equal("нет в профиле", problem);
        Assert.Equal([970], takeable!.Select(q => q.Id));
    }
}
