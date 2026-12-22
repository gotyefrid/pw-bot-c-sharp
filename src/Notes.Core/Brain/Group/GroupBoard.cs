using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Brain.Team;
using Notes.Core.Settings;

namespace Notes.Core.Brain.Group;

/// <summary>Участник группы: ник, ключ группы (её номер) и запущен ли на его вкладке бот.</summary>
public sealed record GroupTab(string Nick, string Group, bool Started);

/// <summary>Что сторож пати сейчас думает — для страницы заданий: строка про группу, предупреждение, кого нет на связи.</summary>
public sealed record GroupStatus(string Group, string Line, string? Warning, IReadOnlyList<string> Missing);

/// <summary>
/// Табло групп: состав групп окна приходит из книги (<see cref="GroupBook"/>, <see cref="SetGroups"/>), ключ группы — её номер. Одно
/// на процесс (<see cref="Shared"/>), рядом с <see cref="Follow.LeaderBoard"/>: вкладки других окон бота — посторонние. Здесь только
/// то, что должно пережить мозг (при перезаходе вкладки он новый): состав по порядку книги (первый — лидер), у кого запущен бот,
/// «кто кого когда пригласил», «с какого времени нет на связи» и «сообщили ли об этом», WID знакомых персонажей, приказы «выйти из
/// пати», когда в последний раз передавали лидерство. Решает сторож (<see cref="PartyKeeper"/>), табло только помнит.
/// Потокобезопасно: пишут потоки разных вкладок.
/// </summary>
public sealed class GroupBoard
{
    /// <summary>Не пересобирать пати из-за раздела лута чаще: два раза за это время на группу.</summary>
    public static readonly TimeSpan RebuildWindow = TimeSpan.FromMinutes(30);

    /// <summary>Пересборка пати идёт одним действием всех вкладок — повторные просьбы в эти секунды не считаем новой.</summary>
    public static readonly TimeSpan RebuildEpisode = TimeSpan.FromSeconds(60);

    public const int MaxRebuilds = 2;

    /// <summary>Приказ «выйти из пати» исполняется не позже, чем через столько: потом он уже не про то, что видит игрок.</summary>
    public static readonly TimeSpan LeaveOrderLife = TimeSpan.FromSeconds(10);

    /// <summary>Явная просьба «лидером» действует столько: сторож успевает передать лидерство.</summary>
    public static readonly TimeSpan LeaderRequestLife = TimeSpan.FromMinutes(2);

    public static GroupBoard Shared { get; } = new();

    private readonly object _lock = new();
    private List<GroupInfo> _groups = [];
    private readonly HashSet<string> _started = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _leaveOrders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _leaderGiven = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _leaderRequested = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, uint> _wids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string From, string To), DateTime> _invited = [];
    private readonly Dictionary<string, DateTime> _missingSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _told = new(StringComparer.OrdinalIgnoreCase);
    // Об отсутствии этих ников сообщит не сторож, а тот, кто их ждёт (задания группы): ник → когда это подтвердили последний раз
    private readonly Dictionary<string, DateTime> _noticeLeft = new(StringComparer.OrdinalIgnoreCase);
    // Подтверждение живёт столько: перестали подтверждать (боты заданий встали) — сообщает сторож
    private static readonly TimeSpan NoticeLeftFor = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, GroupStatus?> _status = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DateTime>> _rebuilds = new(StringComparer.OrdinalIgnoreCase);
    private sealed class Episode
    {
        public HashSet<string> Left { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Failed { get; set; }
    }

    private readonly Dictionary<string, Episode> _episodes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Состав групп из книги (при каждой её правке). Приглашения, таймеры и «запущена» оставшихся не сбрасываются.</summary>
    public void SetGroups(IReadOnlyList<GroupInfo> groups)
    {
        lock (_lock)
        {
            _groups = groups.Select(g => g.Copy()).ToList();
            foreach (var gone in _status.Keys.Where(n => GroupOfLocked(n).Length == 0).ToList())
                _status.Remove(gone);
        }
    }

    /// <summary>Ключ группы (её номер) персонажа; пусто — не в группе.</summary>
    public string GroupOf(string nick)
    {
        lock (_lock)
            return GroupOfLocked(nick);
    }

    private string GroupOfLocked(string nick)
        => _groups.FirstOrDefault(g => g.Members.Any(m => Same(m, nick)))?.Id.ToString() ?? "";

    /// <summary>Сколько минут ждать вылетевшего в группе <paramref name="group"/> (ключ); группы нет — по умолчанию.</summary>
    public int WaitMinutesOf(string group)
    {
        lock (_lock)
            return _groups.FirstOrDefault(g => g.Id.ToString() == group)?.WaitMinutes ?? GroupBook.DefaultWait;
    }

    /// <summary>Радиус сбора перед боем (м) группы <paramref name="group"/> (ключ); группы нет — по умолчанию.</summary>
    public int GatherRadiusOf(string group)
    {
        lock (_lock)
            // Границы — и для числа, вписанного в groups.json руками
            return Math.Max(GroupBook.MinGather, Math.Min(GroupBook.MaxGather, _groups.FirstOrDefault(g => g.Id.ToString() == group)?.GatherRadius ?? GroupBook.DefaultGather));
    }

    /// <summary>«Задания группы» группы <paramref name="group"/> (ключ); группы нет — «любые».</summary>
    public TeamScope ScopeOf(string group)
    {
        lock (_lock)
            return TeamScopes.Valid(_groups.FirstOrDefault(g => g.Id.ToString() == group)?.Scope ?? TeamScope.Any);
    }

    /// <summary>Галка очереди группы <paramref name="group"/> (ключ) «собирать автоматически по окончании»; группы нет — нет.</summary>
    public bool AutoGatherOf(string group)
    {
        lock (_lock)
            return _groups.FirstOrDefault(g => g.Id.ToString() == group)?.AutoGather ?? false;
    }

    /// <summary>Сколько погибшему ждать воскрешения в группе <paramref name="group"/> (ключ); группы нет — по умолчанию.</summary>
    public TimeSpan ReviveWaitOf(string group)
    {
        lock (_lock)
            return TimeSpan.FromSeconds(Math.Max(0, Math.Min(GroupBook.MaxReviveWait,
                _groups.FirstOrDefault(g => g.Id.ToString() == group)?.ReviveWaitSeconds ?? GroupBook.DefaultReviveWait)));
    }

    /// <summary>Вкладка сообщает, запущен ли на ней бот. Состав группы это не меняет.</summary>
    public void Report(string nick, bool started)
    {
        if (nick.Length == 0)
            return;
        lock (_lock)
        {
            if (started)
                _started.Add(nick);
            else
            {
                _started.Remove(nick);
                // Не запущена — на странице не должно висеть последнее «пати собрана»
                _status.Remove(nick);
            }
        }
    }

    /// <summary>Вкладку закрыли — «запущена» и таймер «нет на связи» снимаются; из группы он не выбывает (его пати остальным не чужая).</summary>
    public void Remove(string nick)
    {
        lock (_lock)
        {
            _started.Remove(nick);
            _status.Remove(nick);
            _missingSince.Remove(nick);
            _told.Remove(nick);
        }
    }

    /// <summary>Участники группы <paramref name="group"/> (ключ) в порядке книги — первый лидер; пустой ключ — никого.</summary>
    public IReadOnlyList<GroupTab> Members(string group)
    {
        group = group.Trim();
        if (group.Length == 0)
            return [];
        lock (_lock)
            return _groups.FirstOrDefault(g => g.Id.ToString() == group)?.Members.Select(m => new GroupTab(m, group, _started.Contains(m))).ToList() ?? [];
    }

    /// <summary>Приказ «выйти из пати» для <paramref name="nick"/> (убран из группы): живёт <see cref="LeaveOrderLife"/>.</summary>
    public void OrderLeave(string nick, DateTime now)
    {
        lock (_lock)
            _leaveOrders[nick] = now;
    }

    /// <summary>Есть ли для <paramref name="nick"/> свежий приказ «выйти из пати»; протухший не считается (его снимает <see cref="TakeExpiredLeaves"/>).</summary>
    public bool HasLeaveOrder(string nick, DateTime now)
    {
        lock (_lock)
            return _leaveOrders.TryGetValue(nick, out var at) && now - at <= LeaveOrderLife;
    }

    /// <summary>Сам ли возвращать лидерство группы <paramref name="group"/> (ключ); группы нет — да.</summary>
    public bool KeepLeaderOf(string group)
    {
        lock (_lock)
            return _groups.FirstOrDefault(g => g.Id.ToString() == group)?.KeepLeader ?? true;
    }

    /// <summary>Лидерство просили передать явно («лидером»): сторож передаст его и при выключенном автовозврате, пока просьба свежа.</summary>
    public void RequestLeader(string group, DateTime now)
    {
        lock (_lock)
            _leaderRequested[group] = now;
    }

    public bool LeaderRequested(string group, DateTime now)
    {
        lock (_lock)
            return _leaderRequested.TryGetValue(group, out var at) && now - at <= LeaderRequestLife;
    }

    /// <summary>Просьба исполнена (лидерство передано) — снять.</summary>
    public void ClearLeaderRequest(string group)
    {
        lock (_lock)
            _leaderRequested.Remove(group);
    }

    /// <summary>Ники, чей приказ «выйти из пати» протух неисполненным (бот не ходил: персонаж мёртв, слот занят), — по разу; приказ снимается.</summary>
    public IReadOnlyList<string> TakeExpiredLeaves(DateTime now)
    {
        lock (_lock)
        {
            var expired = _leaveOrders.Where(o => now - o.Value > LeaveOrderLife).Select(o => o.Key).ToList();
            foreach (var nick in expired)
                _leaveOrders.Remove(nick);
            return expired;
        }
    }

    /// <summary>Приказ исполнен (или выполнять нечего) — снять.</summary>
    public void ClearLeaveOrder(string nick)
    {
        lock (_lock)
            _leaveOrders.Remove(nick);
    }

    /// <summary>Лидерство группы передавали в <paramref name="at"/> (время снимка).</summary>
    public void LeaderGiven(string group, DateTime at)
    {
        lock (_lock)
            _leaderGiven[group] = at;
    }

    /// <summary>Когда в последний раз передавали лидерство группы; null — не передавали.</summary>
    public DateTime? LeaderGivenAt(string group)
    {
        lock (_lock)
            return _leaderGiven.TryGetValue(group, out var at) ? at : null;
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
    /// «сообщили» снимается, когда он вернулся. Об отсутствии того, о ком сообщит другой (<see cref="LeaveNotice"/>), — false: письмо
    /// одно, от него.
    /// </summary>
    public bool TakeNotice(string nick, DateTime now, TimeSpan wait)
    {
        lock (_lock)
            return !(_noticeLeft.TryGetValue(nick, out var left) && now - left <= NoticeLeftFor)
                   && _missingSince.TryGetValue(nick, out var since) && now - since >= wait && _told.Add(nick);
    }

    /// <summary>
    /// Об отсутствии <paramref name="nick"/> сообщит не сторож, а тот, кто его ждёт (задания группы с делом для него в очереди):
    /// подтверждать каждый ход, иначе через <see cref="NoticeLeftFor"/> снова сообщает сторож.
    /// </summary>
    public void LeaveNotice(string nick, DateTime now)
    {
        lock (_lock)
            _noticeLeft[nick] = now;
    }

    /// <summary>
    /// Сообщили о не вернувшемся <paramref name="nick"/> сами (вся группа встала): сторож пати о нём больше не пишет, пока он не вернётся.
    /// </summary>
    public void MarkNoticed(string nick)
    {
        lock (_lock)
            _told.Add(nick);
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
