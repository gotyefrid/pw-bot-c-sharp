using System;
using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.Profiles;

/// <summary>Возможность бота на сервере: то, что есть не у всех клиентов.</summary>
public enum Capability
{
    /// <summary>Идти в точку: менеджер работ персонажа и три его функции.</summary>
    Move,

    /// <summary>Лететь в точку вместе с её высотой.</summary>
    FlyTo,

    /// <summary>Прервать каст или копание, как Esc.</summary>
    Cancel,

    /// <summary>Отозвать пета в клетку.</summary>
    RecallPet,

    /// <summary>
    /// Открыть банк из сумки где угодно (кнопка «Банк» в окне сумки), переложить туда (в пустую ячейку и на стопку) и закрыть
    /// «отменой»: есть только на клиентах Comeback.
    /// </summary>
    RemoteBank,

    /// <summary>Встать после смерти в ближнем городе — первая кнопка окна смерти.</summary>
    ReviveInTown,

    /// <summary>Чинить надетое у NPC: прочность вещей, разговор с NPC и «Починить всё».</summary>
    Repair,

    /// <summary>
    /// Чинить из сумки, без NPC: «Починить всё» где угодно. Сервер это разрешает там, где у сумки есть кнопка «Лавка» (Comeback), —
    /// по ней и узнаём. Лавку открываем этой кнопкой: без неё сервер не чинит («Служба недоступна», проверено на 1.4.6).
    /// </summary>
    RemoteRepair,

    /// <summary>
    /// Продать из сумки, без NPC: лавка кнопкой сумки и пакет продажи. Включается в профиле (<see cref="ShopOffsets.SellFromBag"/>),
    /// когда проверено в игре; нет — продаём у торговца рядом.
    /// </summary>
    RemoteSell,

    /// <summary>
    /// Купить из сумки, без NPC: лавка кнопкой сумки и пакет покупки. Включается в профиле (<see cref="ShopOffsets.BuyFromBag"/>),
    /// когда проверено в игре; нет — покупаем у торговца.
    /// </summary>
    RemoteBuy,

    /// <summary>Медитация: сесть и встать (команды) и признак «сидит» — без него не узнать, сел ли.</summary>
    Meditate,

    /// <summary>
    /// Собирать пати: пригласить, принять, выйти, раздел лута (команды), прочитать пати и приглашения (список уведомлений клиента).
    /// </summary>
    Party,

    /// <summary>Передать лидерство в пати игроку (команда); «Собирать пати» (<see cref="Party"/>) от неё не зависит.</summary>
    PartyLeader,

    /// <summary>
    /// Учить скиллы где угодно, без учителя рядом (<see cref="PacketFormats.LearnAnywhere"/>); нет — бот ходит к учителю
    /// (<see cref="LearnAtTeacher"/>).
    /// </summary>
    LearnAnywhere,

    /// <summary>Учить скиллы у учителя: кто чему учит (<see cref="TeacherOffsets"/>), разговор с NPC и команда «выучить».</summary>
    LearnAtTeacher,

    /// <summary>Принять воскрешение от другого игрока (кнопка «Принять» окна смерти): команда и число «вас воскрешают».</summary>
    ReviveAccept,
}

/// <summary>
/// Что бот может делать на этом сервере — одно место для всех вопросов «умеет ли». Недоступное — с причиной для лога и
/// окна. До подключения — по профилю (<see cref="FromProfile"/>), после — по тому, что реально найдено в клиенте
/// (<see cref="Calls.GameCaller.Capabilities"/>).
/// </summary>
public sealed class Capabilities
{
    private readonly IReadOnlyDictionary<Capability, string> _missing;

    private Capabilities(IReadOnlyDictionary<Capability, string> missing) => _missing = missing;

    /// <summary>Всё доступно (тесты, подставные действия).</summary>
    public static Capabilities All { get; } = new(new Dictionary<Capability, string>());

    public bool Has(Capability capability) => !_missing.ContainsKey(capability);

    /// <summary>Почему недоступно; null — доступно.</summary>
    public string? WhyNot(Capability capability) => _missing.TryGetValue(capability, out var why) ? why : null;

    /// <summary>Копия без одной возможности.</summary>
    public Capabilities Without(Capability capability, string why)
        => new(new Dictionary<Capability, string>(_missing.ToDictionary(m => m.Key, m => m.Value)) { [capability] = why });

    /// <summary>Что заявлено в профиле (функция с адресом) — пока клиент не подключён.</summary>
    public static Capabilities FromProfile(ProfileData profile)
        => From(profile, name => profile.Functions.TryGetValue(name, out var f) && f.Rva != 0 ? null : $"в профиле нет функции {name}");

    /// <param name="whyNoFunction">Почему функцию нельзя вызывать; null — можно.</param>
    internal static Capabilities From(ProfileData profile, Func<string, string?> whyNoFunction)
    {
        string? First(params string[] names) => names.Select(whyNoFunction).FirstOrDefault(why => why is not null);

        var move = profile.Host.WorkMan == 0
            ? "в профиле нет менеджера работ персонажа"
            : First(GameFunctions.WorkCreate, GameFunctions.WorkMoveSetDestination, GameFunctions.WorkStart);
        var missing = new Dictionary<Capability, string>();
        void Set(Capability capability, string? why)
        {
            if (why is not null)
                missing[capability] = why;
        }

        Set(Capability.Move, move);
        Set(Capability.FlyTo, move ?? (profile.MoveTypes.Fly == 0 ? "полёт в точку с высотой не найден для этого сервера" : null));
        Set(Capability.Cancel, First(GameFunctions.CancelAction));
        Set(Capability.RecallPet, First(GameFunctions.RecallPet));
        Set(Capability.RemoteBank, First(GameFunctions.OpenRemotePanel, GameFunctions.BankExchange, GameFunctions.BankPutCount, GameFunctions.CancelAction)
                                   ?? (profile.Host.Bank == 0 ? "в профиле нет банка" : null));
        Set(Capability.ReviveInTown, First(GameFunctions.ReviveInTown));
        var durability = profile.Host.Equipment == 0 || profile.Inventory.ItemMaxDurability == 0 ? "в профиле нет прочности надетых вещей" : null;
        Set(Capability.Repair, durability ?? First(GameFunctions.NpcHello, GameFunctions.RepairItem, GameFunctions.NpcDialogClose));
        Set(Capability.RemoteRepair, durability ?? First(GameFunctions.OpenRemotePanel, GameFunctions.RepairItem));
        Set(Capability.RemoteSell, profile.Shop.SellFromBag == 0 ? "продажа из сумки не проверена для этого сервера"
            : profile.Packets.SellEntrySize == 0 ? "устройство пакета продажи не найдено" : First(GameFunctions.OpenRemotePanel, GameFunctions.SendPacket));
        Set(Capability.RemoteBuy, profile.Shop.BuyFromBag == 0 ? "покупка из сумки не проверена для этого сервера"
            : profile.Packets.BuyService == 0 ? "услуга покупки не найдена" : First(GameFunctions.OpenRemotePanel, GameFunctions.SendPacket));
        Set(Capability.Meditate, profile.Packets.SitDownCommand == 0 || profile.Packets.StandUpCommand == 0
            ? "медитация не найдена для этого сервера"
            : profile.Host.Sitting == 0 ? "признак «сидит» не найден для этого сервера" : First(GameFunctions.SendPacket));
        var p = profile.Packets;
        Set(Capability.Party, p.TeamInviteCommand == 0 ? "команда «пригласить» не найдена для этого сервера"
            : p.TeamAcceptCommand == 0 ? "команда «принять приглашение» не найдена для этого сервера"
            : p.TeamLeaveCommand == 0 ? "команда «выйти из пати» не найдена для этого сервера"
            : p.TeamLootCommand == 0 ? "команда «раздел лута» не найдена для этого сервера"
            : profile.Party.Team == 0 ? "пати не читается на этом сервере"
            : profile.Party.InvitesFind is null || profile.Party.InviteEntrySize == 0 ? "приглашения в пати не читаются на этом сервере"
            : First(GameFunctions.SendPacket));
        Set(Capability.PartyLeader, p.TeamLeaderCommand == 0 ? "команда «передать лидерство» не найдена для этого сервера" : First(GameFunctions.SendPacket));
        Set(Capability.LearnAnywhere, p.LearnAnywhere == 0 ? "на этом сервере скиллы учат только у учителя"
            : p.LearnSkillService == 0 ? "услуга «выучить скилл» не найдена" : First(GameFunctions.SendPacket));
        Set(Capability.LearnAtTeacher, profile.Teacher.NpcService == 0 ? "кто учит скиллам, на этом сервере не найдено"
            : p.LearnSkillService == 0 ? "услуга «выучить скилл» не найдена"
            : First(GameFunctions.NpcHello, GameFunctions.NpcDialogClose, GameFunctions.SendPacket));
        Set(Capability.ReviveAccept, p.ReviveAcceptCommand == 0 ? "команда «принять воскрешение» не найдена для этого сервера"
            : profile.Host.ReviveOffer == 0 ? "признак «вас воскрешают» не найден для этого сервера" : First(GameFunctions.SendPacket));
        return new Capabilities(missing);
    }
}
