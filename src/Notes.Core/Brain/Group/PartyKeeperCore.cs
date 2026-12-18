using System;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Follow;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain.Group;

/// <summary>Что сторожу пати нужно от того, кто его гоняет: мозг запущенного бота (<see cref="PartyKeeperBehavior"/>) или вкладка при стоящем боте.</summary>
public interface IKeeperHost
{
    /// <summary>Свежий снимок своего персонажа.</summary>
    WorldState World { get; }

    DateTime Now { get; }

    Capabilities Capabilities { get; }

    /// <summary>Команда пати уже ждёт итога — новую не шлём.</summary>
    bool Pending { get; }

    /// <summary>Строка в лог не чаще раза в <paramref name="seconds"/> с для одного ключа.</summary>
    void Say(string key, string message, LogLevel level = LogLevel.Info, double seconds = 30);

    /// <summary>В лог и в Telegram («нужна помощь»), не чаще раза в <paramref name="seconds"/> с для одного ключа.</summary>
    void Alarm(string key, string message, double seconds = 1800);

    /// <summary>Отправить команду пати; false — не ушла (слот занят, отказ).</summary>
    bool Send(GameAction action);

    void Info(string message);
}

/// <summary>
/// Сторож пати одного персонажа: персонажи группы (<see cref="GroupBook"/>) собираются в пати и держат её, пока клиент подключён, —
/// бот запущен или нет, в любом режиме. Один шаг — со свежего снимка (<see cref="Step"/>), решает <see cref="PartyKeeper"/>. Хода у бота
/// не занимает. Пока персонажа нет в группе или профиль не умеет — молчит (приказ «выйти из пати» исполняет и без группы). Что решил —
/// в <see cref="GroupBoard.SetStatus"/> для окна и страницы.
/// «Нет на связи»: вкладку группы, чей клиент подключён, не видно (клиент закрылся, идёт перезаход) — табло помнит с какого времени;
/// через «ждать вылетевшего» группы минут один раз сообщаем в Telegram (шлёт первая вкладка группы на связи). Из состава не
/// выбрасываем: вернётся — позовём.
/// </summary>
public sealed class PartyKeeperCore(LeaderBoard leaders, GroupBoard groups)
{
    private readonly KeeperMemory _memory = new();
    private string? _nick;

    /// <summary>Что делает сейчас (для строки бота); null — ничего.</summary>
    public string? Doing { get; private set; }

    /// <summary>Один шаг со свежего снимка.</summary>
    public void Step(IKeeperHost h)
    {
        Doing = null;
        var me = h.World;
        var nick = _nick = me.Host.Name;
        if (nick.Length == 0)
            return;
        // «Убран из группы» — выйти из пати: группы у него уже нет, но приказ исполняется
        if (groups.HasLeaveOrder(nick, h.Now))
        {
            LeaveByOrder(h, nick);
            return;
        }

        var group = groups.GroupOf(nick);
        if (group.Length == 0)
        {
            groups.SetStatus(nick, null);
            return;
        }

        if (h.Capabilities.WhyNot(Capability.Party) is { } why)
        {
            h.Say("party-cannot", $"Группа {group}: на этом сервере пати собирать не умею — {why}");
            groups.SetStatus(nick, new GroupStatus(group, "на этом сервере пати собирать не умею", why, []));
            return;
        }

        groups.Seen(nick, me.Host.Wid);
        var tabs = groups.Members(group).Select(t => new KeeperMate(t.Nick, t.Started || Same(t.Nick, nick), Same(t.Nick, nick) ? me : leaders.Find(t.Nick, h.Now))).ToList();
        foreach (var tab in tabs.Where(t => t.World is not null))
            groups.Seen(tab.Nick, tab.World!.Host.Wid);

        groups.Observe(group, h.Now, n => Same(n, nick) || leaders.Find(n, h.Now) is not null);
        var missing = groups.Missing(group, h.Now);
        var waitMinutes = groups.WaitMinutesOf(group);
        var wait = TimeSpan.FromMinutes(waitMinutes);
        // Сообщает первая вкладка группы на связи: каждая видит одно и то же, а письмо нужно одно
        if (tabs.FirstOrDefault(t => t.Started && t.World is not null) is { } first && Same(first.Nick, nick))
            foreach (var (gone, _) in missing)
                if (groups.TakeNotice(gone, h.Now, wait))
                    h.Alarm("group-missing-" + gone, $"Группа {group}: {gone} не вернулся за {waitMinutes} мин", seconds: 1);

        if (!h.Capabilities.Has(Capability.Party))
            return;
        // Свободный раздел лута шлём один раз, пока персонаж вне пати: вошёл в пати — в следующий раз снова
        if (me.Party.InParty)
            _memory.LootSent = false;

        PartyKeeper.Settle(me, tabs, groups);
        var decision = PartyKeeper.Decide(me, group, tabs, groups, _memory, h.Now, h.Pending, h.Capabilities.Has(Capability.PartyLeader));
        var line = decision.Status;
        if (missing.Count > 0)
            line += "; нет на связи: " + string.Join(", ", missing.Select(m => $"{m.Nick} ({(int)m.Gone.TotalMinutes} из {waitMinutes} мин)"));
        groups.SetStatus(nick, new GroupStatus(group, line, decision.Warning, missing.Select(m => m.Nick).ToList()));
        if (decision.Warning is { } warning)
            h.Say("party-warning", $"Группа {group}: {warning}", LogLevel.Warning, seconds: 120);
        h.Say("party-status", $"Группа {group}: {line}", LogLevel.Debug, seconds: 30);

        if (decision.Action is not { } action || !h.Send(action))
            return;

        h.Info($"Группа {group}: {decision.Log}");
        Doing = decision.Status;
        PartyKeeper.Sent(decision, nick, groups, _memory, h.Now);
    }

    // Приказ окна «выйти из пати» (убрали из группы или распустили): уже вне пати или сервер не умеет — приказ снимаем, иначе шлём
    private void LeaveByOrder(IKeeperHost h, string nick)
    {
        if (!h.World.Party.InParty || !h.Capabilities.Has(Capability.Party))
        {
            groups.ClearLeaveOrder(nick);
            return;
        }

        if (!h.Send(new PartyLeaveAction()))
            return;
        groups.ClearLeaveOrder(nick);
        Doing = "выхожу из пати: убран из группы";
        h.Info("Убран из группы — выхожу из пати");
    }

    /// <summary>Сторож уходит (стоп, смена хозяина): на странице не должно висеть его последнее решение.</summary>
    public void Reset()
    {
        Doing = null;
        if (_nick is { } nick)
            groups.SetStatus(nick, null);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
