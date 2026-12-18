using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.World;

namespace Notes.Core.Brain.Group;

/// <summary>Вкладка группы глазами сторожа: ник, запущена ли, свежий снимок (null — не на связи).</summary>
public sealed record KeeperMate(string Nick, bool Started, WorldState? World);

public enum KeeperKind { None, Leave, Loot, Invite, Accept }

/// <summary>
/// Решение сторожа: что отправить (<see cref="Action"/>), что написать (<see cref="Status"/> — для страницы и строки окна,
/// <see cref="Log"/> — подробнее, когда действие ушло) и что запомнить об отправленном (<see cref="Mate"/>, <see cref="Invite"/>).
/// </summary>
public sealed record KeeperDecision(KeeperKind Kind, string Status)
{
    public GameAction? Action { get; init; }
    public string? Log { get; init; }
    /// <summary>Кого зовём (ник).</summary>
    public string? Mate { get; init; }
    /// <summary>Какое приглашение принимаем: лидер и номер.</summary>
    public (uint Leader, uint Id)? Invite { get; init; }
    /// <summary>Что игроку стоит знать, не мешая работе (на страницу и в лог).</summary>
    public string? Warning { get; init; }
}

    /// <summary>Что сторож помнит сам, пока бот работает (между решениями).</summary>
public sealed class KeeperMemory
{
    /// <summary>Когда сторож впервые решал в этом запуске (null — ещё не решал).</summary>
    public DateTime? Since { get; set; }

    /// <summary>Раздел лута «свободный» уже отправлен, пока персонаж вне пати.</summary>
    public bool LootSent { get; set; }

    /// <summary>Сколько раз принимали это приглашение (лидер, номер) и когда последний раз.</summary>
    public Dictionary<(uint Leader, uint Id), (int Tries, DateTime At)> Accepts { get; } = [];
}

/// <summary>
/// Сторож пати: решение с каждого снимка, без сценария — «в чужой пати выйти; вне пати принять приглашение своего; зовущий —
/// пригласить». Сбой любой команды лечится следующим снимком. Приглашает «зовущий»: лидер нашей пати, пока её нет — первый по
/// списку из запущенных на связи. Целую пати не разбирает никогда, кроме одного случая: у пати только из своих раздел лута
/// случайный (готовой пати его не сменить) — тогда все свои выходят и пати собирается заново со свободным.
/// Чистая функция: хода не занимает, ничего не меняет (запоминает отправленное тот, кто отправил).
/// </summary>
public static class PartyKeeper
{
    /// <summary>Одного и того же зовём не чаще: сервер молча отказывает повторному приглашению в течение 30 с (проверено в игре).</summary>
    public static readonly TimeSpan ReInvite = TimeSpan.FromSeconds(31);

    /// <summary>Повтор принятия: после ответа без итога клиент 5 с «зависает» в ожидании.</summary>
    public static readonly TimeSpan AcceptRetry = TimeSpan.FromSeconds(5);

    /// <summary>Приглашение «после своей отправки»: запас на то, что часы снимка и клиента расходятся на доли секунды.</summary>
    public static readonly TimeSpan InviteSlack = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Сразу после запуска не выходим из пати: вкладки группы могут ещё подключаться, и пати «из своих» выглядела бы чужой.
    /// </summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(8);

    public const int Capacity = 10;
    public const int AcceptTries = 3;

    /// <param name="me">Свежий снимок своего персонажа.</param>
    /// <param name="tabs">Вкладки группы по порядку, среди них и своя.</param>
    /// <param name="busy">Команда пати уже ждёт итога — ничего не отправляем.</param>
    public static KeeperDecision Decide(WorldState me, string group, IReadOnlyList<KeeperMate> tabs, GroupBoard board, KeeperMemory memory,
        DateTime now, bool busy)
    {
        var myNick = me.Host.Name;
        var nicks = tabs.Select(t => t.Nick).ToHashSet(StringComparer.OrdinalIgnoreCase);
        uint WidOf(KeeperMate t) => t.World?.Host.Wid ?? board.WidOf(t.Nick) ?? 0;
        var wids = tabs.Select(WidOf).Where(w => w != 0).ToHashSet();
        bool Ours(uint wid, PartyInfo party)
            => wids.Contains(wid) || party.Members.FirstOrDefault(m => m.Wid == wid) is { Name.Length: > 0 } m && nicks.Contains(m.Name);

        // Наша пати: лидер из своих; таких несколько — где своих больше, при равенстве — чей лидер раньше по списку
        var parties = tabs.Where(t => t.World is { Party.InParty: true } w && Ours(w.Party.LeaderWid, w.Party))
            .GroupBy(t => t.World!.Party.LeaderWid)
            .Select(g => (Leader: g.Key, Count: g.Count(), Order: tabs.ToList().FindIndex(t => WidOf(t) == g.Key) is var i and >= 0 ? i : int.MaxValue))
            .OrderByDescending(p => p.Count).ThenBy(p => p.Order).ToList();
        uint? chosen = parties.Count > 0 ? parties[0].Leader : null;

        string? warning = null;
        KeeperDecision Result(KeeperKind kind, string status) => new(kind, status) { Warning = warning };

        if (busy)
            return Result(KeeperKind.None, "жду ответа игры на команду пати");

        var party = me.Party;
        memory.Since ??= now;
        if (party.InParty && now - memory.Since.Value < Grace)
            return Result(KeeperKind.None, "осматриваюсь: вкладки группы подключаются");
        if (party.InParty)
        {
            var leaderName = party.Members.FirstOrDefault(m => m.Wid == party.LeaderWid)?.Name;
            var whose = string.IsNullOrEmpty(leaderName) ? "чужого игрока" : leaderName;
            if (!Ours(party.LeaderWid, party))
                return Leave($"выхожу из чужой пати ({whose})", "из чужой пати");
            if (chosen is { } big && big != party.LeaderWid)
                return Leave($"выхожу из меньшей пати своих (лидер {whose}) — собираемся в большей", "из меньшей пати своих");
            if (party.FreeLoot == false)
            {
                if (party.Members.All(m => Ours(m.Wid, party)) && board.TryRebuild(group, now))
                    return Leave("раздел лута у пати случайный, готовой его не сменить — выхожу, соберёмся заново со свободным", "пересобираю пати: лут не свободный");
                warning = party.Members.All(m => Ours(m.Wid, party))
                    ? "раздел лута у пати случайный и пересобрать её не вышло — оставляю как есть"
                    : "раздел лута у пати случайный, в ней посторонние — оставляю как есть";
            }
        }

        // Зовущий: лидер нашей пати; пати ни у кого нет — первый по списку из запущенных на связи
        var caller = chosen is { } leader
            ? tabs.FirstOrDefault(t => WidOf(t) == leader)
            : tabs.FirstOrDefault(t => t.Started && t.World is not null);
        if (caller is null)
            return Result(KeeperKind.None, chosen is null ? "некому собирать пати" : "лидер пати не из вкладок группы");
        if (!caller.Started)
        {
            warning = $"лидер пати {caller.Nick} — вкладка группы, но бот на ней не запущен: нажмите на ней «Старт» или пригласите сами";
            return Result(KeeperKind.None, $"пати без работающего лидера ({caller.Nick})");
        }

        return string.Equals(caller.Nick, myNick, StringComparison.OrdinalIgnoreCase)
            ? DecideCaller()
            : DecideMember(caller);

        KeeperDecision Leave(string log, string status)
            => new(KeeperKind.Leave, status) { Action = new PartyLeaveAction(), Log = log, Warning = warning };

        KeeperDecision DecideCaller()
        {
            var inParty = party.InParty;
            var size = inParty ? party.Members.Count : 1;
            var waiting = new List<string>();
            var gone = false;
            KeeperMate? invitee = null;
            foreach (var tab in tabs.Where(t => !string.Equals(t.Nick, myNick, StringComparison.OrdinalIgnoreCase)))
            {
                var w = tab.World;
                if (!tab.Started)
                    waiting.Add($"{tab.Nick}: бот не запущен");
                else if (w is null)
                    gone = true; // сколько его нет, пишет «нет на связи» (табло группы)
                else if (inParty && w.Party.InParty && w.Party.LeaderWid == party.LeaderWid)
                    continue;
                else if (w.Party.InParty)
                    waiting.Add($"{tab.Nick}: ещё в другой пати");
                else if (!SameMap(me, w))
                    waiting.Add($"{tab.Nick}: на другой карте");
                else if (size >= Capacity)
                    waiting.Add("пати полная");
                else if (board.InvitedAt(myNick, tab.Nick) is { } at && now - at < ReInvite)
                    waiting.Add($"{tab.Nick}: позвал, жду ответа");
                else if (invitee is null)
                    invitee = tab;
                else
                    waiting.Add($"{tab.Nick}: очередь");
            }

            if (invitee is null)
                return Result(KeeperKind.None, waiting.Count > 0 ? "жду: " + string.Join(", ", waiting) : gone ? "жду вернувшихся"
                    : !inParty ? "в группе больше никого нет" : Assembled() ? "пати собрана" : "в пати");

            // Раздел лута берётся при создании пати: свободный ставим до первого приглашения, вне пати
            if (!inParty && !memory.LootSent)
                return new KeeperDecision(KeeperKind.Loot, "собираю пати: ставлю свободный раздел лута")
                    { Action = new PartyLootAction(true), Log = "ставлю свободный раздел лута перед созданием пати", Warning = warning };

            return new KeeperDecision(KeeperKind.Invite, $"собираю пати: приглашаю {invitee.Nick}")
            {
                Action = new PartyInviteAction(WidOf(invitee), invitee.Nick), Mate = invitee.Nick, Warning = warning,
                Log = $"приглашаю в пати {invitee.Nick}" + (waiting.Count > 0 ? $" (остальные: {string.Join(", ", waiting)})" : ""),
            };
        }

        KeeperDecision DecideMember(KeeperMate callerTab)
        {
            if (party.InParty)
                return Result(KeeperKind.None, Assembled() ? "пати собрана" : "в пати, жду остальных");

            var sentAt = board.InvitedAt(callerTab.Nick, myNick);
            var callerWid = WidOf(callerTab);
            var waitingRetry = false;
            foreach (var invite in party.Invites.Where(i => !i.Expired && i.LeaderWid == callerWid).OrderBy(i => i.Age))
            {
                // Старое приглашение (от прежней пати, висит до конца срока) принимать нельзя: ответ со старым номером теряется
                if (sentAt is null || now - invite.Age < sentAt.Value - InviteSlack)
                    continue;
                memory.Accepts.TryGetValue((invite.LeaderWid, invite.Id), out var tried);
                if (tried.Tries >= AcceptTries)
                    continue;
                if (tried.Tries > 0 && now - tried.At < AcceptRetry)
                {
                    waitingRetry = true;
                    continue;
                }

                return new KeeperDecision(KeeperKind.Accept, $"принимаю приглашение от {callerTab.Nick}")
                {
                    Action = new PartyAcceptAction(invite.LeaderWid, invite.Id, callerTab.Nick), Invite = (invite.LeaderWid, invite.Id), Warning = warning,
                    Log = $"принимаю приглашение в пати от {callerTab.Nick}" + (tried.Tries > 0 ? $" (попытка {tried.Tries + 1})" : ""),
                };
            }

            return Result(KeeperKind.None, waitingRetry ? $"принял приглашение от {callerTab.Nick}, жду входа в пати" : $"жду приглашение от {callerTab.Nick}");
        }

        // Все запущенные на связи — в одной пати с нами
        bool Assembled() => party.InParty
            && tabs.Where(t => t.Started && t.World is not null).All(t => t.World!.Party.InParty && t.World.Party.LeaderWid == party.LeaderWid);
    }

    /// <summary>
    /// Звавший видит, что позванный уже в его пати, — отметка «звал» больше не нужна (проверено в игре: после принятия лидер зовёт
    /// того же снова без 30-секундного ожидания). Зовётся перед <see cref="Decide"/>.
    /// </summary>
    public static void Settle(WorldState me, IReadOnlyList<KeeperMate> tabs, GroupBoard board)
    {
        if (!me.Party.InParty || me.Party.LeaderWid != me.Host.Wid)
            return;
        foreach (var tab in tabs.Where(t => t.World is { Party.InParty: true } w && w.Party.LeaderWid == me.Host.Wid && !string.Equals(t.Nick, me.Host.Name, StringComparison.OrdinalIgnoreCase)))
            board.ForgetInvite(me.Host.Name, tab.Nick);
    }

    /// <summary>Что запомнить, когда решение ушло в игру (<see cref="KeeperDecision.Action"/> отправлено).</summary>
    public static void Sent(KeeperDecision decision, string myNick, GroupBoard board, KeeperMemory memory, DateTime now)
    {
        switch (decision.Kind)
        {
            case KeeperKind.Loot:
                memory.LootSent = true;
                break;
            case KeeperKind.Invite:
                board.Invited(myNick, decision.Mate!, now);
                break;
            case KeeperKind.Accept:
            {
                var key = decision.Invite!.Value;
                memory.Accepts[key] = ((memory.Accepts.TryGetValue(key, out var tried) ? tried.Tries : 0) + 1, now);
                break;
            }
        }
    }

    // Приглашаемый должен быть на той же карте, что и зовущий (сервер иначе отказывает)
    private static bool SameMap(WorldState a, WorldState b) => a.MapFolder == b.MapFolder && a.Map?.Id == b.Map?.Id;
}
