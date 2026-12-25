using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Develop;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.Stats;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Всё, что нужно поведению на одном шаге мозга.</summary>
public sealed class BrainContext
{
    private readonly Dictionary<string, DateTime> _lastSaid = [];

    // Итоги действий: исполнитель отдаёт их по ходу — на снимке, а «не отправлено» и «отменено» — прямо при отправке,
    // посреди хода поведения. Раздать хозяевам можно только между ходами (BotBrain), иначе OnOutcome сработает посреди
    // чужого (или своего же) Tick
    private readonly List<ActionOutcome> _outcomes = [];

    internal BrainContext(ActionRunner runner, ClassSkills skills, ILogger log, Random random)
    {
        Executor = runner;
        Skills = skills;
        Log = log;
        Random = random;
        runner.Completed += _outcomes.Add;
    }

    /// <summary>Итоги действий с прошлого раза — мозг раздаёт их хозяевам. Очередь очищается.</summary>
    internal IReadOnlyList<ActionOutcome> TakeOutcomes()
    {
        if (_outcomes.Count == 0)
            return [];

        var taken = _outcomes.ToArray();
        _outcomes.Clear();
        return taken;
    }

    /// <summary>Исполнитель: проверка по снимку и сброс — у мозга, отправка — через <see cref="Send"/> (с хозяином).</summary>
    internal ActionRunner Executor { get; }

    /// <summary>Что ждёт подтверждения и чем занято тело — только посмотреть; отправлять через <see cref="Send"/>.</summary>
    public IPendingActions Runner => Executor;

    /// <summary>Чьё поведение сейчас ходит или получает итог — хозяин отправляемых действий. Ставит мозг.</summary>
    internal IActionOwner? Owner { get; set; }

    private IActionOwner Me => Owner ?? throw new InvalidOperationException("Действие отправлено вне хода поведения — у него не будет хозяина");

    /// <summary>Свои ждущие действия (этого поведения).</summary>
    public IReadOnlyList<GameAction> Mine => Executor.PendingOf(Me);

    public ClassSkills Skills { get; }
    public ILogger Log { get; }
    public Random Random { get; }

    private readonly Travel.Land? _land;

    /// <summary>Местность нового пути (глубина, суша, этаж — без хода) карты перса; null — файлов игры нет.</summary>
    public Travel.Land? Land { get => LandNow is { } now ? now() : _land; init => _land = value; }

    /// <summary>Местность карты, на которой перс сейчас (переход в подземелье и обратно); null — одна, <see cref="Land"/>.</summary>
    public Func<Travel.Land?>? LandNow { get; init; }

    /// <summary>Блокнот ресурсов: что пропало у нас на глазах и когда — обход ждёт у точки появления; null — не знаем (не ждём).</summary>
    public Resources.IGoneResources? GoneResources { get; init; }

    /// <summary>
    /// Мастера телепортации рядом с персом — видимые и по файлу клиента (снимок дальних не видит); null — без телепортов, пешком
    /// (<see cref="TeleportRide"/>).
    /// </summary>
    public Func<WorldState, IReadOnlyList<Travel.TeleportMaster>>? Masters { get; init; }

    /// <summary>
    /// Куда с этого места основного мира перенесёт «в город» (<see cref="GameFiles.TownAreas"/>; null — не знаем); null целиком — на сервере
    /// не проверено: переносов в дальнем пути нет (<see cref="PortalJump"/>).
    /// </summary>
    public Func<Position, Position?>? TownPoint { get; init; }

    /// <summary>Куда мозг отдаёт события статистики (<see cref="StatsWatcher"/>); null — не ведём. Поведениям не нужна.</summary>
    internal IStatsSink? Stats { get; init; }

    /// <summary>Отметка «слив опыта идёт» — переживает перезапуск бота; null — не храним (слив только по порогу).</summary>
    internal IExpDrainMark? DrainMark { get; init; }

    /// <summary>Куда отдать сообщение игроку «бот стоит, нужна ваша помощь» (Telegram); null — только в лог.</summary>
    internal Action<string>? Alert { get; init; }

    /// <summary>Убил ли игрок персонажа, умершего в это время (по чату); null — не знаем.</summary>
    internal Func<DateTime, bool>? KilledByPlayer { get; init; }

    /// <summary>Копия настроек для мозга (окно правит свою, сюда попадает новая копия между шагами).</summary>
    public BotSettings Settings { get; internal set; } = new();

    /// <summary>Идёт ли бой или лут и с кем — пишут бой и лут, остальные читают (см. <see cref="FightState"/>).</summary>
    public FightState Fight { get; } = new();

    /// <summary>Идти или лететь к цели по «Использовать полёт» — одно решение на всех (<see cref="FlightChoice"/>).</summary>
    public FlightChoice Flight { get; } = new();

    /// <summary>Телепорт по дороге к дальней цели — решает автопуть (<see cref="DriveWalk.To"/>), одно решение на всех (<see cref="WayTeleport"/>).</summary>
    public WayTeleport Teleport { get; init; } = new();

    /// <summary>Переход между картами — решает автопуть (<see cref="DriveWalk.To"/>): к двери на другую карту (<see cref="Brain.MapWay"/>).</summary>
    public MapWay MapWay { get; init; } = MapWay.None;

    /// <summary>Пет: призвать, воскресить, отозвать — одно решение на всех (<see cref="PetKeeper"/>).</summary>
    public PetKeeper Pet { get; } = new();

    /// <summary>Отказ водителя: тот же поход сразу не повторять (<see cref="DriveRefusals"/>).</summary>
    public DriveRefusals Refusals { get; } = new();

    /// <summary>
    /// Пет нужен заранее (у ресурса агрессивные мобы): до этого времени пет зовётся и без боя, не отзывается и не меняется на
    /// «здешнего». Продлевает сбор, пока работает с таким ресурсом.
    /// </summary>
    public DateTime PetAheadUntil { get; internal set; } = DateTime.MinValue;

    /// <summary>Пет нужен заранее — см. <see cref="PetAheadUntil"/>.</summary>
    public bool PetAhead => Now < PetAheadUntil;

    /// <summary>Когда последний раз выкопали ресурс (копка подтвердилась). Пишет копание; возврат в центр после копки не ждёт.</summary>
    public DateTime? GatheredAt { get; internal set; }

    /// <summary>Когда последний раз убрали вещь в банк (подтвердилось). Пишет банк; лут после этого снова берёт предметы.</summary>
    public DateTime? StashedAt { get; internal set; }

    /// <summary>Справочник вещей (лучше ли надетого, ценная ли, снята ли ботом) — для продажи; null — не читаем: не продаём.</summary>
    public Func<GearCatalog?>? Catalog { get; init; }

    /// <summary>Что какому классу «своё» (профиль сервера): по нему — какое украшение надевать.</summary>
    public RewardGearData RewardGear { get; init; } = new();

    /// <summary>
    /// Сколько свободных ячеек сумки ждут задания под награду (0 — не ждут): меньше — банк и продажа освобождают место, не дожидаясь
    /// порога «сумка почти полна». Пишут задания перед сдачей.
    /// </summary>
    public int RoomWanted { get; internal set; }

    /// <summary>
    /// Что не продавать и не убирать в банк, хоть и в списках (<paramref name="listed"/>): нужно заданиям (<see cref="QuestGuide.Kept"/>).
    /// </summary>
    public IReadOnlyCollection<uint> Keep(Func<InventoryItem, bool> listed) => Reserve(listed).Keys.ToHashSet();

    /// <summary>То же с числом: сколько каждого предмета нужно заданиям в сумке (<see cref="QuestGuide.Needed"/>).</summary>
    public IReadOnlyDictionary<uint, int> Reserve(Func<InventoryItem, bool> listed)
        => NeededOf is { } needed && World.Inventory.Where(listed).Select(i => i.Tid).ToHashSet() is { Count: > 0 } tids ? needed(World, tids) : new Dictionary<uint, int>();
    internal Func<WorldState, IReadOnlyCollection<uint>, IReadOnlyDictionary<uint, int>>? NeededOf { get; init; }

    /// <summary>Из <paramref name="listed"/> в сумке — то, чего больше, чем нужно заданиям: это можно выпить или скормить.</summary>
    public IReadOnlyList<InventoryItem> Spare(Func<InventoryItem, bool> listed)
    {
        var reserve = Reserve(listed);
        return World.Inventory.Where(i => listed(i) && (!reserve.TryGetValue(i.Tid, out var need) || World.Inventory.Where(x => x.Tid == i.Tid).Sum(x => x.Count) > need)).ToList();
    }

    /// <summary>
    /// Нужные заданию банки, которые выпили, потому что других не было: заново их не покупаем, пока других банок HP снова нет, — иначе
    /// бот пил бы и покупал по кругу.
    /// </summary>
    public HashSet<uint> DrankKept { get; } = [];

    /// <summary>Что нужно для уровня скилла (номер, уровень с 1) — из клиента (<see cref="SkillNeedReader"/>); null — не знаем: учим попыткой.</summary>
    public Func<int, int, SkillNeed?>? SkillNeed { get; init; }

    /// <summary>Все скиллы класса (класс перса → скиллы) — из описаний скиллов клиента; null или пусто — не знаем: скиллы не учим.</summary>
    public Func<int, IReadOnlyList<Develop.TeachSkill>>? SkillsOfClass { get; init; }

    /// <summary>Учителя скиллов на всех картах (<see cref="SkillTeacher"/>); null или пусто — не знаем: к учителю не идём.</summary>
    public Func<WorldState, IReadOnlyList<SkillTeacher>>? Teachers { get; init; }

    /// <summary>Торговцы карты по файлу клиента (поход за банками, когда рядом нет); null — не знаем: ходим только к видимым.</summary>
    public Func<WorldState, IReadOnlyList<Vendor>>? Vendors { get; init; }

    /// <summary>
    /// Своё дело вне заданий, ради которого перс уходит от группы («занят: иду за банками»); null — нет. Пишет поведение дела, задания
    /// кладут его в свои факты: группа ждёт перса, как выпавшего (новый шаг не начинает).
    /// </summary>
    public string? Errand { get; internal set; }

    /// <summary>Пора к учителю скиллов, а перс в группе: пишет развитие, задания кладут в свои факты — группа пойдёт вся вместе. null — не пора.</summary>
    public Team.LearnNeed? Learn { get; internal set; }

    /// <summary>Идёт общий шаг группы (задания): своё дело (<see cref="Errand"/>) — только когда его нет, между шагами. Шаг врозь (<see cref="Team.TeamStep.Apart"/>) — не в счёт.</summary>
    public bool InTeamStep { get; internal set; }

    public WorldState World
    {
        get => _world;
        internal set
        {
            if (_world is not null && value.Host.Position.DistanceTo(_world.Host.Position) > StillMove)
                _movedAt = value.Time;
            _world = value;
        }
    }

    private WorldState _world = null!;

    // «Привет» раньше этого после прошлого сервер не принимает: по логам 20–23.12 раньше 2 с — ни одного окна из 48
    private static readonly TimeSpan HelloGap = TimeSpan.FromSeconds(2.2);
    // Сразу после остановки «привет» ещё в очереди за последним шагом, и команда «встал» его вытесняет (терялся каждый пятый)
    private static readonly TimeSpan HelloStand = TimeSpan.FromSeconds(0.5);
    // Сдвинулся меньше — стоит, м
    private const float StillMove = 0.05f;
    private DateTime _movedAt;
    private DateTime _helloAt;

    /// <summary>
    /// «Привет» NPC сервер сейчас пропустит (перс только что встал или прошлый «привет» был только что) — подождать, держа ход: иначе
    /// окно не откроется, и на повтор уйдёт ещё 4 с. Окно умений здоровается с NPC само — тоже считается.
    /// </summary>
    public bool HelloTooEarly => Now - _helloAt < HelloGap || Now - _movedAt < HelloStand;

    /// <summary>Разговор с NPC начат («привет» только что) или его окно открыто: уйти — здороваться заново.</summary>
    public bool Talking => World.NpcDialogOpen == true || Teleport.Talking || Now - _helloAt < HelloGap;

    /// <summary>Сколько перс уже стоит на месте.</summary>
    public TimeSpan Standing => Now - _movedAt;

    /// <summary>
    /// Кто сейчас напал на перса или пета — ближайший (<see cref="TargetSelector.Aggressor"/>), кроме отставших с застрявшей целью
    /// (<see cref="FightState.Shaken"/>). Одно «напали» на все поведения: отставший не должен ни держать ход у боя, ни стопорить копание,
    /// пета и медитацию.
    /// </summary>
    public NpcInfo? Aggressor => TargetSelector.Aggressor(World, Fight.Shaken);

    /// <summary>Как стоять на сохранённой точке: как стоял перс, когда её запоминали.</summary>
    public static TripEnd SpotEnd(FarmPoint p) => p.Flying ? TripEnd.Air : p.InWater ? TripEnd.Water : TripEnd.Ground;

    public DateTime Now => World.Time;

    /// <summary>Очки характеристик уже отправлены, а исход неизвестен, — снова не шлём ни сами, ни по кнопке.</summary>
    public StatHold StatHold { get; init; } = new();

    /// <summary>Перс и вода: плывёт или стоит в воде (по файлам клиента — и мелкой, которую память не показывает). Ставит мозг перед ходом.</summary>
    public WaterHere Water { get; internal set; } = WaterHere.Dry;

    /// <summary>Перс в воде, и сервер умеет ход в точку с высотой — ходить «плыть в» (<see cref="MoveAction.Swim"/>), иначе глубина не меняется.</summary>
    public bool Swimming => World.Host.InWater == true && Runner.Capabilities.Has(Capability.FlyTo);

    /// <summary>
    /// Кто посреди дела из нескольких шагов (<see cref="IMultiStepBehavior"/>: банк открыт, вещи переносятся) — что делает;
    /// null — никто. Поведения, которые начинают по своему желанию (слив опыта), ждут, пока дело не кончится. Ставит мозг перед ходом.
    /// </summary>
    public string? InMiddle { get; internal set; }

    /// <summary>Чужое окно NPC (открыл игрок) — столько ждём, потом говорим о нём и откладываем то, чему оно мешает.</summary>
    public static readonly TimeSpan StrangeWindowWait = TimeSpan.FromSeconds(30);
    private DateTime? _strangeSince;

    /// <summary>Сколько подряд открыто окно NPC, которое открыли не мы (не разговор поведения и не мастер по дороге).</summary>
    public TimeSpan StrangeWindow => _strangeSince is { } since ? Now - since : TimeSpan.Zero;

    // Окно NPC открыл наш «привет» (ещё не закрылось; не открылось за StrangeWindowWait — уже не наше) и видели ли его открытым
    private bool _ownWindow, _ownSeen;
    // Наше окно никто не ведёт (открылось, когда поход уже бросили) — столько ждём и закрываем
    private static readonly TimeSpan LeftWindowWait = TimeSpan.FromSeconds(2);

    /// <summary>«Стоп»: окно NPC, которое открыл бот, закрыть — после «Старт» оно было бы чужим. Окно игрока не трогаем.</summary>
    internal void CloseOwnWindow()
    {
        if (_ownWindow && _ownSeen)
            Executor.Control.Calls.NpcDialogClose();
        _ownWindow = false;
    }

    /// <summary>Каждый снимок, до хода поведений (мозг), когда <see cref="InMiddle"/> уже известно.</summary>
    internal void WatchWindow()
    {
        var open = World.NpcDialogOpen == true;
        // Игрок, чтобы заговорить, берёт NPC в цель (второй клик — по цели), а мы здороваемся без цели: открылось при NPC в цели — окно
        // игрока, даже если мы только что здоровались с тем же NPC
        _ownWindow &= open ? _ownSeen || World.Target is not { Kind: NpcKind.Npc } : !_ownSeen && Now - _helloAt < StrangeWindowWait;
        _ownSeen = _ownWindow && open;
        _strangeSince = World.NpcDialogOpen != true || InMiddle is not null || Teleport.Riding(this) ? null : _strangeSince ?? Now;
        if (_ownSeen && StrangeWindow >= LeftWindowWait)
        {
            Log.Info("Окно NPC открылось, а разговор уже не нужен — закрываю");
            CloseOwnWindow();
        }
        if (StrangeWindow >= StrangeWindowWait)
            Say("strange-window", "Открыто окно NPC, открыл его не я, — закройте его в игре: пока оно открыто, ремонт, банк, продажа, покупки и камни ждут", LogLevel.Warning, 600);
    }

    /// <summary>Поведение просит остановить бота (маршрут пуст, нет кирки…); мозг остановит после этого шага.</summary>
    public string? StopReason { get; internal set; }

    /// <summary>Остановить бота с причиной в логе. true — ход занят (дальше в этом шаге ничего не делаем).</summary>
    public bool RequestStop(string reason)
    {
        StopReason ??= reason;
        return true;
    }

    /// <summary>
    /// Отправить действие. true — отправлено или такое уже ждёт подтверждения (ход занят ожиданием).
    /// Тело занято другим действием — false: ход не занят, пусть решают другие поведения.
    /// </summary>
    public bool Submit(GameAction action) => Send(action) is SubmitStatus.Sent or SubmitStatus.AlreadyPending;

    /// <summary>
    /// Отправить и узнать, что вышло: Sent — ушло сейчас (можно писать в лог «лечу», сдвигать таймеры). Хозяин — поведение,
    /// которое сейчас ходит: итог придёт ему в <see cref="IBehavior.OnOutcome"/>.
    /// </summary>
    public SubmitStatus Send(GameAction action)
    {
        var sent = Said(action, Executor.Submit(Me, action, World));
        if (sent == SubmitStatus.Sent && action is NpcHelloAction or TalkToAction or OpenSkillDialogAction)
            (_helloAt, _ownWindow, _ownSeen) = (Now, true, false);
        return sent;
    }

    /// <summary>Отправить вместо своего такого же ждущего (новая точка, пока бежим к старой); чужое — уступит, только если это важнее.</summary>
    public SubmitStatus Replace(GameAction action) => Said(action, Executor.Replace(Me, action, World));

    /// <summary>Больше не ждать своего действия: стало не нужно (моб отстал, пока поднимались).</summary>
    public void Forget(GameAction action) => Executor.Forget(action);

    /// <summary>
    /// Отправить и не ждать подтверждения: ушло — сразу забыто, как прошлое такое же у кликера (<see cref="Clicker.ClickerRuns.SendOver"/>).
    /// Тело и слот свободны уже на следующем ходу; итога не будет — не приняла игра, никто не узнает.
    /// </summary>
    public SubmitStatus SendUnconfirmed(GameAction action)
    {
        var sent = Send(action);
        if (sent == SubmitStatus.Sent)
            Forget(action);
        return sent;
    }

    private SubmitStatus Said(GameAction action, SubmitResult result)
    {
        if (result.Status == SubmitStatus.Busy)
            Log.Debug($"{action.Name}: занято — {result.Busy}");
        return result.Status;
    }

    /// <summary>
    /// Сообщение в лог не чаще раза в <paramref name="seconds"/> с для одного ключа —
    /// «нет банок» не должно заливать лог 4 раза в секунду.
    /// </summary>
    public void Say(string key, string message, LogLevel level = LogLevel.Info, double seconds = 30)
    {
        if (_lastSaid.TryGetValue(key, out var last) && Now - last < TimeSpan.FromSeconds(seconds))
            return;

        _lastSaid[key] = Now;
        Log.Log(level, message);
    }

    /// <summary>
    /// Бот стоит и сам дальше не пойдёт, нужен игрок: предупреждение в лог — каждый раз, в Telegram (<see cref="Alert"/>) — не чаще
    /// раза в <paramref name="seconds"/> с для одного ключа.
    /// </summary>
    public void Alarm(string key, string message, double seconds = 1800)
    {
        Log.Warning(message);
        if (Alert is null || _lastSaid.TryGetValue("alarm:" + key, out var last) && Now - last < TimeSpan.FromSeconds(seconds))
            return;

        _lastSaid["alarm:" + key] = Now;
        Alert(message);
    }

    /// <summary>
    /// Хватает ли персу ярости и маны на скилл (<see cref="WorldState.SkillShortage(int)"/>). Не хватает — строка в лог (не чаще
    /// раза в 30 с на скилл) и false: скилл не жать. Скилла нет или стоимость не знаем — true, решит игра.
    /// </summary>
    public bool Affords(int skill)
    {
        if (World.SkillShortage(skill) is not { } lack)
            return true;
        Say($"skill-lack-{skill}", $"Скилл «{World.Skill(skill)?.Name ?? skill.ToString()}» пропускаю: {lack}");
        return false;
    }
}

/// <summary>Одно поведение мозга (банки, пет, бой). Маленький класс с одной задачей. Хозяин своих действий.</summary>
public interface IBehavior : IActionOwner
{
    /// <summary>Сделать шаг. true — ход занят (отправлено действие или идёт важное ожидание), дальше по приоритету не идём.</summary>
    bool Tick(BrainContext context);

    /// <summary>
    /// Итог своего действия: подтверждено, отказ, не дождались, не отправлено или отменено (вытеснило более важное чужое).
    /// Приходит между ходами, не посреди <see cref="Tick"/>.
    /// </summary>
    void OnOutcome(BrainContext context, ActionOutcome outcome);

    /// <summary>Забыть состояние (стоп/старт).</summary>
    void Reset();

    /// <summary>Что делает сейчас — для окна. null — ничего.</summary>
    string? Status { get; }
}

/// <summary>
/// Поведение, которое знает, что делать после смерти персонажа (слив опыта: встать в городе). Мёртвым мозг ходит только
/// такими; ни одно не заняло ход — бот останавливается («персонаж погиб»), как без них.
/// </summary>
public interface IDeathBehavior : IBehavior
{
    /// <summary>Шаг, пока персонаж мёртв. true — смерть «своя», бот не останавливаем.</summary>
    bool TickDead(BrainContext context);
}

/// <summary>
/// Поведение, у которого бывает дело из нескольких шагов с паузами между ними (банк: открыть → переложить → закрыть). Между
/// шагами тело свободно, но оборвать дело на середине нельзя — см. <see cref="BrainContext.InMiddle"/>.
/// </summary>
public interface IMultiStepBehavior
{
    /// <summary>Что за дело идёт («убираю в банк»); null — ничего не начато.</summary>
    string? InMiddle { get; }
}

/// <summary>Поведение, которому надо знать и мёртвый снимок (пока перс мёртв, его Tick не зовут): табло заданий — «погиб».</summary>
public interface IDeadWatchingBehavior
{
    void ObserveDead(BrainContext context);
}

/// <summary>Поведение, которое смотрит каждый снимок после хода — и когда ход занял кто-то до него (лог нападений у боя).</summary>
public interface IWatchingBehavior
{
    /// <param name="acted">Кто занял ход; null — никто.</param>
    void Observe(BrainContext context, IBehavior? acted);
}
