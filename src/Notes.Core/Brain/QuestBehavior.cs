using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Team;
using Notes.Core.Brain.Quests;
using Notes.Core.GameFiles;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.Travel;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Что нужно заданиям, кроме снимка: где водятся мобы и стоят NPC, что сделать у NPC после сдачи.</summary>
/// <param name="Points">Опорные точки по tid (configs\coord_data.txt).</param>
/// <param name="Scripts">Номер задания → скрипт: шаги сверх обычного (профиль сервера); null — нет.</param>
public sealed record QuestGuide(GuidePoints Points, IReadOnlyDictionary<int, QuestScript>? Scripts = null)
{
    /// <summary>Карточка задания по номеру (<see cref="QuestCard"/>); null — не умеем читать: план без мест, зон и ожидания.</summary>
    public Func<int, QuestCard?>? Card { get; init; }

    /// <summary>Какие ресурсы дают предметы заданий (читается при первом вопросе); null — не знаем: «собрать» встанет с причиной.</summary>
    public Func<MineSources>? Mines { get; init; }

    /// <summary>
    /// Мастера телепортации рядом с персом — видимые и по файлу клиента (снимок дальних не видит); null — без телепортов, пешком.
    /// </summary>
    public Func<WorldState, IReadOnlyList<TeleportMaster>>? Masters { get; init; }

    /// <summary>Оружие, броня, украшение, знак или камень по tid — для выбора награды; null — не читаем: первая награда.</summary>
    public Func<uint, GearInfo?>? Gear { get; init; }

    /// <summary>Что какому классу брать в награду (профиль сервера).</summary>
    public RewardGearData RewardGear { get; init; } = new();

    /// <summary>Связь с окном на этот запуск: просьба положить задание в «не брать».</summary>
    public QuestOrders Orders { get; init; } = new();

    /// <summary>Подсказки к особым заданиям этого сервера (quest-hints.jsonc): точная точка цели, точки подхода, «только с полётом».</summary>
    public IReadOnlyList<QuestHint> Hints { get; init; } = [];

    /// <summary>
    /// Своя очередь персонажа по нику (<see cref="QuestQueues.OfCharacter"/>): бот-одиночка делает только её (пустая — сразу встать). По нику:
    /// в клиент под работающим ботом вошёл другой персонаж — строки прежнего не трогаем. null — очереди нет.
    /// </summary>
    public Func<string, QuestQueue>? Queue { get; init; }

    /// <summary>Очередь группы по её ключу (<see cref="QuestQueues.OfGroup"/>): в группе действует она, а не своя. null — у группы очереди нет.</summary>
    public Func<string, QuestQueue>? GroupQueue { get; init; }

    /// <summary>Цепочки заданий (полная таблица игры; ещё читаются — null); null — на этом сервере их нет: строка очереди — само задание.</summary>
    public Func<QuestChains?>? Chains { get; init; }

    /// <summary>
    /// Подготовленные квесты сервера: перед взятием — вариант по уровню и предметы в сумке
    /// (<see cref="Quests.PreparedQuests"/>). Пусто — нет такой проверки.
    /// </summary>
    public IReadOnlyList<Quests.PreparedQuest> Prepared { get; init; } = [];

    /// <summary>
    /// Что не продавать, не убирать в банк и не надевать: предметы взятых заданий очереди (своей или группы <paramref name="group"/>) и камни
    /// подготовленных квестов, которые в ней стоят или взяты. Решаем только про <paramref name="listed"/> — что стоит в списках и лежит в сумке: в режимах без
    /// заданий журнала в снимке нет, и ради них он читается отдельно (<see cref="Journal"/>). Прочитать не вышло — бережём.
    /// </summary>
    public IReadOnlyCollection<uint> Kept(WorldState w, string group, IReadOnlyCollection<uint> listed) => Needed(w, group, listed).Keys.ToHashSet();

    /// <summary>То же, что <see cref="Kept"/>, с числом: сколько каждого держать в сумке (сумма по заданиям; камни подготовленных — все).</summary>
    public IReadOnlyDictionary<uint, int> Needed(WorldState w, string group, IReadOnlyCollection<uint> listed)
    {
        // Чья очередь, не знаем — бережём всё
        if (Queue is not null && w.Host.Name.Length == 0)
            return listed.Distinct().ToDictionary(tid => tid, _ => int.MaxValue);
        var needed = new Dictionary<uint, int>();
        var asked = Prepared.Where(q => q.Stones.Any(listed.Contains)).ToList();
        var states = new[] { Queue?.Invoke(w.Host.Name), group.Length > 0 ? GroupQueue?.Invoke(group) : null }.OfType<QuestQueue>().Distinct().Select(q => q.State).Where(s => s.Rows.Count > 0).ToList();
        if (listed.Count == 0 || asked.Count == 0 && states.Count == 0)
            return needed;
        var ids = states.SelectMany(s => s.Rows).Select(r => r.Id).ToHashSet();
        var journal = w.Quests;
        foreach (var item in states.Count == 0 ? [] : NeededBy(states, journal ??= Journal?.Invoke(), w, listed))
            needed[item.Tid] = (needed.TryGetValue(item.Tid, out var more) ? more : 0) + item.Need;
        // В сумке заданий часть уже лежит
        foreach (var tid in needed.Keys.ToList())
            needed[tid] = Math.Max(0, needed[tid] - w.QuestItemCount(tid));
        foreach (var stone in asked.Where(q => q.Ids.Any(ids.Contains) || (journal ??= Journal?.Invoke()) is null || Quests.PreparedQuests.Taken(q, journal).Count > 0)
                     .SelectMany(q => q.Stones))
            needed[stone] = int.MaxValue;
        return needed;
    }

    // Из listed — предметы целей взятых заданий очереди и то, без чего не взять задание строки, а у цепочки — и её несделанные звенья.
    // Чьё взятое (звено какой строки), не узнать — бережём
    private IEnumerable<QuestTarget> NeededBy(IReadOnlyList<QuestQueueState> states, IReadOnlyList<QuestInfo>? journal, WorldState w, IReadOnlyCollection<uint> listed)
    {
        var rows = states.SelectMany(s => s.Rows).ToList();
        var done = w.QuestsDone?.Where(d => !d.Failed).Select(d => d.Id).ToHashSet() ?? [];
        var have = done.Concat(journal?.Select(q => q.Id) ?? []).ToHashSet();
        var chains = Chains?.Invoke();
        var links = chains is null ? null : states.SelectMany(s => s.Rows.Where(r => r.Chain)
            .SelectMany(r => chains.Path(r.Id, w.Host.Class, QuestChoices.Chosen(s.Picks, w.Host.Name, have)).Links)).ToHashSet();
        foreach (var quest in journal?.Where(q => q.Goal == QuestGoals.Collect && q.Items.Any(i => listed.Contains(i.Tid))) ?? [])
        {
            var root = quest;
            for (var depth = 0; depth < 8 && root.ParentId != 0 && journal!.FirstOrDefault(q => q.Id == root.ParentId) is { } parent; depth++)
                root = parent;
            if (rows.Any(r => r.Id == root.Id || r.Id == quest.Id || r.Chain && links?.Contains(root.Id) != false))
                foreach (var item in quest.Items)
                    yield return item;
        }
        foreach (var id in rows.Select(r => r.Id).Concat(links?.Where(l => !done.Contains(l)) ?? []).Distinct().Where(id => journal?.Any(q => q.Id == id) != true))
        {
            if (!_toTake.TryGetValue(id, out var needs) && Card?.Invoke(id) is { } card)
                _toTake[id] = needs = card.NeedItems ?? [];
            foreach (var item in needs ?? [])
                yield return item;
        }
    }

    // Что нужно, чтобы взять задание (номер → предметы): записи заданий не меняются
    private readonly Dictionary<int, IReadOnlyList<QuestTarget>> _toTake = [];

    /// <summary>Прочитать журнал заданий сейчас, мимо снимка; null — не вышло или читать нечем.</summary>
    public Func<IReadOnlyList<QuestInfo>?>? Journal { get; init; }

    /// <summary>Название предмета по tid — «не хватает: …»; null — не знаем, пишем номер.</summary>
    public Func<uint, string?>? ItemName { get; init; }

    /// <summary>NPC карты с услугой изготовления (номер услуги → места) — алхимики для камней; null — не знаем.</summary>
    public Func<WorldState, int, IReadOnlyList<ServiceNpc>>? Makers { get; init; }

    /// <summary>Изготовление у NPC проверено на сервере (номер услуги есть в профиле): без него камни только покупаются.</summary>
    public bool CanMake { get; init; }
}

/// <summary>
/// «Выполнение квестов»: делает задания по плану (<see cref="QuestPlanner"/>): из принятых и тех, что можно взять, — ближайший шаг
/// (взять, выполнить, сдать), у одного NPC — пачкой, задание с лимитом — подряд. Ходит водителем (<see cref="DriveAction"/>). Убить — сам не бьёт: видит
/// моба цели — далеко — подходит на дальность скилла (моб идёт — водитель берёт новое место сам), рядом — выбирает целью и просит бой
/// (<see cref="FightState.Orders"/>), а бьёт бой из «Общего» (<see cref="CombatBehavior"/>: скилл, связка, меч, пет — что настроено;
/// напавшие — раньше); нет рядом — идёт к местам, где они водятся. Цель выполнена или задание «поговорить» — идёт к NPC почти
/// вплотную (<see cref="Reach.NpcApproach"/>), «стоять» и «привет» одним ходом, сдаёт и закрывает окно. Следующее задание игра выдаёт
/// сама; берёт задания из «Доступных», которых нет в списке «не брать» (<see cref="Settings.QuestSettings"/>), у NPC, который их
/// даёт (не знаем, где он, — пропускаем, пока есть другое дело); «Доступные» — как у окна игры: задания по уровню и проверка игры
/// «можно взять». Брать нечего — встаёт: задания закончились. Задание «выполняется при взятии» (в журнал не попадает) — засчитывает, когда игра перестала его давать.
/// «Выполнить одно из подзаданий» — берёт подзадание, которое разрешает игра. Убить ради предмета — бьёт, пока предметов в сумке
/// заданий не хватает. У задания со скриптом (<see cref="QuestScript"/>) после
/// сдачи в том же разговоре выполняет шаги «after» (<see cref="QuestStep"/>: выучить скилл, вывести питомца…), потом закрывает окно.
/// Награду на выбор берёт по классу перса (<see cref="QuestRewards"/>).
/// «Собрать»: предметы с мобов — бьёт, из ресурсов — копает ресурс, который их даёт (рядом нет — идёт к местам ресурса; в зоне агра
/// сильного моба не копает — <see cref="DangerZones.Strong"/>). «Дойти до
/// места» — идёт в зону задания и ждёт там, пока игра засчитает: окно с одним вариантом — отвечает на месте, журнал сменился —
/// засчитано; ничего за 30 с — откладывает, делает другие (сдаётся NPC — сдаёт, не примет — вернётся). «Подождать» — ждёт, пока
/// выйдет время, делая другие задания. Прочие цели не умеет — делает остальное, а когда больше нечего — встаёт с причиной. Задание, которое придёт само (сервер выдаёт его после сдачи
/// прошлого, «выдаётся само»), у NPC не берёт и его цель не делает, пока его нет в журнале; выдаётся при входе в зону — идёт в зону
/// и ждёт (окно, которое откроет игра, — у <see cref="GameDialogBehavior"/>).
/// </summary>
public sealed partial class QuestBehavior : IBehavior, IWatchingBehavior, IDeadWatchingBehavior, IMultiStepBehavior, IQuestReport
{
    // Под NPC (над ним) ближе этого по земле — пешком высоту не набрать, м
    private const float NpcStop = 2.5f;
    // До мест, где водятся мобы цели, — с таким допуском, м
    private const float SpotTolerance = 2f;
    // Стоим под NPC (над ним), а он дальше дальности разговора по высоте — столько ждём (лестница, падение), потом встаём с причиной
    private static readonly TimeSpan HighNpcWait = TimeSpan.FromSeconds(10);
    // Поход к NPC выше или ниже (нырок, спуск) — ждать не дольше (застрял, а водитель не заметил)
    private static readonly TimeSpan NpcDriveWait = TimeSpan.FromSeconds(60);
    // С какого расстояния бьём скиллом; дальше — подходим до CastRange - 3
    private const float CastRange = 18f;
    // Моба цели ищем в этом радиусе; дальше — идём к местам, где они водятся
    private const float SeeRange = 60f;
    // Дальность выбора в таргет: моба цели берём в цель отсюда, ещё до подхода на удар (CastRange) — это разные вещи
    private const float TargetRange = 60f;
    // Группа: моба цели берём не дальше этого от ведущего охоты (владельца шага) — с дальностью удара (CastRange) все остаются в
    // радиусе зачёта пати (~100 м). Оба числа — от опыта в игре (план 66, часть 0): менять здесь
    private const float LeadRange = 60f;
    // Ведущий без цели не уходит искать дальше, пока свой в бою, — не дольше
    private static readonly TimeSpan LeadWait = TimeSpan.FromSeconds(30);
    // Дошли до места, где водятся, — точка «осмотрена», дальше к следующей
    private const float VisitedRadius = 8f;
    // После «привет» окно NPC открывает ответ сервера
    private static readonly TimeSpan DialogWait = TimeSpan.FromSeconds(1);
    // После «взять/сдать» список заданий обновляется ответом сервера
    private static readonly TimeSpan DealWait = TimeSpan.FromSeconds(4);
    // Одного моба бьём не дольше: застрял за камнем, не достать
    private static readonly TimeSpan MobLimit = TimeSpan.FromSeconds(40);
    // Перед шагами после сдачи: награда (учебники, яйцо) доходит до сумки
    private static readonly TimeSpan RewardWait = TimeSpan.FromSeconds(1.5);
    private const int DealTries = 3;
    // План пересчитывается не чаще (и сразу — когда меняется журнал или шаг сделан)
    private static readonly TimeSpan Replan = TimeSpan.FromSeconds(1);

    private enum Stage { Idle, Hello, Deal, After }

    private readonly QuestGuide _guide;
    private readonly HashSet<uint> _skip = [];
    private readonly List<Position> _visited = [];
    // Ждём у единственного места цели, где пусто: задание, с какого времени, прошлый ход ожидания
    private (int Quest, DateTime Since, DateTime Last)? _empty;
    // Моб цели виден, к нему отказ, мест нет — ждём паузы отказов с Since (Last — последний такой ход); дольше RefusedWait — откладываем
    // задание; перерыв дольше RefusedGap (одна попытка с отказом бывает и дольше 20 с: водитель шёл участками) — счёт заново
    private (int Quest, DateTime Since, DateTime Last)? _refusedWait;
    private static readonly TimeSpan RefusedWait = TimeSpan.FromSeconds(60), RefusedGap = TimeSpan.FromSeconds(60);
    // Задания, про которые «не пройти — откладываю» уже сказано предупреждением: одиночное берётся снова, дальше — Info
    private readonly HashSet<int> _refusedTold = [];
    private static readonly TimeSpan SpotWait = TimeSpan.FromSeconds(60);
    // Ожидание прервалось дольше этого (бой, копали) — ждём заново
    private static readonly TimeSpan EmptyGap = TimeSpan.FromSeconds(3);
    // Места, куда водитель не довёл (вне сетки, застрял): в этот запуск туда больше не идём
    private readonly HashSet<Position> _unreachable = [];
    // Задания, у которых все места цели недостижимы: делаем другие, нечего больше — встаём с причиной
    private readonly Dictionary<int, Hold> _blocked = [];

    // Почему задание отложено или не берётся: название, причина (как в логе) и когда вернёмся (null — не вернёмся)
    private sealed record Hold(string Name, string Why, DateTime? Until);

    private Stage _stage;
    private DateTime _stageAt;
    // «Привет» без окна подряд (Dialog: Hello)
    private int _hellos;
    private int _dealTask;
    private bool _dealAccept;
    private int _tries;
    // Просьба взять то, что выполняется при взятии: сколько было денег и вещей награды — по ним видно, что взятие прошло
    private (int? Money, int Rewards) _dealBefore;
    // Просили повторяемое, которое отдаёт монеты или вещи и засчитывается само (AskOnce), — второй раз не просим
    private bool _dealOnce;
    // Беру повторяемое за плату: просьба записана до отправки; в журнале не появилось — не взято, запись снимаем
    private bool _dealPaid;
    // Не дали (NPC не дал, в зоне не выдали, не дойти до зоны) — больше не просить в этот запуск (из очереди — повтор застрявшей строки)
    private readonly Dictionary<int, Hold> _refused = [];
    // Задания, которые можно взять (проверка игры): до сделки или смены журнала
    private List<QuestInfo>? _offers;
    // «Выполнить одно из подзаданий»: какое подзадание берём (проверка игры — один раз)
    private readonly Dictionary<int, QuestInfo> _options = [];
    private QuestPlan? _plan;
    private DateTime _plannedAt;
    private string? _planMap;
    private string? _journal;
    private string? _progress;
    // Какой шаг делаем: держимся его, пока он в плане, — не метаться между равными
    private (QuestStepKind Kind, int Quest)? _current;
    // «Дойти до места» со сдачей NPC: где уже побывали (журнал этого не покажет; не засчитано — NPC не примет, тогда забываем)
    private readonly HashSet<int> _reached = [];
    // Ресурсы, к которым не дойти (водитель не довёл, к виденному не вернуться)
    private readonly HashSet<uint> _badMines = [];
    // Копание не началось (напарник копает тот же, игра не приняла): сколько раз подряд у ресурса; снова — не раньше At (DigRetry);
    // DigTries раз подряд — ресурс не берём до срока (DigBan), идём к другим, потом снова (второй круг). Задание, где копаем, и с какого
    // времени не выкапывается (с первой неудачи; выкопали — с нуля; последней неудачи нет дольше DigLimit — ушли к другим, тоже с нуля):
    // дольше DigLimit — откладываем
    private readonly Dictionary<uint, int> _digFails = [];
    private (uint Id, DateTime At)? _digRetry;
    private readonly Dictionary<uint, DateTime> _digBanned = [];
    private int _digQuest;
    private (int Quest, DateTime Since, DateTime Last)? _digFailing;
    private const int DigTries = 3;
    private static readonly TimeSpan DigRetry = TimeSpan.FromSeconds(5), DigBan = TimeSpan.FromMinutes(1), DigLimit = TimeSpan.FromMinutes(10);
    // Ресурсы в зоне агра сильного моба (DangerZones.Strong): не берём до срока — моб может уйти
    private readonly Dictionary<uint, DateTime> _guardedMines = [];
    private static readonly TimeSpan GuardedBan = TimeSpan.FromSeconds(30);
    private const string StrongMobs = DangerZones.AtMines;
    // Задание, где не копаем из-за сильных мобов, с какого времени и когда последний раз: облёт мест — не дольше DigLimit. Выкопали — с нуля
    private (int Quest, DateTime Since, DateTime Last)? _guardedTime;
    // Задание, которое отложил бы (StrongMobs), но в группе ещё есть кому копать; 0 — нет (QuestFacts.NothingToDig)
    private int _nothingToDig;
    // Отходим сюда из зоны сильного моба, чтобы ждать вне её; null — не отходим
    private Position? _retreat;
    // Отойти некуда — снова ищем место не раньше (перебор сотен точек)
    private DateTime _noWayOutUntil;
    private static readonly TimeSpan NoWayOutPause = TimeSpan.FromSeconds(2);
    // Группа у шага «собрать»: место (Goal) в зоне сильного моба — встаём рядом, у края зоны (Stand); null — место свободно
    private (Position Goal, Position Stand)? _aside;
    // Встали у края зоны: ключ шага (QuestFacts.AtEdge) — на табло и на этом ходу
    private int _atEdge, _edgeNow;
    // На этом ходу задания собирали (или ждали, пока моб уйдёт от ресурса)
    private bool _gathering;
    // Какой ресурс цели копаем (идём к нему)
    private uint _mineId;
    // Ресурс, к которому водитель довёл как мог («дошёл»: ближе нельзя — модель, куда пешком не залезть): другой этаж под ним уже не
    // повод идти снова — взлететь или копать
    private uint _mineReached;
    // Видимый ресурс, до которого водитель довёл лишь «ближе нельзя» дальше дальности копания (уступ): полётник — взлететь к нему
    private uint _mineLift;
    // Такие же ресурсы у пешего (или и лётом не достать) — не берём до срока: другой ресурс цели, место из справочника или откладываем
    private readonly Dictionary<uint, DateTime> _farMines = [];
    // Ресурс цели, который видели (задание, id, где с высотой, название): ушёл из вида — идём к нему, а не к месту из справочника
    private (int Quest, uint Id, Position At, string Name)? _mineSeen;
    // Ближе этого по горизонтали к месту, где видели ресурс, а его не видно — его там нет (видимость вещей ~75 м), м
    private const float SeenGone = 40f;
    // Шаги скрипта после сдачи — по порядку, первый — текущий
    private readonly Queue<QuestStep> _steps = new();
    // Какого моба цели бьём (бой — по заявке на доске FightState.Orders) и с какого времени: дольше MobLimit — бросаем
    private uint _mobWid;
    private DateTime _mobSince;
    // Где стоял этот моб, когда его выбрали: от этого места считается предел погони (QuestSettings.FightRadius)
    private Position _mobAnchor;
    // Ведущий охоты встал ждать своего в бою (LeadWait) — с этого времени; null — не ждёт
    private DateTime? _leadWait;
    // На этом ходу задания охотились: нет — моба больше не просим
    private bool _hunting;
    // С какого времени стоим под (над) NPC, а по высоте до него не достать
    private DateTime? _highSince;
    // С какого времени ждём идущий поход у NPC выше или ниже (ныряем, спускаемся) — дольше NpcDriveWait не ждём
    private DateTime? _npcDriveSince;
    // Поход водителя к NPC: кончился, а до разговора не дошли (стоим под ним, на его пол не дойти) — ждать и встать с причиной
    private DriveAction? _npcDrive;
    // Куда пеший поход к NPC (_npcDrive) не довёл — водитель сказал «не дойти»; NPC в снимке не на точке справочника (или чуть
    // сдвинулся) — то же место, если ближе NpcFailedNear по горизонтали, м
    private Position? _npcFailed;
    private const float NpcFailedNear = 8f;
    // Куда идём к NPC, у которого мест несколько: выбор — один на поход (от каждого нового места ближе другое — ходили бы туда-сюда);
    // не спрашивали SpotForget — выбираем заново. Места этого NPC, где его не оказалось или куда не дойти, — и почему. В группе и то и
    // другое общее (TeamTask.Spots)
    private (uint Tid, Position At, DateTime Asked)? _npcSpot;
    private readonly Dictionary<Position, string> _npcMissed = [];
    private static readonly TimeSpan SpotForget = TimeSpan.FromSeconds(60);
    // Место NPC шага группы ещё не выбирали: у кого ждём камни (ник); и где их сделает последний — отсюда потом выбирать (в шаге Step)
    private string? _stonesWait;
    private (DateTime Step, Position At)? _stonesFrom;
    // Стоим на месте NPC, а его не видно: с каких пор и сколько ждём, пока появится
    private DateTime? _npcGoneSince;
    private static readonly TimeSpan NpcGoneWait = TimeSpan.FromSeconds(10);
    // Стоим в зоне шага и ждём игру («дойти до места» — пока засчитает, «выдаётся в зоне» — пока выдаст): шаг, журнал на момент
    // прихода (сменился — игра ответила) и с какого времени. Сменился шаг или вышли из зоны — ожидание с нуля
    private (QuestStepKind Kind, QuestInfo Quest, string? Journal, DateTime Since)? _zoneWait;
    // В зоне ждём игру не дольше: потом — другие задания
    private static readonly TimeSpan ZoneWait = TimeSpan.FromSeconds(30);
    // «Дойти до места» со сдачей NPC: окно, которое игра откроет по приходу, ждём столько, потом — к NPC
    private static readonly TimeSpan ByNpcWait = TimeSpan.FromSeconds(3);
    // Не вышло (на месте не засчитали, NPC не принял) — к заданию вернёмся не раньше (раньше — только если других дел нет)
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    private readonly Dictionary<int, Hold> _later = [];
    // Место под награду: какое задание ждёт, пока банк и продажа освободят сумку, и с какого времени
    private (int Quest, DateTime Since)? _roomWait;
    // Ждём уборку столько; пока банк или продажа заняты (идут к торговцу) — до RoomLimit
    private static readonly TimeSpan RoomWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RoomLimit = TimeSpan.FromSeconds(90);
    private const string NoRoom = "нет места в сумке под награду";
    // Правила игрока на прошлом ходу (списки настроек и очередь): сменились — план заново
    private string? _rules;
    // Отчёт для окна (подменяется целиком) и задания, которые не даёт сама игра (читаются вместе с «Доступными»)
    private volatile QuestReport? _report;
    private IReadOnlyList<QuestGameRefusal> _gameRefused = [];
    // Коды проверки игры по заданиям, которые она не даёт (номер → код, QuestRefusals): для табло группы
    private IReadOnlyDictionary<int, uint> _refusedCodes = new Dictionary<int, uint>();
    // Группа: табло заданий (сюда — свои факты), состав групп; null — без группы (тесты одиночки)
    private readonly TeamBoard? _team;
    private readonly GroupBoard? _groups;
    // Общий шаг группы с табло (двое и больше в заданиях); null — ходим сами, как одиночка. Факты остальных участников и свои
    private TeamTask? _task;
    private IReadOnlyList<QuestFacts> _mates = [];
    // Кто из них раньше нас по группе: двое выбрали одного моба — он остаётся у старшего
    private HashSet<string> _seniors = new(StringComparer.OrdinalIgnoreCase);
    private QuestFacts? _facts;
    // Общего шага нет, а группа ждёт (кто-то ещё не может, кому-то мал уровень): эти задания (номера) в одиночку не делаем
    private HashSet<int> _groupWaits = [];
    // Группа что-то ждёт (у меня этого задания может и не быть: мне оно не по уровню) — делать нечего, а не останавливаемся
    private bool _groupHolds;
    // Группа ждёт выпавших: начатый шаг доделан, новый не начинаем — стоим у последнего NPC группы
    private TeamHold? _hold;
    // Группа идёт учиться (TeamBoard.Trip); о какой сорвавшейся учёбе уже написали
    private LearnTrip? _trip;
    private string? _learnTold;
    // К последнему NPC группы — не дальше этого, м; дальше — ждём на месте
    private const float LastNpcRange = 300f;
    // На этом ходу факты на табло уже клали (Tick дошёл до Team): нет — кладёт Observe (разговор с NPC, ждём ответа)
    private bool _teamTicked;
    // Шаг группы, фаза и своя роль — что писали в лог (пишем при смене)
    private string? _teamLine;
    // Группа, которой уже сказали в лог «не общих заданий N» (одна строка на запуск)
    private string? _uncommonTold;
    // Отложенное группой (TeamBoard.Blocked), что уже написали в лог: строка — при появлении, а не каждый ход
    private HashSet<string> _blockedTold = [];
    // Ход шага «выполнить» группы (задание, моя роль, ведущий) — что писали в лог; шаг группы на прошлом ходу — для «выполнено у всех»
    private string? _progressLine;
    private (int Root, QuestStepKind Kind)? _teamStepWas;
    // Карточки заданий для табло (номер подзадания, «зачёт пати»): читаются из памяти — один раз
    private readonly Dictionary<int, QuestCard?> _cards = [];
    // Зачёт пати в группе: счётчики целей на прошлом ходу и мобы, которых мы били (когда), — чьё убийство засчитано
    private readonly Dictionary<(int Quest, uint Tid), string> _credit = [];
    private readonly Dictionary<uint, DateTime> _struck = [];
    private static readonly TimeSpan StruckMemory = TimeSpan.FromSeconds(10);
    // Окно на месте задания, которое уже видели (текст и варианты): каждое — один раз
    private string? _seenWindow;

    // Сколько раз перенёс телепорт автопути (BrainContext.Teleport): новый — план заново, ближайшее — уже от точки
    private int _arrivals;

    /// <param name="team">Табло заданий: бот кладёт туда свои факты каждый ход (<see cref="QuestFacts"/>); null — не кладёт.</param>
    /// <param name="groups">Составы групп: с ними — в лог прикидка общего шага своей группы (<see cref="TeamPlanner"/>); ходит бот, как одиночка.</param>
    public QuestBehavior(QuestGuide guide, TeamBoard? team = null, GroupBoard? groups = null)
        => (_guide, _team, _groups, _stones) = (guide, team, groups, new StoneErrand(guide, StonesGaveUp, Paid));

    public string Name => "задания";
    public string? Status { get; private set; }

    // Что делали на прошлом ходу — для табло группы: Status в начале хода сброшен, а факты кладутся раньше, чем он станет новым.
    // Только прошлый ход: без статуса на нём — пусто, а не давнее (и после Reset — пусто)
    private string? _doing;
    // У отказанных «нет нужных предметов»: всё ли уже есть
    private string _needs = "";

    public QuestReport? Report => _report;

    /// <summary>
    /// Свой разговор с NPC (взять, сдать, шаги после сдачи) или ждём на месте задания: окно NPC — наше, его не трогают.
    /// </summary>
    public string? InMiddle => _stones.Talking ? "говорю с торговцем" : _stage != Stage.Idle ? "говорю с NPC"
        : _zoneWait is { Kind: QuestStepKind.Do } ? "жду на месте задания" : null;

    public bool Tick(BrainContext c)
    {
        (_hunting, _teamTicked, _gathering, _edgeNow) = (false, false, false, 0);
        if (c.Teleport.Arrivals != _arrivals)
            (_arrivals, _plan) = (c.Teleport.Arrivals, null);
        _circleActs = false;
        var busy = Step(c);
        // Идём через мастера телепортации (так решил автопуть) — это и показываем
        if (busy && c.Teleport.Status is { } ride)
            Status = $"задания: {ride}";
        ActiveQueue(c)?.Doing(c.World.Host.Name, _circleActs ? Status : null, _circleAside);
        // Не охотимся (сдаём, берём, читаем журнал) — моба задания бой больше не бьёт, срок на него — с нуля
        if (!_hunting)
        {
            _mobWid = 0;
            c.Fight.Orders.Withdraw(this);
        }
        // Не собираем — ресурс за собой не держим: иначе его не возьмут другие (QuestFacts.Digging)
        if (!_gathering)
            (_nothingToDig, _retreat, _mineId) = (0, null, 0);
        _atEdge = _edgeNow;

        return busy;
    }

    private bool Step(BrainContext c)
    {
        _doing = Status;
        Status = null;
        c.RoomWanted = 0;
        c.Executor.Control.Requests.Quests = true;
        if (_guide.Queue is not null)
        {
            // Чья очередь, не знаем (вход в мир) — в этот ход её не трогаем
            if (c.World.Host.Name.Length == 0)
            {
                Status = "задания: читаю ник";
                return InMiddle is not null;
            }
            if (LeftGroup(c))
                return true;
        }
        // Начатый разговор за камнями — до конца, потом следующий шаг
        if (_stones.Continue(c))
        {
            Status = _stones.Status;
            return true;
        }
        var quests = c.World.Quests;
        if (quests is null)
        {
            Status = "задания: читаю журнал";
            return false;
        }

        if (c.Runner.IsPending(ActionSlot.Bank))
        {
            Status = "задания: жду ответа NPC";
            return true;
        }

        if (_stage != Stage.Idle)
            return Dialog(c, quests);

        if (_zoneWait is { } waiting && waiting.Journal != Journal(quests))
            Counted(c, quests, waiting.Kind, waiting.Quest);
        var plan = Plan(c, quests);
        Stones(c, plan, quests);
        Goods(c, plan, quests);
        var task = Team(c, plan);
        if (c.StopReason is not null)
            return true;
        QuestPlanStep? step;
        if (task is not null)
        {
            Credit(c, quests, task.Group);
            if (task.Step.Apart)
            {
                _report = BuildReport(c, plan, null);
                return Circle(c, task);
            }
            step = Mine(c, plan, task);
            _report = BuildReport(c, plan, step);
            // Не мой шаг (сделал, помогаю, не могу) или сбор перед боем — к месту шага (телепорт, если выгоднее, решает автопуть), там
            // ждём и помогаем. Нужное заданию покупаем до сбора: «дойти» засчитается уже на нём, а следующее без предмета не выдадут
            if (step is null || (step.Kind == QuestStepKind.Do && task.Phase == TeamPhase.Gather && StonesFor(c, step) is not { Craft: null }))
                return Accompany(c, task);
        }
        else if (_trip is { } trip)
        {
            _report = BuildReport(c, plan, null);
            return WaitLearn(c, trip);
        }
        else if (_hold is { } hold)
        {
            _report = BuildReport(c, plan, null);
            return WaitLost(c, hold);
        }
        else if (_queueRun is not null && _unreadSince is not null)
        {
            _report = BuildReport(c, plan, null);
            return QueueUnread(c);
        }
        else
        {
            _credit.Clear();
            step = Pick(c, plan, quests);
            QueueNotes(c, plan);
            _report = BuildReport(c, plan, CircleFirst(c, step) ? null : step);
            if (CircleFirst(c, step))
            {
                (_queueIdleSince, _choiceWait) = (null, null);
                _queueRun?.Queue.ChoiceOver();
                return Circle(c, null);
            }
        }
        if (_zoneWait is { } was && (step?.Kind, step?.Quest.Id) != (was.Kind, was.Quest.Id))
            _zoneWait = null;
        // Больше делать нечего, а заданию, которое игра выдаёт сама, не хватает предмета, — купить
        if (step is null && _loose is { } loose)
        {
            var bought = _stones.Go(c, loose);
            Status = _stones.Status ?? "ищу другого NPC";
            return bought;
        }
        if (step is null)
        {
            // Группа ждёт, пока все смогут общее задание, — не останавливаемся
            if (_groupHolds)
            {
                if (WaitMobsGone(c, quests))
                    return true;
                Status ??= "группа: жду — общее задание отложено, пока его не смогут все";
                return false;
            }
            if (_queueRun is not null)
                return QueueIdle(c, quests);
            if (plan.Steps.Count > 0 || quests.Any(q => q.Goal != QuestGoals.Parts))
            {
                // Статус — только если дело именно в этом: все оставшиеся пропущены
                if (Status is null && plan.Steps.All(s => Skipped(c, s.Quest)) && quests.Where(q => q.Goal != QuestGoals.Parts).All(q => Skipped(c, q)))
                    Status = "задания: всё оставшееся — в «не брать»";
                return false;
            }
            if (quests.Count > 0)
                return c.RequestStop($"Задание {QuestPlanner.Title(quests[0])} без цели, которую я понимаю — останавливаюсь");
            if (c.World.QuestCandidates is null && c.World.AvailableQuests is null)
                return c.RequestStop("Не вижу доступных заданий (на этом сервере не найдены) — возьмите задание в игре и нажмите «Старт»");
            return c.RequestStop(NothingLeft(c));
        }

        (_queueIdleSince, _choiceWait) = (null, null);
        _queueRun?.Queue.ChoiceOver();
        if (step.Kind == QuestStepKind.Do && _blocked.ContainsKey(step.Quest.Id))
            return StopOrStuck(c, step.Quest, $"Задание {QuestPlanner.Title(step.Quest)}: не дойти ни до одного места цели, других дел нет — останавливаюсь",
                "не дойти ни до одного места цели");
        if (step.Place is { NoDoor: true } closed)
            return StopOrStuck(c, step.Quest, $"Задание {QuestPlanner.Title(step.Quest)}: {NoDoor(closed)}, других дел нет — останавливаюсь", NoDoor(closed));

        if (StonesFor(c, step) is not { } job)
            _stones.Forget();
        else
        {
            var going = _stones.Go(c, job);
            Status = _stones.Status ?? "ищу другого NPC";
            return going;
        }

        // У меня всё есть, а место NPC ещё не выбрано: ждём камни других
        if (task is not null && _stonesWait is not null)
            return Accompany(c, task);

        var quest = step.Quest;
        switch (step.Kind)
        {
            case QuestStepKind.Take when step.Place is { Kind: QuestPlaceKind.Delivery } zone:
                return Deliver(c, quest, zone);
            case QuestStepKind.Take:
                return Take(c, quest);
            case QuestStepKind.TurnIn:
                return Room(c, quest) ?? Visit(c, quest.AwardNpc, quest.Id, accept: false, $"сдать {QuestPlanner.Title(quest)}");
        }

        var w = c.World;
        var left = quest.Monsters.Where(m => !Enough(w, quest, m)).ToList();
        switch (quest.Goal)
        {
            case QuestGoals.Kill when left.Count > 0:
            case QuestGoals.Collect when left.Count > 0:
                return Hunt(c, quest, left);
            case QuestGoals.Collect when quest.Items.Where(i => w.QuestItemHave(i) < i.Need).ToList() is { Count: > 0 } items:
                return Gather(c, quest, items);
            case QuestGoals.Reach:
                return GoTo(c, quest, step.Place);
            case QuestGoals.Kill or QuestGoals.Collect:
                // Цель набрана — план заново: дальше сдача
                _plan = null;
                return true;
            default:
                return StopOrStuck(c, quest, $"Задание {QuestPlanner.Title(quest)}: цель «{QuestGoals.Text(quest.Goal)}» пока не умею — останавливаюсь",
                    $"цель «{QuestGoals.Text(quest.Goal)}» бот пока не делает");
        }
    }

    // План: из журнала и «Доступных» (без «не брать» и отказанных); заново — раз в Replan, при смене журнала или того, какие
    // цели набраны, после сделки
    private QuestPlan Plan(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        var w = c.World;
        var journal = Journal(quests);
        var progress = string.Concat(quests.SelectMany(q => q.Monsters.Select(m => Enough(w, q, m)).Concat(q.Items.Select(i => w.QuestItemHave(i) >= i.Need)))
            .Select(done => done ? '1' : '0'));
        // Не дали из-за предметов: игрок их достал — спросить игру снова
        var needs = string.Concat(_refusedCodes.Where(r => r.Value == NoItems).Select(r => Lacks(w, Card(r.Key)?.NeedItems).Count == 0 ? '1' : '0'));
        if (needs != _needs && needs.Contains('1'))
            _offers = null;
        _needs = needs;
        QueueTick(c, quests);
        var goods = GoodsNow(c);
        var rules = Rules(c);
        if (rules != _rules)
            RulesChanged(c, rules);
        if (journal != _journal)
            (_journal, _offers, _plan) = (journal, null, null);
        if (progress != _progress)
            (_progress, _plan) = (progress, null);
        // Перс перешёл на другую карту — места с неё другие: план заново
        if (c.World.MapFolder != _planMap)
            (_planMap, _plan) = (c.World.MapFolder, null);
        if (_plan is not null && c.Now - _plannedAt < Replan)
            return _plan;

        _offers ??= Offers(c);
        var mines = _guide.Mines;
        var settings = c.Settings.Quests;
        // Очередь: берём только её звенья — их выбрал игрок («не брать» и цель, которую бот не умеет, не отсеивают)
        var queued = _queueRun is not null;
        _plan = QuestPlanner.Plan(c.World, quests,
            _offers.Where(q => !_refused.ContainsKey(q.Id) && (queued || !Skipped(c, q) && QuestRules.CannotDo(q, settings) is null)), Card,
            (card, at) => QuestPlaces.Of(card, _guide.Points, mines?.Invoke() ?? MineSources.Empty, at, c.World.MapFolder, c.World.Host.Level, queued ? goods.Sellers : null), c.World.Host.Position, _reached,
            queued ? null : q => Skipped(c, q), null,
            queued ? new QueueOrder(q => QueueRank(c, q), q => TurnInHeld(c, q), _flushing) : null);
        _flushing = queued && _plan.Flushing;
        _plannedAt = c.Now;
        return _plan;
    }

    // Почему брать нечего: из того, что есть, — не умею цель, не дали; иначе — только «не брать»
    private string NothingLeft(BrainContext c)
    {
        var reasons = new List<string>();
        var cannot = (_offers ?? []).Count(q => !_refused.ContainsKey(q.Id) && QuestRules.CannotDo(q, c.Settings.Quests) is not null);
        if (cannot > 0)
            reasons.Add($"{cannot} с целью, которую бот не умеет");
        if (_refused.Count > 0)
            reasons.Add($"{_refused.Count} не дали (NPC, зона выдачи)");
        reasons.Add("остальные — в списке «не брать»");
        return $"Задания закончились: {string.Join("; ", reasons)}";
    }

    // Правила игрока одной строкой: списки из настроек и команды запуска
    private string Rules(BrainContext c)
    {
        var q = c.Settings.Quests;
        return string.Join("|", string.Join(";", q.SkipNames),
            _queueRun is { } run ? $"q{run.Queue.State.Version}:{string.Join(",", run.Rank.Keys.OrderBy(k => k))}:{_doneKey}:{string.Join(",", run.Waits)}" : "");
    }

    // Правила изменились (кнопка на странице, правка в окне, очередь): доступные и план — заново (фильтр «не брать» закеширован вместе
    // с ними). Бот сам делает лишь начатый шаг задания с лимитом времени
    private void RulesChanged(BrainContext c, string rules)
    {
        _rules = rules;
        (_offers, _plan) = (null, null);
        if (_current is not { } current || c.World.Quests?.FirstOrDefault(q => q.Id == current.Quest) is not { } timed
            || timed.TimeLimit == 0 && timed.TimeLimitInside == 0)
            _current = null;
    }

    private QuestInfo? ParentOf(BrainContext c, int id) => c.World.Quests?.FirstOrDefault(p => p.Id == id);


    private static string Journal(IReadOnlyList<QuestInfo> quests) => string.Join(",", quests.Select(q => q.Id));

    // Каждый раз из памяти игры: после перезахода записи заданий другие
    private QuestCard? Card(int id) => _guide.Card?.Invoke(id);

    // Шаг, который делаем: первый в плане (ближайший), который можно делать сейчас, — у задания первый (дальше — после него),
    // не ожидание, цель умеем, NPC знаем где. Нечего — ждём (подождать, засчитается само) или null с причиной в Status
    private QuestPlanStep? Pick(BrainContext c, QuestPlan plan, IReadOnlyList<QuestInfo> quests)
    {
        // Отложенное группой (TeamBoard.Waiting) — не наше дело в одиночку
        var firsts = Firsts(plan).Where(s => !_groupWaits.Contains(s.Quest.Id)).ToList();
        var ready = Ready(c, plan).Where(s => !_groupWaits.Contains(s.Quest.Id)).ToList();
        foreach (var s in firsts.Where(s => s.Kind == QuestStepKind.Do && !Knows(s.Quest.Goal)))
            c.Say($"quest-goal-{s.Quest.Id}", $"Задание {QuestPlanner.Title(s.Quest)}: цель «{QuestGoals.Text(s.Quest.Goal)}» пока не умею — делаю другие", LogLevel.Warning, 600);

        var step = ready.FirstOrDefault(s => (s.Kind, s.Quest.Id) == _current) ?? ready.FirstOrDefault();
        if (step is null)
        {
            // Делать нечего: что-то засчитается само или ждём время — ждём; иначе первый шаг — он и скажет, почему встали
            var waits = firsts.Where(s => s.Kind == QuestStepKind.Wait).Select(s => s.What)
                .Concat(quests.Where(q => q.Goal != QuestGoals.Parts && !_groupWaits.Contains(q.Id) && plan.Steps.All(s => s.Quest.Id != q.Id)
                                          && (_queueRun is null || QueueLink(c, q) is not null && !QueueStuck(c, q)))
                    .Select(q => $"{QuestPlanner.Title(q)} засчитается само"))
                .ToList();
            if (waits.Count > 0)
            {
                Status = $"задания: жду — {string.Join(", ", waits)}";
                return null;
            }
            step = firsts.FirstOrDefault(s => s.Kind != QuestStepKind.Wait && (s.Kind == QuestStepKind.Take || Taken(c, s.Quest)) && !Excluded(c, s)
                                              && !(s.Kind == QuestStepKind.TurnIn && _blocked.ContainsKey(s.Quest.Id)) && !QueueStuck(c, s.Quest)
                                              && !WaitsStones(c, s.Quest));
        }

        if (step is not null && (step.Kind, step.Quest.Id) != _current)
        {
            _current = (step.Kind, step.Quest.Id);
            c.Log.Info($"Задания: {step.What}{(step.Place?.At is { } at ? $", {at.HorizontalDistanceTo(c.World.Host.Position):0} м" : "")}");
        }
        return step;
    }

    // У задания первый шаг плана (дальше — после него)
    private static List<QuestPlanStep> Firsts(QuestPlan plan) => plan.Steps.GroupBy(s => s.Quest.Id).Select(g => g.First()).ToList();

    // Шаги, которые можно делать сейчас, по порядку плана
    private List<QuestPlanStep> Ready(BrainContext c, QuestPlan plan) => Firsts(plan).Where(s => CanDo(c, s)).ToList();

    // Задание ещё не в журнале (придёт само после сдачи прошлого) — его цель и сдачу не делаем
    private bool CanDo(BrainContext c, QuestPlanStep s) => s.Place is not { NoDoor: true } && !(_queueRun is not null && QueueStuck(c, s.Quest)) && !WaitsStones(c, s.Quest) && s.Kind switch
    {
        QuestStepKind.Take when s.Place is { Kind: QuestPlaceKind.Delivery } zone => zone.At is not null && !_refused.ContainsKey(s.Quest.Id),
        QuestStepKind.Take => NpcKnown(c, (_options.TryGetValue(s.Quest.Id, out var option) ? option : s.Quest).GiverNpc) && !Later(c, s.Quest.Id),
        QuestStepKind.TurnIn => Taken(c, s.Quest) && (s.Along || !Excluded(c, s)) && NpcKnown(c, s.Quest.AwardNpc) && !Later(c, s.Quest.Id)
                                && !_blocked.ContainsKey(s.Quest.Id),
        QuestStepKind.Do => Taken(c, s.Quest) && !Excluded(c, s) && Knows(s.Quest.Goal) && !_blocked.ContainsKey(s.Quest.Id) && !Later(c, s.Quest.Id)
                            && (s.Quest.Goal != QuestGoals.Reach || s.Place?.At is not null),
        _ => false,
    };

    // Само задание или его родитель в списке «не брать» — уже взятое не делаем и не сдаём (игрок откажется сам
    // или оставит); выполнилось само — сдаём, если NPC по пути (QuestPlanStep.Along)
    private bool Skipped(BrainContext c, QuestInfo quest)
        => QuestRules.Skipped(quest, c.Settings.Quests, id => ParentOf(c, id));

    // Шаг не делаем: без очереди — задание в «не брать»; с очередью — делаем только её, а готовое
    // сдаём любое
    private bool Excluded(BrainContext c, QuestPlanStep s)
        => _queueRun is null ? Skipped(c, s.Quest) : s.Kind != QuestStepKind.TurnIn && QueueLink(c, s.Quest) is null;

    private bool Later(BrainContext c, int quest) => _later.TryGetValue(quest, out var hold) && c.Now < hold.Until;

    // Сдаётся NPC (как шаг «сдать» в плане); нет — засчитывает игра
    private bool TurnsIn(QuestInfo quest) => Card(quest.Id)?.ByNpc != false && quest.AwardNpc != 0;

    private static bool Taken(BrainContext c, QuestInfo quest) => c.World.Quests?.Any(q => q.Id == quest.Id) == true;

    private static bool Knows(int goal) => goal is QuestGoals.Kill or QuestGoals.Collect or QuestGoals.Reach;

    private bool NpcKnown(BrainContext c, uint tid)
        => tid != 0 && (c.World.Npcs.Any(n => n.Kind == NpcKind.Npc && n.Tid == tid) || Places(c, [tid]).Points.Count > 0);

    // Места видов из справочника с карты перса (GuidePoints.Find): на ней; нет — на одной карте, где они есть (вход в подземелье, выход
    // в мир), её номер — автопути (Map; null — карта перса). Карта чужая, а номера её не знаем — мест нет (идти некуда)
    private (List<Position> Points, int? Map) Places(BrainContext c, IEnumerable<uint> tids)
    {
        var here = c.World.MapFolder;
        var found = tids.Select(t => _guide.Points.Find((int)t, here)).Where(f => f.Points.Count > 0).ToList();
        if (found.Count == 0)
            return ([], null);
        var map = found.Any(f => SameMap(f.Map, here)) ? here : found[0].Map;
        var points = found.Where(f => SameMap(f.Map, map)).SelectMany(f => f.Points).ToList();
        if (SameMap(map, here))
            return (points, null);
        return _guide.Points.Maps.Id(map) is { } id ? (points, id) : ([], null);
    }

    private static bool SameMap(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // Взять задание у того, кто даёт; «выполнить одно из подзаданий» — вариант, выбранный игроком. Выбора нет — в очереди сюда не
    // доходит (Offers): строка ждёт
    private bool Take(BrainContext c, QuestInfo offer)
    {
        if (Option(c, offer) is not { } take)
        {
            Refuse(c, offer.Id, Notes.Core.Brain.Team.TeamPlanner.ForkWait);
            return true;
        }
        if (take.Id != offer.Id && !(_options.TryGetValue(offer.Id, out var was) && was.Id == take.Id))
            c.Log.Info($"{QuestPlanner.Title(offer)} выдаётся подзаданием — беру {QuestPlanner.Title(take)}");
        _options[offer.Id] = take;
        return Visit(c, take.GiverNpc, take.Id, accept: true, $"взять {QuestPlanner.Title(take)}");
    }

    // Мобы цели: выбрать одного (тот же, пока жив; иначе ближайший), далеко — подойти на дальность скилла, рядом — выбрать целью и
    // попросить бой (заявка на доске FightState.Orders): бьёт бой из «Общего», тем, что там настроено. Рядом нет — к местам, где водятся.
    // С группой — так же, только сначала моб, который бьёт участника, и свой — не тот, кого бьёт свой (свободных нет — и его)
    private bool Hunt(BrainContext c, QuestInfo quest, List<QuestTarget> left)
    {
        _hunting = true;
        var w = c.World;
        var tids = new HashSet<uint>(left.Select(t => t.Tid));
        Status = $"задание {QuestPlanner.Title(quest)}: {string.Join(", ", left.Select(t => $"{MobName(w, t.Tid)} {Progress(w, t)}"))}";

        if (_task is not null)
        {
            if (Hitting(c) is { } hit)
                return Strike(c, hit, FightRank.Together);
            if (TeamMob(c, tids) is { } own)
                return Strike(c, own, FightRank.Own);
        }
        else
        {
            bool Wanted(NpcInfo m) => !m.IsDead && tids.Contains((uint)m.Tid) && !_skip.Contains(m.Wid) && c.Refusals.Refused(c, m.Position, m.Name) is null;
            var mob = w.Mobs.FirstOrDefault(m => m.Wid == _mobWid && Wanted(m))
                      ?? (w.Target is { Kind: NpcKind.Mob } target && Wanted(target) ? target : null)
                      ?? w.Mobs.Where(m => Wanted(m) && m.Offset.Direct <= SeeRange).OrderBy(m => m.Offset.Direct).FirstOrDefault();
            if (mob is not null)
                return Strike(c, mob, FightRank.Own);
        }

        // Выбранного заранее (TargetRange) больше не бьём — снять из цели, если бой не с ним
        if (_mobWid != 0 && w.Host.TargetWid == _mobWid && c.Fight.Mob != _mobWid)
            c.Submit(new UnselectAction());
        _mobWid = 0;
        c.Fight.Orders.Withdraw(this);
        // В группе место ищет только ведущий охоты: остальные «нужные» — к нему. Ведущий не уходит, пока свой в бою (до LeadWait)
        if (_task is not null && Lead(_task) is not null)
            return KeepUp(c, _task);
        if (_task is not null && _mates.FirstOrDefault(m => m.Fighting) is { } fighter && c.Now - (_leadWait ??= c.Now) < LeadWait)
        {
            Status += $" — жду: {fighter.Nick} в бою";
            DriveWalk.Forget(c);
            return true;
        }
        if (!_mates.Any(m => m.Fighting))
            _leadWait = null;

        // Моб цели виден, но к нему водитель отказал, а мест в справочнике нет — ждём паузу отказа, а не «не знаю, где водятся»
        if (w.Mobs.FirstOrDefault(m => !m.IsDead && tids.Contains((uint)m.Tid) && m.Offset.Direct <= SeeRange && c.Refusals.Refused(c, m.Position, m.Name) is not null) is { } blocked
            && Hint(quest.Id, tids)?.At is null && Places(c, tids).Points.Count == 0)
        {
            if (_refusedWait is not { } wait || wait.Quest != quest.Id || c.Now - wait.Last > RefusedGap)
                wait = (quest.Id, c.Now, c.Now);
            _refusedWait = wait with { Last = c.Now };
            if (c.Now - wait.Since < RefusedWait)
            {
                Status += $" — жду: к {blocked.Name} не пройти";
                return true;
            }
            _refusedWait = null;
            var why = $"к {blocked.Name} не пройти {RefusedWait.TotalSeconds:0} с, других мест нет";
            var line = $"Задание {QuestPlanner.Title(quest)}: {why} — откладываю на {RetryAfter.TotalMinutes:0} мин";
            if (_refusedTold.Add(quest.Id))
                c.Log.Warning(line);
            else
                c.Log.Info(line);
            _later[quest.Id] = new Hold(quest.Name, why, c.Now + RetryAfter);
            _plan = null;
            return true;
        }
        var names = string.Join(", ", tids.Select(t => MobName(w, t)));
        return Search(c, quest, tids, $"Не знаю, где водятся {names} — останавливаюсь", $"месту, где водятся {names}");
    }

    // Бить моба: далеко — подойти на дальность скилла, рядом — выбрать целью и попросить бой с рангом rank
    private bool Strike(BrainContext c, NpcInfo mob, FightRank rank)
    {
        _hunting = true;
        _leadWait = null;
        var w = c.World;
        if (_mobWid != mob.Wid)
            (_mobWid, _mobSince, _mobAnchor) = (mob.Wid, c.Now, mob.Position);
        // Предел погони — до подхода: ушедшего (его увели, он бежит домой) не догоняем, берём другого. Бьёт нас или пета — гонимся
        var leash = Leash(c, mob, rank);
        if (!leash.Covers(mob.Position, chasing: c.Fight.Phase == FightPhase.Fighting && c.Fight.Mob == mob.Wid) && !w.AttacksUs(mob))
        {
            c.Log.Info($"{mob.Name}: ушёл за предел ({_mobAnchor.DistanceTo(mob.Position):0} м от места, можно {leash.Radius:0}) — не гонюсь");
            _skip.Add(mob.Wid);
            _mobWid = 0;
            c.Fight.Orders.Withdraw(this);
            return mob.Wid == w.Host.TargetWid ? c.Submit(new UnselectAction()) : true;
        }

        if (Overdue(c))
            return mob.Wid == w.Host.TargetWid ? c.Submit(new UnselectAction()) : true;

        // По прямой, с высотой; моб выше дистанции — встать под ним. Пока идём, бой его не трогает. К мобу — по земле, не взлетая.
        // В цель берём уже с TargetRange: бой в заданиях только защищается (defendOnly) и без заявки по цели не бьёт и не бежит
        if (!mob.Offset.WithinOnFoot(CastRange, NpcStop))
        {
            c.Fight.Orders.Withdraw(this);
            if (mob.Offset.Direct <= TargetRange && w.Host.TargetWid != mob.Wid)
                c.Submit(new SelectTargetAction(mob));
            return DriveWalk.To(c, mob.Position, new DriveOptions { Reach = CastRange - 3, What = mob.Name }, choose: false);
        }

        DriveWalk.Forget(c);
        c.Fight.Orders.Ask(leash);
        if (_task is not null)
            _struck[mob.Wid] = c.Now;
        Status += $" — бой: {mob.Name}";
        return w.Host.TargetWid == mob.Wid || c.Submit(new SelectTargetAction(mob));
    }

    // Рядом нет — к ближайшему ещё не осмотренному месту, где они (tid) есть; все осмотрены — по кругу. Недостижимые — мимо. Идти
    // некуда, кроме места, где стоим (место одно), — ждём у него (Empty). Ресурсы: место в зоне моба из strong — мимо, как осмотренное;
    // guarded — рядом виден ресурс, который из-за такого моба не копаем
    private bool Search(BrainContext c, QuestInfo quest, IEnumerable<uint> tids, string unknown, string where,
        List<NpcInfo>? strong = null, bool guarded = false)
    {
        var here = c.World.Host.Position;
        // Подсказка: точная точка цели (с высотой) вместо мест из справочника, к ней — через точки подхода (ведёт автопуть)
        var hint = Hint(quest.Id, tids);
        var (known, map) = hint?.At is { } at ? ([at], null) : Places(c, tids);
        if (known.Count == 0)
            return StopOrStuck(c, quest, unknown, "не знаю, где цель: мест нет в справочнике");
        // Места на другой карте — туда (переход ведёт автопуть); там — поиск как обычно
        if (map is not null)
        {
            if (!c.MapWay.Reaches(c.World, map.Value))
                return Block(c, quest, $"{where} — двери на ту карту отсюда нет");
            Status += " — иду на карту цели";
            return DriveWalk.To(c, known[0], new DriveOptions { Tolerance = SpotTolerance, What = where, Map = map });
        }
        var spots = known.Where(s => !_unreachable.Contains(s)).ToList();
        if (spots.Count == 0)
            return Block(c, quest, where);

        foreach (var spot in spots.Where(s => s.HorizontalDistanceTo(here) <= VisitedRadius && !_visited.Contains(s)))
            _visited.Add(spot);
        // Ближе SeeRange: дальше ресурса ещё не видно, он может быть и вне зоны (в небе над местом). Запас — как у отхода: отошли от
        // моба — к месту у края его зоны сразу не возвращаемся (ресурс там виден — его берём и без места)
        var margin = c.Settings.Walk.AggroMargin + DangerZones.WayOutSpare;
        var closed = strong is not { Count: > 0 } ? [] : spots.Where(s => s.HorizontalDistanceTo(here) <= SeeRange
            && DangerZones.Guard(strong, s, margin) is not null).ToList();
        foreach (var spot in closed.Where(s => !_visited.Contains(s)))
        {
            _visited.Add(spot);
            c.Say($"quest-guarded-{spot}", $"К {where} {spot} не иду: {Guarding(c, quest, DangerZones.Guard(strong!, spot, margin)!, spot)}", seconds: 300);
        }
        guarded |= closed.Count > 0;
        if (guarded)
            MarkGuarded(c, quest);
        var fresh = spots.Where(s => !_visited.Contains(s)).ToList();
        if (fresh.Count == 0)
        {
            _visited.Clear();
            fresh = spots.Where(s => s.HorizontalDistanceTo(here) > VisitedRadius && !closed.Contains(s)).ToList();
        }
        if (fresh.Count == 0)
        {
            // Дошли (поход кончился) — ждём здесь; ещё идём — доходим (к месту у сильного моба — нет)
            if (closed.Count > 0 || !c.Mine.OfType<DriveAction>().Any())
                return Empty(c, quest, where, guarded, strong);
            fresh = spots;
        }

        _empty = null;
        Status += guarded ? $" — ищу другой: {StrongMobs}" : " — ищу";
        return DriveWalk.To(c, fresh.OrderBy(s => s.HorizontalDistanceTo(here)).First(), new DriveOptions { Tolerance = SpotTolerance, What = where, Via = Via(hint) });
    }

    // Подсказка к заданию для этой цели (у подсказки без target — любая цель)
    private QuestHint? Hint(int quest, IEnumerable<uint>? tids = null)
        => _guide.Hints.FirstOrDefault(h => h.Quest == quest && (h.Target is not { } t || tids?.Contains(t) == true));

    // Точки подхода подсказки с точной точкой — походу (порядок, пройденные, недостижимые ведёт автопуть); нет — null
    private static IReadOnlyList<Position>? Via(QuestHint? hint) => hint is { At: not null, Via.Count: > 0 } ? hint.Via : null;

    // Стоим у единственного места цели, а её нет: не ходим к нему заново (водитель «долетал» каждые 0,3 с со строкой в лог), ждём
    // SpotWait — появится, заберём. Не появилась — задание откладываем на RetryAfter. Ушли делать другое (бой, цель нашлась) — ждём заново.
    // guarded — копать нечего из-за сильных мобов (strong): ждём столько же, но вне их зон; в группе, пока другим есть что копать, — дальше
    private bool Empty(BrainContext c, QuestInfo quest, string where, bool guarded = false, List<NpcInfo>? strong = null)
    {
        var title = QuestPlanner.Title(quest);
        // Ресурс здесь не выкапывается, других мест нет — ждём, пока снова можно копать; откладывает DigLimit (Gather)
        if (strong is not null && Retreat(c, quest, strong))
            guarded = true;
        else if (guarded)
            DriveWalk.Forget(c);
        var digging = !guarded && _digFailing is { } failing && failing.Quest == quest.Id;
        if (_empty is not { } empty || empty.Quest != quest.Id || c.Now - empty.Last > EmptyGap)
        {
            empty = (quest.Id, c.Now, c.Now);
            c.Log.Info(guarded ? $"Задание {title}: {StrongMobs}, других мест нет — жду {SpotWait.TotalSeconds:0} с, могут уйти"
                : digging ? $"Задание {title}: у {where} не выкапывается, других мест нет — жду здесь и пробую снова"
                : $"Задание {title}: дошёл к {where} — пусто, жду {SpotWait.TotalSeconds:0} с");
        }
        _empty = empty with { Last = c.Now };
        if (c.Now - empty.Since < SpotWait || digging)
        {
            Status += guarded ? $" — жду: {StrongMobs}" : " — жду у места";
            return true;
        }

        if (guarded)
            return DeferGuarded(c, quest, "");
        _empty = null;
        c.Log.Warning($"Задание {title}: у места цели пусто {SpotWait.TotalSeconds:0} с — откладываю на {RetryAfter.TotalMinutes:0} мин");
        _later[quest.Id] = new Hold(quest.Name, $"у места цели пусто {SpotWait.TotalSeconds:0} с", c.Now + RetryAfter);
        _plan = null;
        return true;
    }

    // Копать нечего из-за сильных мобов, срок вышел — откладываем. Отложенное у одного отложено у всей группы: пока другому «нужному»
    // есть что копать, не откладываем, а ищем и ждём дальше (копать не выйдет ни у кого — TeamBoard.StallLimit)
    private bool DeferGuarded(BrainContext c, QuestInfo quest, string how)
    {
        if (_task is not null && Needers(quest.Id).Any(n => n.Step.Ready && n.Mate.NothingToDig != n.Step.Quest))
        {
            _nothingToDig = quest.Id;
            Status += $" — жду: {StrongMobs}, копают другие";
            return true;
        }
        c.Log.Warning($"Задание {QuestPlanner.Title(quest)}: {how}{StrongMobs} — откладываю на {RetryAfter.TotalMinutes:0} мин");
        _later[quest.Id] = new Hold(quest.Name, StrongMobs, c.Now + RetryAfter);
        // Вернёмся — посмотреть на ресурсы заново, а не отложить сразу по старому счёту
        (_empty, _guardedTime, _nothingToDig, _plan) = (null, null, 0, null);
        return true;
    }

    private void MarkGuarded(BrainContext c, QuestInfo quest)
        => _guardedTime = _guardedTime is { } g && g.Quest == quest.Id && c.Now - g.Last < DigLimit ? g with { Last = c.Now } : (quest.Id, c.Now, c.Now);

    private bool HeldByMobs(BrainContext c, int quest) => Later(c, quest) && _later[quest].Why == StrongMobs;

    // Ждём в зоне сильного моба — сначала выйти из неё (дорогу ведёт автопуть, в обход агра); true — отходим. Место выбираем один раз:
    // новое — только если к нему подошёл сильный моб или туда не дойти
    private bool Retreat(BrainContext c, QuestInfo quest, List<NpcInfo> strong)
        => Retreat(c, strong, "сильного моба", (mob, at) => Guarding(c, quest, mob, at));

    private bool Retreat(BrainContext c, List<NpcInfo> strong, string whom, Func<NpcInfo, Position, string> why)
    {
        var (here, margin) = (c.World.Host.Position, c.Settings.Walk.AggroMargin);
        if (_retreat is { } was && (DangerZones.Guard(strong, was, margin) is not null || _unreachable.Contains(was)
                                    || DangerZones.Guard(strong, here, margin + DangerZones.WayOutSpare - (int)SpotTolerance) is null))
            _retreat = null;
        if (_retreat is null)
        {
            if (DangerZones.Guard(strong, here, margin) is not { } mob)
                return false;
            _retreat = WayOut(c, strong, here);
            if (_retreat is null)
            {
                c.Say("quest-no-way-out", $"Отойти некуда: {why(mob, here)}", LogLevel.Warning, 300);
                return false;
            }
            c.Say($"quest-retreat-{mob.Wid:X8}", $"Отхожу и жду в стороне: {why(mob, here)}", seconds: 300);
        }
        Status += $" — отхожу от {whom}";
        return DriveWalk.To(c, _retreat.Value, new DriveOptions { What = "месту в стороне от моба", AvoidAggro = true }, choose: false, teleport: false);
    }

    // Ближайшее к from место вне зон сильных мобов, где можно встать; null — нет (снова ищем через NoWayOutPause)
    private Position? WayOut(BrainContext c, List<NpcInfo> strong, Position from)
    {
        if (c.Now < _noWayOutUntil)
            return null;
        var way = DangerZones.WayOut(strong, from, c.Settings.Walk.AggroMargin, p => _unreachable.Contains(p) ? null : c.World.Host.Flying == true ? p
            : c.Land.FootingNear(p.X, p.Y, p.Height) is { } floor && new Position(p.X, floor, p.Y) is var at && !_unreachable.Contains(at) ? at : null);
        if (way is null)
            _noWayOutUntil = c.Now + NoWayOutPause;
        return way;
    }

    // Группа ждёт задание, отложенное из-за сильных мобов (мной или другим «нужным»): годный ресурс увидел любой (QuestFacts.Digging) —
    // отложившие снимают отсрочку; ждём вне зон сильных мобов. Своё уже собрал — ресурс не ищет и не занимает
    private bool WaitMobsGone(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        if (quests.FirstOrDefault(q => HeldByMobs(c, q.Id) || Needers(q.Id).Any(n => n.Mate.Held.Any(h => h.Id == q.Id && h.Why == StrongMobs))) is not { } quest)
            return false;
        _gathering = true;
        var strong = DangerZones.Strong(c.World, GatherLevel(c, quest.Id));
        var left = quest.Items.Where(i => c.World.QuestItemHave(i) < i.Need).ToList();
        var free = left.Count > 0 ? FreeMine(c, quest, Mines(quest, left), strong) : null;
        if (left.Count == 0)
            _mineId = 0;
        if ((free is not null || Needers(quest.Id).Any(n => n.Mate.Digging != 0)) && _later.Remove(quest.Id))
        {
            c.Log.Info($"Задание {QuestPlanner.Title(quest)}: есть ресурс без сильных мобов рядом — продолжаем");
            _plan = null;
            return true;
        }
        Status = $"задание {QuestPlanner.Title(quest)} — отложено: {StrongMobs}";
        return Retreat(c, quest, strong);
    }

    // Участники, которым нужен тот же шаг «выполнить», и этот их шаг (отложен он или нет)
    private IEnumerable<(QuestFacts Mate, TeamStep Step)> Needers(int quest)
        => _facts?.Steps.FirstOrDefault(s => s.Quest == quest) is not { } mine ? []
            : _mates.Select(m => (Mate: m, Step: m.StepOf(mine.Root))).Where(x => x.Step is { Kind: QuestStepKind.Do }).Select(x => (x.Mate, x.Step!));

    // Уровень, от которого считаем сильных мобов у ресурса: в группе — младшего из тех, кому шаг нужен (копают рядом, моб нападёт на
    // любого; решение у всех одно), иначе свой
    private int GatherLevel(BrainContext c, int quest) => Needers(quest).Select(n => n.Mate.Level).Append(c.World.Host.Level).Min();

    private string Guarding(BrainContext c, QuestInfo quest, NpcInfo mob, Position at)
        => $"рядом сильный {mob.Name} (ур. {mob.Level}, можно до {GatherLevel(c, quest.Id) + DangerZones.MaxAbove}) — в {mob.Position.DistanceTo(at):0} м, "
           + $"агр {mob.AggroRadius} м + запас {c.Settings.Walk.AggroMargin} м";

    // Ресурсы, которые дают предметы задания
    private HashSet<uint> Mines(QuestInfo quest, IEnumerable<QuestTarget> items)
    {
        var sources = _guide.Mines?.Invoke() ?? MineSources.Empty;
        return items.SelectMany(i => sources.Giving(i.Tid)).Concat(sources.ForQuest(quest.Id)).ToHashSet();
    }

    private static bool Skips(Dictionary<uint, DateTime> until, GroundItem item, DateTime now) => until.TryGetValue(item.Id, out var at) && now < at;

    // Годный ресурс, который видим: выбранный раньше, пока он на земле, иначе ближайший; null — нет. Запоминает выбор (_mineId)
    private GroundItem? FreeMine(BrainContext c, QuestInfo quest, HashSet<uint> mines, List<NpcInfo> strong)
    {
        var w = c.World;
        // Выбранный ресурс держим, пока он на земле: на краю SeeRange (выше нас, путь в обход уводит дальше) иначе мечемся между
        // ним и местом из справочника. SeeRange — по горизонтали: ресурс в небе (ящики «Полет» на 87 м над местом из справочника,
        // у которого высота — земля) иначе не виден и бот висит под ним, летая к месту
        // Выбрали один ресурс в один миг — он остаётся у старшего по группе (как мобы, TeamMob)
        bool Wanted(GroundItem i) => i.Kind == GroundItemKind.Resource && mines.Contains(i.Tid) && !_badMines.Contains(i.Id) && !Skips(_farMines, i, c.Now)
                                     && !Skips(_digBanned, i, c.Now) && !Skips(_guardedMines, i, c.Now)
                                     && _mates.All(m => m.Digging != i.Id || i.Id == _mineId && !_seniors.Contains(m.Nick));
        // В зоне агра сильного моба — не берём GuardedBan. Каждый ход, и для выбранного: издалека мобов не видно, и они ходят
        if (strong.Count > 0)
            foreach (var item in w.GroundItems.Where(i => Wanted(i) && (i.Id == _mineId || i.Offset.Horizontal <= SeeRange)))
                if (DangerZones.Guard(strong, item.Position, c.Settings.Walk.AggroMargin) is { } guard)
                {
                    _guardedMines[item.Id] = c.Now + GuardedBan;
                    c.Say($"quest-guarded-{item.Id:X8}", $"Не копаю {item.Name}: {Guarding(c, quest, guard, item.Position)}", seconds: 300);
                }
        var resource = w.GroundItems.FirstOrDefault(i => i.Id == _mineId && Wanted(i))
                       ?? w.GroundItems.Where(i => Wanted(i) && i.Offset.Horizontal <= SeeRange).OrderBy(i => i.Offset.Direct).FirstOrDefault();
        _mineId = resource?.Id ?? 0;
        if (_mineReached != _mineId)
            _mineReached = 0;
        if (_mineLift != _mineId)
            _mineLift = 0;
        if (resource is not null)
            (_nothingToDig, _retreat) = (0, null);
        return resource;
    }

    // «Собрать» предметы, которые дают ресурсы: копаем ближайший такой ресурс (подойти водителем на дальность копания, потом
    // «копать»); рядом нет — к местам, где он есть. Не выкопался — снова через DigRetry, DigTries раз подряд — к другим (Dug)
    private bool Gather(BrainContext c, QuestInfo quest, List<QuestTarget> items)
    {
        var w = c.World;
        _gathering = true;
        var mines = Mines(quest, items);
        var what = string.Join(", ", items.Select(i => $"предмет {i.Tid} {w.QuestItemHave(i)}/{i.Need}"));
        Status = $"задание {QuestPlanner.Title(quest)}: {what}";
        if (mines.Count == 0)
            return NoSource(c, quest, items);

        if (c.Mine.OfType<GatherAction>().FirstOrDefault() is { } digging)
        {
            Status += $" — копаю {digging.Item.Name}";
            return true;
        }
        if (_digFailing is { } stale && c.Now - stale.Last >= DigLimit)
            _digFailing = null;
        if (_digFailing is { } failing && failing.Quest == quest.Id && c.Now - failing.Since >= DigLimit)
        {
            var why = $"{DigLimit.TotalMinutes:0} мин не выкапывается ни в одной точке";
            c.Log.Warning($"Задание {QuestPlanner.Title(quest)}: {why} — откладываю на {RetryAfter.TotalMinutes:0} мин");
            _digFailing = null;
            _later[quest.Id] = new Hold(quest.Name, why, c.Now + RetryAfter);
            _plan = null;
            return true;
        }

        var strong = DangerZones.Strong(w, GatherLevel(c, quest.Id));
        var resource = FreeMine(c, quest, mines, strong);
        if (resource is not null)
            _mineSeen = (quest.Id, resource.Id, resource.Position, resource.Name);
        // Ушёл из вида (путь к нему в обход уводит дальше видимости) — к месту, где видели, тем же походом; у места его нет — забыть
        else if (_mineSeen is { } seen && seen.Quest == quest.Id && !_badMines.Contains(seen.Id) && w.GroundItems.All(i => i.Id != seen.Id)
                 && w.Host.Position.HorizontalDistanceTo(seen.At) > SeenGone && DangerZones.Guard(strong, seen.At, c.Settings.Walk.AggroMargin) is null)
            return DriveWalk.To(c, seen.At, new DriveOptions { Reach = Reach.Gather, What = seen.Name });
        else
            _mineSeen = null;
        var noPlaces = Hint(quest.Id, mines)?.At is null && Places(c, mines).Points.Count == 0;
        if (resource is null)
        {
            // Отложено из-за сильных мобов, а других дел нет — стоим до срока, а не кружим по местам: появится годный — копаем (выше)
            if (HeldByMobs(c, quest.Id))
            {
                if (!Retreat(c, quest, strong))
                    DriveWalk.Forget(c);
                Status += $" — отложено: {StrongMobs}";
                return true;
            }
            var guarded = w.GroundItems.Any(i => mines.Contains(i.Tid) && Skips(_guardedMines, i, c.Now));
            if (guarded)
                MarkGuarded(c, quest);
            // Начали отходить — отходим до конца, а не назад к месту
            if (guarded && noPlaces || _retreat is not null)
                return Empty(c, quest, "ресурса", guarded: true, strong);
        }
        // Виден лишь ресурс, который не копается (DigBan), а мест в справочнике нет — ждём у него: срок выйдет — снова; откладывает DigLimit
        if (resource is null && noPlaces && w.GroundItems.FirstOrDefault(i => mines.Contains(i.Tid) && Skips(_digBanned, i, c.Now)) is { } banned)
        {
            Status += $" — {banned.Name} не копается, других мест нет, жду";
            Retreat(c, quest, strong);
            return true;
        }
        // Виден лишь ресурс, к которому ближе не подойти, а мест в справочнике нет — откладываем (не стоп: «не знаю, где ресурс»)
        if (resource is null && w.GroundItems.FirstOrDefault(i => mines.Contains(i.Tid) && Skips(_farMines, i, c.Now)) is { } far && noPlaces)
        {
            var why = $"к {far.Name} ближе не подойти, других мест нет";
            Status += $" — отложено: {why}";
            Retreat(c, quest, strong);
            if (Later(c, quest.Id))
                return true;
            var line = $"Задание {QuestPlanner.Title(quest)}: {why} — откладываю на {RetryAfter.TotalMinutes:0} мин";
            if (_refusedTold.Add(quest.Id))
                c.Log.Warning(line);
            else
                c.Log.Info(line);
            _later[quest.Id] = new Hold(quest.Name, why, c.Now + RetryAfter);
            _plan = null;
            return true;
        }
        if (resource is null)
        {
            // Облетаем места DigLimit, а копать из-за сильных мобов нечего — откладываем (в группе, пока копают другие, — ищем дальше)
            if (_guardedTime is { } held && held.Quest == quest.Id && c.Now - held.Last < DigLimit && c.Now - held.Since >= DigLimit
                && DeferGuarded(c, quest, $"{DigLimit.TotalMinutes:0} мин нечего копать, ") && HeldByMobs(c, quest.Id))
                return true;
            return Search(c, quest, mines, $"Задание {QuestPlanner.Title(quest)}: не знаю, где ресурс для {what} — останавливаюсь", $"месту ресурса для {QuestPlanner.Title(quest)}", strong, w.GroundItems.Any(i => mines.Contains(i.Tid) && Skips(_guardedMines, i, c.Now)));
        }

        Status += $" — {resource.Name}";
        // В полёте дальность копания — по прямой с высотой. Пешком подошли под ресурс, а он выше дальности (в небе, на уступе) —
        // лётом: водитель взлетит сам. Но под ресурсом на мосту (плите) — ещё не подошли: его пол — другой этаж, до него ведёт
        // водитель (ящик на мосту у входа в город: место из справочника — земля под мостом)
        var flying = w.Host.Flying == true;
        var reached = flying
            ? resource.Offset.Direct <= Reach.Gather
            : resource.Offset.WithinOnFoot(Reach.Gather, NpcStop)
              && (resource.Offset.Direct <= Reach.Gather || _mineReached == resource.Id || !Reach.OtherFloor(c.Land, w.Host.Position, resource.Position));
        var lift = !flying && (reached && resource.Offset.Vertical > Reach.Gather || !reached && _mineLift == resource.Id) && CanFly(c);
        if (!reached || lift)
            return DriveWalk.To(c, resource.Position, new DriveOptions { Reach = Reach.Gather, What = resource.Name, Air = lift ? new AirCosts() : null }, choose: !lift);

        DriveWalk.Forget(c);
        if (c.Runner.BodyBusy(w) is not null)
            return true;
        if (_digRetry is { } retry && retry.Id == resource.Id && c.Now < retry.At)
        {
            Status += $" — {resource.Name} не копается, пробую снова";
            return true;
        }
        var sent = c.Send(new GatherAction(resource));
        if (sent == SubmitStatus.Sent)
        {
            _digQuest = quest.Id;
            c.Log.Info($"Задание {QuestPlanner.Title(quest)}: копаю {resource.Name}");
        }
        return sent is SubmitStatus.Sent or SubmitStatus.AlreadyPending;
    }

    // «Дойти до места»: в зоне задания — ждём на месте (AtPlace); нет — идём к ближайшей зоне (ушли из неё, бой — вернёмся, ждём
    // заново). Засчитывает ли игра зону в воздухе (у зоны есть высота), не знаем — в зоне ждём на земле: летим — садимся у места
    private bool GoTo(BrainContext c, QuestInfo quest, QuestPlace? place)
    {
        var here = c.World.Host.Position;
        if (c.World.Host.Flying != true && Card(quest.Id)?.Zones is { } zones && zones.Any(z => z.Contains(here)))
            return AtPlace(c, quest);

        _zoneWait = null;
        Status = $"задание {QuestPlanner.Title(quest)}: иду к месту";
        var hint = Hint(quest.Id);
        if ((hint?.At ?? place?.At) is not { } at)
            return StopOrStuck(c, quest, $"Задание {QuestPlanner.Title(quest)}: не знаю, где место — останавливаюсь", "не знаю, где место");
        if (_unreachable.Contains(at))
            return Block(c, quest, $"месту задания {QuestPlanner.Title(quest)}");
        return DriveWalk.To(c, at, new DriveOptions
        {
            Tolerance = SpotTolerance, Land = true, What = $"месту задания {QuestPlanner.Title(quest)}", Via = Via(hint), Map = hint?.At is null ? place?.Map : null,
        });
    }

    // На месте задания ждём, пока игра засчитает: открыла окно с одним вариантом — отвечаем им здесь (засчитывает ответ на месте,
    // не издалека), журнал сменился — засчитано (Counted). Сдаётся NPC — журнал не сменится: ждём окно ByNpcWait и идём сдавать
    // (не засчитано — NPC не примет). За ZoneWait ничего — не засчитано: откладываем, делаем другие. Ушли (бой) — ждём заново
    private bool AtPlace(BrainContext c, QuestInfo quest)
    {
        var title = QuestPlanner.Title(quest);
        var waited = InZone(c, QuestStepKind.Do, quest);
        if (waited == TimeSpan.Zero)
        {
            _seenWindow = null;
            c.Log.Info($"Задание {title}: дошёл до места — жду, пока игра засчитает");
        }
        Status = $"задание {title}: на месте, жду игру";

        var answered = Answer(c, title);
        if (TurnsIn(quest) && (answered || waited >= ByNpcWait))
        {
            _reached.Add(quest.Id);
            (_zoneWait, _plan) = (null, null);
            return true;
        }
        if (waited < ZoneWait)
            return true;

        c.Log.Warning($"Задание {title}: на месте {ZoneWait.TotalSeconds:0} с, а игра не засчитала — делаю другие, вернусь позже");
        if (c.World.NpcDialogOpen == true)
            c.Send(new NpcDialogCloseAction());
        _later[quest.Id] = new Hold(quest.Name, $"на месте {ZoneWait.TotalSeconds:0} с, игра не засчитала", c.Now + RetryAfter);
        (_zoneWait, _plan) = (null, null);
        return true;
    }

    // Окно, которое игра открыла на месте задания: один вариант — отвечаем им; несколько или не прочитались — наугад не отвечаем,
    // в лог. Каждое окно — один раз
    private bool Answer(BrainContext c, string title)
    {
        if (c.World.NpcDialogOpen != true || c.World.NpcTalk is not { } talk)
            return false;
        var window = talk.Text + "\n" + string.Join("\n", talk.Options);
        if (window == _seenWindow)
            return false;

        if (talk.Options.Count != 1)
        {
            _seenWindow = window;
            var options = talk.Options.Count == 0 ? "варианты не прочитались"
                : $"вариантов {talk.Options.Count} ({string.Join(" / ", talk.Options.Select(o => $"«{o}»"))})";
            c.Log.Warning($"Задание {title}: окно на месте, {options} — наугад не отвечаю ({GameDialogBehavior.Short(talk.Text)})");
            return false;
        }
        if (c.Send(new NpcDialogChooseAction(0, talk.Options[0])) != SubmitStatus.Sent)
            return false;
        _seenWindow = window;
        c.Log.Info($"Задание {title}: на месте — отвечаю «{talk.Options[0]}» ({GameDialogBehavior.Short(talk.Text)})");
        return true;
    }

    // Журнал сменился, пока ждали в зоне. «Дойти до места»: задание ушло (сменилось следующим) — засчитано; осталось и сдаётся NPC —
    // засчитано, идём сдавать; осталось и засчитывает игра — сменилось другое: план даст его снова, ждём заново. Выдача — задание
    // пришло. Дальше — по плану
    private void Counted(BrainContext c, IReadOnlyList<QuestInfo> quests, QuestStepKind kind, QuestInfo quest)
    {
        _zoneWait = null;
        var still = quests.Any(q => q.Id == quest.Id);
        if (kind != QuestStepKind.Do || still && !TurnsIn(quest))
            return;
        if (still)
            _reached.Add(quest.Id);
        c.Log.Info($"Задание {QuestPlanner.Title(quest)}: журнал изменился — на месте засчитано");
    }

    // Ни до одного места цели не дойти — задание в сторону (план заново: другие задания), сказать один раз
    private bool Block(BrainContext c, QuestInfo quest, string where)
    {
        DriveWalk.Forget(c);
        if (!_blocked.ContainsKey(quest.Id))
        {
            c.Log.Warning($"Задание {QuestPlanner.Title(quest)}: не дойти к {where} — делаю другие");
            _blocked[quest.Id] = new Hold(quest.Name, $"не дойти ни до одного места цели ({where})", null);
            // Из очереди — строка застряла: повтор через 5 мин снимет и эту отсрочку
            if (QueueLink(c, quest) is { } link)
                Stuck(c, link, "не дойти ни до одного места цели");
        }
        _plan = null;
        return true;
    }

    // Задание выдаётся само при входе в зону: идём к ближайшей; в зоне — ждём, пока игра его выдаст (окно с ответом — у окон от
    // игры). Не выдала за ZoneWait — больше не ждём (в этот запуск), делаем другие. Как у «дойти до места» — ждём на земле
    private bool Deliver(BrainContext c, QuestInfo quest, QuestPlace zone)
    {
        var here = c.World.Host.Position;
        if (c.World.Host.Flying != true && Card(quest.Id)?.DeliverZones is { } zones && zones.Any(z => z.Contains(here)))
        {
            Status = $"задания: жду, когда игра выдаст {QuestPlanner.Title(quest)}";
            if (InZone(c, QuestStepKind.Take, quest) < ZoneWait)
                return false;
            c.Log.Warning($"Задание {QuestPlanner.Title(quest)}: в зоне выдачи {ZoneWait.TotalSeconds:0} с, а игра его не выдала — делаю другие");
            _zoneWait = null;
            Refuse(c, quest.Id, $"в зоне выдачи {ZoneWait.TotalSeconds:0} с, игра не выдала");
            return true;
        }

        _zoneWait = null;
        Status = $"задания: иду туда, где выдают {QuestPlanner.Title(quest)}";
        if (_unreachable.Contains(zone.At!.Value))
        {
            c.Log.Warning($"Задание {QuestPlanner.Title(quest)}: не дойти до зоны, где его выдают, — делаю другие");
            Refuse(c, quest.Id, "не дойти до зоны, где его выдают");
            return true;
        }
        return DriveWalk.To(c, zone.At.Value, new DriveOptions { Tolerance = SpotTolerance, Land = true, What = $"зоне, где выдают {QuestPlanner.Title(quest)}", Map = zone.Map });
    }

    // Стоим в зоне шага: сколько уже ждём игру (пришли только что — ноль). Поход — забыть
    private TimeSpan InZone(BrainContext c, QuestStepKind kind, QuestInfo quest)
    {
        DriveWalk.Forget(c);
        if (_zoneWait is not { } z || z.Kind != kind || z.Quest.Id != quest.Id)
            _zoneWait = (kind, quest, _journal, c.Now);
        return c.Now - _zoneWait.Value.Since;
    }

    // Заявка на моба цели: предел погони — от места, где он стоял при выборе, не дальше QuestSettings.FightRadius (0 — без предела);
    // и с группой так же
    private FightOrder Leash(BrainContext c, NpcInfo mob, FightRank rank = FightRank.Own)
    {
        var radius = c.Settings.Quests.FightRadius;
        return new FightOrder(this, mob.Wid, rank, Anchor: radius > 0 ? _mobAnchor : null, Radius: radius);
    }

    // Текущего моба цели не убить за MobLimit (застрял за камнем, не достать) — бросить: больше его не выбирать и не просить бой
    private bool Overdue(BrainContext c)
    {
        if (_mobWid == 0 || c.Now - _mobSince <= MobLimit)
            return false;

        var name = c.World.Npcs.FirstOrDefault(n => n.Wid == _mobWid)?.Name ?? $"0x{_mobWid:X8}";
        c.Log.Info($"{name}: не убить за {MobLimit.TotalSeconds:0} с — бросаю");
        _skip.Add(_mobWid);
        c.Fight.Orders.Withdraw(this);
        _mobWid = 0;
        return true;
    }

    // Пока моба бьёт бой, ход у него, а не у заданий: срок на моба смотрим и здесь. Цель снимет бой — его больше не просят
    public void Observe(BrainContext c, IBehavior? acted)
    {
        if (GroupKey(c) is { Length: > 0 } group)
            _groupWas = (c.World.Host.Name, group);
        if (acted != this && _mobWid != 0 && c.Fight.Orders.Of(this)?.Wid == _mobWid)
            Overdue(c);
        if (acted != this || !_teamTicked)
            Team(c, _plan ?? _report?.Plan);
        // Для строки «зачёт пати»: кого бьёт бой (пока ход у него, Strike не зовут)
        if (_task is not null && c.Fight.Phase == FightPhase.Fighting && c.Fight.Mob != 0)
            _struck[c.Fight.Mob] = c.Now;
    }

    // Свои факты — на табло заданий каждый ход (и пока ход у боя: Tick заданий тогда не зовут). Группа из двух и больше в заданиях —
    // общий шаг с табло (TeamBoard.Step: один на группу, держится до конца), смена шага, фазы и своей роли — в лог. Меньше двух — null
    private TeamTask? Team(BrainContext c, QuestPlan? plan)
    {
        var me = c.World.Host.Name;
        _teamTicked = true;
        (_groupWaits, _groupHolds, _hold, _trip, _stonesWait) = ([], false, null, null, null);
        c.InTeamStep = false;
        if (_team is null || plan is null || c.World.Quests is null || me.Length == 0)
            return _task = null;
        var settings = c.Settings.Quests;
        var held = _report is { } report ? report.Deferred.Concat(report.NotTaken).ToList() : [];
        held.AddRange(PreparedHolds(c));
        // С очередью группы порядок — её: места в ней
        var run = _queueRun is { Group.Length: > 0 } queued ? queued : null;
        var facts = QuestFacts.Of(c.World, QuestFacts.Firsts(plan, _guide.Prepared, c.World.Quests), s => CanDo(c, s), _refusedCodes, held,
            TeamCard, Status ?? _doing,
            run is null ? null : q => QueueLink(c, q) is { } link ? (run.Rank[link], run.LinkAt[link]) : null, _guide.Prepared, s => StonesFor(c, s)?.ReadyAt)
            with { Learn = c.Learn, Digging = _mineId, NothingToDig = _nothingToDig, AtEdge = _atEdge, Guarded = _guardedTime is { } g && c.Now - g.Last < DigLimit, Errand = c.Errand ?? (run is not null && _unreadSince is not null ? Unread : null), Fighting = c.Fight.Phase == FightPhase.Fighting, Revives = c.Settings.PartyHeal.Revive, Flushing = run is not null && _flushing, Rows = run?.Held ?? [], Links = run?.Links, Edits = run?.Edits, RowIds = run?.RowIds,
                Choices = run?.Choices ?? new Dictionary<int, string>() };
        // Засчитывается само и уже пропало из журнала — группа ждёт меня, а не встаёт
        if (run?.Rank.Keys.Any(Finishing) == true)
            facts = facts with { Waits = true };
        facts = CircleFacts(facts);
        // Журнал сменился после плана (сдал или взял у NPC, план — на следующем ходу): шаги старого плана с новым журналом врут — сданное
        // выглядит «сдать, а не может», и группа откладывала строку у всех и уходила к другой, пока остальные ещё не сдали. Шаги и
        // журнал — с прошлого хода, до нового плана
        if (_facts is { } was && Journal(c.World.Quests) != _journal)
            facts = facts with { Steps = was.Steps, Journal = was.Journal };
        _facts = facts;
        _team.Publish(_facts);

        var group = _groups?.GroupOf(me) ?? "";
        if (group.Length == 0)
        {
            (_mates, _teamLine) = ([], null);
            return _task = null;
        }
        var tabs = _groups!.Members(group);
        var members = _team.Of(tabs.Select(m => m.Nick), c.Now);
        // Ушедшие по своему делу (за банками) — как выпавшие: начатый шаг доделываем, новый без них не начинаем. В шаге врозь каждый и так
        // ходит сам — он участник
        var apart = _team.Current(group)?.Step.Apart == true;
        var away = members.Where(m => m.Errand is not null && !(apart && m.Errand != QuestFacts.Unread)).ToList();
        members = members.Except(away).ToList();
        _mates = members.Where(m => m.Alive && !string.Equals(m.Nick, me, StringComparison.OrdinalIgnoreCase)).ToList();
        // Кого нет в заданиях и почему (погибших табло узнаёт по их фактам); их группа ждёт, как вылетевших
        var missing = new HashSet<string>(_groups.Missing(group, c.Now).Select(m => m.Nick), StringComparer.OrdinalIgnoreCase);
        var absent = tabs.Where(t => members.All(m => !string.Equals(m.Nick, t.Nick, StringComparison.OrdinalIgnoreCase)))
            .Select(t => new TeamAbsent(t.Nick, away.FirstOrDefault(m => string.Equals(m.Nick, t.Nick, StringComparison.OrdinalIgnoreCase))?.Errand
                ?? (missing.Contains(t.Nick) ? "нет на связи" : t.Started ? "бот не в заданиях" : "бот остановлен"))).ToList();
        _seniors = new HashSet<string>(members.TakeWhile(m => !string.Equals(m.Nick, me, StringComparison.OrdinalIgnoreCase)).Select(m => m.Nick),
            StringComparer.OrdinalIgnoreCase);
        // Выпавший, у кого дело в очереди группы: не вернётся — встанет вся группа, и письмо о нём одно — от группы, а не от сторожа пати
        if (run is not null)
            foreach (var gone in absent.Where(a => _team.Last(a.Nick) is not { Rows.Count: 0 }))
                _groups.LeaveNotice(gone.Nick, c.Now);
        // Очередь — какая она сейчас: места участников, посчитанные по прошлому порядку, табло переведёт само
        var queue = run?.Queue.State;
        var task = _team.Step(group, members, _groups.GatherRadiusOf(group), c.Now, absent, TimeSpan.FromMinutes(_groups.WaitMinutesOf(group)),
            _groups.ScopeOf(group), queue?.Edits, queue?.Rows.Select(r => r.Id).ToList());
        // У NPC шага мест несколько — куда идти всем, выбирает первый, кто спросил. shortcut: по своему времени пути, а не по самому
        // медленному из группы; станет мешать — время до мест класть в факты
        if (task is { Step.Apart: true })
            task = CirclePlaces(c, task);
        else if (task is { Step.Npc: not 0 } && !StonesAwaited(c, task, members))
            TeamSpotOf(c, ref task, task.Step.Npc, task.Step.What);
        Defer(c, group);
        TurnInRefused(c, task);
        // Счётчики у группы встали второй раз — строка очереди застряла (помечает один участник), группа идёт к следующей
        foreach (var stalled in _team.TakeStalled(group))
            if (run is not null)
                Stuck(c, QueueLinkOf(c, stalled.Root) ?? stalled.Root, $"у группы счётчик снова не растёт {TeamBoard.StallLimit.TotalMinutes:0} мин{stalled.Because}", whole: true);
        // Делать группе нечего, кроме как ждать роста уровня младших, или участника убивают раз за разом: стоп всей группы
        if (task is null && _team.Stopping(group, c.Now) is { } stop)
        {
            StopGroup(c, group, stop);
            _teamLine = null;
            return _task = null;
        }
        _hold = task is null ? _team.Hold(group) : null;
        _trip = task is null ? _team.Trip(group, c.Now) : null;
        // Куда идти всем, решает первый, кто спросил, — по своему времени пути
        if (_trip is { City: null, Choices.Count: > 0 } choosing)
            _trip = _team.ChooseCity(choosing, LearnErrand.Quickest(c, choosing.Choices));
        var failed = _team.LearnFailed(group, c.Now)?.Why;
        if (failed is not null && failed != _learnTold)
            c.Log.Warning($"Группа {group}: учёба сорвалась — {failed}; снова не раньше чем через {TeamBoard.LearnPause.TotalMinutes:0} мин");
        _learnTold = failed;
        var uncommon = _team.Uncommon(group);
        if (uncommon.Count > 0 && _uncommonTold != group)
        {
            _uncommonTold = group;
            c.Log.Info($"Группа {group}: не общих заданий {uncommon.Count} — группа их не делает («Задания группы»: {TeamScopes.Text(_groups.ScopeOf(group))})");
        }
        var onlyUncommon = false;
        if (task is null && members.Count >= 2 && _team.Waiting(group) is { Count: > 0 } waits)
        {
            (_groupWaits, _groupHolds) = (_facts.Steps.Where(s => waits.Contains(s.Root)).Select(s => s.Quest).ToHashSet(), true);
            onlyUncommon = waits.All(r => uncommon.Any(u => u.Root == r));
        }
        // Отложенное у всей группы (кто-то не может) в одиночку не делаем; на странице у строки — кто и почему
        var blocked = _team.Blocked(group);
        if (blocked.Count > 0)
        {
            _groupWaits.UnionWith(_facts.Steps.Where(s => blocked.Any(b => b.Root == s.Root)).Select(s => s.Quest));
            BlockedNotes(c, blocked);
        }
        // Почему группа отложила задание (и могла уйти к другой строке) — в лог при появлении: иначе видно только на странице
        foreach (var why in blocked.Select(b => b.Why).Where(w => !_blockedTold.Contains(w)))
            c.Log.Info($"Группа {group}: {why}");
        _blockedTold = blocked.Select(b => b.Why).ToHashSet();

        var line = task is null ? _trip is { } trip ? trip.Text : _hold is { } hold ? hold.Joining ? $"жду, пока все войдут в задания: {string.Join(", ", hold.Lost.Select(l => l.Nick))}"
                : $"жду выпавших: {hold.Names} — новый шаг не начинаю, жду до {hold.Until.ToLocalTime():HH:mm}"
            : onlyUncommon ? $"общего шага нет — не общие задания ({uncommon.Count}) группа не делает, в одиночку тоже"
            : _groupHolds ? "общего шага нет — задание ждёт, пока его смогут все; его в одиночку не делаю" : null
            : $"шаг — {task.Step.What} ({task.Candidate.Why}), {(task.Phase == TeamPhase.Gather ? "сбор" : "работа")}; я — {(task.RoleOf(me) is { } mine ? mine.Kind == TeamRoleKind.Need ? mine.Name : mine.Text : "рядом")}";
        if (line != _teamLine)
        {
            if (line is not null)
                c.Log.Info($"Группа {group}: {line}");
            else if (_teamLine is not null)
                c.Log.Info($"Группа {group}: общих дел нет — дальше сам");
            _teamLine = line;
        }
        TeamProgress(c, group, task);
        c.InTeamStep = task is { Step.Apart: false };
        return _task = task;
    }

    /// <summary>Перс мёртв (Tick не зовут): на табло — «погиб», группа ждёт его, как вылетевшего.</summary>
    public void ObserveDead(BrainContext c)
    {
        if (_team is null || _facts is not { } facts)
            return;
        _team.Publish(facts with { Time = c.Now, Alive = false, Position = c.World.Host.Position });
        // Группа остановилась, пока лежим (повторные смерти — наши): стоим и мы, иначе встали бы и пошли туда же одни
        if (_groups?.GroupOf(c.World.Host.Name) is { Length: > 0 } group && _team.Stopping(group, c.Now) is { } stop)
            StopGroup(c, group, stop);
    }

    // Группа отложила задание (табло: счётчики шага стояли TeamBoard.StallLimit) — откладываю и у себя до того же времени, чтобы не
    // делать его одиночкой
    private void Defer(BrainContext c, string group)
    {
        foreach (var deferral in _team!.Deferred(group, c.Now))
        {
            var mine = _facts!.Steps.Where(s => s.Root == deferral.Root && !Later(c, s.Quest)).Select(s => s.Quest).Distinct().ToList();
            if (mine.Count == 0)
                continue;
            var why = $"у группы счётчик не растёт {TeamBoard.StallLimit.TotalMinutes:0} мин{deferral.Because}";
            foreach (var id in mine)
                _later[id] = new Hold(NameOf(c, id), why, deferral.Until);
            _plan = null;
            c.Log.Warning($"Группа {group}: {deferral.Title} — {why}, группа откладывает его на {TeamBoard.DeferFor.TotalMinutes:0} мин");
        }
    }

    // Стоп всей группы: в Telegram — один раз (не каждый участник)
    private void StopGroup(BrainContext c, string group, string stop)
    {
        // Встали из-за не вернувшегося — письмо одно, от группы (сторож пати о нём молчит, LeaveNotice): кто, что группа стоит и что нажать
        var notBack = _team!.NotBack(group);
        foreach (var gone in notBack)
            _groups?.MarkNoticed(gone.Nick);
        var then = notBack.All(a => a.Why is "бот остановлен" or "бот не в заданиях") ? "Запустите его или уберите из группы, потом нажмите «Старт группы» в меню персонажа"
            : "Вернётся — нажмите «Старт группы» в меню персонажа";
        if (_team.TakeStopNotice(group))
            c.Alarm("group-stop", notBack.Count > 0 ? $"Группа {group}: {stop}. {then}" : $"Группа {group}: {stop} — группа остановлена");
        c.RequestStop($"Группа {group}: {stop}");
    }

    // Ход шага «выполнить» группы — в лог при смене роли или ведущего (не на каждое убийство): кто выполнил, кого ждём, кто ведёт.
    // Шаг сменился на «сдать» того же задания — «выполнено у всех»
    private void TeamProgress(BrainContext c, string group, TeamTask? task)
    {
        var me = c.World.Host.Name;
        if (task is not null && _teamStepWas is { Kind: QuestStepKind.Do } was && was.Root == task.Step.Root && task.Step.Kind == QuestStepKind.TurnIn)
            c.Log.Info($"Группа {group}: {task.Step.Title} выполнено у всех — идём сдавать");
        _teamStepWas = task is null ? null : (task.Step.Root, task.Step.Kind);

        if (task is not { Phase: TeamPhase.Work, Step.Kind: QuestStepKind.Do } || task.RoleOf(me) is not { } role)
        {
            _progressLine = null;
            return;
        }
        var lead = task.Candidate.Owner;
        var leading = string.Equals(lead, me, StringComparison.OrdinalIgnoreCase);
        var waiting = task.Candidate.Roles.Where(r => r.Kind == TeamRoleKind.Need).Select(r => r.Progress is null ? r.Nick : $"{r.Nick} — {r.Progress}").ToList();
        var key = $"{task.Step.Root}|{role.Kind}|{lead}";
        if (key == _progressLine)
            return;
        _progressLine = key;
        var text = role.Kind switch
        {
            TeamRoleKind.Need => $"мне осталось {role.Progress ?? "?"}; " + (leading ? "ведущий — я, ищу место" : $"ведёт {lead}, я рядом"),
            TeamRoleKind.Done => $"я выполнил; ждём: {string.Join(", ", waiting)}. Помогаю рядом с ведущим: {lead}",
            TeamRoleKind.Help => $"задания у меня нет; ждём: {string.Join(", ", waiting)}. Помогаю рядом с ведущим: {lead}",
            _ => null,
        };
        if (text is not null)
            c.Log.Info($"Группа {group}: {task.Step.Title} — {text}");
    }

    // Группа ждёт выпавших: к последнему NPC группы (не дальше LastNpcRange; нет такого — на месте) и стоим; напавших бьёт бой
    private bool WaitLost(BrainContext c, TeamHold hold)
    {
        _hunting = false;
        Status = hold.Joining ? $"группа: жду, пока все войдут в задания: {string.Join(", ", hold.Lost.Select(l => l.Nick))}"
            : $"группа: жду {hold.Names} — ещё {Math.Max(1, Math.Ceiling((hold.Until - c.Now).TotalMinutes)):0} мин, новый шаг не начинаю";
        var here = c.World.Host.Position;
        var gather = _groups?.GatherRadiusOf(_task?.Group ?? _groups.GroupOf(c.World.Host.Name)) ?? GroupBook.DefaultGather;
        if (hold.At is { } at && at.HorizontalDistanceTo(here) is var far && far > gather && far <= LastNpcRange)
            return DriveWalk.To(c, at, new DriveOptions { Tolerance = gather / 2f, What = "последнему NPC группы" });
        DriveWalk.Forget(c);
        return true;
    }

    // Группа учится: кому пора — ведёт развитие (оно раньше заданий), остальные — в тот же город и ждут там; напали на своего — помогаем
    private bool WaitLearn(BrainContext c, LearnTrip trip)
    {
        // Ждали зачёта на месте задания — учёба важнее: иначе развитие считало бы нас занятыми
        (_hunting, _zoneWait) = (false, null);
        Status = $"группа: {trip.Text}";
        if (Hitting(c) is { } hit)
            return Strike(c, hit, FightRank.Together);
        var gather = _groups?.GatherRadiusOf(trip.Group) ?? GroupBook.DefaultGather;
        // К моему учителю ведёт развитие: свой поход ему только мешал бы
        if (trip.City is { } city && c.Learn?.Places.Any(p => city.Near(p.Map, p.At)) != true && (LearnErrand.Here(c.World) != city.Map || city.At.HorizontalDistanceTo(c.World.Host.Position) > gather))
            return DriveWalk.To(c, city.At, new DriveOptions { Tolerance = gather / 2f, What = $"учителям ({city.Name})", Map = city.Map });
        DriveWalk.Forget(c);
        return true;
    }

    // Не прочиталась — не запоминаем: прочтём в следующий раз
    private QuestCard? TeamCard(int id)
    {
        if (_cards.TryGetValue(id, out var card))
            return card;
        card = Card(id);
        if (card is not null)
            _cards[id] = card;
        return card;
    }

    // Мой шаг в общем шаге группы: я «нужен» — мой готовый шаг той же стадии этого задания; иначе null (иду к месту и жду)
    private QuestPlanStep? Mine(BrainContext c, QuestPlan plan, TeamTask task)
    {
        if (task.RoleOf(c.World.Host.Name)?.Kind != TeamRoleKind.Need
            || _facts?.Steps.FirstOrDefault(s => s.Ready && s.Root == task.Step.Root && TeamStep.Compare(s, task.Step) == 0) is not { } mine)
            return null;
        var step = QuestFacts.Firsts(plan, _guide.Prepared, c.World.Quests ?? []).FirstOrDefault(s => s.Kind == mine.Kind && s.Quest.Id == mine.Quest);
        if (step is not null && (step.Kind, step.Quest.Id) != _current)
        {
            _current = (step.Kind, step.Quest.Id);
            c.Log.Info($"Задания: {step.What} (с группой){(step.Place?.At is { } at ? $", {at.HorizontalDistanceTo(c.World.Host.Position):0} м" : "")}");
        }
        return step;
    }

    // Шаг группы не мой или сбор: моб бьёт участника — бьём его; работа над «убить» — бьём мобов, которых не хватает отстающим (кроме
    // «зачёт лично» и «не могу»; не дальше LeadRange от ведущего охоты); иначе — к месту шага (не дальше радиуса сбора) и ждём, а в работе
    // над «убить» — держимся рядом с ведущим (он ищет цель, как одиночка; зачёт пати — рядом с ним)
    private bool Accompany(BrainContext c, TeamTask task)
    {
        // Моба просим только из Strike; иначе Tick снимет заявку
        _hunting = false;
        var w = c.World;
        var role = task.RoleOf(w.Host.Name);
        Status = $"группа: {task.Step.What} — {task.PhaseText}, я {role?.Text ?? "рядом"}";
        if (Hitting(c) is { } hit)
            return Strike(c, hit, FightRank.Together);
        // Цели — мобы всех отстающих («нужных»), а не только ведущего
        var targets = task.Candidate.Targets;
        if (task is { Phase: TeamPhase.Work, Step.Kind: QuestStepKind.Do } && targets.Count > 0 && role?.Kind != TeamRoleKind.Cannot
            && TeamCard(task.Step.Quest)?.Teamwork != false && TeamMob(c, targets.Select(t => (uint)t)) is { } mob)
            return Strike(c, mob, FightRank.Own);
        return KeepUp(c, task);
    }

    // Карта участника, если он не на моей (его координаты — её); на моей или не знаем — null
    private static int? OtherMap(WorldState w, QuestFacts mate) => mate.Map is { } map && w.Map is { } mine && mine.Id != map ? map : null;

    // Ведущий охоты — владелец шага «выполнить» в работе, если это свой на связи; я или нет его — null
    private QuestFacts? Lead(TeamTask task) => task is { Phase: TeamPhase.Work, Step.Kind: QuestStepKind.Do }
        ? _mates.FirstOrDefault(m => string.Equals(m.Nick, task.Candidate.Owner, StringComparison.OrdinalIgnoreCase)) : null;

    // Держаться рядом (радиус сбора): в работе над «убить» — у ведущего охоты, иначе — у места шага
    private bool KeepUp(BrainContext c, TeamTask task)
    {
        if (_stonesWait is { } nick)
        {
            Status += $" — место выберем, когда камни будут у {nick}";
            DriveWalk.Forget(c);
            return true;
        }
        var w = c.World;
        var gather = _groups?.GatherRadiusOf(task.Group) ?? GroupBook.DefaultGather;
        var owner = Lead(task);
        var (goal, what) = owner is not null ? (owner.Position, $"{owner.Nick} ({task.Step.What})") : (task.At, $"месту шага группы ({task.Step.What})");
        // Место шага или ведущий на другой карте — туда через дверь (автопуть), как одиночка
        var map = owner is null ? task.Step.Map : OtherMap(w, owner);
        if ((map is null || w.Map is not { } mine || mine.Id == map) && StandAside(c, task, goal, gather, what) is { } busy)
            return busy;
        if (w.Host.Position.HorizontalDistanceTo(goal) > gather || map is { } to && w.Map is { } on && on.Id != to)
            return DriveWalk.To(c, goal, new DriveOptions { Tolerance = gather / 2f, What = what, Map = map });
        DriveWalk.Forget(c);
        return true;
    }

    // Шаг «собрать», а место (или мы сами) в зоне сильного моба: встаём у края зоны, как можно ближе к месту, — и для сбора мы пришли;
    // кто уже рядом вне зоны — стоит, где есть. Дорогу ведёт автопуть в обход агра. null — место свободно
    private bool? StandAside(BrainContext c, TeamTask task, Position goal, int gather, string what)
    {
        var (here, margin) = (c.World.Host.Position, c.Settings.Walk.AggroMargin);
        // Младший из тех, кому шаг нужен (в миг отсрочки они уже «не могут»), и я сам — мне здесь стоять
        var strong = task.Step.Kind != QuestStepKind.Do || task.Candidate.Targets.Count > 0 || TeamCard(task.Step.Quest)?.Quest.Goal != QuestGoals.Collect ? []
            : DangerZones.Strong(c.World, _mates.Where(m => task.RoleOf(m.Nick)?.Kind is TeamRoleKind.Need or TeamRoleKind.Cannot)
                .Select(m => m.Level).Append(c.World.Host.Level).Min());
        // Отходим — до места с запасом, а не до самого края
        var inside = DangerZones.Guard(strong, here, margin + (_aside is null ? 0 : DangerZones.WayOutSpare - (int)SpotTolerance)) is not null;
        if (!inside && (goal.HorizontalDistanceTo(here) > SeeRange || DangerZones.Guard(strong, goal, margin + DangerZones.WayOutSpare) is null))
        {
            _aside = null;
            return null;
        }
        if (_aside is not { } was || was.Goal.HorizontalDistanceTo(goal) > SpotTolerance || DangerZones.Guard(strong, was.Stand, margin) is not null
            || _unreachable.Contains(was.Stand))
            _aside = WayOut(c, strong, goal) is { } stand ? (goal, stand) : null;
        // Встать негде — стоим, где есть
        if (_aside is { } aside && (inside || here.HorizontalDistanceTo(goal) > aside.Stand.HorizontalDistanceTo(goal) + gather))
            return DriveWalk.To(c, aside.Stand, new DriveOptions { What = $"краю зоны моба у {what}", AvoidAggro = true });
        _edgeNow = task.Step.Root;
        Status += $" — стою в стороне: {StrongMobs}";
        DriveWalk.Forget(c);
        return true;
    }

    // Моб, который бьёт участника группы, — из тех, кого видим (SeeRange)
    private NpcInfo? Hitting(BrainContext c)
    {
        var mates = _mates.Select(m => m.Wid).Where(wid => wid != 0).ToHashSet();
        return c.World.Mobs.Where(m => !m.IsDead && !m.Returning && mates.Contains(m.TargetWid) && m.Offset.Direct <= SeeRange)
            .OrderBy(m => m.Offset.Direct).FirstOrDefault();
    }

    // Моб цели, которого видим (как у одиночки, предела от места шага нет): ближайший, которого не бьёт свой (свободных нет — и того,
    // кого бьёт свой). Своего держим; выбрали одного со старшим по группе (решали в один миг) — отдаём ему, если есть свободный
    private NpcInfo? TeamMob(BrainContext c, IEnumerable<uint> tids)
    {
        var w = c.World;
        var wanted = new HashSet<uint>(tids);
        var taken = _mates.Select(m => m.Target).Where(wid => wid != 0).ToHashSet();
        var senior = _mates.Where(m => _seniors.Contains(m.Nick)).Select(m => m.Target).ToHashSet();
        // Не дальше LeadRange от ведущего охоты (кроме напавшего на меня или пета)
        var leader = _task is null ? null : Lead(_task);
        var lead = leader is not null && OtherMap(w, leader) is null ? leader.Position : (Position?)null;
        bool Wanted(NpcInfo m) => !m.IsDead && wanted.Contains((uint)m.Tid) && !_skip.Contains(m.Wid) && c.Refusals.Refused(c, m.Position, m.Name) is null
                                  && (lead is not { } at || m.Position.DistanceTo(at) <= LeadRange || w.AttacksUs(m));
        var near = w.Mobs.Where(m => Wanted(m) && m.Offset.Direct <= SeeRange).OrderBy(m => m.Offset.Direct).ToList();
        var free = near.FirstOrDefault(m => !taken.Contains(m.Wid));
        var current = w.Mobs.FirstOrDefault(m => m.Wid == _mobWid && Wanted(m));
        if (current is not null && (!senior.Contains(current.Wid) || free is null || w.AttacksUs(current)))
            return current;
        return free ?? near.FirstOrDefault();
    }

    // Зачёт пати (в игре не проверен): в группе счётчик цели вырос — в лог, чьё убийство. Моё — умер (пропал) моб, которого мы били
    // последние StruckMemory; нет — засчитано за убийство другого участника
    private void Credit(BrainContext c, IReadOnlyList<QuestInfo> quests, string group)
    {
        var w = c.World;
        foreach (var old in _struck.Where(s => c.Now - s.Value > StruckMemory).Select(s => s.Key).ToList())
            _struck.Remove(old);
        foreach (var quest in quests)
            foreach (var mob in quest.Monsters)
            {
                var now = Progress(w, mob);
                if (_credit.TryGetValue((quest.Id, mob.Tid), out var was) && was != now)
                {
                    var killed = _struck.Keys.Where(wid => w.Npcs.FirstOrDefault(n => n.Wid == wid) is not { IsDead: false }).ToList();
                    foreach (var wid in killed)
                        _struck.Remove(wid);
                    c.Log.Info($"Группа {group}: {QuestPlanner.Title(quest)} — {MobName(w, mob.Tid)} {now}: "
                               + (killed.Count > 0 ? "моё убийство" : "засчитано без моего удара (зачёт пати)"));
                }
                _credit[(quest.Id, mob.Tid)] = now;
            }
    }

    // Задания «Доступных», которые игра разрешает взять сейчас (её же проверка, что у окна), не из «не брать». Проверка не вышла
    // (нет в профиле) — по сохранённому списку игры (он бывает устаревшим: выполненное ещё там)
    private List<QuestInfo> Offers(BrainContext c)
    {
        var refused = new List<(QuestInfo Quest, uint Code)>();
        var takeable = (QuestOffers.Takeable(c.World, c.Executor.Control.Calls.QuestChecks, c.Settings.Quests, out var problem, refused,
            _queueRun is null ? null : QueueOffers(c)) ?? []).ToList();
        if (problem is not null)
            c.Say("quest-check", $"Проверка «можно взять» не вышла ({problem}) — беру из списка игры", LogLevel.Warning, 60);
        // Не даёт только из-за предметов, а бот их купит, — берём
        foreach (var buy in refused.Where(r => r.Code == NoItems && _queueRun is not null && r.Quest.GiverNpc != 0 && CanBuyToTake(c, r.Quest)).ToList())
        {
            refused.Remove(buy);
            takeable.Add(buy.Quest);
        }
        // Что не даёт сама игра — по причинам; служебные без названия и уже взятые не показываем
        _gameRefused = refused.Where(r => r.Quest.Name.Trim().Length > 0 && c.World.Quests?.Any(t => t.Id == r.Quest.Id) != true)
            .GroupBy(r => QuestRefusals.Text(r.Code) ?? "")
            .OrderByDescending(g => g.Count())
            .Select(g => new QuestGameRefusal(g.Key, g.Select(r => r.Quest).ToList())).ToList();
        _refusedCodes = refused.GroupBy(r => r.Quest.Id).ToDictionary(g => g.Key, g => g.First().Code);
        // Подсказка «только с полётом», а лететь нечем — не берём
        var flies = Trip.CanFly(c);
        return takeable.Where(q => q.GiverNpc != 0 && (_queueRun is null || OptionWait(c, q.Id) is null) && (flies || !_guide.Hints.Any(h => h.Quest == q.Id && h.FlightOnly))).ToList();
    }

    // Не дали: больше не просим в этот запуск. Причина — для страницы. Из очереди —
    // строка застряла: повтор через 5 мин снимет и этот отказ
    private void Refuse(BrainContext c, int id, string why)
    {
        var name = NameOf(c, id);
        _refused[id] = new Hold(name, why, null);
        _plan = null;
        if (QueueLinkOf(c, DeferKey(id, accept: true)) is { } link)
        {
            _refused[link] = _refused[id];
            Stuck(c, link, why);
        }
    }

    private string NameOf(BrainContext c, int id)
        => (c.World.Quests?.FirstOrDefault(q => q.Id == id) ?? _offers?.FirstOrDefault(q => q.Id == id)
            ?? c.World.AvailableQuests?.FirstOrDefault(q => q.Id == id) ?? _options.Values.FirstOrDefault(q => q.Id == id))?.Name ?? "";

    // Отчёт для окна: план, текущий шаг, отложенное (с временем или без), то, что не берём, и отказы игры. Причины — те же, что в логе
    private QuestReport BuildReport(BrainContext c, QuestPlan plan, QuestPlanStep? step)
    {
        var deferred = new Dictionary<int, QuestHold>();
        var notTaken = new List<QuestHold>();
        foreach (var blocked in _blocked)
            deferred[blocked.Key] = new QuestHold(blocked.Key, blocked.Value.Name, blocked.Value.Why, null);
        foreach (var later in _later.Where(l => c.Now < l.Value.Until))
            deferred[later.Key] = new QuestHold(later.Key, later.Value.Name, later.Value.Why, later.Value.Until);
        foreach (var refused in _refused)
        {
            var hold = new QuestHold(refused.Key, refused.Value.Name, refused.Value.Why, refused.Value.Until);
            if (hold.Until is null)
                notTaken.Add(hold);
            else
                deferred[refused.Key] = hold;
        }
        // Что ещё не можем сделать (взятое) и почему: цель не умеем, не знаем NPC или место
        foreach (var first in plan.Steps.GroupBy(s => s.Quest.Id).Select(g => g.First()))
            if (!deferred.ContainsKey(first.Quest.Id) && !Skipped(c, first.Quest) && Unable(c, first) is { } why)
                deferred[first.Quest.Id] = new QuestHold(first.Quest.Id, first.Quest.Name, why, null);
        // Доступные, которых не берём: цель, которую бот не умеет
        foreach (var offer in _offers ?? [])
            if (!_refused.ContainsKey(offer.Id) && !Skipped(c, offer) && QuestRules.CannotDo(offer, c.Settings.Quests) is { } cannot)
                notTaken.Add(new QuestHold(offer.Id, offer.Name, cannot, null));
        return new QuestReport(plan, step, deferred.Values.ToList(), notTaken, _gameRefused);
    }

    // Почему первый шаг задания сейчас не сделать, хотя дело не во времени и не в отказе (null — можно или это ожидание)
    private string? Unable(BrainContext c, QuestPlanStep s) => s.Kind switch
    {
        _ when s.Place is { NoDoor: true } closed => NoDoor(closed),
        QuestStepKind.Take when s.Place is { Kind: QuestPlaceKind.Delivery } zone => zone.At is null ? "не знаю, где зона выдачи" : null,
        QuestStepKind.Take => NpcKnown(c, (_options.TryGetValue(s.Quest.Id, out var option) ? option : s.Quest).GiverNpc) ? null : "не знаю, где NPC, который его даёт",
        QuestStepKind.TurnIn when Taken(c, s.Quest) => NpcKnown(c, s.Quest.AwardNpc) ? null : "не знаю, где NPC, которому сдавать",
        QuestStepKind.Do when Taken(c, s.Quest) && !Knows(s.Quest.Goal) => $"цель «{QuestGoals.Text(s.Quest.Goal)}» бот пока не делает",
        QuestStepKind.Do when Taken(c, s.Quest) && s.Quest.Goal == QuestGoals.Reach && s.Place?.At is null => "не знаю, где место",
        _ => null,
    };

    // Место на другой карте без двери туда (QuestPlace.NoDoor) — почему не идём
    private string NoDoor(QuestPlace place)
        => $"место — в «{(place.Map is { } map ? _guide.Points.Maps.Name(map) ?? $"карта {map}" : "?")}», а двери туда отсюда нет (пускает NPC или нужен уровень выше)";

    // «Выполнить одно из подзаданий»: NPC выдаёт подзадание — выбранное игроком или единственное подходящее (null — ждём выбора); обычное
    // — само. Можно ли взять, игра решает по родителю (он уже в «Доступных»): на номер подзадания её проверка всегда отвечает отказом
    private QuestInfo? Option(BrainContext c, QuestInfo quest)
        => quest.Options.Count == 0 ? quest
            : QuestChoices.Option(quest, _picked, Card, c.World.Host.Class, c.World.Host.Level) is { } option
                ? option with { GiverNpc = option.GiverNpc != 0 ? option.GiverNpc : quest.GiverNpc } : null;

    // Чего бот ждёт от игрока, чтобы взять «одно из» (выбрать вариант; выбранный бот делать не умеет); null — можно брать
    // Choice — есть из чего выбрать кнопками на странице; нет — это обычная причина, ждать нажатия незачем
    private (string Text, bool Choice)? OptionWait(BrainContext c, int id)
    {
        if (Card(id)?.Quest is not { Options.Count: > 0 } quest)
            return null;
        var fit = QuestChoices.Fit(quest, Card, c.World.Host.Class, c.World.Host.Level);
        if (Option(c, quest) is { } option)
            return QuestRules.CannotDo(option, c.Settings.Quests) is not { } cannot ? null
                : ($"вариант {QuestPlanner.Title(option)}: {cannot} — возьмите его сами{(fit.Count > 1 ? " или выберите другой" : "")}", fit.Count > 1);
        return QuestChoices.NoneFits(quest, Card, c.World.Host.Class, c.World.Host.Level) is { } none ? (none, false)
            : (string.Join(" или ", fit.Select(QuestPlanner.Title)), true);
    }

    // Задание, которое выполняется при взятии, в журнал не попало, а игра отвечает «уже сдано» (дневное — «сегодня уже нельзя») —
    // выполнилось. Другой отказ (журнал полон, нет предметов) — значит, не взялось. Подзадание — спрашивать о родителе (key)
    private bool DoneOnTake(BrainContext c, int task, int key)
        => Card(task)?.OnTake == true && c.Executor.Control.Calls.QuestChecks([key]) is { Ok: true, Values: { Count: 1 } codes }
           && (codes[0] == 6 || codes[0] == 21 && Card(key)?.Frequency is > 0);

    // Выполнилось при взятии: сняли плату или пришла награда
    private bool Paid(BrainContext c, int task)
        => Card(task) is { OnTake: true } card
           && (card.Price is > 0 and var price && _dealBefore.Money is { } before && c.World.Host.Money is { } now && before - now == price
               || RewardsHave(c, task) > _dealBefore.Rewards);

    private int RewardsHave(BrainContext c, int task)
        => Card(task) is { OnTake: true, Quest.RewardChoices: { } choices }
            ? c.World.Inventory.Where(i => choices.Any(choice => choice.Any(r => r.Tid == i.Tid))).Sum(i => i.Count) : 0;

    // Подойти к NPC и заговорить; потом (Dialog) — взять или сдать задание и закрыть окно
    private bool Visit(BrainContext c, uint npcTid, int task, bool accept, string what)
    {
        var w = c.World;
        // Группа идёт к одному месту: такой же NPC, увиденный у другого места по дороге, — не наш, если не стоим рядом с ним; и там, где
        // уже не вышло, — не наш
        var (spots, map) = Places(c, [npcTid]);
        var shared = _task is null ? null : TeamSpotOf(c, ref _task, npcTid, what);
        var missed = _task is null ? _npcSpot?.Tid == npcTid ? _npcMissed : TeamSpot.None.Missed : _task.SpotOf(npcTid).Missed;
        var npc = w.Npcs.Where(n => n.Kind == NpcKind.Npc && n.Tid == npcTid
                                    && (n.Offset.Direct <= Reach.Npc || map is not null || spots.Count < 2
                                        || Nearest(spots, n.Position) is var by && (shared is null ? !missed.ContainsKey(by) : by == shared)))
            .OrderBy(n => n.Offset.Direct).FirstOrDefault();
        var name = npc?.Name ?? (npcTid == 0 ? "NPC, который его принимает" : $"NPC {npcTid}");
        Status = $"задания: {what} — {name}";

        // Говорить — по прямой, с высотой: NPC на этаж выше или под нами сервер не слышит («Служба недоступна»). «Стоять» (забыть
        // поход), постоять (HelloTooEarly) и «привет»
        if (npc is { Offset.Direct: <= Reach.Npc })
        {
            (_highSince, _npcDrive, _npcDriveSince, _npcSpot, _npcGoneSince) = (null, null, null, null, null);
            _npcMissed.Clear();
            DriveWalk.Forget(c);
            if (c.Runner.BodyBusy(w) is not null || c.HelloTooEarly)
                return true;
            if (c.Send(new NpcHelloAction(npc.Wid)) != SubmitStatus.Sent)
                return true;
            if (task != _dealTask || accept != _dealAccept)
                _hellos = 0;
            (_stage, _stageAt, _dealTask, _dealAccept) = (Stage.Hello, c.Now, task, accept);
            c.Log.Info($"Задания: {what} — говорю с {name}");
            return true;
        }

        // Отложено (не дойти, NPC не принял, не подойти), а других дел нет — план взял шаг «последним»: не идём заново, ждём срока
        if (Later(c, DeferKey(task, accept)))
        {
            (_highSince, Status) = (null, $"задания: {what} — отложено");
            return false;
        }

        // Под (над) NPC, а он на другом этаже (помост, балкон) — водитель ведёт на его пол; на том же (вершина скалы над нами) —
        // подождать (идём по лестнице, падаем), потом отложить: другие задания не ждут
        // Поход прервали (лечили пати, бой) — водитель ещё не сказал, дойти ли: снова поход
        var interrupted = _npcDrive is { Interrupted: true };
        if (npc is not null && npc.Offset.WithinOnFoot(Reach.Npc, NpcStop) && !interrupted && !DiveTo(c, npc)
            && (w.Host.Flying == true || _npcDrive is { } drove && !c.Mine.Contains(drove)
                || !Reach.OtherFloor(c.Land, w.Host.Position, npc.Position)))
        {
            // Поход ещё идёт (ныряем к NPC на дне, спускаемся) — ждём водителя, срок — с его конца
            if (_npcDrive is { } going && c.Mine.Contains(going))
            {
                _highSince = null;
                _npcDriveSince ??= c.Now;
                if (c.Now - _npcDriveSince < NpcDriveWait)
                    return true;
                _npcDriveSince = null;
                return DeferNpc(c, task, accept, what, $"{name} {(npc.Offset.Vertical > 0 ? "выше" : "ниже")} на {Math.Abs(npc.Offset.Vertical):0} м — "
                                                       + $"не добрался за {NpcDriveWait.TotalSeconds:0} с");
            }
            _npcDriveSince = null;
            _highSince ??= c.Now;
            if (c.Now - _highSince >= HighNpcWait)
            {
                _highSince = null;
                return DeferNpc(c, task, accept, what,
                    $"{name} {(npc.Offset.Vertical > 0 ? "выше" : "ниже")} на {Math.Abs(npc.Offset.Vertical):0} м — не подойти, чтобы заговорить");
            }
            return true;
        }
        (_highSince, _npcDriveSince) = (null, null);

        // NPC видно, а в справочнике он на другой карте: её мест здесь нет
        if (npc is not null && map is not null)
            (spots, map) = ([], null);
        // В группе места кончились (не вышло у меня или у других)
        if (_task is not null && shared is null && spots.Count > 0 && spots.All(missed.ContainsKey))
            return DeferNpc(c, task, accept, what, NoSpots(name, missed));
        var point = npc?.Position ?? (spots.Count == 0 ? null : shared ?? Spot(c, npcTid, spots, map, what));
        if (point is null)
            return StopOrStuck(c, DeferKey(task, accept), $"Не знаю, где {name} ({what}) — останавливаюсь", $"не знаю, где {name}");
        // Водитель сказал «не дойти» пешком (пути нет, а полётника нет; или застрял) — не начинаем поход заново каждый ход: взять или
        // сдать — откладываем на RetryAfter (в группе это «не может»). Место забываем: через RetryAfter — попытка заново.
        // Не вышло лётом (не взлетел) — следующий поход решит «Использовать полёт», обычно пешком
        if (_npcFailed is { } failed && failed.HorizontalDistanceTo(point.Value) <= NpcFailedNear)
        {
            _npcFailed = null;
            _unreachable.Remove(failed);
            if (spots.Count > 1)
                return NextSpot(c, npcTid, spots, npc is null ? point.Value : shared ?? Nearest(spots, point.Value), "не дойти", name, what)
                       is not { } no || DeferNpc(c, task, accept, what, no);
            return DeferNpc(c, task, accept, what, $"не дойти до {name}");
        }
        // Пришли, а NPC здесь нет — к другому его месту
        if (npc is null && spots.Count > 1 && map is null && w.Host.Position.HorizontalDistanceTo(point.Value) <= NpcFailedNear)
        {
            if (c.Now - (_npcGoneSince ??= c.Now) >= NpcGoneWait)
            {
                _npcGoneSince = null;
                return NextSpot(c, npcTid, spots, point.Value, "на месте нет", name, what) is not { } no || DeferNpc(c, task, accept, what, no);
            }
        }
        else
            _npcGoneSince = null;
        var walking = DriveWalk.To(c, point.Value, new DriveOptions { Reach = Reach.NpcApproach, Near = point, What = name, Map = map });
        // Тело занято (каст ещё идёт) — помним прерванный
        _npcDrive = c.Mine.OfType<DriveAction>().FirstOrDefault() ?? (interrupted ? _npcDrive : null);
        return walking;
    }

    private static Position Nearest(IReadOnlyList<Position> points, Position to) => points.OrderBy(p => p.HorizontalDistanceTo(to)).First();

    // Быстрейшее из мест NPC — по времени пути, которое считает автопуть
    private static Position Quickest(BrainContext c, IReadOnlyList<Position> spots, string what, Position? from = null)
    {
        var (at, seconds) = c.Teleport.Quickest(c, spots, from);
        c.Log.Info($"Задания: {what} — мест у NPC {spots.Count}, быстрее всего в {at.HorizontalDistanceTo(from ?? c.World.Host.Position):0} м {(from is null ? "отсюда" : "от места, где изготовили камни")}: ~{seconds:0} с");
        return at;
    }

    // Место NPC, к которому идём: выбранное, пока идём; иначе быстрейшее (на другой карте время не посчитать — ближайшее по прямой)
    private Position Spot(BrainContext c, uint tid, IReadOnlyList<Position> spots, int? map, string what)
    {
        if (_npcSpot?.Tid != tid)
            _npcMissed.Clear();
        var at = _npcSpot is { } was && was.Tid == tid && c.Now - was.Asked <= SpotForget && !_npcMissed.ContainsKey(was.At) && spots.Contains(was.At) ? was.At
            : spots.Where(s => !_npcMissed.ContainsKey(s)).ToList() is not { Count: > 0 } left ? spots[0]
            : left.Count == 1 ? left[0]
            : map is null ? Quickest(c, left, what) : Nearest(left, c.World.Host.Position);
        _npcSpot = (tid, at, c.Now);
        return at;
    }

    // Мест у NPC шага несколько, выбора ещё нет, а кому-то сначала добывать камни: выбирать рано — выберем, когда готовы у всех, и от того
    // места, где их сделает последний. Застрял или отложил — его шаг не «готов», не ждём
    private bool StonesAwaited(BrainContext c, TeamTask task, IReadOnlyList<QuestFacts> members)
    {
        if (task.SpotOf(task.Step.Npc).At is not null || Places(c, [task.Step.Npc]) is not { Map: null, Points.Count: > 1 })
            return false;
        foreach (var m in members)
            if (m.Steps.FirstOrDefault(s => s.Ready && s.Root == task.Step.Root && TeamStep.Compare(s, task.Step) == 0)?.Stones is { } at)
                (_stonesWait, _stonesFrom) = (m.Nick, (task.Since, at));
        return _stonesWait is not null;
    }

    // Место NPC в шаге группы: выбранное; ещё нет — выбрать из тех, где не пробовали. NPC не тот, что у владельца шага (свой вариант
    // задания), — ближайшее к месту группы: не разойтись по городам. null — мест не знаем, они на другой карте или кончились
    private Position? TeamSpotOf(BrainContext c, ref TeamTask task, uint tid, string what)
    {
        if (task.SpotOf(tid) is { At: { } known })
            return known;
        var missed = task.SpotOf(tid).Missed;
        if (Places(c, [tid]) is not { Map: null, Points: var all } || all.Where(p => !missed.ContainsKey(p)).ToList() is not { Count: > 0 } left)
            return null;
        task = _team!.Place(task, tid, left.Count == 1 ? left[0]
            : tid != task.Step.Npc && task.SpotOf(task.Step.Npc).At is { } group ? Nearest(left, group)
            : Quickest(c, left, what, _stonesFrom is { } from && from.Step == task.Since ? from.At : null));
        return task.SpotOf(tid).At;
    }

    // На этом месте NPC не вышло (в группе — ни у кого): дальше — другое место (null) или, если мест больше нет, причина
    private string? NextSpot(BrainContext c, uint tid, IReadOnlyList<Position> spots, Position at, string why, string name, string what)
    {
        IReadOnlyDictionary<Position, string> missed = _npcMissed;
        if (_task is not null)
            missed = (_task = _team!.Miss(_task, tid, at, why)).SpotOf(tid).Missed;
        else
            _npcMissed[at] = why;
        DriveWalk.Forget(c);
        _npcDrive = null;
        if (spots.All(missed.ContainsKey))
        {
            var all = NoSpots(name, missed);
            _npcSpot = null;
            _npcMissed.Clear();
            return all;
        }
        c.Log.Warning($"Задания: {what} — {name}: {why}, иду к другому его месту");
        return null;
    }

    private static string NoSpots(string name, IReadOnlyDictionary<Position, string> missed)
        => $"{name}: пробовал все места ({missed.Count}) — {string.Join(", ", missed.Values.Distinct())}";

    // NPC под водой под нами, а похода к нему не было (остались над ним после откладки, пришли по другому делу) — поход: водитель нырнёт
    private bool DiveTo(BrainContext c, NpcInfo npc)
        => _npcDrive is null && c.World.Host.Flying != true && c.Land.WaterSurface(npc.Position.X, npc.Position.Y) is { } surface
           && surface - npc.Position.Height > Reach.NpcApproach;

    // К NPC не подойти — взять или сдать откладываем на RetryAfter (в группе это «не может»), делаем другие; других нет — план возьмёт
    // этот шаг «последним» и будет ждать срока
    private bool DeferNpc(BrainContext c, int task, bool accept, string what, string why)
    {
        if (ChainOf(task) is not null)
            return CircleFail(c, why);
        _npcDrive = null;
        DriveWalk.Forget(c);
        c.Log.Warning($"Задания: {what} — {why} — делаю другие");
        var key = DeferKey(task, accept);
        (_later[key], _plan) = (new Hold(NameOf(c, key), why, c.Now + RetryAfter), null);
        return true;
    }

    // Что откладывать у шага «к NPC»: взять — предложение (подзадание выдаёт тот же NPC, что и его родитель), сдать — само задание
    private int DeferKey(int task, bool accept)
        => accept && _options.FirstOrDefault(o => o.Value.Id == task) is { Value: not null } option ? option.Key : task;

    // Перед сдачей — место под награду: хватает — null (сдаём). Нет — просим банк и продажу освободить (RoomWanted) и ждём их;
    // всё равно нет — откладываем на RetryAfter (в группе это роль «не может»: остальные досдают), в Telegram
    private bool? Room(BrainContext c, QuestInfo quest)
    {
        var w = c.World;
        var need = RewardSlots(c, quest);
        var free = w.InventorySlots - w.Inventory.Count;
        if (w.InventorySlots <= 0 || free >= need)
        {
            _roomWait = null;
            return null;
        }
        // Отложено, а других дел нет (шаг взят «последним») — не ждём заново
        if (Later(c, quest.Id))
        {
            Status = $"задания: {QuestPlanner.Title(quest)} — {NoRoom}";
            return false;
        }
        if (_roomWait is not { } wait || wait.Quest != quest.Id)
        {
            _roomWait = wait = (quest.Id, c.Now);
            c.Log.Info($"Задания: {QuestPlanner.Title(quest)} — под награду нужно свободных ячеек {need}, есть {free}: освобождаю (банк, продажа)");
        }
        c.RoomWanted = need;
        var waited = c.Now - wait.Since;
        if (waited < RoomWait || c.InMiddle is not null && waited < RoomLimit)
        {
            Status = $"задания: освобождаю место в сумке под награду ({free} из {need})";
            return true;
        }

        _roomWait = null;
        c.RoomWanted = 0;
        if (ChainOf(quest.Id) is not null)
            return CircleFail(c, NoRoom);
        _later[quest.Id] = new Hold(quest.Name, NoRoom, c.Now + RetryAfter);
        c.Alarm("bag-room", $"Задание {QuestPlanner.Title(quest)}: {NoRoom} (нужно {need}, свободно {free}) — отложил на {RetryAfter.TotalMinutes:0} мин");
        return false;
    }

    // Сколько ячеек займёт награда: вещи варианта, который возьмём (как RewardChoice), кроме тех, что лягут в неполную стопку
    // в сумке; награды не знаем — одна
    private int RewardSlots(BrainContext c, QuestInfo quest)
    {
        if (quest.RewardChoices is not { } choices)
            return 1;
        if (choices.Count == 0)
            return 0;
        var choice = choices.Count > 1 && _guide.Gear is { } gear
            ? QuestRewards.Pick(choices, c.World.Host.Class, gear, _guide.RewardGear, c.Settings.Quests.StoneNames).Choice
            : 0;
        return choices[choice].Count(r => !c.World.Inventory.Any(i => i.Tid == r.Tid && i.MaxCount - i.Count >= r.Count));
    }

    // Награда на выбор (с 0) по классу перса — с причиной в лог; выбора нет или вещи не читаем — первая
    private int RewardChoice(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        if (quests.FirstOrDefault(q => q.Id == _dealTask) is not { } quest || quest.RewardChoices is not { Count: > 1 } choices)
            return 0;
        // Круг обменов: что выбрал игрок в строке
        if (ChainOf(quest.Id)?.RewardPick(c.World.Host.Name, c.World.Host.Level, _queueOf?.State.Picks ?? [], Card) is { Id: not 0 and var tid }
            && choices.ToList().FindIndex(choice => choice.Any(r => r.Tid == tid)) is >= 0 and var picked)
        {
            c.Log.Info($"Задания: «{quest.Name}» — награда {picked + 1} из {choices.Count}: выбрал игрок");
            return picked;
        }
        if (_guide.Gear is not { } gear)
            return 0;
        var (choice, why) = QuestRewards.Pick(choices, c.World.Host.Class, gear, _guide.RewardGear, c.Settings.Quests.StoneNames);
        c.Log.Info($"Задания: «{quest.Name}» — награда {choice + 1} из {choices.Count}: {why}");
        return choice;
    }

    // Разговор начат: подождать окно → взять или сдать → дождаться списка → закрыть окно
    private bool Dialog(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        if (_stage == Stage.After)
            return After(c);

        if (_stage == Stage.Hello)
        {
            Status = "задания: говорю с NPC";
            // Сервер ставит «привет» в очередь за шагами перса (после бега ответ запаздывает), окно открывает его ответ; просьба
            // до ответа уходит прошлому собеседнику («Служба недоступна»). Окно открылось — сразу; не открылось за DealWait (после
            // перезахода ответ запаздывает) — «привет» ещё раз, не попытка сделки (NpcDeal.HelloTries раза; дальше — как есть)
            var open = c.World.NpcDialogOpen;
            if (open != true && c.Now - _stageAt < (open is null ? DialogWait : DealWait))
                return true;
            if (open == false && ++_hellos < NpcDeal.HelloTries)
            {
                c.Log.Warning($"Задание {_dealTask}: окно NPC не открылось — «привет» ещё раз");
                _stage = Stage.Idle;
                return true;
            }
            _hellos = 0;
            // Пока здоровались, игрок выбрал другой вариант — берём его, а не прежний
            var asked = DeferKey(_dealTask, _dealAccept);
            if (asked != _dealTask && _queueRun is { } run && Card(asked)?.Quest is { } parent
                && QuestChoices.Option(parent, QuestChoices.Made(run.Queue.State.Picks, c.World.Host.Name, _chosen), Card, c.World.Host.Class, c.World.Host.Level) is { } now
                && now.Id != _dealTask)
            {
                c.Log.Info($"Задания: выбран другой вариант — {QuestPlanner.Title(now)}");
                c.Send(new NpcDialogCloseAction());
                (_stage, _plan) = (Stage.Idle, null);
                return true;
            }
            _dealBefore = (c.World.Host.Money, RewardsHave(c, _dealTask));
            // Записываем до просьбы: окно закроют сразу после неё — второй раз не заплатим
            var (nick, paidKey) = (c.World.Host.Name, DeferKey(_dealTask, accept: true));
            var once = _dealAccept && _queueRun is not null && ChainOf(_dealTask) is null;
            _dealOnce = once && AskOnce(_dealTask);
            _dealPaid = once && !_dealOnce && Card(paidKey)?.CanRedo == true && (Costs(paidKey) || Costs(_dealTask));
            if (_dealOnce || _dealPaid)
                _queueRun!.Queue.MarkAsked(nick, paidKey, done: false);
            var sent = c.Send(_dealAccept ? new NpcAcceptTaskAction(_dealTask) : new NpcReturnTaskAction(_dealTask, RewardChoice(c, quests)));
            // Вызов не удался — мог и дойти: тоже считаем просьбой
            if (sent is not (SubmitStatus.Sent or SubmitStatus.Failed))
            {
                if (_dealOnce || _dealPaid)
                    _queueRun!.Queue.MarkAsked(nick, paidKey, done: null);
                (_dealOnce, _dealPaid) = (false, false);
            }
            if (_dealOnce)
                _journalItems[paidKey] = ItemsHave(c, _dealTask);
            (_stage, _stageAt) = (Stage.Deal, c.Now);
            return true;
        }

        // Берём вариант «одно из» — учёт по родителю; в журнале он сам (взят и другой вариант — игроком) — взято
        var key = DeferKey(_dealTask, _dealAccept);
        // Круг обменов: засчитано, когда сменился предмет; в журнале остаётся только награда на выбор
        var chain = ChainOf(_dealTask);
        var has = quests.Any(q => q.Id == _dealTask || q.Id == key) && chain?.IsFinal(_dealTask) != false;
        var instant = _dealAccept && !has && (chain is not null ? _circleAt is { } from && chain.Passed(from, c.World.QuestItems, quests, c.World.Host.Level) : Paid(c, _dealTask) || c.Now - _stageAt >= DialogWait && DoneOnTake(c, _dealTask, key));
        var done = _dealAccept ? has || instant : !has;
        Status = _dealAccept ? $"задания: беру {_dealTask}" : $"задания: сдаю {_dealTask}";
        if (!done && c.Now - _stageAt < DealWait)
            return true;

        // В журнале не появилось — не взято и не заплачено: просим ещё, как обычно
        if (!done && _dealPaid)
            _queueRun?.Queue.MarkAsked(c.World.Host.Name, key, done: null);

        if (done)
        {
            c.Log.Info(instant ? $"Задание {_dealTask} выполнено сразу при взятии"
                : _dealAccept ? $"Взял задание {Title(quests, _dealTask)}" : $"Сдал задание {_dealTask}");
            _tries = 0;
            (_offers, _plan) = (null, null);
            // Мелькнёт в журнале и пропадёт, пока идёт разговор, — QueueTick увидит, что оно там было
            if (_dealAccept && has && chain is null && (_dealOnce || ByJournal(key, c.World.QuestsDone is null)))
                (_journalSeen[key], _journalPart[key]) = (null, _dealTask);
            else if (_dealOnce || _dealPaid)
                _queueRun?.Queue.MarkAsked(c.World.Host.Name, key, done: true);
            if (instant || !_dealAccept)
                HandedIn(quests, key, c.Now);
            if (!_dealAccept && _guide.Scripts?.TryGetValue(_dealTask, out var script) == true && script.After.Count > 0)
            {
                // Окно не закрываем: шаги — у того же NPC
                var problems = new List<string>();
                _steps.Clear();
                foreach (var step in QuestStepKinds.ParseAll(script.After, problems))
                    _steps.Enqueue(step);
                foreach (var problem in problems)
                    c.Log.Warning($"Скрипт задания {_dealTask}: {problem} — пропускаю");
                (_stage, _stageAt) = (Stage.After, c.Now);
                return true;
            }
        }
        else if (_dealOnce)
        {
            // Не видно, прошло ли, — строка «застряла» (QueueTick), ещё раз не просим
            (_tries, _offers, _plan) = (0, null, null);
        }
        else if (++_tries >= DealTries)
        {
            c.Send(new NpcDialogCloseAction());
            _stage = Stage.Idle;
            _tries = 0;
            if (chain is not null)
                return CircleFail(c, c.Executor.Control.Calls.QuestChecks([_dealTask]) is { Ok: true, Values: { Count: 1 } codes } && _dealAccept && QuestRefusals.Text(codes[0], Card(_dealTask)) is { } no
                    ? no : $"NPC не {(_dealAccept ? "дал" : "принял")} {DealTries} раза");
            if (!_dealAccept && _reached.Remove(_dealTask))
            {
                // «Дойти до места»: NPC не принял — на месте не засчитали; вернёмся туда, но не сразу
                c.Log.Warning($"Задание {Title(quests, _dealTask)}: NPC не принимает — до места не засчитано, вернусь туда позже");
                _later[_dealTask] = new Hold(NameOf(c, _dealTask), "NPC не принял «дошёл до места»", c.Now + RetryAfter);
                _plan = null;
                return true;
            }
            if (_dealAccept)
            {
                c.Log.Warning($"NPC не даёт задание {_dealTask} ({DealTries} раза) — пропускаю его");
                Refuse(c, _dealTask, $"NPC не дал {DealTries} раза");
                _offers = null;
                return true;
            }
            // Сдачу не принимает — не стоим: задание в «не брать» (в настройки персонажа — через окно), до конца запуска не трогаем, дальше другие.
            // Из очереди — только «застряла»: повтор через 5 мин
            var name = NameOf(c, _dealTask).Trim();
            if (QueueLinkOf(c, _dealTask) is { } link)
            {
                var why = $"NPC не принимает сдачу ({DealTries} раза)";
                _blocked[_dealTask] = new Hold(name, why, null);
                // В группе остальные досдают: строка застряла у всех, когда сдавать больше некому (TurnInRefused)
                if (_queueRun!.Group.Length > 0)
                {
                    c.Log.Warning($"Группа {_queueRun.Group}: {ShownTitle(link)} — мне {why}, остальные досдают");
                    _turnInRefused[_dealTask] = (link, why);
                    _plan = null;
                }
                else
                    Stuck(c, link, why);
                return true;
            }
            _blocked[_dealTask] = new Hold(name, $"NPC не принимает сдачу ({DealTries} раза) — в «не брать»", null);
            _plan = null;
            if (name.Length > 0)
                _guide.Orders.NeverTake?.Invoke(name);
            c.Alarm($"quest-turn-in-{_dealTask}",
                $"NPC не принимает задание {Title(quests, _dealTask)} ({DealTries} раза) — {(name.Length > 0 ? "в «не брать», " : "")}иду к другим заданиям");
            return true;
        }
        else
        {
            c.Log.Warning($"Задание {_dealTask}: NPC не {(_dealAccept ? "дал" : "принял")} — попробую ещё раз");
        }

        c.Send(new NpcDialogCloseAction());
        _stage = Stage.Idle;
        return true;
    }

    // После сдачи, в том же разговоре: шаги скрипта по порядку; кончились — закрыть окно
    private bool After(BrainContext c)
    {
        Status = $"задания: после сдачи {_dealTask}{(_steps.Count > 0 ? $" — {_steps.Peek().Title}" : "")}";
        if (c.Now - _stageAt < RewardWait)
            return true;

        while (_steps.Count > 0)
        {
            if (_steps.Peek().Tick(c, _dealTask) == QuestStepState.Running)
                return true;
            _steps.Dequeue();
        }

        c.Send(new NpcDialogCloseAction());
        _stage = Stage.Idle;
        return true;
    }

    // Счёт цели по мобу: с него падает предмет — сколько их в сумке заданий; иначе — сколько убито. И сколько нужно
    private static int Count(WorldState w, QuestTarget mob) => mob.DropItem != 0 ? w.QuestItemCount(mob.DropItem) : mob.Done ?? 0;

    private static int Need(QuestTarget mob) => mob.DropItem != 0 ? mob.DropNeed : mob.Need;

    /// <summary>
    /// Цель по мобу задания <paramref name="quest"/> выполнена: набрано сколько нужно. Цель без числа (×0, «убейте как можно больше за
    /// полчаса») у задания «убить» — как в игре: засчитана, когда у задания хоть по одной цели счёт больше нуля; с нулём NPC не примет.
    /// Своего убийства ей не нужно, если в задании есть цель с числом: её выполнение даст счёт (лишнего моба не ищем).
    /// </summary>
    internal static bool Enough(WorldState w, QuestInfo quest, QuestTarget mob)
        => Need(mob) > 0 ? Count(w, mob) >= Need(mob)
            : quest.Goal != QuestGoals.Kill || quest.Monsters.Any(m => Need(m) > 0 || Count(w, m) > 0);

    internal static string Progress(WorldState w, QuestTarget mob)
        => (mob.DropItem != 0 ? "предмет " : "") + (Need(mob) > 0 ? $"{Count(w, mob)}/{Need(mob)}" : $"{Count(w, mob)}");

    internal static string MobName(WorldState w, uint tid) =>
        w.Npcs.FirstOrDefault(n => n.Tid == tid)?.Name ?? $"моб {tid}";

    private static string Title(IReadOnlyList<QuestInfo> quests, int id) =>
        quests.FirstOrDefault(q => q.Id == id) is { } q ? $"{QuestPlanner.Title(q)}" : id.ToString();

    private static bool CanFly(BrainContext c) => c.World.HasFlyer != false && c.Runner.Capabilities.Has(Capability.FlyTo);

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        if (_stones.OnOutcome(c, outcome))
            return;
        if (outcome.Action is GatherAction gather)
            Dug(c, gather, outcome);
        // Водитель не довёл: место — больше не идём; ресурс, к которому шли, — не берём. Отказал полёт, а перс в воздухе — к цели
        // пойдём пешком (FlightChoice): не довёл ещё не он
        if (outcome is { Action: DriveAction drive, Status: ActionStatus.Rejected } && !c.Flight.GoesOn(drive))
        {
            _unreachable.Add(drive.Goal);
            if (ReferenceEquals(drive, _npcDrive) && (drive.Options.Air is null || c.Flight.NoWayOnFoot(c, drive.Goal, drive.Options.What)))
                _npcFailed = drive.Goal;
            // Не взлетел к ресурсу на уступе — как «ближе нельзя»: не берём до срока (без мест задание откладывается, а не стоп)
            if (c.World.GroundItems.FirstOrDefault(i => i.Id == _mineId) is { } mine && mine.Position == drive.Goal)
                if (drive.Options.Air is not null && _mineLift == mine.Id)
                    _farMines[mine.Id] = c.Now + RetryAfter;
                else
                    _badMines.Add(mine.Id);
        }
        if (outcome is { Action: DriveAction done, Status: ActionStatus.Confirmed }
            && c.World.GroundItems.FirstOrDefault(i => i.Id == _mineId) is { } reached && reached.Position == done.Goal)
        {
            _mineReached = reached.Id;
            // «Ближе нельзя», а ресурс и отсюда дальше дальности копания: пешком — новым походом туда же не дойти (раз в 10 с без конца)
            var within = c.World.Host.Flying == true ? reached.Offset.Direct <= Reach.Gather : reached.Offset.WithinOnFoot(Reach.Gather, NpcStop);
            if (outcome.Details.StartsWith(DriveRefusals.Nearest) && !within)
            {
                if (done.Options.Air is null && CanFly(c))
                    _mineLift = reached.Id;
                else
                    _farMines[reached.Id] = c.Now + RetryAfter;
            }
        }
        // К месту, где видели ресурс, не дойти или «ближе нельзя», а ресурса там не видно — его больше не берём: дальше места из
        // справочника (виденный рядом на модели — копаем как есть, это выше)
        // Отойти довели не до места — выбрать другое
        if (outcome is { Action: DriveAction away, Status: ActionStatus.Confirmed } && away.Goal == _retreat && outcome.Details.StartsWith(DriveRefusals.Nearest))
            _unreachable.Add(away.Goal);
        if (outcome.Action is DriveAction toSeen && _mineSeen is { } seen && seen.At == toSeen.Goal
            && (outcome.Status == ActionStatus.Rejected && !c.Flight.GoesOn(toSeen)
                || outcome.Status == ActionStatus.Confirmed && outcome.Details.StartsWith(DriveRefusals.Nearest) && c.World.GroundItems.All(i => i.Id != seen.Id)))
        {
            _badMines.Add(seen.Id);
            _mineSeen = null;
        }
    }

    // Итог копания: выкопали — счёт неудач с нуля. Не началось (напарник копает тот же, игра не приняла) — снова через DigRetry;
    // DigTries раз подряд — ресурс не берём DigBan (к другим ресурсам и местам, потом второй круг). Прервали (бой) — не попытка
    private void Dug(BrainContext c, GatherAction gather, ActionOutcome outcome)
    {
        var id = gather.Item.Id;
        if (outcome.Status == ActionStatus.Confirmed)
        {
            _digFails.Remove(id);
            (_digRetry, _digFailing, _guardedTime) = (null, null, null);
            return;
        }
        if (outcome.Status != ActionStatus.Rejected)
            return;
        _digFailing = _digFailing is { } f && f.Quest == _digQuest && c.Now - f.Last < DigLimit ? f with { Last = c.Now } : (_digQuest, c.Now, c.Now);
        var tries = _digFails[id] = _digFails.TryGetValue(id, out var t) ? t + 1 : 1;
        if (tries < DigTries)
        {
            _digRetry = (id, c.Now + DigRetry);
            c.Log.Info($"{gather.Item.Name}: {outcome.Details} — пробую снова через {DigRetry.TotalSeconds:0} с ({tries + 1}/{DigTries})");
            return;
        }
        _digFails.Remove(id);
        _digRetry = null;
        _digBanned[id] = c.Now + DigBan;
        c.Log.Warning($"{gather.Item.Name}: не копается {DigTries} раза подряд — к другим местам, к нему — через {DigBan.TotalMinutes:0} мин");
    }

    public void Reset()
    {
        _stage = Stage.Idle;
        _tries = 0;
        _steps.Clear();
        (_offers, _plan, _journal, _progress, _current) = (null, null, null, null, null);
        _options.Clear();
        _reached.Clear();
        _badMines.Clear();
        _digFails.Clear();
        _digBanned.Clear();
        _guardedMines.Clear();
        (_guardedTime, _nothingToDig, _retreat, _aside, _atEdge, _noWayOutUntil) = (null, 0, null, null, 0, default);
        (_digRetry, _digFailing, _digQuest) = (null, null, 0);
        _mineId = 0;
        _mineReached = 0;
        _mineLift = 0;
        _hellos = 0;
        _farMines.Clear();
        _mineSeen = null;
        _refusedWait = null;
        _refusedTold.Clear();
        _refused.Clear();
        _mobWid = 0;
        (_highSince, _npcDriveSince) = (null, null);
        (_npcDrive, _npcFailed, _npcSpot, _npcGoneSince) = (null, null, null, null);
        _npcMissed.Clear();
        _zoneWait = null;
        _roomWait = null;
        _later.Clear();
        (_rules, _report, _gameRefused) = (null, null, []);
        (_refusedCodes, _teamLine, _task, _mates, _facts, _groupWaits, _groupHolds, _hold, _trip, _learnTold) = (new Dictionary<int, uint>(), null, null, [], null, [], false, null, null, null);
        (_uncommonTold, _stonesWait, _stonesFrom) = (null, null, null);
        _cards.Clear();
        _credit.Clear();
        _struck.Clear();
        (_progressLine, _teamStepWas) = (null, null);
        _leadWait = null;
        _seenWindow = null;
        _skip.Clear();
        _visited.Clear();
        _empty = null;
        _unreachable.Clear();
        _blocked.Clear();
        _turnInRefused.Clear();
        (Status, _doing) = (null, null);
        _stones.Reset();
        _stoneJobs.Clear();
        _preparedWhy.Clear();
        QueueReset();
    }
}
