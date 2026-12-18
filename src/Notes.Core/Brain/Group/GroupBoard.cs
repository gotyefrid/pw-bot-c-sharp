using System;
using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.Brain.Group;

/// <summary>Вкладка окна в группе: ник, имя группы, запущен ли на ней бот в режиме квестов.</summary>
public sealed record GroupTab(string Nick, string Group, bool Started);

/// <summary>Что сторож пати сейчас думает — для страницы заданий: строка про группу, предупреждение, кого нет на связи.</summary>
public sealed record GroupStatus(string Group, string Line, string? Warning, IReadOnlyList<string> Missing);

/// <summary>
/// Табло группы: вкладки одного окна бота с одним именем группы (<see cref="Settings.GroupSettings"/>) — одна группа. Одно на процесс
/// (<see cref="Shared"/>), рядом с <see cref="Follow.LeaderBoard"/>: вкладки других окон бота — посторонние. Здесь только то, что
/// должно пережить мозг (при перезаходе вкладки он новый): состав группы по порядку появления вкладок, «кто кого когда пригласил»,
/// «с какого времени нет на связи» и «сообщили ли об этом», WID знакомых персонажей. Решает сторож (<see cref="PartyKeeper"/>), табло
/// только помнит. Потокобезопасно: пишут потоки разных вкладок.
/// </summary>
public sealed class GroupBoard
{
    /// <summary>Не пересобирать пати из-за раздела лута чаще: два раза за это время на группу.</summary>
    public static readonly TimeSpan RebuildWindow = TimeSpan.FromMinutes(30);

    /// <summary>Пересборка пати идёт одним действием всех вкладок — повторные просьбы в эти секунды не считаем новой.</summary>
    public static readonly TimeSpan RebuildEpisode = TimeSpan.FromSeconds(60);

    public const int MaxRebuilds = 2;

    public static GroupBoard Shared { get; } = new();

    private readonly object _lock = new();
    private readonly List<GroupTab> _tabs = [];
    private readonly Dictionary<string, uint> _wids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string From, string To), DateTime> _invited = [];
    private readonly Dictionary<string, DateTime> _missingSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _told = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GroupStatus?> _status = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DateTime>> _rebuilds = new(StringComparer.OrdinalIgnoreCase);
    private sealed class Episode
    {
        public HashSet<string> Left { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Failed { get; set; }
    }

    private readonly Dictionary<string, Episode> _episodes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Вкладка сообщает: ник, имя группы (пусто — вкладка сама по себе) и запущена ли. Порядок вкладок — как они впервые сообщили;
    /// повторное сообщение меняет имя и «запущена», место не меняет.
    /// </summary>
    public void Report(string nick, string group, bool started)
    {
        if (nick.Length == 0)
            return;
        group = group.Trim();
        lock (_lock)
        {
            var at = _tabs.FindIndex(t => Same(t.Nick, nick));
            var tab = new GroupTab(nick, group, started);
            if (at < 0)
                _tabs.Add(tab);
            else
                _tabs[at] = tab;
            // Не запущена — на странице не должно висеть последнее «пати собрана»
            if (!started)
                _status.Remove(nick);
        }
    }

    /// <summary>Вкладку закрыли — в группе её больше нет (ни состава, ни таймера «нет на связи»).</summary>
    public void Remove(string nick)
    {
        lock (_lock)
        {
            _tabs.RemoveAll(t => Same(t.Nick, nick));
            _status.Remove(nick);
            _missingSince.Remove(nick);
            _told.Remove(nick);
        }
    }

    /// <summary>Вкладки группы <paramref name="group"/> (без учёта регистра) по порядку появления; пустое имя — никого.</summary>
    public IReadOnlyList<GroupTab> Members(string group)
    {
        group = group.Trim();
        if (group.Length == 0)
            return [];
        lock (_lock)
            return _tabs.Where(t => string.Equals(t.Group, group, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Запомнить WID персонажа, увиденного в снимке: ник и WID не меняются, а снимок вкладки бывает устаревшим.</summary>
    public void Seen(string nick, uint wid)
    {
        if (wid == 0)
            return;
        lock (_lock)
            _wids[nick] = wid;
    }

    public uint? WidOf(string nick)
    {
        lock (_lock)
            return _wids.TryGetValue(nick, out var wid) ? wid : null;
    }

    /// <summary>Лидер позвал <paramref name="to"/> в пати (<paramref name="at"/> — время снимка, как у остальных).</summary>
    public void Invited(string from, string to, DateTime at)
    {
        lock (_lock)
            _invited[(from.ToLowerInvariant(), to.ToLowerInvariant())] = at;
    }

    /// <summary>Приглашение исполнено (позванный в пати) — отметку «звал» снять: сервер тоже забывает его, звать снова можно сразу.</summary>
    public void ForgetInvite(string from, string to)
    {
        lock (_lock)
            _invited.Remove((from.ToLowerInvariant(), to.ToLowerInvariant()));
    }

    /// <summary>Когда <paramref name="from"/> в последний раз звал <paramref name="to"/>; null — не звал.</summary>
    public DateTime? InvitedAt(string from, string to)
    {
        lock (_lock)
            return _invited.TryGetValue((from.ToLowerInvariant(), to.ToLowerInvariant()), out var at) ? at : null;
    }

    /// <summary>
    /// Смотрит, кого из запущенных вкладок группы <paramref name="group"/> не видно (<paramref name="onLink"/> — свежий снимок): помнит,
    /// с какого времени. Вернулся — таймер сброшен и о нём можно сообщить снова.
    /// </summary>
    public void Observe(string group, DateTime now, Func<string, bool> onLink)
    {
        lock (_lock)
            foreach (var tab in Members(group))
            {
                if (tab.Started && !onLink(tab.Nick))
                {
                    if (!_missingSince.ContainsKey(tab.Nick))
                        _missingSince[tab.Nick] = now;
                }
                else
                {
                    _missingSince.Remove(tab.Nick);
                    _told.Remove(tab.Nick);
                }
            }
    }

    /// <summary>Кого из группы нет на связи и сколько уже: в порядке вкладок.</summary>
    public IReadOnlyList<(string Nick, TimeSpan Gone)> Missing(string group, DateTime now)
    {
        lock (_lock)
            return Members(group).Where(t => _missingSince.ContainsKey(t.Nick)).Select(t => (t.Nick, now - _missingSince[t.Nick])).ToList();
    }

    /// <summary>
    /// true один раз за отсутствие: <paramref name="nick"/> не на связи уже <paramref name="wait"/> и о нём ещё не сообщали. Отметка
    /// «сообщили» снимается, когда он вернулся.
    /// </summary>
    public bool TakeNotice(string nick, DateTime now, TimeSpan wait)
    {
        lock (_lock)
            return _missingSince.TryGetValue(nick, out var since) && now - since >= wait && _told.Add(nick);
    }

    /// <summary>
    /// Можно ли <paramref name="nick"/> выйти из пати группы, чтобы собрать её заново из-за раздела лута. Пересборку делают все вкладки
    /// сразу: пока идёт «эпизод» (<see cref="RebuildEpisode"/> от начала), каждая выходит один раз. Тот же ник просит снова, а лут опять
    /// случайный, — команда не помогла: отказ (иначе вкладки выходили бы по кругу всю минуту эпизода). Новая пересборка — не раньше конца
    /// эпизода и не больше <see cref="MaxRebuilds"/> за <see cref="RebuildWindow"/>.
    /// </summary>
    public bool TryRebuild(string group, string nick, DateTime now)
    {
        lock (_lock)
        {
            if (!_rebuilds.TryGetValue(group, out var times))
                _rebuilds[group] = times = [];
            if (!_episodes.TryGetValue(group, out var episode))
                _episodes[group] = episode = new();
            times.RemoveAll(t => now - t > RebuildWindow);
            if (times.Count > 0 && now - times[times.Count - 1] <= RebuildEpisode)
            {
                // Вышел уже, а лут снова случайный — команда не помогла: до конца эпизода не выходит никто
                if (episode.Failed || !episode.Left.Add(nick))
                    episode.Failed = true;
                return !episode.Failed;
            }

            if (times.Count >= MaxRebuilds)
                return false;
            times.Add(now);
            episode.Left.Clear();
            episode.Failed = false;
            episode.Left.Add(nick);
            return true;
        }
    }

    public void SetStatus(string nick, GroupStatus? status)
    {
        lock (_lock)
            _status[nick] = status;
    }

    /// <summary>Что сторож вкладки <paramref name="nick"/> думает сейчас; null — нет группы или сторож молчит.</summary>
    public GroupStatus? StatusOf(string nick)
    {
        lock (_lock)
            return _status.TryGetValue(nick, out var status) ? status : null;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
