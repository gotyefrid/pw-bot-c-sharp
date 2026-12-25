using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Calls;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// «Доступные» для страницы заданий: то же правило, что у бота (<see cref="QuestOffers.Takeable"/>), но спрашиваем в фоне и редко — свой
/// список игра заменяет, только когда появилось новое. Пока ответа нет — прежний список (сначала — список игры); готовый заменяет его целиком.
/// </summary>
/// <param name="check">Проверка игры для персонажа снимка; отказ (не в мире, не вышло) — остаётся прежний список, снова через <see cref="Gap"/>.</param>
/// <param name="byJournal">Задание берётся снова, хоть и записано в сданные (<see cref="QuestQueue.ByJournal"/>).</param>
/// <param name="finish">Дочитать задание, которое игра даёт (в фоне, раз на проверку).</param>
/// <param name="run">Выполнить в фоне.</param>
/// <param name="failed">Проверка не вышла — почему (в лог); та же причина снова — только после удачной проверки.</param>
public sealed class PageOffers(Func<WorldState, IReadOnlyList<int>, CallResult> check, Func<int, bool> byJournal, Func<QuestInfo, QuestInfo> finish, Func<DateTime> now, Action<Action> run,
    Action<string> failed)
{
    /// <summary>Между началами проверок: проверка — вызов в главном потоке игры.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(10);

    /// <summary>Журнал, уровень и сданные прежние — всё равно перепроверить: новый день, расписание, деньги, предметы.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private string? _nick;
    private IReadOnlyList<QuestInfo>? _list;
    private string? _key;
    private DateTime? _askedAt;
    private bool _asking;
    private readonly HashSet<string> _told = [];

    /// <summary>Что показать по снимку <paramref name="w"/>; null — заданий не читали. Зовут, только пока страница открыта.</summary>
    public IReadOnlyList<QuestInfo>? Of(WorldState w)
    {
        if (w is not { Quests: { } journal, QuestCandidates: { } candidates })
            return w.AvailableQuests;
        var done = (w.QuestsDone ?? []).Where(d => !d.Failed).Select(d => d.Id).ToHashSet();
        var taken = journal.Select(q => q.Id).ToHashSet();
        var key = $"{w.Host.Level}|{string.Join(",", taken)}|{string.Join(",", done)}";
        var start = false;
        IReadOnlyList<QuestInfo>? list;
        lock (_gate)
        {
            if (_nick != w.Host.Name)
                (_nick, _list, _key, _askedAt) = (w.Host.Name, null, null, null);
            // Взял или сдал — убираем сразу и насовсем: иначе сданное дневное мелькнуло бы до следующей проверки
            _list = _list?.Where(q => !taken.Contains(q.Id) && (!done.Contains(q.Id) || byJournal(q.Id))).ToList();
            list = _list;
            var since = _askedAt is { } at ? now() - at : TimeSpan.MaxValue;
            if (!_asking && candidates.Count > 0 && since >= (key != _key ? Gap : Again))
                (start, _asking, _askedAt, _key) = (true, true, now(), key);
        }
        if (start)
            run(() => Ask(w));
        return list ?? w.AvailableQuests;
    }

    private void Ask(WorldState w)
    {
        IReadOnlyList<QuestInfo>? found = null;
        string? problem;
        try
        {
            var takeable = QuestOffers.Takeable(w, ids => check(w, ids), new QuestSettings { SkipNames = [] }, out problem);
            if (problem is null)
                found = takeable?.Select(finish).ToList();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            problem = e.Message;
        }
        bool tell;
        lock (_gate)
        {
            _asking = false;
            if (problem is null)
                _told.Clear();
            tell = problem is not null && _told.Add(problem);
            // Вошёл другой персонаж — ответ не о нём
            if (_nick == w.Host.Name)
            {
                if (found is not null)
                    _list = found;
                else
                    _key = null;
            }
        }
        if (tell)
            failed(problem!);
    }
}
