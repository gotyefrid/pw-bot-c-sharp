using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain;
using Notes.Core.Brain.Follow;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Travel;
using Notes.Core.World;
using Notes.Tests.Fakes;
using Xunit;
using Bricks = Notes.Tests.Travel.Bricks;

namespace Notes.Tests.Brain;

/// <summary>«Следовать»: идти за главным другой вкладки, бить его цель, брать и сдавать его задания.</summary>
public class FollowModeTests
{
    private const uint LeaderWid = 0x0015B000;
    private const uint Giver = 3518;
    private const int Task = 1204;
    private const int Portal = 167;

    private readonly FakeWorld _me = new() { Name = "Помощник", Quests = [], QuestCandidates = [] };
    private readonly FakeWorld _leader = new() { Name = "Главный", Wid = LeaderWid, Quests = [] };
    private readonly LeaderBoard _board = new();
    private readonly FakeActions _actions = new();
    private readonly BotSettings _settings = new();
    private string? _stopped;
    private IBotRunner? _brain;
    private FakeDriver? _driver;

    /// <summary>Водитель-подделка (<see cref="FakeDriver"/>): походы — «drive …» в журнале вызовов, итог задаёт тест.</summary>
    private FakeDriver Driver => _driver ??= new(_actions, _me);

    /// <summary>Местность нового пути (<see cref="FakeLand"/>): своя — до первого хода мозга.</summary>
    private Land? _land = FakeLand.Flat();

    /// <summary>Вещи для выбора награды по классу (как у бота — из каталога клиента); нет — первая награда.</summary>
    private QuestGuide? _guide;


    public FollowModeTests()
    {
        _settings.Mode = BotMode.Follow;
        _settings.Pet.Enabled = false;
        _settings.Potions.MpPercent = 0;
        _settings.Follow.Leader = "Главный";
        _me.AddSkill(_settings.Combat.AttackSkillId);
    }

    private IBotRunner Brain
    {
        get
        {
            if (_brain is not null)
                return _brain;
            _brain = BotModes.Create(BotMode.Follow, new ActionRunner(new GameControl(_actions, driver: Driver), NullLogger.Instance), new ClassSkills { TownPortal = Portal },
                _settings, NullLogger.Instance, random: new Random(1), leaders: _board, land: _land, quests: _guide);
            _brain.StopRequested += reason => _stopped = reason;
            return _brain;
        }
    }

    // Главный и помощник — в одно время: снимок главного свежий
    private void Tick(double seconds = 0.25)
    {
        _leader.Wait(seconds);
        _board.Publish(_leader.Snapshot());
        Brain.Tick(_me.Wait(seconds).Snapshot());
    }

    private NpcInfo AddNpc(FakeWorld world, uint tid, float distance)
    {
        var npc = new NpcInfo(0x80103F91, 0x80103F91, NpcKind.Npc, NpcState.Standing, 0, new Position(distance, 0, 0), "Старейшина", 0) { Tid = (int)tid };
        world.Npcs.Add(npc);
        return npc;
    }

    private uint _strikeNode;

    // Удар по мобу в снимке главного: от него самого или от пета (attacker). Виден, пока лежит в Attacks
    private void Strike(uint mobWid, uint attacker = LeaderWid)
        => _leader.Attacks.Add(new AttackEvent(++_strikeNode, 0, attacker, 0, [new AttackHit(mobWid, 100, 0)]));

    private const int Bolt = 101;

    // Главный кастует скилл; null — каст кончился
    private void LeaderCasts(int? skill)
    {
        _leader.Casting = skill is not null;
        _leader.CastingSkillId = skill ?? 0;
    }

    // Помощник сам кастует атаку по мобу
    private void HelperCastsAt(NpcInfo mob)
    {
        _me.TargetWid = mob.Wid;
        _me.Casting = true;
        _me.CastingSkillId = _settings.Combat.AttackSkillId;
    }

    // Моб в цели главного, главный начал каст атаки по нему; помощник видит моба
    private NpcInfo LeaderCastsAtMob(uint helperMobTarget = 0)
    {
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6, targetWid: helperMobTarget);
        _leader.AddSkill(Bolt, kind: SkillKind.Attack);
        _leader.TargetWid = mob.Wid;
        LeaderCasts(Bolt);
        return mob;
    }

    private static QuestInfo Quest(int done = 0) => new(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [new QuestTarget(1000, 10, done)], []);

    [Fact]
    public void NoLeaderChosen_Stops()
    {
        _settings.Follow.Leader = "";

        Tick();

        Assert.Contains("главный не выбран", _stopped);
    }

    [Fact]
    public void LeaderIsMyself_Stops()
    {
        _settings.Follow.Leader = "помощник";

        Tick();

        Assert.Contains("сам персонаж", _stopped);
    }

    [Fact]
    public void LeaderNotSeen_WaitsWithoutStopping()
    {
        _settings.Follow.Leader = "Другой";

        Tick();

        Assert.Null(_stopped);
        Assert.Empty(_actions.Calls);
        Assert.Contains("не вижу", Brain.Status);
    }

    [Fact]
    public void LeaderSnapshotStale_Waits()
    {
        _board.Publish(_leader.Snapshot());
        _me.Wait(10);

        Brain.Tick(_me.Snapshot());

        Assert.Empty(_actions.Calls);
        Assert.Contains("не вижу", Brain.Status);
    }

    [Fact]
    public void LeaderClose_StandsStill()
    {
        _leader.Position = new Position(4, 0, 0);

        Tick();

        Assert.Empty(_actions.Calls);
        Assert.Contains("рядом", Brain.Status);
    }

    [Fact]
    public void LeaderAway_WalksStraight()
    {
        _leader.Position = new Position(30, 0, 0);

        Tick();

        Assert.Equal(["move (30,0; 0,0; h 0,0)"], _actions.Calls);
        Assert.Null(_stopped);
    }

    [Fact]
    public void LeaderOnDaisNearby_ClimbsToHisFloorByDriver()
    {
        // 06.12 (1.4.6): главный на плите, помощник внизу у края. По горизонтали 3 м — раньше «рядом»; водитель ведёт на его пол
        _settings.Follow.Path = FollowPath.Obstacles;
        _land = DaisLand();
        _me.Position = new Position(8, 0, 6);
        _leader.Position = new Position(11, 4, 6);

        Tick();

        Assert.Contains("иду за", Brain.Status);
        Assert.Equal(["drive (11,0; 6,0; h 4,0) дальность 2,5 — Главный"], _actions.Calls);
    }

    [Fact]
    public void LeaderOnDaisNearby_StraightPath_StandsAsBefore()
    {
        // По прямой (без водителя) на помост не подняться — «рядом» по горизонтали, как раньше
        _land = DaisLand();
        _me.Position = new Position(8, 0, 6);
        _leader.Position = new Position(11, 4, 6);

        Tick();

        Assert.Empty(_actions.Calls);
        Assert.Contains("рядом", Brain.Status);
    }

    [Fact]
    public void LeaderOnBridgeRightAbove_IsNotNear()
    {
        // Главный на мосту 5 м прямо над помощником: не «рядом» — водитель ведёт на мост по въезду
        _settings.Follow.Path = FollowPath.Obstacles;
        _land = FakeLand.Flat(0, null, Bricks.Box(20, -3, 4.5f, 60, 3, 5), Bricks.Ramp(0, -3, -1, 20, 3, 0, 5));
        _me.Position = new Position(40, 0, 0);
        _leader.Position = new Position(40.5f, 5, 0);

        Tick();

        Assert.Contains("иду за", Brain.Status);
        Assert.StartsWith("drive", _actions.Calls.Single());
    }

    [Fact]
    public void LeaderAway_ClientPath_GoesByDriver()
    {
        // «Автопуть клиента» в настройках остался — ведёт водитель, как «в обход препятствий»
        _settings.Follow.Path = FollowPath.Client;
        _leader.Position = new Position(30, 0, 0);

        Tick();

        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 2,5 — Главный"], _actions.Calls);
    }

    [Fact]
    public void LeaderMovesOn_DriverGetsNewGoalOfSameTrip()
    {
        _settings.Follow.Path = FollowPath.Obstacles;
        _leader.Position = new Position(30, 0, 0);
        Tick();
        _leader.Position = new Position(60, 0, 0);

        Tick();
        Tick();

        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 2,5 — Главный", "drive цель (60,0; 0,0; h 0,0)"], _actions.Calls);
    }

    [Fact]
    public void LeaderAway_Flying_FliesByDriver()
    {
        _settings.Follow.Path = FollowPath.Obstacles;
        _me.Flying = _leader.Flying = true;
        _me.Position = new Position(0, 50, 0);
        _leader.Position = new Position(30, 50, 0);

        Tick();

        Assert.Equal(["drive (30,0; 0,0; h 50,0) воздух дальность 2,5 — Главный"], _actions.Calls);
    }

    [Fact]
    public void DriverCouldNotReach_GoesAgain()
    {
        _settings.Follow.Path = FollowPath.Obstacles;
        _leader.Position = new Position(30, 0, 0);
        Tick();

        Driver.Finish(DriveStatus.Failed, "не дойти");
        Tick();
        Tick();

        Assert.Equal(2, _actions.Calls.Count(c => c.StartsWith("drive (30")));
    }

    [Fact]
    public void LeaderTeleportedFar_StopsDriving()
    {
        _settings.Follow.Path = FollowPath.Obstacles;
        _leader.Position = new Position(30, 0, 0);
        Tick();

        _leader.Position = new Position(5000, 0, 0);
        Tick();

        Assert.Equal("drive (0,0; 0,0; h 0,0) стоять", _actions.Calls.Last());
    }

    [Fact]
    public void LeaderMovesOn_WalksToNewPlace()
    {
        _leader.Position = new Position(30, 0, 0);
        Tick();
        _leader.Position = new Position(60, 0, 0);

        Tick(1.1);

        Assert.Equal(2, _actions.MovePoints.Count);
        Assert.Equal(60, _actions.MovePoints[1].X);
    }

    [Fact]
    public void LeaderTeleportedFar_Waits()
    {
        _leader.Position = new Position(5000, 0, 0);

        Tick();

        Assert.Empty(_actions.Calls);
        Assert.Contains("далеко", Brain.Status);
    }

    [Fact]
    public void LeaderTookOff_TakesOff()
    {
        _leader.Flying = true;
        _leader.Position = new Position(2, 300, 0);

        Tick();

        Assert.Equal(["fly-toggle"], _actions.Calls);
    }

    [Fact]
    public void LeaderTookOff_FlyOff_StaysOnGround()
    {
        _settings.Follow.Fly = false;
        _leader.Flying = true;
        _leader.Position = new Position(2, 300, 0);

        Tick();

        Assert.DoesNotContain("fly-toggle", _actions.Calls);
    }

    [Fact]
    public void LeaderLandedNearby_Lands()
    {
        _me.Flying = true;
        _me.Position = new Position(0, 100, 0);
        _leader.Position = new Position(3, 0, 0);

        Tick();

        Assert.Equal(["fly-toggle"], _actions.Calls);
    }

    [Fact]
    public void LeaderRemountedWhileWeFall_DropsLandingAndTakesOff()
    {
        // Главный слез над нами — садимся; «сесть» ждёт земли, а мы падаем
        _me.Flying = true;
        _me.Position = new Position(0, 100, 0);
        _leader.Position = new Position(1, 100, 0);
        Tick();
        Assert.Equal(["fly-toggle"], _actions.Calls);

        _me.Flying = false;
        _me.Position = new Position(0, 95, 0);
        Tick();

        // Главный снова на полётнике — не ждём земли, жмём «Полёт» в падении
        _leader.Flying = true;
        _me.Position = new Position(0, 90, 0);
        Tick();

        Assert.Equal(["fly-toggle", "fly-toggle"], _actions.Calls);
    }

    [Fact]
    public void LeaderTookOff_MobAttacks_TakesOffFirst()
    {
        _leader.Flying = true;
        _leader.Position = new Position(2, 300, 0);
        _me.AddMob(0x80200001, "Мотылёк", 10, targetWid: _me.Wid);

        Tick();

        Assert.Equal("fly-toggle", _actions.Calls.First());
    }

    [Fact]
    public void LeaderFlies_WeInWater_TakeOffByDriver()
    {
        // Водитель всплывёт и нажмёт «Полёт»; висеть — над поверхностью, а не у точки под водой
        _land = FakeLand.Flat(-10, Bricks.Pool(-50, -50, 100, 0));
        _leader.Flying = true;
        _leader.Position = new Position(2, 300, 0);
        _me.InWater = true;
        _me.Position = new Position(0, -3, 0);

        Tick();
        Tick();

        Assert.Equal(["drive (0,0; 0,0; h 2,0) воздух"], _actions.Calls);
    }

    [Fact]
    public void LeaderFlies_TakeOffFromWaterFailed_TriesAgainLater()
    {
        _leader.Flying = true;
        _leader.Position = new Position(2, 300, 0);
        _me.InWater = true;
        _me.Position = new Position(0, -3, 0);
        Tick();

        Driver.Finish(DriveStatus.Failed, "не взлетел из воды за 3 раза");
        Tick();
        Tick(5);
        Assert.Single(_actions.Calls, c => c.StartsWith("drive"));

        Tick(5.1);
        Assert.Equal(2, _actions.Calls.Count(c => c.StartsWith("drive")));
    }

    [Fact]
    public void LeaderJumped_JumpsOnce()
    {
        _leader.Jumps = 1;

        Tick();
        Tick();

        Assert.Equal(["jump"], _actions.Calls.Where(c => c == "jump"));
    }

    [Fact]
    public void LeaderDoubleJumped_SecondJump()
    {
        _leader.Jumps = 1;
        Tick();
        _me.Jumps = 1;
        _leader.Jumps = 2;

        Tick();

        Assert.Equal(["jump", "jump"], _actions.Calls.Where(c => c == "jump"));
    }

    [Fact]
    public void LeaderJumped_DriverOnLink_NoJump()
    {
        Driver.Finish(DriveStatus.Link);
        _leader.Jumps = 1;

        Tick();

        Assert.DoesNotContain("jump", _actions.Calls);
    }

    [Fact]
    public void LeaderJumped_JumpOff_StaysDown()
    {
        _settings.Follow.Jump = false;
        _leader.Jumps = 1;

        Tick();

        Assert.DoesNotContain("jump", _actions.Calls);
    }

    [Fact]
    public void BothOnGround_NoJump()
    {
        Tick();

        Assert.DoesNotContain("jump", _actions.Calls);
    }

    [Fact]
    public void LeaderCastsPortal_CastsToo_OnceAndHoldsTurn()
    {
        _me.AddSkill(Portal);
        _leader.CastingSkillId = Portal;
        _leader.Position = new Position(30, 0, 0);

        Tick();
        _me.CastingSkillId = Portal;
        Tick();

        Assert.Equal([$"apply {Portal} 0"], _actions.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Portal_WaitsWholeCast_ButNotOneThatNeverStarted(bool starts)
    {
        _me.AddSkill(Portal);
        _leader.CastingSkillId = Portal;
        Tick();
        _me.CastingSkillId = starts ? Portal : 0;

        // Подготовка 10 с — дольше прежних 5 с ожидания: своё действие ждёт до конца
        for (var i = 0; i < 40; i++)
            Tick();

        Assert.Equal(starts, ((BotBrain)Brain).Pending.OfType<SkillAction>().Any());
        Assert.Single(_actions.Calls, c => c == $"apply {Portal} 0");
    }

    [Fact]
    public void LeaderCastsPortal_MineOnCooldown_Stays()
    {
        _me.AddSkill(Portal, cooldownLeftMs: 600_000);
        _leader.CastingSkillId = Portal;

        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply"));
    }

    private static readonly Position Bridge = new(-1703.7f, 219.6f, 97.8f);

    // Мастер телепортации в 2 м: строка 5 — «Посёлок у моста»
    private void AddTeleportMaster() => _me.Npcs.Add(new NpcInfo(0x80103F78, 0x80103F78, NpcKind.Npc, NpcState.Standing, 0,
        new Position(2, 0, 0), "Мастер телепортации", 0)
    {
        Tid = 2202,
        Teleports = [new TeleportPoint(2, 3701, "Портовый город", new Position(267.7f, 219.5f, 973.9f), 200),
                     new TeleportPoint(5, 4301, "Посёлок у моста", Bridge, 200)],
    });

    [Fact]
    public void LeaderTeleportedAtMaster_TeleportsToSamePoint()
    {
        AddTeleportMaster();
        _leader.Position = new Position(1, 0, 0);
        Tick();

        _leader.Position = Bridge;
        Tick();
        Tick(1);

        Assert.Equal(["npc-hello", "teleport 5"], _actions.Calls);
    }

    [Fact]
    public void LeaderTeleported_AsksMasterOnlyWhenHisWindowOpens()
    {
        // Ответ на «привет» опоздал (перс бежал): окна нет — через секунду не просим; открылось — сразу
        AddTeleportMaster();
        _me.NpcDialogOpen = false;
        _leader.Position = new Position(1, 0, 0);
        Tick();

        _leader.Position = Bridge;
        Tick();
        Tick(1.5);
        Assert.Equal(["npc-hello"], _actions.Calls);

        _me.NpcDialogOpen = true;
        Tick();
        Assert.Equal(["npc-hello", "teleport 5"], _actions.Calls);
    }

    [Fact]
    public void LeaderJumpedElsewhere_NoTeleport()
    {
        AddTeleportMaster();
        _leader.Position = new Position(1, 0, 0);
        Tick();

        _leader.Position = new Position(3000, 0, 3000);
        Tick();
        Tick(0.6);

        Assert.Empty(_actions.Calls);
    }

    private static readonly Position Gorge = new(-132.7f, 218.7f, -309.4f);

    // Мастера рядом нет; в таблице игры — «Древнее ущелье», в сумке — идеальная руна
    private void AddRune()
    {
        _me.Waypoints.Add(new TeleportPoint(0, 4401, "Древнее ущелье", Gorge, 0));
        _me.Runes.Add(69449);
        _me.Bag.Add(new InventoryItem(5, 69449, 0, 10, null, null));
    }

    [Fact]
    public void LeaderTeleportedNoMaster_UsesRune()
    {
        AddRune();
        _leader.Position = new Position(1, 0, 0);
        Tick();

        _leader.Position = Gorge;
        Tick();

        Assert.Equal(["rune 69449 4401"], _actions.Calls);
    }

    [Fact]
    public void LeaderTeleportedNoMaster_NoRunes_Stays()
    {
        AddRune();
        _me.Bag.Clear();
        _leader.Position = new Position(1, 0, 0);
        Tick();

        _leader.Position = Gorge;
        Tick();

        Assert.DoesNotContain(_actions.Calls, call => call.StartsWith("rune"));
    }

    [Fact]
    public void LeaderTeleportedAtMaster_TeleportsAtMasterNotRune()
    {
        AddRune();
        _me.Waypoints.Add(new TeleportPoint(0, 4301, "Посёлок у моста", Bridge, 0));
        AddTeleportMaster();
        _leader.Position = new Position(1, 0, 0);
        Tick();

        _leader.Position = Bridge;
        Tick();
        Tick(1);

        Assert.Equal(["npc-hello", "teleport 5"], _actions.Calls);
    }

    [Fact]
    public void LeaderTeleported_TeleportOff_Stays()
    {
        _settings.Follow.Teleport = false;
        AddTeleportMaster();
        _leader.Position = new Position(1, 0, 0);
        Tick();

        _leader.Position = Bridge;
        Tick();
        Tick(0.6);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void LeaderCastsPortal_PortalOff_Stays()
    {
        _settings.Follow.Portal = false;
        _me.AddSkill(Portal);
        _leader.CastingSkillId = Portal;

        Tick();

        Assert.DoesNotContain(_actions.Calls, c => c.StartsWith("apply"));
    }

    [Fact]
    public void LeaderStruckMob_SelectsSameMob()
    {
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6);
        Strike(mob.Wid);

        // Просьбу бою ассист ставит после него: выбирает бой на следующем снимке
        Tick();
        Tick();

        Assert.Equal([$"select {mob.Wid:X}"], _actions.Calls);
    }

    [Fact]
    public void LeaderStrikeGone_KeepsBeatingWhileMobAlive()
    {
        // Удар живёт в списке игры недолго: пропал из снимка главного — моба помним
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6);
        Strike(mob.Wid);
        Tick();
        _leader.Attacks.Clear();

        Tick();
        Assert.Equal([$"select {mob.Wid:X}"], _actions.Calls);

        // Моба перестали бы просить — бой бросил бы его и снял цель
        _me.TargetWid = mob.Wid;
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.Contains("бой: Мотылёк", Brain.Status);
    }

    [Fact]
    public void LeaderPetStruckMob_SelectsSameMob()
    {
        _leader.SetPets(1, new PetInCage(1, 1, 0));
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6);
        Strike(mob.Wid, FakeWorld.PetWid);

        Tick();
        Tick();

        Assert.Equal([$"select {mob.Wid:X}"], _actions.Calls);
    }

    [Fact]
    public void LeaderStruckAnother_SwitchesToIt()
    {
        var first = _leader.AddMob(0x80200001, "Мотылёк", 6);
        var second = _leader.AddMob(0x80200002, "Паук", 7);
        _me.AddMob(first.Wid, "Мотылёк", 6);
        _me.AddMob(second.Wid, "Паук", 7);
        Strike(first.Wid);
        Tick();
        Tick();
        Assert.Equal([$"select {first.Wid:X}"], _actions.Calls);

        // Старый удар ещё в списке, новый — по другому мобу
        _me.TargetWid = first.Wid;
        Tick();
        _actions.Calls.Clear();
        Strike(second.Wid);
        Tick();
        Tick();
        Assert.Equal(["unselect"], _actions.Calls);

        _me.TargetWid = 0;
        Tick();
        Assert.Equal(["unselect", $"select {second.Wid:X}"], _actions.Calls);
    }

    [Fact]
    public void LeaderPetHoldsOne_LeaderStrikesAnother_StaysOnLeaders()
    {
        // Пет главного держит одного, главный бьёт другого: новые удары пета не уводят с моба главного
        _leader.SetPets(1, new PetInCage(1, 1, 0));
        var held = _leader.AddMob(0x80200001, "Мотылёк", 6);
        var mob = _leader.AddMob(0x80200002, "Паук", 7);
        _me.AddMob(held.Wid, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Паук", 7);
        Strike(mob.Wid);
        Tick();
        Tick();
        _me.TargetWid = mob.Wid;

        for (var i = 0; i < 4; i++)
        {
            Strike(held.Wid, FakeWorld.PetWid);
            Tick();
        }

        Assert.Equal([$"select {mob.Wid:X}"], _actions.Calls.Where(call => call.StartsWith("select") || call == "unselect"));
        Assert.Contains("бой: Паук", Brain.Status);
    }

    [Fact]
    public void LeaderBeatsMobFarFromStart_StillAssists()
    {
        // Радиус фарма — про фарм: за главным ушли далеко от места «Старт», его моба всё равно бьём
        _settings.Target.FarmRadius = 30;
        Tick();
        _me.Position = _leader.Position = new Position(200, 0, 0);
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 206);
        _me.AddMob(mob.Wid, "Мотылёк", 206);
        Strike(mob.Wid);

        Tick();
        Tick();

        Assert.Contains($"select {mob.Wid:X}", _actions.Calls);
    }

    [Fact]
    public void PetNotSummoned_CallsAgainHere_NotToStart()
    {
        // Центра фарма у «Следовать» нет: пет не призвался — зовём снова там, где стоим, к месту «Старт» не идём
        _settings.Pet.Enabled = true;
        _me.SetPets(null, new PetInCage(1, 1, 0) { Name = "Скорпион", Habitat = Habitat.Ground });
        Tick();
        Assert.Equal(["summon 1"], _actions.Calls);

        _me.Position = _leader.Position = new Position(20, 0, 0);
        Tick(9); // призыв не подтвердился за 6 с
        Tick();
        Tick();

        Assert.DoesNotContain(_actions.Calls, call => call.StartsWith("move"));
        Assert.Equal("summon 1", _actions.Calls.Last());
    }

    [Fact]
    public void MobInLeaderTarget_NoStrike_DoesNotAttack()
    {
        // В цели, ранен, бьёт главного — а ни удара, ни каста главного по нему нет: не трогаем
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6, targetWid: LeaderWid, hp: 50, maxHp: 100);
        _leader.TargetWid = mob.Wid;
        _me.AddMob(mob.Wid, "Мотылёк", 6);

        Tick();
        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void MobAttacksLeader_LeaderDidNotStrike_DoesNotHelp()
    {
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6, targetWid: LeaderWid);
        _me.AddMob(mob.Wid, "Мотылёк", 6);

        Tick();
        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Theory]
    [InlineData("dead")]
    [InlineData("returning")]
    public void StruckMobDiedOrReturning_Forgotten(string what)
    {
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6);
        Strike(mob.Wid);
        Tick();
        _leader.Attacks.Clear();

        _me.Replace(mob, m => what == "dead" ? m with { State = NpcState.Dead } : m with { Returning = true });
        Tick();
        _actions.Calls.Clear(); // бой ходит раньше ассиста: на этом снимке у него ещё прежняя просьба
        // Тот же WID снова жив и стоит (возродился, вернулся домой) — главный его не бил, не трогаем
        _me.Replace(mob, m => m with { State = NpcState.Standing, Returning = false });
        Tick();
        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Theory]
    [InlineData(SkillKind.Attack)]
    [InlineData(SkillKind.Curse)]
    [InlineData(SkillKind.Unknown)] // тип скилла не узнали — любой каст по мобу в цели
    public void LeaderCastsAtMobInTarget_SelectsSameMobAtOnce(SkillKind kind)
    {
        // Удара ещё нет — главный только начал каст: помощник начинает вместе с ним
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6);
        _leader.AddSkill(Bolt, kind: kind);
        _leader.TargetWid = mob.Wid;
        LeaderCasts(Bolt);

        Tick();
        Tick();

        Assert.Equal([$"select {mob.Wid:X}"], _actions.Calls);
    }

    [Fact]
    public void LeaderCastsBuffWithMobInTarget_DoesNotAttack()
    {
        const int shield = 102;
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6);
        _leader.AddSkill(shield, kind: SkillKind.Bless);
        _leader.TargetWid = mob.Wid;
        LeaderCasts(shield);

        Tick();
        Tick();
        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void LeaderCancelledCast_HelperBreaksOwnCastAndForgetsMob()
    {
        var mob = LeaderCastsAtMob();
        Tick();
        Tick();
        HelperCastsAt(mob);
        Tick();

        // Каст главного кончился, а удара так и нет: ждём StrikeWait, потом отменяем и мы
        LeaderCasts(null);
        _actions.Calls.Clear();
        Tick();
        Tick(0.5);
        Assert.DoesNotContain("cancel", _actions.Calls);
        Tick(0.5);
        Assert.Equal(["cancel"], _actions.Calls);

        // Моба больше не просим — бой бросает его и снимает цель
        _me.Casting = false;
        _me.CastingSkillId = 0;
        Tick();
        Assert.Equal(["cancel", "unselect"], _actions.Calls);
    }

    [Fact]
    public void LeaderCastEnded_StrikeCameWithinWait_KeepsBeating()
    {
        var mob = LeaderCastsAtMob();
        Tick();
        Tick();
        HelperCastsAt(mob);
        Tick();

        // Удар от законченного каста приходит в список не сразу (ответ сервера, снимки)
        LeaderCasts(null);
        _actions.Calls.Clear();
        Tick();
        Tick(0.5);
        Strike(mob.Wid);
        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain("cancel", _actions.Calls);
        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.Contains("бой: Мотылёк", Brain.Status);
    }

    [Fact]
    public void LeaderStruckBefore_CancelledNextCast_KeepsBeating()
    {
        // Главный уже ударил моба — бой идёт: отмена следующего каста ничего не отменяет
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6);
        _leader.AddSkill(Bolt, kind: SkillKind.Attack);
        _leader.TargetWid = mob.Wid;
        Strike(mob.Wid);
        Tick();
        Tick();
        _leader.Attacks.Clear();
        HelperCastsAt(mob);
        LeaderCasts(Bolt);
        Tick();

        LeaderCasts(null);
        _actions.Calls.Clear();
        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain("cancel", _actions.Calls);
        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.Contains("бой: Мотылёк", Brain.Status);
    }

    [Fact]
    public void LeaderCancelledCast_MobBeatsHelper_FightGoesOn()
    {
        // Моб уже бьёт самого помощника — от него отобьётся бой, ассист свой каст не прерывает
        var mob = LeaderCastsAtMob(helperMobTarget: _me.Wid);
        Tick();
        HelperCastsAt(mob);
        Tick();

        LeaderCasts(null);
        _actions.Calls.Clear();
        for (var i = 0; i < 8; i++)
            Tick();

        Assert.DoesNotContain("cancel", _actions.Calls);
        Assert.DoesNotContain("unselect", _actions.Calls);
        Assert.Contains("бой: Мотылёк", Brain.Status);
    }

    [Fact]
    public void AssistOff_DoesNotHelp()
    {
        _settings.Follow.Assist = false;
        var mob = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.AddMob(mob.Wid, "Мотылёк", 6);
        Strike(mob.Wid);

        Tick();
        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void LeaderTookQuest_TakesSameFromNpcNearby()
    {
        AddNpc(_me, Giver, 3);
        _me.QuestCandidates = [new QuestInfo(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [], []) { GiverNpc = Giver }];
        _leader.Quests = [Quest()];

        Tick();
        Assert.Equal(["npc-hello"], _actions.Calls);
        Tick(1.1);
        Assert.Equal(["npc-hello", $"accept-task {Task}"], _actions.Calls);

        _me.Quests = [Quest()];
        Tick();
        Assert.Equal(["npc-hello", $"accept-task {Task}", "npc-back"], _actions.Calls);
    }

    [Fact]
    public void LeaderTookQuest_GameSaysNo_DoesNotGo()
    {
        AddNpc(_me, Giver, 3);
        _me.QuestCandidates = [new QuestInfo(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [], []) { GiverNpc = Giver }];
        _actions.QuestCheckAnswers[Task] = 5;
        _leader.Quests = [Quest()];

        Tick();
        Tick();

        Assert.DoesNotContain("npc-hello", _actions.Calls);
    }

    [Fact]
    public void QuestsOff_DoesNotTake()
    {
        _settings.Follow.Quests = false;
        AddNpc(_me, Giver, 3);
        _me.QuestCandidates = [new QuestInfo(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [], []) { GiverNpc = Giver }];
        _leader.Quests = [Quest()];

        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void LeaderHandedIn_HandsInDoneQuest()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [Quest(done: 10)];
        Tick();
        Assert.Empty(_actions.Calls);

        _leader.Quests = [];
        Tick();
        Assert.Equal(["npc-hello"], _actions.Calls);
        Tick(1.1);
        Assert.Equal(["npc-hello", $"return-task {Task}"], _actions.Calls);

        _me.Quests = [];
        Tick();
        Assert.Equal(["npc-hello", $"return-task {Task}", "npc-back"], _actions.Calls);
    }

    // NPC почти под нами (1 м по земле), на 5 м ниже: своим «привет» не достать
    private void AddNpcBelow() => _me.Npcs.Add(new NpcInfo(0x80103F91, 0x80103F91, NpcKind.Npc, NpcState.Standing, 0,
        new Position(1, -5, 0), "Фан Шэн", 0) { Tid = (int)Giver });

    [Fact]
    public void LeaderHandedInFlying_NpcBelow_GameFliesToNpcAndTalks()
    {
        _me.Flying = true;
        _leader.Flying = true;
        AddNpcBelow();
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        _leader.Quests = [];
        Tick();
        Assert.Equal(["talk 80103F91"], _actions.Calls);

        // Игра довела и заговорила: перс встал — просим сдать
        Tick(0.7);
        Tick(1);
        Assert.Equal(["talk 80103F91", $"return-task {Task}"], _actions.Calls);
    }

    [Fact]
    public void LeaderHandedIn_NpcFloorBelow_OnFoot_GameLeadsToNpc()
    {
        AddNpcBelow();
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        _leader.Quests = [];
        Tick();

        Assert.Equal(["talk 80103F91"], _actions.Calls);
    }

    // Помост 4 м (x 10…20, y 0…10) и пандус к нему с запада (x 0…10, y 0…4, 22°)
    private static Land DaisLand() => FakeLand.Flat(0, null, Bricks.Box(10, 0, -1, 20, 10, 4), Bricks.Ramp(0, 0, -1, 10, 4, 0, 4));

    [Fact]
    public void LeaderHandedIn_NpcFar_DriverToTalkReach_ThenStandsAndHello()
    {
        AddNpc(_me, Giver, 30);
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        _leader.Quests = [];
        Tick();
        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 3 — Старейшина"], _actions.Calls);

        // Подошли на 4,5 м, водитель ещё не сказал «дошёл»: «стоять», полсекунды постоять и «привет»
        _me.Position = new Position(26, 0, 0);
        Tick();
        Assert.DoesNotContain("npc-hello", _actions.Calls);
        Tick(0.5);
        Assert.Equal(["drive (30,0; 0,0; h 0,0) дальность 3 — Старейшина", "drive (26,0; 0,0; h 0,0) стоять", "npc-hello"], _actions.Calls);
    }

    [Fact]
    public void LeaderHandedIn_NpcOnDais_DriverLeadsUp()
    {
        // NPC на помосте у края, мы внизу под ним: раньше — «выше на 4 м» и подход игрой; на его пол ведёт водитель
        _land = DaisLand();
        _me.Position = _leader.Position = new Position(8.8f, 0, 8);
        _me.Npcs.Add(new NpcInfo(0x80103F91, 0x80103F91, NpcKind.Npc, NpcState.Standing, 0, new Position(11, 4, 8), "Фан Шэн", 0) { Tid = (int)Giver });
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        _leader.Quests = [];
        Tick();
        Tick();

        Assert.DoesNotContain("talk 80103F91", _actions.Calls);
        Assert.Equal(["drive (11,0; 8,0; h 4,0) дальность 3 — Фан Шэн"], _actions.Calls);
        Assert.Null(_stopped);
    }

    [Fact]
    public void LeaderHandedIn_NpcOnDaisDriverCouldNotGetUp_GameLeadsToNpc()
    {
        // Водитель на помост не довёл (пути нет — «ближе нельзя»), а мы всё под NPC: подход игрой
        _land = DaisLand();
        _me.Position = _leader.Position = new Position(8.8f, 0, 8);
        _me.Npcs.Add(new NpcInfo(0x80103F91, 0x80103F91, NpcKind.Npc, NpcState.Standing, 0, new Position(11, 4, 8), "Фан Шэн", 0) { Tid = (int)Giver });
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [Quest(done: 10)];
        Tick();
        _leader.Quests = [];
        Tick();

        Driver.Finish(DriveStatus.Arrived, "ближе нельзя");
        Tick();

        Assert.Equal("talk 80103F91", _actions.Calls.Last());
    }

    // Игра выдала задание-сообщение: в журнале новое задание, и тут же открылось окно NPC
    private void GameGivesMessageQuest()
    {
        _me.Quests = [];
        Tick();
        _me.Quests = [new QuestInfo(1300, "Сообщение", 0, QuestGoals.Talk, Giver, [], [])];
        _leader.Quests = _me.Quests;
    }

    [Fact]
    public void NpcWindowOpenedByGame_ClosesAfterSecond()
    {
        GameGivesMessageQuest();
        _me.NpcDialogOpen = true;
        Tick(0.25);
        Tick(0.5);
        Assert.DoesNotContain("npc-back", _actions.Calls);

        Tick(0.6);
        Assert.Equal(["npc-back"], _actions.Calls);
    }

    [Fact]
    public void GameWindowWithOneOption_AnswersItOnce()
    {
        GameGivesMessageQuest();
        _me.NpcDialogOpen = true;
        _me.NpcTalk = new NpcTalk("Отправляйтесь к Портовому городу", ["Хорошо."]);
        Tick(0.25);
        Tick(0.5);
        Assert.Empty(_actions.Calls);

        Tick(0.6);
        Assert.Equal(["npc-choose 0"], _actions.Calls);

        // Ответ не сработал (окно то же) — второй раз не отвечаем, закрываем
        for (var i = 0; i < 10; i++)
            Tick(1);
        Assert.Equal(["npc-choose 0", "npc-back"], _actions.Calls);
    }

    [Fact]
    public void GameWindowNextPage_AnswersEachPage()
    {
        GameGivesMessageQuest();
        _me.NpcDialogOpen = true;
        _me.NpcTalk = new NpcTalk("Страница 1", ["Далее"]);
        Tick(0.25);
        Tick(1);
        _me.NpcTalk = new NpcTalk("Страница 2", ["Хорошо."]);
        // Страница 2 пришла через 3,5 с после перемены журнала — окно то же, всё ещё от игры
        Tick(1);
        Tick(1.25);

        Assert.Equal(["npc-choose 0", "npc-choose 0"], _actions.Calls);
    }

    [Fact]
    public void GameWindowWithSeveralOptions_ClosesWithoutChoosing()
    {
        GameGivesMessageQuest();
        _me.NpcDialogOpen = true;
        _me.NpcTalk = new NpcTalk("Выберите путь", ["Свет", "Тьма"]);
        for (var i = 0; i < 10; i++)
            Tick(1);

        Assert.Equal(["npc-back"], _actions.Calls);
    }

    [Fact]
    public void NpcWindowOpenedByPlayer_JournalSame_LeavesIt()
    {
        _me.Quests = [];
        Tick();
        _me.NpcDialogOpen = true;
        for (var i = 0; i < 20; i++)
            Tick(1);

        Assert.DoesNotContain("npc-back", _actions.Calls);
    }

    [Fact]
    public void NpcWindowOpenedByPlayerLongAgo_ThenJournalChanged_LeavesIt()
    {
        _me.Quests = [];
        Tick();
        _me.NpcDialogOpen = true;
        for (var i = 0; i < 5; i++)
            Tick(1);
        _me.Quests = [new QuestInfo(1300, "Взял руками", 0, QuestGoals.Talk, Giver, [], [])];
        _leader.Quests = _me.Quests;
        for (var i = 0; i < 5; i++)
            Tick(1);

        Assert.DoesNotContain("npc-back", _actions.Calls);
    }

    [Fact]
    public void NpcWindowFlashed_LeavesIt()
    {
        GameGivesMessageQuest();
        _me.NpcDialogOpen = true;
        Tick();
        Tick(0.5);
        _me.NpcDialogOpen = false;
        Tick(0.6);
        _me.NpcDialogOpen = true;
        Tick(0.25);

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void LeaderHandedIn_MineNotDone_BeatsQuestMobNearby()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Quest(done: 3)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        _leader.Quests = [];
        var mob = new NpcInfo(0x80200002, 0x80200002, NpcKind.Mob, NpcState.Standing, 0, new Position(10, 0, 0), "Мотылёк", 0) { Tid = 1000 };
        _me.Npcs.Add(mob);
        Tick();
        Tick();

        Assert.DoesNotContain($"return-task {Task}", _actions.Calls);
        Assert.Contains($"select {mob.Wid:X}", _actions.Calls);
    }

    [Fact]
    public void LeaderStruckMob_AndMyQuestMobNearby_BeatsLeadersMobFirst_ThenMine()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Quest(done: 3)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        // Главный сдал; рядом моб моего задания (10 м) и моб, которого бьёт главный (6 м, чужой вид)
        _leader.Quests = [];
        var mine = new NpcInfo(0x80200002, 0x80200002, NpcKind.Mob, NpcState.Standing, 0, new Position(10, 0, 0), "Мотылёк", 0) { Tid = 1000 };
        _me.Npcs.Add(mine);
        var leaders = _leader.AddMob(0x80200001, "Кабан", 6);
        _me.AddMob(leaders.Wid, "Кабан", 6);
        Strike(leaders.Wid);
        Tick();
        Tick();

        Assert.Contains($"select {leaders.Wid:X}", _actions.Calls);
        Assert.DoesNotContain($"select {mine.Wid:X}", _actions.Calls);

        // Главный закончил (моб убит) — бой берёт моба своего задания
        _me.TargetWid = leaders.Wid;
        _me.Npcs.RemoveAll(n => n.Wid == leaders.Wid);
        _leader.Attacks.Clear();
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains($"select {mine.Wid:X}", _actions.Calls);
    }

    // Заявка заданий за главным снимается, как только просить нечего: задание выполнено — бой моба цели бросает и больше к нему не идёт
    [Fact]
    public void MyQuestBecameDone_OrderWithdrawn_FightDroppedAndMobNotTakenAgain()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Quest(done: 3)];
        _leader.Quests = [Quest(done: 10)];
        Tick();
        _leader.Quests = [];
        var mob = new NpcInfo(0x80200002, 0x80200002, NpcKind.Mob, NpcState.Standing, 0, new Position(10, 0, 0), "Мотылёк", 0) { Tid = 1000 };
        _me.Npcs.Add(mob);
        Tick();
        Tick();
        Assert.Contains($"select {mob.Wid:X}", _actions.Calls);
        _me.TargetWid = mob.Wid;
        _actions.Calls.Clear();

        // Задание выполнено (кто-то другой добил цели), моб жив и нас не бьёт
        _me.Quests = [Quest(done: 10)];
        for (var i = 0; i < 4; i++)
            Tick();

        Assert.Contains("unselect", _actions.Calls);
        _me.TargetWid = 0;
        _actions.Calls.Clear();
        for (var i = 0; i < 4; i++)
            Tick();
        Assert.DoesNotContain($"select {mob.Wid:X}", _actions.Calls);
    }

    // Ассист убил последнего моба задания: заявка заданий на другого моба того же вида снята, бой к нему не идёт
    [Fact]
    public void AssistKilledLastQuestMob_NoFightWithOtherQuestMob()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Quest(done: 9)];
        _leader.Quests = [Quest(done: 10)];
        Tick();
        _leader.Quests = [];
        var other = new NpcInfo(0x80200002, 0x80200002, NpcKind.Mob, NpcState.Standing, 0, new Position(10, 0, 0), "Мотылёк", 0) { Tid = 1000 };
        _me.Npcs.Add(other);
        var leaders = _leader.AddMob(0x80200001, "Мотылёк", 6);
        _me.Npcs.Add(new NpcInfo(leaders.Wid, leaders.Wid, NpcKind.Mob, NpcState.Standing, 0, new Position(6, 0, 0), "Мотылёк", 0) { Tid = 1000 });
        Strike(leaders.Wid);
        Tick();
        Tick();
        Assert.Contains($"select {leaders.Wid:X}", _actions.Calls);

        // Моб главного убит — это была последняя цель
        _me.Npcs.RemoveAll(n => n.Wid == leaders.Wid);
        _leader.Attacks.Clear();
        _me.Quests = [Quest(done: 10)];
        _me.TargetWid = 0;
        _actions.Calls.Clear();
        for (var i = 0; i < 6; i++)
            Tick();

        Assert.DoesNotContain($"select {other.Wid:X}", _actions.Calls);
    }

    // «Триумф»: 2 награды на выбор, как в игре
    private static QuestInfo Triumph() => new QuestInfo(1179, "Триумф", 0, QuestGoals.Talk, Giver, [], [])
    {
        RewardChoices = [[new RewardItem(12498, 1), new RewardItem(8617, 5)], [new RewardItem(12501, 1), new RewardItem(8647, 5)]],
    };

    [Fact]
    public void Board_LearnsLeadersRewardChoiceFromHisBag()
    {
        _leader.Quests = [Triumph()];
        _board.Publish(_leader.Snapshot());

        _leader.Quests = [];
        _board.Publish(_leader.Wait(0.25).Snapshot());
        Assert.Null(_board.RewardChoice("Главный", 1179));

        _leader.Bag.Add(new InventoryItem(1, 12501, 0, 1, null, null));
        _leader.Bag.Add(new InventoryItem(2, 8647, 9, 5, null, null));
        _board.Publish(_leader.Wait(0.25).Snapshot());

        Assert.Equal(1, _board.RewardChoice("главный", 1179));
    }

    [Fact]
    public void Board_RewardNeverCame_ChoiceUnknown()
    {
        _leader.Quests = [Triumph()];
        _board.Publish(_leader.Snapshot());
        _leader.Quests = [];
        _board.Publish(_leader.Wait(0.25).Snapshot());
        _board.Publish(_leader.Wait(11).Snapshot());

        _leader.Bag.Add(new InventoryItem(1, 12501, 0, 1, null, null));
        _leader.Bag.Add(new InventoryItem(2, 8647, 9, 5, null, null));
        _board.Publish(_leader.Wait(0.25).Snapshot());

        Assert.Null(_board.RewardChoice("Главный", 1179));
    }

    [Fact]
    public void LeaderHandedInWithChoice_HandsInSameReward()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Triumph()];
        _leader.Quests = [Triumph()];
        Tick();

        _leader.Quests = [];
        Tick();
        Assert.Empty(_actions.Calls);
        Assert.Contains("какую награду", Brain.Status);

        _leader.Bag.Add(new InventoryItem(1, 12501, 0, 1, null, null));
        _leader.Bag.Add(new InventoryItem(2, 8647, 9, 5, null, null));
        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "return-task 1179 награда 1"], _actions.Calls);
    }

    [Fact]
    public void LeaderHandedInWithChoice_Unknown_DoesNotHandIn()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Triumph()];
        _leader.Quests = [Triumph()];
        Tick();

        _leader.Quests = [];
        for (var i = 0; i < 20; i++)
            Tick(1);

        Assert.Equal(["whisper Главный: Не могу сдать «Триумф»: не знаю, какую награду ты выбрал"], _actions.Calls);
        Assert.Null(_stopped);
    }

    // Награды «Триумфа» по профилю Comeback 1.4.6: 12498 — тяжёлый нагрудник (подтип 127), 12501 — мантия (153)
    private void RewardGear()
    {
        GearInfo Armor(uint tid, uint subType) => new(tid, $"броня {tid}", GearKind.Armor, 4) { Group = subType, Defence = 10, Classes = 0xFFF };
        var gear = new[] { Armor(12498, 127), Armor(12501, 153) }.ToDictionary(g => g.Tid);
        _guide = new QuestGuide(GuidePoints.Empty)
        {
            Gear = tid => gear.TryGetValue(tid, out var g) ? g : null,
            RewardGear = new ProfileCatalog().Load("comeback146").Data.RewardGear,
        };
    }

    [Theory]
    [InlineData(1, "return-task 1179 награда 1")]  // маг — мантия, хотя главный взял тяжёлую броню
    [InlineData(0, "return-task 1179")]            // воин — тяжёлая броня
    public void LeaderHandedInWithChoice_SameRewardOff_HandsInByOwnClass(int cls, string handIn)
    {
        _settings.Follow.SameReward = false;
        RewardGear();
        _me.Class = cls;
        AddNpc(_me, Giver, 3);
        _me.Quests = [Triumph()];
        _leader.Quests = [Triumph()];
        Tick();

        _leader.Quests = [];
        _leader.Bag.Add(new InventoryItem(1, cls == 1 ? 12498u : 12501u, 0, 1, null, null));
        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", handIn], _actions.Calls);
        Assert.Null(_stopped);
    }

    [Fact]
    public void LeaderHandedInWithChoice_SameRewardOff_NoGear_HandsInFirst()
    {
        _settings.Follow.SameReward = false;
        _me.Class = 1;
        AddNpc(_me, Giver, 3);
        _me.Quests = [Triumph()];
        _leader.Quests = [Triumph()];
        Tick();

        _leader.Quests = [];
        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "return-task 1179"], _actions.Calls);
    }

    [Fact]
    public void LeaderHandedInWithoutChoice_SameRewardOff_HandsInItself()
    {
        _settings.Follow.SameReward = false;
        AddNpc(_me, Giver, 3);
        var quest = new QuestInfo(1180, "Без выбора", 0, QuestGoals.Talk, Giver, [], []);
        _me.Quests = [quest];
        _leader.Quests = [quest];
        Tick();

        _leader.Quests = [];
        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "return-task 1180"], _actions.Calls);
    }

    private const uint Teacher = 4000;
    // Не атакующий скилл по умолчанию (тот у ведомого уже есть)
    private const int Swarm = 330;

    // Главный учится у учителя рядом: был один скилл, появился «Исцеление питомца» (или вырос уровень)
    private void LeaderLearns(int level)
    {
        if (_leader.Skills.Count == 0)
            _leader.AddSkill(167);
        if (!_leader.Npcs.Any(n => n.Tid == Teacher))
            AddNpc(_leader, Teacher, 3);
        _board.Publish(_leader.Snapshot());
        _leader.Skills.RemoveAll(s => s.Id == Swarm);
        _leader.Skills.Add(new SkillInfo(Swarm, level, 0, 3000, 0, "Исцеление питомца"));
        _board.Publish(_leader.Wait(0.25).Snapshot());
    }

    [Fact]
    public void Board_RemembersTeacherWhenSkillLearned()
    {
        LeaderLearns(1);

        Assert.Equal((int)Teacher, _board.Teacher("Главный", Swarm));
    }

    // Рядом с учителем — другой NPC, ближе: где учителей видно, табло берёт того, кто учит этому скиллу
    [Fact]
    public void Board_NearerNpcDoesNotTeach_TakesTheTeacher()
    {
        _leader.TalkNpc = 0;
        AddNpc(_leader, 4001, 1);
        AddNpc(_leader, Teacher, 3);
        _leader.Npcs[_leader.Npcs.Count - 1] = _leader.Npcs[_leader.Npcs.Count - 1] with { Teaches = [Swarm] };

        LeaderLearns(1);

        Assert.Equal((int)Teacher, _board.Teacher("Главный", Swarm));
    }

    [Fact]
    public void Board_SkillWithoutNpcNearby_TeacherUnknown()
    {
        _leader.AddSkill(167);
        _board.Publish(_leader.Snapshot());
        _leader.AddSkill(Swarm);
        _board.Publish(_leader.Wait(0.25).Snapshot());

        Assert.Null(_board.Teacher("Главный", Swarm));
    }

    [Fact]
    public void LeaderLearnedSkill_LearnsAtSameTeacher()
    {
        LeaderLearns(1);
        AddNpc(_me, Teacher, 3);

        Tick();
        Assert.Equal(["npc-hello"], _actions.Calls);
        Tick(1.1);
        Assert.Equal(["npc-hello", $"learn-skill {Swarm}"], _actions.Calls);

        _me.Skills.Add(new SkillInfo(Swarm, 1, 0, 3000, 0, "Исцеление питомца"));
        Tick();
        Assert.Equal(["npc-hello", $"learn-skill {Swarm}", "npc-back"], _actions.Calls);
    }

    [Fact]
    public void LeaderRaisedSkill_RaisesLevelByLevel()
    {
        _me.Skills.Add(new SkillInfo(Swarm, 1, 0, 3000, 0, "Исцеление питомца"));
        LeaderLearns(3);
        AddNpc(_me, Teacher, 3);

        Tick();
        Tick(1.1);
        _me.Skills[_me.Skills.Count - 1] = new SkillInfo(Swarm, 2, 0, 3000, 0, "Исцеление питомца");
        Tick();
        // Второй «привет» — не раньше 2,2 с после первого
        Tick(1);
        Tick(1.1);

        Assert.Equal(2, _actions.Calls.Count(x => x == $"learn-skill {Swarm}"));
    }

    // «Ограничения скиллов»: 0 — за главным не учим вовсе, 2 — поднимаем с 1 до 2 и дальше не качаем
    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 2, 1)]
    public void SkillLimit_StopsLearningAfterLeader(int mine, int max, int learned)
    {
        _settings.Develop.SkillLimits.Add(new SkillLimit { Skill = Swarm, MaxLevel = max });
        if (mine > 0)
            _me.Skills.Add(new SkillInfo(Swarm, mine, 0, 3000, 0, "Исцеление питомца"));
        LeaderLearns(3);
        AddNpc(_me, Teacher, 3);

        for (var i = 0; i < 20; i++)
        {
            Tick(1.1);
            if (_actions.Calls.Count(x => x == $"learn-skill {Swarm}") is > 0 and var count)
                _me.Skills[_me.Skills.Count - 1] = new SkillInfo(Swarm, mine + count, 0, 3000, 0, "Исцеление питомца");
        }

        Assert.Equal(learned, _actions.Calls.Count(x => x == $"learn-skill {Swarm}"));
        Assert.Null(_stopped);
    }

    [Fact]
    public void TeacherRefuses_GivesUpUntilLeaderGoesHigher()
    {
        LeaderLearns(1);
        AddNpc(_me, Teacher, 3);

        for (var i = 0; i < 40; i++)
            Tick(1);

        Assert.Equal(3, _actions.Calls.Count(x => x == $"learn-skill {Swarm}"));
        Assert.Null(_stopped);
    }

    [Fact]
    public void SkillsOff_DoesNotLearn()
    {
        _settings.Follow.Skills = false;
        LeaderLearns(1);
        AddNpc(_me, Teacher, 3);

        Tick();

        Assert.Empty(_actions.Calls);
    }

    // «Призыв дрессировщицы» 5909 → «Верный друг» 5912: у главного уже следующая цепочка «Умение управления» 5910
    [Fact]
    public void LeaderPassedChain_HandsInMyDoneSubquestEvenIfNeverSeenAtLeader()
    {
        const uint Trainer = 11534;
        AddNpc(_me, Trainer, 2);
        _me.Quests =
        [
            new QuestInfo(5909, "Призыв дрессировщицы", 0, QuestGoals.Parts, 0, [], []),
            new QuestInfo(5912, "Верный друг", 5909, QuestGoals.Talk, Trainer, [], []),
        ];
        _leader.Quests = [new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], [])];

        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "return-task 5912"], _actions.Calls);
    }

    // «Общее дело» 14: главный сдал подзадание «Необходимые материалы» 120 и взял следующее «Разговор со швеей» 127
    [Fact]
    public void LeaderHandedSubquestAndMovedOn_HandsInMine()
    {
        const uint Elder = 2192;
        AddNpc(_me, Elder, 2);
        var chain = new QuestInfo(14, "Общее дело", 0, QuestGoals.Parts, 0, [], []);
        var materials = new QuestInfo(120, "Необходимые материалы", 14, QuestGoals.Talk, Elder, [], []);
        _me.Quests = [chain, materials];
        _leader.Quests = [chain, materials];
        Tick();
        Assert.Empty(_actions.Calls);

        _leader.Quests = [chain, new QuestInfo(127, "Разговор со швеей", 14, QuestGoals.Talk, 2194, [], [])];
        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "return-task 120"], _actions.Calls);
    }

    [Fact]
    public void LeaderStillOnChain_DoesNotHandIn()
    {
        AddNpc(_me, Giver, 2);
        _me.Quests = [new QuestInfo(5909, "Призыв", 0, QuestGoals.Parts, 0, [], []), new QuestInfo(5912, "Верный друг", 5909, QuestGoals.Talk, Giver, [], [])];
        _leader.Quests = [new QuestInfo(5909, "Призыв", 0, QuestGoals.Parts, 0, [], []), new QuestInfo(5911, "Друг", 5909, QuestGoals.Talk, Giver, [], [])];

        Tick();

        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void GameRefusedQuest_ChecksAgainLater()
    {
        AddNpc(_me, Giver, 3);
        _me.QuestCandidates = [new QuestInfo(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [], []) { GiverNpc = Giver }];
        _actions.QuestCheckAnswers[Task] = 15;
        _leader.Quests = [Quest()];
        Tick();
        Assert.Empty(_actions.Calls);

        _actions.QuestCheckAnswers.Remove(Task);
        Tick(31);

        Assert.Equal(["npc-hello"], _actions.Calls);
    }

    [Fact]
    public void GameRefusedQuest_ChecksAgainIn2Seconds()
    {
        AddNpc(_me, Giver, 3);
        _me.QuestCandidates = [new QuestInfo(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [], []) { GiverNpc = Giver }];
        _actions.QuestCheckAnswers[Task] = 15;
        _leader.Quests = [Quest()];
        Tick();

        _actions.QuestCheckAnswers.Remove(Task);
        Tick(2.1);

        Assert.Contains("npc-hello", _actions.Calls);
    }

    [Fact]
    public void LeaderJustTookQuest_GameSaysNo_TellsLeaderOnce()
    {
        AddNpc(_me, Giver, 3);
        _me.QuestCandidates = [new QuestInfo(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [], []) { GiverNpc = Giver }];
        _actions.QuestCheckAnswers[Task] = 15;
        Tick();

        _leader.Quests = [Quest()];
        for (var i = 0; i < 10; i++)
            Tick(1);

        Assert.Equal(["whisper Главный: Не могу взять «Мотыльки»: игра не даёт (код 15)"], _actions.Calls);
    }

    [Fact]
    public void LeaderHadQuestBeforeStart_DoesNotTellLeader()
    {
        _me.QuestCandidates = [new QuestInfo(Task, "Мотыльки", 0, QuestGoals.Kill, Giver, [], []) { GiverNpc = Giver }];
        _leader.Quests = [Quest()];

        for (var i = 0; i < 5; i++)
            Tick(1);

        Assert.DoesNotContain(_actions.Calls, call => call.StartsWith("whisper"));
    }

    [Fact]
    public void LeaderHandedIn_MineNotDone_TellsLeaderAtOnce()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Quest(done: 3)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        _leader.Quests = [];
        Tick();

        Assert.Equal(["whisper Главный: Не могу сдать «Мотыльки»: не выполнено, моб 1000 3/10"], _actions.Calls);
    }

    [Fact]
    public void LeaderHandedIn_NpcNotSeen_TellsLeader()
    {
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        _leader.Quests = [];
        Tick();

        Assert.Equal(["whisper Главный: Не могу сдать «Мотыльки»: не вижу NPC"], _actions.Calls);
    }

    [Fact]
    public void NpcRefusedHandIn_TellsLeaderAfterFirstRefusal()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [Quest(done: 10)];
        Tick();

        _leader.Quests = [];
        Tick();
        Tick(1.1);
        Tick(4.1);
        Tick();

        Assert.Contains($"whisper Главный: Не могу сдать «Мотыльки»: NPC не принял задание {Task}", _actions.Calls);
    }

    // Задание, которое главный получил сам от игры (у нас его взять «пока не берём»), а потом сдал: сдаём сразу, пропуск взятия не держит
    [Fact]
    public void SkippedTakingDoesNotDelayHandingIn()
    {
        AddNpc(_me, Giver, 3);
        _me.Quests = [];
        Tick();

        // Главный получил задание от игры (кто даёт — не знаем): «пока не берём»
        _leader.Quests = [Quest(done: 10)];
        Tick();
        // Нам игра выдала то же, главный сдал
        _me.Quests = [Quest(done: 10)];
        _leader.Quests = [];
        Tick();
        Tick(1.1);

        Assert.Contains($"return-task {Task}", _actions.Calls);
    }

    [Fact]
    public void ChooseOneParent_TakesSubquestNotParent()
    {
        const uint Trainer = 11534;
        AddNpc(_me, Trainer, 3);
        var wolf = new QuestInfo(5913, "Свирепый волк", 5910, QuestGoals.Kill, Trainer, [], []) { GiverNpc = Trainer };
        _me.QuestCandidates = [new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = Trainer, Options = [wolf] }];
        _leader.Quests = [new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], []), wolf];
        // На номер подзадания проверка игры всегда отвечает отказом
        _actions.QuestCheckAnswers[5913] = 18;

        Tick();
        Tick(1.1);

        Assert.Equal(["npc-hello", "accept-task 5913"], _actions.Calls);
    }

    [Fact]
    public void ChooseOneParentRefused_SubquestNotTaken()
    {
        const uint Trainer = 11534;
        AddNpc(_me, Trainer, 3);
        var wolf = new QuestInfo(5913, "Свирепый волк", 5910, QuestGoals.Kill, Trainer, [], []) { GiverNpc = Trainer };
        _me.QuestCandidates = [new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], []) { GiverNpc = Trainer, Options = [wolf] }];
        _leader.Quests = [new QuestInfo(5910, "Умение управления", 0, QuestGoals.Parts, 0, [], []), wolf];
        _actions.QuestCheckAnswers[5910] = 7;

        Tick();
        Tick(1.1);

        Assert.DoesNotContain(_actions.Calls, call => call.StartsWith("accept-task"));
    }

    [Fact]
    public void AsksLeaderTabToReadQuests()
    {
        Tick();

        Assert.True(_board.QuestsWanted("Главный", _me.Time));
    }

    [Fact]
    public void DistanceIsClamped()
    {
        _settings.Follow.Distance = 1000;

        _settings.Normalize();

        Assert.Equal(FollowSettings.MaxDistance, _settings.Follow.Distance);
    }
}
