using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Logging;
using Notes.Core.World;

namespace Notes.Core.Brain;

// Очередь игрока (QuestQueue) в «Выполнении квестов»: что делать, что сделано, что застряло, конец очереди и автосбор. Действует
// всегда: пустая — сразу встать, ничего не сдавая (или собрать новую по галке); не из очереди бот ничего не делает и не сдаёт. В группе — очередь группы, одна на всех (GroupQueue): строка
// закрывается, когда в ней никому больше нечего делать; конец очереди — стоп всей группы, сообщение одно
public sealed partial class QuestBehavior
{
    // Строка очереди сейчас: её цепочка (null — само задание) и звенья, которые ещё не сделаны (до звена, которое строку обрывает)
    private sealed record QueueRow(QuestQueueRow Row, QuestChain? Path, IReadOnlyList<int> Pending);

    // Очередь этого хода: место строки у звеньев (0 — верхняя), место звена в цепочке строки, строки, ключ группы (пусто — своя
    // очередь) и строки, где мне ещё есть что делать (для группы); null — очереди нет или она не действует
    private sealed record QueueRun(QuestQueue Queue, IReadOnlyDictionary<int, int> Rank, IReadOnlyList<QueueRow> Rows)
    {
        public IReadOnlyDictionary<int, int> LinkAt { get; init; } = new Dictionary<int, int>();
        public string Group { get; init; } = "";
        public int Version { get; init; }
        // По какой правке игрока и по каким строкам (номера заданий по порядку) посчитаны места
        public int Edits { get; init; }
        public IReadOnlyList<int> RowIds { get; init; } = [];
        public IReadOnlyCollection<int> Held { get; init; } = [];
        // Группа: место строки, которую держу, → моё первое несделанное звено (номер в цепочке и задание) — по нему дотягивают отставшего
        public IReadOnlyDictionary<int, (int Link, int Quest)> Links { get; init; } = new Dictionary<int, (int Link, int Quest)>();
        // Группа: место строки, где я не выбрал ветку развилки или вариант «одно из», → «ждёт выбора игрока: Ник — X или Y»
        public IReadOnlyDictionary<int, string> Choices { get; init; } = new Dictionary<int, string>();
        // Строки, которые ждут выбора игрока: дождались (взял вариант у NPC сам) — порядок дел заново, а не после начатого шага
        public IReadOnlyList<int> Waits { get; init; } = [];
    }

    // Чья очередь действовала на прошлом ходу: сменилась (вступил в группу, вошёл другой персонаж) — её учёт с нуля
    private QuestQueue? _queueOf;
    // Журнал этого хода — для названий, как в игре (текущее подзадание)
    private IReadOnlyList<QuestInfo>? _journalNow;
    // В какой группе были на прошлом ходу; с кем запущен бот
    private string _groupWas = "";
    private string? _startedAs;

    // Сданное ботом (сделка прошла, из журнала ушло) и когда: сделано, что бы игра ни отвечала на «можно взять» — «уже сдано» приходит
    // позже, а у дневных и повторяемых не приходит совсем. Снова в журнале или строки с ним больше нет — забывается
    private readonly Dictionary<int, DateTime> _handed = [];
    // Строку, где всё сделано только по этой отметке, закрываем не сразу: пока клиент перезаходит, журнал пуст и сдача лишь кажется
    private static TimeSpan HandedSure => QueueIdleWait;
    // Сколько сданных в списке игры и сколько сдач им ещё не подтверждено: сменилось — «можно взять» спросить заново (следующее звено
    // игра даёт, когда прошлое уже в сданных)
    private string _doneKey = "";

    // Строки, заданий которых в списке игры нет: в лог — один раз
    private readonly HashSet<int> _unknown = [];

    private QueueRun? _queueRun;
    // Код проверки игры «не сданы предыдущие задания» (QuestRefusals)
    private const uint NotYet = 15;
    // Сданные на прошлом снимке: «сделано» — только то, что видно два снимка подряд (пока клиент перезаходит, список бывает мусором)
    private HashSet<int> _donePrev = [];
    // Задания «по журналу» (повторяемые, дневные; на сервере без списка сданных — все): были в журнале — и с какого времени их нет
    private readonly Dictionary<int, DateTime?> _journalSeen = [];
    // Какой вариант «одно из» был при этом в журнале (номер родителя → варианта)
    private readonly Dictionary<int, int> _journalPart = [];
    // Сколько вещей цели было у персонажа, когда просили и пока задание было в журнале (самое большее): столько же и после — их не забрали
    private readonly Dictionary<int, int> _journalItems = [];
    // Просьба ушла, а чем кончилось, не видно: с какого времени. До JournalGone ждём — журнал мог ещё не прочитаться
    private readonly Dictionary<int, DateTime> _unclear = [];
    // Все звенья строк на прошлом ходу
    private HashSet<int> _queueLinks = [];
    private readonly Dictionary<int, bool> _byJournal = [];
    // Звенья, которые бот пометил застрявшими: срок вышел или «Повторить» — снять и свои отсрочки
    private readonly HashSet<int> _stuckMarked = [];
    // Группа: сдача (номер задания), которую NPC не принял у меня, — её звено и почему; остальные ещё досдают
    private readonly Dictionary<int, (int Link, string Why)> _turnInRefused = [];
    private int _retrySerial;
    // С какого времени по очереди делать нечего: дольше QueueIdleWait — стоп (сразу после сдачи следующее звено ещё не пришло)
    private DateTime? _queueIdleSince;
    // Когда последний раз смотрели «делать нечего»: ход между тем занимали другие (добыча камней, бой) дольше QueueIdleGap — это не
    // подряд, отсчёт заново
    private DateTime _queueIdleAt;
    private static readonly TimeSpan QueueIdleGap = TimeSpan.FromSeconds(2);
    // При какой версии очереди началось «делать нечего»: очередь поменялась (другой участник собрал новую) — ждём заново
    private int _queueIdleVersion;
    // Осталось только то, что ждёт выбора игрока: при какой версии очереди и галке автосбора встали ждать — пока они те же, не
    // отсчитываем и не собираем заново каждый ход
    private (int Version, bool Gather)? _choiceWait;
    // Сдаём всё готовое (набралось 5) — до нуля, через пересчёты плана после каждой сдачи
    private bool _flushing;
    // Пока клиент перезаходит или грузит карту, журнал читается пустым (объекта заданий ещё нет) — несколько секунд, а сторож связи
    // ждёт разрыв 5 с, прежде чем остановить бота: «пропало» засчитываем с запасом
    private static readonly TimeSpan JournalGone = TimeSpan.FromSeconds(30);
    // С какого времени список заданий игры не готов (вход в мир: цепочек и части карточек ещё нет); null — готов
    private DateTime? _unreadSince;
    private QuestChains? _chainsWas;
    private const string Unread = Notes.Core.Brain.Team.QuestFacts.Unread;
    private static readonly TimeSpan UnreadLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan QueueIdleWait = TimeSpan.FromSeconds(5);
    // Автосбор группы ждёт сборы участников с запущенным ботом не дольше: потом собирает из тех, что есть
    private static readonly TimeSpan FillWait = TimeSpan.FromSeconds(30);
    // В этом запуске в очереди были строки: её конец — повод написать в Telegram (пустая при «Старт» — нет)
    private bool _queueHadRows;
    // Сделанный выбор этого хода (сданные и взятые) — для цепочек автосбора
    private HashSet<int> _chosen = [];
    // Что игрок выбрал на странице и ещё не взято (развилки и «одно из»)
    private IReadOnlyList<QuestPick> _picked = [];
    // Где задание целиком (из мира): другая локация или место неизвестно — для автосбора и обрыва цепочки. Раз на номер
    private readonly Dictionary<int, QuestWhere?> _whereOf = [];

    // Очередь действует всегда: в группе — очередь группы, без группы — своя
    private QuestQueue? ActiveQueue(BrainContext c)
        => GroupKey(c) is { Length: > 0 } group ? _guide.GroupQueue?.Invoke(group) : c.World.Host.Name is { Length: > 0 } nick ? _guide.Queue?.Invoke(nick) : null;

    // Вывели из группы или её распустили: на свою очередь (она могла лежать давно) сам не перехожу — только по «Старт»
    private bool LeftGroup(BrainContext c)
    {
        if (_groupWas.Length == 0 || GroupKey(c).Length > 0)
            return false;
        var rows = _guide.Queue!(c.World.Host.Name).State.Rows.Count;
        return c.RequestStop($"{c.World.Host.Name} больше не в группе {_groupWas} — останавливаюсь. "
                             + (rows > 0 ? $"Своя очередь на месте (строк: {rows}): нажмите «Старт», чтобы делать её" : "Своя очередь пуста"));
    }

    // В клиент вошёл другой персонаж: его очередь — тоже только по «Старт»
    private bool OtherHost(BrainContext c)
    {
        var nick = c.World.Host.Name;
        _startedAs ??= nick;
        return nick != _startedAs && c.RequestStop($"в клиенте другой персонаж: {nick}, а бот запущен для {_startedAs} — останавливаюсь. "
                                                   + $"Нажмите «Старт», чтобы делать очередь {nick}");
    }

    private string GroupKey(BrainContext c) => _groups?.GroupOf(c.World.Host.Name) ?? "";

    // Каждый ход: что сделано (строки уходят), звенья строк и их места, что застряло — по снимку и очереди
    private void QueueTick(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        var queue = ActiveQueue(c);
        if (!ReferenceEquals(queue, _queueOf))
        {
            QueueReset();
            _queueOf = queue;
            queue?.Started();
        }
        if (queue is null)
            return;
        var w = c.World;
        var group = GroupKey(c);
        var was = _journalNow;
        _journalNow = quests;
        // Отсрочки, снятые игроком («Повторить», «Сделать первым»), и вышедший срок застрявшего — снять и у себя
        if (queue.Retried is var retry && retry.Serial != _retrySerial)
        {
            _retrySerial = retry.Serial;
            foreach (var id in retry.Ids)
            {
                Release(c, id);
                if (ChainOf(id) is not null)
                    CircleRetry(c.Now);
            }
        }
        foreach (var id in _stuckMarked.Where(id => !queue.IsStuck(id, c.Now)).ToList())
        {
            _stuckMarked.Remove(id);
            Release(c, id);
        }

        var chains = _guide.Chains?.Invoke();
        var unread = chains is null && _guide.Chains is not null;
        _unreadSince = unread ? _unreadSince ?? c.Now : null;
        // Таблица заданий прочитана (или перечитана) — посчитанное по неполным карточкам забыть
        if (!ReferenceEquals(chains, _chainsWas))
        {
            _chainsWas = chains;
            _byJournal.Clear();
            _whereOf.Clear();
        }
        var listed = w.QuestsDone?.Where(d => !d.Failed).Select(d => d.Id).ToHashSet();
        var done = listed?.Where(id => _donePrev.Contains(id) && chains?.Exists(id) != false && !ByJournal(id, false)).ToHashSet() ?? [];
        _donePrev = listed ?? [];
        WatchJournal(queue, quests, was ?? [], c, listed is null);
        // Сделанный выбор (развилка, «одно из») — сданные вместе с взятыми и то, что игрок выбрал на странице
        var taken = quests.Select(q => q.Id).ToHashSet();
        foreach (var back in _handed.Keys.Where(taken.Contains).ToList())
            _handed.Remove(back);
        // Сделано только по своей сдаче, и она свежая
        var unsure = _handed.Where(h => !done.Contains(h.Key) && c.Now - h.Value < HandedSure).Select(h => h.Key).ToHashSet();
        _doneKey = $"{listed?.Count}/{unsure.Count}";
        done.UnionWith(_handed.Keys);
        done.UnionWith(queue.AskedDone(w.Host.Name));
        var links = new HashSet<int>();
        var state = queue.State;
        var have = new HashSet<int>(done.Concat(taken));
        _picked = QuestChoices.Made(state.Picks, w.Host.Name, have);
        var chosen = _chosen = QuestChoices.Chosen(state.Picks, w.Host.Name, have);

        var rank = new Dictionary<int, int>();
        var linkAt = new Dictionary<int, int>();
        var held = new HashSet<int>();
        var at = new Dictionary<int, (int Link, int Quest)>();
        var choices = new Dictionary<int, string>();
        var rows = new List<QueueRow>();
        // В группе проваленное, которое игра снова не даёт, — «никогда»: дальше по строке не иду и её не держу, помогаю (на странице —
        // «провалено»); без группы — строка застряла
        var never = group.Length > 0
            ? w.QuestsDone?.Where(d => d.Failed && !taken.Contains(d.Id) && w.AvailableQuests?.Any(q => q.Id == d.Id) != true && _offers?.Any(q => q.Id == d.Id) != true)
                .Select(d => d.Id).ToHashSet() ?? []
            : [];
        var notes = new Dictionary<int, string>();
        _queueHadRows |= state.Rows.Count > 0;
        var prepared = PreparedLinks(c);
        (_circle, _circleAside) = (null, null);
        for (var i = 0; i < state.Rows.Count; i++)
        {
            var row = state.Rows[i];
            if (PreparedOf(row.Id) is { Chain: not null } circle)
            {
                links.UnionWith(circle.Ids);
                if (CircleTick(c, queue, row, i, circle, group, unread, notes, held, choices))
                    rows.Add(new QueueRow(row, null, []));
                continue;
            }
            var variants = prepared?.Invoke(row.Id);
            // В списке игры задания нет. Не удаляю: при входе в мир список грузится в два приёма и мог прочитаться не весь. Строку пропускаю,
            // а в группе держу, чтобы её не закрыли без меня
            if (variants is null && chains?.Exists(row.Id) == false && Card(row.Id) is null)
            {
                notes[row.Id] = "такого задания в игре нет";
                links.Add(row.Id);
                if (group.Length > 0)
                    held.Add(row.Id);
                if (_unknown.Add(row.Id))
                    c.Log.Warning($"Очередь: задания {row.Id} в игре нет — строку пропускаю");
                rows.Add(new QueueRow(row, null, []));
                continue;
            }
            _unknown.Remove(row.Id);
            var path = variants is null && row.Chain && chains is not null ? chains.Path(row.Id, w.Host.Class, chosen) : null;
            // В группе у задания «только это» номера звеньев — по цепочке до него; игра не даёт его без предыдущих (или одно из них
            // уже взято) — дотягивают через них
            var before = group.Length > 0 && !row.Chain && chains is not null ? QuestQueue.Before(chains, row.Id, w.Host.Class, chosen) : null;
            var order = (variants ?? path?.Links ?? before ?? [row.Id]).ToList();
            var behind = before is not null && (_refusedCodes.TryGetValue(row.Id, out var notYet) && notYet == NotYet || before.Any(id => id != row.Id && taken.Contains(id)));
            var pending = new List<int>();
            var chain = variants ?? path?.Links ?? (behind ? before! : [row.Id]);
            var jade = variants is null ? null : PreparedOf(row.Id)!;
            links.UnionWith(jade is null ? order : jade.Ids);
            // В группе звено не моего класса (и то, что даётся только после него) — не моё: делают другие, я помогаю
            var mine = chain.Where(l => !done.Contains(l) && (group.Length == 0 || taken.Contains(l) || w.AvailableQuests?.Any(q => q.Id == l) == true
                                                              || chains?.CanReach(l, w.Host.Class, done) != false)).ToList();
            foreach (var id in mine)
            {
                if (never.Contains(id))
                    break;
                // Звено в другой локации или в «не брать» обрывает цепочку; само задание строки игрок выбрал сам — делаем всегда
                if (variants is null && id != row.Id && !taken.Contains(id) && LinkStop(c, id) is { } why)
                {
                    notes[row.Id] = $"дальше {why} — добавьте это звено отдельной строкой";
                    break;
                }
                pending.Add(id);
                if (!rank.ContainsKey(id))
                    (rank[id], linkAt[id]) = (i, order.IndexOf(id));
            }
            if (group.Length > 0 && (jade is null ? Holds(pending, taken, w.Host.Status) : pending.Count > 0 && !Helps(c, jade, pending, taken)))
            {
                held.Add(row.Id);
                at[i] = jade is null ? (order.IndexOf(pending[0]), pending[0]) : (0, jade.Common);
            }
            // «Одно из» без выбора: строка ждёт игрока, а не застряла. Игра задание и так не даёт (мал уровень, никогда) — её причина важнее
            if (variants is null && pending.Count > 0 && !taken.Contains(pending[0]) && !_refusedCodes.ContainsKey(pending[0]) && OptionWait(c, pending[0]) is { } ask)
            {
                var text = group.Length == 0 ? ask.Text : ask.Choice ? $"{w.Host.Name} — {ask.Text}" : $"{w.Host.Name}: {ask.Text}";
                notes[row.Id] = ask.Choice ? $"{Notes.Core.Brain.Team.TeamPlanner.ForkWait}: {text}" : text;
                if (group.Length > 0)
                    choices[i] = notes[row.Id];
            }
            // В группе — когда строку не держит никто: до того я помогаю
            if (!unread && jade is not null && pending.Count > 0 && !Mates(c, group, row.Id))
            {
                if (ClosedToday(c, jade, pending, taken) is { } no)
                {
                    // Вариант прошлого уровня в этот запуск сдан (в группе — и чей-то ещё) — строка сделана, хоть новый сегодня и не взять
                    queue.Complete(row, done: group.Length > 0 || jade.Ids.Any(_handed.ContainsKey), OnlyIn(row, jade.Ids));
                    if (group.Length == 0)
                        _closed.Add($"{LinkTitle(pending[0])} — {no}");
                    c.Log.Warning($"Очередь: {LinkTitle(pending[0])} — {no}, строку закрываю (задание {pending[0]})");
                    continue;
                }
                if (group.Length > 0 && !held.Contains(row.Id) && jade.VariantAt(w.Host.Level) is null)
                    notes[row.Id] = "никому в группе не по уровню";
            }
            // Список заданий ещё не готов (вход в мир) — что у меня сделано, не знаю: строку держу, чтобы группа не закрыла её без меня
            if (group.Length > 0 && unread)
                held.Add(row.Id);
            if (pending.Count == 0 && !notes.ContainsKey(row.Id))
            {
                // Развилка в конце чужой цепочки — не мой выбор
                var fork = path is { End: QuestChainEnd.Fork } && chain.All(l => done.Contains(l) || mine.Contains(l)) ? path : null;
                // В группе выбора ждёт строка всех: я её держу, ветку другого группа без меня не делает и строку не закрывает
                if (fork is not null && group.Length > 0)
                {
                    notes[row.Id] = choices[i] = $"{Notes.Core.Brain.Team.TeamPlanner.ForkWait}: {w.Host.Name} — {string.Join(" или ", fork.Branches.Select(LinkTitle))}";
                    held.Add(row.Id);
                }
                else if (fork is not null)
                    notes[row.Id] = $"{Notes.Core.Brain.Team.TeamPlanner.ForkWait}: дальше {string.Join(" или ", fork.Branches.Select(LinkTitle))}";
                // Цепочки ещё читаются — по одному заданию строку не закрываем; в группе — пока в ней есть дело у другого участника
                else if (!unread && !order.Any(unsure.Contains) && !Mates(c, group, row.Id))
                {
                    queue.Complete(row, links: OnlyIn(row, jade?.Ids ?? order));
                    c.Log.Info($"Очередь: {LinkTitle(row.Id)} — сделано");
                    continue;
                }
            }
            rows.Add(new QueueRow(row, path, pending));
        }
        queue.Notes = notes;
        _queueLinks = links;
        foreach (var gone in _handed.Keys.Where(id => !links.Contains(id)).ToList())
            _handed.Remove(gone);
        // Строк нет (пройдена, очищена, пуста при «Старт») — очередь всё равно действует: бот сдаёт готовое и встаёт (QueueIdle), а не
        // берёт задания сам
        _queueRun = new QueueRun(queue, rank, rows) { LinkAt = linkAt, Group = group, Version = state.Version, Edits = state.Edits, RowIds = state.Rows.Select(r => r.Id).ToList(), Held = held, Links = at, Choices = choices,
            Waits = notes.Where(n => n.Value.StartsWith(Notes.Core.Brain.Team.TeamPlanner.ForkWait)).Select(n => n.Key).ToList() };
        // Провалено — только если задания сейчас нет в журнале: отметка «провалено» остаётся в списке сданных и после того, как его взяли снова
        // Игра даёт взять снова — не застряло: возьмёт заново (в группе остальные помогут и подождут); в группе не даёт — он помогает
        foreach (var failed in w.QuestsDone?.Where(d => group.Length == 0 && d.Failed && rank.ContainsKey(d.Id) && !taken.Contains(d.Id) && !queue.IsStuck(d.Id, c.Now)
                                                        && w.AvailableQuests?.Any(q => q.Id == d.Id) != true && _offers?.Any(q => q.Id == d.Id) != true) ?? [])
            Stuck(c, failed.Id, "провалено");
        // Просили, а чем кончилось — не видно: второй раз не просим (Offers), решает игрок. Не даёт игра — причина её, а не «не видно»
        foreach (var id in rank.Keys.Concat(_unclear.Keys).Distinct().ToList())
        {
            if (!rank.ContainsKey(id) || queue.Asked(w.Host.Name, id) != false || taken.Contains(id) || _journalSeen.ContainsKey(id)
                || _refusedCodes.ContainsKey(id) || queue.IsStuck(id, c.Now))
                _unclear.Remove(id);
            else if (!_unclear.TryGetValue(id, out var since))
                _unclear[id] = c.Now;
            else if (c.Now - since >= JournalGone)
                Stuck(c, id, Unclear, once: true, forever: true);
        }

        // Звенья строки, которых нет в других строках
        List<int> OnlyIn(QuestQueueRow row, IEnumerable<int> ids)
            => ids.Except(state.Rows.Where(r => r != row).SelectMany(r => PreparedOf(r.Id)?.Ids
                ?? (r.Chain && chains is not null ? chains.Path(r.Id, w.Host.Class, chosen).Links : [r.Id]))).ToList();
    }

    private const string Unclear = "просил один раз, но не видно, засчиталось ли: взятие могло не пройти, а задание — провалиться. Проверьте в игре; не засчиталось — нажмите «Повторить»";

    // Сдал (или выполнилось сразу при взятии): задание и его родители, которые ушли из журнала вместе с ним. Журнал весь пуст, хотя в нём
    // было и другое, — это не сдача, а непрочитанный журнал
    private void HandedIn(BrainContext c, IReadOnlyList<QuestInfo> quests, int task)
    {
        var was = _journalNow ?? [];
        var gone = new List<int> { task };
        for (var q = was.FirstOrDefault(q => q.Id == task); q is { ParentId: not 0 } && gone.Count < 8; q = was.FirstOrDefault(p => p.Id == q.ParentId))
            gone.Add(q.ParentId);
        if (quests.Count == 0 && was.Any(q => !gone.Contains(q.Id)))
            return;
        foreach (var id in gone.Where(id => quests.All(q => q.Id != id)))
        {
            _handed[id] = c.Now;
            // Игра этого не помнит — записываем сразу: окно закроют раньше, чем закроется строка
            if (_queueLinks.Contains(id) && ChainOf(id) is null && ByJournal(id, c.World.QuestsDone is null))
                _queueOf?.MarkAsked(c.World.Host.Name, id, done: true);
        }
    }

    // Строку держу (в группе): первое несделанное звено взято или игра не сказала, что не даст его никогда (мал уровень — подрасту)
    private bool Holds(List<int> pending, ICollection<int> taken, int? status)
        => pending.Count > 0 && (taken.Contains(pending[0])
                                 || !(_refusedCodes.TryGetValue(pending[0], out var code) && QuestRefusals.Never(code, status, Card(pending[0]))));

    // Держит ли строку другой участник группы: на связи — по свежим фактам; вылетел, перезаходит или бот остановлен игроком — по
    // последним (не вернулся за «Ждать вылетевшего» — группа встаёт, строку без него не закрываем); фактов нет совсем (бот в этом окне
    // не запускался) — держит все. Не держит, кто вышел из группы
    private bool Mates(BrainContext c, string group, int row)
    {
        if (group.Length == 0 || _team is null || _groups is null)
            return false;
        var me = c.World.Host.Name;
        foreach (var tab in _groups.Members(group).Where(t => !string.Equals(t.Nick, me, StringComparison.OrdinalIgnoreCase)))
        {
            if (_team.Of([tab.Nick], c.Now).FirstOrDefault() is { } fresh)
            {
                if (fresh.Rows.Contains(row))
                    return true;
                continue;
            }
            if (_team.Last(tab.Nick) is not { } last || last.Rows.Contains(row))
                return true;
        }
        return false;
    }

    // Сделано «по журналу»: задание было в журнале, а теперь его нет JournalGone (одно пустое чтение — не в счёт); в группе — только у себя.
    // Которое отдаёт монеты или вещи и засчитывается само — сразу, как пропало; не сразу, только если с ним опустел весь журнал
    // (was — прошлый): это перезаход
    private void WatchJournal(QuestQueue queue, IReadOnlyList<QuestInfo> quests, IReadOnlyList<QuestInfo> was, BrainContext c, bool noList)
    {
        var (now, me) = (c.Now, c.World.Host.Name);
        foreach (var q in quests.Where(q => q.ParentId == 0 && ByJournal(q.Id, noList) && ChainOf(q.Id) is null))
        {
            _journalSeen[q.Id] = null;
            // В журнале — ответ виден, отметка больше не нужна. Кроме того, что засчитается само: пропадёт, пока бот закрыт, — чем
            // кончилось, не узнать
            if (queue.Asked(me, q.Id) is { } asked && Card(q.Id) is { } card
                && (asked || card.Gives != true && quests.All(p => p.ParentId != q.Id || Card(p.Id) is { Gives: not true })))
                queue.MarkAsked(me, q.Id, done: null);
            if (queue.Stuck.TryGetValue(q.Id, out var stuck) && stuck.Why == (GroupKey(c).Length > 0 ? $"у {me}: {Unclear}" : Unclear))
                queue.Unstick(q.Id);
            if (Card(q.Id)?.Quest.Options.FirstOrDefault(o => quests.Any(p => p.Id == o.Id)) is { } part)
                _journalPart[q.Id] = part.Id;
            _journalItems[q.Id] = Math.Max(ItemsHave(c, SeenPart(q.Id)), _journalItems.TryGetValue(q.Id, out var had) ? had : 0);
        }
        foreach (var id in _journalSeen.Keys.Where(id => quests.All(q => q.Id != id)).ToList())
        {
            var first = _journalSeen[id] is null;
            var since = _journalSeen[id] ??= now;
            var part = SeenPart(id);
            var gives = Card(part)?.Gives == true;
            // Могло и провалиться (время, смерть): вещи остались — сделанным не считаем, решает игрок. Сумка отстаёт от журнала — ждём
            var kept = gives && (CanFail(id) || CanFail(part))
                       && _journalItems.TryGetValue(id, out var had) && had > 0 && ItemsHave(c, part) >= had;
            var lost = LostPaid(id);
            // Платное без сдачи NPC: пока ждём JournalGone, окно могут закрыть — второй раз не платим. Дальше отметку сменит итог
            if (first && _queueLinks.Contains(id) && queue.Asked(me, id) is null && Card(id) is { CanRedo: true, NoTurnIn: true } && (Costs(id) || Costs(part)))
                queue.MarkAsked(me, id, done: false);
            if (now - since < JournalGone && !(gives && !kept && (quests.Count > 0 || first && was.All(q => q.Id == id || q.Id == part))))
                continue;
            _journalSeen.Remove(id);
            _journalPart.Remove(id);
            _journalItems.Remove(id);
            if (!_queueLinks.Contains(id))
                continue;
            var unclear = gives && Card(id)?.CanRedo == true && kept || lost;
            queue.MarkAsked(me, id, done: !unclear);
            if (unclear)
                _unclear[id] = default;
        }
    }

    private bool CanFail(int id) => Card(id) is { FailOnDeath: true } or { Quest.TimeLimit: > 0 };

    // Повторяемое, за взятие которого платишь (билет, взнос), пропало из журнала не сдачей: провалено — второй раз не платим, решает игрок
    private bool LostPaid(int id)
        => Card(id)?.CanRedo == true && !_handed.ContainsKey(id) && Card(SeenPart(id))?.Gives != true
           && (CanFail(id) || CanFail(SeenPart(id)))
           && (Costs(id) || Costs(SeenPart(id)));

    // За взятие платишь: деньги или предметы
    private bool Costs(int id) => Card(id) is { NeedMoney: > 0 } or { NeedItems.Count: > 0 };

    private int ItemsHave(BrainContext c, int task)
        => Card(task)?.Quest.Items.Sum(i => c.World.Inventory.Where(b => b.Tid == i.Tid).Sum(b => b.Count) + c.World.QuestItemCount(i.Tid)) ?? 0;

    private int SeenPart(int id) => _journalPart.TryGetValue(id, out var part) ? part : id;

    // Повторяемое, что засчитывается само, пропало из журнала, а «сделано» ещё ждёт JournalGone: игра уже даёт его снова — не берём, иначе
    // отдали бы вещи и деньги второй раз. Может провалиться (время, смерть) и ничего не стоит — берём: пропасть оно могло и провалившись
    private bool Finishing(int id)
        => _journalSeen.TryGetValue(id, out var gone) && gone is not null
           && (LostPaid(id) || Card(SeenPart(id)) is { Gives: true } or { NoTurnIn: true, FailOnDeath: not true, Quest.TimeLimit: 0 });

    // Чем кончилось, скоро станет видно — ждём
    private bool Pending(int id) => Finishing(id) || _unclear.ContainsKey(id);

    // Повторяемое, которое отдаёт монеты или вещи и засчитывается само: игра даёт его снова — просим один раз (у варианта
    // «одно из» повторяется его родитель)
    private bool AskOnce(int id) => Card(id) is { Gives: true } && Card(DeferKey(id, accept: true)) is { CanRedo: true };

    // Игра не пишет задание в сданные (дневные, повторяемые) или списка сданных нет — «сделано» по журналу
    private bool ByJournal(int id, bool noList)
    {
        if (noList)
            return true;
        if (_byJournal.TryGetValue(id, out var by))
            return by;
        // Карточки ещё нет (игра грузится) — не запоминаем: иначе повторяемое до «Стоп» считалось бы сданным
        return Card(id) is { } card && (_byJournal[id] = QuestQueue.ByJournal(card));
    }

    // Почему звено обрывает строку-цепочку: в «не брать» или в другой локации; null — не обрывает
    private string? LinkStop(BrainContext c, int id)
    {
        if (Card(id) is not { } card)
            return null;
        if (c.Settings.Quests.Skips(card.Quest.Name))
            return $"звено {QuestPlanner.Title(card.Quest)} в «не брать»";
        return WhereOf(id)?.Elsewhere is { } where ? $"звено {QuestPlanner.Title(card.Quest)} в другой локации ({where})" : null;
    }

    private QuestWhere? WhereOf(int id)
    {
        if (!_whereOf.TryGetValue(id, out var where))
            _whereOf[id] = where = Card(id) is { } card ? QuestPlaces.Where(card, Card, _guide.Points, _guide.Mines?.Invoke() ?? MineSources.Empty) : null;
        return where;
    }

    private string LinkTitle(int id) => Card(id)?.Quest is { } q ? QuestPlanner.Title(q) : $"задание {id}";

    // Название, как в журнале игры: у взятого с подзаданиями — текущее подзадание (часть родителя)
    private string ShownTitle(int id)
        => _journalNow is { } journal && journal.Any(q => q.Id == id) && Control.QueueJson.CurrentPart(journal, id) is { } part
            ? $"{QuestPlanner.Title(part)} (часть {LinkTitle(id)})" : LinkTitle(id);

    // Звено очереди, к которому относится задание (само или родитель); не из очереди — null
    private int? QueueLink(BrainContext c, QuestInfo quest)
    {
        if (_queueRun is not { } run)
            return null;
        for (var (q, depth) = (quest, 0); q is not null && depth < 8; depth++)
        {
            if (run.Rank.ContainsKey(q.Id))
                return q.Id;
            q = q.ParentId == 0 ? null : ParentOf(c, q.ParentId);
        }
        return null;
    }

    private int? QueueRank(BrainContext c, QuestInfo quest) => QueueLink(c, quest) is { } link ? _queueRun!.Rank[link] : null;

    private bool QueueStuck(BrainContext c, QuestInfo quest) => QueueLink(c, quest) is { } link && _queueRun!.Queue.IsStuck(link, c.Now);

    // Сдачу сейчас нельзя (отложена, застряла) — не в счёт «5 готовых»
    private bool TurnInHeld(BrainContext c, QuestInfo quest) => Later(c, quest.Id) || _blocked.ContainsKey(quest.Id) || QueueStuck(c, quest);

    // Звено застряло: строка ждёт повтора (QuestQueue.StuckRetry; с третьего раза — «Повторить»), бот идёт к следующей
    // В группе застревает строка у всей группы (всё вместе): в причине — у кого (whole — причина общая, ник не нужен)
    // queue и group — когда очередь этого хода ещё не посчитана (QueueTick)
    private void Stuck(BrainContext c, int link, string why, bool whole = false, bool once = false, bool forever = false, QuestQueue? queue = null, string? group = null)
    {
        if ((group ?? _queueRun!.Group).Length > 0 && !whole)
            why = $"у {c.World.Host.Name}: {why}";
        var stuck = (queue ?? _queueRun!.Queue).MarkStuck(link, why, c.Now, once, forever);
        _stuckMarked.Add(link);
        c.Log.Warning($"Очередь: {ShownTitle(link)} застряло — {why}; "
                      + (stuck.Until is { } until ? $"повтор в {until.ToLocalTime():HH:mm}" : (forever ? "" : $"{stuck.Tries} раза подряд — ") + "только по «Повторить»")
                      + ", иду к следующему");
        (_plan, _offers) = (null, null);
    }

    // Группа: NPC не принял сдачу у меня. Пока группа её сдаёт и может кто-то другой, строка не застряла — досдают; некому (или группу
    // увёл игрок, лимит времени) — застряла у всех (раз на всех): группа вернётся к ней через QuestQueue.StuckRetry
    private void TurnInRefused(BrainContext c, Team.TeamTask? step)
    {
        foreach (var (task, link, why) in _turnInRefused.Select(r => (r.Key, r.Value.Link, r.Value.Why)).ToList())
        {
            // У подготовленного квеста номера у всех свои — по общему
            var common = PreparedOf(link)?.Common;
            if (step is { Step.Kind: QuestStepKind.TurnIn } && Same(step.Step) && _mates.Any(m => m.Steps.Any(s => s is { Ready: true, Kind: QuestStepKind.TurnIn } && Same(s))))
                continue;
            _turnInRefused.Remove(task);
            if (_queueRun is { Group.Length: > 0 })
                Stuck(c, link, why, once: true);

            bool Same(Team.TeamStep s) => common is null ? s.Quest == task : s.Root == common;
        }
    }

    // Остановка из-за одного задания: из очереди — строка застряла, бот идёт дальше; иначе — стоп, как без очереди
    private bool StopOrStuck(BrainContext c, QuestInfo quest, string stop, string why)
    {
        if (QueueLink(c, quest) is not { } link)
            return c.RequestStop(stop);
        Stuck(c, link, why);
        return true;
    }

    // То же по номеру задания (взять — номер предложения, сдать — взятого)
    private bool StopOrStuck(BrainContext c, int task, string stop, string why)
    {
        if (ChainOf(task) is not null)
            return CircleFail(c, why);
        if (QueueLinkOf(c, task) is not { } link)
            return c.RequestStop(stop);
        Stuck(c, link, why);
        return true;
    }

    // Звено очереди по номеру задания: взятое — по нему и родителям, нет в журнале — само звено; не из очереди — null
    private int? QueueLinkOf(BrainContext c, int task)
        => c.World.Quests?.FirstOrDefault(q => q.Id == task) is { } quest ? QueueLink(c, quest)
            : _queueRun?.Rank.ContainsKey(task) == true ? task : null;

    // Отсрочки бота у звена и его подзаданий — снять: оно снова в работе
    private void Release(BrainContext c, int id)
    {
        foreach (var task in _later.Keys.Concat(_blocked.Keys).Concat(_refused.Keys).Distinct().Where(t => t == id || QueueLinkOf(c, t) == id).ToList())
        {
            _later.Remove(task);
            _blocked.Remove(task);
            _refused.Remove(task);
            _turnInRefused.Remove(task);
        }
        (_plan, _offers) = (null, null);
    }

    // Задания, которые проверять «можно взять»: несделанные звенья строк, кроме взятых и застрявших
    private List<QuestInfo> QueueOffers(BrainContext c)
    {
        var run = _queueRun!;
        return run.Rank.Keys.Where(id => c.World.Quests?.Any(q => q.Id == id) != true && !run.Queue.IsStuck(id, c.Now)
                                         && !Finishing(id))
            .Select(id => Card(id)?.Quest).OfType<QuestInfo>().ToList();
    }

    // Группа отложила задания строк (кто-то не может): заметка строки — кто и почему (страница, итог очереди)
    private void BlockedNotes(BrainContext c, IReadOnlyList<Team.TeamBlocked> blocked)
    {
        if (_queueRun is not { } run)
            return;
        var notes = run.Queue.Notes.ToDictionary(n => n.Key, n => n.Value);
        foreach (var b in blocked)
            if (run.Rows.FirstOrDefault(r => r.Row.Id == b.Root || PreparedOf(b.Root)?.Has(r.Row.Id) == true || r.Pending.Contains(b.Root) || QueueLinkOf(c, b.Root) is { } l && r.Pending.Contains(l)) is { } row)
                notes[row.Row.Id] = b.Why;
        run.Queue.Notes = notes;
    }

    // Почему строка ждёт, если в плане у неё нет ни одного шага: застряло, игра не даёт (мал уровень, журнал полон…), ждёт выбора
    // игрока (вариант «одно из» или ветка развилки не выбраны), придёт само после прошлого звена
    private void QueueNotes(BrainContext c, QuestPlan plan)
    {
        if (_queueRun is not { Group.Length: 0 } run)
            return;
        var notes = run.Queue.Notes.ToDictionary(n => n.Key, n => n.Value);
        var planned = plan.Steps.Select(s => QueueLink(c, s.Quest)).OfType<int>().ToHashSet();
        foreach (var (row, path, pending) in run.Rows.Where(r => r.Pending.Count > 0 && !notes.ContainsKey(r.Row.Id)))
        {
            var quest = PreparedOf(row.Id);
            if (pending.Any(id => planned.Contains(id) && !_preparedWhy.ContainsKey(id) && !(quest is not null && run.Queue.IsStuck(id, c.Now))))
                continue;
            // У подготовленного квеста звенья независимы (уровень прошлый и нынешний): почему ждёт каждое
            notes[row.Id] = quest is not null && pending.Count > 1
                ? string.Join("; ", pending.Select(id => $"{quest.LevelOf(id)} ур. — {Why(id, path)}")) : Why(pending[0], path);
        }
        run.Queue.Notes = notes;

        string Why(int id, QuestChain? path)
        {
            var code = _refusedCodes.TryGetValue(id, out var refused) ? refused : (uint?)null;
            return _preparedWhy.TryGetValue(id, out var lack) ? lack
                : run.Queue.Stuck.TryGetValue(id, out var stuck) && run.Queue.IsStuck(id, c.Now) ? $"застряло: {stuck.Why}"
                : c.World.Quests?.Any(q => q.Id == id) == true ? $"{LinkTitle(id)} взято — жду"
                : code is 4 or 5 ? $"{LinkTitle(id)}: {QuestRefusals.Text(code.Value, Card(id))} — сдайте готовое: бот сдаёт только из очереди, добавьте готовые задания в очередь"
                : code is 18 && QuestChoices.Owner(id, Card) is var owner && owner != id ? $"{LinkTitle(id)} — вариант задания {LinkTitle(owner)}: уберите строку и добавьте его"
                : code is not (null or 15) ? $"{LinkTitle(id)}: {QuestRefusals.Text(code.Value, Card(id))}"
                : path is { Side.Count: > 0 } ? $"добавьте одно из заданий: {string.Join(", ", path.Side.Select(LinkTitle))}"
                : code is 15 ? $"{LinkTitle(id)}: {QuestRefusals.Text(15, Card(id))}"
                : $"{LinkTitle(id)} придёт само после прошлого звена";
        }
    }

    // Список заданий игры не готов: что сделано и что дальше, не знаю — стою, а не «делать нечего». В группе с готовыми участниками сюда не
    // доходит: для них я выпавший с этой причиной (QuestFacts.Errand). Дольше UnreadLimit — стоп с причиной
    private bool QueueUnread(BrainContext c)
    {
        Status = $"очередь: {Unread}";
        if (c.Now - _unreadSince < UnreadLimit)
            return false;
        var text = $"Очередь: список заданий игры не готов уже {UnreadLimit.TotalMinutes:0} мин — перезапустите клиент и нажмите «Старт»";
        if (_queueRun!.Group is { Length: > 0 } group && _team is not null)
            return QueueEndGroup(c, group, text, tell: true);
        c.Alarm("quest-queue-end", text);
        return c.RequestStop(text);
    }

    // По очереди делать нечего: застрявшее ждёт повтора по времени или взятое засчитается само — ждём; иначе стоп с итогом. Сразу
    // после сдачи следующее звено может ещё не прийти — стоп только после QueueIdleWait подряд
    private bool QueueIdle(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        var run = _queueRun!;
        if (c.Now - _queueIdleAt > QueueIdleGap)
            _queueIdleSince = null;
        _queueIdleAt = c.Now;
        // Очередь поменялась после расчёта хода или с начала ожидания (строки добавил игрок, другой участник собрал) — сначала посчитать
        // заново
        if (Status is not null || run.Queue.State.Version != run.Version || _queueIdleSince is not null && _queueIdleVersion != run.Version)
        {
            _queueIdleSince = null;
            return false;
        }
        // В группе — и у остальных: я своё сдал, а строка ждёт того, кому NPC не принял
        var held = run.Group.Length > 0 ? _mates.SelectMany(m => m.Links?.Values.SelectMany(l => PreparedOf(l.Quest)?.Ids ?? [l.Quest]) ?? []) : [];
        var retry = run.Rank.Keys.Concat(held).Concat(run.Rows.Select(r => PreparedOf(r.Row.Id)).Where(q => q?.Chain is not null).Select(q => q!.Common)).Select(id => run.Queue.Stuck.TryGetValue(id, out var s) ? s.Until : null).Where(u => u > c.Now).Min();
        if (retry is { } at)
        {
            Status = $"очередь: делать нечего — жду повтора застрявшего в {at.ToLocalTime():HH:mm}";
            _queueIdleSince = null;
            return false;
        }
        if (run.Rank.Keys.Any(Pending))
        {
            Status = "очередь: жду — задание засчитывается само";
            _queueIdleSince = null;
            return false;
        }
        // У участника задание строки засчитается само — ждём его: своё я сделал, а строка не закрыта
        if (run.Group.Length > 0 && _mates.FirstOrDefault(m => m.Waits && m.Rows.Count > 0) is { } waits)
        {
            Status = $"очередь группы: жду — у {waits.Nick} задание засчитается само";
            _queueIdleSince = null;
            return false;
        }
        // Галка «собирать по окончании» (у группы — своя, в groups.json) — новая очередь, если эта кончилась сама или была пуста при
        // «Старт»; строки убрал игрок на ходу («Очистить», ✕) — встать: он, скорее всего, составит свою. Собрать нечего —
        // стоп, а не круг (собранное уже в очереди второй раз не берётся)
        var group = run.Group.Length > 0 && _team is not null ? run.Group : null;
        var auto = group is null ? c.Settings.Quests.AutoGather : _groups!.AutoGatherOf(group);
        var byPlayer = run.Queue.State.Rows.Count == 0 && run.Queue.EmptiedByPlayer && _queueHadRows;
        var gathered = auto && !byPlayer;
        // Уже ждём выбора игрока, и ничего не поменялось
        var choice = ChoiceText(run);
        if (choice is not null && _choiceWait == (run.Version, gathered))
            return WaitChoice(c, group, choice.Value);
        // В группе свой сбор — на табло сразу: новую очередь соберёт тот, кто первым дождётся, из сборов всех
        if (_queueIdleSince is null && gathered && group is not null)
            _team!.PublishFill(new MemberFill(c.World.Host.Name, c.World.Host.Level, CollectMine(c, quests)), c.Now);
        if (_queueIdleSince is null)
            (_queueIdleSince, _queueIdleVersion) = (c.Now, run.Version);
        // Пустая очередь — встать сразу (ждать следующего звена нечего); с галкой автосбора — как обычно
        if (c.Now - _queueIdleSince < QueueIdleWait && !(run.Queue.State.Rows.Count == 0 && !gathered))
        {
            Status = "очередь: смотрю, что дальше";
            return false;
        }
        if (gathered && group is not null)
        {
            // Сборы всех, у кого бот запущен, — ждём до FillWait: иначе «мал уровень» и «только общие» посчитаются без них
            var fills = _team!.Fills(_groups!.Members(group).Select(m => m.Nick), c.Now);
            var late = _groups.Members(group).Where(m => m.Started && fills.All(f => !string.Equals(f.Nick, m.Nick, StringComparison.OrdinalIgnoreCase)))
                .Select(m => m.Nick).ToList();
            if (late.Count > 0 && c.Now - _queueIdleSince < QueueIdleWait + FillWait)
            {
                Status = $"очередь группы: жду, что соберут {string.Join(", ", late)}";
                return false;
            }
            if (!run.Queue.TryStartGather())
            {
                Status = "очередь группы: собирает другой участник";
                return false;
            }
            try
            {
                GatherGroup(c, run.Queue, group, late);
            }
            finally
            {
                run.Queue.EndGather();
            }
            // Строки появились (собрал я или другой участник раньше меня) — дальше по ним
            if (run.Queue.State.Version != run.Version && run.Queue.State.Rows.Count > 0)
            {
                (_queueIdleSince, Status) = (null, "очередь группы: собрана новая");
                return false;
            }
        }
        else if (gathered && GatherQueue(c, quests) > 0)
        {
            (_queueIdleSince, Status) = (null, "очередь: собрал новую");
            return false;
        }
        if (choice is not null)
        {
            _choiceWait = (run.Version, gathered);
            return WaitChoice(c, group, choice.Value);
        }
        var text = byPlayer ? "Очередь убрана — останавливаюсь" : QueueEnd(run.Queue, gathered, auto);
        if (run.Group.Length > 0 && _team is not null)
            return QueueEndGroup(c, run.Group, byPlayer ? "очередь группы убрана — группа встаёт" : text, _queueHadRows && !byPlayer);
        // Одно сообщение на конец очереди; пустая при «Старт» или убрана игроком — без Telegram: он сам у окна
        if (_queueHadRows && !byPlayer)
            c.Alarm("quest-queue-end", text);
        return c.RequestStop(text);
    }

    // Что в очереди ждёт выбора игрока (в группе — и у остальных): «строка — варианты» и сами строки; ничего — null
    private (string Text, ICollection<int> Rows)? ChoiceText(QueueRun run)
    {
        var ids = run.Queue.State.Rows.Select(r => r.Id).ToList();
        var asks = (run.Group.Length > 0 && _facts is { } mine
            ? _mates.Append(mine).Select(m => m.InRows(ids)).SelectMany(m => m.Choices).Select(a => (Row: ids[a.Key], Ask: a.Value))
            : run.Waits.Where(run.Queue.Notes.ContainsKey).Select(id => (Row: id, Ask: run.Queue.Notes[id])))
            .Where(a => a.Ask.StartsWith(Notes.Core.Brain.Team.TeamPlanner.ForkWait)).ToList();
        var text = string.Join("; ", asks.OrderBy(a => ids.IndexOf(a.Row)).ThenBy(a => a.Ask, StringComparer.Ordinal)
            .Select(a => $"{ShownTitle(a.Row)}: {a.Ask.Substring(Notes.Core.Brain.Team.TeamPlanner.ForkWait.Length).TrimStart(':', ' ')}"));
        return text.Length > 0 ? (text, asks.Select(a => a.Row).ToHashSet()) : null;
    }

    // Строки очереди и почему каждая ждёт. В группе строку держит и другой: что мешает ему — по его фактам
    private List<(int Id, string Text)> RowWhys(QuestQueue queue)
    {
        var notes = queue.Notes;
        var ids = queue.State.Rows.Select(r => r.Id).ToList();
        var members = _queueRun!.Group.Length > 0 && _facts is { } mine ? _mates.Append(mine).Select(m => m.InRows(ids)).ToList() : [];
        // В группе заметка о застрявшем — только «шаг пока не сделать»: сначала сама причина
        string Why(int id) => (members.Count == 0 && notes.TryGetValue(id, out var own) ? own : null) ?? (StuckWhy(id) is { } stuck ? $"застряло: {stuck}" : null)
            ?? (notes.TryGetValue(id, out var note) ? note : null) ?? Notes.Core.Brain.Team.TeamPlanner.RowWhy(members, ids.IndexOf(id)) ?? "делать нечего";
        // Звено строки застряло — у меня или у того, кто её держит
        string? StuckWhy(int id) => _queueRun.Rows.Where(r => r.Row.Id == id).SelectMany(r => r.Pending)
            .Concat(members.Where(m => m.Links?.ContainsKey(ids.IndexOf(id)) == true).Select(m => m.Links![ids.IndexOf(id)].Quest))
            .Where(link => queue.IsStuck(link, _queueIdleAt)).Select(link => queue.Stuck.TryGetValue(link, out var s) ? s.Why : null).FirstOrDefault(why => why is not null);
        return ids.Select(id => (id, $"{ShownTitle(id)} — {Why(id)}")).ToList();
    }

    // Делать нечего, пока игрок не выберет на странице: не останавливаемся, стоим вне зон мобов, которые нападают сами; напали на своего —
    // помогаем. В Telegram и лог — один раз на ожидание (в группе — от одного участника). Выбрал — очередь поменялась, план посчитает шаг
    private bool WaitChoice(BrainContext c, string? group, (string Text, ICollection<int> Rows) wait)
    {
        var choice = wait.Text;
        if (_queueRun!.Queue.TakeChoiceNotice(c.Now))
        {
            var rest = RowWhys(_queueRun.Queue).Where(r => !wait.Rows.Contains(r.Id)).Select(r => r.Text).ToList();
            c.Alarm($"quest-choice-{choice}", $"{(group is null ? "" : $"Группа {group}: ")}Очередь: жду вашего выбора на странице заданий — {choice}. Выберете — продолжу сам"
                                              + (rest.Count > 0 ? $". Остальные строки тоже ждут: {string.Join("; ", rest)}" : ""));
        }
        Status = $"очередь: жду вашего выбора на странице заданий — {choice}";
        if (Hitting(c) is { } hit)
            return Strike(c, hit, FightRank.Together);
        (_gathering, _mineId, _nothingToDig) = (true, 0, 0);
        return Retreat(c, c.World.Mobs.Where(DangerZones.Aggressive).ToList(), "моба", (mob, at) => $"рядом {mob.Name} — в {mob.Position.DistanceTo(at):0} м, нападает сам");
    }

    // Конец очереди группы: стоп всей группы (табло остановит остальных), в Telegram — одно сообщение на группу и только если в очереди
    // были строки и её не убрал игрок
    private bool QueueEndGroup(BrainContext c, string group, string text, bool tell)
    {
        _team!.Stop(group, text, c.Now);
        c.Log.Info($"Группа {group}: {text}");
        if (_team.TakeStopNotice(group) && tell)
            c.Alarm("quest-queue-end", $"Группа {group}: {text}");
        return c.RequestStop($"Группа {group}: {text}");
    }

    // Почему встаём: очередь пройдена или пуста, или в ней ничего не сделать (что сделано, что ждёт); с галкой — итог автосбора
    private string QueueEnd(QuestQueue queue, bool gathered, bool auto)
    {
        var rows = queue.State.Rows;
        var text = rows.Count > 0
            ? $"Очередь: делать больше нечего (сделано строк {queue.DoneCount}); ждут: "
              + string.Join("; ", RowWhys(queue).Select(r => QuestStuck.Stopped(r.Text)))
            : queue.DoneCount > 0 || _closed.Count > 0 ? $"Очередь пройдена: сделано строк {queue.DoneCount}"
            : auto ? "Очередь пуста"
            : "Очередь пуста — добавьте квесты на странице заданий (вкладка «Очередь») или включите там «Собирать автоматически по окончании»";
        if (rows.Count > 0 && !text.Contains("«Старт»"))
            text += ". Исправите — нажмите «Старт»";
        if (_closed.Count > 0)
            text += $"; закрыты: {string.Join("; ", _closed)}";
        return gathered && queue.Gathered is { } gather ? $"{text}. {QuestAutoFill.Text(gather)}" : text;
    }

    // Собрать очередь самому (QuestAutoFill): план по взятым и тем, что игра даёт сейчас, — в конец очереди. Сколько строк добавлено
    private int GatherQueue(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        var queue = _queueRun!.Queue;
        var added = QuestAutoFill.Gather(queue, CollectMine(c, quests), QuestQueue.LinksOf(_guide.Chains?.Invoke(), c.World.Host.Class, _chosen, PreparedLinks(c)), LinkTitle, c.Now);
        c.Log.Info($"Очередь: {QuestAutoFill.Text(queue.Gathered!)}");
        return added;
    }

    // Автосбор группы: сборы участников со свежими сборами на табло (бот которого стоит — не в счёт) — в одну очередь по «Заданиям
    // группы»; итог — в лог
    private void GatherGroup(BrainContext c, QuestQueue queue, string group, IReadOnlyList<string> late)
    {
        var nicks = _groups!.Members(group).Select(m => m.Nick).ToList();
        var fills = _team!.Fills(nicks, c.Now);
        var fill = QuestAutoFill.Merge(fills, _groups.ScopeOf(group), Card, _guide.Prepared, nicks.Except(fills.Select(f => f.Nick), StringComparer.OrdinalIgnoreCase).ToList());
        QuestAutoFill.Gather(queue, fill, QuestQueue.LinksOf(_guide.Chains?.Invoke(), c.World.Host.Class, _chosen, PreparedLinks(c)), LinkTitle, c.Now);
        if (late.Count > 0)
            queue.Gathered = queue.Gathered! with { Late = late };
        c.Log.Info($"Группа {group}: {QuestAutoFill.Text(queue.Gathered!)} (сборы: {string.Join(", ", fills.Select(f => f.Nick))})");
    }

    // Что собрал бы я один (QuestAutoFill.Collect): план по взятым и тем, что игра даёт сейчас
    private QuestFill CollectMine(BrainContext c, IReadOnlyList<QuestInfo> quests)
    {
        var queue = _queueRun!.Queue;
        var w = c.World;
        // Кандидаты по уровню после проверки игры; «не брать» не выкидываем здесь — его причину покажет автосбор
        var offers = QuestOffers.Takeable(w, c.Executor.Control.Calls.QuestChecks, new Settings.QuestSettings { SkipNames = [] }, out _) ?? [];
        var mines = _guide.Mines?.Invoke() ?? MineSources.Empty;
        var chains = _guide.Chains?.Invoke();
        return QuestAutoFill.Collect(new GatherFacts(w, quests, offers, Card,
            (card, at) => QuestPlaces.Of(card, _guide.Points, mines, at, w.MapFolder, w.Host.Level), c.Settings.Quests, WhereOf, queue, chains, _chosen)
            { Reached = _reached, Prepared = _guide.Prepared });
    }

    private void QueueReset()
    {
        _queueRun = null;
        _queueOf = null;
        _notToday.Clear();
        _closed.Clear();
        _handed.Clear();
        _donePrev = [];
        _journalSeen.Clear();
        _journalPart.Clear();
        _journalItems.Clear();
        _unclear.Clear();
        _queueLinks = [];
        _byJournal.Clear();
        _whereOf.Clear();
        _unreadSince = null;
        _queueHadRows = false;
        _stuckMarked.Clear();
        _queueIdleSince = null;
        _choiceWait = null;
        _flushing = false;
        CircleReset();
    }
}
