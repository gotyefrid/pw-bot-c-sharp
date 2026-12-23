using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Notes.Core.Brain.Quests;
using Notes.Core.Control;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Строка очереди заданий: задание (номер) и «вся цепочка» (<see cref="Chain"/>) или «только этот».</summary>
public sealed record QuestQueueRow(int Id, bool Chain);

/// <summary>Снимок очереди: строки по порядку и номер версии (растёт с каждой правкой — бот по нему пересчитывает план).</summary>
public sealed record QuestQueueState(IReadOnlyList<QuestQueueRow> Rows, int Version)
{
    public static readonly QuestQueueState Empty = new([], 0);

    /// <summary>
    /// Счётчик правок состава и порядка: добавить, убрать, перенести, повторить, очистить (автосбор — тоже). Строку, которую бот сделал и
    /// закрыл сам, не считает: по нему группа бросает начатый шаг и выбирает заново.
    /// </summary>
    public int Edits { get; init; }
}

/// <summary>«Повторить» или «сделать первым»: номер команды (растёт) и с каких звеньев снять отсрочки.</summary>
public sealed record QuestRetry(int Serial, IReadOnlyCollection<int> Ids)
{
    public static readonly QuestRetry None = new(0, []);
}

/// <summary>Звено застряло: почему, когда повтор (null — только по «Повторить») и сколько раз уже застревало.</summary>
public sealed record QuestStuck(string Why, DateTime? Until, int Tries);

/// <summary>
/// Очередь заданий персонажа, которую собирает игрок: бот делает только то, что в ней, сверху вниз (попутное — по дороге). Строки
/// меняются целиком (<see cref="State"/>), звенья цепочек не хранятся — их каждый раз считает <see cref="QuestChains.Path"/> по сданным,
/// поэтому состав строки сам меняется по мере сдачи. Рядом — что застряло (по номеру звена), заметки бота по строкам («ждёт выбора
/// игрока», «ждёт уровня») и счётчик сделанного: их видят страница и агент. Живёт, пока открыто окно (<see cref="QuestQueues.Shared"/>):
/// переживает «Стоп → Старт», перезапуск окна — нет.
/// </summary>
public sealed class QuestQueue
{
    /// <summary>Застряло столько раз — дальше только по «Повторить».</summary>
    public const int StuckTries = 3;

    /// <summary>Застрявшее звено бот пробует снова через столько.</summary>
    public static readonly TimeSpan StuckRetry = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private QuestQueueState _state = QuestQueueState.Empty;
    private readonly ConcurrentDictionary<int, QuestStuck> _stuck = new();
    private readonly ConcurrentDictionary<int, byte> _doneOnce = new();
    private readonly ConcurrentDictionary<(string Nick, int Id), bool> _asked = new();
    private IReadOnlyDictionary<int, string> _notes = new Dictionary<int, string>();
    private int _done;
    // Один объект: бот читает его без замка
    private QuestRetry _retried = QuestRetry.None;

    public QuestQueueState State => Volatile.Read(ref _state);

    /// <summary>
    /// Какие задания можно ставить (<see cref="QuestGate"/>): ограничено списком — только его номера и только «это задание»
    /// (цепочка привела бы чужие звенья). По умолчанию — любые.
    /// </summary>
    public QuestGate Gate { get; init; } = QuestGate.Open;

    /// <summary>Сколько строк сделано (строка уходит из очереди).</summary>
    public int DoneCount => Volatile.Read(ref _done);

    /// <summary>Застрявшие звенья: номер → почему и до когда.</summary>
    public IReadOnlyDictionary<int, QuestStuck> Stuck => _stuck;

    /// <summary>Звено застряло и время повтора ещё не пришло (или повтор только по «Повторить»).</summary>
    public bool IsStuck(int id, DateTime now) => _stuck.TryGetValue(id, out var s) && (s.Until is null || now < s.Until);

    /// <summary>
    /// Звено застряло ещё раз: повтор через <see cref="StuckRetry"/>, с <see cref="StuckTries"/>-го раза — только по «Повторить».
    /// <paramref name="once"/> — уже застрявшее ещё раз не считать: одно и то же отмечают несколько участников группы.
    /// <paramref name="forever"/> — сразу только по «Повторить».
    /// </summary>
    public QuestStuck MarkStuck(int id, string why, DateTime now, bool once = false, bool forever = false)
        => forever ? _stuck.AddOrUpdate(id, _ => new QuestStuck(why, null, 1), (_, was) => was.Until is null ? was : new QuestStuck(why, null, was.Tries + 1))
            : _stuck.AddOrUpdate(id, _ => new QuestStuck(why, now + StuckRetry, 1),
            (_, was) => once && (was.Until is null || now < was.Until) ? was
                : was.Tries + 1 is var tries && tries >= StuckTries ? new QuestStuck(why, null, tries) : new QuestStuck(why, now + StuckRetry, tries));

    private QuestGather? _gathered;
    private volatile bool _emptiedByPlayer;

    /// <summary>
    /// Строки убрал игрок («Очистить», ✕ последней строки), а не кончились сами: бот тогда сдаёт готовое и встаёт, новую очередь не
    /// собирает и в Telegram не пишет.
    /// </summary>
    public bool EmptiedByPlayer => _emptiedByPlayer;
    private int _gathering;

    /// <summary>Начать автосбор кнопкой (он идёт в фоне): false — уже идёт.</summary>
    public bool TryStartGather() => Interlocked.CompareExchange(ref _gathering, 1, 0) == 0;

    public void EndGather() => Volatile.Write(ref _gathering, 0);

    /// <summary>Последний автосбор (<see cref="QuestAutoFill"/>): что добавил и что не взял; null — не собирали.</summary>
    public QuestGather? Gathered { get => Volatile.Read(ref _gathered); set => Volatile.Write(ref _gathered, value); }

    /// <summary>Заметки бота по строкам (номер строки → почему ждёт); подменяются целиком.</summary>
    public IReadOnlyDictionary<int, string> Notes { get => Volatile.Read(ref _notes); set => Volatile.Write(ref _notes, value); }

    /// <summary>
    /// Задания, сделанные «по журналу» (повторяемые и дневные игра в сданные не пишет; на сервере без списка сданных — все): бот видел
    /// их в журнале, потом их не стало. Задание поставили в очередь снова (или очистили её) — забывается: повторяемое делается ещё раз.
    /// </summary>
    public bool DoneOnce(int id) => _doneOnce.ContainsKey(id);

    public void MarkDoneOnce(int id) => _doneOnce[id] = 0;

    /// <summary>
    /// Повторяемое, которое выполняется при взятии («Рейс» — за деньги), персонаж <paramref name="nick"/> уже просил у NPC: true — сделано,
    /// false — чем кончилось, ещё не видно; null — не просил. Игра даёт его снова и снова, поэтому второй раз не просим. Запись — здесь,
    /// а не у бота: переживает «Стоп → Старт». Забывается, когда игрок ставит задание заново, у неясного — по «Повторить».
    /// </summary>
    public bool? Asked(string nick, int id) => _asked.TryGetValue((nick, id), out var done) ? done : null;

    public void MarkAsked(string nick, int id, bool done) => _asked[(nick, id)] = done;

    /// <summary>Что персонаж так уже сделал.</summary>
    public IEnumerable<int> AskedDone(string nick) => _asked.Where(a => a.Value && a.Key.Nick == nick).Select(a => a.Key.Id);

    private void ForgetAsked(int id, bool done)
    {
        foreach (var asked in _asked.Where(a => a.Key.Id == id && a.Value == done))
            _asked.TryRemove(asked.Key, out _);
    }

    /// <summary>
    /// «Сделано» у задания считается по журналу, а не по списку сданных: игра его туда не пишет (дневные) или оно повторяемое (64250
    /// «Рудокоп» пишется, но берётся снова). Одно правило для бота и страницы; карточки нет — по списку сданных.
    /// </summary>
    public static bool ByJournal(QuestCard? card) => card is not null && (card.RecordsDone == false || card.Frequency is > 0 || card.CanRedo == true);

    public IReadOnlyCollection<int> DoneOnceIds => _doneOnce.Keys.ToList();

    /// <summary>
    /// «Повторить» и «сделать первым»: с каких звеньев снять отсрочки бота. Serial растёт с каждой командой — бот по нему видит новую.
    /// </summary>
    public QuestRetry Retried => Volatile.Read(ref _retried);

    /// <summary>
    /// Добавить строку в конец. Задание уже в очереди (все звенья новой строки уже есть в других строках) — отказ с номером строки.
    /// Строки, все звенья которых входят в новую, ею поглощаются (убираются). <paramref name="links"/> — звенья строки сейчас.
    /// </summary>
    public string Add(int id, bool chain, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title)
    {
        if (Gate.Refusal(id, null) is { } refused)
            throw new ControlException($"{title(id)}: {refused}");
        lock (_gate)
        {
            var row = new QuestQueueRow(id, chain && !Gate.Limited);
            var mine = links(row);
            var rows = State.Rows;
            var have = rows.SelectMany(links).ToHashSet();
            if (mine.All(have.Contains))
            {
                var at = rows.Select((r, i) => (r, i)).First(x => links(x.r).Contains(id));
                throw new ControlException($"{title(id)} уже в очереди: строка {at.i + 1} ({title(at.r.Id)})");
            }
            var eaten = rows.Where(r => links(r).All(mine.Contains)).ToList();
            foreach (var link in mine)
            {
                _doneOnce.TryRemove(link, out _);
                // Звено стояло и раньше (строку вобрала новая) — кто его купил, второй раз не покупает
                if (!have.Contains(link))
                    ForgetAsked(link, done: true);
            }
            Set(rows.Except(eaten).Append(row).ToList());
            _emptiedByPlayer = false;
            var what = row.Chain ? $"цепочка {title(id)} ({mine.Count} {Plural(mine.Count)})" : title(id);
            return $"В очередь: {what}" + (eaten.Count > 0 ? $"; вошли в неё и убраны строки: {string.Join(", ", eaten.Select(r => title(r.Id)))}" : "");
        }
    }

    /// <summary>Убрать строку задания <paramref name="id"/>. Задание — звено чужой строки — отказ: убрать можно только строку.</summary>
    public string Remove(int id, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title)
    {
        lock (_gate)
        {
            var row = Row(id, links, title);
            Set(State.Rows.Where(r => r != row).ToList());
            _emptiedByPlayer = State.Rows.Count == 0;
            return $"Убрано из очереди: {title(row.Id)}";
        }
    }

    /// <summary>
    /// Перенести строку задания <paramref name="id"/> перед строкой задания <paramref name="before"/> (null — в конец): «перед каким», а
    /// не номер места, — две открытые страницы не испортят порядок.
    /// </summary>
    public string Move(int id, int? before, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title)
    {
        lock (_gate)
        {
            var row = Row(id, links, title);
            var rest = State.Rows.Where(r => r != row).ToList();
            var at = rest.Count;
            if (before is { } other)
            {
                var target = Row(other, links, title);
                if (target == row)
                    return $"Порядок не изменился: {title(row.Id)}";
                at = rest.IndexOf(target);
            }
            rest.Insert(at, row);
            Set(rest);
            return before is null ? $"В конец очереди: {title(row.Id)}" : $"{title(row.Id)} — перед {title(before.Value)}";
        }
    }

    /// <summary>Сделать первым: строка наверх, с её звеньев сняты отсрочки (застрявшее — сразу снова).</summary>
    public string First(int id, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title)
    {
        lock (_gate)
        {
            var row = Row(id, links, title);
            Release(links(row));
            Set(State.Rows.Where(r => r != row).Prepend(row).ToList());
            return $"Первым в очереди: {title(row.Id)}";
        }
    }

    /// <summary>
    /// «Сделать первым» откуда угодно: задание в очереди (строкой или звеном) — его строка наверх и отсрочки сняты (<see cref="First"/>);
    /// нет в очереди — добавить строкой (<paramref name="chain"/> — всей цепочкой) и сразу наверх.
    /// </summary>
    public string MakeFirst(int id, bool chain, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title)
    {
        lock (_gate)
        {
            // Звено строки — наверх её строка
            if (State.Rows.FirstOrDefault(r => links(r).Contains(id)) is { } row)
                return First(row.Id, links, title);
            Add(id, chain, links, title);
            First(id, links, title);
            return $"Первым в очередь: {title(id)}";
        }
    }

    /// <summary>
    /// Заменить номер строки задания <paramref name="id"/> на <paramref name="with"/> на том же месте — другой вариант того же
    /// подготовленного квеста (уровень вырос). Нет такой строки или замену правило не пускает — ничего.
    /// </summary>
    public void Replace(int id, int with)
    {
        if (Gate.Refusal(with, null) is not null)
            return;
        lock (_gate)
            if (State.Rows.Any(r => r.Id == id) && State.Rows.All(r => r.Id != with))
                Set(State.Rows.Select(r => r.Id == id ? r with { Id = with } : r).ToList());
    }

    /// <summary>«Повторить»: застрявшие звенья строки — снова в работу.</summary>
    public string Retry(int id, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title)
    {
        lock (_gate)
        {
            var row = Row(id, links, title);
            Release(links(row));
            Set(State.Rows.ToList());
            return $"Повторить: {title(row.Id)}";
        }
    }

    /// <summary>Очистить очередь (сделанное и застрявшее — тоже).</summary>
    public string Clear()
    {
        lock (_gate)
        {
            _stuck.Clear();
            _doneOnce.Clear();
            _asked.Clear();
            Notes = new Dictionary<int, string>();
            Set([]);
            _emptiedByPlayer = true;
            return "Очередь очищена";
        }
    }

    /// <summary>Строка сделана (бот): уходит из очереди, счётчик сделанного растёт.</summary>
    public void Complete(QuestQueueRow row)
    {
        lock (_gate)
        {
            if (!State.Rows.Contains(row))
                return;
            Interlocked.Increment(ref _done);
            Set(State.Rows.Where(r => r != row).ToList(), edit: false);
            _emptiedByPlayer = false;
        }
    }

    // Строка задания: своя или звено чужой — отказ с понятным текстом
    private QuestQueueRow Row(int id, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title)
    {
        var rows = State.Rows;
        if (rows.FirstOrDefault(r => r.Id == id) is { } row)
            return row;
        if (rows.Select((r, i) => (r, i)).FirstOrDefault(x => links(x.r).Contains(id)) is { r: not null } inside)
            throw new ControlException($"{title(id)} — звено строки {inside.i + 1} ({title(inside.r.Id)}), а не отдельная строка");
        throw new ControlException($"{title(id)} нет в очереди");
    }

    private void Release(IReadOnlyList<int> ids)
    {
        foreach (var id in ids)
            if (_stuck.TryRemove(id, out _))
                ForgetAsked(id, done: false);
        Volatile.Write(ref _retried, new QuestRetry(Retried.Serial + 1, ids.ToList()));
    }

    private void Set(IReadOnlyList<QuestQueueRow> rows, bool edit = true)
        => Volatile.Write(ref _state, new QuestQueueState(rows, State.Version + 1) { Edits = State.Edits + (edit ? 1 : 0) });

    private static string Plural(int n) => (n % 10, n % 100) switch
    {
        (1, not 11) => "звено",
        (2 or 3 or 4, < 12 or > 14) => "звена",
        _ => "звеньев",
    };

    /// <summary>
    /// Звенья строки сейчас: «вся цепочка» — по <see cref="QuestChains.Path"/> для класса <paramref name="cls"/> и сделанного выбора
    /// <paramref name="chosen"/> (сданные вместе с взятыми: иначе строка от задания, чей источник взят, а не сдан, ждала бы вечно);
    /// «только этот» или цепочек на сервере нет — само задание.
    /// </summary>
    public static Func<QuestQueueRow, IReadOnlyList<int>> LinksOf(QuestChains? chains, int? cls, ICollection<int> chosen)
        => row => row.Chain && chains is not null ? chains.Path(row.Id, cls, chosen).Links : [row.Id];

    /// <summary>
    /// Звенья строки у группы: у классового задания цепочка у каждого класса своя — все вместе, сначала первого из
    /// <paramref name="members"/> (персонаж страницы).
    /// </summary>
    public static Func<QuestQueueRow, IReadOnlyList<int>> LinksOf(QuestChains? chains, IReadOnlyList<(int? Class, ICollection<int> Chosen)> members)
        => row => members.SelectMany(m => LinksOf(chains, m.Class, m.Chosen)(row)).Distinct().ToList();

    /// <summary>
    /// Звенья строки «только это» в группе: предыдущие задания по цепочке и само оно (отставшего, у кого их нет, дотягивают через них);
    /// в цепочке его нет — только оно.
    /// </summary>
    public static IReadOnlyList<int> Before(QuestChains chains, int id, int? cls, ICollection<int> chosen)
    {
        var links = chains.Path(id, cls, chosen).Links.ToList();
        var at = links.IndexOf(id);
        return at < 0 ? [id] : links.Take(at + 1).ToList();
    }

    /// <summary>Место звена в очереди: номер задания → строка (0 — верхняя) и звено в её цепочке; звено двух строк — у верхней.</summary>
    public static IReadOnlyDictionary<int, (int Row, int Link)> Places(IReadOnlyList<QuestQueueRow> rows, Func<QuestQueueRow, IReadOnlyList<int>> links)
    {
        var places = new Dictionary<int, (int Row, int Link)>();
        for (var i = 0; i < rows.Count; i++)
        {
            var chain = links(rows[i]);
            for (var j = 0; j < chain.Count; j++)
                if (!places.ContainsKey(chain[j]))
                    places[chain[j]] = (i, j);
        }
        return places;
    }
}

/// <summary>
/// Очереди заданий окна: одна на персонажа (ключ — сервер и выбор страницы заданий, <c>сервер/nick:Ник</c>) и одна на группу
/// (<c>group:N</c>: номер группы в книге окна), одна на процесс.
/// </summary>
public sealed class QuestQueues
{
    /// <summary>Очереди окна — по правилу этой сборки (<see cref="QuestGate.PublicEdition"/>).</summary>
    public static QuestQueues Shared { get; } = new(QuestGate.PublicEdition);

    private readonly bool _public;

    /// <param name="isPublic">Публичная сборка: в очередь — только подготовленные квесты (<see cref="QuestGate.Edition"/>); нет — любые.</param>
    public QuestQueues(bool isPublic = false) => _public = isPublic;

    private readonly ConcurrentDictionary<string, QuestQueue> _queues = new(StringComparer.OrdinalIgnoreCase);

    public QuestQueue Of(string key) => _queues.GetOrAdd(key, _ => new QuestQueue { Gate = GateOf(key) });

    // Правило для очереди: у персонажа — подготовленные квесты его сервера (ключ «сервер/ник»), у группы — ничего (в публичной
    // сборке группа заданий не делает)
    private QuestGate GateOf(string key)
        => QuestGate.Edition(_public, key.StartsWith(QuestPageFor.GroupPrefix, StringComparison.OrdinalIgnoreCase) || key.IndexOf('/') is not (> 0 and var at) ? "" : key.Substring(0, at));

    /// <summary>Очередь персонажа: сервер и ник (одинаковые ники на разных серверах — разные персонажи, номера заданий у серверов свои).</summary>
    public QuestQueue OfCharacter(string server, string nick) => Of($"{server}/{QuestPageFor.NickPrefix}{nick.Trim()}");

    /// <summary>Очередь группы по её ключу (номер в книге групп; у разных серверов группы разные).</summary>
    public QuestQueue OfGroup(string group) => Of($"{QuestPageFor.GroupPrefix}{group.Trim()}");
}
