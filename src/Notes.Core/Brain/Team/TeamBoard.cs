using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.World;

namespace Notes.Core.Brain.Team;

/// <summary>Фаза шага «убить / собрать / дойти»: сначала все встают у места, потом работают. Шаги у NPC — сразу работа.</summary>
public enum TeamPhase
{
    Gather,
    Work,
}

/// <summary>
/// Общий шаг группы, который она делает (<see cref="TeamBoard.Step"/>): шаг с ролями, место (<see cref="At"/> — одно на всех: здесь
/// собираются перед началом), фаза, с какого времени шаг, с какого времени кто-то пришёл к месту. Цели шага в работе бьют где видят —
/// предела от места нет.
/// </summary>
/// <summary>Задание (ключ <paramref name="Root"/>), которое группа отложила до <paramref name="Until"/>.</summary>
public sealed record TeamDeferral(int Root, string Title, DateTime Until)
{
    /// <summary>Кто-то из «нужных» не копал из-за сильных мобов у ресурсов.</summary>
    public bool Guarded { get; init; }

    /// <summary>Добавка к причине «счётчик не растёт»: из-за кого; не знаем — пусто.</summary>
    public string Because => Guarded ? $", {DangerZones.AtMines}" : "";
}

public sealed record TeamTask(string Group, TeamCandidate Candidate, Position At, TeamPhase Phase, DateTime Since)
{
    /// <summary>С какого времени сбор у этого места.</summary>
    public DateTime GatherSince { get; init; } = Since;
    /// <summary>Когда шаг последний раз спрашивали: давно — это шаг прошлого запуска.</summary>
    public DateTime Asked { get; init; } = Since;
    public DateTime? ArrivedSince { get; init; }

    /// <summary>
    /// Места NPC этого шага (tid): у одного NPC — одно на всех, кому к нему. NPC у участников бывают разные (варианты задания по уровню):
    /// у каждого NPC место своё, <see cref="At"/> — место NPC владельца шага.
    /// </summary>
    public IReadOnlyDictionary<uint, TeamSpot> Spots { get; init; } = new Dictionary<uint, TeamSpot>();

    public TeamSpot SpotOf(uint npc) => Spots.TryGetValue(npc, out var spot) ? spot : TeamSpot.None;

    /// <summary>Правка очереди группы игроком, при которой шаг выбран (<see cref="QuestQueueState.Edits"/>); null — очереди нет.</summary>
    public int? Queue { get; init; }

    /// <summary>Строки очереди (номера заданий по порядку), по которым у шага место <see cref="TeamStep.Queue"/>; null — не знаем.</summary>
    public IReadOnlyList<int>? RowIds { get; init; }

    /// <summary>Кто эту правку ещё не посчитал (<see cref="QuestFacts.Edits"/>): посчитает — шаг выбирается ещё раз.</summary>
    public IReadOnlyList<string> Behind { get; init; } = [];

    /// <summary>С какого времени начатого шага нет среди шагов группы (мигнул или его правда больше нет); null — есть.</summary>
    public DateTime? GoneSince { get; init; }

    /// <summary>Мобы цели, которых за время шага «выполнить» не хватало хоть кому-то (tid): следующим — другое задание на них же.</summary>
    public IReadOnlyCollection<int> Mobs { get; init; } = [];

    /// <summary>Сколько участников у места и сколько ждём (все, кроме «не может»).</summary>
    public int Arrived { get; init; }
    public int Expected { get; init; }

    public TeamStep Step => Candidate.Step;

    public TeamRole? RoleOf(string nick) => Candidate.Roles.FirstOrDefault(r => string.Equals(r.Nick, nick, StringComparison.OrdinalIgnoreCase));

    /// <summary>«сбор 2 из 3» / «работа».</summary>
    public string PhaseText => Phase == TeamPhase.Gather ? $"сбор {Arrived} из {Expected}" : "работа";
}

/// <summary>
/// Куда группа идёт к NPC (<paramref name="At"/>; null — ещё не выбрали) и места, где у кого-то из неё уже не вышло: место → почему.
/// </summary>
public sealed record TeamSpot(Position? At, IReadOnlyDictionary<Position, string> Missed)
{
    public static readonly TeamSpot None = new(null, new Dictionary<Position, string>());
}

/// <summary>Участник группы, которого нет в заданиях (нет свежих живых фактов), и почему: нет на связи, погиб, бот остановлен…</summary>
public sealed record TeamAbsent(string Nick, string Why);

/// <summary>
/// Выпавший участник: с какого времени нет и до какого его ждём («ждать вылетевшего» группы). <see cref="Joining"/> — не выпал, а ещё
/// не вошёл в задания после «Старт группы» (<see cref="TeamBoard.StartGrace"/>): ждём так же, но пишем иначе.
/// </summary>
public sealed record TeamLost(string Nick, string Why, DateTime Since, DateTime Until, bool Joining = false)
{
    public bool Waited(DateTime now) => now < Until;

    /// <summary>Погибшего воскрешает лекарь пати (<paramref name="by"/>, обещание на табло окна) — «погиб — Бета воскрешает».</summary>
    public TeamLost Reviving(string? by) => by is null || Why != "погиб" ? this : this with { Why = $"погиб — {by} воскрешает" };

    /// <summary>Строка участника: «входит в задания» или «выпал: почему, ждём до ЧЧ:ММ» / «дальше без него».</summary>
    public string Text(DateTime now) => Joining ? "входит в задания"
        : $"выпал: {Why}{(Waited(now) ? $", ждём до {Until.ToLocalTime():HH:mm}" : ", дальше без него")}";
}

/// <summary>
/// Группа ждёт выпавших (<see cref="Lost"/>): начатый шаг доделан, новый не начинаем; стоим у последнего NPC группы
/// (<see cref="At"/>; null — не было) или на месте.
/// </summary>
public sealed record TeamHold(IReadOnlyList<TeamLost> Lost, Position? At)
{
    public DateTime Until => Lost.Max(l => l.Until);
    /// <summary>Ждём только тех, кто ещё входит в задания после «Старт группы», — никто не выпал.</summary>
    public bool Joining => Lost.All(l => l.Joining);
    public string Names => string.Join(", ", Lost.Select(l => $"{l.Nick} ({l.Why})"));
}

/// <summary>
/// Табло заданий: факты участников (<see cref="QuestFacts"/>, ключ — ник; состав и порядок группы — из <see cref="Group.GroupBoard"/>)
/// и общий шаг каждой группы. Одно на процесс (<see cref="Shared"/>), переживает перезаход вкладки.
/// Шаг «липкий»: его выбирает первый бот, который спросил (под замком), остальные получают тот же, пока он не закончен (у «нужных»
/// стадия ушла дальше или их не осталось). Сменить на другой можно только ради задания с идущим лимитом времени и только
/// если у текущего не идёт лимит времени.
/// Выпавший (нет свежих фактов, погиб): начатый шаг доделывают без него, новый не начинают — ждут у последнего NPC до «ждать
/// вылетевшего», потом дальше без него; вернулся — снова участник. Делать нечего, кроме роста уровня младших или не общих заданий
/// (<see cref="TeamChoice.Idle"/>), дольше <see cref="StuckWait"/>, или участник погиб <see cref="DeathLimit"/> раз за
/// <see cref="DeathWindow"/> — группа останавливается (<see cref="Stopping"/>).
/// </summary>
public sealed partial class TeamBoard
{
    /// <summary>Факты старше этого — бот не в заданиях (остановлен, другой режим) или клиент не на связи.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    /// <summary>Сбор ждём не дольше — с прихода первого; опоздавший подойдёт и включится.</summary>
    public static readonly TimeSpan GatherWait = TimeSpan.FromMinutes(2);

    /// <summary>Делать нечего, кроме роста уровня младших, — столько подряд, и группа останавливается (снимки вкладок расходятся на миг).</summary>
    public static readonly TimeSpan StuckWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// С очередью: начатый шаг пропал или откатился, а закончили его не все — держим его столько подряд. Отметка у одного мигает (игра
    /// ответила не то, подзадание ещё не пришло), а новый шаг группа уже не бросит. Дольше — причина настоящая, уходят все.
    /// </summary>
    public static readonly TimeSpan GoneWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Звено цепочки закончили все, а следующего у кого-то ещё нет (игра даёт или выдаёт его не сразу) — ждём его столько, а не уходим к
    /// другой строке. Один раз на звено: дальше группа берётся за другой шаг.
    /// </summary>
    public static readonly TimeSpan NextLinkWait = TimeSpan.FromSeconds(8);

    /// <summary>
    /// На «Старт группы» боты входят в задания не разом: кого в этом запуске ещё не было среди участников, столько от начала запуска не
    /// считаем выпавшим — ждём так же (новый шаг не начинаем), но «входит в задания», а не «жду выпавших». Кто был и пропал — выпал сразу.
    /// </summary>
    public static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(10);

    /// <summary>Шаг у того же NPC, если его место не дальше, м (место NPC в справочнике у всех шагов одно).</summary>
    public const float SameNpc = 5f;

    /// <summary>
    /// Столько смертей одного участника за <see cref="DeathWindow"/> — группа останавливается: встал в городе, задания ведут назад, а там
    /// убивают снова, и каждая смерть снимает опыт. Одна смерть — случайность, две подряд — неудачный бой, три за 15 мин — у места шага
    /// убивают раз за разом (дорога из города и обратно — минуты), сам бот это не исправит.
    /// </summary>
    public const int DeathLimit = 3;
    public static readonly TimeSpan DeathWindow = TimeSpan.FromMinutes(15);

    public static TeamBoard Shared { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, QuestFacts> _facts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TeamTask> _tasks = [];
    private readonly Dictionary<string, IReadOnlyCollection<int>> _waiting = [];
    private readonly Dictionary<string, IReadOnlyList<TeamUncommon>> _uncommon = [];
    private readonly Dictionary<string, IReadOnlyList<TeamBlocked>> _blocked = [];
    // Кто не вернулся за «Ждать вылетевшего», хотя дело по очереди у него есть (из-за них группа встала)
    private readonly Dictionary<string, IReadOnlyList<TeamAbsent>> _notBack = [];

    // Выпал не сам: бот на связи, но остановлен игроком или не в заданиях (TeamAbsent.Why)
    private static bool StoppedBot(string why) => why is "бот остановлен" or "бот не в заданиях" or QuestFacts.Unread;
    // Выпавшие по группам: ник → с какого времени; последние «кто выпал»; ожидание выпавших; где был последний NPC группы
    private readonly Dictionary<string, Dictionary<string, DateTime>> _lostSince = [];
    private readonly Dictionary<string, IReadOnlyList<TeamLost>> _lost = [];
    private readonly Dictionary<string, TeamHold> _holds = [];
    private readonly Dictionary<string, Position> _lastNpc = [];
    // «Делать нечего, кроме роста младших»: с какого времени, когда спрашивали, почему; сработало — группа останавливается
    private sealed class Stuck(DateTime since)
    {
        public DateTime Since { get; } = since;
        public DateTime Asked { get; set; }
        public string Why { get; set; } = "";
        public bool Fired { get; set; }
        public bool Told { get; set; }
    }

    private readonly Dictionary<string, Stuck> _stuck = [];
    // Задания (ключи), которые группа начала: «Задания группы» их не отсеивают — доводим до конца (живёт до перезапуска окна)
    private readonly Dictionary<string, HashSet<int>> _started = [];
    // Смерти по группам: кто мёртв на прошлом шаге (новая смерть — переход «жив → мёртв») и когда умирал
    private readonly Dictionary<string, HashSet<string>> _deadNow = [];
    private readonly Dictionary<string, Dictionary<string, List<DateTime>>> _deaths = [];
    private readonly Dictionary<string, string> _stopped = [];
    // Запуск группы: начало, последний шаг (перерыв дольше Fresh — новый запуск) и кто в этом запуске уже был участником
    private sealed class Run(DateTime start)
    {
        public DateTime Start { get; } = start;
        public DateTime Last { get; set; } = start;
        public HashSet<string> Seen { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, Run> _runs = [];

    /// <summary>Копаем ресурс задания, а счётчики «нужных» не меняются столько — группа откладывает задание на <see cref="DeferFor"/>;
    /// второй раз на нём за запуск группы — стоп группы. К мобам не относится: предмет с моба падает не каждый раз.</summary>
    public static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan DeferFor = TimeSpan.FromMinutes(5);

    // Шаг «выполнить» группы (ключ задания) и строка прогресса «нужных» не менялись с Since
    private readonly Dictionary<string, (int Root, string Key, DateTime Since)> _flat = [];
    // Отложенные группой задания по ключу; сколько раз откладывали в этом запуске группы
    private readonly Dictionary<string, Dictionary<int, TeamDeferral>> _deferred = [];
    private readonly Dictionary<(string Group, int Root), int> _stalls = [];
    // Очередь: задания, у которых счётчики встали второй раз, — строка застряла (забирает один участник)
    private readonly Dictionary<string, List<TeamDeferral>> _stalled = [];
    // Сборы участников для автосбора группы и когда положены
    private readonly Dictionary<string, (MemberFill Fill, DateTime At)> _fills = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Сбор участника для автосбора группы живёт столько: кладут его, когда очередь группы кончилась (ждут сборы до 30 с).</summary>
    public static readonly TimeSpan FillFresh = TimeSpan.FromSeconds(60);

    public void Publish(QuestFacts facts)
    {
        if (facts.Nick.Length == 0)
            return;
        lock (_lock)
            _facts[facts.Nick] = facts;
    }

    /// <summary>Сбор участника (что собрал бы он один) — для автосбора группы.</summary>
    public void PublishFill(MemberFill fill, DateTime now)
    {
        lock (_lock)
            _fills[fill.Nick] = (fill, now);
    }

    /// <summary>Свежие (<see cref="FillFresh"/>) сборы персонажей <paramref name="nicks"/> в их порядке; у кого нет — пропущены.</summary>
    public IReadOnlyList<MemberFill> Fills(IEnumerable<string> nicks, DateTime now)
    {
        lock (_lock)
            return nicks.Select(n => _fills.TryGetValue(n, out var f) && now - f.At <= FillFresh ? f.Fill : null).OfType<MemberFill>().ToList();
    }

    /// <summary>Последние факты персонажа, какой бы давности; не было — null (вылетевший держит строки очереди по ним).</summary>
    public QuestFacts? Last(string nick)
    {
        lock (_lock)
            return _facts.TryGetValue(nick, out var f) ? f : null;
    }

    /// <summary>Свежие факты персонажей <paramref name="nicks"/> в их порядке (порядок группы); у кого нет свежих — пропущены.</summary>
    public IReadOnlyList<QuestFacts> Of(IEnumerable<string> nicks, DateTime now)
    {
        lock (_lock)
            return nicks.Select(n => _facts.TryGetValue(n, out var f) && now - f.Time <= Fresh ? f : null).OfType<QuestFacts>().ToList();
    }

    /// <summary>Шаг, который группа делает сейчас; null — нет (меньше двух в заданиях, общих дел нет).</summary>
    public TeamTask? Current(string group)
    {
        lock (_lock)
            return _tasks.TryGetValue(group, out var task) ? task : null;
    }

    /// <summary>
    /// Общий шаг группы <paramref name="group"/> по свежим фактам участников <paramref name="members"/> (порядок группы): прежний, пока
    /// не закончен, иначе — первый из очереди <see cref="TeamPlanner.Choose"/>. Меньше двух участников (с выпавшими, которых ждём) —
    /// null (каждый сам, как одиночка). <paramref name="gather"/> — радиус сбора группы, м.
    /// Выпавшие — <paramref name="absent"/> (у кого свежих фактов нет) и погибшие (факты свежие, но мёртв): их ждём
    /// <paramref name="wait"/> с того, как выпали, — начатый шаг доделываем, новый не начинаем (<see cref="Hold"/>).
    /// <paramref name="scope"/> — «Задания группы»: какие задания группа делает (начатые группой — до конца).
    /// <paramref name="queue"/> — счётчик правок очереди группы игроком (null — очереди нет), <paramref name="rows"/> — её строки сейчас: шаг выбирается по ней (<see cref="TeamPlanner.Choose"/>),
    /// начатый, если пропал, держится ещё <see cref="GoneWait"/>, а меняется на другой только с новой правкой игрока (строка, которую бот закрыл сам, — не правка) или ради лимита времени — не из-за попутного; счётчики
    /// встали второй раз — не стоп группы, а <see cref="TakeStalled"/>.
    /// </summary>
    public TeamTask? Step(string group, IReadOnlyList<QuestFacts> members, int gather, DateTime now,
        IReadOnlyList<TeamAbsent>? absent = null, TimeSpan wait = default, TeamScope scope = TeamScope.Any, int? queue = null,
        IReadOnlyList<int>? rows = null)
    {
        lock (_lock)
        {
            var dead = members.Where(m => !m.Alive).Select(m => new TeamAbsent(m.Nick, "погиб")).ToList();
            var killed = Deaths(group, dead.Select(d => d.Nick), now);
            // Карту грузят все разом — ходов нет ни у кого, а поход тот же
            if (_runs.TryGetValue(group, out var run) && now - run.Last > LearnKeep)
                ForgetLearning(group);
            if (run is null || now - run.Last > Fresh)
            {
                _runs[group] = run = new Run(now);
                _deferred.Remove(group);
                foreach (var key in _stalls.Keys.Where(k => k.Group == group).ToList())
                    _stalls.Remove(key);
            }
            run.Last = now;
            run.Seen.UnionWith(members.Select(m => m.Nick));
            // Идёт учёба: шага нет, выпавших не ждём (их срок — после неё), смерти кончают поход, а не группу
            var studying = _trips.ContainsKey(group);
            var trip = Learning(group, members.Concat((absent ?? []).Select(a => _facts.TryGetValue(a.Nick, out var f) && now - f.Time <= LearnKeep ? f : null)
                .OfType<QuestFacts>()).ToList(), killed, now);
            if (studying)
                killed = null;
            var joining = now - run.Start < StartGrace ? (absent ?? []).Where(a => !run.Seen.Contains(a.Nick)).Select(a => a.Nick).ToList() : [];
            members = members.Where(m => m.Alive).Select(m => rows is null ? m : m.InRows(rows)).ToList();
            var stalled = Stall(group, now, queue is not null);
            if (!_started.TryGetValue(group, out var started))
                _started[group] = started = [];
            // Задание ушло у всех (сдано) — больше не «начатое»: повторное начнётся заново
            if (members.Count > 0)
                started.IntersectWith(members.SelectMany(m => m.Steps).Select(s => s.Root));
            // Отложенные группой задания — как будто их нет ни у кого: ни делать, ни сдавать, пока не кончится срок
            if (_deferred.TryGetValue(group, out var deferred))
            {
                foreach (var gone in deferred.Where(d => now >= d.Value.Until).Select(d => d.Key).ToList())
                    deferred.Remove(gone);
                if (deferred.Count > 0)
                    members = members.Select(m => m with { Steps = m.Steps.Where(s => !deferred.ContainsKey(s.Root)).ToList() }).ToList();
            }
            // Ждёт конца шага, чтобы уйти по своему делу (за банками), — ещё здесь: срок — с того, как шаг кончился и он ушёл
            if (_tasks.TryGetValue(group, out var going) && now - going.Asked <= Fresh && _lostSince.TryGetValue(group, out var since))
                foreach (var a in absent ?? [])
                    if (a.Why != QuestFacts.Unread && _facts.TryGetValue(a.Nick, out var his) && his.Errand == a.Why)
                        since.Remove(a.Nick);
            var lost = Lose(group, (absent ?? []).Concat(dead), wait, now);
            if (joining.Count > 0)
                _lost[group] = lost = lost.Select(l => joining.Contains(l.Nick, StringComparer.OrdinalIgnoreCase)
                    ? l with { Until = run.Start + StartGrace, Joining = true } : l).ToList();
            var waited = lost.Where(l => l.Waited(now)).ToList();
            // Не вернулся за «Ждать вылетевшего», а дело по очереди у него есть — встаёт вся группа: без него вперёд не идём, его строки
            // не закрываем (вернётся — группу запустят снова, его дотянут)
            // Бот остановлен игроком — так же: ждём его столько же, потом стоп; текст — правдивый («Ник: бот остановлен»). Фактов нет
            // совсем (бот в этом окне не запускался) — держит всё: без него группа не идёт
            var left = queue is null || trip is not null ? [] : lost.Where(l => !l.Joining && !l.Waited(now) && (!_facts.TryGetValue(l.Nick, out var last) || last.Rows.Count > 0))
                .ToList();
            _notBack[group] = left.Select(l => new TeamAbsent(l.Nick, l.Why)).ToList();
            var away = left.Where(l => !StoppedBot(l.Why)).Select(l => l.Nick).ToList();
            var notBack = left.Count == 0 ? null
                : string.Join("; ", left.Where(l => StoppedBot(l.Why)).Select(l => $"{l.Nick}: {l.Why}")
                      .Concat(away.Count == 0 ? [] : [$"{string.Join(", ", away)} {(away.Count == 1 ? "не вернулся" : "не вернулись")} за {wait.TotalMinutes:0} мин"]))
                  + ", группа стоит";
            _holds.Remove(group);
            var choice = members.Count == 0 || members.Count + waited.Count < 2 ? null : TeamPlanner.Choose(members, scope, started, queue is not null);
            _waiting[group] = choice?.Waiting ?? [];
            _blocked[group] = choice?.Blocked ?? [];
            _uncommon[group] = choice?.Uncommon ?? [];
            if (Stops(group, waited.Count == 0 && trip is null ? choice : null, now, killed?.Why ?? stalled ?? notBack))
            {
                _tasks.Remove(group);
                _trips.Remove(group);
                return null;
            }
            if (trip is not null)
            {
                _tasks.Remove(group);
                return null;
            }

            // Шаг, который давно никто не спрашивал, — от прошлого запуска: начинаем заново (со сбором)
            if (_tasks.TryGetValue(group, out var task) && now - task.Asked > Fresh)
                task = null;
            var npc0 = task?.Step.Npc;
            // Тот же шаг (задание и стадия) ещё в очереди — не закончен
            var top = choice?.Step;
            var same = task is null || choice is null ? null
                : choice.Queue.FirstOrDefault(q => q.Step.Root == task.Step.Root && TeamStep.Compare(q.Step, task.Step) == 0);
            // Игрок поправил очередь — шаг выбираем заново (тот же сверху — держим); и ещё раз, когда правку посчитает тот, кто отстал
            // (говорил с NPC): до того его шагов по новому порядку на табло нет
            if (task?.Queue > queue)
                queue = task.Queue;
            var behind = (task?.Queue == queue && task is not null ? task.Behind : members.Select(m => m.Nick))
                .Where(n => members.All(m => !string.Equals(m.Nick, n, StringComparison.OrdinalIgnoreCase) || m.Edits < queue)).ToList();
            var moved = queue is not null && task is not null && (task.Queue != queue || behind.Count < task.Behind.Count);
            var coming = same is null && task is not null && waited.Count == 0 ? NextLinkComing(members, task, rows) : [];
            // Выпавших ждём — начатый шаг доделываем, на другой не меняем и новый не начинаем
            if (same is not null && (waited.Count > 0 || task!.Candidate.Hold || top == same
                                     || !moved && (top!.Row != TeamRow.Timed || same.Row == TeamRow.Timed || same.Step.Apart)))
                task = task! with { Candidate = same, Queue = queue, RowIds = rows, Behind = behind, Mobs = task.Mobs.Union(same.Targets).ToList(), GoneSince = null };
            else if (same is null && queue is not null && task is not null && choice is not null && !moved
                     && (top?.Row != TeamRow.Timed || task.Candidate.Row == TeamRow.Timed)
                     && (HandingIn(members, choice, task.Step) is var rest && rest
                         || Unfinished(members, task.Step) && now - (task.GoneSince ?? now) < GoneWait
                         || coming.Count > 0 && now - (task.GoneSince ?? now) < NextLinkWait))
            {
                task = task with { Candidate = task.Candidate with { Roles = TeamPlanner.Roles(members, task.Step) }, GoneSince = rest ? null : task.GoneSince ?? now };
                _blocked[group] = choice.Blocked.Where(b => b.Root != task.Step.Root && !coming.Contains(b.Root)).ToList();
            }
            else if (top is null || waited.Count > 0 || members.Count < 2)
            {
                _tasks.Remove(group);
                if (waited.Count == 0 && StartLearning(group, members, now, top))
                    return null;
                if (waited.Count > 0 && choice is not null)
                    _holds[group] = new TeamHold(waited, _lastNpc.TryGetValue(group, out var npc) ? npc : null);
                return null;
            }
            else
            {
                // Прошлый шаг у NPC закончен — взять и сдать там же всё из очереди; прошлый шаг «выполнить» закончен —
                // добить другое задание очереди на тех же мобах, а потом сдавать: задания на одних мобах — за один поход
                var next = queue is null || same is not null || task is null ? top
                    : task.Step.Kind == QuestStepKind.Do ? SameMobs(choice!, task.Mobs, top)
                    : AtNpc(choice!, task.At, top);
                if (StartLearning(group, members, now, next, top))
                    return null;
                task = Start(group, next, members, now) with { Queue = queue, RowIds = rows, Behind = behind };
                started.Add(next.Step.Root);
            }

            // Владелец шага теперь другой, и NPC у него свой — место прошлого NPC ему чужое
            if (task.Step.Npc != npc0)
                task = task with { At = task.SpotOf(task.Step.Npc).At ?? task.Step.At ?? task.At };
            task = Advance(task with { Asked = now }, members, gather, now);
            _tasks[group] = task;
            _stopped.Remove(group);
            if (task.Step.Kind != QuestStepKind.Do)
                _lastNpc[group] = task.At;
            return task;
        }
    }

    /// <summary>
    /// Место NPC <paramref name="npc"/> в шаге — <paramref name="at"/>, одно на всех, кому к нему: выбрал первый, остальным — его выбор.
    /// Возвращает шаг, какой он сейчас на табло.
    /// </summary>
    public TeamTask Place(TeamTask seen, uint npc, Position at)
        => Change(seen, npc, s => s.At is null && !s.Missed.ContainsKey(at) ? s with { At = at } : s);

    /// <summary>В этом месте NPC не вышло (его нет, не дойти) — для всей группы, до конца шага; шли туда — место выбирать заново.</summary>
    public TeamTask Miss(TeamTask seen, uint npc, Position missed, string why)
        => Change(seen, npc, s => new TeamSpot(s.At == missed ? null : s.At,
            s.Missed.Where(m => m.Key != missed).Append(new(missed, why)).ToDictionary(m => m.Key, m => m.Value)));

    /// <summary>Другое место того же NPC (<paramref name="at"/>) — всем: у шага врозь начало и награда бывают в разных городах.</summary>
    public TeamTask Move(TeamTask seen, uint npc, Position at)
        => seen.SpotOf(npc) is var spot && (spot.At == at || spot.Missed.ContainsKey(at)) ? seen : Change(seen, npc, s => s with { At = at });

    private TeamTask Change(TeamTask seen, uint npc, Func<TeamSpot, TeamSpot> change)
    {
        lock (_lock)
        {
            // Шаг с тех пор сменился — его места не трогаем
            if (!_tasks.TryGetValue(seen.Group, out var task) || task.Since != seen.Since)
                return seen;
            var spot = change(task.SpotOf(npc));
            var spots = task.Spots.Where(s => s.Key != npc).Append(new(npc, spot)).ToDictionary(s => s.Key, s => s.Value);
            return _tasks[seen.Group] = task with { Spots = spots, At = npc == task.Step.Npc && spot.At is { } at ? at : task.At };
        }
    }

    /// <summary>Задания, которые группа отложила (счётчики стояли <see cref="StallLimit"/>), — до своего срока.</summary>
    public IReadOnlyList<TeamDeferral> Deferred(string group, DateTime now)
    {
        lock (_lock)
            return _deferred.TryGetValue(group, out var deferred) ? deferred.Values.Where(d => now < d.Until).ToList() : [];
    }

    // Прошлый шаг группы — копать ресурс (мобов в цели нет), а счётчики «нужных» стоят StallLimit: первый раз — отложить задание у всей группы
    // на DeferFor (шаг снят), второй раз за запуск — причина стопа группы (с очередью — строка застряла: TakeStalled); иначе null
    private string? Stall(string group, DateTime now, bool queued)
    {
        if (!_tasks.TryGetValue(group, out var task) || task is not { Phase: TeamPhase.Work, Step.Kind: QuestStepKind.Do, Candidate.Targets.Count: 0 }
            || now - task.Asked > Fresh)
        {
            _flat.Remove(group);
            return null;
        }
        var progress = task.Candidate.Roles.Where(r => r.Kind == TeamRoleKind.Need && r.Progress is not null).Select(r => $"{r.Nick} {r.Progress}").ToList();
        var key = string.Join("; ", progress);
        if (progress.Count == 0 || !_flat.TryGetValue(group, out var flat) || flat.Root != task.Step.Root || flat.Key != key)
        {
            _flat[group] = (task.Step.Root, key, now);
            return null;
        }
        if (now - flat.Since < StallLimit)
            return null;

        _flat.Remove(group);
        _tasks.Remove(group);
        var stall = new TeamDeferral(task.Step.Root, task.Step.Title, now)
            { Guarded = task.Candidate.Needers.Any(n => _facts.TryGetValue(n, out var f) && f.Guarded) };
        var times = _stalls[(group, task.Step.Root)] = (_stalls.TryGetValue((group, task.Step.Root), out var was) ? was : 0) + 1;
        if (times >= 2 && queued)
        {
            if (!_stalled.TryGetValue(group, out var list))
                _stalled[group] = list = [];
            list.Add(stall);
            return null;
        }
        if (times >= 2)
            return $"{task.Step.Title}: счётчик снова не растёт {StallLimit.TotalMinutes:0} мин{stall.Because} — задание не выходит, без него группа не сдаёт";
        if (!_deferred.TryGetValue(group, out var deferred))
            _deferred[group] = deferred = [];
        deferred[task.Step.Root] = stall with { Until = now + DeferFor };
        return null;
    }

    /// <summary>
    /// Очередь группы: задания (ключи), у которых счётчики встали второй раз за запуск, — строку пометить застрявшей. Отдаёт один раз:
    /// помечает один участник, а не каждый.
    /// </summary>
    public IReadOnlyList<TeamDeferral> TakeStalled(string group)
    {
        lock (_lock)
        {
            if (!_stalled.TryGetValue(group, out var list))
                return [];
            _stalled.Remove(group);
            return list;
        }
    }

    /// <summary>Группа ждёт выпавших (новый шаг не начинает) — по последнему <see cref="Step"/>; null — не ждёт.</summary>
    public TeamHold? Hold(string group)
    {
        lock (_lock)
            return _holds.TryGetValue(group, out var hold) ? hold : null;
    }

    /// <summary>Кто из группы выпал (и ждём ли его ещё) — по последнему <see cref="Step"/>.</summary>
    public IReadOnlyList<TeamLost> Lost(string group)
    {
        lock (_lock)
            return _lost.TryGetValue(group, out var lost) ? lost : [];
    }

    /// <summary>
    /// Группа останавливается: делать нечего, кроме роста уровня младших (<see cref="TeamChoice.OnlyTooYoung"/>), уже
    /// <see cref="StuckWait"/>; причина для лога. null — нет. Держится, пока участники спрашивают (остановятся все, а не первый).
    /// </summary>
    public string? Stopping(string group, DateTime now)
    {
        lock (_lock)
            return _stuck.TryGetValue(group, out var stuck) && stuck.Fired && now - stuck.Asked <= Fresh ? stuck.Why : null;
    }

    /// <summary>Остановить группу сразу с причиной (решил участник: очередь кончилась): остальные увидят <see cref="Stopping"/>.</summary>
    public void Stop(string group, string why, DateTime now)
    {
        lock (_lock)
        {
            Stops(group, null, now, why);
            _tasks.Remove(group);
        }
    }

    /// <summary>true один раз за остановку группы: написать в Telegram должен один участник, а не все.</summary>
    public bool TakeStopNotice(string group)
    {
        lock (_lock)
            return _stuck.TryGetValue(group, out var stuck) && stuck.Fired && !stuck.Told && (stuck.Told = true);
    }

    /// <summary>Почему группа остановилась в последний раз (для вкладки «Группа»); null — не останавливалась или снова работает.</summary>
    public string? Stopped(string group)
    {
        lock (_lock)
            return _stopped.TryGetValue(group, out var why) ? why : null;
    }

    // Выпавшие: с какого времени (вернулся — забыт; выпал снова — с нуля) и до какого ждём
    private IReadOnlyList<TeamLost> Lose(string group, IEnumerable<TeamAbsent> absent, TimeSpan wait, DateTime now)
    {
        if (!_lostSince.TryGetValue(group, out var since))
            _lostSince[group] = since = new(StringComparer.OrdinalIgnoreCase);
        var gone = absent.GroupBy(a => a.Nick, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        foreach (var back in since.Keys.Where(n => gone.All(a => !string.Equals(a.Nick, n, StringComparison.OrdinalIgnoreCase))).ToList())
            since.Remove(back);
        var lost = gone.Select(a =>
        {
            if (!since.TryGetValue(a.Nick, out var from))
                since[a.Nick] = from = now;
            return new TeamLost(a.Nick, a.Why, from, from + wait);
        }).ToList();
        _lost[group] = lost;
        return lost;
    }

    // Новые смерти (участник мёртв, на прошлом шаге — нет): одного участника DeathLimit раз за DeathWindow — причина остановки группы
    private (string Nick, string Why)? Deaths(string group, IEnumerable<string> dead, DateTime now)
    {
        if (!_deadNow.TryGetValue(group, out var was))
            _deadNow[group] = was = new(StringComparer.OrdinalIgnoreCase);
        if (!_deaths.TryGetValue(group, out var deaths))
            _deaths[group] = deaths = new(StringComparer.OrdinalIgnoreCase);
        var fresh = new HashSet<string>(dead, StringComparer.OrdinalIgnoreCase);
        (string, string)? why = null;
        foreach (var nick in fresh.Where(n => !was.Contains(n)))
        {
            if (!deaths.TryGetValue(nick, out var times))
                deaths[nick] = times = [];
            times.RemoveAll(t => now - t > DeathWindow);
            times.Add(now);
            if (times.Count >= DeathLimit)
            {
                // Счёт с нуля: после «Старт» владельца — снова DeathLimit смертей, а не стоп с первой
                why = (nick, $"{nick} погиб {times.Count} раза за {DeathWindow.TotalMinutes:0} мин — у места шага его убивают раз за разом");
                times.Clear();
            }
        }
        was.Clear();
        was.UnionWith(fresh);
        return why;
    }

    // Делать нечего, кроме роста уровня младших (choice null — не считаем: ждём выпавших или участник один): дольше StuckWait — группа
    // останавливается; <paramref name="fire"/> — остановиться сразу с этой причиной (повторные смерти). Сработало — держится, пока
    // участники спрашивают. true — группа останавливается
    private bool Stops(string group, TeamChoice? choice, DateTime now, string? fire = null)
    {
        if (_stuck.TryGetValue(group, out var stuck) && now - stuck.Asked > Fresh)
            _stuck.Remove(group);
        else if (stuck is { Fired: true })
        {
            stuck.Asked = now;
            return true;
        }
        if (fire is not null)
        {
            _stuck[group] = new Stuck(now) { Asked = now, Why = fire, Fired = true };
            _stopped[group] = fire;
            return true;
        }

        if (choice is not { Idle: true })
        {
            _stuck.Remove(group);
            return false;
        }
        if (!_stuck.TryGetValue(group, out stuck))
            _stuck[group] = stuck = new Stuck(now);
        stuck.Asked = now;
        stuck.Why = choice.Uncommon.Count > 0
            ? $"общих заданий нет: не общих {choice.Uncommon.Count} — поставьте нужное в очередь или переключите «Задания группы»"
              + (choice.TooYoung.Count > 0 ? $"; не по уровню младшим: {choice.TooYoung.Count}" : "")
            : $"подходящих заданий для группы нет — {string.Join("; ", choice.TooYoungText)}: такие группа не делает, младшим нужно подрасти";
        if (now - stuck.Since < StuckWait)
            return false;
        stuck.Fired = true;
        _stopped[group] = stuck.Why;
        return true;
    }

    /// <summary>Не общие задания группы («Задания группы», <see cref="TeamChoice.Uncommon"/>) — по последнему <see cref="Step"/>.</summary>
    public IReadOnlyList<TeamUncommon> Uncommon(string group)
    {
        lock (_lock)
            return _uncommon.TryGetValue(group, out var uncommon) ? uncommon : [];
    }

    /// <summary>
    /// Задания (ключи), которые группа начала и доводит до конца: «Задания группы» их не отсеивают. Странице и прикидке — чтобы считать,
    /// как бот (<see cref="TeamPlanner.Choose"/> с ними).
    /// </summary>
    public IReadOnlyCollection<int> Started(string group)
    {
        lock (_lock)
            return _started.TryGetValue(group, out var started) ? started.ToList() : [];
    }

    /// <summary>Задания (ключи), которые группа ждёт или не берёт (<see cref="TeamChoice.Waiting"/>) — по последнему <see cref="Step"/>.</summary>
    public IReadOnlyCollection<int> Waiting(string group)
    {
        lock (_lock)
            return _waiting.TryGetValue(group, out var waiting) ? waiting : [];
    }

    /// <summary>Кто не вернулся за «Ждать вылетевшего», а дело по очереди у него было (из-за них группа встала) — по последнему <see cref="Step"/>.</summary>
    public IReadOnlyList<TeamAbsent> NotBack(string group)
    {
        lock (_lock)
            return _notBack.TryGetValue(group, out var nicks) ? nicks : [];
    }

    /// <summary>Очередь группы: задания, отложенные у всей группы (кто-то из нуждающихся не может) — по последнему <see cref="Step"/>.</summary>
    public IReadOnlyList<TeamBlocked> Blocked(string group)
    {
        lock (_lock)
            return _blocked.TryGetValue(group, out var blocked) ? blocked : [];
    }

    // Начатая сдача, а кто-то не может (NPC не принял, сумка полна): остальные, кто готов, досдают, потом группа идёт дальше вместе. Кто-то
    // откатился на более раннюю стадию — не тот случай: идём к его стадии
    private static bool HandingIn(IReadOnlyList<QuestFacts> members, TeamChoice choice, TeamStep step)
        => step.Kind == QuestStepKind.TurnIn && choice.Queue.All(c => c.Step.Root != step.Root)
           && members.Any(m => m.StepOf(step.Root) is { Ready: true } s && TeamStep.Compare(s, step) == 0);

    // Шаг, которого нет среди шагов группы, закончили не все: кто-то ещё на этой стадии или раньше; взято, а шага нет (у «взять» — уже
    // сделано; засчитается само — не в счёт); ни в журнале, ни шага, а строка на нём и стоит. Кто-то отложил его сам (NPC не принял,
    // не дойти) — это не миг: не ждём
    private static bool Unfinished(IReadOnlyList<QuestFacts> members, TeamStep step)
    {
        var steps = members.Select(m => (Member: m, Step: m.StepOf(step.Root))).ToList();
        if (steps.Any(x => x.Step?.Ready != true && x.Member.Held.Any(h => h.Id == step.Root || h.Id == (x.Step ?? step).Quest)))
            return false;
        return steps.Any(x => x.Step is { } s ? TeamStep.Compare(s, step) <= 0
            : x.Member.Journal.Contains(step.Root) ? step.Kind != QuestStepKind.Take && !x.Member.Waits
            : x.Member.Links?.Values.Any(l => l.Quest == step.Root) == true);
    }

    // Звено шага закончили, и строка у кого-то стоит уже на следующем, а шага по нему ещё нет: игра ответила «не сданы предыдущие» (сданное
    // дошло не до всего) или пока ничего — вот-вот даст. Номера этих звеньев. Причина настоящая хоть у одного (отложил сам, другой отказ
    // игры, развилка без выбора) — строку группа всё равно не начнёт: не ждём. «Уже взято» — вот-вот покажется в журнале; «никогда» — он
    // только помогает: ждать остальных не мешает, а его самого не ждём
    private static IReadOnlyCollection<int> NextLinkComing(IReadOnlyList<QuestFacts> members, TeamTask task, IReadOnlyList<int>? rows)
    {
        if (task.Step.Queue is not { } was)
            return [];
        var row = rows is not null && task.RowIds is { } ids ? rows.ToList().IndexOf(ids[was]) : was;
        var coming = new HashSet<int>();
        foreach (var m in members)
        {
            if (m.Choices.ContainsKey(row))
                return [];
            if (m.Links is not { } links || !links.TryGetValue(row, out var next) || next.Link <= task.Step.Link || m.Waits || m.Steps.Any(s => s.Queue == row))
                continue;
            if (m.Held.Any(h => h.Id == next.Quest) || m.Refused.TryGetValue(next.Quest, out var code) && code is not (QuestRefusals.Allowed or 3 or TeamPlanner.NotYet)
                && !m.NeverFor(next.Quest, code))
                return [];
            if (m.NeverFor(next.Quest, code))
                continue;
            coming.Add(next.Quest);
        }
        return coming;
    }

    // Следующий шаг у того же NPC (место прошлого шага): сдать что угодно или взять строку очереди, кроме «заранее не брать»; лимит
    // времени важнее; нет такого — шаг по очереди
    private static TeamCandidate AtNpc(TeamChoice choice, Position npc, TeamCandidate top)
        => top.Row == TeamRow.Timed ? top
            : choice.Queue.FirstOrDefault(c => c.Step.At is { } at && at.HorizontalDistanceTo(npc) <= SameNpc
                                               && (c.Step.Kind == QuestStepKind.TurnIn
                                                   || c.Step.Kind == QuestStepKind.Take && !c.Step.Later && c.Row is TeamRow.Queued or TeamRow.Flush))
              ?? top;

    // Следующий шаг на тех же мобах (tid прошлого «выполнить»): «выполнить» строки очереди, кому-то не хватает тех же мобов; лимит времени
    // и «5 готовых» важнее; нет такого — шаг по очереди
    private static TeamCandidate SameMobs(TeamChoice choice, IReadOnlyCollection<int> mobs, TeamCandidate top)
        => top.Row is TeamRow.Timed or TeamRow.Flush || mobs.Count == 0 ? top
            : choice.Queue.FirstOrDefault(c => c.Step.Kind == QuestStepKind.Do && c.Row == TeamRow.Queued && c.Targets.Any(mobs.Contains)) ?? top;

    private static TeamTask Start(string group, TeamCandidate candidate, IReadOnlyList<QuestFacts> members, DateTime now)
    {
        var at = candidate.Step.At ?? Owner(candidate, members)?.Position ?? members[0].Position;
        var phase = candidate.Step.Kind == QuestStepKind.Do ? TeamPhase.Gather : TeamPhase.Work;
        return new TeamTask(group, candidate, at, phase, now) { Mobs = candidate.Targets };
    }

    private static QuestFacts? Owner(TeamCandidate candidate, IReadOnlyList<QuestFacts> members)
        => members.FirstOrDefault(m => string.Equals(m.Nick, candidate.Owner, StringComparison.OrdinalIgnoreCase));

    // Фаза: сбор — пока все (кроме «не может») не встали у места или GatherWait с прихода первого (никто не дошёл — 2 × GatherWait
    // с начала сбора); дальше работа до конца шага — место больше не переезжает: «нужные» ищут цель сами, как одиночка
    private static TeamTask Advance(TeamTask task, IReadOnlyList<QuestFacts> members, int gather, DateTime now)
    {
        var expected = members.Where(m => task.RoleOf(m.Nick)?.Kind != TeamRoleKind.Cannot).ToList();
        var arrived = expected.Count(m => m.AtEdge == task.Step.Root || m.Position.HorizontalDistanceTo(task.At) <= gather);
        task = task with { Arrived = arrived, Expected = expected.Count };
        if (task.Phase != TeamPhase.Gather)
            return task;

        if (arrived > 0)
            task = task with { ArrivedSince = task.ArrivedSince ?? now };
        return arrived >= expected.Count || (task.ArrivedSince is { } first && now - first >= GatherWait) || now - task.GatherSince >= TimeSpan.FromTicks(2 * GatherWait.Ticks)
            ? task with { Phase = TeamPhase.Work }
            : task;
    }
}
