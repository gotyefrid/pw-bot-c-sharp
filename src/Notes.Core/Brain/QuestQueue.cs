using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Notes.Core.Brain.Group;
using Notes.Core.Brain.Quests;
using Notes.Core.Control;
using Notes.Core.Settings;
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

    /// <summary>Что игрок выбрал в строках — ветки развилок и варианты «одно из», у каждого персонажа свои (<see cref="QuestChoices"/>).</summary>
    public IReadOnlyList<QuestPick> Picks { get; init; } = [];

    /// <summary>Что персонажи уже просили или сделали, а игра об этом не скажет (<see cref="QuestAsked"/>).</summary>
    public IReadOnlyList<QuestAsked> Asked { get; init; } = [];
}

/// <summary>
/// Задание, о котором игра не помнит, что оно сделано (повторяемое, дневное; на сервере без списка сданных — любое): персонаж его сделал
/// (<see cref="Done"/>) или заплатил за взятие, а чем кончилось, ещё не видно.
/// </summary>
public sealed record QuestAsked(string Nick, int Id, bool Done);

/// <summary>«Повторить» или «сделать первым»: номер команды (растёт) и с каких звеньев снять отсрочки.</summary>
public sealed record QuestRetry(int Serial, IReadOnlyCollection<int> Ids)
{
    public static readonly QuestRetry None = new(0, []);
}

/// <summary>Звено застряло: почему, когда повтор (null — только по «Повторить») и сколько раз уже застревало.</summary>
public sealed record QuestStuck(string Why, DateTime? Until, int Tries)
{
    /// <summary>Снимает и новый «Старт», а не только «Повторить».</summary>
    public bool UntilStart { get; init; }

    /// <summary>Совет в конце причины, пока бот работает.</summary>
    public const string BuyYourself = " — купите сами, бот продолжит";

    /// <summary>Та же причина, когда бот стоит: сам он уже не продолжит.</summary>
    public static string Stopped(string why) => why.Replace(BuyYourself, " — купите сами и нажмите «Старт»");

    /// <summary>Ник того, кому не хватает предмета, который игрок может купить сам: появится в сумке — застрявшее снова в работе.</summary>
    public string? Buyer { get; init; }
}

/// <summary>Сохранить очередь (строки, выбор, что просили); возвращает, какими они стали.</summary>
public delegate QuestQueueState QuestQueueSave(QuestQueue queue, QuestQueueState now);

/// <summary>
/// Очередь заданий персонажа, которую собирает игрок: бот делает только то, что в ней, сверху вниз (попутное — по дороге). Строки
/// меняются целиком (<see cref="State"/>), звенья цепочек не хранятся — их каждый раз считает <see cref="QuestChains.Path"/> по сданным,
/// поэтому состав строки сам меняется по мере сдачи. Рядом — что застряло (по номеру звена), заметки бота по строкам («ждёт выбора
/// игрока», «ждёт уровня») и счётчик сделанного: их видят страница и агент. Живёт, пока открыто окно (<see cref="QuestQueues.Shared"/>):
/// переживает «Стоп → Старт». Перезапуск окна переживают только строки, выбор игрока и что уже просили (<see cref="QuestQueues.Keep"/>).
/// </summary>
/// <param name="saved">Очередь, сохранённая в прошлый раз.</param>
/// <param name="save">
/// Очередь меняется (зовётся под замком очереди, поэтому по порядку правок) — сохранить и вернуть, какими они стали: вместе с
/// правками другого окна.
/// </param>
public sealed class QuestQueue(QuestQueueState? saved = null, QuestQueueSave? save = null)
{
    /// <summary>Застряло столько раз — дальше только по «Повторить».</summary>
    public const int StuckTries = 3;

    /// <summary>Застрявшее звено бот пробует снова через столько.</summary>
    public static readonly TimeSpan StuckRetry = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private QuestQueueState _state = saved ?? QuestQueueState.Empty;
    private readonly ConcurrentDictionary<int, QuestStuck> _stuck = new();
    private IReadOnlyDictionary<int, string> _notes = new Dictionary<int, string>();
    private int _done;
    // Один объект: бот читает его без замка
    private QuestRetry _retried = QuestRetry.None;

    public QuestQueueState State => Volatile.Read(ref _state);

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

    /// <summary>Застряло до «Повторить» или нового «Старт» (<see cref="Started"/>).</summary>
    public QuestStuck MarkStuckUntilStart(int id, string why) => _stuck[id] = new QuestStuck(why, null, 1) { UntilStart = true };

    /// <summary>Застрявшее ждёт (застряло насовсем — до нового «Старт»), пока у <paramref name="nick"/> появится предмет (<see cref="QuestStuck.Buyer"/>).</summary>
    public void WaitsBuyer(int id, string nick)
    {
        if (_stuck.TryGetValue(id, out var stuck))
            _stuck[id] = stuck with { Buyer = nick, UntilStart = stuck.UntilStart || stuck.Until is null };
    }

    /// <summary>Предмет появился — звено снова в работе.</summary>
    public void Bought(int id) => _stuck.TryRemove(id, out _);

    /// <summary>Бот запущен заново: что застряло до «Старт» — снова в работе.</summary>
    public void Started()
    {
        foreach (var stuck in _stuck.Where(s => s.Value.UntilStart).ToList())
            _stuck.TryRemove(stuck.Key, out _);
    }

    // Когда последний раз ждали выбора игрока; не ждём — MinValue
    private DateTime _choiceAsked;
    private static readonly TimeSpan ChoiceGap = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Делать нечего, кроме ждущего выбора игрока (спрашивают каждый ход; в группе — все участники): true один раз за ожидание — написать
    /// в Telegram. Бой, смерть и дела вокруг ожидание не прерывают (<see cref="ChoiceGap"/>), нашлось дело — <see cref="ChoiceOver"/>.
    /// </summary>
    public bool TakeChoiceNotice(DateTime now)
    {
        lock (_gate)
        {
            var first = now - _choiceAsked > ChoiceGap;
            _choiceAsked = now;
            return first;
        }
    }

    /// <summary>По очереди снова есть что делать: следующее ожидание выбора — новое.</summary>
    public void ChoiceOver()
    {
        lock (_gate)
            _choiceAsked = default;
    }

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
    /// Что персонаж <paramref name="nick"/> уже просил или сделал, а игра не помнит (<see cref="QuestAsked"/>): true — сделано (бот видел
    /// задание в журнале, потом его не стало; отдающее монеты или вещи — получил), false — заплатил, чем кончилось, ещё не видно; null — не
    /// просил. Второй раз не просим: игра такое даёт снова и снова. Запись — здесь, а не у бота, и сохраняется со строками: переживает
    /// «Стоп → Старт» и перезапуск. Забывается, когда строка закрыта или игрок ставит задание заново, у неясного — и по «Повторить».
    /// </summary>
    public bool? Asked(string nick, int id) => State.Asked.FirstOrDefault(a => a.Id == id && a.Nick == nick)?.Done;

    /// <param name="done">null — забыть: просьба не ушла или не принята.</param>
    public void MarkAsked(string nick, int id, bool? done)
    {
        lock (_gate)
        {
            if (Asked(nick, id) == done)
                return;
            var others = State.Asked.Where(a => a.Id != id || a.Nick != nick);
            Set(State.Rows, edit: false, asked: (done is { } known ? others.Append(new QuestAsked(nick, id, known)) : others).ToList());
        }
    }

    /// <summary>Что персонаж так уже сделал.</summary>
    public IEnumerable<int> AskedDone(string nick) => State.Asked.Where(a => a.Done && a.Nick == nick).Select(a => a.Id);

    /// <summary>Дело у звена сдвинулось — прошлые неудачи не в счёт.</summary>
    public void Unstick(int id) => _stuck.TryRemove(id, out _);

    // Круг обменов у персонажей: пройденные тома (пока идёт этот круг) и что бот делает сейчас
    private readonly ConcurrentDictionary<string, (IReadOnlyList<int> Tomes, string? Doing, (string Kind, string Text, string Why)? Aside)> _circles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Круг обменов персонажа: тома, которые бот видел у него на этом круге, по порядку, что он делает (null — не круг) и почему круг
    /// ему не нужен (помогает — help, не может — stuck; null — делает).</summary>
    public (IReadOnlyList<int> Tomes, string? Doing, (string Kind, string Text, string Why)? Aside) CircleOf(string nick)
        => _circles.TryGetValue(nick, out var c) ? c : ([], null, null);

    /// <summary>На руках том <paramref name="tome"/> (0 — ещё или уже не том); номер меньше прошлого — новый круг.</summary>
    public void Passed(string nick, int tome)
    {
        var was = CircleOf(nick);
        if (tome != 0 && (was.Tomes.Count == 0 || was.Tomes[was.Tomes.Count - 1] != tome))
            _circles[nick] = was with { Tomes = [.. was.Tomes.Where(t => was.Tomes[was.Tomes.Count - 1] < tome), tome] };
    }

    public void Doing(string nick, string? doing, (string Kind, string Text, string Why)? aside)
    {
        if (CircleOf(nick) is var was && (was.Doing != doing || was.Aside != aside))
            _circles[nick] = (was.Tomes, doing, aside);
    }

    /// <summary>
    /// «Сделано» у задания считается по журналу, а не по списку сданных: игра его туда не пишет (дневные) или оно повторяемое (64250
    /// «Рудокоп» пишется, но берётся снова). Одно правило для бота и страницы; карточки нет — по списку сданных.
    /// </summary>
    public static bool ByJournal(QuestCard? card) => card is not null && (card.RecordsDone == false || card.Frequency is > 0 || card.CanRedo == true);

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
        lock (_gate)
        {
            var row = new QuestQueueRow(id, chain);
            var mine = links(row);
            var rows = State.Rows;
            var have = rows.SelectMany(links).ToHashSet();
            if (mine.All(have.Contains))
            {
                // Подготовленный квест добавляют и номером другого уровня: в звеньях его нет, но это та же строка
                var at = rows.Select((r, i) => (r, i)).OrderBy(x => links(x.r).Contains(id) ? 0 : 1).First(x => links(x.r).Any(l => l == id || mine.Contains(l)));
                throw new ControlException($"{title(id)} уже в очереди: строка {at.i + 1} ({title(at.r.Id)})");
            }
            var eaten = rows.Where(r => links(r).All(mine.Contains)).ToList();
            // Задание поставили заново — и делаем, и выбираем в нём заново. Звено стояло и раньше (строку вобрала новая) — кто его сделал,
            // второй раз не делает. Неясное игрок этим решил, как «Повторить»; автосбор (Together) — нет
            var again = State.Asked.Where(a => !have.Contains(a.Id) && mine.Contains(a.Id) && (a.Done || !_together)).ToList();
            foreach (var unclear in again.Where(a => !a.Done))
                Unstick(unclear.Id);
            Set(rows.Except(eaten).Append(row).ToList(), picks: State.Picks.Where(p => have.Contains(p.Quest) || !mine.Contains(p.Quest)).ToList(),
                asked: State.Asked.Except(again).ToList());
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
            Set(State.Rows.Where(r => r != row).Prepend(row).ToList(), asked: Release(links(row)));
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
            if (State.Rows.FirstOrDefault(r => r.Id == id || links(r).Contains(id)) is { } row)
                return First(row.Id, links, title);
            Add(id, chain, links, title);
            First(id, links, title);
            return $"Первым в очередь: {title(id)}";
        }
    }

    /// <summary>«Повторить»: застрявшие звенья строки — снова в работу.</summary>
    public string Retry(int id, Func<QuestQueueRow, IReadOnlyList<int>> links, Func<int, string> title)
    {
        lock (_gate)
        {
            var row = Row(id, links, title);
            Set(State.Rows.ToList(), asked: Release(links(row)));
            return $"Повторить: {title(row.Id)}";
        }
    }

    /// <summary>
    /// Выбор игрока в строке (<see cref="QuestChoices.Of"/>): вместо прежнего на том же звене. Отказ NPC и отсрочки были про прошлый вариант
    /// — снимаются.
    /// </summary>
    public string Choose(QuestPick pick, Func<int, string> title)
    {
        lock (_gate)
        {
            if (!State.Picks.Contains(pick))
            {
                // Награда порядка дел не меняет: начатый шаг группы не выбираем заново
                Set(State.Rows, edit: !pick.Reward, picks: State.Picks.Where(p => (p.Nick, p.Quest) != (pick.Nick, pick.Quest)).Append(pick).ToList(),
                    asked: Release([pick.Quest]));
            }
            return pick.Reward ? $"{pick.Nick}: награда выбрана" : $"{pick.Nick}: выбрано {title(pick.Id)}";
        }
    }

    /// <summary>Очистить очередь (сделанное и застрявшее — тоже).</summary>
    public string Clear()
    {
        lock (_gate)
        {
            _stuck.Clear();
            Notes = new Dictionary<int, string>();
            Set([], asked: []);
            // Строки могло добавить другое окно — они остаются
            _emptiedByPlayer = State.Rows.Count == 0;
            return "Очередь очищена";
        }
    }

    /// <summary>
    /// Строка сделана (бот): уходит из очереди, счётчик сделанного растёт. <paramref name="done"/> — нет: делать её сегодня нельзя, уходит
    /// без счёта. <paramref name="links"/> — её звенья, которых нет в других строках: что с ними было, у всех забывается — завтра их ставят заново.
    /// </summary>
    public void Complete(QuestQueueRow row, bool done = true, IEnumerable<int>? links = null)
    {
        lock (_gate)
        {
            if (!State.Rows.Contains(row))
                return;
            if (done)
                Interlocked.Increment(ref _done);
            var closed = links?.ToList() ?? [];
            Set(State.Rows.Where(r => r != row).ToList(), edit: false, asked: State.Asked.Where(a => !closed.Contains(a.Id)).ToList());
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

    // Снять отсрочки; возвращает, что просили, без неясного у застрявших: их просим ещё раз
    private IReadOnlyList<QuestAsked> Release(IReadOnlyList<int> ids)
    {
        var freed = ids.Where(id => _stuck.TryRemove(id, out _)).ToList();
        Volatile.Write(ref _retried, new QuestRetry(Retried.Serial + 1, ids.ToList()));
        return State.Asked.Where(a => a.Done || !freed.Contains(a.Id)).ToList();
    }

    private void Set(IReadOnlyList<QuestQueueRow> rows, bool edit = true, IReadOnlyList<QuestPick>? picks = null, IReadOnlyList<QuestAsked>? asked = null)
    {
        picks ??= State.Picks;
        asked ??= State.Asked;
        // Строк нет — и выбирать не в чем, и сделанное помнить незачем (неясное — до «Повторить»)
        if (rows.Count == 0)
            (picks, asked) = ([], asked.Where(a => !a.Done).ToList());
        var next = new QuestQueueState(rows, State.Version + 1) { Edits = State.Edits + (edit ? 1 : 0), Picks = picks, Asked = asked };
        Volatile.Write(ref _state, save is not null && !_together ? save(this, next) : next);
    }

    /// <summary>Свериться с сохранённым: незаписанное — записать, правки другого окна — взять.</summary>
    public void Sync()
    {
        lock (_gate)
            Set(State.Rows, edit: false);
    }

    private bool _together;

    /// <summary>Много правок подряд (автосбор) — сохранить один раз, в конце.</summary>
    public void Together(Action edits)
    {
        lock (_gate)
        {
            var version = State.Version;
            _together = true;
            try
            {
                edits();
            }
            finally
            {
                _together = false;
                if (State.Version != version)
                    Set(State.Rows, edit: false);
            }
        }
    }

    private static string Plural(int n) => (n % 10, n % 100) switch
    {
        (1, not 11) => "звено",
        (2 or 3 or 4, < 12 or > 14) => "звена",
        _ => "звеньев",
    };

    /// <summary>
    /// Звенья строки сейчас: «вся цепочка» — по <see cref="QuestChains.Path"/> для класса <paramref name="cls"/> и сделанного выбора
    /// <paramref name="chosen"/> (сданные вместе с взятыми: иначе строка от задания, чей источник взят, а не сдан, ждала бы вечно);
    /// «только этот» или цепочек на сервере нет — само задание. Подготовленный квест — по уровню и взятым
    /// (<paramref name="prepared"/>: <see cref="PreparedQuests.Links"/>), в любой его строке.
    /// </summary>
    public static Func<QuestQueueRow, IReadOnlyList<int>> LinksOf(QuestChains? chains, int? cls, ICollection<int> chosen,
        Func<int, IReadOnlyList<int>?>? prepared = null)
        => row => prepared?.Invoke(row.Id) ?? (row.Chain && chains is not null ? chains.Path(row.Id, cls, chosen).Links : [row.Id]);

    /// <summary>
    /// Звенья строки у группы: у классового задания цепочка у каждого класса своя — все вместе, сначала первого из
    /// <paramref name="members"/> (персонаж страницы).
    /// </summary>
    public static Func<QuestQueueRow, IReadOnlyList<int>> LinksOf(QuestChains? chains, IReadOnlyList<(int? Class, ICollection<int> Chosen)> members,
        Func<int, IReadOnlyList<int>?>? prepared = null)
        => row => prepared?.Invoke(row.Id) ?? members.SelectMany(m => LinksOf(chains, m.Class, m.Chosen)(row)).Distinct().ToList();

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
    /// <summary>Очереди окна.</summary>
    public static QuestQueues Shared { get; } = new();

    private readonly ConcurrentDictionary<string, QuestQueue> _queues = new(StringComparer.OrdinalIgnoreCase);

    public QuestQueue Of(string key) => _queues.GetOrAdd(key, _ => new QuestQueue());

    /// <summary>Очередь персонажа: сервер и ник (одинаковые ники на разных серверах — разные персонажи, номера заданий у серверов свои).</summary>
    public QuestQueue OfCharacter(string server, string nick)
    {
        nick = nick.Trim();
        return _queues.GetOrAdd(CharacterKey(server, nick), _ => _book is { } book
            ? Kept(book.QueueOf(server, nick), (_, was, now) => book.SaveQueue(server, nick, was, now))
            : new QuestQueue());
    }

    /// <summary>
    /// Очередь группы по её ключу (номер в книге групп; у разных серверов группы разные). Группы нет в книге — пустая и ничья: новой
    /// группе с тем же номером не достанется.
    /// </summary>
    public QuestQueue OfGroup(string group)
        => _book is null ? Of(GroupKey(group)) : _queues.TryGetValue(GroupKey(group), out var queue) ? queue : new QuestQueue();

    private volatile GroupBook? _book;

    private static string CharacterKey(string server, string nick) => $"{server}/{QuestPageFor.NickPrefix}{nick.Trim()}";

    private static string GroupKey(string group) => $"{QuestPageFor.GroupPrefix}{group.Trim()}";

    /// <summary>
    /// Хранить очереди в книге (<see cref="SavedQueue.Queue"/> в groups.json): сохранённые — сразу на месте, каждая правка строк сразу
    /// в файле. Группы не стало — нет и её очереди; своя очередь персонажа от групп не зависит.
    /// </summary>
    public void Keep(GroupBook book)
    {
        var uids = new Dictionary<string, string?>();
        Sync();
        _book = book;
        book.Changed += Sync;

        void Sync()
        {
            var groups = book.Groups.GroupBy(g => GroupKey(g.Id.ToString())).ToDictionary(g => g.Key, g => g.First());
            // Группы больше нет или под её номером уже другая
            foreach (var gone in _queues.Keys.Where(k => k.StartsWith(QuestPageFor.GroupPrefix, StringComparison.Ordinal)
                                                         && !(groups.TryGetValue(k, out var g) && uids.TryGetValue(k, out var uid) && uid == g.Uid)).ToList())
                _queues.TryRemove(gone, out _);
            foreach (var g in groups.Where(g => !_queues.ContainsKey(g.Key)))
            {
                uids[g.Key] = g.Value.Uid;
                var (key, group) = (g.Key, g.Value);
                // Очередь распущенной группы (бот ещё держит её до следующего хода) никуда не пишет
                _queues[key] = Kept(group.Saved, (queue, was, now) =>
                    _queues.TryGetValue(key, out var current) && ReferenceEquals(current, queue) ? book.SaveQueue(group.Id, group.Uid, was, now) : null);
            }
        }
    }

    /// <summary>
    /// «Старт» или подключение персонажа: его очередь и очередь его группы — свериться с файлом (<see cref="QuestQueue.Sync"/>): пока вкладка
    /// стояла, их могло поменять другое окно. Ещё не открытая прочитается сама.
    /// </summary>
    public void Refresh(string server, string nick)
    {
        foreach (var key in new[] { CharacterKey(server, nick), _book?.Of(nick) is { } group ? GroupKey(group.Id.ToString()) : "" })
            if (_queues.TryGetValue(key, out var queue))
                queue.Sync();
    }

    /// <summary>Окно закрывается: дописать, что не записалось (файл был занят).</summary>
    public void Flush()
    {
        foreach (var queue in _queues.Values)
            queue.Sync();
    }

    // saved — что из очереди уже в файле: не записалось — разница уйдёт со следующей правкой
    private static QuestQueue Kept(QuestQueueState saved, Func<QuestQueue, QuestQueueState, QuestQueueState, QuestQueueState?> save)
        => new(saved, (queue, now) =>
        {
            if (save(queue, saved, now) is not { } written)
                return now;
            saved = written;
            return now with { Rows = written.Rows, Picks = written.Picks, Asked = written.Asked };
        });
}
