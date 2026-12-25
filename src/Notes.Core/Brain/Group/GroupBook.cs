using System;
using System.Collections.Generic;
using System.Linq;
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
/// вкладки. После каждой правки — сохранить в <see cref="GroupFile"/> и сказать <see cref="Changed"/>. Одна на окно. Ничего не знает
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

    public GroupBook(GroupFile? file = null)
    {
        _file = file;
        if (file is null)
            return;
        _groups = file.Load(out var problem).Select(g => g.Copy()).ToList();
        Problem = problem is null ? null : $"Список групп испорчен — групп нет. {problem}";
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
        lock (_lock)
        {
            if (nicks.FirstOrDefault(n => _groups.Any(g => Has(g, n))) is { } busy)
                return GroupChange.Fail($"{busy} уже в группе {_groups.First(g => Has(g, busy)).Id}");
            var id = Enumerable.Range(1, int.MaxValue).First(i => _groups.All(g => g.Id != i));
            _groups.Add(new GroupInfo { Id = id, Server = server, Members = nicks, WaitMinutes = DefaultWait });
            return Done($"Группа {id}: {string.Join(", ", nicks)}, лидер {nicks[0]}", [], id);
        }
    }

    /// <summary>Добавить <paramref name="nick"/> в группу <paramref name="id"/> (сервер тот же, не больше десяти).</summary>
    public GroupChange Add(int id, string server, string nick)
    {
        nick = nick.Trim();
        lock (_lock)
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
        lock (_lock)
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
        lock (_lock)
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
        lock (_lock)
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group)
                return GroupChange.Fail($"Нет группы {id}");
            _groups.Remove(group);
            return Done($"Группа {id} распущена", [.. group.Members], id, disbanded: true);
        }
    }

    public GroupChange SetWait(int id, int minutes)
    {
        lock (_lock)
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
        lock (_lock)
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
        lock (_lock)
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
        lock (_lock)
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
        lock (_lock)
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
    /// Сохранить строки очереди группы (зовёт сама очередь при каждой правке, в том числе из потока бота). <see cref="Changed"/> не
    /// зовётся: состав и настройки группы те же.
    /// </summary>
    public void SaveQueue(int id, IReadOnlyList<QuestQueueRow> rows)
    {
        lock (_lock)
        {
            if (_groups.FirstOrDefault(g => g.Id == id) is not { } group || group.Queue.SequenceEqual(rows))
                return;
            group.Queue = [.. rows];
            Save();
        }
    }

    /// <summary>Включить или выключить «возвращать лидерство само» у группы.</summary>
    public GroupChange SetKeepLeader(int id, bool on)
    {
        lock (_lock)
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
        Save();
        Changed?.Invoke();
        return new GroupChange(true, text, left, id, disbanded);
    }

    private void Save()
    {
        if (_file?.TrySave(_groups) is { } problem)
            SaveFailed?.Invoke($"Не удалось сохранить группы: {problem}");
    }

    private static bool Has(GroupInfo g, string nick) => g.Members.Any(m => Same(m, nick));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
