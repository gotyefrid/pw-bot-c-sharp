using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Develop;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.Clicker;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Stats;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Режим работы бота — свой ход выполнения на каждом снимке. Окно знает только этот интерфейс: новый режим — новый набор
/// поведений в <see cref="BotModes"/> (или свой класс), мозг и окно не трогаются.
/// </summary>
public interface IBotRunner
{
    /// <summary>Что делает бот — для окна.</summary>
    string Status { get; }

    event Action<string>? StatusChanged;

    /// <summary>Режим сам просит остановку (персонаж погиб и т.п.).</summary>
    event Action<string>? StopRequested;

    void Tick(WorldState world);

    /// <summary>
    /// После хода: чем перс занят так, что обрывать нельзя (бой, на нас напали, банк, копание, каст) — для лога; null —
    /// свободен, клиент можно закрыть (перезапуск, когда у игры мало памяти).
    /// </summary>
    string? Busy { get; }

    void UpdateSettings(BotSettings settings);

    void Reset();

    /// <summary>
    /// Часть режима с нужной окну возможностью: <see cref="IRouteProgress"/> — какая точка маршрута текущая (потом так же —
    /// текущий шаг кликера). Окно спрашивает возможность, а не класс режима. Нет такой части — null.
    /// </summary>
    T? Part<T>() where T : class;
}

public static class BotModes
{
    public static string Title(BotMode mode) => mode switch
    {
        BotMode.GatherResources => "Собирать ресурсы",
        BotMode.Clicker => "Кликер",
        BotMode.LevelUp => "Выполнение квестов",
        BotMode.Follow => "Следовать",
        _ => "Бить мобов",
    };

    // Сторож пати стоит первым в каждом режиме: группа окна держит пати у запущенного бота, чем бы он ни занимался (хода не занимает)
    // За ним — очки по кнопке «Вложить сейчас»: тоже в каждом режиме и тоже хода не занимают
    private static PartyKeeperBehavior Keeper(LeaderBoard? leaders, GroupBoard? groups) => new(leaders ?? LeaderBoard.Shared, groups ?? GroupBoard.Shared);

    /// <summary>Собрать режим: мозг (<see cref="BotBrain"/>) один, режимы отличаются набором поведений и их порядком.</summary>
    /// <param name="routeStart">Обход: с какой точки начинать (с 0) — выбранная в окне.</param>
    /// <param name="random">Паузы и разброс; тесты задают свой, чтобы ход повторялся.</param>
    /// <param name="quests">Прокачка: где мобы и NPC; нет — без точек (идти можно только к тем, кого видно). «Следовать» берёт отсюда
    /// только вещи для выбора награды, остальные режимы — что нужно заданиям (не продавать).</param>
    /// <param name="stats">Куда писать статистику (персонажа); нет — не ведём.</param>
    /// <param name="leaders">Где брать снимки других вкладок («Следовать» — главного, сторож пати — своих); нет — общее табло окна (<see cref="LeaderBoard.Shared"/>).</param>
    /// <param name="groups">Табло групп (<see cref="GroupBoard.Shared"/> по умолчанию) — сторож пати, он первый в каждом режиме.</param>
    /// <param name="team">Табло заданий групп (<see cref="TeamBoard.Shared"/> по умолчанию) — факты бота заданий.</param>
    /// <param name="gone">Блокнот ресурсов: что пропало у нас на глазах (обход ждёт появления у точки); нет — не ждём.</param>
    /// <param name="drainMark">Отметка «слив опыта идёт» (переживает перезапуск); нет — слив только по порогу.</param>
    /// <param name="alert">Куда писать «бот стоит, нужна помощь» (Telegram); нет — только в лог.</param>
    /// <param name="land">Местность нового пути (суша, вода, этаж); нет — файлов игры нет.</param>
    /// <param name="killedByPlayer">Убил ли игрок перса, умершего в это время (по чату); нет — не знаем.</param>
    /// <param name="masters">Мастера телепортации рядом (дальние походы и задания идут через них, если быстрее); нет — у прокачки берётся из
    /// <paramref name="quests"/>, у остальных — пешком.</param>
    /// <param name="mapWay">Переход между картами (подземелья) в автопути; нет — по ящикам из <paramref name="quests"/>, у остальных — нет.</param>
    /// <param name="townPoint">Куда с места перенесёт «в город»; нет — без переносов в дальнем пути.</param>
    /// <param name="jumps">Память о потраченных переносах, одна на подключение.</param>
    /// <param name="teachers">Учителя скиллов на всех картах; нет — к учителю не ходим.</param>
    /// <param name="statHold">Отправленные очки без ответа, одни на подключение; нет — только на этот запуск.</param>
    /// <param name="landNow">Местность карты, на которой перс сейчас; нет — одна, <paramref name="land"/>.</param>
    public static IBotRunner Create(BotMode mode, ActionRunner runner, ClassSkills skills, BotSettings settings, ILogger log,
        IReadOnlyCollection<uint>? gatherTools = null, int routeStart = 0, Random? random = null, QuestGuide? quests = null,
        IStatsSink? stats = null, LeaderBoard? leaders = null, GroupBoard? groups = null, Resources.IGoneResources? gone = null,
        IExpDrainMark? drainMark = null, Action<string>? alert = null, Travel.Land? land = null, Func<DateTime, bool>? killedByPlayer = null,
        Func<WorldState, IReadOnlyList<Travel.TeleportMaster>>? masters = null, TeamBoard? team = null, Func<GearCatalog?>? catalog = null,
        RewardGearData? rewardGear = null, Func<WorldState, IReadOnlyList<Vendor>>? vendors = null, Func<int, int, SkillNeed?>? skillNeed = null,
        Func<int, IReadOnlyList<Develop.TeachSkill>>? skillsOfClass = null, MapWay? mapWay = null, Func<Travel.Land?>? landNow = null,
        Func<Position, Position?>? townPoint = null, JumpMemory? jumps = null, Func<WorldState, IReadOnlyList<SkillTeacher>>? teachers = null,
        StatHold? statHold = null)
    {
        // Копия настроек: окно может менять свои дальше (новые мозг получит через UpdateSettings)
        var context = new BrainContext(runner, skills, log, random ?? new Random())
        {
            Settings = settings.Clone(), Stats = stats, GoneResources = gone, DrainMark = drainMark, Alert = alert,
            Land = land, KilledByPlayer = killedByPlayer, Masters = masters ?? quests?.Masters, Catalog = catalog, Vendors = vendors, SkillNeed = skillNeed, SkillsOfClass = skillsOfClass, Teachers = teachers,
            StatHold = statHold ?? new StatHold(),
            RewardGear = rewardGear ?? quests?.RewardGear ?? new RewardGearData(),
            NeededOf = quests is null ? null : (w, listed) => quests.Needed(w, (groups ?? GroupBoard.Shared).GroupOf(w.Host.Name), listed),
            MapWay = mapWay ?? (quests is null ? MapWay.None : new MapWay(quests.Points.Maps)), LandNow = landNow, TownPoint = townPoint, Teleport = new WayTeleport(jumps),
        };
        var tools = gatherTools ?? [];
        return mode switch
        {
            BotMode.GatherResources => GatherResources(context, tools, routeStart, Keeper(leaders, groups)),
            BotMode.Clicker => Clicker(context, Keeper(leaders, groups)),
            BotMode.LevelUp => LevelUp(context, quests ?? new QuestGuide(GuidePoints.Empty), leaders ?? LeaderBoard.Shared, groups ?? GroupBoard.Shared, team ?? TeamBoard.Shared),
            BotMode.Follow => Follow(context, leaders ?? LeaderBoard.Shared, Keeper(leaders, groups), quests),
            _ => FarmMobs(context, tools, Keeper(leaders, groups), groups ?? GroupBoard.Shared),
        };
    }

    /// <summary>
    /// Только ремонт у NPC или из сумки — тот же <see cref="RepairBehavior"/>, что в «Бить мобов»: проверка ремонта на живом
    /// клиенте (Probe repair). <paramref name="back"/> — после ремонта лететь обратно в центр фарма, как бот; нет — остаться у NPC.
    /// </summary>
    public static IBotRunner RepairOnly(ActionRunner runner, ClassSkills skills, BotSettings settings, ILogger log, bool back, Travel.Land? land = null)
    {
        var context = new BrainContext(runner, skills, log, new Random()) { Settings = settings.Clone(), Land = land };
        // «Дом» — место запуска команды: запоминается на первом ходу, до того как ремонт уведёт перса к NPC
        var home = new FarmHome();
        var repair = new RepairBehavior(c => back ? home.FarmSpot(c) : null, SavedRepairNpc);
        return new BotBrain(context, [home, repair], main: repair);
    }

    /// <summary>Кликер: только сценарий из списка — без банок, пета и боя (банка — шагом с условием «HP меньше %»).</summary>
    private static BotBrain Clicker(BrainContext context, PartyKeeperBehavior keeper)
    {
        var clicker = new ClickerBehavior();
        return new BotBrain(context, [keeper, new StatOrderBehavior(), clicker], main: clicker);
    }

    /// <summary>
    /// Выполнение квестов: сторож пати (хода не занимает: вкладки группы собираются в пати) → выжить → лечить и воскрешать пати (в группе) → бафы на себя и пати → ремонт из сумки на месте (к NPC не летим) → (прервать каст без цели) → драться на высоте моба (летим, а он наземный — сесть) → пет → медитация → открыть счастливые билеты → убрать в банк из сумки (после лута и когда сумка почти полна) → бой (напавших — первыми, потом моба задания, которого выбрали
    /// задания; бьёт тем, что настроено в «Общем») → лут (как настроен; он же возвращает бой к поиску после убийства) → задания по
    /// плану: найти моба цели и подойти к нему, копать ресурс цели, дойти до места, ходить «умно», брать и сдавать у NPC. Окна, которые
    /// открыла игра (задание-сообщение), — перед заданиями: один вариант — ответить им, несколько — закрыть (<see cref="GameDialogBehavior"/>).
    /// </summary>
    // NPC ремонта из настроек («Общее → Ремонт»): его передают режимы, где бот чинит у NPC (фарм, обход); в квестах — только из сумки
    private static RepairNpc? SavedRepairNpc(BrainContext c) => c.Settings.Repair.Npc;

    // Точка медитации из настроек («Общее → Медитация»): её передают режимы, где перс может уйти к ней (фарм, обход); квесты не передают —
    // ход держат задания, к точке за сотни метров перс не уводится
    private static FarmPoint? MeditationPoint(BrainContext c) => c.Settings.Meditation.FindPoint();

    // Квесты: «центра фарма» нет — ни пет, ни медитация никуда не ведут перса (место запуска бота — не его дом); ход остаётся у заданий.
    // Погиб в группе — сначала дать лекарю пати воскресить (ждать «Ждать воскрешения» группы), потом встать в ближнем городе, назад ведут
    // задания (шаг группы с табло); одиночка — стоп, как было
    private static BotBrain LevelUp(BrainContext context, QuestGuide guide, LeaderBoard leaders, GroupBoard groups, TeamBoard team)
    {
        var quests = new QuestBehavior(guide, team, groups);
        string GroupOf(BrainContext c) => groups.GroupOf(c.World.Host.Name);
        var revival = new Revival(leaders, team, c => GroupOf(c) is { Length: > 0 } group ? groups.ReviveWaitOf(group) : TimeSpan.Zero);
        // Лечить пати — только в группе, когда в заданиях двое и больше (механика общая, включается режимом)
        var heal = new PartyHealBehavior(leaders, c => GroupOf(c) is { Length: > 0 } group
                                                       && team.Of(groups.Members(group).Select(m => m.Nick), c.Now).Count >= 2);
        return new BotBrain(context,
            [new PartyKeeperBehavior(leaders, groups), new StatOrderBehavior(), new DeathReturnBehavior(reviveOnly: c => GroupOf(c).Length > 0, revival: revival),
             new SurvivalBehavior(), heal, new PartyBuffBehavior(), new RepairBehavior(_ => null, _ => null, bagOnly: true), new UselessCastBehavior(), new FightStanceBehavior(), new PetSkillBehavior(), new PetBehavior(), new MeditationBehavior(), new TicketBehavior(), new StashBehavior(), new SellBehavior(), new PotionStockBehavior(), new WearBestBehavior(), new DevelopBehavior(team: team, groups: groups),
             new CombatBehavior(defendOnly: true), new LootBehavior(),
             new GameDialogBehavior(), quests],
            main: quests);
    }

    // «Бить мобов»: участник группы один к учителю не уходит — группа осталась бы без него, а общих шагов, между которыми идти всем, у режима нет
    private static Func<BrainContext, string?> NotFromGroup(GroupBoard groups)
        => c => groups.GroupOf(c.World.Host.Name).Length > 0 ? "в группе к учителю не хожу — чтобы учиться, уберите персонажа из группы" : null;

    /// <summary>
    /// Следовать за главным (персонаж другой вкладки): прыгнуть, как он (хода не занимает) → выжить → «Городской портал», если его кастует главный → бафы → (прервать каст без цели) → пет → открыть счастливые билеты → бой (напавших — первыми, потом
    /// моба, которого просят: бьёт главный или нужен своему заданию; бьёт тем, что настроено в «Общем») → лут → телепорт у мастера, если у него телепортировался главный → ассист (просьба бою)
    /// → задания за главным (взять и сдать у NPC рядом) → скиллы за главным (у того же учителя) → окна, которые открыла игра (один
    /// вариант — ответить им, несколько — закрыть) → идти за главным.
    /// </summary>
    private static BotBrain Follow(BrainContext context, LeaderBoard leaders, PartyKeeperBehavior keeper, QuestGuide? quests)
    {
        var follow = new FollowBehavior(leaders);
        return new BotBrain(context,
            [keeper, new StatOrderBehavior(), new FollowJumpBehavior(leaders), new FollowFlightBehavior(leaders), new SurvivalBehavior(), new FollowPortalBehavior(leaders), new PartyBuffBehavior(), new UselessCastBehavior(), new PetSkillBehavior(), new PetBehavior(), new TicketBehavior(), new CombatBehavior(defendOnly: true),
             new LootBehavior(), new FollowTeleportBehavior(leaders), new AssistBehavior(leaders), new FollowQuestBehavior(leaders, quests), new FollowSkillsBehavior(leaders), new GameDialogBehavior(), follow],
            main: follow);
    }

    /// <summary>
    /// Фарм мобов (единственный режим с центром фарма — <see cref="FarmHome"/>): после смерти → долететь до центра фарма («Старт» издалека) → слив опыта → выжить → бафы → (прервать каст без цели) → пет → медитация → открыть счастливые билеты → убрать в банк (после лута) → копать ресурсы в радиусе фарма →
    /// бой → лут → вернуться в центр фарма. Первой — запись центра фарма в лог; ни она, ни прерывание каста хода не занимают.
    /// «После смерти» — встать в городе и вернуться: смерть ждали (слив опыта) — куда скажет слив, нет — в центр фарма, если включено
    /// «встать и вернуться»; пока встаёт и летит, ход у него.
    /// Слив опыта — за ним: пока он идёт, ход всегда у него, остальные не ходят (и пета не зовут, и банки не пьют).
    /// </summary>
    private static BotBrain FarmMobs(BrainContext context, IReadOnlyCollection<uint> tools, PartyKeeperBehavior keeper, GroupBoard groups)
    {
        // Центр фарма и радиус — только у этого режима: пет не призвался — отойти в центр, бить — в радиусе, после смерти и ремонта — назад
        var home = new FarmHome();
        var combat = new CombatBehavior(area: home.InArea);
        var afterDeath = new DeathReturnBehavior(home.FarmSpot);
        return new BotBrain(context,
            [keeper, new StatOrderBehavior(), home, afterDeath, new RepairBehavior(home.FarmSpot, SavedRepairNpc), new StartTripBehavior(home), new ExpDrainBehavior(new DeathDrain(afterDeath), home.FarmSpot), new SurvivalBehavior(), new PartyBuffBehavior(), new UselessCastBehavior(), new FarmStanceBehavior(home), new PetSkillBehavior(), new PetBehavior(home.Center, airPost: c => home.HostInArea(c, c.World.Host.Position)), new MeditationBehavior(home.FarmSpot, MeditationPoint), new TicketBehavior(), new StashBehavior(), new SellBehavior(), new PotionStockBehavior(), new WearBestBehavior(), new DevelopBehavior(home: home.FarmSpot, stay: NotFromGroup(groups)), new GatherBehavior(tools, new FarmAreaScope(home)),
             combat, new LootBehavior(), new ReturnBehavior(home)],
            main: combat);
    }

    /// <summary>
    /// Обход ресурсов: после смерти → ремонт (как в «Бить мобов», по общим настройкам: боя нет — поношено — чиним из сумки или у NPC;
    /// от NPC не возвращаемся — обход сам летит к своей точке) → выжить → (прервать каст без цели) → уйти вверх от опасного моба → бафы → драться на высоте моба (наземный — сесть) → пет (центра
    /// фарма нет: не призвался — зовёт снова на месте, никуда не уходит) → медитация → открыть счастливые билеты → убрать в банк (после лута) → копать у текущей точки (у ресурса агрессивные мобы — сначала пет: летающий в полёте, наземный — сесть вне агра) → защита
    /// (бьём только напавших, опасных — никогда) → лут → к следующей точке. «После смерти» — включено «встать и вернуться»: встать в городе и долететь
    /// до точки, у которой погибли (дальше обход как обычно); выключено — стоп; пока встаёт и летит, ход у него.
    /// </summary>
    private static BotBrain GatherResources(BrainContext context, IReadOnlyCollection<uint> tools, int routeStart, PartyKeeperBehavior keeper)
    {
        var combat = new CombatBehavior(defendOnly: true, leaveDangerous: true);
        var route = new RouteBehavior(tools, routeStart);
        return new BotBrain(context,
            [keeper, new StatOrderBehavior(), new DeathReturnBehavior(route.AfterDeath), new RepairBehavior(_ => null, SavedRepairNpc), new SurvivalBehavior(), new UselessCastBehavior(), new EscapeBehavior(route), new PartyBuffBehavior(), new FightStanceBehavior(), new PetSkillBehavior(), new PetBehavior(stepAside: true),
             new MeditationBehavior(seat: MeditationPoint), new TicketBehavior(), new StashBehavior(), new GatherBehavior(tools, route, petAhead: true), combat, new LootBehavior(), route],
            main: combat);
    }
}
