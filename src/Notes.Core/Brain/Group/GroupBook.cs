using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Notes.Core.Brain.Team;
using Notes.Core.Settings;

namespace Notes.Core.Brain.Group;

/// <summary>
/// Итог правки групп: получилось ли, что сказать игроку, кто теперь выходит из пати (<see cref="Left"/>), номер затронутой группы и
/// распалась ли она (осталось меньше двух).
/// </summary>
public sealed record GroupChange(bool Ok, string Text, IReadOnlyList<string> Left, int GroupId = 0, bool Disbanded = false)
{
    public static GroupChange Fail(string text) => new(false, text, []);
}

/// <summary>
/// Группы окна: чистые правки списка «номер → сервер, ники (первый — лидер), сколько ждать вылетевшего». Группа помнит персонажей, а не
/// вкладки. Правка — поверх свежего <see cref="GroupFile"/> (его пишут все окна из этой папки), потом сохранить и сказать <see cref="Changed"/>. Одна на окно. Ничего не знает
/// о ботах и режимах: сборку и удержание пати делает сторож (<see cref="PartyKeeper"/>).
/// </summary>
public sealed class GroupBook
{
    public const int MinSize = 2;
    public const int MaxSize = PartyKeeper.Capacity;
    public const int DefaultWait = 10;
    /// <summary>Сбор перед боем в заданиях, м: по умолчанию и пределы.</summary>
    public const int DefaultGather = 15, MinGather = 5, MaxGather = 60;
    /// <summary>Ждать воскрешения, с: по умолчанию и предел (0 — не ждать).</summary>
    public const int DefaultReviveWait = 60, MaxReviveWait = 300;

    private readonly object _lock = new();
    private readonly GroupFile? _file;
    private List<GroupInfo> _groups = [];
    // Свои очереди персонажей; пустая — то же, что нет записи
    private List<CharacterQueue> _characters = [];
    // Последняя правка не записалась: в файле её нет, перечитывать его нельзя — пишем своё целиком
    private bool _unsaved;
    // Файл перечитан, а в нём правки другого окна, о которых ещё не сказано (Changed)
    private bool _news;

    public GroupBook(GroupFile? file = null)
    {
        _file = file;
        if (file is null)
            return;
        using var held = file.Lock();
        var data = file.Load(out var problem);
        (_groups, _characters) = (data.Groups, data.Characters);
        Problem = problem is null ? null : $"Файл групп и очередей заданий испорчен — групп и сохранённых очередей нет. {problem}";
    }

    /// <summary>Файл групп не прочитался (испорчен) — что сказать в лог; null — всё хорошо.</summary>
    public string? Problem { get; }

    /// <summary>Что-то изменилось (состав, лидер, ожидание); зовётся после сохранения, в потоке правки.</summary>
    public event Action? Changed;

    /// <summary>Сохранить не вышло — причина (окно пишет в лог).</summary>
    public event Action<string>? SaveFailed;

    /// <summary>Копия групп по номерам.</summary>
    public IReadOnlyList<GroupInfo> Groups
    {
        get
        {
            lock (_lock)
                return _groups.OrderBy(g => g.Id).Select(g => g.Copy()).ToList();
        }
    }

    public GroupInfo? Of(string nick)
    {
        lock (_lock)
            return _groups.FirstOrDefault(g => Has(g, nick))?.Copy();
    }

    public GroupInfo? ById(int id)
    {
        lock (_lock)
            return _groups.FirstOrDefault(g => g.Id == id)?.Copy();
    }

    /// <summary>Собрать группу: <paramref name="members"/> по порядку, первый — лидер. Номер — наименьший свободный.</summary>
    public GroupChange Create(string server, IReadOnlyList<string> members)
    {
        var nicks = members.Select(m => m.Trim()).Where(m => m.Length > 0).ToList();
        if (nicks.Count < MinSize)
            return GroupChange.Fail("В группе должно быть от двух персонажей");
        if (nicks.Count > MaxSize)
            return GroupChange.Fail($"В группе не больше {MaxSize} персонажей");
        if (nicks.Distinct(StringComparer.OrdinalIgnoreCase).Count() != nicks.Count)
            return GroupChange.Fail("Один и тот же персонаж назван дважды");
        using (Edit())
        {
            if (nicks.FirstOrDefault(n => _groups.Any(g => Has(g, n))) is { } busy)
                return GroupChange.Fail($"{busy} уже в группе {_groups.First(g => Has(g, busy)).Id}");
            var id = Enumerable.Range(1, int.MaxValue).First(i => _groups.All(g => g.Id != i));
            _groups.Add(new GroupInfo { Id = id, Uid = Guid.NewGuid().ToString("N"), Server = server, Members = nicks, WaitMinutes = DefaultWait });
            return Done($"Группа {id}: {string.Join(", ", nicks)}, лидер {nicks[0]}", [], id);
        }
    }

    /// <summary>Добавить <paramref name="nick"/> в группу <paramref name="id"/> (сервер тот же, не больше десяти).</summary>
    public GroupChange Add(int id, string server, string nick)
    {
        nick = nick.Trim();
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            if (nick.Length == 0)
                return GroupChange.Fail("Нужен ник");
            if (_groups.FirstOrDefault(g => Has(g, nick)) is { } other)
                return GroupChange.Fail($"{nick} уже в группе {other.Id}");
            if (!string.Equals(group.Server, server, StringComparison.OrdinalIgnoreCase))
                return GroupChange.Fail($"{nick} с другого сервера: группа {id} собрана на {group.Server}");
            if (group.Members.Count >= MaxSize)
                return GroupChange.Fail($"В группе {id} уже {MaxSize} персонажей");
            group.Members.Add(nick);
            return Done($"{nick} в группе {id}", [], id);
        }
    }

    /// <summary>
    /// Убрать из группы: он выходит из пати. Осталось меньше двух — группа исчезает (из пати выходит только убранный: пати из одного
    /// игра сама разбирает). Убрали лидера — лидером становится следующий.
    /// </summary>
    public GroupChange Remove(string nick)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => Has(g, nick)) is not { } group)
                return GroupChange.Fail($"{nick} не в группе");
            var name = group.Members.First(m => Same(m, nick));
            var wasLeader = Same(group.Members[0], nick);
            group.Members.RemoveAll(m => Same(m, nick));
            if (group.Members.Count < MinSize)
            {
                _groups.Remove(group);
                return Done($"{name} убран, группа {group.Id} исчезла: в ней должно быть от двух", [name], group.Id, disbanded: true);
            }

            return Done($"{name} убран из группы {group.Id}" + (wasLeader ? $", лидер — {group.Members[0]}" : ""), [name], group.Id);
        }
    }

    /// <summary>Сделать лидером: ставится первым в составе.</summary>
    public GroupChange MakeLeader(string nick)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => Has(g, nick)) is not { } group)
                return GroupChange.Fail($"{nick} не в группе");
            var name = group.Members.First(m => Same(m, nick));
            if (Same(group.Members[0], nick))
                return new GroupChange(true, $"{name} и так лидер группы {group.Id}", [], group.Id);
            group.Members.Remove(name);
            group.Members.Insert(0, name);
            return Done($"{name} — лидер группы {group.Id}", [], group.Id);
        }
    }

    /// <summary>Распустить: все участники выходят из пати.</summary>
    public GroupChange Disband(int id)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            _groups.Remove(group);
            return Done($"Группа {id} распущена", [.. group.Members], id, disbanded: true);
        }
    }

    public GroupChange SetWait(int id, int minutes)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            minutes = Math.Max(1, Math.Min(minutes, 24 * 60));
            if (group.WaitMinutes == minutes)
                return new GroupChange(true, "Без перемен", [], id);
            group.WaitMinutes = minutes;
            return Done($"Группа {id}: ждать вылетевшего {minutes} мин", [], id);
        }
    }

    /// <summary>Радиус сбора перед боем (м) у группы.</summary>
    public GroupChange SetGather(int id, int meters)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            meters = Math.Max(MinGather, Math.Min(meters, MaxGather));
            if (group.GatherRadius == meters)
                return new GroupChange(true, "Без перемен", [], id);
            group.GatherRadius = meters;
            return Done($"Группа {id}: сбор перед боем {meters} м", [], id);
        }
    }

    /// <summary>Сколько секунд погибшему ждать воскрешения у группы (0 — не ждать).</summary>
    public GroupChange SetReviveWait(int id, int seconds)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            seconds = Math.Max(0, Math.Min(seconds, MaxReviveWait));
            if (group.ReviveWaitSeconds == seconds)
                return new GroupChange(true, "Без перемен", [], id);
            group.ReviveWaitSeconds = seconds;
            return Done(seconds == 0 ? $"Группа {id}: воскрешения не ждать" : $"Группа {id}: ждать воскрешения {seconds} с", [], id);
        }
    }

    /// <summary>«Задания группы»: какие задания группа делает в «Выполнении квестов».</summary>
    public GroupChange SetScope(int id, TeamScope scope)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            if (group.Scope == scope)
                return new GroupChange(true, "Без перемен", [], id);
            group.Scope = scope;
            return Done($"Группа {id}: задания группы — {TeamScopes.Text(scope)}", [], id);
        }
    }

    /// <summary>Галка очереди группы «собирать автоматически по окончании».</summary>
    public GroupChange SetAutoGather(int id, bool on)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            if (group.AutoGather == on)
                return new GroupChange(true, "Без перемен", [], id);
            group.AutoGather = on;
            return Done(on ? $"Группа {id}: по окончании очереди — собирать новую автоматически" : $"Группа {id}: по окончании очереди — встать",
                [], id);
        }
    }

    /// <summary>
    /// Сохранить строки и выбор игрока очереди группы (зовёт сама очередь при каждой правке, в том числе из потока бота): в файл вносится
    /// только разница <paramref name="was"/> → <paramref name="now"/> (<see cref="MergeQueue"/>, <see cref="MergePicks"/>). <see cref="Changed"/> не зовётся: состав и
    /// настройки группы те же.
    /// </summary>
    /// <returns>Строки и выбор, которые теперь в файле; null — не сохранено: группы больше нет (распустило другое окно) или файл не пишется.</returns>
    public (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks)? SaveQueue(int id, string? uid,
        (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks) was, (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks) now)
    {
        lock (_lock)
        {
            using var held = _file?.Lock();
            var (groups, characters) = Fresh();
            if (groups.FirstOrDefault(g => g.Id == id && g.Uid == uid) is not { } group
                || Write(group, was, now, groups, characters) is not { } written)
                return null;
            if (_groups.FirstOrDefault(g => g.Id == id && g.Uid == uid) is { } mine)
                (mine.Queue, mine.Picks) = ([.. written.Rows], [.. written.Picks]);
            return written;
        }
    }

    /// <summary>Своя очередь персонажа, какой её сохранили в последний раз (и другое окно — тоже); не сохраняли — пустая.</summary>
    public (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks) QueueOf(string server, string nick)
    {
        lock (_lock)
        {
            using var held = _file?.Lock();
            return Of(Fresh().Characters, server, nick) is { } saved ? ([.. saved.Queue], [.. saved.Picks]) : ([], []);
        }
    }

    /// <summary>Сохранить свою очередь персонажа — так же, как очередь группы: разница поверх файла; групп не касается.</summary>
    public (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks)? SaveQueue(string server, string nick,
        (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks) was, (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks) now)
    {
        lock (_lock)
        {
            using var held = _file?.Lock();
            var (groups, characters) = Fresh();
            if (Of(characters, server, nick) is not { } saved)
                characters.Add(saved = new CharacterQueue { Server = server, Nick = nick });
            if (Write(saved, was, now, groups, characters) is not { } written)
                return null;
            _characters = characters;
            return written;
        }
    }

    private static CharacterQueue? Of(IEnumerable<CharacterQueue> characters, string server, string nick)
        => characters.FirstOrDefault(c => Same(c.Server, server) && Same(c.Nick, nick));

    // Под замком: внести разницу в очередь из свежего файла и записать его; не записалось — null, очередь прежняя
    private (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks)? Write(SavedQueue saved,
        (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks) was, (IReadOnlyList<QuestQueueRow> Rows, IReadOnlyList<QuestPick> Picks) now,
        List<GroupInfo> groups, List<CharacterQueue> characters)
    {
        var rows = MergeQueue(saved.Queue, was.Rows, now.Rows);
        var picks = MergePicks(saved.Picks, was.Picks, now.Picks);
        if (!rows.SequenceEqual(saved.Queue) || !picks.SequenceEqual(saved.Picks))
        {
            var before = (saved.Queue, saved.Picks);
            (saved.Queue, saved.Picks) = (rows, picks);
            if (!Save(groups, characters))
            {
                // Очередь может быть своя, а не из файла: останься в ней незаписанное — потом сошло бы за правку другого окна
                (saved.Queue, saved.Picks) = before;
                return null;
            }
            // Незаписанная правка группы ушла в файл вместе с очередью
            _unsaved = false;
        }
        return (rows, picks);
    }

    /// <summary>
    /// Правка строк <paramref name="was"/> → <paramref name="now"/> поверх файла <paramref name="disk"/>, где строки могло поменять другое
    /// окно: убранное кем угодно не возвращается, добавленное кем угодно остаётся. Порядок — наш, если меняли его мы, иначе как в файле.
    /// </summary>
    public static List<QuestQueueRow> MergeQueue(IReadOnlyList<QuestQueueRow> disk, IReadOnlyList<QuestQueueRow> was, IReadOnlyList<QuestQueueRow> now)
    {
        var moved = !was.Where(now.Contains).SequenceEqual(now.Where(was.Contains));
        var ours = now.Where(r => disk.Contains(r) || !was.Contains(r));
        var theirs = disk.Where(r => now.Contains(r) || !was.Contains(r));
        return (moved ? ours.Concat(theirs) : theirs.Concat(ours)).GroupBy(r => r.Id).Select(same => same.First()).ToList();
    }

    /// <summary>То же для выбора игрока: убранное кем угодно не возвращается, на одном звене у персонажа — последний выбор, наш важнее.</summary>
    public static List<QuestPick> MergePicks(IReadOnlyList<QuestPick> disk, IReadOnlyList<QuestPick> was, IReadOnlyList<QuestPick> now)
        => disk.Where(p => now.Contains(p) || !was.Contains(p)).Concat(now.Where(p => !was.Contains(p)))
            .GroupBy(p => (p.Nick, p.Quest)).Select(same => same.Last()).ToList();

    /// <summary>Включить или выключить «возвращать лидерство само» у группы.</summary>
    public GroupChange SetKeepLeader(int id, bool on)
    {
        using (Edit())
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            if (group.KeepLeader == on)
                return new GroupChange(true, "Без перемен", [], id);
            group.KeepLeader = on;
            return Done($"Группа {id}: лидерство {(on ? "возвращается само" : "само не возвращается — только по «лидером»")}", [], id);
        }
    }

    /// <summary>Персонажи открытых вкладок, не состоящие ни в одной группе (в порядке <paramref name="open"/>).</summary>
    public IReadOnlyList<string> Free(IEnumerable<string> open)
    {
        lock (_lock)
            return open.Where(n => n.Length > 0 && !_groups.Any(g => Has(g, n))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Под замком: сохранить и сказать «изменилось» (событие — уже вне замка не получится, но подписчики только копируют состав)
    private GroupChange Done(string text, IReadOnlyList<string> left, int id, bool disbanded = false)
    {
        _unsaved = !Save(_groups, _characters);
        _news = false;
        Changed?.Invoke();
        return new GroupChange(true, text, left, id, disbanded);
    }

    private bool Save(IReadOnlyList<GroupInfo> groups, IReadOnlyList<CharacterQueue> characters)
    {
        if (_file?.TrySave(groups, characters) is not { } problem)
            return true;
        SaveFailed?.Invoke($"Не удалось сохранить группы и очереди заданий: {problem}");
        return false;
    }

    // Группы и очереди персонажей по файлу: их могло поменять другое окно из той же папки. Файла нет, не читается или в нём нет нашей
    // правки групп — свои (у очередей незаписанное помнит сама очередь: оно уйдёт со следующей правкой)
    private (List<GroupInfo> Groups, List<CharacterQueue> Characters) Fresh()
    {
        var data = _file?.Read();
        return (_unsaved ? _groups : data?.Groups ?? _groups, data?.Characters ?? _characters);
    }

    // Правка групп: до её конца заняты и список, и файл, а список — свежий из файла
    private IDisposable Edit()
    {
        Monitor.Enter(_lock);
        IDisposable? held = null;
        try
        {
            held = _file?.Lock();
            (var fresh, _characters) = Fresh();
            _news = !ReferenceEquals(fresh, _groups) && JsonConvert.SerializeObject(fresh) != JsonConvert.SerializeObject(_groups);
            _groups = fresh;
            return new Editing(this, held);
        }
        catch
        {
            held?.Dispose();
            Monitor.Exit(_lock);
            throw;
        }
    }

    private sealed class Editing(GroupBook book, IDisposable? held) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                // Правка не прошла, а из файла пришло новое
                if (book._news)
                    book.Changed?.Invoke();
                book._news = false;
            }
            finally
            {
                held?.Dispose();
                Monitor.Exit(book._lock);
            }
        }
    }

    private static bool Has(GroupInfo g, string nick) => g.Members.Any(m => Same(m, nick));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
