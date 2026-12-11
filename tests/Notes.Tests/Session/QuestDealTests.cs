using System;
using System.Collections.Generic;
using Notes.Core.Actions;
using Notes.Core.Session;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;

namespace Notes.Tests.Session;

/// <summary>Разговор с NPC и задания (как у агента): «✓» только по снимку — на подставном мире.</summary>
public class QuestDealTests
{
    private const uint ElderWid = 0x80100001;

    private readonly FakeWorld _world = new() { NpcDialogOpen = false, Quests = [] };
    private readonly List<string> _acted = [];
    private int _pauses;

    /// <summary>Что «игра» делает в ответ на действие; по умолчанию — ничего.</summary>
    private Action<GameAction> _game = _ => { };

    /// <summary>Что меняется в мире, пока ждём (номер паузы с 1).</summary>
    private Action<int> _meanwhile = _ => { };

    private AgentResult Act(GameAction action)
    {
        _acted.Add(action.Name);
        _game(action);
        return new AgentResult(true, action.Name + ": ✓");
    }

    private QuestDeal Deal() => new(Act, _world.Snapshot, _ =>
    {
        _world.Wait(QuestDeal.Poll.TotalSeconds);
        _meanwhile(++_pauses);
    });

    private NpcInfo Elder()
    {
        var npc = new NpcInfo(1, ElderWid, NpcKind.Npc, NpcState.Standing, 0, new Position(3, 0, 0), "Старейшина", 0) { Tid = 3518 };
        _world.Npcs.Add(npc);
        return _world.Snapshot().Npcs[0];
    }

    [Fact]
    public void Talk_confirmed_only_when_window_opens()
    {
        var elder = Elder();
        // Игра подводит перса: окно открывается не сразу
        _meanwhile = n => _world.NpcDialogOpen = n >= 3 ? true : _world.NpcDialogOpen;

        var result = Deal().Talk(elder);

        Assert.True(result.Ok, result.Text);
        Assert.Equal(["подойти и заговорить"], _acted);
        Assert.Equal(3, _pauses);
    }

    [Fact]
    public void Talk_without_window_is_failure()
    {
        var result = Deal().Talk(Elder());

        Assert.False(result.Ok);
        Assert.Contains("не открылось", result.Text);
    }

    [Fact]
    public void Talk_closes_other_window_first()
    {
        _world.NpcDialogOpen = true;
        _game = a => _world.NpcDialogOpen = a is NpcDialogCloseAction ? false : a is TalkToAction ? true : _world.NpcDialogOpen;

        var result = Deal().Talk(Elder());

        Assert.True(result.Ok, result.Text);
        Assert.Equal(["закрыть окно NPC", "подойти и заговорить"], _acted);
    }

    [Fact]
    public void Talk_where_window_is_not_read_does_not_say_done()
    {
        _world.NpcDialogOpen = null;

        var result = Deal().Talk(Elder());

        Assert.False(result.Ok);
        Assert.Empty(_acted);
    }

    private static QuestInfo Quest(int id, string name, int parent = 0) => new(id, name, parent, QuestGoals.Kill, 3518, [], []) { GiverNpc = 3518 };

    // Окно разговора открыто с вариантами
    private void Window(params string[] options)
    {
        _world.NpcDialogOpen = true;
        _world.NpcTalk = new NpcTalk("Чем могу помочь?", options);
    }

    // Окна по порядку: ответ на любой вариант открывает следующее; null — окно закрывается. Кончились — закрывается
    private void AnswersOpen(Action? whenClosed, params string[]?[] windows)
    {
        var next = new Queue<string[]?>(windows);
        _game = a =>
        {
            if (a is not NpcDialogChooseAction)
                return;
            var options = next.Count > 0 ? next.Dequeue() : null;
            if (options is null)
            {
                (_world.NpcDialogOpen, _world.NpcTalk) = (false, null);
                whenClosed?.Invoke();
            }
            else
                Window(options);
        };
    }

    [Fact]
    public void Take_confirmed_when_quest_appears()
    {
        Window("Задание", "※До встречи");
        _game = a =>
        {
            _world.Quests = a is NpcAcceptTaskAction ? [Quest(730, "Испытание силы")] : _world.Quests;
            _world.NpcDialogOpen = a is NpcDialogCloseAction ? false : _world.NpcDialogOpen;
        };

        var result = Deal().Take(730);

        Assert.True(result.Ok, result.Text);
        Assert.Contains("✓", result.Text);
        // Окно NPC то же, что до просьбы, — закрыто, как игрок после разговора
        Assert.Equal(["взять задание 730", "закрыть окно NPC"], _acted);
        Assert.False(_world.NpcDialogOpen);
    }

    [Fact]
    public void Take_counts_subquest_as_taken()
    {
        Window("Задание");
        _game = a => _world.Quests = a is NpcAcceptTaskAction ? [Quest(731, "Первый шаг", parent: 730)] : _world.Quests;

        var result = Deal().Take(730);

        Assert.True(result.Ok, result.Text);
        Assert.Contains("подзадание 731", result.Text);
    }

    [Fact]
    public void Take_already_taken_does_nothing()
    {
        _world.Quests = [Quest(730, "Испытание силы")];

        var result = Deal().Take(730);

        Assert.True(result.Ok);
        Assert.Contains("уже", result.Text);
        Assert.Empty(_acted);
    }

    [Fact]
    public void Take_falls_back_to_window_like_a_player()
    {
        // Прямая просьба молча не сработала (так было с 730): «Задание» → строка задания → два ответа, окно закрылось — взято
        _world.AvailableQuests = [Quest(730, "Испытание силы")];
        Window("Задание", "Торговля", "※До встречи");
        AnswersOpen(() => _world.Quests = [Quest(730, "Испытание силы")],
            ["[10] Испытание силы", "※До встречи"], ["Я готов", "※До встречи"], ["Принимаю"], null);

        var result = Deal().Take(730);

        Assert.True(result.Ok, result.Text);
        Assert.Contains("через окно NPC", result.Text);
        Assert.Equal(["взять задание 730", "ответ 1 «Задание»", "ответ 1 «[10] Испытание силы»", "ответ 1 «Я готов»", "ответ 1 «Принимаю»"],
            _acted);
    }

    [Fact]
    public void Take_not_confirmed_never_says_done_and_never_says_goodbye()
    {
        _world.AvailableQuests = [Quest(730, "Испытание силы")];
        Window("Задание", "※До встречи");
        AnswersOpen(null, ["Испытание силы", "※До встречи"], ["※До встречи"]);

        var result = Deal().Take(730);

        Assert.False(result.Ok);
        Assert.DoesNotContain("✓", result.Text);
        Assert.Contains("кроме прощания", result.Text);
        Assert.DoesNotContain(_acted, a => a.Contains("До встречи"));
    }

    [Fact]
    public void Take_through_window_stops_after_step_limit()
    {
        _world.AvailableQuests = [Quest(730, "Испытание силы")];
        Window("Испытание силы");
        var endless = new string[]?[20];
        for (var i = 0; i < endless.Length; i++)
            endless[i] = ["Далее"];
        AnswersOpen(null, endless);

        var result = Deal().Take(730);

        Assert.False(result.Ok);
        Assert.Equal(QuestDeal.WindowSteps, _acted.FindAll(a => a.StartsWith("ответ")).Count);
    }

    [Fact]
    public void Take_with_closed_window_talks_to_giver_first()
    {
        var elder = Elder();
        _world.AvailableQuests = [Quest(730, "Испытание силы")];
        _game = a =>
        {
            if (a is TalkToAction)
                Window("Задание");
            if (a is NpcAcceptTaskAction)
                _world.Quests = [Quest(730, "Испытание силы")];
        };

        var result = Deal().Take(730);

        Assert.True(result.Ok, result.Text);
        Assert.Equal(["подойти и заговорить", "взять задание 730", "закрыть окно NPC"], _acted);
        Assert.Equal(ElderWid, elder.Wid);
    }

    [Fact]
    public void Return_confirmed_when_quest_leaves_list()
    {
        _world.Quests = [Quest(730, "Испытание силы")];
        Window("Сдать задание");
        _game = a => _world.Quests = a is NpcReturnTaskAction ? [Quest(740, "Следующее")] : _world.Quests;

        var result = Deal().Return(730, choice: 1);

        Assert.True(result.Ok, result.Text);
        Assert.Contains("сдано: ✓", result.Text);
        Assert.Contains("740", result.Text);
        Assert.Equal(["сдать задание 730, награда 2", "закрыть окно NPC"], _acted);
    }

    [Fact]
    public void Return_leaves_window_when_server_answered_in_it()
    {
        // После сдачи в окне — уже не разговор с NPC, а сообщение сервера с вариантами: его не закрываем, отвечает агент
        _world.Quests = [Quest(730, "Испытание силы")];
        Window("Сдать задание");
        _game = a =>
        {
            if (a is not NpcReturnTaskAction)
                return;
            _world.Quests = [];
            Window("Принять", "Отказаться");
        };

        var result = Deal().Return(730);

        Assert.True(result.Ok, result.Text);
        Assert.Equal(["сдать задание 730"], _acted);
        Assert.True(_world.NpcDialogOpen);
    }

    [Fact]
    public void Return_of_step_confirmed_when_next_step_given()
    {
        _world.Quests = [Quest(730, "Испытание силы"), Quest(731, "Первый шаг", parent: 730)];
        Window("Сдать задание");
        _game = a => _world.Quests = a is NpcReturnTaskAction ? [Quest(730, "Испытание силы"), Quest(732, "Второй шаг", parent: 730)] : _world.Quests;

        var result = Deal().Return(730);

        Assert.True(result.Ok, result.Text);
        Assert.Contains("шаг", result.Text);
        Assert.Contains("732", result.Text);
    }

    [Fact]
    public void Return_refused_when_quest_stays()
    {
        _world.Quests = [Quest(730, "Испытание силы")];
        Window("Сдать задание");

        var result = Deal().Return(730);

        Assert.False(result.Ok);
        Assert.DoesNotContain("✓", result.Text);
        Assert.Contains("не принял", result.Text);
    }

    [Fact]
    public void Return_of_quest_not_taken_is_refused_without_sending()
    {
        _world.Quests = [];
        Window("Сдать задание");

        var result = Deal().Return(730);

        Assert.False(result.Ok);
        Assert.Empty(_acted);
    }

    [Fact]
    public void Take_with_closed_window_and_unknown_npc_asks_for_it()
    {
        var result = Deal().Take(730);

        Assert.False(result.Ok);
        Assert.Contains("talk", result.Text);
        Assert.Empty(_acted);
    }
}
