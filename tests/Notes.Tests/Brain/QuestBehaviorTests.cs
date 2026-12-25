using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Quests;
using Notes.Core.Control;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Newtonsoft.Json.Linq;
using Notes.Tests.Fakes;
using Xunit;
using Bricks = Notes.Tests.Travel.Bricks;

namespace Notes.Tests.Brain;

/// <summary>«Прокачать друида»: взять первое задание, найти мобов цели (бьёт их бой из «Общего»), ходить «умно», сдавать и закрывать окно NPC.</summary>
public class QuestBehaviorTests
{
    private const int StartTask = 1177;
    private const uint Mentor = 3518;
    private const uint Elder = 2206;
    private const uint Moth = 1000;

    // «Рудокоп» — в списке «не брать» по умолчанию: первым берётся «Первое приключение»
    private readonly FakeWorld _world = new()
    {
        Quests = [],
        AvailableQuests =
        [
            new QuestInfo(64250, "Рудокоп", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 2222 },
            new QuestInfo(StartTask, "Первое приключение", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = Mentor },
        ],
    };
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private readonly WorldRequests _requests = new();
    private readonly List<LogEntry> _log = [];

    private sealed class ListSink(List<LogEntry> entries) : ILogSink
    {
        public void Write(LogEntry entry) => entries.Add(entry);
    }

    private readonly QuestOrders _orders = new();
    private readonly Dictionary<int, List<Position>> _points = [];
    private readonly Dictionary<int, QuestScript> _scripts = [];
    private readonly List<QuestHint> _hints = [];
    private readonly Dictionary<int, QuestCard> _cards = [];
    private MineSources _mines = MineSources.Empty;
    private List<TeleportMaster>? _masters;
    private string? _stopped;
    private readonly List<string> _alerts = [];
    private IBotRunner? _brain;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _world);

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    public QuestBehaviorTests()
    {
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _world.AddSkill(_settings.Combat.AttackSkillId);
    }


    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;

            _brain = BotModes.Create(BotMode.LevelUp, new ActionRunner(new GameControl(_actions, requests: _requests, driver: Driver), NullLogger.Instance),
                new ClassSkills(), _settings, new Logger { MinLevel = LogLevel.Debug }.AddSink(new ListSink(_log)).For("мозг"), random: new Random(1),
                quests: new QuestGuide(new GuidePoints(_points), _scripts)
                {
                    Card = id => _cards.TryGetValue(id, out var card) ? card : null,
                    Mines = () => _mines,
                    Masters = _masters is null ? null : _ => _masters,
                    Orders = _orders,
                    Hints = _hints,
                }, land: _land, alert: _alerts.Add);
            _brain.StopRequested += reason => _stopped = reason;
            return _brain;
        }
    }

    private void Tick(double seconds = 0.25) => Brain.Tick(_world.Wait(seconds).Snapshot());

    private NpcInfo AddNpc(uint wid, uint tid, string name, float distance)
    {
        var npc = new NpcInfo(wid, wid, NpcKind.Npc, NpcState.Standing, 0, new Position(distance, 0, 0), name, 0) { Tid = (int)tid };
        _world.Npcs.Add(npc);
        return npc;
    }

    private NpcInfo AddMob(uint wid, uint tid, string name, float distance)
    {
        var mob = new NpcInfo(wid, wid, NpcKind.Mob, NpcState.Standing, 0, new Position(distance, 0, 0), name, 0) { Tid = (int)tid };
        _world.Npcs.Add(mob);
        return mob;
    }

    private static QuestInfo KillMoths(int done, uint awardNpc = Elder)
        => new(1204, "Посетить Город Оборотней", 0, QuestGoals.Kill, awardNpc, [new QuestTarget(Moth, 10, done)], []);

    [Fact]
    public void AsksGameToReadQuests()
    {
        Tick();

        Assert.True(_requests.Quests);
    }

    // Предмет с моба падает не каждый раз: 200 убийств впустую — бьём дальше, не откладываем, не встаём и не пишем в Telegram; на 201-м
    // выпал — идём сдавать
    [Fact]
    public void ItemNotDropping200Kills_KeepsKilling_ThenTurnsIn()
    {
        const uint wand = 11531;
        _points[(int)Moth] = [new Position(0, 0, 0)];
        AddNpc(0x80103F91, Elder, "Старейшина", 2);
        _world.AvailableQuests = [];
        _world.Quests = [new QuestInfo(1204, "Мотыльки", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 0, 0) { DropItem = wand, DropNeed = 1 }], [])];
        _world.QuestItems = [];
        _settings.Loot.Enabled = false;

        for (uint k = 0; k <= 200; k++)
        {
            var mob = AddMob(0x80200100 + k, Moth, "Мотылёк", 10);
            for (var i = 0; i < 4; i++)
                Tick(2);
            Assert.Contains($"select {mob.Wid:X}", _actions.Calls);
            _world.TargetWid = mob.Wid;
            _world.Replace(mob, m => m with { State = NpcState.Dead });
            if (k == 200)
                _world.QuestItems = [new InventoryItem(0, (int)wand, 0, 1, null, null)];
            Tick();
            _world.TargetWid = 0;
            _world.Npcs.RemoveAll(n => n.Wid == mob.Wid);
        }
        Assert.DoesNotContain("return-task 1204", _actions.Calls);
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains("return-task 1204", _actions.Calls);
        Assert.Null(_stopped);
        Assert.Empty(_alerts);
        Assert.DoesNotContain(_log, e => e.Message.Contains("откладыва"));
    }

    [Fact]
    public void NoQuests_DriverToMentorTalkReach()
    {
        AddNpc(0x80103F91, Mentor, "Наставница", 30);

        Tick();
        Tick();

        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void NoQuestsMentorNotSeen_DriverToHerGuidePoint()
    {
        _points[(int)Mentor] = [new Position(100, 5, 40)];

        Tick();

        Assert.Equal([$"drive (100,0; 40,0; h 5,0) дальность 3 — NPC {Mentor}"], _actions.Calls);
    }

    [Fact]
    public void MentorComesInSight_SameTripGoesToHer()
    {
        _points[(int)Mentor] = [new Position(100, 0, 0)];
        Tick();

        AddNpc(0x80103F91, Mentor, "Наставница", 95);
        Tick();

        Assert.Equal([$"drive (100,0; 0,0; h 0,0) дальность 3 — NPC {Mentor}", "drive отпущен",
            "drive (95,0; 0,0; h 0,0) дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void MentorInTalkReach_StandsThenHello()
    {
        AddNpc(0x80103F91, Mentor, "Наставница", 30);
        Tick();

        // Подошли на 4,5 м, водитель ещё не сказал «дошёл»
        _world.Position = new Position(26, 0, 0);
        Tick();
        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 3 — Наставница", "drive (26,0; 0,0; h 0,0) стоять"], _actions.Calls);

        // Полсекунды стоит — «привет»: на последнем шаге сервер его теряет
        Tick();
        Tick();
        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 3 — Наставница", "drive (26,0; 0,0; h 0,0) стоять", "npc-hello"], _actions.Calls);
    }

    // Прошлый «привет» был только что (взяли задание, следующее — у того же NPC): сервер принимает новый через 2 с — ждём, а не теряем 4 с
    [Fact]
    public void SecondHello_NotBeforeServerAcceptsIt()
    {
        AddNpc(0x80103F91, Mentor, "Наставница", 3);
        _world.AvailableQuests = [.. _world.AvailableQuests!, new QuestInfo(1178, "Второе", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = Mentor }];
        _world.NpcDialogOpen = false;
        DateTime? hello = null;
        var hellos = 0;
        var seen = 0;
        for (var i = 0; i < 60 && _actions.Calls.Count(x => x.StartsWith("accept-task")) < 2; i++)
        {
            Tick();
            for (; seen < _actions.Calls.Count; seen++)
                switch (_actions.Calls[seen])
                {
                    case "npc-hello":
                        _world.NpcDialogOpen = hello is null || (_world.Time - hello.Value).TotalSeconds >= 2;
                        (hello, hellos) = (_world.Time, hellos + 1);
                        break;
                    case "npc-back":
                        _world.NpcDialogOpen = false;
                        break;
                    case $"accept-task 1177":
                        _world.Quests = [new QuestInfo(StartTask, "Первое приключение", 0, QuestGoals.Parts, 0, [], [])];
                        _world.AvailableQuests!.RemoveAll(q => q.Id == StartTask);
                        break;
                }
        }

        Assert.Contains("accept-task 1178", _actions.Calls);
        Assert.Equal(2, hellos);
        Assert.DoesNotContain(_log, e => e.Message.Contains("«привет» ещё раз"));
    }

    [Fact]
    public void MentorNear_SaysHelloTakesFirstQuestAndClosesWindow()
    {
        AddNpc(0x80103F91, Mentor, "Наставница", 3);

        Tick();
        Assert.Equal(["npc-hello"], _actions.Calls);

        // Окно открывает ответ сервера — берём через секунду
        Tick(0.5);
        Assert.Equal(["npc-hello"], _actions.Calls);
        Tick(0.6);
        Assert.Equal(["npc-hello", "accept-task 1177"], _actions.Calls);

        _world.Quests = [new QuestInfo(StartTask, "Первое приключение", 0, QuestGoals.Parts, 0, [], [])];
        Tick();
        Assert.Equal(["npc-hello", "accept-task 1177", "npc-back"], _actions.Calls);
    }

    [Fact]
    public void HelloAnswerLate_DealWaitsForNpcWindow()
    {
        _world.NpcDialogOpen = false;
        AddNpc(0x80103F91, Mentor, "Наставница", 3);

        Tick();
        Assert.Equal(["npc-hello"], _actions.Calls);

        // Ответа на «привет» ещё нет — через секунду не берём
        Tick(1.5);
        Assert.Equal(["npc-hello"], _actions.Calls);

        _world.NpcDialogOpen = true;
        Tick(0.1);
        Assert.Equal(["npc-hello", "accept-task 1177"], _actions.Calls);
    }

    // Окно так и не открылось (после перезахода сервер не ответил) — «привет» ещё раз, задание вслепую не просим
    [Fact]
    public void HelloNotAnswered_SaysHelloAgain_NotDealBlind()
    {
        _world.NpcDialogOpen = false;
        AddNpc(0x80103F91, Mentor, "Наставница", 3);

        Tick();
        Tick(4.1);
        Tick();
        Tick();

        Assert.Equal(["npc-hello", "npc-hello"], _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Задание 1177: окно NPC не открылось — «привет» ещё раз");

        _world.NpcDialogOpen = true;
        Tick(0.1);
        Assert.Equal("accept-task 1177", _actions.Calls.Last());
    }

    // Счёт «привет» без ответа — свой у каждого задания: две неудачи у прошлого не урезают попытки у следующего
    [Fact]
    public void HelloCount_ResetsForNextTask()
    {
        _world.NpcDialogOpen = false;
        _world.AvailableQuests!.Add(new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 11534 });
        AddNpc(0x80103F91, Mentor, "Наставница", 3);
        AddNpc(0x80104103, 11534, "Дрессировщик Лисюэ", 3);
        Tick();
        Tick(4.1);
        Tick();
        Tick();
        Tick(4.1);
        Assert.Equal(2, _log.Count(e => e.Message == "Задание 1177: окно NPC не открылось — «привет» ещё раз"));

        _settings.Quests.SkipNames.Add("Первое приключение");
        Brain.UpdateSettings(_settings);
        Tick(1.1);
        Tick();
        Tick(4.1);
        Tick();

        Assert.DoesNotContain(_actions.Calls, call => call.StartsWith("accept-task"));
        Assert.Contains(_log, e => e.Message == "Задание 5910: окно NPC не открылось — «привет» ещё раз");
    }

    // Как в игре со служебным заданием: засчиталось само, и игра открыла окно с одним вариантом — отвечаем им, идём дальше
    [Fact]
    public void GameOpensWindowWithOneOption_AnswersWhileWalking()
    {
        _world.Quests = [KillMoths(3)];
        _points[(int)Moth] = [new Position(200, 0, 0)];
        Tick();
        Assert.StartsWith("drive", _actions.Calls.Single());

        _world.Quests = [KillMoths(3), new QuestInfo(2671, "В Портовый город", 2653, QuestGoals.Talk, 3377, [], [])];
        _world.NpcDialogOpen = true;
        _world.NpcTalk = new NpcTalk("Отправляйтесь к Портовому городу", ["Хорошо."]);
        Tick();
        Tick(1.1);

        Assert.Equal("npc-choose 0", _actions.Calls.Last());
        Assert.Single(_actions.Calls, "npc-choose 0");
    }

    // Окно NPC в своём разговоре (взяли задание — журнал сменился) — его закрывает разговор, а не ответ «единственным вариантом»
    [Fact]
    public void OwnDealWindowWithOneOption_NotAnswered()
    {
        AddNpc(0x80103F91, Mentor, "Наставница", 3);
        _world.NpcDialogOpen = true;
        _world.NpcTalk = new NpcTalk("Здравствуй, путник", ["Первое приключение"]);
        Tick();
        Tick(1.1);
        Assert.Equal(["npc-hello", "accept-task 1177"], _actions.Calls);

        _world.Quests = [new QuestInfo(StartTask, "Первое приключение", 0, QuestGoals.Parts, 0, [], [])];
        Tick(1.1);
        Tick(0.25);
        _world.NpcDialogOpen = false;
        Tick();

        Assert.Equal(["npc-hello", "accept-task 1177", "npc-back"], _actions.Calls);
    }

    // Как с кузнецом в игре: стоим над NPC (2 м по карте), а он на 10 м ниже — сервер не слышит («Служба недоступна»)
    [Fact]
    public void MentorNearOnMapButFarBelow_WaitsThenDefers()
    {
        // Подождав, задание откладываем (бот делает другие), а не останавливаемся; других нет — ждём срока, не откладывая снова
        var npc = AddNpc(0x80103F91, Mentor, "Наставница", 2);
        _world.Replace(npc, n => n with { Position = n.Position with { Height = -10 } });

        Tick();
        Assert.DoesNotContain("npc-hello", _actions.Calls);

        for (var i = 0; i < 150; i++)
            Tick();
        Assert.DoesNotContain("npc-hello", _actions.Calls);
        Assert.Null(_stopped);
        Assert.Single(_log, e => e.Message.Contains("Наставница ниже на 10 м — не подойти, чтобы заговорить — делаю другие"));
    }

    [Fact]
    public void MentorOnLakeBottom_WaitsWhileDriverDives_ThenDefers()
    {
        // Наставница на дне озера: доплыли до места над ней, водитель ныряет — не откладываем, пока поход идёт; кончился, а она
        // всё ещё на 10 м ниже — через 10 с откладываем
        var npc = AddNpc(0x80103F91, Mentor, "Наставница", 30);
        _world.Replace(npc, n => n with { Position = n.Position with { Height = -10 } });
        Tick();
        Assert.Single(_actions.Calls, c => c.StartsWith("drive ("));

        _world.Position = npc.Position with { X = npc.Position.X - 2, Height = 0 };
        for (var i = 0; i < 80; i++)
            Tick();
        Assert.DoesNotContain(_log, e => e.Message.Contains("не подойти, чтобы заговорить"));

        Driver.Finish(DriveStatus.Arrived, "ближе не встать: до цели 10,2 м");
        for (var i = 0; i < 50; i++)
            Tick();
        Assert.Null(_stopped);
        Assert.Contains(_log, e => e.Message.Contains("Наставница ниже на 10 м — не подойти, чтобы заговорить — делаю другие"));
    }

    [Fact]
    public void MentorBelow_DriveNeverEnds_DefersAfterMinute()
    {
        // Водитель не кончает поход (застрял, а сам не заметил): у NPC под нами ждём его не дольше минуты, потом откладываем
        var npc = AddNpc(0x80103F91, Mentor, "Наставница", 30);
        _world.Replace(npc, n => n with { Position = n.Position with { Height = -10 } });
        Tick();
        _world.Position = npc.Position with { X = npc.Position.X - 2, Height = 0 };
        for (var i = 0; i < 230; i++)
            Tick();
        Assert.DoesNotContain(_log, e => e.Message.Contains("делаю другие"));

        for (var i = 0; i < 20; i++)
            Tick();
        Assert.Null(_stopped);
        Assert.Contains(_log, e => e.Message.Contains("Наставница ниже на 10 м — не добрался за 60 с — делаю другие"));
    }

    [Fact]
    public void MentorBelow_LeftAndCameBack_DriveWaitStartsAgain()
    {
        // Ждали поход над Наставницей 20 с, отошли (вышли из «выше/ниже»), вернулись — минута ожидания снова целиком, а не остаток
        var npc = AddNpc(0x80103F91, Mentor, "Наставница", 30);
        _world.Replace(npc, n => n with { Position = n.Position with { Height = -10 } });
        Tick();
        var above = npc.Position with { X = npc.Position.X - 2, Height = 0 };
        _world.Position = above;
        for (var i = 0; i < 80; i++)
            Tick();
        _world.Position = above with { X = above.X - 20 };
        Tick();
        _world.Position = above;
        for (var i = 0; i < 200; i++)
            Tick();

        Assert.DoesNotContain(_log, e => e.Message.Contains("делаю другие"));
    }

    [Fact]
    public void MentorUnderWaterBelowUs_NoDriveYet_DrivesToDive()
    {
        // Висим над Наставницей на дне озера, похода к ней не было: не ждать 10 с и откладывать, а дать поход — водитель нырнёт
        _land = FakeLand.Flat(-12, Notes.Core.GameFiles.SceneWater.Of([new Notes.Core.GameFiles.SceneWater.Area(1, -20, -20, 2, 20, 20, 0,
            Enumerable.Repeat((byte)1, 400).ToArray())]));
        var npc = AddNpc(0x80103F91, Mentor, "Наставница", 2);
        _world.Replace(npc, n => n with { Position = n.Position with { Height = -12 } });

        Tick();
        Tick();

        Assert.Equal(["drive (2,0; 0,0; h -12,0) дальность 3 — Наставница"], _actions.Calls);
    }

    // Помост 4 м (x 10…20, y 0…10) и пандус к нему с запада (x 0…10, y 0…4, 22°); Наставница на нём у края, мы под ней
    private void MentorOnDais()
    {
        _land = FakeLand.Flat(0, null, Bricks.Box(10, 0, -1, 20, 10, 4), Bricks.Ramp(0, 0, -1, 10, 4, 0, 4));
        _world.Position = new Position(8.8f, 0, 8);
        var npc = AddNpc(0x80103F91, Mentor, "Наставница", 11);
        _world.Replace(npc, n => n with { Position = new Position(11, 4, 8) });
    }

    [Fact]
    public void MentorOnDaisAbove_DriverLeadsUp()
    {
        // Раньше — ждать 10 с и «выше на 4 м — не подойти»; на её пол ведёт водитель
        MentorOnDais();

        Tick();
        Tick();

        Assert.Equal(["drive (11,0; 8,0; h 4,0) дальность 3 — Наставница"], _actions.Calls);
        Assert.Null(_stopped);
    }

    [Fact]
    public void MentorOnDaisAbove_DriverCouldNotGetUp_WaitsThenDefers()
    {
        MentorOnDais();
        Tick();

        Driver.Finish(DriveStatus.Arrived, "ближе нельзя");
        for (var i = 0; i < 50; i++)
            Tick();

        Assert.Null(_stopped);
        Assert.Contains(_log, e => e.Message.Contains("выше на 4 м — не подойти, чтобы заговорить — делаю другие"));
    }

    [Fact]
    public void QuestMobHighAbove_WalksCloser()
    {
        // 15 м по карте, 12 м выше — 19 м по прямой, дальше 18
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 15);
        _world.Replace(moth, m => m with { Position = m.Position with { Height = 12 } });
        _world.TargetWid = moth.Wid;

        Tick();

        Assert.StartsWith("drive (15,0; 0,0; h 12,0) дальность 15", _actions.Calls.Single());
    }

    [Fact]
    public void QuestMobInRange_SelectsThenCombatHitsWithItsSkill()
    {
        _settings.Combat.UseSkill = true;
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 12);
        AddMob(0x80103E72, 3303, "Малая росянка", 5);

        Tick();
        Assert.Equal([$"select {moth.Wid:X}"], _actions.Calls);

        _world.TargetWid = moth.Wid;
        Tick();
        // Бьёт бой из «Общего»: скилл из настроек «как кнопкой» по текущей цели, а не пакет по WID
        Assert.Equal($"apply {_settings.Combat.AttackSkillId} 0", _actions.Calls.Last());
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("cast"));
    }

    // Жалоба из игры: моб умер, а скилл по нему ждал подтверждения 8 с — бот стоял
    [Fact]
    public void QuestMobDied_NextOneWithoutWaitingForSkillTimeout()
    {
        _settings.Combat.UseSkill = true;
        _settings.Loot.Enabled = false;
        _world.Quests = [KillMoths(3)];
        var first = AddMob(0x80103FA7, Moth, "Малахитовый мотыль", 10);
        var second = AddMob(0x80103FA5, Moth, "Малахитовый мотыль", 15);
        Tick();
        _world.TargetWid = first.Wid;
        Tick();
        Assert.Equal($"apply {_settings.Combat.AttackSkillId} 0", _actions.Calls.Last());

        // Скилл ещё ждёт подтверждения, а моб умер (цель у перса осталась на нём)
        _world.Replace(first, m => m with { State = NpcState.Dead });
        Tick();
        Tick();
        Assert.Equal($"select {second.Wid:X}", _actions.Calls.Last());

        _world.TargetWid = second.Wid;
        Tick();
        Assert.Equal($"apply {_settings.Combat.AttackSkillId} 0", _actions.Calls.Last());
        Assert.Equal(2, _actions.Calls.Count(c => c.StartsWith("apply")));
    }

    [Fact]
    public void Aggressor_BeatenBeforeQuestMob()
    {
        _settings.Combat.UseSkill = true;
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 10);
        var wolf = new NpcInfo(0x80103E72, 0x80103E72, NpcKind.Mob, NpcState.Attacking, FakeWorld.HostWid, new Position(6, 0, 0), "Волк", 0) { Tid = 3303 };
        _world.Npcs.Add(wolf);
        _world.TargetWid = moth.Wid;

        Tick();

        Assert.Equal([$"select {wolf.Wid:X}"], _actions.Calls);
    }

    [Fact]
    public void Aggressor_TakesOverFightWithQuestMob()
    {
        _settings.Combat.UseSkill = true;
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 10);
        Tick();
        _world.TargetWid = moth.Wid;
        Tick();
        Assert.Equal("apply", _actions.Calls.Last().Split(' ')[0]);

        var wolf = new NpcInfo(0x80103E72, 0x80103E72, NpcKind.Mob, NpcState.Attacking, FakeWorld.HostWid, new Position(6, 0, 0), "Волк", 0) { Tid = 3303 };
        _world.Npcs.Add(wolf);
        Tick();

        Assert.Equal($"select {wolf.Wid:X}", _actions.Calls.Last());
    }

    [Fact]
    public void QuestMobNotKilledInTime_DroppedForNextOne()
    {
        _settings.Combat.UseSkill = true;
        _world.Quests = [KillMoths(3)];
        var stuck = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 10);
        var other = AddMob(0x80103FA1, Moth, "Малахитовый мотыль", 16);
        Tick();
        _world.TargetWid = stuck.Wid;
        for (var i = 0; i < 42; i++)
            Tick(1);

        Assert.Contains("unselect", _actions.Calls);
        _world.TargetWid = 0;
        Tick();
        Tick();
        Assert.Equal($"select {other.Wid:X}", _actions.Calls.Last());
    }

    // Предел погони (QuestSettings.FightRadius, 60 м от места, где моб стоял при выборе)
    private NpcInfo ChaseSetup(out NpcInfo moth)
    {
        _world.Quests = [KillMoths(3)];
        moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 40);
        _world.TargetWid = moth.Wid;
        Tick();
        Assert.StartsWith("drive (40,0", _actions.Calls.Single());
        _actions.Calls.Clear();
        return moth;
    }

    [Fact]
    public void FightRadius_MobRunsFarFromWhereChosen_NotChasedTakesAnother()
    {
        var moth = ChaseSetup(out _);
        var other = AddMob(0x80103FA1, Moth, "Малахитовый мотыль", 16);

        // Моб ушёл на 70 м от места выбора и нас не бьёт
        _world.Replace(moth, m => m with { Position = new Position(110, 0, 0) });
        Tick();
        _world.TargetWid = 0;
        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive цель (110"));
        Assert.Equal($"select {other.Wid:X}", _actions.Calls.Last());
        Assert.Contains(_log, e => e.Message.Contains("ушёл за предел") && e.Message.Contains("не гонюсь"));

        // Вернулся — того же заново не берём (он в списке пропуска)
        _world.Replace(moth, m => m with { Position = new Position(50, 0, 0) });
        _world.Npcs.Remove(other);
        _actions.Calls.Clear();
        Tick();
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("80103FA0"));
    }

    [Fact]
    public void FightRadius_MobHitsUs_ChasedAnywhere()
    {
        var moth = ChaseSetup(out _);

        _world.Replace(moth, m => m with { Position = new Position(110, 0, 0), TargetWid = FakeWorld.HostWid, State = NpcState.Attacking });
        Tick();

        Assert.DoesNotContain(_log, e => e.Message.Contains("ушёл за предел"));

        // В список пропуска не попал: пришёл обратно — берётся как обычный моб цели
        _world.Replace(moth, m => m with { Position = new Position(10, 0, 0), TargetWid = 0, State = NpcState.Standing });
        _world.TargetWid = 0;
        _actions.Calls.Clear();
        for (var i = 0; i < 10; i++)
            Tick();
        Assert.Contains($"select {moth.Wid:X}", _actions.Calls);
    }

    [Fact]
    public void FightRadius_Zero_ChasedAsBefore()
    {
        _settings.Quests.FightRadius = 0;
        var moth = ChaseSetup(out _);

        _world.Replace(moth, m => m with { Position = new Position(400, 0, 0) });
        Tick();

        Assert.StartsWith("drive цель (400,0", _actions.Calls.Last());
    }

    [Fact]
    public void QuestMobTooFar_DriverIntoCastRange()
    {
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 40);
        _world.TargetWid = moth.Wid;

        Tick();

        Assert.Equal(["drive (40,0; 0,0; h 0,0) дальность 15 — Малахитовый мотыль"], _actions.Calls);
    }

    // Владелец: выбор в цель и подход на удар — разное. В цель — сразу с 60 м, подходим автопутём, бой до подхода не бьёт
    [Fact]
    public void QuestMobFar_SelectedAtOnce_WalkingWithoutFight()
    {
        _settings.Combat.UseSkill = true;
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 40);

        Tick();
        Assert.Equal([$"select {moth.Wid:X}", "drive (40,0; 0,0; h 0,0) дальность 15 — Малахитовый мотыль"], _actions.Calls);

        _world.TargetWid = moth.Wid;
        Tick();
        Tick();
        Assert.Equal(2, _actions.Calls.Count);
    }

    [Fact]
    public void QuestMobSelectedFromFar_GoneFromSight_Unselected()
    {
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 40);
        Tick();
        _world.TargetWid = moth.Wid;

        _world.Npcs.Remove(moth);
        Tick();

        Assert.Contains("unselect", _actions.Calls);
    }

    [Fact]
    public void QuestMobMoves_DriverGetsNewGoalOfSameTrip()
    {
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 40);
        _world.TargetWid = moth.Wid;
        Tick();

        _world.Replace(moth, m => m with { Position = new Position(50, 0, 0) });
        Tick();

        Assert.Equal(["drive (40,0; 0,0; h 0,0) дальность 15 — Малахитовый мотыль", "drive цель (50,0; 0,0; h 0,0)"], _actions.Calls);
    }

    [Fact]
    public void QuestMobInRange_StopsDriving()
    {
        _world.Quests = [KillMoths(3)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 40);
        _world.TargetWid = moth.Wid;
        Tick();

        _world.Position = new Position(25, 0, 0);
        Tick();

        Assert.Equal("drive (25,0; 0,0; h 0,0) стоять", _actions.Calls[1]);
    }

    [Fact]
    public void NoQuestMobAround_GoesWhereTheyLive()
    {
        _world.Quests = [KillMoths(3)];
        _points[(int)Moth] = [new Position(300, 0, 0), new Position(120, 0, 0)];

        Tick();

        Assert.Equal([$"drive (120,0; 0,0; h 0,0) — месту, где водятся моб {Moth}"], _actions.Calls);
        Assert.Equal(2, Driver.Options!.Tolerance);
    }

    [Fact]
    public void AvoidAggroSetting_QuestWalkGoesAroundAggro()
    {
        _settings.Walk.AvoidAggro = true;
        _settings.Walk.AggroMargin = 7;
        _world.Quests = [KillMoths(3)];
        _points[(int)Moth] = [new Position(120, 0, 0)];

        Tick();

        Assert.True(Driver.Options!.AvoidAggro);
        Assert.Equal(7, Driver.Options.AggroMargin);
    }

    [Fact]
    public void SpotOffMesh_GoesToNextSpot()
    {
        _world.Quests = [KillMoths(3)];
        _points[(int)Moth] = [new Position(300, 0, 0), new Position(120, 0, 0)];
        Tick();

        Driver.Finish(DriveStatus.Failed, "не дойти: цель вне сетки");
        Tick();
        Tick();

        Assert.Equal([$"drive (120,0; 0,0; h 0,0) — месту, где водятся моб {Moth}", $"drive (300,0; 0,0; h 0,0) — месту, где водятся моб {Moth}"],
            _actions.Calls.Where(c => c.StartsWith("drive (")));
        Assert.Null(_stopped);
    }

    [Fact]
    public void FlightRefusedToSpot_WhileFlying_WalksThereNotGivesUp()
    {
        // Летит к месту задания, полёт отказал («цель в теле»: точка справочника под землёй) — сесть и идти пешком к тому же месту;
        // место не «недостижимое»: раньше сел, дошёл почти до места, а задание уже было отложено как «не дойти»
        _world.Quests = [KillMoths(3)];
        _points[(int)Moth] = [new Position(120, 0, 0)];
        _world.Flying = true;
        Tick();

        Driver.Finish(DriveStatus.Failed, "не долететь: цель в теле: свободного места ближе 8 м нет");
        Tick();
        Assert.Contains("посадке", _actions.Calls.Last(c => c.StartsWith("drive (")));

        _world.Flying = false;
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Tick();

        var walk = _actions.Calls.Last(c => c.StartsWith("drive ("));
        Assert.Equal($"drive (120,0; 0,0; h 0,0) — месту, где водятся моб {Moth}", walk);
        Assert.DoesNotContain(_log, e => e.Message.Contains("не дойти"));
        Assert.Null(_stopped);
    }

    [Fact]
    public void AllSpotsOffMesh_DoesOtherQuest()
    {
        var other = new QuestInfo(1300, "Другое", 0, QuestGoals.Kill, Elder, [new QuestTarget(2000, 5, 0)], []);
        _world.Quests = [KillMoths(3), other];
        _points[(int)Moth] = [new Position(120, 0, 0)];
        _points[2000] = [new Position(500, 0, 0)];
        Tick();

        Driver.Finish(DriveStatus.Failed, "не дойти: цель вне сетки");
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Equal("drive (500,0; 0,0; h 0,0) — месту, где водятся моб 2000", _actions.Calls.Last(c => c.StartsWith("drive (")));
        Assert.Null(_stopped);
    }

    [Fact]
    public void TakenQuestUnderSkippedParent_IsNotDone()
    {
        var parent = new QuestInfo(1400, "Трудное задание", 0, QuestGoals.Parts, 0, [], []);
        var hard = new QuestInfo(1401, "Убить вожаков", 1400, QuestGoals.Kill, Elder, [new QuestTarget(2000, 5, 0)], []);
        var other = new QuestInfo(1300, "Другое", 0, QuestGoals.Kill, Elder, [new QuestTarget(2100, 5, 0)], []);
        _world.Quests = [parent, hard, other];
        _points[2000] = [new Position(50, 0, 0)];
        _points[2100] = [new Position(500, 0, 0)];
        _settings.Quests.SkipNames.Add("Трудное задание");
        Tick();

        Assert.Equal("drive (500,0; 0,0; h 0,0) — месту, где водятся моб 2100", _actions.Calls.Last(c => c.StartsWith("drive (")));
    }

    // «Путь героя» — подзадание «Отважного сердца» из «не брать» (родитель сдаётся сам): вожаков набили для другого задания —
    // старейшина в 2 м по пути, сдаём; родителю — ничего
    [Fact]
    public void SkippedQuestDoneByTheWay_NpcNear_TurnedIn()
    {
        SkippedHero(done: 5, elderAt: 2);
        AddNpc(0x801000FD, Elder, "Старейшина", 2);

        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "return-task 1401"], _actions.Calls);
    }

    [Fact]
    public void SkippedQuestNotDone_NpcNear_NotDoneNorTurnedIn()
    {
        SkippedHero(done: 3, elderAt: 2);
        AddNpc(0x801000FD, Elder, "Старейшина", 2);

        Tick();
        Tick(1.1);

        Assert.DoesNotContain("npc-hello", _actions.Calls);
        Assert.Equal("drive (-500,0; 0,0; h 0,0) — месту, где водятся моб 2100", _actions.Calls.Last(c => c.StartsWith("drive (")));
    }

    // Старейшина в 300 м в другую сторону от дела (крюк 600 м) — не сдаём
    [Fact]
    public void SkippedQuestDone_NpcFar_NotTurnedIn()
    {
        SkippedHero(done: 5, elderAt: 300);

        Tick();

        Assert.Equal("drive (-500,0; 0,0; h 0,0) — месту, где водятся моб 2100", _actions.Calls.Last(c => c.StartsWith("drive (")));
    }

    // Родитель «Отважное сердце» (из подзаданий, сдаётся сам, в «не брать»), его «Путь героя» — убить 5 вожаков (2000),
    // сдать старейшине; «Другое» — мобы 2100 в 500 м за спиной
    private void SkippedHero(int done, float elderAt)
    {
        var parent = new QuestInfo(1400, "Отважное сердце", 0, QuestGoals.Parts, 0, [], []);
        var hero = new QuestInfo(1401, "Путь героя", 1400, QuestGoals.Kill, Elder, [new QuestTarget(2000, 5, done)], []);
        var other = new QuestInfo(1300, "Другое", 0, QuestGoals.Kill, Elder, [new QuestTarget(2100, 5, 0)], []);
        _world.Quests = [parent, hero, other];
        _cards[parent.Id] = new QuestCard(parent) { ByNpc = false };
        _cards[hero.Id] = new QuestCard(hero);
        _cards[other.Id] = new QuestCard(other);
        _points[2000] = [new Position(50, 0, 0)];
        _points[2100] = [new Position(-500, 0, 0)];
        _points[(int)Elder] = [new Position(elderAt, 0, 0)];
        _settings.Quests.SkipNames.Add("Отважное сердце");
    }

    [Fact]
    public void AllSpotsOffMesh_NothingElse_StopsWithReason()
    {
        _world.Quests = [KillMoths(3)];
        _points[(int)Moth] = [new Position(120, 0, 0)];
        Tick();

        Driver.Finish(DriveStatus.Failed, "не дойти: цель вне сетки");
        for (var i = 0; i < 4 && _stopped is null; i++)
            Tick();

        Assert.Contains("не дойти ни до одного места", _stopped);
        Assert.Single(_actions.Calls, c => c.StartsWith("drive ("));
    }

    [Fact]
    public void TurnInNpcUnreachable_DefersInsteadOfWalkingAgainEveryTick()
    {
        // Водитель: «не дойти» до NPC (пешком пути нет) — не начинать поход к нему заново каждый ход, сдачу отложить
        _world.AvailableQuests = [];
        _world.Quests = [KillMoths(10)];
        _points[(int)Elder] = [new Position(500, 0, 0)];
        Tick();

        Driver.Finish(DriveStatus.Failed, "не дойти: участки не приближают к цели (3 подряд)");
        for (var i = 0; i < 6; i++)
            Tick();

        // Отказ водителя приходит ходом позже — один повтор
        Assert.InRange(_actions.Calls.Count(c => c.StartsWith("drive (")), 1, 2);
        Assert.Contains(_log, e => e.Message.Contains("не дойти до NPC 2206 — делаю другие"));
        Assert.Contains(Report.Deferred, h => h.Id == 1204 && h.Why.Contains("не дойти до") && h.Until is not null);
    }

    private int Drives => _actions.Calls.Count(c => c.StartsWith("drive ("));

    [Fact]
    public void TurnInNpcUnreachable_NothingElse_WaitsDeferralThenTriesAgain()
    {
        // Других дел нет — отложенная сдача остаётся шагом «последним»: не ходить к NPC до срока, через 5 мин — снова
        _world.AvailableQuests = [];
        _world.Quests = [KillMoths(10)];
        _points[(int)Elder] = [new Position(500, 0, 0)];
        Tick();
        Driver.Finish(DriveStatus.Failed, "не дойти: участки не приближают к цели (3 подряд)");
        for (var i = 0; i < 4; i++)
            Tick();
        var before = Drives;
        for (var i = 0; i < 20; i++)
            Tick(5);

        Assert.Equal(before, Drives);
        Assert.Single(_log, e => e.Message.Contains("— делаю другие"));

        Tick(200);
        Tick();
        Assert.True(Drives > before, string.Join("; ", _actions.Calls));
    }

    [Fact]
    public void TakeNpcUnreachable_DefersFiveMinutesNotForWholeRun()
    {
        // Застрял по дороге к тому, кто даёт, — взятие откладывается на 5 мин (как сдача), а не до перезапуска бота
        _points[(int)Mentor] = [new Position(500, 0, 0)];
        Tick();
        Driver.Finish(DriveStatus.Failed, "не дойти: застреваю (3 места)");
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains(_log, e => e.Message.Contains($"не дойти до NPC {Mentor} — делаю другие"));
        Assert.Contains(Report.Deferred, h => h.Id == StartTask && h.Until is not null);
        Assert.DoesNotContain(Report.NotTaken, h => h.Id == StartTask);
    }

    [Fact]
    public void NpcUnreachable_FailureAtGuidePointMatchesNpcSeenNearby()
    {
        // Шли к точке справочника, «не дойти» пришёл, когда NPC уже виден в 3 м от неё — то же место: отложить, а не идти заново
        _world.AvailableQuests = [];
        _world.Quests = [KillMoths(10)];
        _points[(int)Elder] = [new Position(100, 0, 0)];
        Tick();
        AddNpc(0x80103F92, Elder, "Старейшина", 103);
        Driver.Finish(DriveStatus.Failed, "не дойти: участки не приближают к цели (3 подряд)");
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains(_log, e => e.Message.Contains("не дойти до Старейшина — делаю другие"));
    }

    [Fact]
    public void KillsDone_ReturnsQuestToNpcAndClosesWindow()
    {
        _world.Quests = [KillMoths(10)];
        AddNpc(0x801000FD, Elder, "Старейшина Города Оборотней", 2);

        Tick();
        Tick(1.1);
        Assert.Equal(["npc-hello", "return-task 1204"], _actions.Calls);

        _world.Quests = [];
        Tick();
        Assert.Equal(["npc-hello", "return-task 1204", "npc-back"], _actions.Calls);
    }

    [Fact]
    public void ReturnedQuestWithScript_LearnsMissingSkillsHatchesEggThenClosesWindow()
    {
        const uint Trainer = 11534;
        _scripts[5913] = new QuestScript
        {
            After =
            [
                JObject.Parse("""{ "kind": "LearnSkill", "skill": 330 }"""),
                JObject.Parse("""{ "kind": "LearnSkill", "skill": 329 }"""),
                JObject.Parse("""{ "kind": "HatchPets" }"""),
            ],
        };
        _world.AddSkill(329);
        _world.Quests = [new QuestInfo(5913, "Свирепый волк", 5910, QuestGoals.Kill, Trainer, [new QuestTarget(1047, 1, 1)], [])];
        AddNpc(0x80104103, Trainer, "Дрессировщик Лисюэ", 3);

        Tick();
        Tick(1.1);
        _world.Quests = [];
        _world.Bag.Add(new InventoryItem(3, 10712, 0x1A, 1, null, null) { IsPetEgg = true, Name = "Яйцо Молодого свирепого волка" });
        Tick();
        Assert.Equal(["npc-hello", "return-task 5913"], _actions.Calls);

        Tick(1.6);
        Tick(1.6);
        Tick(1.6);
        Tick(1.6);

        // 329 уже есть — не учим; окно закрыто после всех шагов
        Assert.Equal(["npc-hello", "return-task 5913", "learn-skill 330", "hatch-pet 3 10712", "npc-back"], _actions.Calls);
    }

    // В «Ограничениях скиллов» 0 — шаг пропущен с причиной в логе, следующий шаг и закрытие окна идут как обычно
    [Fact]
    public void ScriptSkillLimitedToZero_SkippedAndScriptGoesOn()
    {
        _settings.Develop.SkillLimits.Add(new SkillLimit { Skill = 330, MaxLevel = 0 });
        _scripts[1204] = new QuestScript
        {
            After = [JObject.Parse("""{ "kind": "LearnSkill", "skill": 330 }"""), JObject.Parse("""{ "kind": "LearnSkill", "skill": 329 }""")],
        };
        _world.Quests = [KillMoths(10)];
        AddNpc(0x801000FD, Elder, "Старейшина Города Оборотней", 2);

        Tick();
        Tick(1.1);
        _world.Quests = [];
        for (var i = 0; i < 5; i++)
            Tick(1.6);

        Assert.Equal(["npc-hello", "return-task 1204", "learn-skill 329", "npc-back"], _actions.Calls);
        Assert.Contains(_log, e => e.Message == "Задание 1204: скилл 330 не учу — в «Ограничениях скиллов» у него 0");
    }

    [Fact]
    public void ScriptSkillNotLearned_AsksOnceThenClosesWindow()
    {
        _scripts[1204] = new QuestScript { After = [JObject.Parse("""{ "kind": "LearnSkill", "skill": 330 }""")] };
        _world.Quests = [KillMoths(10)];
        AddNpc(0x801000FD, Elder, "Старейшина Города Оборотней", 2);

        Tick();
        Tick(1.1);
        _world.Quests = [];
        for (var i = 0; i < 5; i++)
            Tick(1.6);

        Assert.Equal(["npc-hello", "return-task 1204", "learn-skill 330", "npc-back"], _actions.Calls);
    }

    private const uint Trainer = 11534;

    private static QuestInfo Feeding() => new(5937, "Кормление питомцев", 0, QuestGoals.Instant, 0, [], []) { GiverNpc = Trainer };

    [Fact]
    public void Candidates_TakesFirstOneTheGameAllows()
    {
        // «Кормление питомцев» уже выполнено — игра его не даёт (в сохранённом списке игры оно ещё есть)
        _world.QuestCandidates = [Feeding(), new QuestInfo(468, "Тлеющие огоньки", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 2290 }];
        _actions.QuestCheckAnswers[5937] = 10;
        AddNpc(0x80104103, Trainer, "Дрессировщик Лисюэ", 3);
        AddNpc(0x80104200, 2290, "Староста", 3);

        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "accept-task 468"], _actions.Calls);
    }

    [Fact]
    public void InstantQuest_CountedDoneWhenGameStopsGivingIt()
    {
        _world.QuestCandidates = [Feeding()];
        AddNpc(0x80104103, Trainer, "Дрессировщик Лисюэ", 3);

        Tick();
        Tick(1.1);
        // Награда пришла, в журнал не попало; игра больше не даёт
        _actions.QuestCheckAnswers[5937] = 10;
        Tick(1.1);
        Tick();

        Assert.Equal(["npc-hello", "accept-task 5937", "npc-back"], _actions.Calls);
        Assert.Contains("закончились", _stopped);
    }

    [Fact]
    public void ChoiceIsCheckedOnceWhileWalkingToGiver()
    {
        _world.QuestCandidates = [Feeding()];
        _points[(int)Trainer] = [new Position(100, 0, 0)];

        Tick();
        Tick();
        Tick();

        Assert.Equal(1, _actions.QuestCheckCalls);
    }

    private static QuestInfo Wolf() => new(5913, "Свирепый волк", 5910, QuestGoals.Kill, Trainer,
        [new QuestTarget(1047, 0, 0) { DropItem = 11531, DropNeed = 1 }], []) { GiverNpc = Trainer };

    // «Умение управления»: на номера подзаданий проверка игры всегда отвечает «подзадание» (18), разрешает она родителя
    private void Mastery(params QuestInfo[] options)
    {
        _world.QuestCandidates = [new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = Trainer, Options = options }];
        foreach (var option in options)
            _actions.QuestCheckAnswers[option.Id] = 18;
        AddNpc(0x80104103, Trainer, "Дрессировщик Лисюэ", 3);
    }

    [Fact]
    public void ChooseOneQuest_TakesOptionWhenTheGameAllowsParent()
    {
        Mastery(Wolf(), new QuestInfo(5914, "Узорчатый скорпион", 5910, QuestGoals.Kill, Trainer, [], []));

        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "accept-task 5913"], _actions.Calls);
    }

    [Fact]
    public void ChooseOneQuest_ParentRefusedByTheGame_NotAsked()
    {
        Mastery(Wolf());
        _actions.QuestCheckAnswers[5910] = 15;

        Tick();
        Tick(1.1);

        Assert.Empty(_actions.Calls);
    }

    // Журнал запаздывает: родителя игра ещё даёт — подзадание не взято, а не «выполнено при взятии»
    [Fact]
    public void ChooseOneQuest_JournalIsLate_WaitsForIt()
    {
        Mastery(Wolf());

        Tick();
        Tick(1.1);
        Tick(1.1);
        Assert.Equal(["npc-hello", "accept-task 5913"], _actions.Calls);

        _world.Quests = [new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], []), Wolf()];
        _actions.QuestCheckAnswers[5910] = 3;
        Tick();
        Assert.Equal(["npc-hello", "accept-task 5913", "npc-back"], _actions.Calls);
    }

    // Обмен, ставка, награда на выбор: наугад не берём, причина — для страницы
    [Fact]
    public void ChooseOneQuest_ExchangeIsLeftToPlayer()
    {
        Mastery(new QuestInfo(5914, "Первая вещь", 5910, QuestGoals.Instant, 0, [], []), new QuestInfo(5915, "Вторая вещь", 5910, QuestGoals.Collect, Trainer, [], []));

        Tick();
        Tick(1.1);

        Assert.Empty(_actions.Calls);
        Assert.Contains(Report.NotTaken, h => h.Id == 5910 && h.Why == QuestRules.PlayerChooses);
    }

    [Fact]
    public void DropQuest_HuntsUntilItemInQuestBag()
    {
        _world.Quests = [Wolf()];
        _world.QuestItems = [];
        var wolf = AddMob(0x80103F1C, 1047, "Молодой свирепый волк", 10);

        Tick();
        Assert.Equal([$"select {wolf.Wid:X}"], _actions.Calls);

        _actions.Calls.Clear();
        _world.Npcs.Remove(wolf);
        _world.QuestItems = [new InventoryItem(0, 11531, 0, 1, null, null)];
        AddNpc(0x80104103, Trainer, "Дрессировщик Лисюэ", 3);
        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "return-task 5913"], _actions.Calls);
    }

    [Fact]
    public void KillsDoneNobodyToReturn_WaitsForGame()
    {
        _world.Quests = [KillMoths(10, awardNpc: 0)];

        Tick();
        Tick();

        Assert.Empty(_actions.Calls);
        Assert.Null(_stopped);
    }

    // Сдать далеко (2000 м); мастер — по файлу клиента в 60 м (снимок его не видит), его точка 7 — у NPC сдачи
    private void FarTurnInWithMaster(params int[] open)
    {
        _world.Quests = [KillMoths(10)];
        _points[(int)Elder] = [new Position(2000, 0, 0)];
        _masters = [new TeleportMaster(4000, "Мастер", new Position(60, 0, 0), [new TeleportPoint(2, 7, "У старейшины", new Position(1980, 0, 0), 200)])];
        _world.OpenWaypoints = [.. open];
    }

    [Fact]
    public void FarStep_PointOpen_GoesToMasterFromFile()
    {
        FarTurnInWithMaster(7);

        Tick();

        Assert.Equal(["drive (60,0; 0,0; h 0,0) дальность 3 — Мастер"], _actions.Calls);
    }

    [Fact]
    public void FarStep_MasterInSight_AsksForPoint()
    {
        // Подошли к мастеру: «привет», через секунду — просьба точки (номер строки в его списке)
        FarTurnInWithMaster(7);
        AddNpc(0x80104000, 4000, "Мастер", 60);
        _world.Position = new Position(58, 0, 0);

        Tick();
        Tick(1.1);

        Assert.Contains("teleport 2", _actions.Calls);
    }

    [Fact]
    public void FarStep_PointClosed_Walks()
    {
        FarTurnInWithMaster(8);

        Tick();

        Assert.Equal([$"drive (2000,0; 0,0; h 0,0) дальность 3 — NPC {Elder}"], _actions.Calls);
    }

    // У NPC два места: ближнее по прямой — своим ходом, у дальнего точка телепорта — к нему быстрее. Идём туда и по дороге не передумываем
    [Fact]
    public void NpcOfTwoPlaces_QuickestByWay_AndKeptWhileGoing()
    {
        FarTurnInWithMaster(7);
        _points[(int)Elder] = [new Position(-1500, 0, 0), new Position(2000, 0, 0)];

        Tick();
        Assert.Equal(["drive (60,0; 0,0; h 0,0) дальность 3 — Мастер"], _actions.Calls);

        // Оказались ближе к другому месту: выбор прежний
        _world.Position = new Position(-1000, 0, 0);
        for (var i = 0; i < 12; i++)
            Tick(1);
        Assert.DoesNotContain(_actions.Calls, c => c.Contains("(-1500"));
        Assert.Single(_log, e => e.Message.Contains("быстрее всего"));
    }

    // Одно место в 199 м, к другому телепорт быстрее всего на 18 с: ради нескольких секунд не платим — идём к близкому
    [Fact]
    public void NpcOfTwoPlaces_TeleportGainSmall_GoesToNear()
    {
        FarTurnInWithMaster(7);
        _points[(int)Elder] = [new Position(-199, 0, 0), new Position(2000, 0, 0)];

        Tick();

        Assert.Equal([$"drive (-199,0; 0,0; h 0,0) дальность 3 — NPC {Elder}"], _actions.Calls);
    }

    // На выбранном месте NPC нет — к другому; нет и там — задание отложено, а не стоим
    [Fact]
    public void NpcNotAtPlace_GoesToAnother_ThenDefers()
    {
        _world.Quests = [KillMoths(10)];
        _points[(int)Elder] = [new Position(20, 0, 0), new Position(300, 0, 0)];
        _world.Position = new Position(20, 0, 0);

        for (var i = 0; i < 14; i++)
            Tick(1);
        Assert.Contains($"drive (300,0; 0,0; h 0,0) дальность 3 — NPC {Elder}", _actions.Calls);

        _world.Position = new Position(300, 0, 0);
        for (var i = 0; i < 14; i++)
            Tick(1);
        Assert.Contains(_log, e => e.Message.Contains("пробовал все места (2) — на месте нет"));
    }

    // NPC 3 раза не принял сдачу — не стоим: задание в «не брать» (окно), строка в лог, больше его не сдаём, идём к другим
    [Fact]
    public void NpcDoesNotTakeQuest_ThreeTimes_NeverTakeAndGoesOn()
    {
        var never = new List<string>();
        _orders.NeverTake = never.Add;
        _world.Quests = [KillMoths(10)];
        AddNpc(0x801000FD, Elder, "Старейшина Города Оборотней", 2);

        for (var i = 0; i < 3; i++)
        {
            Tick();
            Tick(1.1);
            Tick(4.1);
        }
        for (var i = 0; i < 20; i++)
            Tick(1);

        Assert.Equal(3, _actions.Calls.Count(c => c == "return-task 1204"));
        Assert.Equal(["Посетить Город Оборотней"], never);
        Assert.Contains(_log, e => e.Message == "NPC не принимает задание «Посетить Город Оборотней» (3 раза) — в «не брать», иду к другим заданиям");
        Assert.DoesNotContain("не принимает", _stopped ?? "");
    }

    // «Убейте как можно больше за время» (цель ×0): с нулём убитых не сдаём — идём бить; убит один — сдаём
    [Fact]
    public void KillAsManyAsPossible_NotReturnedWithZero()
    {
        _world.Quests = [new QuestInfo(690, "Танец с волками", 0, QuestGoals.Kill, Elder, [new QuestTarget(Moth, 0, 0)], []) { TimeLimit = 1800 }];
        AddNpc(0x801000FD, Elder, "Старейшина Города Оборотней", 2);

        Tick();
        Tick(1.1);

        Assert.DoesNotContain("return-task 690", _actions.Calls);
        _world.Quests = [_world.Quests[0] with { Monsters = [new QuestTarget(Moth, 0, 1)] }];
        Tick();
        Tick(1.1);
        Assert.Contains("return-task 690", _actions.Calls);
    }

    [Fact]
    public void NoAvailableQuestsOnServer_StopsAskingToTakeOneInGame()
    {
        _world.AvailableQuests = null;

        Tick();

        Assert.Contains("возьмите задание в игре", _stopped);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void OnlySkippedQuestsAvailable_Stops()
    {
        _settings.Quests.SkipNames.Add("Первое приключение");

        Tick();

        Assert.Contains("закончились", _stopped);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void NpcDoesNotGiveQuest_SkipsItAndTakesNext()
    {
        _world.AvailableQuests!.Add(new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 11534 });
        AddNpc(0x80103F91, Mentor, "Наставница", 3);
        AddNpc(0x80104103, 11534, "Дрессировщик Лисюэ", 3);

        for (var i = 0; i < 3; i++)
        {
            Tick();
            Tick(1.1);
            Tick(4.1);
        }
        Tick();
        Tick(1.1);

        Assert.Equal(3, _actions.Calls.Count(c => c == "accept-task 1177"));
        Assert.Equal("accept-task 5910", _actions.Calls.Last());
        Assert.Null(_stopped);
    }

    [Fact]
    public void CollectGoal_StopsWithReason()
    {
        _world.Quests = [new QuestInfo(500, "Собрать травы", 0, QuestGoals.Collect, Elder, [], [new QuestTarget(3098, 5, null)])];

        Tick();

        Assert.Contains("Собрать травы", _stopped);
    }

    private const uint Herb = 3098, HerbBush = 3605;

    private void HerbsGrowIn(uint bush) => _mines = new MineSources(new Dictionary<uint, List<uint>> { [Herb] = [bush] }, new Dictionary<int, List<uint>>());

    private static QuestInfo Herbs() => new(500, "Собрать травы", 0, QuestGoals.Collect, Elder, [], [new QuestTarget(Herb, 5, null)]);

    [Fact]
    public void CollectGoal_DigsResourceThatGivesItem()
    {
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(2, 0, 0), "Куст трав"));

        Tick();

        Assert.Equal(["gather C0100001"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_DigNotStarted_RetriesEveryFiveSecondsThreeTimesThenOtherResource()
    {
        // Копание не началось (напарник копает тот же, игра не приняла) — снова через 5 с, а не сразу к другому; три раза подряд —
        // к другому ресурсу
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(2, 0, 0), "Куст трав"));
        _world.Ground.Add(new GroundItem(2, 0xC0100002, HerbBush, GroundItemKind.Resource, new Position(30, 0, 0), "Куст трав"));
        _world.Gather = new GatherProgress(false, 0, 0);

        for (var i = 0; i < 32; i++) // 8 с: первая попытка (4,5 с) и пауза
            Tick();
        Assert.Equal(1, _actions.Calls.Count(c => c == "gather C0100001"));

        for (var i = 0; i < 80; i++)
            Tick();

        Assert.Equal(3, _actions.Calls.Count(c => c == "gather C0100001"));
        Assert.Contains(_log, e => e.Message == "Куст трав: стоим 4 с, а копание не началось — пробую снова через 5 с (2/3)");
        Assert.Contains(_log, e => e.Message.StartsWith("Куст трав: не копается 3 раза подряд — к другим местам"));
        Assert.Contains(_actions.Calls, c => c.Contains("(30,0; 0,0; h 0,0)") || c == "gather C0100002");
        Assert.Null(_stopped);
    }

    [Fact]
    public void CollectGoal_DigNeverStarts_WaitsAtOnlyResourceAndRetries_DefersAfterTenMinutes()
    {
        // Ресурс один, мест в справочнике нет: не стоп и не «пусто», а ждём у него и пробуем снова (второй круг); 10 мин ни разу — откладываем
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(2, 0, 0), "Куст трав"));
        _world.Gather = new GatherProgress(false, 0, 0);

        for (var i = 0; i < 580; i++) // 9 мин 40 с
            Tick(1);
        Assert.True(_actions.Calls.Count(c => c == "gather C0100001") > 3);
        Assert.DoesNotContain(_log, e => e.Message.Contains("откладываю"));
        Assert.Null(_stopped);

        for (var i = 0; i < 40; i++)
            Tick(1);
        Assert.Contains(_log, e => e.Message == "Задание «Собрать травы»: 10 мин не выкапывается ни в одной точке — откладываю на 5 мин");
    }

    [Fact]
    public void CollectGoal_DugOnce_TenMinutesCountedAgain()
    {
        // Выкопали — отсчёт 10 мин с нуля: неудачи до этого не в счёт
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(2, 0, 0), "Куст трав"));
        _world.Gather = new GatherProgress(false, 0, 0);
        for (var i = 0; i < 20 && !_log.Any(e => e.Message.Contains("(2/3)")); i++) // первая неудача
            Tick(1);

        for (var i = 0; i < 8 && _actions.Calls.Count(c => c == "gather C0100001") < 2; i++) // через 5 с — вторая попытка
            Tick(1);
        Assert.Equal(2, _actions.Calls.Count(c => c == "gather C0100001"));
        _world.Gather = new GatherProgress(true, 1000, 8000); // копание пошло
        Tick(1);
        // Выкопали — ресурс пропал, рядом вырос новый
        _world.Ground.RemoveAll(g => g.Id == 0xC0100001);
        _world.Ground.Add(new GroundItem(1, 0xC0100003, HerbBush, GroundItemKind.Resource, new Position(2, 0, 0), "Куст трав"));
        Tick(1);

        _world.Gather = new GatherProgress(false, 0, 0);
        for (var i = 0; i < 595; i++)
            Tick(1);
        Assert.Contains(_actions.Calls, c => c == "gather C0100003");
        Assert.DoesNotContain(_log, e => e.Message.Contains("10 мин не выкапывается"));
        Assert.Null(_stopped);
    }

    private static GroundItem Bush(uint id, float x) => new(id, id, HerbBush, GroundItemKind.Resource, new Position(x, 0, 0), "Куст трав");

    private void HerbQuest(params GroundItem[] ground)
    {
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _world.Ground.AddRange(ground);
    }

    // Моб у ресурса: перс в FakeWorld 10 уровня, агр 8 м + запас 5 м
    private static NpcInfo Ogre(float x, int level, bool? aggressive = true, uint wid = 0x80104444)
        => new(wid, wid, NpcKind.Mob, NpcState.Standing, 0, new Position(x, 0, 0), "Огр", 0) { Tid = 77, Level = level, Aggressive = aggressive, AggroRadius = 8 };

    [Theory]
    [InlineData(15, true, 14, true)] // ровно +5 — можно
    [InlineData(16, true, 14, false)] // +6 — нет
    [InlineData(16, true, 15.5, true)] // +6, но ресурс вне агра с запасом (13 м)
    [InlineData(60, false, 3, true)] // мирный
    [InlineData(60, null, 3, true)] // агрессивность неизвестна — как мирный
    [InlineData(0, true, 3, true)] // уровень неизвестен
    public void CollectGoal_StrongMobAtResource_NotDug(int level, bool? aggressive, double mobAt, bool dug)
    {
        HerbQuest(Bush(0xC0100001, 2));
        _world.Npcs.Add(Ogre((float)mobAt, level, aggressive));

        Tick();

        Assert.Equal(dug, _actions.Calls.Contains("gather C0100001"));
        Assert.Equal(dug ? 0 : 1, _log.Count(e => e.Message.StartsWith("Не копаю Куст трав: рядом сильный Огр (ур. 16, можно до 15) — в 12 м, агр 8 м + запас 5 м")));
    }

    [Fact]
    public void CollectGoal_StrongMobAtNearest_TakesOther_NoSwitchingBack()
    {
        HerbQuest(Bush(0xC0100001, 30), Bush(0xC0100002, -40));
        var ogre = Ogre(34, 20);
        _world.Npcs.Add(ogre);
        Tick();

        // Моб отошёл — до срока к ближнему не возвращаемся
        _world.Npcs.Remove(ogre);
        for (var i = 0; i < 20; i++)
            Tick();

        Assert.Equal(["drive (-40,0; 0,0; h 0,0) дальность 3,5 — Куст трав"], _actions.Calls);
        Assert.Single(_log, e => e.Message.StartsWith("Не копаю"));
    }

    [Fact]
    public void CollectGoal_StrongMobComesBeforeDig_NotDug()
    {
        HerbQuest(Bush(0xC0100001, 30));
        Tick();
        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 3,5 — Куст трав"], _actions.Calls);

        // Дошли, а к ресурсу подошёл сильный моб
        _world.Position = new Position(28, 0, 0);
        _world.Npcs.Add(Ogre(40, 20));
        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));
        Assert.Contains("у ресурсов сильные мобы", Brain.Status);
    }

    [Fact]
    public void CollectGoal_AllGuarded_WaitsOutside_Defers_MobLeft_Digs()
    {
        // Оба места справочника — у сильных мобов: не летим в агр и не мечемся между ними, стоим, потом откладываем
        HerbQuest(Bush(0xC0100001, 40), Bush(0xC0100002, -40));
        _points[(int)HerbBush] = [new Position(40, 0, 0), new Position(-40, 0, 0)];
        _world.Npcs.AddRange([Ogre(42, 20), Ogre(-42, 20, wid: 0x80104445)]);
        for (var i = 0; i < 180; i++)
            Tick(1);

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive (") && !c.EndsWith("стоять"));
        Assert.Single(_log, e => e.Message == "Задание «Собрать травы»: у ресурсов сильные мобы — откладываю на 5 мин");
        Assert.Contains("отложено: у ресурсов сильные мобы", Brain.Status);
        Assert.True(_log.Count(e => e.Message.Contains("сильный Огр")) <= 4);
        Assert.Null(_stopped);

        // Третий круг (минута ожидания, 5 мин отложено): смотрим на ресурсы заново, а не откладываем сразу; моб ушёл — копаем
        for (var i = 0; i < 560; i++)
            Tick(1);
        Assert.Contains("жду: у ресурсов сильные мобы", Brain.Status);
        _world.Npcs.Clear();
        for (var i = 0; i < 40; i++)
            Tick(1);
        Assert.Contains(_actions.Calls, c => c.EndsWith("— Куст трав"));
    }

    [Fact]
    public void CollectGoal_GuardedPlace_GoesToNextPlace()
    {
        // Ресурса у места не видно, а сильный моб у него есть — сразу к следующему месту
        HerbQuest();
        _points[(int)HerbBush] = [new Position(40, 0, 0), new Position(150, 0, 0)];
        _world.Npcs.Add(Ogre(42, 20));

        Tick();

        Assert.Equal(["drive (150,0; 0,0; h 0,0) — месту ресурса для «Собрать травы»"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_GuardedPlacesInTurn_NotCircledForever()
    {
        // Места далеко друг от друга, у каждого сильный моб: облетаем не дольше 10 мин, потом откладываем и стоим
        HerbQuest();
        _points[(int)HerbBush] = [new Position(100, 0, 0), new Position(-100, 0, 0)];
        _world.Npcs.AddRange([Ogre(100, 20), Ogre(-100, 20, wid: 0x80104445)]);
        for (var i = 0; i < 640; i++)
        {
            _world.Position = new Position(i / 30 % 2 == 0 ? 50 : -50, 0, 0);
            Tick(1);
        }

        Assert.Contains(_log, e => e.Message == "Задание «Собрать травы»: 10 мин нечего копать, у ресурсов сильные мобы — откладываю на 5 мин");
        Assert.Contains("отложено: у ресурсов сильные мобы", Brain.Status);
    }

    [Fact]
    public void CollectGoal_DeadStrongMob_DoesNotMatter()
    {
        HerbQuest(Bush(0xC0100001, 2));
        _world.Npcs.Add(Ogre(3, 60) with { State = NpcState.Dead });

        Tick();

        Assert.Contains("gather C0100001", _actions.Calls);
    }

    [Fact]
    public void CollectGoal_MobLeft_ResourceTakenAfterPause()
    {
        HerbQuest(Bush(0xC0100001, 2));
        var ogre = Ogre(14, 20);
        _world.Npcs.Add(ogre);
        Tick();
        _world.Npcs.Remove(ogre);

        for (var i = 0; i < 28; i++)
            Tick(1);
        Assert.DoesNotContain("gather C0100001", _actions.Calls);
        for (var i = 0; i < 4; i++)
            Tick(1);
        Assert.Contains("gather C0100001", _actions.Calls);
    }

    [Fact]
    public void CollectGoal_MobComesToResourceOnTheWay_TripStopped()
    {
        HerbQuest(Bush(0xC0100001, 40));
        Tick();
        _world.Npcs.Add(Ogre(42, 20));
        Tick();

        Assert.Equal(["drive (40,0; 0,0; h 0,0) дальность 3,5 — Куст трав", "drive (0,0; 0,0; h 0,0) стоять"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_SeenResourceOutOfSight_StrongMobThere_NotReturning()
    {
        HerbQuest(Bush(0xC0100001, 50));
        _points[(int)HerbBush] = [new Position(-150, 0, 0)];
        Tick();

        // Ресурс ушёл из вида, а у его места виден сильный моб — к месту из справочника
        _world.Ground.Clear();
        _world.Npcs.Add(Ogre(52, 20));
        Tick();

        Assert.StartsWith("drive (-150,0", _actions.Calls.Last());
    }

    [Fact]
    public void CollectGoal_WaitsOutsideStrongMobZone_RetreatsOnce()
    {
        // Дошли, а к ресурсу подошёл сильный моб, с другой стороны — ещё один: отходим автопутём вне обеих зон, один раз, и ждём там
        HerbQuest(Bush(0xC0100001, 30));
        _points[(int)HerbBush] = [new Position(30, 0, 0)];
        _world.Position = new Position(28, 0, 0);
        Driver.Teleport = true;
        var mobs = new[] { Ogre(33, 20), Ogre(12, 20, wid: 0x80104445) };
        _world.Npcs.AddRange(mobs);

        for (var i = 0; i < 360; i++)
            Tick(1);

        Assert.Single(_actions.Calls, c => c.StartsWith("drive (") && !c.EndsWith("стоять"));
        Assert.EndsWith("месту в стороне от моба", _actions.Calls.First());
        Assert.True(Driver.Options!.AvoidAggro);
        Assert.All(mobs, m => Assert.False(DangerZones.Inside(m, _world.Position, 5)));
        Assert.Contains("у ресурсов сильные мобы", Brain.Status);
    }

    [Fact]
    public void CollectGoal_Deferred_StrongMobComesToUs_Retreats()
    {
        HerbQuest(Bush(0xC0100001, 40));
        _world.Npcs.Add(Ogre(42, 20));
        for (var i = 0; i < 90; i++)
            Tick(1);
        Assert.Contains("отложено", Brain.Status);
        _world.Npcs.Add(Ogre(-5, 20, wid: 0x80104445));
        Tick(1);

        Assert.EndsWith("месту в стороне от моба", _actions.Calls.Last());
    }

    [Fact]
    public void CollectGoal_Deferred_MobLeft_DigsVisibleAtOnce_NotFlyingToPlaces()
    {
        HerbQuest(Bush(0xC0100001, 2));
        _points[(int)HerbBush] = [new Position(2, 0, 0)];
        var ogre = Ogre(14, 20);
        _world.Npcs.Add(ogre);
        for (var i = 0; i < 90; i++)
            Tick(1);
        Assert.Contains("отложено: у ресурсов сильные мобы", Brain.Status);

        _world.Npcs.Remove(ogre);
        _points[(int)HerbBush].Add(new Position(150, 0, 0));
        for (var i = 0; i < 35; i++)
            Tick(1);

        Assert.Contains("gather C0100001", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive (150"));
    }

    [Fact]
    public void CollectGoal_TenMinutesOfStrongMobs_GoodResourceChosen_NotDeferred()
    {
        HerbQuest();
        _points[(int)HerbBush] = [new Position(100, 0, 0), new Position(-100, 0, 0)];
        _world.Npcs.AddRange([Ogre(100, 20), Ogre(-100, 20, wid: 0x80104445)]);
        for (var i = 0; i < 590; i++)
        {
            _world.Position = new Position(i / 30 % 2 == 0 ? 50 : -50, 0, 0);
            Tick(1);
        }
        _world.Position = new Position(0, 0, 0);
        _world.Ground.Add(Bush(0xC0100001, 30));
        for (var i = 0; i < 20; i++)
            Tick(1);

        Assert.DoesNotContain(_log, e => e.Message.Contains("откладываю"));
        Assert.EndsWith("— Куст трав", _actions.Calls.Last());
    }

    [Fact]
    public void WayOut_NearestPlaceOutsideAllZones_NotThroughOther_NoneWhenNowhere()
    {
        var mobs = new List<NpcInfo> { Ogre(5, 20), Ogre(-20, 20, wid: 0x80104445) };
        var from = new Position(0, 0, 0);

        var way = DangerZones.WayOut(mobs, from, 5, p => p)!.Value;

        Assert.All(mobs, m => Assert.False(DangerZones.Inside(m, way, 5 + DangerZones.WayOutSpare)));
        for (var t = 0f; t <= 1; t += 0.05f)
            Assert.False(DangerZones.Inside(mobs[1], new Position(way.X * t, 0, way.Y * t), 5));
        Assert.Null(DangerZones.WayOut(mobs, from, 5, _ => null));

        // Коридор: ближайший выход — за зоной другого моба, сквозь неё не идём
        static Position? Corridor(Position p) => Math.Abs(p.Y) < 1 ? p : null;
        var big = Ogre(-40, 20) with { AggroRadius = 45 };
        Assert.NotNull(DangerZones.WayOut([big], from, 5, Corridor));
        Assert.Null(DangerZones.WayOut([big, Ogre(12, 20, wid: 0x80104445) with { AggroRadius = 1 }], from, 5, Corridor));
    }

    [Fact]
    public void CollectGoal_FarResource_DriverIntoGatherReach()
    {
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(40, 0, 0), "Куст трав"));

        Tick();

        Assert.Equal(["drive (40,0; 0,0; h 0,0) дальность 3,5 — Куст трав"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_ChosenResourceKeptPastSightRange()
    {
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(59, 0, 0), "Куст трав"));

        Tick();
        // Путь к нему увёл дальше 60 м — не бросаем ради места из справочника
        _world.Position = new Position(-5, 0, 0);
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.Contains("месту ресурса"));
    }

    [Fact]
    public void CollectGoal_NoResourceAround_GoesWhereItGrows()
    {
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];

        Tick();

        Assert.Equal(["drive (150,0; 0,0; h 0,0) — месту ресурса для «Собрать травы»"], _actions.Calls);
        Assert.Null(_stopped);
    }

    [Fact]
    public void CollectGoal_ResourceHighInSky_FliesUpToIt()
    {
        // Ящик в небе прямо над местом из справочника (у места высота — земля): не кружим у места, а летим к ящику
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(0, 0, 0)];
        _world.Flying = true;
        _world.Position = new Position(0, 2, 0);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(1, 89, 0), "Ящик"));

        Tick();

        Assert.Equal(["drive (1,0; 0,0; h 89,0) воздух дальность 3,5 — Ящик"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_UnderResourceOnFoot_TakesOff()
    {
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(1, 10, 0), "Ящик"));

        Tick();

        Assert.Equal(["drive (1,0; 0,0; h 10,0) воздух дальность 3,5 — Ящик"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_UnderResourceWithoutFlyer_DoesNotTakeOff()
    {
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(1, 10, 0), "Ящик"));

        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.Contains("воздух"));
    }

    [Fact]
    public void CollectGoal_UnderResourceOnBridge_WalksUpToBridgeNotDigsFromBelow()
    {
        // Ящик на мосту (настил на 36 м выше земли), место из справочника — земля под ним; полётника нет. Стоим под ящиком — это не
        // «дошёл»: копать снизу нельзя, водитель ведёт к ящику на мост
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        _land = FakeLand.Flat(0, null, Bricks.Box(-20, -4, 35, 20, 4, 36));
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(1, 36, 0), "Ящик"));

        Tick();

        Assert.Equal(["drive (1,0; 0,0; h 36,0) дальность 3,5 — Ящик"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_UnderResourceOnBridgeWithFlyer_DoesNotTakeOffUnderBridge()
    {
        // С полётником — то же: на мост пешком или лётом решает выбор полёта, а не «взлететь из-под моста»
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _land = FakeLand.Flat(0, null, Bricks.Box(-20, -4, 35, 20, 4, 36));
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(1, 36, 0), "Ящик"));

        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("gather"));
        Assert.Contains(_actions.Calls, c => c.StartsWith("drive (1,0; 0,0; h 36,0)"));
    }

    [Fact]
    public void CollectGoal_ResourceOnUnreachableModel_DriverNearest_DigsNotDrivesEveryTick()
    {
        // Ящик на камне-модели в 4,5 м, наверх пешком не попасть, полётника нет: водитель довёл как мог («ближе нельзя») — копать
        // отсюда, а не новый поход каждый ход
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        _land = FakeLand.Flat(0, null, Bricks.Box(0.5f, -1, 0, 2.5f, 1, 4.5f));
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(1.5f, 4.5f, 0), "Ящик"));

        Tick();
        Driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель в теле");
        for (var i = 0; i < 10; i++)
            Tick();

        Assert.Single(_actions.Calls, c => c.StartsWith("drive"));
        Assert.Contains(_actions.Calls, c => c.StartsWith("gather"));
    }

    [Fact]
    public void CollectGoal_ResourceOnUnreachableModelWithFlyer_DriverNearest_TakesOff()
    {
        // То же с полётником — взлететь к ящику, как до «другого этажа»
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _land = FakeLand.Flat(0, null, Bricks.Box(0.5f, -1, 0, 2.5f, 1, 4.5f));
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(1.5f, 4.5f, 0), "Ящик"));

        Tick();
        Driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель в теле");
        Tick();
        Tick();

        Assert.Equal("drive (1,5; 0,0; h 4,5) воздух дальность 3,5 — Ящик", _actions.Calls.Last());
    }

    [Fact]
    public void CollectGoal_SeenResourceOutOfView_KeepsGoingToItNotToGuideSpot()
    {
        // Ящик видели (с высотой), путь к нему в обход увёл из вида: идти тем же походом к месту, где видели, а не к месту из
        // справочника (земля под мостом) — иначе «к ящику ↔ под мост» по кругу
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(50, 0, 0)];
        var box = new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(50, 36, 0), "Ящик");
        _world.Ground.Add(box);
        Tick();

        _world.Ground.Remove(box);
        _world.Position = new Position(-60, 0, 0);
        Tick();
        Tick();

        Assert.Equal(["drive (50,0; 0,0; h 36,0) дальность 3,5 — Ящик"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_SeenResourceUnreachable_ToGuideSpot()
    {
        // К месту, где видели ящик, водитель не довёл — ящик больше не берём, дальше место из справочника (а не туда же раз в 10 с)
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];
        var box = new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(50, 36, 0), "Ящик");
        _world.Ground.Add(box);
        Tick();
        _world.Ground.Remove(box);
        _world.Position = new Position(-60, 0, 0);
        Tick();

        Driver.Finish(DriveStatus.Failed, "не дойти: цель вне сетки");
        Tick();
        Tick();

        Assert.Equal("drive (150,0; 0,0; h 0,0) — месту ресурса для «Собрать травы»", _actions.Calls.Last());
    }

    [Fact]
    public void CollectGoal_SeenResourceNearestOnly_ToGuideSpot()
    {
        // К месту, где видели ящик, водитель довёл лишь «ближе нельзя», ящика не видно — не туда же снова, а место из справочника
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];
        var box = new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(50, 36, 0), "Ящик");
        _world.Ground.Add(box);
        Tick();
        _world.Ground.Remove(box);
        _world.Position = new Position(-60, 0, 0);
        Tick();

        Driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель вне сетки");
        Tick();
        Tick();

        Assert.Equal("drive (150,0; 0,0; h 0,0) — месту ресурса для «Собрать травы»", _actions.Calls.Last());
    }

    [Fact]
    public void CollectGoal_VisibleResourceOnLedgeNearestOnly_NoPlaces_DefersNotLoops()
    {
        // Ящик на уступе виден, водитель довёл лишь «ближе нельзя» в 50 м, полётника и мест нет — не поход туда раз в 10 с, а отложить
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(50, 36, 0), "Ящик"));
        Tick();
        Driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель вне сетки");

        for (var i = 0; i < 480; i++)
            Tick();

        Assert.Single(_actions.Calls, c => c.StartsWith("drive"));
        Assert.Single(_log, e => e.Message.Contains("к Ящик ближе не подойти, других мест нет — откладываю"));
        Assert.Null(_stopped);
    }

    [Fact]
    public void CollectGoal_VisibleResourceOnLedgeNearestOnly_ToGuideSpot()
    {
        // То же, место в справочнике есть — к нему
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(50, 36, 0), "Ящик"));
        Tick();
        Driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель вне сетки");
        Tick();
        Tick();

        Assert.Equal("drive (150,0; 0,0; h 0,0) — месту ресурса для «Собрать травы»", _actions.Calls.Last());
    }

    [Fact]
    public void CollectGoal_VisibleResourceOnLedgeTakeOffRefused_NoPlaces_Defers()
    {
        // Взлететь к ящику на уступе не вышло («не взлетел»), мест нет — отложить задание, а не стоп «не знаю, где ресурс»
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(50, 36, 0), "Ящик"));
        Tick();
        Driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель вне сетки");
        Tick();
        Tick();
        Driver.Finish(DriveStatus.Failed, "не взлетел");
        Tick();
        Tick();

        Assert.Single(_log, e => e.Message.Contains("к Ящик ближе не подойти, других мест нет — откладываю"));
        Assert.Null(_stopped);
    }

    [Fact]
    public void CollectGoal_VisibleResourceOnLedgeNearestOnlyWithFlyer_TakesOff()
    {
        // С полётником — взлететь к ящику; и лётом «ближе нельзя» — больше не идти, к месту из справочника
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];
        _world.Ground.Add(new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(50, 36, 0), "Ящик"));
        Tick();
        Driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель вне сетки");
        Tick();
        Tick();
        Assert.Equal("drive (50,0; 0,0; h 36,0) воздух дальность 3,5 — Ящик", _actions.Calls.Last());

        Driver.Finish(DriveStatus.Arrived, "ближе нельзя: цель в теле");
        Tick();
        Tick();
        Assert.Equal("drive (150,0; 0,0; h 0,0) — месту ресурса для «Собрать травы»", _actions.Calls.Last());
    }

    [Fact]
    public void CollectGoal_SeenResourceGoneAtItsPlace_Forgotten()
    {
        // Пришли к месту, где видели ящик, а его нет (выкопали) — забыть, дальше по справочнику
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        _world.HasFlyer = false;
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];
        var box = new GroundItem(1, 0xC0100001, HerbBush, GroundItemKind.Resource, new Position(50, 36, 0), "Ящик");
        _world.Ground.Add(box);
        Tick();

        _world.Ground.Remove(box);
        _world.Position = new Position(45, 36, 0);
        Tick();

        Assert.Equal("drive (150,0; 0,0; h 0,0) — месту ресурса для «Собрать травы»", _actions.Calls.Last());
    }

    [Fact]
    public void CollectGoal_HintPoint_GoesToExactSpotWithHeightNotGroundFromGuide()
    {
        // Справочник: место ящика — земля под мостом; подсказка: сам ящик на мосту (h 36) — путь сразу туда
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];
        _hints.Add(new QuestHint("comeback146", 500, HerbBush, new Position(151, 36, 2), [], false));

        Tick();

        Assert.Equal(["drive (151,0; 2,0; h 36,0) — месту ресурса для «Собрать травы»"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_HintForOtherTarget_GuideAsBefore()
    {
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(150, 0, 0)];
        _hints.Add(new QuestHint("comeback146", 500, HerbBush + 1, new Position(151, 36, 2), [], false));

        Tick();

        Assert.Equal(["drive (150,0; 0,0; h 0,0) — месту ресурса для «Собрать травы»"], _actions.Calls);
    }

    [Fact]
    public void CollectGoal_HintVia_OneDriveThroughApproachPoints()
    {
        // Точки подхода (вход на мост) — походу: порядок и пройденные ведёт автопуть (ViaDrive), поведение шлёт один поход к цели
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _hints.Add(new QuestHint("comeback146", 500, null, new Position(150, 36, 0), [new Position(60, 36, 40)], false));

        Tick();
        Tick();

        Assert.Equal(["drive (150,0; 0,0; h 36,0) через 1 — месту ресурса для «Собрать травы»"], _actions.Calls);
    }

    [Fact]
    public void HintFlightOnly_NoFlyer_QuestNotTaken()
    {
        // «Только с полётом», а полётника нет — к тому, кто даёт, не идём
        _world.HasFlyer = false;
        _hints.Add(new QuestHint("comeback146", StartTask, null, null, [], true));
        AddNpc(0x80103F91, Mentor, "Наставница", 30);

        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.Contains("Наставница"));
    }

    [Fact]
    public void CollectGoal_OnlySpotEmpty_WaitsThereWithoutDrivingThenDefers()
    {
        // У единственного места ресурса пусто: не «долетать» к нему каждый ход, подождать и отложить задание
        _world.Quests = [Herbs()];
        _world.QuestItems = [];
        HerbsGrowIn(HerbBush);
        _points[(int)HerbBush] = [new Position(1, 0, 0)];

        for (var i = 0; i < 25; i++)
            Tick(2);

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("drive"));
        Assert.Single(_log, e => e.Message.Contains("пусто, жду"));
        Assert.DoesNotContain(_log, e => e.Message.Contains("откладываю"));

        for (var i = 0; i < 6; i++)
            Tick(2);

        Assert.Single(_log, e => e.Message.Contains("у места цели пусто 60 с — откладываю"));
    }

    [Fact]
    public void ReachGoal_WalksIntoZoneThenReturnsQuest()
    {
        var walk = new QuestInfo(600, "Дойти до холма", 0, QuestGoals.Reach, Elder, [], []);
        _world.Quests = [walk];
        _cards[600] = new QuestCard(walk) { Zones = [new QuestZone(new Position(40, 0, -5), new Position(50, 10, 5))] };

        Tick();
        Assert.Equal("drive (45,0; 0,0; h 5,0) — месту задания «Дойти до холма»", _actions.Calls.Single());

        _world.Position = new Position(44, 0, 0);
        AddNpc(0x801000FD, Elder, "Старейшина Города Оборотней", 45);
        Tick();
        Tick(1);
        Assert.DoesNotContain("npc-hello", _actions.Calls);

        // Сдаётся NPC — журнал не сменится: окно по приходу ждём 3 с, потом сдаём
        Tick(2);
        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "return-task 600"], _actions.Calls.Where(c => !c.StartsWith("drive", StringComparison.Ordinal)));
    }

    // Как 851 в игре: «дойти до места», засчитывает игра — ответом на её окно, стоя на месте (не сдаётся NPC)
    private QuestInfo Camp()
    {
        var camp = new QuestInfo(851, "Найти лагерь", 739, QuestGoals.Reach, 0, [], []);
        _cards[851] = new QuestCard(camp) { ByNpc = false, Zones = [new QuestZone(new Position(40, 0, -5), new Position(50, 10, 5))] };
        return camp;
    }

    // На месте ждём игру; дальнее дело (мотыльки) — не раньше, чем засчитают
    private void ArriveAtCamp()
    {
        _world.Quests = [Camp(), KillMoths(3)];
        _points[(int)Moth] = [new Position(300, 0, 0)];
        _world.Position = new Position(45, 0, 0);
        Tick();
        Tick(5);
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void AtPlace_GameWindowAnsweredOnSpot_ThenJournalChanges_NextStep()
    {
        ArriveAtCamp();

        _world.NpcDialogOpen = true;
        _world.NpcTalk = new NpcTalk("Найди лагерь.", ["Пора сделать доклад."]);
        Tick();
        Tick(1.1);
        Assert.Equal(["npc-choose 0"], _actions.Calls);

        _world.NpcDialogOpen = false;
        _world.Quests = [new QuestInfo(852, "Доложить стражу", 739, QuestGoals.Talk, 0, [], []), KillMoths(3)];
        Tick();

        Assert.Equal(["npc-choose 0", "drive (300,0; 0,0; h 0,0) — месту, где водятся моб 1000"], _actions.Calls);
        Assert.Null(_stopped);
    }

    [Fact]
    public void AtPlace_JournalChangesWithoutWindow_NextStepNothingPressed()
    {
        ArriveAtCamp();

        _world.Quests = [KillMoths(3)];
        Tick();

        Assert.Equal(["drive (300,0; 0,0; h 0,0) — месту, где водятся моб 1000"], _actions.Calls);
    }

    // 30 с ни окна, ни журнала — не засчитано: откладываем, делаем другое; к месту потом возвращаемся
    [Fact]
    public void AtPlace_NothingFor30s_PostponedNotDone()
    {
        ArriveAtCamp();
        Tick(24);
        Assert.Empty(_actions.Calls);

        Tick(1.1);
        Tick();
        Assert.Equal(["drive (300,0; 0,0; h 0,0) — месту, где водятся моб 1000"], _actions.Calls);
        Assert.Null(_stopped);

        // Мотыльки сданы, других дел нет — снова к месту: задание не считается выполненным
        _world.Position = new Position(300, 0, 0);
        _world.Quests = [Camp()];
        Tick();
        Assert.Equal("drive (45,0; 0,0; h 5,0) — месту задания «Найти лагерь»", _actions.Calls.Last());
        Assert.Null(_stopped);
    }

    [Fact]
    public void AtPlace_WindowWithSeveralOptions_NotPressed()
    {
        ArriveAtCamp();

        _world.NpcDialogOpen = true;
        _world.NpcTalk = new NpcTalk("Что дальше?", ["Доложить", "Подождать"]);
        Tick();
        Tick(1.1);
        Tick(1.1);

        Assert.Empty(_actions.Calls);
    }

    // Окно-подсказка (как 2653) по дороге к месту, вместе с переменой журнала, — отвечают окна от игры, где угодно
    [Fact]
    public void HintWindowAwayFromPlace_AnsweredByGameDialogs()
    {
        _world.Quests = [Camp()];
        Tick();
        Assert.Equal("drive (45,0; 0,0; h 5,0) — месту задания «Найти лагерь»", _actions.Calls.Single());

        _world.Quests = [Camp(), new QuestInfo(2671, "В Портовый город", 2653, QuestGoals.Talk, 3377, [], [])];
        _world.NpcDialogOpen = true;
        _world.NpcTalk = new NpcTalk("Отправляйтесь к Портовому городу", ["Хорошо."]);
        Tick();
        Tick(1.1);

        Assert.Single(_actions.Calls, "npc-choose 0");
    }

    [Fact]
    public void WaitGoal_WaitsForTimeThenReturnsQuest()
    {
        var wait = new QuestInfo(700, "Постоять на посту", 0, QuestGoals.Instant, Elder, [], []) { TakenAt = _world.Time };
        _world.Quests = [wait];
        _cards[700] = new QuestCard(wait) { WaitSeconds = 60 };
        AddNpc(0x801000FD, Elder, "Старейшина Города Оборотней", 2);

        Tick();
        Tick(30);
        Assert.Empty(_actions.Calls);
        Assert.Null(_stopped);

        Tick(31);
        Tick(1.1);
        Assert.Equal(["npc-hello", "return-task 700"], _actions.Calls);
    }

    [Fact]
    public void NearGiverIsVisitedBeforeFarMobs()
    {
        var moths = KillMoths(3);
        _world.Quests = [moths];
        _cards[moths.Id] = new QuestCard(moths);
        _cards[StartTask] = new QuestCard(_world.AvailableQuests![1]);
        _points[(int)Moth] = [new Position(300, 0, 0)];
        _points[(int)Mentor] = [new Position(3, 0, 0)];
        AddNpc(0x80103F91, Mentor, "Наставница", 3);

        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", $"accept-task {StartTask}"], _actions.Calls);
    }

    // Цепочка: после сдачи «мотыльков» сервер сам выдаст «Первое приключение» — к Наставнице за ним не идём, хоть она и рядом
    [Fact]
    public void QuestComingAfterTurnIn_NotTakenFromNearGiver()
    {
        var moths = KillMoths(3);
        _world.Quests = [moths];
        _cards[moths.Id] = new QuestCard(moths) { Award = new QuestAward(0, 80, 0, 0) { NextQuest = StartTask } };
        _cards[StartTask] = new QuestCard(_world.AvailableQuests![1]);
        _points[(int)Moth] = [new Position(300, 0, 0)];
        _points[(int)Mentor] = [new Position(3, 0, 0)];
        AddNpc(0x80103F91, Mentor, "Наставница", 3);

        Tick();
        Tick(1.1);

        Assert.DoesNotContain("npc-hello", _actions.Calls);
        Assert.StartsWith("drive (300,0", _actions.Calls.First());
    }

    // Охотник в 10 м за мотыльками даёт задание на тех же мотыльков — сначала к нему, потом бить: убийства засчитаются в оба
    [Fact]
    public void OfferOnSameMobsNearTheWay_TakenBeforeHunting()
    {
        const uint hunter = 4000;
        var moths = KillMoths(3);
        var more = new QuestInfo(1500, "Ещё мотыльки", 0, QuestGoals.Kill, hunter, [new QuestTarget(Moth, 5, null)], []) { GiverNpc = hunter };
        _world.Quests = [moths];
        _world.AvailableQuests = [more];
        _cards[moths.Id] = new QuestCard(moths);
        _cards[more.Id] = new QuestCard(more);
        _points[(int)Moth] = [new Position(50, 0, 0)];
        _points[(int)hunter] = [new Position(60, 0, 0)];

        Tick();

        Assert.Equal([$"drive (60,0; 0,0; h 0,0) дальность 3 — NPC {hunter}"], _actions.Calls);
    }

    // Как 2670 в игре: служебное без названия, «дойти до места» с зоной во весь мир — не мешает делать остальное
    [Fact]
    public void ServiceQuestWithWorldZone_OtherQuestsGoOn()
    {
        var parent = new QuestInfo(2653, "Портовый город", 0, QuestGoals.Parts, 0, [], []);
        var service = new QuestInfo(2670, "", 2653, QuestGoals.Reach, 0, [], []);
        _world.Quests = [parent, service, KillMoths(3)];
        _cards[2670] = new QuestCard(service) { ByNpc = false, Zones = [new QuestZone(new Position(-9999, -9999, -9999), new Position(9999, 9999, 9999))] };
        _world.Position = new Position(400, 0, 0);
        var moth = AddMob(0x80103F1C, Moth, "Мотылёк", 410);

        Tick();

        Assert.Equal([$"select {moth.Wid:X}"], _actions.Calls);
        Assert.Null(_stopped);
    }

    // Задание выдаётся само при входе в зону: идём туда, ждём; не выдали за 30 с — больше не ждём
    [Fact]
    public void QuestGivenInZone_WalksThereWaitsThenGivesUp()
    {
        _cards[StartTask] = new QuestCard(_world.AvailableQuests![1])
            { AutoDeliver = true, DeliverZones = [new QuestZone(new Position(90, 0, -10), new Position(110, 10, 10))], DeliverMap = 1 };
        AddNpc(0x80103F91, Mentor, "Наставница", 3);

        Tick();
        Assert.Equal("drive (100,0; 0,0; h 5,0) — зоне, где выдают «Первое приключение»", _actions.Calls.Single());

        _world.Position = new Position(100, 0, 0);
        Tick();
        Tick(10);
        Assert.DoesNotContain("npc-hello", _actions.Calls);
        Assert.Null(_stopped);

        Tick(21);
        Tick();
        Assert.Contains("закончились", _stopped);
    }

    [Fact]
    public void UnknownGoal_DoesOtherQuestsFirstThenStops()
    {
        var escort = new QuestInfo(800, "Проводить купца", 0, 9, Elder, [], []);
        _world.Quests = [escort, KillMoths(3)];
        var moth = AddMob(0x80103F1C, Moth, "Мотылёк", 10);

        Tick();
        Assert.Equal([$"select {moth.Wid:X}"], _actions.Calls);
        Assert.Null(_stopped);

        _world.Quests = [escort];
        Tick();
        Assert.Contains("Проводить купца", _stopped);
    }

    // «Использовать полёт»: Наставница в 200 м; лётом 30 + 1,5 с взлёт против 60 с пешком
    private void FarMentorFlyingFaster()
    {
        AddNpc(0x80103F91, Mentor, "Наставница", 200);
        Driver.Estimates = (_, _) => (60f, 30f);
    }

    [Fact]
    public void UseFlightOff_WalksEvenIfFlyingIsFaster()
    {
        FarMentorFlyingFaster();

        Tick();

        Assert.Equal(["drive (200,0; 0,0; h 0,0) дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void UseFlightOn_FlyingFaster_Flies()
    {
        _settings.Walk.UseFlight = true;
        FarMentorFlyingFaster();

        Tick();

        Assert.Equal(["drive (200,0; 0,0; h 0,0) воздух дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void UseFlightOn_RoadWithinLimitAndFlyingNotMuchFaster_Walks()
    {
        // Дорога не длиннее «путь более, м»; лётом 52 + 1,5 с против 56 с пешком — выигрыш меньше 5 с: пешком
        _settings.Walk.FlyFrom = 200;
        _settings.Walk.UseFlight = true;
        AddNpc(0x80103F91, Mentor, "Наставница", 200);
        Driver.Estimates = (_, _) => (56f, 52f);

        Tick();

        Assert.Equal(["drive (200,0; 0,0; h 0,0) дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void UseFlightOn_ShortTrip_DoesNotTakeOff()
    {
        // До Наставницы 20 м — ближе FlightChoice.MinDistance: не считаем, пешком
        _settings.Walk.UseFlight = true;
        AddNpc(0x80103F91, Mentor, "Наставница", 20);
        Driver.Estimates = (_, _) => (60f, 1f);

        Tick();

        Assert.Equal(["drive (20,0; 0,0; h 0,0) дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void UseFlightOn_NoFlyer_Walks()
    {
        _settings.Walk.UseFlight = true;
        _world.HasFlyer = false;
        FarMentorFlyingFaster();

        Tick();

        Assert.Equal(["drive (200,0; 0,0; h 0,0) дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void UseFlightOn_FlyingUnknown_Walks()
    {
        // Сервер не знает, в воздухе ли перс, — полёт не читается: пешком
        _settings.Walk.UseFlight = true;
        _world.Flying = null;
        FarMentorFlyingFaster();

        Tick();

        Assert.Equal(["drive (200,0; 0,0; h 0,0) дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void UseFlightOn_TakeOffRefused_WalksInstead()
    {
        // Водитель не взлетел (облик, место не даёт) — дальше пешком, а не снова взлетать
        _settings.Walk.UseFlight = true;
        FarMentorFlyingFaster();
        Tick();

        Driver.Finish(DriveStatus.Failed, "не взлетел за 2 раза");
        Tick();
        Tick();

        Assert.Equal(["drive (200,0; 0,0; h 0,0) воздух дальность 3 — Наставница",
            "drive (200,0; 0,0; h 0,0) дальность 3 — Наставница"], _actions.Calls);
    }

    [Fact]
    public void KillGoal_TwoUnreachableMobs_NotAlternatingEveryTick()
    {
        // Два моба цели дальше 10 м друг от друга, к обоим водитель отказывает («цель в теле»): по походу к каждому, потом ждать
        // паузу отказа — не чередовать их новым походом каждый ход; мест в справочнике нет — не останавливаться
        _world.Quests = [KillMoths(3)];
        AddMob(0x80103F1C, Moth, "Мотылёк", 40);
        AddMob(0x80103F1D, Moth, "Мотылёк", 55);

        for (var i = 0; i < 40; i++)
        {
            Tick();
            if (Driver.State is { Done: false, Trip: > 0 })
                Driver.Finish(DriveStatus.Failed, "не дойти: цель в теле");
        }

        Assert.Equal(2, _actions.Calls.Count(c => c.StartsWith("drive (") && c.EndsWith("Мотылёк")));
        Assert.Null(_stopped);
    }

    [Fact]
    public void KillGoal_RefusedMobNoPlaces_DefersQuestAfterWait()
    {
        // Единственный моб цели недостижим, мест в справочнике нет: ждать паузы отказов не без конца — через минуту отложить задание
        _world.Quests = [KillMoths(3)];
        AddMob(0x80103F1C, Moth, "Мотылёк", 40);

        for (var i = 0; i < 400; i++)
        {
            Tick();
            if (Driver.State is { Done: false, Trip: > 0 })
                Driver.Finish(DriveStatus.Failed, "не дойти: цель в теле");
        }

        Assert.Single(_log, e => e.Message.Contains("не пройти 60 с, других мест нет — откладываю"));
        Assert.Null(_stopped);
    }

    [Fact]
    public void KillGoal_RefusedMobSlowly_DefersOnceLoudly()
    {
        // Отказ водителя раз в 25 с (шёл участками) — ожидание не сбрасывается; одиночное задание берут снова, и отложено второй
        // раз — уже не предупреждение
        _world.Quests = [KillMoths(3)];
        AddMob(0x80103F1C, Moth, "Мотылёк", 40);

        for (var i = 0; i < 1800; i++)
        {
            Tick();
            if (i % 100 == 0 && Driver.State is { Done: false, Trip: > 0 })
                Driver.Finish(DriveStatus.Failed, "не дойти: цель в теле");
        }

        var deferred = _log.Where(e => e.Message.Contains("других мест нет — откладываю")).ToList();
        Assert.True(deferred.Count >= 2);
        Assert.Equal(LogLevel.Warning, deferred[0].Level);
        Assert.All(deferred.Skip(1), e => Assert.Equal(LogLevel.Info, e.Level));
    }

    [Fact]
    public void UseFlightOn_QuestMobFar_WalksToIt()
    {
        // К мобу на земле — пешком, хоть он и в 50 м
        _settings.Walk.UseFlight = true;
        _world.Quests = [KillMoths(3)];
        AddMob(0x80103F1C, Moth, "Мотылёк", 50);
        Driver.Estimates = (_, _) => (60f, 1f);

        Tick();

        Assert.Equal(["select 80103F1C", "drive (50,0; 0,0; h 0,0) дальность 15 — Мотылёк"], _actions.Calls);
    }

    [Fact]
    public void ReachGoal_FlyingIntoZone_LandsBeforeWaiting()
    {
        // В зоне, но в воздухе: засчитает ли игра — не знаем, садимся у места и только потом ждём
        var walk = new QuestInfo(600, "Дойти до холма", 0, QuestGoals.Reach, Elder, [], []);
        _world.Quests = [walk];
        _cards[600] = new QuestCard(walk) { Zones = [new QuestZone(new Position(40, 0, -5), new Position(50, 10, 5))] };
        _world.Position = new Position(44, 20, 0);
        _world.Flying = true;

        Tick();

        Assert.Equal("drive (45,0; 0,0; h 5,0) воздух сесть — месту задания «Дойти до холма»", _actions.Calls.Single());
    }

    [Fact]
    public void ReachGoal_FlightRefusedInAir_LandsAndWalksThere()
    {
        // Место в 405 м — взлетели; полёт в воздухе отказал: место не «недостижимое», а сесть и дойти пешком. Не дошли и пешком — ещё раз
        // лётом, отказал и он — откладываем
        _settings.Walk.UseFlight = true;
        var walk = new QuestInfo(600, "Дойти до холма", 0, QuestGoals.Reach, Elder, [], []);
        _world.Quests = [walk];
        _cards[600] = new QuestCard(walk) { Zones = [new QuestZone(new Position(400, 0, -5), new Position(410, 10, 5))] };
        Driver.Estimates = (_, _) => (80f, 78f);
        Tick();
        Assert.Contains("воздух сесть — месту задания", LastDrive);

        _world.Flying = true;
        Driver.Finish(DriveStatus.Failed, "застрял 6 раз");
        Tick();
        Tick();
        Assert.Contains("воздух сесть — посадке (месту задания", LastDrive);

        _world.Flying = false;
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Tick();
        Assert.Equal("drive (405,0; 0,0; h 5,0) — месту задания «Дойти до холма»", LastDrive);
        Assert.Null(_stopped);

        _world.Position = new Position(20, 0, 0);
        Driver.Finish(DriveStatus.Failed, "не дойти");
        Tick();
        Tick();
        Assert.Contains("воздух сесть — месту задания", LastDrive);
        Assert.Null(_stopped);

        _world.Flying = true;
        Driver.Finish(DriveStatus.Failed, "застрял 6 раз");
        Tick();
        Tick();
        Assert.NotNull(_stopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlightRefusedInAir_NowhereToLand_GivesUp(bool npc)
    {
        // Полёт к цели отказывает, сесть негде: три посадки, ещё один полёт — и обычное «не дойти», а не висеть без конца
        _settings.Walk.UseFlight = true;
        if (npc)
            AddNpc(0x80103F91, Mentor, "Наставница", 405);
        else
        {
            var walk = new QuestInfo(600, "Дойти до холма", 0, QuestGoals.Reach, Elder, [], []);
            _world.Quests = [walk];
            _cards[600] = new QuestCard(walk) { Zones = [new QuestZone(new Position(400, 0, -5), new Position(410, 10, 5))] };
        }
        Driver.Estimates = (_, _) => (80f, 78f);
        for (var i = 0; i < 120 && _stopped is null; i++)
        {
            Tick();
            if (Driver.State is not { Done: false, Trip: > 0 })
                continue;
            _world.Flying = true;
            Driver.Finish(DriveStatus.Failed, Driver.Options!.What.StartsWith("посадке") ? "внизу не встать — садиться негде ближе 40 м" : "застрял 6 раз");
        }

        Assert.Equal(3, _actions.Calls.Count(c => c.Contains("— посадке (")));
        Assert.Equal(2, _actions.Calls.Count(c => c.StartsWith("drive (405") && c.Contains("воздух")));
        if (npc)
            Assert.Contains(_log, e => e.Message.Contains("не дойти до Наставница — делаю другие"));
        else
            Assert.NotNull(_stopped);
    }

    [Fact]
    public void Flying_GroundQuestMobNotAttacking_LandsBeforeFirstCast()
    {
        // Прилетели к мобу задания (наземный, стоит): заявка на бой есть, бой ещё не начат — сначала сесть, скилл не кастовать в воздухе.
        // Раньше садились, только когда бой уже кастовал: каст прерывали, а скилл без подтверждения держал перса ещё 5 с
        _settings.Combat.UseSkill = true;
        _world.Quests = [KillMoths(3)];
        _world.Flying = true;
        _world.Npcs.Add(new NpcInfo(0x80103FA0, 0x80103FA0, NpcKind.Mob, NpcState.Standing, 0, new Position(10, 0, 0),
            "Малахитовый мотыль", 0) { Tid = (int)Moth, Habitat = Habitat.Ground });

        Tick();
        _world.TargetWid = 0x80103FA0;
        Tick();
        Tick();

        Assert.Contains(_actions.Calls, c => c.Contains("сесть") && c.Contains("посадки"));
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply") || c.StartsWith("cancel"));
    }

    [Fact]
    public void Flying_GroundMobAttacks_LandsBeforeFight()
    {
        // Долетели к мобу задания, а он наземный и уже бьёт нас — как у сбора: сначала сесть, драться на земле
        _world.Quests = [KillMoths(3)];
        _world.Flying = true;
        _world.Npcs.Add(new NpcInfo(0x80103FA0, 0x80103FA0, NpcKind.Mob, NpcState.Attacking, FakeWorld.HostWid, new Position(3, 0, 0),
            "Малахитовый мотыль", 0) { Tid = (int)Moth, Habitat = Habitat.Ground });

        Tick();

        Assert.Contains(_actions.Calls, c => c.Contains("сесть") && c.Contains("посадки"));
    }

    [Theory]
    [InlineData(null)] // пета нет
    [InlineData(1)]    // остался наземный
    public void FlightWithoutFight_PetIsLeftAlone(int? summoned)
    {
        // 70 из 76 смен пета были после перелёта без единого боя: в пути звали летающего, а на посадке меняли на наземного. Раненого
        // наземного внизу тоже не лечим: за ним пришлось бы лететь вниз
        _settings.Pet.Enabled = true;
        _world.AddSkill(new ClassSkills().HealPet);
        _world.Quests = [KillMoths(3)];
        _points[(int)Moth] = [new Position(1000, 0, 0)];
        _world.Flying = true;
        _world.Position = new Position(0, 50, 0);
        _world.SetPets(summoned, new PetInCage(1, 0.2f, 0) { Habitat = Habitat.Ground }, new PetInCage(2, 1, 0) { Habitat = Habitat.Air });

        for (var i = 0; i < 20; i++)
        {
            Tick();
            _world.Position = _world.Position with { X = _world.Position.X + 5 };
        }

        Assert.All(_actions.Calls, c => Assert.StartsWith("drive (1000", c));
    }

    [Fact]
    public void Landing_WrongPetIsSwappedOnlyOnGround_FightWaits()
    {
        // Садимся к наземному мобу с летающим петом: слезли с полётника — до земли ещё падать. Отзыв и призыв в падении игра сбивает,
        // а удар подвешивает перса: ход держим, пока водитель не сел
        _settings.Pet.Enabled = true;
        _settings.Combat.UseSword = true;
        _world.Quests = [KillMoths(3)];
        _world.Flying = true;
        _world.Position = new Position(0, 10, 0);
        PetInCage ground = new(1, 1, 0) { Habitat = Habitat.Ground }, air = new(2, 1, 0) { Habitat = Habitat.Air };
        _world.SetPets(2, ground, air);
        _world.Npcs.Add(new NpcInfo(0x80103FA0, 0x80103FA0, NpcKind.Mob, NpcState.Standing, 0, new Position(3, 0, 0),
            "Малахитовый мотыль", 0) { Tid = (int)Moth, Habitat = Habitat.Ground });
        for (var i = 0; i < 5 && !_actions.Calls.Any(c => c.Contains("сесть")); i++)
            Tick();
        Assert.Contains(_actions.Calls, c => c.Contains("сесть"));
        _actions.Calls.Clear();

        _world.Flying = false;
        foreach (var height in new[] { 9f, 6f, 3f })
        {
            (_world.Position, _world.JumpSpeed) = (new Position(0, height, 0), -5);
            Tick();
        }
        Assert.Empty(_actions.Calls);

        (_world.Position, _world.JumpSpeed) = (new Position(0, 0, 0), 0);
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Tick();
        Assert.Equal("recall", _actions.Calls[0]);
        _world.SetPets(null, ground, air);
        Tick();
        Tick();
        Assert.Contains("summon 1", _actions.Calls);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("attack"));
    }

    [Theory]
    [InlineData(1)] // призвать
    [InlineData(0)] // воскресить
    public void DriverLandedEarlierThanSnapshotShows_PetStillComesBeforeHit(float petHp)
    {
        // Водитель сел, а на снимке ещё падаем (снимок запоздал): призыв ждёт земли — ход держим, удар не раньше пета
        _settings.Pet.Enabled = true;
        _settings.Combat.UseSword = true;
        var revive = new ClassSkills().RevivePet;
        _world.AddSkill(revive);
        _world.Quests = [KillMoths(3)];
        _world.Flying = true;
        _world.Position = new Position(0, 10, 0);
        _world.SetPets(null, new PetInCage(1, petHp, 0) { Habitat = Habitat.Ground });
        _world.Npcs.Add(new NpcInfo(0x80103FA0, 0x80103FA0, NpcKind.Mob, NpcState.Attacking, FakeWorld.HostWid, new Position(3, 0, 0),
            "Малахитовый мотыль", 0) { Tid = (int)Moth, Habitat = Habitat.Ground });
        _world.TargetWid = 0x80103FA0;
        Tick();
        Assert.Contains(_actions.Calls, c => c.Contains("сесть"));
        _actions.Calls.Clear();

        _world.Flying = false;
        (_world.Position, _world.JumpSpeed) = (new Position(0, 5, 0), -8);
        Tick();
        (_world.Position, _world.JumpSpeed) = (new Position(0, 0.5f, 0), -12);
        Driver.Finish(DriveStatus.Arrived);
        Tick();
        Assert.Empty(_actions.Calls);

        (_world.Position, _world.JumpSpeed) = (new Position(0, 0, 0), 0);
        Tick();
        Assert.Equal(petHp > 0 ? "summon 1" : $"cast {revive} 0", _actions.Calls[0]);
    }

    [Fact]
    public void LandedInWater_LandingIsDroppedAtOnce()
    {
        // Под персом оказалась вода: там качает, водитель ждал бы покоя до минуты — а моб бьёт
        _world.Quests = [KillMoths(3)];
        _world.Flying = true;
        _world.Npcs.Add(new NpcInfo(0x80103FA0, 0x80103FA0, NpcKind.Mob, NpcState.Attacking, FakeWorld.HostWid, new Position(3, 0, 0),
            "Малахитовый мотыль", 0) { Tid = (int)Moth, Habitat = Habitat.Ground });
        Tick();
        Assert.Contains(_actions.Calls, c => c.Contains("сесть"));

        (_world.Flying, _world.InWater) = (false, true);
        Tick();
        Assert.Contains(_actions.Calls, c => c.EndsWith("стоять"));
    }

    [Fact]
    public void FarStep_FlyingByEstimateFasterThanTeleport_Flies()
    {
        // По прямой 2000 м пешком ~550 с — телепорт; по оценке водителя лётом 50 с — телепорт (~37 с) не быстрее заметно: летим
        FarTurnInWithMaster(7);
        _settings.Walk.UseFlight = true;
        Driver.Estimates = (_, _) => (null, 50f);

        Tick();
        Tick();

        Assert.Equal([$"drive (2000,0; 0,0; h 0,0) воздух дальность 3 — NPC {Elder}"], _actions.Calls);
    }

    // ── Правила игрока: закреплённые, «пропустить сейчас», «не брать» на ходу, «всё равно брать», отчёт ──────────────────────────────

    private QuestReport Report => Brain.Part<IQuestReport>()!.Report!;

    // Ближнее — мобы 2000 в 50 м, дальнее — мобы 2100 в 500 м за спиной; карточки нужны планировщику (места)
    private void NearAndFar()
    {
        var near = new QuestInfo(1300, "Ближнее", 0, QuestGoals.Kill, Elder, [new QuestTarget(2000, 5, 0)], []);
        var far = new QuestInfo(1301, "Дальнее", 0, QuestGoals.Kill, Elder, [new QuestTarget(2100, 5, 0)], []);
        _world.Quests = [near, far];
        _cards[near.Id] = new QuestCard(near);
        _cards[far.Id] = new QuestCard(far);
        _points[2000] = [new Position(50, 0, 0)];
        _points[2100] = [new Position(-500, 0, 0)];
    }

    private string LastDrive => _actions.Calls.Last(c => c.StartsWith("drive ("));

    [Fact]
    public void NoPin_FirstTripIsToNearQuest()
    {
        NearAndFar();
        Tick();
        Assert.Equal("drive (50,0; 0,0; h 0,0) — месту, где водятся моб 2000", LastDrive);
    }

    // Бьём мотыльков, задание положили в «не брать»: бой больше не просят, бот берётся за другое
    [Fact]
    public void NeverOnQuestWeFight_LeavesItForOther()
    {
        var other = new QuestInfo(1300, "Другое", 0, QuestGoals.Kill, Elder, [new QuestTarget(2000, 5, 0)], []);
        _world.Quests = [KillMoths(3), other];
        _points[2000] = [new Position(500, 0, 0)];
        var moth = AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 12);
        Tick();
        Assert.Equal([$"select {moth.Wid:X}"], _actions.Calls);

        _settings.Quests.SkipNames.Add("Посетить Город Оборотней");
        Brain.UpdateSettings(_settings);
        _actions.Calls.Clear();
        Tick();
        Tick();

        Assert.Equal("drive (500,0; 0,0; h 0,0) — месту, где водятся моб 2000", LastDrive);
        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("select") || c.StartsWith("apply"));
    }

    [Fact]
    public void AllRemainingSkipped_StatusSaysSo_NothingDone()
    {
        _world.AvailableQuests = [];
        _world.Quests = [KillMoths(3)];
        AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 12);
        _settings.Quests.SkipNames.Add("Посетить Город Оборотней");
        Brain.UpdateSettings(_settings);

        Tick();

        Assert.Empty(_actions.Calls);
        Assert.Null(_stopped);
        Assert.Equal("задания: всё оставшееся — в «не брать»", Brain.Status);
    }

    // «Не брать» добавили на ходу: доступные закешированы вместе с фильтром — но правила сменились, и план строится заново
    [Fact]
    public void SkipNamesAddedOnTheFly_AvailableQuestNotTakenWithoutJournalChange()
    {
        AddNpc(0x80103F91, Mentor, "Наставница", 30);
        Tick();
        Assert.Equal("drive (30,0; 0,0; h 0,0) дальность 3 — Наставница", _actions.Calls.Single());

        _settings.Quests.SkipNames.Add("Первое приключение");
        Brain.UpdateSettings(_settings);
        Tick();
        Tick();

        Assert.Contains("закончились", _stopped);
        Assert.Single(_actions.Calls);
    }

    [Fact]
    public void OnlyGoalsTheBotCannotDoAvailable_StopsNamingTheRealReason()
    {
        _world.AvailableQuests = [new QuestInfo(800, "Проводить купца", 0, 9, 0, [], []) { GiverNpc = Mentor }];

        Tick();

        Assert.Contains("1 с целью, которую бот не умеет", _stopped);
    }

    // Из игры (18.12): после телепорта в город пет не призвался (8 с без подтверждения) — бот ушёл на 905 м «в центр фарма», то есть к
    // месту «Старт», и задания (и кнопки страницы) хода не получали. Теперь: призыв не держит ход, никуда не идём, пета зовём позже
    [Fact]
    public void PetNotSummonedAfterTeleport_QuestsKeepTheTurnAndPageCommandsWork()
    {
        _world.AvailableQuests = [];
        _settings.Pet.Enabled = true;
        _world.SetPets(null, new PetInCage(1, 1, 0) { Name = "Молодой свирепый волк", Habitat = Habitat.Ground });
        var wolves = new QuestInfo(1300, "Волки", 0, QuestGoals.Kill, Elder, [new QuestTarget(2000, 5, 0)], []);
        var bears = new QuestInfo(1301, "Медведи", 0, QuestGoals.Kill, Elder, [new QuestTarget(2100, 5, 0)], []);
        _world.Quests = [wolves, bears];
        _cards[wolves.Id] = new QuestCard(wolves);
        _cards[bears.Id] = new QuestCard(bears);
        _points[2000] = [new Position(1000, 0, 0)];
        _points[2100] = [new Position(-1000, 0, 0)];
        Tick(); // «Старт» в (0; 0): пет зовётся
        Assert.Contains("summon 1", _actions.Calls);

        // Телепорт далеко от места старта; призыв не подтвердился за 6 с
        _world.Position = new Position(900, 0, 0);
        Tick(9);
        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.Contains("центра фарма"));
        Assert.Single(_actions.Calls, c => c == "summon 1");
        Assert.Equal("drive (1000,0; 0,0; h 0,0) — месту, где водятся моб 2000", LastDrive);

        // Кнопка страницы «не брать» у этого задания меняет цель похода
        QuestCommand.Run(JObject.Parse("""{ "do": "never", "id": 1300 }"""), _settings.Quests, id => _world.Quests!.FirstOrDefault(q => q.Id == id));
        Brain.UpdateSettings(_settings);
        Tick();
        Tick();
        Assert.Equal("drive (-1000,0; 0,0; h 0,0) — месту, где водятся моб 2100", LastDrive);
    }

    // Не призвался — пауза 30 с без повторов и без похода куда-либо, потом зовём снова (тело свободно)
    [Fact]
    public void PetNotSummoned_QuestModeCallsAgainOnlyAfterPause()
    {
        _world.AvailableQuests = [];
        _settings.Pet.Enabled = true;
        _world.SetPets(null, new PetInCage(1, 1, 0) { Name = "Молодой свирепый волк", Habitat = Habitat.Ground });
        _world.Quests = [];
        Tick();
        Assert.Equal(["summon 1"], _actions.Calls);

        _world.Position = new Position(900, 0, 0);
        Tick();
        Tick(9); // 6 с без подтверждения
        for (var i = 0; i < 5; i++)
            Tick(5);
        Assert.Equal(["summon 1"], _actions.Calls);

        Tick(10);
        Tick();
        Assert.Equal(["summon 1", "summon 1"], _actions.Calls);
    }

    [Fact]
    public void Report_GivesPlanAndCurrentStep()
    {
        _world.AvailableQuests = [];
        _world.Quests = [KillMoths(3)];
        AddMob(0x80103FA0, Moth, "Малахитовый мотыль", 12);
        Tick();

        Assert.Equal(1204, Report.Current!.Quest.Id);
        Assert.Contains(Report.Plan.Steps, s => s.Quest.Id == 1204);
        Assert.Empty(Report.Deferred);
        Assert.Empty(Report.NotTaken);
    }

    [Fact]
    public void Report_GameDidNotCountOnSpot_DeferredWithReasonAndTime()
    {
        _world.AvailableQuests = [];
        ArriveAtCamp();
        Tick(24);
        Tick(1.1);
        Tick();

        var hold = Assert.Single(Report.Deferred);
        Assert.Equal((851, "Найти лагерь"), (hold.Id, hold.Name));
        Assert.Contains("игра не засчитала", hold.Why);
        Assert.InRange(hold.Until!.Value - _world.Snapshot().Time, TimeSpan.FromMinutes(4.5), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Report_NpcDidNotGiveThreeTimes_NotTakenWithReason()
    {
        AddNpc(0x80103F91, Mentor, "Наставница", 3);
        for (var i = 0; i < 3; i++)
        {
            Tick();
            Tick(1.1);
            Tick(4.1);
        }
        Tick();

        var hold = Assert.Single(Report.NotTaken);
        Assert.Equal(StartTask, hold.Id);
        Assert.Contains("NPC не дал 3 раза", hold.Why);
        Assert.Null(hold.Until);
        Assert.Empty(Report.Deferred);
    }

    [Fact]
    public void Report_NoWayToQuestSpots_DeferredWithoutTime()
    {
        _world.AvailableQuests = [];
        var other = new QuestInfo(1300, "Другое", 0, QuestGoals.Kill, Elder, [new QuestTarget(2000, 5, 0)], []);
        _world.Quests = [KillMoths(3), other];
        _points[(int)Moth] = [new Position(120, 0, 0)];
        _points[2000] = [new Position(500, 0, 0)];
        Tick();
        Driver.Finish(DriveStatus.Failed, "не дойти: цель вне сетки");
        for (var i = 0; i < 4; i++)
            Tick();

        var hold = Assert.Single(Report.Deferred);
        Assert.Equal(1204, hold.Id);
        Assert.Contains("не дойти", hold.Why);
        Assert.Null(hold.Until);
    }

    [Fact]
    public void Report_GoalTheBotCannotDo_AvailableQuestNotTaken()
    {
        var escort = new QuestInfo(800, "Проводить купца", 0, 9, 0, [], []) { GiverNpc = Mentor };
        _world.AvailableQuests = [escort];
        AddNpc(0x80103F91, Mentor, "Наставница", 3);

        Tick();

        Assert.Empty(_actions.Calls);
        var hold = Assert.Single(Report.NotTaken);
        Assert.Equal(800, hold.Id);
        Assert.Contains("проводить NPC до места", hold.Why);
    }

    [Fact]
    public void Report_GameRefusals_GroupedByReason()
    {
        _world.QuestCandidates = [Feeding(), new QuestInfo(468, "Тлеющие огоньки", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 2290 },
            new QuestInfo(469, "Огоньки-2", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = 2290 }];
        _actions.QuestCheckAnswers[5937] = 7;
        _actions.QuestCheckAnswers[469] = 7;
        AddNpc(0x80104200, 2290, "Староста", 3);

        Tick();

        var group = Assert.Single(Report.GameRefused);
        Assert.Equal("мал уровень", group.Why);
        Assert.Equal([5937, 469], group.Quests.Select(q => q.Id));
    }
}
