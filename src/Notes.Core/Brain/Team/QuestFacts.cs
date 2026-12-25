using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Quests;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain.Team;

/// <summary>
/// Первый шаг плана участника по заданию: вид, задание (<see cref="Title"/> — как в логе), ключ (<see cref="Root"/>: верхнее задание
/// цепочки; у подзаданий «одно из» — само подзадание, их делают по очереди), место (null — где угодно или не знаем), идёт ли лимит
/// времени взятого задания.
/// </summary>
public sealed record TeamStep(QuestStepKind Kind, int Quest, string Title, int Root, Position? At, bool Timed)
{
    /// <summary>
    /// Где задание в дереве верхнего: номер в подзаданиях родителя на каждом уровне (<see cref="QuestCard.PartPath"/>); пусто — само
    /// верхнее или карточки верхнего нет.
    /// </summary>
    public IReadOnlyList<int> Part { get; init; } = [];

    /// <summary>Бот может делать шаг сейчас (NPC и место знает, цель умеет, не отложено).</summary>
    public bool Ready { get; init; } = true;

    /// <summary>Мобы цели (tid), которых участнику ещё не хватает; у шагов не «убить» — пусто.</summary>
    public IReadOnlyList<int> Targets { get; init; } = [];

    /// <summary>Чего участнику не хватает по цели с мобов, со счётчиком: «Волк 3/5, предмет 1/4»; null — не «выполнить» или всё набрано.</summary>
    public string? Progress { get; init; }

    /// <summary>Номер карты места <see cref="At"/> (подземелье, основной мир); null — не знаем: на карте участника.</summary>
    public int? Map { get; init; }

    /// <summary>NPC (tid), к которому шаг «взять» или «сдать»; 0 — не к NPC.</summary>
    public uint Npc { get; init; }

    /// <summary>
    /// Для шага участнику сначала добыть камни подготовленного квеста: где они будут готовы; null — всё есть. Место NPC группа выбирает,
    /// когда готовы у всех, — оттуда.
    /// </summary>
    public Position? Stones { get; init; }

    /// <summary>Место задания в очереди группы (0 — верхняя строка); null — очереди нет.</summary>
    public int? Queue { get; init; }

    /// <summary>Каким по счёту звеном цепочки строки идёт задание (0 — первое): в строке раньше — самое раннее звено, отставший догоняет.</summary>
    public int Link { get; init; }

    /// <summary>
    /// Долгий шаг врозь (круг обменов, <see cref="Quests.ItemChain"/>): каждый ходит по своим делам сам, вместе — начало и награда. Пока он
    /// идёт, другого шага группа не начинает.
    /// </summary>
    public bool Apart { get; init; }

    /// <summary>Заранее не брать (дневное или с лимитом времени): у NPC «заодно» его не берут, только своей очередью.</summary>
    public bool Later { get; init; }

    public string What => Kind switch
    {
        _ when Apart => $"{Title}: каждый по своим томам",
        QuestStepKind.Take => $"взять {Title}",
        QuestStepKind.TurnIn => $"сдать {Title}",
        _ => $"выполнить {Title}",
    };

    /// <summary>Стадия: раньше другой — сначала подзадание раньше по дереву карточек (на любом уровне), потом взять → выполнить → сдать.</summary>
    public static int Compare(TeamStep a, TeamStep b) => QuestCard.PathOrder.Compare(a.Part, b.Part) is var order and not 0 ? order : a.Kind.CompareTo(b.Kind);
}

/// <summary>Моб рядом с участником: для «не бить того, кого бьёт свой» и «моб бьёт участника».</summary>
public sealed record TeamMob(uint Wid, int Tid, Position Position, uint Target);

/// <summary>
/// Что у участника с заданиями — для общего шага группы (<see cref="TeamPlanner"/>): кто он и где, первые шаги его плана по
/// порядку (готовые и нет), журнал (номера заданий), что игра не даёт и с каким кодом (<see cref="QuestRefusals"/>), что отложено или
/// не берётся (причина — та же, что в логе), что делает сейчас. Кладёт его бот заданий (<see cref="QuestBehavior"/>) каждый ход;
/// без бота — прикидка <see cref="Estimate"/> (страница группы при стоящих ботах, Probe).
/// </summary>
public sealed record QuestFacts(string Nick, DateTime Time, int Level, int? Class, Position Position, bool Alive, IReadOnlyList<TeamStep> Steps,
    IReadOnlyList<int> Journal, IReadOnlyDictionary<int, uint> Refused, IReadOnlyList<QuestHold> Held, string? Doing)
{
    // Глубже цепочки заданий не бывают
    private const int ParentDepth = 8;
    // Мобов рядом кладём не дальше
    private const float MobsRange = 60f;

    public uint Wid { get; init; }

    /// <summary>Номер карты, на которой участник (<see cref="Position"/> — в её координатах); null — не прочитана.</summary>
    public int? Map { get; init; }

    /// <summary>Кого он выбрал целью (0 — никого).</summary>
    public uint Target { get; init; }

    /// <summary>Какой ресурс задания он копает или к какому идёт (0 — никакой).</summary>
    public uint Digging { get; init; }

    /// <summary>Не копает из-за сильных мобов у ресурсов (<see cref="DangerZones.Strong"/>) — недавно.</summary>
    public bool Guarded { get; init; }

    /// <summary>Задание, для которого он не нашёл, что копать, за отведённое время — у ресурсов сильные мобы (0 — нет): отложил бы, но
    /// ждёт тех, кто ещё копает.</summary>
    public int NothingToDig { get; init; }

    /// <summary>Ключ шага группы, у места которого сильный моб, а он встал у края его зоны (0 — нет): для сбора он на месте.</summary>
    public int AtEdge { get; init; }

    /// <summary>
    /// У него идёт «подождать» (задание засчитается само — по времени или на месте): скоро будет что делать. Ожидание подготовленного
    /// квеста — не здесь, а шагом <see cref="QuestStepKind.Wait"/>: ждёт только его строка, другие идут.
    /// </summary>
    public bool Waits { get; init; }

    /// <summary>Ушёл по своему делу («занят: иду за банками»; <see cref="BrainContext.Errand"/>): группа ждёт его, как выпавшего.</summary>
    public string? Errand { get; init; }

    /// <summary>Пора учиться у учителя, и есть на что; null — нет.</summary>
    public LearnNeed? Learn { get; init; }

    /// <summary>Причина <see cref="Errand"/>: игра ещё грузит список заданий (вход в мир) — что у него сделано, он не знает.</summary>
    public const string Unread = "жду список заданий игры";

    /// <summary>Дерётся (у боя идёт бой): ведущий охоты не уходит от него искать дальше.</summary>
    public bool Fighting { get; init; }

    /// <summary>Его бот воскрешает погибших («Воскрешать» включено); null — не знаем (прикидка без бота).</summary>
    public bool? Revives { get; init; }

    /// <summary>По очереди сдаёт всё готовое (набралось 5, <see cref="QuestPlan.Flushing"/>): группа идёт сдавать.</summary>
    public bool Flushing { get; init; }

    /// <summary>
    /// Строки очереди группы (задание строки), в которых ему ещё есть что делать: строка закрывается, когда её не держит никто. Кому
    /// задание не подходит (класс, уровень, уже сдано), тот строку не держит.
    /// </summary>
    public IReadOnlyCollection<int> Rows { get; init; } = [];

    /// <summary>
    /// Строки очереди группы, которые он держит: место строки → его первое несделанное звено (номер в цепочке строки и задание) — по
    /// нему группа дотягивает отставшего; null — не знаем (прикидка без бота).
    /// </summary>
    public IReadOnlyDictionary<int, (int Link, int Quest)>? Links { get; init; }

    /// <summary>
    /// Строки очереди группы, где он не выбрал ветку развилки или вариант «одно из»: место строки → «ждёт выбора игрока: Ник — X или Y».
    /// Строку он держит, группа её откладывает, пока игрок не выберет. Выбирать не из чего (ни один вариант не подходит) — «Ник: почему».
    /// </summary>
    public IReadOnlyDictionary<int, string> Choices { get; init; } = new Dictionary<int, string>();

    /// <summary>Круг обменов в очереди группы: часть, на которой он, и сколько наград сдал в этот запуск; null — не делает (помогает, не может).</summary>
    public (Quests.ItemChainStage Stage, int Round)? Circle { get; init; }

    /// <summary>По какой правке очереди игроком посчитаны места (<see cref="QuestQueueState.Edits"/>); null — не знаем.</summary>
    public int? Edits { get; init; }

    /// <summary>Строки очереди (номера заданий по порядку), по которым посчитаны места <see cref="TeamStep.Queue"/>; null — не знаем.</summary>
    public IReadOnlyList<int>? RowIds { get; init; }

    /// <summary>
    /// Те же факты с местами по строкам <paramref name="rows"/> (очередь сейчас): окна считают места в разное время, и после закрытой или
    /// перенесённой строки у одного место 1 — это уже другая строка. Строки больше нет — нет и её шагов.
    /// </summary>
    public QuestFacts InRows(IReadOnlyList<int> rows)
    {
        if (RowIds is not { } was || was.SequenceEqual(rows))
            return this;
        var now = was.Select((id, i) => (Was: i, Now: rows.ToList().IndexOf(id))).Where(x => x.Now >= 0).ToDictionary(x => x.Was, x => x.Now);
        return this with
        {
            RowIds = rows,
            Steps = Steps.Where(s => s.Queue is not { } q || now.ContainsKey(q)).Select(s => s.Queue is { } q ? s with { Queue = now[q] } : s).ToList(),
            Links = Links?.Where(l => now.ContainsKey(l.Key)).ToDictionary(l => now[l.Key], l => l.Value),
            Choices = Choices.Where(c => now.ContainsKey(c.Key)).ToDictionary(c => now[c.Key], c => c.Value),
        };
    }

    /// <summary>
    /// Задания, которые игра ему не даст никогда, хотя по коду не видно (культивация: ступень не ниже нужной, <see cref="QuestRefusals.Never"/>).
    /// </summary>
    public IReadOnlyCollection<int> Never { get; init; } = [];

    /// <summary>Игра ответила <paramref name="code"/> на задание <paramref name="quest"/> — не даст никогда: он помогает, строку не держит.</summary>
    public bool NeverFor(int quest, uint code) => QuestRefusals.Never(code) || Never.Contains(quest);

    /// <summary>Живые мобы в <see cref="MobsRange"/> м от него.</summary>
    public IReadOnlyList<TeamMob> Mobs { get; init; } = [];

    /// <summary>
    /// Прикидка по очереди группы (бот стоит, а план — по прежним правилам): шагам — место в очереди (<paramref name="places"/>, по
    /// заданию или его верхнему); не из очереди бот ничего не делает и не сдаёт — таких шагов нет.
    /// </summary>
    public QuestFacts ByQueue(IReadOnlyDictionary<int, (int Row, int Link)> places)
        => this with
        {
            Steps = Steps.Select(s => places.TryGetValue(s.Quest, out var p) || places.TryGetValue(s.Root, out p) ? s with { Queue = p.Row, Link = p.Link } : null)
                .OfType<TeamStep>().ToList(),
        };

    /// <summary>
    /// Прикидка без бота по очереди группы (<paramref name="queue"/>), как сделает его бот: к предложениям (<paramref name="offers"/>,
    /// «Доступные» игры) — первые несделанные звенья строк, которых там нет (бот спрашивает игру и про них), «не брать» звенья очереди
    /// не отсеивает, места шагов — по очереди (<see cref="ByQueue"/>). null — журнал не читали.
    /// </summary>
    public static QuestFacts? EstimateByQueue(WorldState w, IEnumerable<QuestInfo> offers, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, QuestSettings rules, QuestQueue queue, QuestChains? chains,
        IReadOnlyList<PreparedQuest>? prepared = null)
    {
        if (w.Quests is not { } taken)
            return null;
        var done = (w.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).ToHashSet();
        var have = new HashSet<int>(done.Concat(taken.Select(q => q.Id)));
        var chosen = QuestChoices.Chosen(queue.State.Picks, w.Host.Name, have);
        var made = QuestChoices.Made(queue.State.Picks, w.Host.Name, have);
        // «Одно из» без выбора бот не берёт
        bool Decided(QuestInfo q) => q.Options.Count == 0 || QuestChoices.Option(q, made, card, w.Host.Class, w.Host.Level) is not null;
        var links = QuestQueue.LinksOf(chains, w.Host.Class, chosen, PreparedQuests.Links(prepared ?? [], taken, w.Host.Level, w.QuestItems));
        var given = offers.Where(Decided).ToList();
        var next = queue.State.Rows.Select(r => links(r).FirstOrDefault(id => !done.Contains(id) && chains?.CanReach(id, w.Host.Class, done) != false)).Where(id => id != 0 && !have.Contains(id))
            .Where(id => given.All(o => o.Id != id)).Select(id => card(id)?.Quest).OfType<QuestInfo>().Where(q => q.GiverNpc != 0 && Decided(q));
        var named = queue.State.Rows.SelectMany(links).Select(id => card(id)?.Quest.Name).OfType<string>().ToList();
        var mine = new QuestSettings { SkipNames = rules.SkipNames.Where(n => !named.Any(q => string.Equals(q.Trim(), n.Trim(), StringComparison.OrdinalIgnoreCase))).ToList() };
        var at = QuestQueue.Places(queue.State.Rows, links).ToDictionary(p => p.Key, p => p.Value);
        for (var i = 0; i < queue.State.Rows.Count; i++)
            if (prepared?.FirstOrDefault(q => q.Has(queue.State.Rows[i].Id)) is { } quest)
                foreach (var id in quest.Ids)
                    at[id] = (i, 0);
        return Estimate(w, given.Concat(next), card, places, mine, prepared: prepared)?.ByQueue(at);
    }

    /// <summary>Шаг участника по ключу задания: самая ранняя стадия среди его первых шагов; нет — null.</summary>
    public TeamStep? StepOf(int root)
    {
        TeamStep? best = null;
        foreach (var s in Steps)
            if (s.Root == root && (best is null || TeamStep.Compare(s, best) < 0))
                best = s;
        return best;
    }

    /// <summary>
    /// Первые шаги плана по заданиям. Отдать предметы подготовленного квеста — одна стадия «сдать», лежат они уже в сумке или их ещё
    /// добывать: каждый добывает себе сам, общего похода и сбора ради этого нет.
    /// </summary>
    public static IReadOnlyList<QuestPlanStep> Firsts(QuestPlan plan, IReadOnlyList<PreparedQuest> prepared, IReadOnlyList<QuestInfo> journal)
        => plan.Steps.GroupBy(s => s.Quest.Id).Select(g => g.First() is { Kind: QuestStepKind.Do } first && PreparedQuests.Of(prepared, first.Quest, journal) is not null
            ? g.FirstOrDefault(s => s.Kind == QuestStepKind.TurnIn) ?? first : g.First()).ToList();

    /// <summary>
    /// Подготовленные квесты — под общим номером (<see cref="PreparedQuest.Common"/>): варианты участников разных уровней — одно дело.
    /// Уровень не для квеста (мал или перерос) или сегодня уже сделал — «никогда»: помогает, строку не держит. Вариантов у участника два,
    /// а один сейчас не сделать — делаем другой.
    /// </summary>
    private QuestFacts Common(IReadOnlyList<PreparedQuest> prepared)
    {
        var facts = this;
        foreach (var quest in prepared)
        {
            var (ids, key) = (quest.Ids.ToHashSet(), quest.Common);
            // Круг обменов: у каждого свой том, а дело одно
            if (quest.Chain is not null)
            {
                facts = facts with { Steps = facts.Steps.Select(s => ids.Contains(s.Root) ? s with { Root = key, Link = 0, Apart = true } : s).ToList() };
                continue;
            }
            var taken = Journal.Any(ids.Contains);
            uint? code = taken ? null
                : quest.VariantAt(Level)?.IdAt(Level) is not { } mine ? Level < quest.Variants.Min(v => v.From) ? 7u : 8u
                : Refused.TryGetValue(mine, out var no) ? no : null;
            var helps = code is { } c && (quest.VariantAt(Level) is null || QuestRefusals.NotToday(c));
            bool Live(TeamStep s) => s.Ready || s.Kind == QuestStepKind.Wait;
            var live = Steps.Any(s => ids.Contains(s.Root) && Live(s));
            var refused = facts.Refused.Where(r => !ids.Contains(r.Key)).ToDictionary(r => r.Key, r => r.Value);
            if (code is { } known)
                refused[key] = known;
            facts = facts with
            {
                Steps = facts.Steps.Where(s => !ids.Contains(s.Root) || !helps && (!live || Live(s)))
                    .Select(s => ids.Contains(s.Root) ? s with { Root = key, Link = 0 } : s).ToList(),
                Journal = taken ? facts.Journal.Append(key).Distinct().ToList() : facts.Journal,
                Refused = refused,
                Held = facts.Held.Where(h => !ids.Contains(h.Id) || !helps && !live).Select(h => ids.Contains(h.Id) ? h with { Id = key } : h).ToList(),
                Never = helps ? facts.Never.Append(key).ToList() : facts.Never,
            };
        }
        return facts;
    }

    /// <summary>
    /// Факты со снимка <paramref name="w"/>: <paramref name="firsts"/> — первые шаги плана по заданиям (по порядку плана),
    /// <paramref name="ready"/> — можно ли делать шаг сейчас, <paramref name="card"/> — карточка задания (порядок подзаданий; null — не знаем).
    /// </summary>
    /// <param name="queue">Место задания в очереди группы: строка и звено (null — не из очереди); null — очереди нет.</param>
    /// <param name="prepared">Подготовленные квесты: их варианты — одно дело под общим номером.</param>
    /// <param name="stones">Где будут готовы камни, без которых шаг не сделать; null — всё есть.</param>
    public static QuestFacts Of(WorldState w, IEnumerable<QuestPlanStep> firsts, Func<QuestPlanStep, bool> ready, IReadOnlyDictionary<int, uint> refused,
        IReadOnlyList<QuestHold> held, Func<int, QuestCard?> card, string? doing,
        Func<QuestInfo, (int Row, int Link)?>? queue = null, IReadOnlyList<PreparedQuest>? prepared = null,
        Func<QuestPlanStep, Position?>? stones = null)
    {
        var journal = w.Quests ?? [];
        // Ключ и путь подзадания по дереву: поднимаемся к верхнему; подзадание «одно из» — отдельный ключ (путь — от него)
        (int Root, IReadOnlyList<int> Part) KeyOf(QuestInfo q)
        {
            var (part, below) = (q, q);
            for (var depth = 0; q.ParentId != 0 && depth < ParentDepth && journal.FirstOrDefault(p => p.Id == q.ParentId) is { } parent; depth++)
                (below, q) = (q, parent);
            if (below.Id == q.Id || card(q.Id) is not { } top)
                return (q.Id, []);
            var root = top.Quest.Options.Count > 0 ? below.Id : q.Id;
            return (root, QuestCard.PartPath(card, root, part));
        }

        var plan = firsts.ToList();
        bool Own(QuestPlanStep s) => PreparedQuests.Of(prepared ?? [], s.Quest, journal) is not null;
        var steps = plan.Where(s => s.Kind != QuestStepKind.Wait || Own(s)).Select(s =>
        {
            var (root, part) = KeyOf(s.Quest);
            var left = s.Kind == QuestStepKind.Do ? s.Quest.Monsters.Where(m => !QuestBehavior.Enough(w, s.Quest, m)).ToList() : [];
            // Собрать: сумка заданий плюс обычная — как в игре
            var items = s.Kind == QuestStepKind.Do ? s.Quest.Items.Where(i => i.Need > 0 && w.QuestItemHave(i) < i.Need).ToList() : [];
            var place = queue?.Invoke(s.Quest);
            return new TeamStep(s.Kind, s.Quest.Id, QuestPlanner.Title(s.Quest), root, s.Place?.At,
                journal.Any(q => q.Id == s.Quest.Id) && (s.Quest.TimeLimit > 0 || s.Quest.TimeLimitInside > 0))
            {
                Part = part, Ready = s.Kind != QuestStepKind.Wait && ready(s), Queue = place?.Row, Link = place?.Link ?? 0, Stones = stones?.Invoke(s),
                Later = s.Quest.TimeLimit > 0 || s.Quest.TimeLimitInside > 0 || card(s.Quest.Id)?.Frequency is > 0,
                // У места мира номера нет, пока перс в мире: участнику в подземелье он нужен — идти через выход
                Map = s.Place?.Map ?? (s.Place?.At is not null && w.Map?.Id == GameFiles.GameMaps.WorldId ? GameFiles.GameMaps.WorldId : null),
                Npc = s.Place is { Kind: QuestPlaceKind.Giver or QuestPlaceKind.Award } npc ? npc.Tid : 0,
                Targets = left.Select(m => (int)m.Tid).ToList(),
                Progress = s.Kind == QuestStepKind.Wait
                    ? s.Quest.TakenAt is { } from && card(s.Quest.Id)?.WaitSeconds is { } seconds ? $"ждёт до {from.AddSeconds(seconds).ToLocalTime():HH:mm}" : "ждёт своё время"
                    : left.Count + items.Count > 0
                    ? string.Join(", ", left.Select(m => $"{QuestBehavior.MobName(w, m.Tid)} {QuestBehavior.Progress(w, m)}")
                        .Concat(items.Select(i => $"собрано {w.QuestItemHave(i)}/{i.Need}")))
                    : null,
            };
        }).ToList();
        return new QuestFacts(w.Host.Name, w.Time, w.Host.Level, w.Host.Class, w.Host.Position, !w.Host.IsDead, steps,
            journal.Select(q => q.Id).ToList(), refused, held, doing)
        {
            Never = refused.Where(r => QuestRefusals.Never(r.Value, w.Host.Status, card(r.Key))).Select(r => r.Key).ToList(),
            Wid = w.Host.Wid, Target = w.Host.TargetWid, Waits = plan.Any(s => s.Kind == QuestStepKind.Wait && !Own(s)), Map = w.Map?.Id,
            Mobs = w.Mobs.Where(m => !m.IsDead && m.Offset.Direct <= MobsRange).Select(m => new TeamMob(m.Wid, m.Tid, m.Position, m.TargetWid)).ToList(),
        }.Common(prepared ?? []);
    }

    /// <summary>
    /// Факты без бота — прикидка: план по правилам персонажа (<paramref name="rules"/>; <see cref="QuestRules.Plan"/>)
    /// из журнала и <paramref name="offers"/> (без NPC — как у бота, не берутся), все шаги «готовы»;
    /// не берётся — цели, которых бот не умеет; отложенного бота нет. <paramref name="refused"/> — коды проверки игры «можно взять» (кто
    /// проверял). null — журнал не читали. Доступные берутся целиком: без проверки игры «можно взять» (<see cref="QuestOffers.Takeable"/>)
    /// и без отсева «только с полётом» — в прикидке бывает задание, которое бот не возьмёт.
    /// </summary>
    public static QuestFacts? Estimate(WorldState w, IEnumerable<QuestInfo> offers, Func<int, QuestCard?> card,
        Func<QuestCard, Position, IReadOnlyList<QuestPlace>> places, QuestSettings rules, IReadOnlyDictionary<int, uint>? refused = null,
        IReadOnlyList<PreparedQuest>? prepared = null)
    {
        if (w.Quests is not { } taken)
            return null;
        var given = offers.Where(q => q.GiverNpc != 0).ToList();
        var plan = QuestRules.Plan(w, taken, given, card, places, rules);
        var held = given.Select(q => (Quest: q, Why: QuestRules.CannotDo(q, rules))).Where(x => x.Why is not null && !rules.Skips(x.Quest.Name))
            .Select(x => new QuestHold(x.Quest.Id, x.Quest.Name, x.Why!, null)).ToList();
        return Of(w, Firsts(plan, prepared ?? [], taken), _ => true, refused ?? new Dictionary<int, uint>(), held, card, null, prepared: prepared);
    }
}
