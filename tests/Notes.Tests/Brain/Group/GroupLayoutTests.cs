using System.Linq;
using Notes.Core.Brain.Group;
using Notes.Core.Settings;
using Xunit;

namespace Notes.Tests.Brain.Group;

/// <summary>Решения вкладки «Группа» без окна: порядок карточек, сборка новой группы, вопрос кнопки «Задания».</summary>
public class GroupLayoutTests
{
    private static GroupInfo G(int id, params string[] members) => new() { Id = id, Server = "s", Members = [.. members] };

    [Fact]
    public void The_group_of_the_current_character_comes_first_then_by_number()
    {
        var order = GroupLayout.Order([G(3, "Йота", "Каппа"), G(1, "Альфа", "Бета"), G(2, "Гамма", "Дельта")], "дельта");

        Assert.Equal([2, 1, 3], order.Select(g => g.Id));
        Assert.Equal([1, 2, 3], GroupLayout.Order([G(3, "Й", "К"), G(1, "А", "Б"), G(2, "Г", "Д")], null).Select(g => g.Id));
        Assert.Equal([1, 2], GroupLayout.Order([G(2, "Г", "Д"), G(1, "А", "Б")], "Нет такого").Select(g => g.Id));
    }

    [Fact]
    public void Create_is_off_until_two_are_checked_and_the_text_tells_so()
    {
        var none = GroupLayout.PlanNew([new("Альфа", "s", false, false), new("Бета", "s", false, false)]);
        var one = GroupLayout.PlanNew([new("Альфа", "s", true, false), new("Бета", "s", false, false)]);

        Assert.False(none.CanCreate);
        Assert.False(one.CanCreate);
        Assert.Equal("отметьте от двух персонажей", one.Text);
        Assert.Equal("Альфа", one.Leader);
    }

    [Fact]
    public void Leader_is_the_chosen_one_among_checked_or_the_first_checked()
    {
        var first = GroupLayout.PlanNew([new("Альфа", "s", true, false), new("Бета", "s", true, false), new("Гамма", "s", false, false)]);
        var chosen = GroupLayout.PlanNew([new("Альфа", "s", true, false), new("Бета", "s", true, true)]);
        // Выбранный лидер без галочки не в счёт
        var unchecked_ = GroupLayout.PlanNew([new("Альфа", "s", true, false), new("Бета", "s", true, false), new("Гамма", "s", false, true)]);

        Assert.Equal((true, "Альфа ♛ и Бета"), (first.CanCreate, first.Text));
        Assert.Equal(["Альфа", "Бета"], first.Nicks);
        Assert.Equal(["Бета", "Альфа"], chosen.Nicks);
        Assert.Equal("Бета ♛ и Альфа", chosen.Text);
        Assert.Equal(["Альфа", "Бета"], unchecked_.Nicks);
    }

    [Fact]
    public void Characters_of_another_server_cannot_be_checked_after_the_first_one()
    {
        var plan = GroupLayout.PlanNew([new("Альфа", "a", true, false), new("Бета", "b", false, false), new("Гамма", "a", false, false)]);

        Assert.Equal("другой сервер", plan.Why["Бета"]);
        Assert.Null(plan.Why["Гамма"]);
        Assert.Null(plan.Why["Альфа"]);
        Assert.All(GroupLayout.PlanNew([new("Альфа", "a", false, false), new("Бета", "b", false, false)]).Why.Values, Assert.Null);
    }

    [Fact]
    public void Free_text_depends_on_how_many_are_free_and_whether_groups_exist()
    {
        Assert.Equal("", GroupLayout.FreeText(["А", "Б"], true));
        Assert.Contains("свободен один — Йота", GroupLayout.FreeText(["Йота"], true));
        Assert.Contains("«+ Йота»", GroupLayout.FreeText(["Йота"], true));
        Assert.Equal("Свободных персонажей нет: все открытые вкладки уже в группах.", GroupLayout.FreeText([], true));
        Assert.Contains("откройте их вкладки", GroupLayout.FreeText([], false));
    }

    [Fact]
    public void Quests_button_asks_only_when_somebody_is_not_in_quest_mode()
    {
        Assert.Equal("Переключить режим у всех участников группы на «Выполнение квестов»? «Нет» — страница заданий откроется без переключения.",
            GroupLayout.SwitchToQuestsAsk([("А", BotMode.FarmMobs, false)]));
        Assert.Equal("Переключить режим у всех участников группы на «Выполнение квестов»? Бот остановится у: Б (Бить мобов), В (Собирать ресурсы)."
                     + " «Нет» — страница заданий откроется без переключения.",
            GroupLayout.SwitchToQuestsAsk([("А", BotMode.LevelUp, true), ("Б", BotMode.FarmMobs, true), ("В", BotMode.GatherResources, true), ("Г", BotMode.Clicker, false)]));
        Assert.Empty(GroupLayout.NotInQuestMode([("А", BotMode.LevelUp), ("Б", BotMode.LevelUp)]));
        Assert.Equal(["Б", "В"], GroupLayout.NotInQuestMode([("А", BotMode.LevelUp), ("Б", BotMode.FarmMobs), ("В", BotMode.Clicker)]));
    }

    [Fact]
    public void Quests_page_of_a_group_is_the_leader_or_the_next_connected_member()
    {
        Assert.Equal("Альфа", GroupLayout.QuestsPageOf([("Альфа", true), ("Бета", true)]));
        Assert.Equal("Бета", GroupLayout.QuestsPageOf([("Альфа", false), ("Бета", true), ("Гамма", true)]));
        Assert.Null(GroupLayout.QuestsPageOf([("Альфа", false), ("Бета", false)]));
    }
}
