using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain.Group;

/// <summary>Цвет строки: серый — нейтрально, зелёный — хорошо, синий — идёт работа, жёлтый — внимание, красный — беда.</summary>
public enum GroupTone { Gray, Ok, Blue, Warn, Red }

/// <summary>Что окно знает о вкладке персонажа: открыта ли она и подключён ли её клиент.</summary>
public sealed record TabState(bool Open, bool Connected);

/// <summary>Участник группы для показа: ник, выбранный лидер (корона), цвет и текст состояния.</summary>
public sealed record GroupMemberView(string Nick, bool Chosen, GroupTone Tone, string Text, bool Open, bool Connected, bool Started);

/// <summary>Группа для показа: итог в шапке, участники, «что будет при Старт», предупреждение сторожа.</summary>
public sealed record GroupViewModel(int Id, string Server, int WaitMinutes, bool Started, GroupTone Tone, string Summary,
    IReadOnlyList<GroupMemberView> Members, string? Hint, string? Warning, bool Attention);

/// <summary>
/// Чистая функция «что показать»: группа (<see cref="GroupInfo"/>) + свежие снимки вкладок (<see cref="Follow.LeaderBoard"/>) + табло
/// (<see cref="GroupBoard"/>) + сведения окна о вкладках → итог группы, строка «что будет при Старт», список участников с состоянием.
/// Одна на окно, страницу заданий и канал управления: тексты состояний везде одни. Группа ничего не знает о режимах бота.
/// </summary>
public static class GroupView
{
    /// <summary>Снимок вкладки; null — нет свежего (клиент закрыт, отключён, завис).</summary>
    public delegate WorldState? Snapshots(string nick);

    public static GroupViewModel Build(GroupInfo group, GroupBoard board, Snapshots snapshot, Func<string, TabState> tabs, DateTime now,
        bool canParty = true, bool canLeader = true)
    {
        var key = group.Id.ToString();
        var members = board.Members(key);
        var chosen = group.Members[0];
        var missing = board.Missing(key, now).ToDictionary(m => m.Nick, m => m.Gone, StringComparer.OrdinalIgnoreCase);
        var worlds = members.ToDictionary(m => m.Nick, m => snapshot(m.Nick), StringComparer.OrdinalIgnoreCase);
        var started = members.Where(m => m.Started).Select(m => m.Nick).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wait = group.WaitMinutes;

        uint WidOf(string nick) => worlds[nick]?.Host.Wid ?? board.WidOf(nick) ?? 0;
        var nicks = members.Select(m => m.Nick).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wids = members.Select(m => WidOf(m.Nick)).Where(w => w != 0).ToHashSet();
        bool Ours(uint wid, PartyInfo party)
            => wids.Contains(wid) || party.Members.FirstOrDefault(m => m.Wid == wid) is { Name.Length: > 0 } m && nicks.Contains(m.Name);

        // Наша пати: лидер из своих; их несколько — где своих больше, при равенстве — чей лидер раньше в составе
        var parties = members.Where(m => worlds[m.Nick] is { Party.InParty: true } w && Ours(w.Party.LeaderWid, w.Party))
            .GroupBy(m => worlds[m.Nick]!.Party.LeaderWid)
            .Select(g => (Leader: g.Key, Count: g.Count(), Order: members.ToList().FindIndex(m => WidOf(m.Nick) == g.Key) is var i and >= 0 ? i : int.MaxValue))
            .OrderByDescending(p => p.Count).ThenBy(p => p.Order).ToList();
        uint? partyLeader = parties.Count > 0 ? parties[0].Leader : null;
        var partyLeaderNick = partyLeader is { } pl ? members.FirstOrDefault(m => WidOf(m.Nick) == pl)?.Nick : null;
        // Зовущий: лидер нашей пати, а пока её нет — первый запущенный на связи
        var caller = partyLeaderNick ?? members.FirstOrDefault(m => m.Started && worlds[m.Nick] is not null)?.Nick;

        var views = new List<GroupMemberView>();
        foreach (var m in members)
        {
            var tab = tabs(m.Nick);
            var (tone, text) = State(m.Nick);
            views.Add(new GroupMemberView(m.Nick, Same(m.Nick, chosen), tone, text, tab.Open, tab.Connected, m.Started));
        }

        var warning = members.Select(m => board.StatusOf(m.Nick)?.Warning).FirstOrDefault(w => w is not null);
        var inParty = members.Count(m => worlds[m.Nick] is { Party.InParty: true } w && partyLeader == w.Party.LeaderWid);
        var anyStarted = started.Count > 0;
        var onLinkStarted = members.Where(m => m.Started && worlds[m.Nick] is not null).ToList();
        var assembled = partyLeader is not null && onLinkStarted.Count > 0
            && onLinkStarted.All(m => worlds[m.Nick]!.Party is { InParty: true } p && p.LeaderWid == partyLeader);

        GroupTone tone2;
        string summary;
        if (!canParty)
        {
            (tone2, summary) = (GroupTone.Warn, "на этом сервере пати собирать не умею");
            views = views.Select(v => v with { Tone = GroupTone.Gray, Text = v.Open ? (v.Connected ? "пати не собираю" : "клиент не подключён") : "вкладка закрыта" }).ToList();
        }
        else if (missing.Count > 0)
        {
            var worst = missing.OrderByDescending(m => m.Value).First();
            (tone2, summary) = (GroupTone.Red, $"ждём {worst.Key}: {(int)worst.Value.TotalMinutes} из {wait} мин");
        }
        else if (!anyStarted)
            (tone2, summary) = (GroupTone.Gray, partyLeader is not null && inParty == members.Count ? "пати собрана · бот не запущен" : "не запущена");
        else if (assembled && inParty == members.Count)
            (tone2, summary) = (GroupTone.Ok, "пати собрана" + LootText());
        else
            (tone2, summary) = (GroupTone.Blue, $"собираю пати: {inParty} из {members.Count}");

        string? hint = null;
        if (canParty && !anyStarted)
        {
            hint = partyLeaderNick is { } existing
                ? Same(existing, chosen)
                    ? $"Пати уже собрана (лидер {existing}): бот её не разбирает, дозовёт недостающих."
                    : $"Пати уже собрана (лидер {existing}): бот её не разбирает, дозовёт недостающих и передаст лидерство персонажу {chosen}."
                : $"{chosen} создаст пати со свободным лутом и позовёт остальных — они примут сами. Вылетевшего позовёт снова.";
        }
        else if (missing.Count > 0)
        {
            var nick = missing.OrderByDescending(m => m.Value).First().Key;
            hint = $"{nick} вылетел: его вкладка перезаходит в игру." + (caller is not null && !Same(caller, nick) ? $" Вернётся — {caller} позовёт его снова." : "")
                   + $" Через {wait} мин придёт сообщение в Telegram.";
        }

        return new GroupViewModel(group.Id, group.Server, wait, anyStarted, tone2, summary, views, hint, warning, Attention: missing.Count > 0 || warning is not null);

        string LootText() => worlds[onLinkStarted[0].Nick]!.Party.FreeLoot switch { true => " · лут свободный", false => " · лут случайный", null => "" };

        (GroupTone, string) State(string nick)
        {
            var tab = tabs(nick);
            var s = worlds[nick];
            var isStarted = started.Contains(nick);
            if (!tab.Open)
                return (GroupTone.Gray, "вкладка закрыта");
            if (!tab.Connected)
                return (GroupTone.Gray, "клиент не подключён");
            if (s is null)
            {
                if (missing.TryGetValue(nick, out var gone))
                    return gone.TotalMinutes >= wait
                        ? (GroupTone.Red, $"нет на связи {(int)gone.TotalMinutes} мин — сообщил в Telegram")
                        : (GroupTone.Red, $"нет на связи · {(int)gone.TotalMinutes} из {wait} мин");
                return (GroupTone.Gray, "нет данных от клиента");
            }

            var party = s.Party;
            if (party.InParty)
            {
                var leaderName = party.Members.FirstOrDefault(m => m.Wid == party.LeaderWid)?.Name;
                if (!Ours(party.LeaderWid, party))
                {
                    var whose = string.IsNullOrEmpty(leaderName) ? "чужого игрока" : leaderName;
                    return isStarted ? (GroupTone.Warn, $"в чужой пати ({whose}) — выходит")
                        : (GroupTone.Warn, $"в чужой пати ({whose}) — сам не выйдет: бот не запущен");
                }

                var iAmLeader = party.LeaderWid == s.Host.Wid;
                if (iAmLeader && !Same(nick, chosen) && partyLeader == party.LeaderWid)
                    return Transfer();
                var role = iAmLeader ? "в пати · лидер" : "в пати";
                return isStarted ? (GroupTone.Ok, role) : (GroupTone.Gray, role + " · бот не запущен");

                (GroupTone, string) Transfer()
                {
                    var w = worlds[chosen];
                    var wantWid = WidOf(chosen);
                    if (wantWid == 0 || party.Members.All(m => m.Wid != wantWid))
                        return (GroupTone.Gray, $"в пати · лидер пати сейчас — передам лидерство, когда {chosen} войдёт");
                    if (!group.KeepLeader && !board.LeaderRequested(key, now))
                        return (GroupTone.Gray, "в пати · лидер пати сейчас — лидерство само не возвращается (выключено): нажмите «лидером»");
                    if (!canLeader)
                        return (GroupTone.Warn, "в пати · лидер пати сейчас — на этом сервере передавать лидерство не умею");
                    if (!isStarted)
                        return (GroupTone.Warn, "в пати · лидер пати сейчас — бот не запущен: передать лидерство некому");
                    if (!started.Contains(chosen) || w is null)
                        return (GroupTone.Gray, $"в пати · лидер пати сейчас — передам лидерство персонажу {chosen}, когда его бот будет на связи");
                    return (GroupTone.Blue, $"в пати · лидер пати сейчас — передаёт лидерство персонажу {chosen}…");
                }
            }

            if (!isStarted)
                return (GroupTone.Gray, "бот не запущен — в пати не зову");
            if (caller is null)
                return (GroupTone.Gray, "жду остальных");
            if (Same(caller, nick))
                return (GroupTone.Blue, "собирает пати");
            var callerWorld = worlds[caller];
            if (callerWorld is not null && !PartyKeeper.SameMap(callerWorld, s))
                return (GroupTone.Warn, "на другой карте — позову, когда вернётся");
            if (board.InvitedAt(caller, nick) is { } at && now - at < PartyKeeper.ReInvite)
                return (GroupTone.Blue, "зову в пати…");
            return (GroupTone.Gray, "жду очереди на приглашение");
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
