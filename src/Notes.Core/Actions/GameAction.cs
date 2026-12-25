using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Calls;
using Notes.Core.World;

namespace Notes.Core.Actions;

public enum VerdictKind
{
    Pending,
    Confirmed,
    Rejected,
    /// <summary>Действие больше не нужно (цель умерла раньше) — не ошибка.</summary>
    Cancelled,
}

public readonly record struct Verdict(VerdictKind Kind, string Details = "")
{
    public static readonly Verdict Pending = new(VerdictKind.Pending);
    public static Verdict Confirmed(string details = "") => new(VerdictKind.Confirmed, details);
    public static Verdict Rejected(string details) => new(VerdictKind.Rejected, details);
    public static Verdict Cancelled(string details) => new(VerdictKind.Cancelled, details);
}

/// <summary>Что действие занимает у персонажа, пока ждёт подтверждения.</summary>
public enum ActionResource
{
    /// <summary>Ничего: банка, корм, приказ пету, выбор цели — идут параллельно с чем угодно.</summary>
    None,
    /// <summary>
    /// Тело: бег, скилл, атака, подбор с подходом — у клиента это «работы» персонажа, новая заменяет прежнюю. Два таких разом
    /// перебивают друг друга (так 2026-10-02 упал клиент 1.4.6), поэтому одновременно — только одно.
    /// </summary>
    Body,
}

/// <summary>
/// Слот действия: в игре одновременно ждёт подтверждения только одно действие слота (<see cref="ActionKey"/>) — одна смена
/// цели, одно действие с петом, один скилл с этим ID. Слот объявляет сам класс действия.
/// </summary>
public enum ActionSlot
{
    /// <summary>Выбрать или снять цель.</summary>
    Target,
    /// <summary>Обычная атака.</summary>
    Attack,
    /// <summary>Скилл; в ключе — его ID.</summary>
    Skill,
    /// <summary>Банка или корм; в ключе — ячейка сумки.</summary>
    Item,
    /// <summary>Подбор с земли; в ключе — ID предмета.</summary>
    Pickup,
    /// <summary>Сбор ресурса; в ключе — ID ресурса.</summary>
    Gather,
    /// <summary>Бег или полёт в точку.</summary>
    Movement,
    /// <summary>Взлёт или посадка.</summary>
    Flight,
    /// <summary>Призвать, отозвать или воскресить пета.</summary>
    Pet,
    /// <summary>Приказ пету.</summary>
    PetOrder,
    /// <summary>Скилл пета; в ключе — его ID.</summary>
    PetSkill,
    /// <summary>Прервать каст или копание.</summary>
    Cancel,
    /// <summary>Открыть панель банка.</summary>
    Bank,
    /// <summary>Нажатие клавиши (кликер); в ключе — номер нажатия: каждое своё, когда жать снова, решает кликер.</summary>
    Key,
    /// <summary>Прыжок.</summary>
    Jump,
    /// <summary>Перенос по дороге: «Городской портал».</summary>
    Portal,
    /// <summary>Сообщение в чат игры.</summary>
    Chat,
    /// <summary>Команда пати (пригласить, принять, выйти, раздел лута): одна в полёте.</summary>
    Party,
}

/// <summary>«То же самое действие»: слот и, где нужно, что в нём (ID скилла, ячейка, предмет); у остальных 0.</summary>
public readonly record struct ActionKey(ActionSlot Slot, uint Id = 0)
{
    public override string ToString() => Id == 0 ? Slot.ToString() : $"{Slot} {Id}";
}

/// <summary>Насколько действие важно, когда тело занято: более важное прерывает менее важное (решает <see cref="ActionRunner"/>).</summary>
public enum ActionPriority
{
    /// <summary>Фон: копание ресурсов — уступает всему.</summary>
    Background,
    /// <summary>Обычное: бой, бег, лут.</summary>
    Normal,
    /// <summary>Срочное: лечение и воскрешение пета — прерывает всё, даже чужой каст (как Esc).</summary>
    Urgent,
}

/// <summary>
/// Группа команд под одним ограничителем частоты игры и промежуток с запасом. Клиент держит для команды серверу счётчик мс с
/// прошлой отправки и порог; счётчик меньше порога — команда молча не уходит. Таблица — в объекте связи +0x104 (хэш по номеру
/// команды, 193 корзины; узел {следующий, номер, указатель на {прошло мс, порог мс}}).
/// </summary>
public sealed record GameRate(string Name, TimeSpan Gap)
{
    /// <summary>
    /// Приказы пету (c2s 0x67: атаковать, скилл, следовать): порог 400 мс (1.4.6, прочитано в ограничителе); берём 450 — запас на
    /// то, что снимки и отправка идут не ровно.
    /// </summary>
    public static GameRate PetOrder { get; } = new("приказ пету", TimeSpan.FromMilliseconds(450));
}

/// <summary>
/// Действие бота: как отправить (<see cref="Send"/>) и как по снимкам понять, что оно сработало (<see cref="Check"/>).
/// Пока не подтверждено (или не вышел срок), такое же действие (<see cref="Key"/>) повторно не отправляется.
/// Подтверждение — по условию над снимком; если проверять нечего (например, нажатие клавиши), <see cref="Check"/> сразу
/// отвечает <see cref="Verdict.Confirmed"/> — исполнитель закроет действие на ближайшем снимке (≤ 250 мс).
/// </summary>
public abstract class GameAction
{
    /// <summary>Для лога: «скилл 299 → Сидящий волк».</summary>
    public abstract string Name { get; }

    /// <summary>Слот: в игре одновременно ждёт только одно действие слота с тем же <see cref="SlotId"/>.</summary>
    public abstract ActionSlot Slot { get; }

    /// <summary>Что именно в слоте: ID скилла, ячейка, предмет на земле; у остальных 0.</summary>
    public virtual uint SlotId => 0;

    /// <summary>Одинаковый ключ — «то же самое действие».</summary>
    public ActionKey Key => new(Slot, SlotId);

    /// <summary>Кто отправил — ему придёт итог. Ставит исполнитель при отправке.</summary>
    public IActionOwner? Owner { get; internal set; }

    /// <summary>
    /// В игре уже идёт то же самое: в слоте ждёт <paramref name="pending"/> (пусть и чужое), и повторная отправка навредила
    /// бы — кнопка «Полёт» переключает, второе нажатие посреди взлёта его отменит. Тогда новое не вытесняет ждущее и не
    /// отправляется: «уже ждёт».
    /// </summary>
    public virtual bool SameInGame(GameAction pending) => false;

    /// <summary>Что занимает, пока ждёт подтверждения: тело — одновременно только одно такое действие.</summary>
    public virtual ActionResource Resource => ActionResource.None;

    /// <summary>Удачный итог — в подробный лог: действие шлётся часто (обычная атака — раз в секунду), строка на каждое забила бы лог.</summary>
    public virtual bool Quiet => false;

    /// <summary>
    /// В падении игра это действие сбивает (каст пета: перс зависает, а команда пропадает) — исполнитель ответит «занято», пока перс не
    /// на земле. В полёте — можно.
    /// </summary>
    public virtual bool NeedsFooting => false;

    /// <summary>Важность за тело. По умолчанию обычное; задаётся при создании (<c>{ Priority = ActionPriority.Urgent }</c>).</summary>
    public virtual ActionPriority Priority { get; init; } = ActionPriority.Normal;

    /// <summary>Какой скилл кастует это действие (0 — не скилл): пока кастуется он же, действие не сбивает само себя.</summary>
    public virtual int CastsSkill => 0;

    /// <summary>
    /// Сколько раз отправить: команда иногда теряется в игре. Повторы шлёт исполнитель на снимках, не чаще
    /// <see cref="PressInterval"/>; подтверждение проверяется только после последнего, срок — от него же.
    /// </summary>
    public virtual int Presses => 1;

    /// <summary>Пауза между повторами (<see cref="Presses"/>); на деле — до ближайшего снимка после неё.</summary>
    public virtual TimeSpan PressInterval => TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Ограничитель частоты игры (<see cref="GameRate"/>): у команды серверу свой наименьший промежуток, чаще клиент её молча
    /// выбрасывает. null — не ограничено. Исполнитель не шлёт действие группы, пока с прошлого её нажатия (любого действия этой
    /// группы) не прошло <see cref="GameRate.Gap"/>.
    /// </summary>
    public virtual GameRate? Rate => null;

    /// <summary>Сколько ждать подтверждения.</summary>
    public abstract TimeSpan Timeout { get; }

    /// <summary>Чем считать истечение срока: обычно «не дождались», у банок и корма — «отказ» (стопка не изменилась).</summary>
    public virtual ActionStatus TimeoutStatus => ActionStatus.Timeout;

    /// <summary>Можно ли отправлять при таком снимке; null — можно, иначе причина.</summary>
    public virtual string? Precondition(WorldState now) => null;

    /// <summary>Отправить в игру: <paramref name="control"/> — чем (пока вызовы функций игры).</summary>
    public abstract CallResult Send(GameControl control, WorldState now);

    /// <summary>Сравнивает снимок в момент отправки и текущий.</summary>
    public abstract Verdict Check(WorldState start, WorldState now);

    /// <summary>
    /// Исполнитель больше не ждёт действия без итога из игры: вытеснено важнее или срок вышел (<paramref name="stop"/> —
    /// false), его забыл сам хозяин или бот остановлен (true). Зовётся под замком исполнителя и до отправки вытеснившего. По умолчанию — ничего: игра
    /// сама заменит работу следующей.
    /// </summary>
    public virtual void Dropped(GameControl control, bool stop)
    {
    }

    public override string ToString() => Name;
}

public sealed class SelectTargetAction(NpcInfo npc) : GameAction
{
    public NpcInfo Npc { get; } = npc;
    public override string Name => $"выбрать цель {Npc.Name} 0x{Npc.Wid:X8}";
    public override ActionSlot Slot => ActionSlot.Target;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.SelectTarget(Npc.Wid);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Host.TargetWid == Npc.Wid ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Взять в цель члена пати или самого персонажа по WID — тот же вызов, что для моба (<see cref="SelectTargetAction"/>).
/// Подтверждение — он в цели.
/// </summary>
public sealed class SelectPlayerAction(uint wid, string name) : GameAction
{
    public override string Name => $"выбрать цель {name} 0x{wid:X8}";
    public override ActionSlot Slot => ActionSlot.Target;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.SelectTarget(wid);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Host.TargetWid == wid ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// «Ассист» члена пати: взять в цель то, что в цели у него. Цель ставит ответ сервера; подтверждение — цель сменилась (у него
/// может быть та же цель, что у нас, или никакой — тогда ждём до конца срока).
/// </summary>
public sealed class TeamAssistAction(uint wid, string name) : GameAction
{
    public override string Name => $"ассист {name}";
    public override ActionSlot Slot => ActionSlot.Target;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.TeamAssist(wid);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Host.TargetWid != start.Host.TargetWid ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>Медитация: сесть (<paramref name="sit"/>) или встать. Подтверждение — признак «сидит» в снимке; не найден — ушёл пакет, значит, сделано.</summary>
public sealed class MeditateAction(bool sit) : GameAction
{
    public bool Sit { get; } = sit;
    public override string Name => Sit ? "медитация: сесть" : "медитация: встать";
    public override ActionSlot Slot => ActionSlot.Movement;
    public override ActionResource Resource => ActionResource.Body;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.Meditate(Sit);
    public override Verdict Check(WorldState start, WorldState now)
        => now.Host.Sitting is not { } sitting || sitting == Sit ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// «Следовать» за игроком (пункт меню члена пати): ведёт сам клиент — как бег, занимает тело. Итог в снимке не виден (идём, только
/// когда он двигается), поэтому не ждём: ушло сообщение — сделано.
/// </summary>
public sealed class FollowAction(uint wid, string name) : GameAction
{
    public override string Name => $"следовать за {name}";
    public override ActionSlot Slot => ActionSlot.Movement;
    public override ActionResource Resource => ActionResource.Body;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.Follow(wid);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Прыжок, как «Пробелом»: в воздухе — второй (двойной). Тело не занимает — прыгать можно на бегу. Итог — счётчик прыжков
/// (<see cref="HostState.Jumps"/>) вырос; поля нет для сервера — ушло сообщение, и ладно.
/// </summary>
public sealed class JumpAction : GameAction
{
    public override string Name => "прыжок";
    public override ActionSlot Slot => ActionSlot.Jump;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(1);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.Jump();

    public override Verdict Check(WorldState start, WorldState now)
        => start.Host.Jumps is not { } before || now.Host.Jumps > before ? Verdict.Confirmed() : Verdict.Pending;
}

public sealed class UnselectAction : GameAction
{
    public override string Name => "снять цель";
    public override ActionSlot Slot => ActionSlot.Target;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.Unselect();
    public override Verdict Check(WorldState start, WorldState now) => now.Host.TargetWid == 0 ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Открыть банк из сумки. Окно открывает ответ сервера, в снимке мира его нет — итог не ждём: ушла команда — сделано.
/// </summary>
public sealed class OpenBankAction : GameAction
{
    public override string Name => "открыть банк";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.OpenBank();
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>Открыть лавку (торговля и ремонт) из сумки. Окно открывает ответ сервера, в снимке мира его нет — итог не ждём.</summary>
public sealed class OpenShopAction : GameAction
{
    public override string Name => "открыть лавку";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.OpenShop();
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Продать в открытой лавке одним пакетом: по строке на ячейку сумки — сколько штук. Подтверждение — в каждой ячейке стало
/// на столько меньше (или она опустела); лавка закрыта — сервер откажет, и действие кончится по времени. <paramref name="keep"/> —
/// почему вещь продавать нельзя (ценная, снята ботом; <see cref="GearCompare.Keep"/>): такую не шлём вовсе.
/// </summary>
public sealed class NpcSellAction(IReadOnlyList<(InventoryItem Item, int Count)> items, Func<InventoryItem, string?> keep) : GameAction
{
    public IReadOnlyList<(InventoryItem Item, int Count)> Items { get; } = items;
    public override string Name => "продать " + string.Join(", ", Items.Select(i => $"{i.Count} из {i.Item.Tid}×{i.Item.Count}"));
    public override ActionSlot Slot => ActionSlot.Bank;
    public override uint SlotId => (uint)(Items.Count == 0 ? 0 : Items[0].Item.Slot) + 3001;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);

    public override string? Precondition(WorldState now)
    {
        foreach (var (item, _) in Items)
        {
            // В ячейке сейчас (свойства и создатель — свежие), иначе — как передали
            var inBag = now.Inventory.FirstOrDefault(i => i.Slot == item.Slot && i.Tid == item.Tid) ?? item;
            if (keep(inBag) is { } why)
                return $"не продаю «{item.Name ?? item.Tid.ToString()}»: {why}";
        }
        return Items.All(s => now.Inventory.Any(i => i.Slot == s.Item.Slot && i.Tid == s.Item.Tid && i.Count >= s.Count)) ? null : "в ячейке сумки нет столько";
    }

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcSell(Items);

    public override Verdict Check(WorldState start, WorldState now)
        => Items.Any(s => now.Inventory.Any(i => i.Slot == s.Item.Slot && i.Tid == s.Item.Tid && i.Count > s.Item.Count - s.Count))
            ? Verdict.Pending
            : Verdict.Confirmed();
}

/// <summary>
/// Купить у NPC, с которым начат разговор (после «привет»), одним пакетом. Подтверждение — этих вещей в сумке стало на столько
/// больше и деньги уменьшились (если деньги в снимке есть); денег или места не хватило — сервер откажет, и действие кончится по
/// времени.
/// </summary>
public sealed class NpcBuyAction(IReadOnlyList<(uint Tid, int Index, int Count)> goods, string? what = null) : GameAction
{
    public IReadOnlyList<(uint Tid, int Index, int Count)> Goods { get; } = goods;
    public override string Name => "купить " + (what ?? string.Join(", ", Goods.Select(g => $"{g.Count}×{g.Tid}")));
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);
    public override ActionStatus TimeoutStatus => ActionStatus.Rejected;

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcBuy(Goods);

    public override Verdict Check(WorldState start, WorldState now)
    {
        foreach (var tid in Goods.Select(g => g.Tid).Distinct())
        {
            var want = Goods.Where(g => g.Tid == tid).Sum(g => g.Count);
            if (Have(now, tid) < Have(start, tid) + want)
                return Verdict.Pending;
        }
        if (start.Host.Money is { } before && now.Host.Money is { } after)
            return after < before ? Verdict.Confirmed($"деньги {before} → {after}") : Verdict.Pending;
        return Verdict.Confirmed("в сумке");
    }

    private static int Have(WorldState w, uint tid) => w.Inventory.Where(i => i.Tid == tid).Sum(i => i.Count);
}

/// <summary>Починить всё в открытой лавке. Прочность в снимок мира не входит — итог не ждём: ушла команда — сделано.</summary>
public sealed class RepairAllAction : GameAction
{
    public override string Name => "починить всё";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.RepairAll();
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>Закрыть окно разговора с NPC, как кнопкой «Назад». Окна в снимке мира нет — итог не ждём.</summary>
public sealed class NpcDialogCloseAction : GameAction
{
    public override string Name => "закрыть окно NPC";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcDialogClose();
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Ответить вариантом <paramref name="index"/> (с 0) окна разговора с NPC, как щелчком по строке. Подтверждение — окно
/// закрылось или в нём уже другое (следующая реплика, новое задание-сообщение); окна или варианта нет — не отправляется.
/// </summary>
public sealed class NpcDialogChooseAction(int index, string? option = null) : GameAction
{
    public int Index { get; } = index;
    public override string Name => option is null ? $"ответ {Index + 1}" : $"ответ {Index + 1} «{option}»";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);

    public override string? Precondition(WorldState now)
        => now.NpcDialogOpen != true ? "окно NPC закрыто"
            : Index < 0 || now.NpcTalk is { } talk && Index >= talk.Options.Count ? $"в окне нет варианта {Index + 1}"
            : null;

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcDialogChoose(Index);

    public override Verdict Check(WorldState start, WorldState now)
    {
        if (now.NpcDialogOpen == false)
            return Verdict.Confirmed("окно закрылось");
        if (start.NpcTalk is { } before && now.NpcTalk is { } after
            && (before.Text != after.Text || !before.Options.SequenceEqual(after.Options)))
            return Verdict.Confirmed("в окне новое: " + (after.Text.Length > 80 ? after.Text.Substring(0, 80) + "…" : after.Text));
        return Verdict.Pending;
    }
}

/// <summary>Написать игроку в личку. Дошло ли, видно только у получателя — итог не ждём.</summary>
public sealed class WhisperAction(string nick, string text) : GameAction
{
    public string Nick { get; } = nick;
    public string Text { get; } = text;
    public override string Name => $"личка {Nick}: {Text}";
    public override ActionSlot Slot => ActionSlot.Chat;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PrivateChat(Nick, Text);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>Закрыть лавку, как крестиком. Окна в снимке мира нет — итог не ждём.</summary>
public sealed class ShopDialogCloseAction : GameAction
{
    public override string Name => "закрыть лавку";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.ShopDialogClose();
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Встать в ближайшем городе после смерти (кнопка «Ближний город» окна смерти). Подтверждение — персонаж снова жив (HP больше 0).
/// </summary>
public sealed class ReviveInTownAction : GameAction
{
    public override string Name => "встать в городе";
    public override ActionSlot Slot => ActionSlot.Movement;
    public override ActionResource Resource => ActionResource.Body;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(10);
    public override string? Precondition(WorldState now) => now.Host.IsDead ? null : "персонаж жив";
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.ReviveInTown();
    public override Verdict Check(WorldState start, WorldState now) => now.Host.IsDead ? Verdict.Pending : Verdict.Confirmed();
}

/// <summary>
/// Принять воскрешение от другого игрока (кнопка «Принять» окна смерти). Подтверждение — персонаж снова жив; не встал за срок —
/// бот решит, повторить или встать в городе.
/// </summary>
public sealed class ReviveAcceptAction : GameAction
{
    public override string Name => "принять воскрешение";
    public override ActionSlot Slot => ActionSlot.Movement;
    public override ActionResource Resource => ActionResource.Body;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);
    public override string? Precondition(WorldState now)
        => !now.Host.IsDead ? "персонаж жив" : now.Host.ReviveOffered == false ? "никто не воскрешает" : null;
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.ReviveAccept();
    public override Verdict Check(WorldState start, WorldState now) => now.Host.IsDead ? Verdict.Pending : Verdict.Confirmed();
}

/// <summary>Начать разговор с NPC в цели: окно открывает ответ сервера, итог не ждём.</summary>
public sealed class NpcHelloAction(uint wid) : GameAction
{
    public override string Name => "разговор с NPC";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcHello(wid);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>Подойти к NPC и заговорить (второй клик по нему): ведёт игра, окно NPC откроется само; итог не ждём.</summary>
public sealed class TalkToAction(uint wid) : GameAction
{
    public override string Name => "подойти и заговорить";
    public override ActionSlot Slot => ActionSlot.Movement;
    public override ActionResource Resource => ActionResource.Body;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.TalkTo(wid);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>Открыть банк у банкира, стоя рядом с ним (разговор не нужен): окно открывает ответ сервера, итог не ждём.</summary>
public sealed class NpcOpenBankAction : GameAction
{
    public override string Name => "банк у банкира";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcOpenBank();
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Сдать задание NPC, с которым уже начат разговор; <c>choice</c> — номер награды на выбор с 0 (как варианты в окне сдачи; у задания
/// без выбора — 0). Подтверждение — задания нет в списке принятых (смотрит вызывающий).
/// </summary>
public sealed class NpcReturnTaskAction(int taskId, int choice = 0) : GameAction
{
    public override string Name => choice == 0 ? $"сдать задание {taskId}" : $"сдать задание {taskId}, награда {choice + 1}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcReturnTask(taskId, choice);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>Взять задание у NPC, с которым уже начат разговор. Подтверждение — задание появилось в списке принятых (смотрит вызывающий).</summary>
public sealed class NpcAcceptTaskAction(int taskId) : GameAction
{
    public override string Name => $"взять задание {taskId}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcAcceptTask(taskId);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Изготовить у NPC, с которым уже начат разговор: рецепт <c>recipe</c> <c>count</c> раз, результат — <c>made</c>. Подтверждение — их
/// в сумке стало на <c>count</c> больше; сервер сделал меньше (сумка полна) или ничего — «не вышло» по таймауту, вызывающий пересчитает
/// от сумки.
/// </summary>
public sealed class NpcMakeItemAction(int recipe, int count, uint made, string? what = null) : GameAction
{
    public override string Name => what ?? $"изготовить рецепт {recipe} ×{count}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(4);
    public override ActionStatus TimeoutStatus => ActionStatus.Rejected;
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcMakeItem(recipe, count);

    public override Verdict Check(WorldState start, WorldState now)
        => Have(now) >= Have(start) + count ? Verdict.Confirmed($"сделано {count}") : Verdict.Pending;

    private int Have(WorldState w) => w.Inventory.Where(i => i.Tid == made).Sum(i => i.Count);
}

/// <summary>Выучить скилл у NPC, с которым уже начат разговор. Подтверждение — скилл появился у перса (смотрит вызывающий).</summary>
public sealed class NpcLearnSkillAction(int skillId) : GameAction
{
    public override string Name => $"выучить скилл {skillId}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override string? Precondition(WorldState now) => now.WhyNotLearn(skillId);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcLearnSkill(skillId);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Открыть окно «Умения», как клавишей: клиент начинает разговор сервера с «учителем умений», без него скилл не учится («Служба
/// недоступна»). Открытое окно та же функция игры прячет — поэтому уже открытое не трогаем. Подтверждение — окно показано.
/// </summary>
public sealed class OpenSkillDialogAction : GameAction
{
    public override string Name => "открыть окно умений";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override ActionStatus TimeoutStatus => ActionStatus.Rejected;

    public override string? Precondition(WorldState now) => now.SkillDialogOpen switch
    {
        null => "окно умений на этом сервере не найдено",
        true => "окно умений уже открыто",
        false => null,
    };

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.OpenSkillDialog();
    public override Verdict Check(WorldState start, WorldState now) => now.SkillDialogOpen == true ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Закрыть окно «Умения» (как «Отмена»): та же функция игры, что открывает, открытое окно прячет. Пока окно открыто, сервер ведёт
/// разговор с «учителем умений» — сдать или взять задание у NPC не выходит. Подтверждение — окно скрыто.
/// </summary>
public sealed class CloseSkillDialogAction : GameAction
{
    public override string Name => "закрыть окно умений";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override ActionStatus TimeoutStatus => ActionStatus.Rejected;

    public override string? Precondition(WorldState now) => now.SkillDialogOpen switch
    {
        null => "окно умений на этом сервере не найдено",
        false => "окно умений уже закрыто",
        true => null,
    };

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.OpenSkillDialog();
    public override Verdict Check(WorldState start, WorldState now) => now.SkillDialogOpen == false ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Выучить скилл персонажу (тот же пакет, что у учителя, — услуга «выучить скилл»). Где сервер учит без учителя
/// (<see cref="Profiles.Capability.LearnAnywhere"/>), — из открытого окна «Умения» (<see cref="OpenSkillDialogAction"/>) и без
/// разговора с NPC, иначе «Служба недоступна»; на остальных — только в разговоре с учителем этого скилла (<see cref="WorldState.WhyNotLearn"/>).
/// Подтверждение — скилл (активный или пассивный) появился у перса или вырос его уровень; нет за 2 с — отказ (мало денег или духа, не тот уровень, бой).
/// </summary>
public sealed class LearnSkillAction(int skillId) : GameAction
{
    public override string Name => $"выучить скилл {skillId}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override ActionStatus TimeoutStatus => ActionStatus.Rejected;
    public override string? Precondition(WorldState now) => now.WhyNotLearn(skillId);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcLearnSkill(skillId);

    public override Verdict Check(WorldState start, WorldState now)
    {
        var before = start.LearnedSkill(skillId)?.Level ?? 0;
        return now.LearnedSkill(skillId) is { } skill && skill.Level > before ? Verdict.Confirmed($"уровень {before} → {skill.Level}") : Verdict.Pending;
    }
}

/// <summary>
/// Телепорт у мастера телепортации, с которым уже начат разговор: строка <c>index</c> его списка. Подтверждение — перс оказался у
/// точки (смотрит вызывающий).
/// </summary>
public sealed class NpcTeleportAction(int index, string? where = null) : GameAction
{
    public override string Name => $"телепорт{(where is null ? "" : $" в «{where}»")} (строка {index})";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcTeleport(index);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>Телепорт руной переноса в точку <c>waypoint</c>. Подтверждение — перс оказался у точки (смотрит вызывающий).</summary>
public sealed class TeleportRuneAction(InventoryItem rune, int waypoint, string? where = null) : GameAction
{
    public override string Name => $"руна переноса{(where is null ? "" : $" в «{where}»")} (точка {waypoint})";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.TeleportRune(rune, waypoint);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Перенос по дороге (<see cref="Brain.PortalJump"/>): подготовка около 10 с стоя. Тело — его до конца и важнее обычного: баф,
/// призыв и лечение пета и копание «занято», подготовку не сбивают. Хозяин бросил (напали, лечить участника, цель сменилась) или бот остановлен — подготовка
/// отменяется и в игре, иначе перенос всё равно случился бы. Подтверждение — перс оказался в другом месте.
/// </summary>
public sealed class PortalAction(string title, Func<GameControl, CallResult> send) : GameAction
{
    /// <summary>За снимок столько не пройти и не пролететь, м.</summary>
    public const float Leap = 50f;

    public override string Name => title;
    public override ActionSlot Slot => ActionSlot.Portal;
    public override ActionResource Resource => ActionResource.Body;
    public override ActionPriority Priority { get; init; } = ActionPriority.Urgent;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(20);
    public override CallResult Send(GameControl control, WorldState now) => send(control);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Host.Position.HorizontalDistanceTo(start.Host.Position) > Leap ? Verdict.Confirmed() : Verdict.Pending;

    public override void Dropped(GameControl control, bool stop)
    {
        if (stop)
            control.Calls.CancelAction();
    }
}

/// <summary>Вывести питомца из яйца у NPC, с которым уже начат разговор. Подтверждение — яйца нет в сумке (смотрит вызывающий).</summary>
public sealed class NpcHatchPetAction(int slot, uint eggTid) : GameAction
{
    public override string Name => $"вывести питомца из яйца {eggTid} (ячейка {slot})";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NpcHatchPet(slot, eggTid);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Отделить часть стопки в сумке: <c>count</c> штук из ячейки <c>from</c> уходят в ПУСТУЮ ячейку <c>to</c> (что она пуста, проверяет
/// тот, кто ставит действие). Подтверждение — в ячейке <c>to</c> лежит такой предмет.
/// </summary>
public sealed class SplitStackAction(InventoryItem item, int toSlot, int count) : GameAction
{
    public InventoryItem Item { get; } = item;
    public int ToSlot { get; } = toSlot;
    public int Count { get; } = count;
    public override string Name => $"отделить {Count} из {Item.Tid}×{Item.Count}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override uint SlotId => (uint)Item.Slot + 3001;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);

    public override string? Precondition(WorldState now)
        => now.Inventory.Any(i => i.Slot == ToSlot) ? "ячейка сумки занята"
            : now.Inventory.Any(i => i.Slot == Item.Slot && i.Tid == Item.Tid && i.Count > Count) ? null : "в ячейке нет столько";

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.BagMove(Item.Slot, ToSlot, Count);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Inventory.Any(i => i.Slot == ToSlot && i.Tid == Item.Tid) ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Доложить в стопку: <c>count</c> штук из ячейки <c>From</c> на стопку того же предмета в ячейке <c>To</c> — как мышкой бросить
/// стопку на такую же (та же команда «переложить в сумке», что и отделение части). Подтверждение — в ячейке <c>To</c> стало
/// столько, сколько ждали.
/// </summary>
public sealed class MergeStackAction(StackMerge merge) : GameAction
{
    public StackMerge Merge { get; } = merge;
    public override string Name => $"доложить {Merge.Count} шт. tid {Merge.From.Tid}: ячейка {Merge.From.Slot} → {Merge.To.Slot}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override uint SlotId => (uint)Merge.From.Slot + 4001;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);

    public override string? Precondition(WorldState now)
    {
        var from = now.Inventory.FirstOrDefault(i => i.Slot == Merge.From.Slot);
        var to = now.Inventory.FirstOrDefault(i => i.Slot == Merge.To.Slot);
        if (from is null || from.Tid != Merge.From.Tid || from.Count < Merge.Count)
            return "в ячейке нет столько";
        if (to is null || to.Tid != Merge.From.Tid)
            return "в ячейке-цели другой предмет";
        return to.MaxCount > 0 && to.Count + Merge.Count > to.MaxCount ? "в стопку столько не влезет" : null;
    }

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.BagMove(Merge.From.Slot, Merge.To.Slot, Merge.Count);

    public override Verdict Check(WorldState start, WorldState now)
    {
        var before = start.Inventory.FirstOrDefault(i => i.Slot == Merge.To.Slot)?.Count ?? 0;
        return now.Inventory.Any(i => i.Slot == Merge.To.Slot && i.Tid == Merge.From.Tid && i.Count >= before + Merge.Count)
            ? Verdict.Confirmed()
            : Verdict.Pending;
    }
}

/// <summary>
/// Положить стопку из ячейки сумки в ПУСТУЮ ячейку банка (основная вкладка). Банк должен быть открыт (<see cref="OpenBankAction"/>);
/// что ячейка банка пуста, проверяет тот, кто ставит действие (банк в снимок мира не входит): в занятую ячейку это был бы обмен.
/// Подтверждение — в ячейке сумки больше нет этого предмета.
/// </summary>
public sealed class BankPutAction(InventoryItem item, int bankSlot) : GameAction
{
    public InventoryItem Item { get; } = item;
    public int BankSlot { get; } = bankSlot;
    public override string Name => $"положить в банк {Item.Tid}×{Item.Count}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override uint SlotId => (uint)Item.Slot + 1;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);

    public override string? Precondition(WorldState now)
        => now.Inventory.Any(i => i.Slot == Item.Slot && i.Tid == Item.Tid) ? null : "в ячейке сумки нет этого предмета";

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.BankExchange(Item.Slot, BankSlot);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Inventory.Any(i => i.Slot == Item.Slot && i.Tid == Item.Tid) ? Verdict.Pending : Verdict.Confirmed();
}

/// <summary>
/// Доложить <c>count</c> штук из ячейки сумки на стопку того же предмета в ячейке банка (основная вкладка), как мышкой бросить
/// стопку на такую же. Банк должен быть открыт; что в ячейке банка тот же предмет и в стопку влезет <c>count</c>, проверяет тот,
/// кто ставит действие. Подтверждение — в ячейке сумки стало на <c>count</c> меньше (или она опустела).
/// </summary>
public sealed class BankMergeAction(InventoryItem item, int bankSlot, int count) : GameAction
{
    public InventoryItem Item { get; } = item;
    public int BankSlot { get; } = bankSlot;
    public int Count { get; } = count;
    public override string Name => $"доложить в банк {Count} из {Item.Tid}×{Item.Count}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override uint SlotId => (uint)Item.Slot + 2001;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);

    public override string? Precondition(WorldState now)
        => now.Inventory.Any(i => i.Slot == Item.Slot && i.Tid == Item.Tid && i.Count >= Count) ? null : "в ячейке сумки нет столько";

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.BankPutCount(Item.Slot, BankSlot, Count);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Inventory.Any(i => i.Slot == Item.Slot && i.Tid == Item.Tid && i.Count > Item.Count - Count)
            ? Verdict.Pending
            : Verdict.Confirmed();
}

/// <summary>
/// Взять стопку из ячейки банка (основная вкладка) в ПУСТУЮ ячейку сумки. Банк должен быть открыт (<see cref="OpenBankAction"/>).
/// Подтверждение — в ячейке сумки лежит этот предмет.
/// </summary>
public sealed class BankTakeAction(uint tid, int bankSlot, int bagSlot) : GameAction
{
    public uint Tid { get; } = tid;
    public int BankSlot { get; } = bankSlot;
    public int BagSlot { get; } = bagSlot;
    public override string Name => $"взять из банка {Tid}";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override uint SlotId => (uint)BagSlot + 1001;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);

    public override string? Precondition(WorldState now)
        => now.Inventory.Any(i => i.Slot == BagSlot) ? "ячейка сумки занята" : null;

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.BankExchange(BagSlot, BankSlot);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Inventory.Any(i => i.Slot == BagSlot && i.Tid == Tid) ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Закрыть окно банка — «отменой», как Esc (она же прервала бы каст или копание: зовущий ждёт, пока тело свободно). Окна в снимке
/// нет — итог не ждём: ушла команда — сделано.
/// </summary>
public sealed class CloseBankAction : GameAction
{
    public override string Name => "закрыть банк";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.CancelAction();
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Прервать каст или копание — как Esc (нужно срочно лечить пета). Тело не занимает: оно его освобождает.
/// Подтверждение — персонаж больше не кастует и не копает.
/// </summary>
public sealed class CancelAction(string what) : GameAction
{
    /// <summary>Что прерываем: «каст», «копание».</summary>
    public string What { get; } = what;
    public override string Name => $"прервать {What}";
    public override ActionSlot Slot => ActionSlot.Cancel;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.CancelAction();

    public override Verdict Check(WorldState start, WorldState now)
        => !now.Host.IsCasting && now.Host.Gather is not { Active: true } ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Обычная атака текущей цели — команда серверу, дальше перс бьёт сам, пока его не собьют (ход, каст). Итог не ждём: раньше
/// тело стояло до 6 с, пока моб не повернётся или не потеряет HP, — ни подойти, ни скилл. Ушла команда — сделано, тело
/// свободно на ближайшем снимке; сбили — бой повторит через секунду. Тело всё же занимает на миг: копание и каст ради
/// удара прерываются по общим правилам, а не командой в обход них.
/// </summary>
public sealed class NormalAttackAction : GameAction
{
    public override string Name => "обычная атака";
    public override ActionSlot Slot => ActionSlot.Attack;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override ActionResource Resource => ActionResource.Body;
    public override bool Quiet => true;

    public override string? Precondition(WorldState now) => now.Target is null ? "нет цели" : null;

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.NormalAttack();

    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Скилл как кнопкой на панели (кликер): по текущей цели, до дальности клиент подбежит сам. Итог не ждём: когда начнётся
/// перезарядка, зависит от времени каста каждого скилла. Ушла команда — сделано; тело занимает на миг, как обычная атака: во
/// время каста не жмётся.
/// </summary>
public sealed class SkillButtonAction(int skill, string title) : GameAction
{
    public int Skill { get; } = skill;
    public override string Name => title;
    public override ActionSlot Slot => ActionSlot.Skill;
    public override uint SlotId => (uint)Skill;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override ActionResource Resource => ActionResource.Body;
    public override bool Quiet => true;
    public override int CastsSkill => Skill;

    public override string? Precondition(WorldState now)
        => now.Skill(Skill) switch
        {
            null => $"{title}: не изучен",
            { IsReady: false } s => $"{title}: перезарядка {s.CooldownLeftMs / 1000.0:0.0} с",
            { } s when now.SkillShortage(s) is { } lack => $"{title}: {lack}",
            _ => null,
        };

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.ApplySkill(Skill, 0);

    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Нажать клавишу в окне игры (кликер). Что она делает, бот не знает, проверить нечего: ушло нажатие — сделано. Тела не
/// занимает: игра сама решит, что делать с клавишей посреди каста или бега. Каждое нажатие — своё действие: два шага
/// кликера с одной клавишей подряд — два нажатия, а не «уже ждёт».
/// </summary>
public sealed class KeyAction(KeyStroke stroke) : GameAction
{
    private static int _presses;
    private readonly uint _press = unchecked((uint)System.Threading.Interlocked.Increment(ref _presses));

    public KeyStroke Stroke { get; } = stroke;
    public override string Name => $"клавиша {Stroke}";
    public override ActionSlot Slot => ActionSlot.Key;
    public override uint SlotId => _press;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override bool Quiet => true;

    public override CallResult Send(GameControl control, WorldState now) => control.Keys.Press(Stroke);

    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>
/// Скилл. Подтверждение — началась перезарядка (у долгих скиллов — только после каста).
/// Скилл по текущей цели: цель сменилась — отказ.
/// </summary>
public sealed class SkillAction : GameAction
{
    private readonly bool _approach;
    private readonly TimeSpan? _timeout;

    /// <param name="skill">ID скилла.</param>
    /// <param name="targetWid">Цель; 0 — текущая цель перса (approach) или без цели (пакет).</param>
    /// <param name="approach">Как кнопкой: клиент сам подходит на дальность. Иначе — пакетом.</param>
    /// <param name="timeout">Сколько ждать подтверждения; по умолчанию 5 с (как кнопкой) или 8 с (пакетом).</param>
    public SkillAction(int skill, uint targetWid, bool approach, string? title = null, TimeSpan? timeout = null)
    {
        _timeout = timeout;
        Skill = skill;
        TargetWid = targetWid;
        _approach = approach;
        Title = title ?? $"скилл {skill}";
    }

    public int Skill { get; }
    public uint TargetWid { get; }
    public string Title { get; }

    public override string Name => TargetWid == 0 ? Title : $"{Title} → 0x{TargetWid:X8}";
    public override ActionSlot Slot => ActionSlot.Skill;
    public override uint SlotId => (uint)Skill;
    public override ActionResource Resource => ActionResource.Body;
    public override int CastsSkill => Skill;
    // Как кнопкой: не дождались за 5 с — бот просто нажмёт ещё раз (клиент продолжит подход), долго ждать незачем
    public override TimeSpan Timeout => _timeout ?? TimeSpan.FromSeconds(_approach ? 5 : 8);

    public override string? Precondition(WorldState now)
        => now.Skill(Skill) switch
        {
            null => $"скилл {Skill} не изучен",
            { IsReady: false } s => $"{Title}: перезарядка {s.CooldownLeftMs / 1000.0:0.0} с",
            // Игра молча откажет, а мы прождали бы подтверждения до срока, заняв тело
            { } s when now.SkillShortage(s) is { } lack => $"{Title}: {lack}",
            _ => null,
        };

    public override CallResult Send(GameControl control, WorldState now)
        => _approach ? control.Calls.ApplySkill(Skill, TargetWid) : control.Calls.CastSkill(Skill, TargetWid);

    public override Verdict Check(WorldState start, WorldState now)
    {
        if (now.Skill(Skill) is { IsReady: false })
            return Verdict.Confirmed("началась перезарядка");
        // Моб-цель умер, пока ждали (добил пет или прошлый удар) — скилл не понадобился: тело не держим до срока
        var aim = TargetWid != 0 ? TargetWid : _approach ? now.Host.TargetWid : 0;
        if (aim != 0 && now.Mobs.Any(m => m.Wid == aim && m.IsDead))
            return Verdict.Cancelled("цель умерла, скилл не понадобился");
        // По текущей цели: игрок/бот сменил цель — скилл ушёл бы не туда. Цель умерла (каст после смерти, бот уже снял её) —
        // просто не понадобился
        if (_approach && TargetWid == 0 && now.Host.TargetWid != start.Host.TargetWid)
            return now.Mobs.Any(m => m.Wid == start.Host.TargetWid && !m.IsDead)
                ? Verdict.Rejected("цель сменилась")
                : Verdict.Cancelled("цель умерла, скилл не понадобился");
        return Verdict.Pending;
    }
}

public enum ItemUse
{
    Potion,
    PetFood,
    /// <summary>Счастливый билет (коробка, мешок…): открыть — пропадает, даёт награду.</summary>
    Ticket,
}

/// <summary>Банка, корм или счастливый билет. Подтверждение — стопка в ячейке уменьшилась. Не уменьшилась за срок — отказ игры.</summary>
/// <param name="potion">Банка: от чего пьём (HP или MP) — выпитая действует какое-то время, такую же пока не пить.</param>
public sealed class UseItemAction(InventoryItem item, ItemUse use, PotionKind? potion = null) : GameAction
{
    public InventoryItem Item { get; } = item;
    public ItemUse Use { get; } = use;

    /// <summary>Банка: HP или MP; null — не банка (или неважно).</summary>
    public PotionKind? Potion { get; } = potion;

    public override string Name => $"{Use switch { ItemUse.Potion => "банка", ItemUse.PetFood => "корм", _ => "билет" }} tid {Item.Tid} (ячейка {Item.Slot}, ×{Item.Count})";
    public override ActionSlot Slot => ActionSlot.Item;
    public override uint SlotId => (uint)Item.Slot;

    // Банка уходит из стопки за 0,3–0,8 с; нет за секунду — игра не приняла (перезарядка), жать снова, не ждать.
    // Корм пету подтверждается дольше (до 1,3 с) — ему 3 с; билету — столько же
    public override TimeSpan Timeout => TimeSpan.FromSeconds(Use == ItemUse.Potion ? 1 : 3);
    public override ActionStatus TimeoutStatus => ActionStatus.Rejected;

    public override string? Precondition(WorldState now)
        => now.Inventory.Any(i => i.Slot == Item.Slot && i.Tid == Item.Tid) ? null : "предмета уже нет в сумке";

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.UseItem(Item);

    public override Verdict Check(WorldState start, WorldState now)
    {
        var before = start.Inventory.FirstOrDefault(i => i.Slot == Item.Slot && i.Tid == Item.Tid)?.Count ?? Item.Count;
        var after = now.Inventory.FirstOrDefault(i => i.Slot == Item.Slot && i.Tid == Item.Tid)?.Count ?? 0;
        return after < before ? Verdict.Confirmed($"стопка {before} → {after}") : Verdict.Pending;
    }
}

/// <summary>Надеть вещь из сумки в ячейку экипировки (оружие — 0). Подтверждение — в этой ячейке вещь с тем же tid.</summary>
public sealed class EquipItemAction(InventoryItem item, int equipSlot) : GameAction
{
    public InventoryItem Item { get; } = item;
    public int EquipSlot { get; } = equipSlot;

    public override string Name => $"надеть {Item.Name ?? $"tid {Item.Tid}"} (ячейка {Item.Slot} → {EquipSlot})";
    public override ActionSlot Slot => ActionSlot.Item;
    public override uint SlotId => (uint)Item.Slot;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);
    public override ActionStatus TimeoutStatus => ActionStatus.Rejected;

    public override string? Precondition(WorldState now)
        => now.Inventory.Any(i => i.Slot == Item.Slot && i.Tid == Item.Tid) ? null : "предмета уже нет в сумке";

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.EquipItem(Item.Slot, EquipSlot);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Equipment.Any(i => i.Slot == EquipSlot && i.Tid == Item.Tid) ? Verdict.Confirmed("надето") : Verdict.Pending;
}

/// <summary>
/// Вложить свободные очки в характеристики. Подтверждение — <see cref="Spent"/>.
/// </summary>
/// <param name="from">Персонаж, для которого считали: уровень, очки или характеристики уже другие — не отправлять; null — не сверять.</param>
/// <param name="hold">Прошлые очки могли уйти без ответа — не отправлять (<see cref="Brain.Develop.StatHold"/>).</param>
public sealed class AddStatsAction(int vitality, int energy, int strength, int agility, HostState? from = null, Brain.Develop.StatHold? hold = null)
    : GameAction
{
    public override string Name => $"характеристики: +{vitality} внсл, +{energy} интл, +{strength} сила, +{agility} ловк";
    public override ActionSlot Slot => ActionSlot.Bank;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);
    public override ActionStatus TimeoutStatus => ActionStatus.Rejected;

    private int Total => vitality + energy + strength + agility;

    public override string? Precondition(WorldState now)
        => Total <= 0 ? "нечего вкладывать"
            : hold?.Why(now) is { } wait ? wait
            : from is not null && (from.Name, from.Level, from.StatPoints, from.Stats) != (now.Host.Name, now.Host.Level, now.Host.StatPoints, now.Host.Stats)
                ? "характеристики уже другие (бот вложил сам или сменился уровень)"
            : now.Host.StatPoints is { } free && free < Total ? $"свободных очков {free}, а вложить {Total}" : null;

    public override CallResult Send(GameControl control, WorldState now)
    {
        hold?.Sent(now, Total);
        return control.Calls.AddStats(vitality, energy, strength, agility);
    }

    public override Verdict Check(WorldState start, WorldState now)
        => Spent(start.Host, now.Host, Total) == false ? Verdict.Pending
            : start.Host.StatPoints is { } before && now.Host.StatPoints is { } after ? Verdict.Confirmed($"свободных {before} → {after}") : Verdict.Confirmed();

    /// <summary>
    /// Вложено ли <paramref name="total"/> очков: свободных стало меньше, а если тем временем вырос уровень (он сам даёт очки) — выросли
    /// характеристики. null — ни очков, ни характеристик не видно.
    /// </summary>
    public static bool? Spent(HostState start, HostState now, int total)
    {
        if (start.Level == now.Level && start.StatPoints is { } before && now.StatPoints is { } after)
            return after <= before - total;
        return start.Stats is { } was && now.Stats is { } stats
            ? stats.Vitality + stats.Energy + stats.Strength + stats.Agility >= was.Vitality + was.Energy + was.Strength + was.Agility + total : null;
    }
}

/// <summary>Подобрать «как мышкой»: персонаж бежит к предмету. Подтверждение — предмет пропал с земли.</summary>
public sealed class PickupAction(GroundItem item) : GameAction
{
    public GroundItem Item { get; } = item;

    public override string Name => $"подобрать {Item.Name} ({Item.Offset})";
    public override ActionSlot Slot => ActionSlot.Pickup;
    public override uint SlotId => Item.Id;
    public override ActionResource Resource => ActionResource.Body;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(10);

    public override string? Precondition(WorldState now) => Item.Kind == GroundItemKind.Resource ? "ресурс не подбирается, а собирается" : null;

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PickupObject(Item);

    // Стоим рядом, а предмет не исчезает — игра его не отдаёт (чужой лут, не дотянуться); 10 с ждать незачем
    private const float NearDistance = 3f;
    private static readonly TimeSpan NearPatience = TimeSpan.FromSeconds(3);
    private DateTime? _nearSince;

    public override Verdict Check(WorldState start, WorldState now)
    {
        if (!now.GroundItems.Any(i => i.Id == Item.Id))
            return Verdict.Confirmed("предмет исчез с земли");

        if (now.Host.Position.HorizontalDistanceTo(Item.Position) > NearDistance)
        {
            _nearSince = null;
            return Verdict.Pending;
        }

        _nearSince ??= now.Time;
        return now.Time - _nearSince.Value >= NearPatience
            ? Verdict.Rejected($"стоим рядом {NearPatience.TotalSeconds:0} с, а игра не отдаёт")
            : Verdict.Pending;
    }
}

/// <summary>Шаг копания: <see cref="GatherAction.Phase"/>.</summary>
public enum GatherPhase
{
    /// <summary>Идём к ресурсу: копание ещё не началось.</summary>
    Approach,
    /// <summary>Копаем: идёт полоска.</summary>
    Digging,
    /// <summary>Полоска дошла до конца — ждём добычу в сумке.</summary>
    Dug,
}

/// <summary>
/// Собрать ресурс «как мышкой»: клиент подводит персонажа, копает (полоска) и кладёт добычу в сумку.
/// Подтверждение — в сумке прибавилось или ресурс пропал с земли. Инструмент (кирку) проверяет поведение до команды.
/// Если сервер показывает полоску копания (<see cref="HostState.Gather"/>), у каждого шага (<see cref="GatherPhase"/>) свой срок:
/// дойти — по расстоянию; копать — длина полоски и запас; добыча — несколько секунд. Полоска кончилась раньше времени — сбили;
/// дошли и стоим, а копать не начали — игра не даёт.
/// </summary>
public sealed class GatherAction(GroundItem resource) : GameAction
{
    // Бег персонажа по логам копаний — 3,8…4,7 м/с; запас — на разгон, обход и полёт
    private const float RunSpeed = 4f;
    private static readonly TimeSpan ApproachReserve = TimeSpan.FromSeconds(3);
    // Не меньше, чем «дошли и стоим» (StandPatience) с запасом: у близкого ресурса судит стояние, а не срок
    private static readonly TimeSpan MinApproach = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DigReserve = TimeSpan.FromSeconds(2);
    // Добыча приходит ~2 с после конца полоски
    private static readonly TimeSpan LootWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan StandPatience = TimeSpan.FromSeconds(4);
    // Срок на копание, пока длина полоски неизвестна (сервер без полоски): с запасом на самую длинную копку
    private static readonly TimeSpan DigFallback = TimeSpan.FromSeconds(30);

    public GroundItem Item { get; } = resource;

    /// <summary>Расстояние до ресурса в момент команды.</summary>
    public float Distance { get; } = resource.Offset.Direct;

    /// <summary>Сколько ждать начала копания: дойти по расстоянию и запас.</summary>
    public TimeSpan ApproachTimeout => TimeSpan.FromSeconds(Math.Max(MinApproach.TotalSeconds, Distance / RunSpeed + ApproachReserve.TotalSeconds));

    public override string Name => $"собрать {Item.Name} ({Item.Offset})";
    public override ActionSlot Slot => ActionSlot.Gather;
    public override uint SlotId => Item.Id;
    public override ActionResource Resource => ActionResource.Body;
    public override ActionPriority Priority { get; init; } = ActionPriority.Background;
    // Запасной срок — сроки шагов проверяет Check; этот только для сервера без полоски копания
    public override TimeSpan Timeout => ApproachTimeout + DigFallback;

    public override string? Precondition(WorldState now)
        => Item.Kind != GroundItemKind.Resource ? "это не ресурс — его подбирают" : null;

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.Gather(Item);

    /// <summary>Какой сейчас шаг.</summary>
    public GatherPhase Phase { get; private set; } = GatherPhase.Approach;

    /// <summary>Копание началось и оборвалось раньше конца полоски (ударили, сдвинули).</summary>
    public bool KnockedDown { get; private set; }

    /// <summary>Дошли до ресурса и стоим, а копание так и не началось.</summary>
    public bool NotStarted { get; private set; }

    /// <summary>Сколько шли до начала копки; null — копка не началась.</summary>
    public TimeSpan? WalkTime => _walk;

    /// <summary>Сколько копали; null — копка не кончилась.</summary>
    public TimeSpan? DigTime => _dig;

    private Position? _lastPosition;
    private DateTime? _standingSince;
    private DateTime _digStarted, _dugAt;
    private TimeSpan? _walk, _dig;

    public override Verdict Check(WorldState start, WorldState now)
    {
        var g = now.Host.Gather;
        if (Phase == GatherPhase.Approach && g is { Active: true })
        {
            Phase = GatherPhase.Digging;
            _digStarted = now.Time;
            _walk = now.Time - start.Time;
        }

        // С полоской добыча и пропажа ресурса считаются только после начала копки: пока идём, в сумку падает добыча
        // прошлой копки (приходит ~2 с после того, как ресурс пропал), а пропавший ресурс выкопал кто-то другой
        var digging = g is null || Phase != GatherPhase.Approach;
        var before = start.Inventory.Sum(i => i.Count);
        var after = now.Inventory.Sum(i => i.Count);
        if (digging && after > before)
            return Verdict.Confirmed($"в сумке +{after - before}{Steps(now)}");
        if (!now.GroundItems.Any(i => i.Id == Item.Id))
            return digging
                ? Verdict.Confirmed($"ресурс пропал с земли{Steps(now)}")
                : Verdict.Cancelled("ресурс пропал, пока шли, — выкопал кто-то другой");
        if (g is null)
            return Verdict.Pending;

        return Phase switch
        {
            GatherPhase.Approach => Approach(start, now),
            GatherPhase.Digging => Digging(now, g),
            _ => now.Time - _dugAt >= LootWait
                ? Verdict.Rejected($"выкопали, а добыча не пришла за {LootWait.TotalSeconds:0} с")
                : Verdict.Pending,
        };
    }

    private Verdict Approach(WorldState start, WorldState now)
    {
        if (now.Time - start.Time >= ApproachTimeout)
            return Verdict.Rejected($"не дошли до ресурса за {ApproachTimeout.TotalSeconds:0} с ({Distance:0} м)");

        // Бежим — ждём; дошли и стоим — игра не даёт копать
        if (_lastPosition is not { } last || now.Host.Position.HorizontalDistanceTo(last) > 0.1f)
        {
            _lastPosition = now.Host.Position;
            _standingSince = now.Time;
            return Verdict.Pending;
        }

        if (now.Time - _standingSince!.Value < StandPatience)
            return Verdict.Pending;
        NotStarted = true;
        return Verdict.Rejected($"стоим {StandPatience.TotalSeconds:0} с, а копание не началось");
    }

    private Verdict Digging(WorldState now, GatherProgress g)
    {
        if (g.Active)
            return now.Time - _digStarted >= TimeSpan.FromMilliseconds(g.TotalMs) + DigReserve
                ? Verdict.Rejected($"копка не кончилась за {(g.TotalMs + DigReserve.TotalMilliseconds) / 1000:0} с")
                : Verdict.Pending;

        // Полоска кончилась: дошла до конца — ждём добычу, нет — сбили
        if (g.Finished)
        {
            Phase = GatherPhase.Dug;
            _dugAt = now.Time;
            _dig = now.Time - _digStarted;
            return Verdict.Pending;
        }

        KnockedDown = true;
        return Verdict.Rejected($"копание сбили: {g.ElapsedMs / 1000.0:0.0} из {g.TotalMs / 1000.0:0} с");
    }

    // «; путь 5,8 с, копка 7,7 с» — где ушло время; копку, которая ещё шла, считаем до этого снимка
    private string Steps(WorldState now)
    {
        if (_walk is not { } walk)
            return "";
        var dig = _dig ??= now.Time - _digStarted;
        return $"; путь {walk.TotalSeconds:0.0} с, копка {dig.TotalSeconds:0.0} с";
    }
}

/// <summary>
/// Идти в точку одной командой напрямик, как клик по земле (игра ничего не обходит; обход — у водителя,
/// <see cref="DriveAction"/>); в воздухе и в воде — вместе с высотой точки. Подтверждение — дошли ближе <see cref="Tolerance"/>.
/// </summary>
public sealed class MoveAction(Position point, float tolerance = 2f, bool fly = false, bool swim = false) : GameAction
{
    public Position Point { get; } = point;
    public float Tolerance { get; } = tolerance;

    /// <summary>Лететь в точку вместе с её высотой (только в воздухе).</summary>
    public bool Fly { get; } = fly;

    /// <summary>
    /// Плыть в точку вместе с её высотой (только в воде). Обычный ход в воде держит глубину: игра ведёт перса в воде той же
    /// функцией, что в воздухе, и у точки «по земле» обнуляет подъём — поэтому та же точка с высотой, что в полёте.
    /// </summary>
    public bool Swim { get; } = swim;

    public override string Name => Fly ? $"лететь напрямик в {Point}" : Swim ? $"плыть напрямик в {Point}" : $"идти напрямик в {Point}";
    public override ActionSlot Slot => ActionSlot.Movement;
    public override ActionResource Resource => ActionResource.Body;

    // Бег ~5 м/с, с запасом: 5 с + 0.4 с на метр (считается от точки отправки в Check); здесь — только верхний предел
    public override TimeSpan Timeout => TimeSpan.FromMinutes(5);

    public override string? Precondition(WorldState now)
        => Fly && now.Host.Flying != true ? "лететь в точку можно только в воздухе"
            : Swim && now.Host.InWater != true ? "плыть в точку можно только в воде"
            : null;

    public override CallResult Send(GameControl control, WorldState now)
        => Fly || Swim ? control.Calls.FlyTo(Point) : control.Calls.MoveTo(Point);

    // Перс встал, не дойдя (упёрся, бег сбился) — не ждём конца времени на дорогу
    private static readonly TimeSpan StandPatience = TimeSpan.FromSeconds(2.5);
    private Position? _lastPosition;
    private DateTime _movedAt;

    public override Verdict Check(WorldState start, WorldState now)
    {
        // По земле — по горизонтали: высоту там выбирает земля, а у точки она бывает приблизительной (точка «на высоте перса», а
        // город выше — с высотой перс стоял бы на месте с «не дошли 21 м»). В полёте и в воде высота точки — часть цели
        var left = Fly || Swim ? now.Host.Position.DistanceTo(Point) : now.Host.Position.HorizontalDistanceTo(Point);
        if (left <= Tolerance)
            return Verdict.Confirmed($"дошли, {left:0.0} м до точки");
        if (Fly && now.Host.Flying == false)
            return Verdict.Rejected($"оказались на земле, не долетев {left:0.0} м");
        // Выплыли на берег — дальше обычным ходом, его пошлёт тот, кто просил
        if (Swim && now.Host.InWater == false)
            return Verdict.Rejected($"вышли из воды, не доплыв {left:0.0} м");

        if (_lastPosition is null)
            (_lastPosition, _movedAt) = (start.Host.Position, start.Time);
        // С высотой: в полёте и в воде можно подниматься на месте
        if (now.Host.Position.DistanceTo(_lastPosition.Value) > 0.1f)
            (_lastPosition, _movedAt) = (now.Host.Position, now.Time);
        else if (now.Time - _movedAt >= StandPatience)
            return Verdict.Rejected($"стоим {StandPatience.TotalSeconds:0.0} с, не дойдя {left:0.0} м");

        var limit = TimeSpan.FromSeconds(5 + 0.4 * start.Host.Position.DistanceTo(Point));
        return now.Time - start.Time > limit ? Verdict.Rejected($"не дошли за {limit.TotalSeconds:0} с, осталось {left:0.0} м") : Verdict.Pending;
    }
}

/// <summary>
/// Взлететь или сесть кнопкой «Полёт» (она переключает). Отправляем, только если персонаж не там, где нужно — иначе
/// нажатие сделало бы обратное. Подтверждение — персонаж в воздухе (или на земле).
/// </summary>
public sealed class FlyAction(bool up) : GameAction
{
    /// <summary>«Не летит» после нажатия — за 0,3…1,1 с (1.4.6); не слез за столько — игра не приняла, путь жмёт снова.</summary>
    public static readonly TimeSpan DismountMax = TimeSpan.FromSeconds(10);

    private readonly FallWatch _fall = new();

    public bool Up { get; } = up;
    public override string Name => Up ? "взлететь" : "сесть";
    public override ActionSlot Slot => ActionSlot.Flight;
    public override bool SameInGame(GameAction pending) => pending is FlyAction fly && fly.Up == Up;
    public override ActionResource Resource => ActionResource.Body;

    // Взлёт ~1 с. «Сесть» — пока не встал на землю: слезть и долететь вниз (сроки — в Check, этот — с запасом)
    public override TimeSpan Timeout => Up ? TimeSpan.FromSeconds(5) : DismountMax + FallWatch.FallMax + TimeSpan.FromSeconds(5);

    public override string? Precondition(WorldState now)
        => now.Host.Flying switch
        {
            null => "не знаем, летит ли персонаж (поле не найдено для этого сервера)",
            true when Up => "уже в воздухе",
            false when !Up => "уже на земле",
            _ => null,
        };

    public override CallResult Send(GameControl control, WorldState now)
    {
        _fall.See(now);
        return control.Calls.ToggleFly();
    }

    /// <summary>
    /// «Взлететь» — в воздухе. «Сесть» — сделано, когда стоит на земле: слез с полётника и высота перестала меняться (в воде — сразу:
    /// там качает). Призыв пета, выбор цели и прочее в падении не срабатывают — ждущие этот шаг идут дальше только с земли.
    /// </summary>
    public override Verdict Check(WorldState start, WorldState now)
    {
        if (Up)
            return now.Host.Flying == true ? Verdict.Confirmed() : Verdict.Pending;
        var falling = _fall.See(now);
        if (now.Host.Flying != false)
            return now.Time - start.Time >= DismountMax ? Verdict.Rejected("не слез с полётника") : Verdict.Pending;
        if (now.Host.InWater == true)
            return Verdict.Confirmed("в воде");
        return falling ? Verdict.Pending
            : _fall.TooLong ? Verdict.Confirmed($"падение не кончилось за {FallWatch.FallMax.TotalSeconds:0} с")
            : Verdict.Confirmed();
    }
}

/// <summary>Призвать пета. Подтверждение — пет из этой клетки призван.</summary>
public sealed class SummonPetAction(int cage) : GameAction
{
    public int Cage { get; } = cage;
    public override string Name => $"призвать пета из клетки {Cage}";
    public override ActionSlot Slot => ActionSlot.Pet;
    public override bool NeedsFooting => true;
    public override ActionResource Resource => ActionResource.Body;
    // Удачный призыв — до 5,3 с (логи)
    public override TimeSpan Timeout => TimeSpan.FromSeconds(6);

    public override string? Precondition(WorldState now)
        => now.Pet?.InCage(Cage) switch
        {
            null => $"в клетке {Cage} нет пета",
            { IsAlive: false } => "пет мёртв — сначала воскресить",
            _ => null,
        };

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.SummonPet(Cage);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Pet is { IsSummoned: true } pet && pet.ActiveCage == Cage ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>Отозвать пета в клетку. Подтверждение — пет больше не призван.</summary>
public sealed class RecallPetAction : GameAction
{
    public override string Name => "отозвать пета";
    public override ActionSlot Slot => ActionSlot.Pet;
    public override bool NeedsFooting => true;
    public override bool SameInGame(GameAction pending) => pending is RecallPetAction;
    public override ActionResource Resource => ActionResource.Body;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(5);

    public override string? Precondition(WorldState now) => now.Pet is { IsSummoned: true } ? null : "пет не призван";

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.RecallPet();

    public override Verdict Check(WorldState start, WorldState now)
        => now.Pet is not { IsSummoned: true } ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Воскресить пета скиллом (пакетом, без цели; каст ~11 с). Подтверждение — пет в клетке жив: удачный каст оживляет его на том же
/// снимке, где каст кончается. Каст кончился, а пет мёртв, — каст сбили (ударили, сдвинули): отказ сразу, а не через 20 с, —
/// хозяин жмёт снова, перезарядки после срыва нет. Каст не начался — тоже отказ. Что кастуется — по номеру скилла
/// (<see cref="HostState.CastingSkillId"/>): байт «кастует» при касте пакетом не ставится.
/// </summary>
public sealed class RevivePetAction(int cage, int skill) : GameAction
{
    public int Cage { get; } = cage;
    public override string Name => $"воскресить пета (клетка {Cage})";
    public override ActionSlot Slot => ActionSlot.Pet;
    public override bool NeedsFooting => true;
    public override ActionResource Resource => ActionResource.Body;
    public override ActionPriority Priority { get; init; } = ActionPriority.Urgent;
    public override int CastsSkill => skill;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(20);

    public override string? Precondition(WorldState now)
        => now.Pet?.InCage(Cage) is not { IsAlive: false } ? "пет в клетке не мёртв"
            : now.Skill(skill) is not { IsReady: true } ? $"скилл {skill} не готов или не изучен"
            : now.SkillShortage(skill);

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.CastSkill(skill, 0);

    // В игре каст виден через 0,2 с после отправки
    private static readonly TimeSpan StartPatience = TimeSpan.FromSeconds(2);
    // Каст пропал, а пет мёртв: подождать на случай, если номер скилла разок не прочитался
    private static readonly TimeSpan EndPatience = TimeSpan.FromSeconds(0.5);
    private bool _castSeen;
    private DateTime? _castEnded;

    public override Verdict Check(WorldState start, WorldState now)
    {
        if (now.Pet?.InCage(Cage) is { IsAlive: true })
            return Verdict.Confirmed();
        // Сервер не показывает, что кастуется, — ждём до конца срока
        if (now.Host.CastingSkillId is not int casting)
            return Verdict.Pending;

        if (casting == skill)
        {
            _castSeen = true;
            _castEnded = null;
            return Verdict.Pending;
        }

        if (!_castSeen)
            return now.Time - start.Time >= StartPatience ? Verdict.Rejected($"каст не начался за {StartPatience.TotalSeconds:0} с") : Verdict.Pending;

        _castEnded ??= now.Time;
        return now.Time - _castEnded.Value >= EndPatience
            ? Verdict.Rejected($"каст сбили через {(_castEnded.Value - start.Time).TotalSeconds:0.0} с")
            : Verdict.Pending;
    }
}

/// <summary>
/// Скилл пета, как кнопкой панели пета. Подтверждение — скилл призванного пета ушёл на перезарядку. Атаку пет жмёт, только
/// добежав до моба, поэтому срок — по тому, сколько ему бежать (как у <see cref="PetAttackAction"/>); бафф на себя — сразу.
/// Тело перса не занимает: идёт вместе с боем и кастами.
/// </summary>
/// <param name="targetWid">Моб (атака, проклятие) или сам пет (бафф).</param>
/// <param name="distance">Сколько метров пету до цели; null — не знаем или бафф.</param>
public sealed class PetSkillAction(int skillId, string title, uint targetWid, float? distance = null) : GameAction
{
    private const float PetSpeed = 4f;
    private static readonly TimeSpan Reserve = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(3);

    public int SkillId { get; } = skillId;
    public uint TargetWid { get; } = targetWid;
    public override string Name => $"скилл пета {title} → 0x{TargetWid:X8}{(distance is { } d ? $" ({d:0} м от пета)" : "")}";
    public override ActionSlot Slot => ActionSlot.PetSkill;
    public override uint SlotId => (uint)SkillId;
    public override GameRate? Rate => GameRate.PetOrder;
    // Что и почему нажато, пишет поведение (с условиями строки); подтверждение — в подробный лог
    public override bool Quiet => true;

    public override TimeSpan Timeout => distance is { } d
        ? TimeSpan.FromSeconds(Math.Max(MinTimeout.TotalSeconds, d / PetSpeed + Reserve.TotalSeconds))
        : MinTimeout;

    public override string? Precondition(WorldState now) => now.Pet?.Summoned switch
    {
        null => "пет не призван",
        { } pet when pet.Skill(SkillId) is null => "у пета нет этого скилла",
        { } pet when pet.Skill(SkillId) is { IsReady: false } => "скилл пета на перезарядке",
        _ => null,
    };

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PetSkill(SkillId, TargetWid);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Pet?.Summoned?.Skill(SkillId) is { IsReady: false } ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Приказ пету атаковать. Подтверждение — у пета в списке мобов цель = этот моб. Цель у пета меняется, только когда он
/// добежал до моба (замер на 1.3.6 и 1.4.6: перед первым ударом или через ~1.5 с после него), поэтому срок — по тому,
/// сколько пету бежать. Приказ иногда теряется — жмём его 2–3 раза (наугад), подтверждение ждём после последнего.
/// </summary>
/// <param name="distance">Сколько метров от пета до моба при приказе; null — пет не найден в списке, срок обычный.</param>
/// <param name="presses">Сколько раз нажать; null — наугад 2 или 3.</param>
public sealed class PetAttackAction(uint targetWid, float? distance = null, int? presses = null) : GameAction
{
    private static readonly Random Dice = new();
    // Пет бежит 4.5–5 м/с — считаем медленнее, с запасом; плюс на разворот и на то, что цель меняется после первого удара
    private const float PetSpeed = 4f;
    private static readonly TimeSpan Reserve = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan UnknownDistanceTimeout = TimeSpan.FromSeconds(6);

    public uint TargetWid { get; } = targetWid;
    public float? Distance { get; } = distance;
    public override string Name => $"пет атакует 0x{TargetWid:X8}{(Distance is { } d ? $" ({d:0} м от пета)" : "")}, нажатий {Presses}";
    public override ActionSlot Slot => ActionSlot.PetOrder;
    public override int Presses { get; } = presses ?? NextPresses();
    // Чаще 400 мс клиент приказ пету молча выбрасывает: повторы ждут ограничитель (см. Rate), а не 200 мс
    public override GameRate? Rate => GameRate.PetOrder;

    private static int NextPresses()
    {
        lock (Dice)
            return Dice.Next(2, 4);
    }

    public override TimeSpan Timeout => Distance is { } d
        ? TimeSpan.FromSeconds(Math.Max(MinTimeout.TotalSeconds, d / PetSpeed + Reserve.TotalSeconds))
        : UnknownDistanceTimeout;

    public override string? Precondition(WorldState now) => now.Pet is { IsSummoned: true } ? null : "пет не призван";

    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PetAttack(TargetWid);

    // Цель у пета могла остаться от прошлого боя — пока он стоит, приказ не принят
    public override Verdict Check(WorldState start, WorldState now) => now.PetFights(TargetWid) ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Пригласить игрока в пати (если пати нет — создаёт её, раздел лута берётся тот, что поставлен командой «раздел лута»). Итог виден
/// только у приглашённого (приглашение у него в списке), поэтому подтверждение — сразу после отправки: его судит тот, кто зовёт, по
/// снимку приглашённого.
/// </summary>
public sealed class PartyInviteAction(uint wid, string name) : GameAction
{
    public override string Name => $"пригласить в пати {name}";
    public override ActionSlot Slot => ActionSlot.Party;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PartyInvite(wid);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}

/// <summary>Принять приглашение лидера (его WID и номер — из самого приглашения, <see cref="PartyInvite"/>). Подтверждение — персонаж в пати этого лидера.</summary>
public sealed class PartyAcceptAction(uint leaderWid, uint inviteId, string name) : GameAction
{
    public override string Name => $"принять приглашение в пати от {name}";
    public override ActionSlot Slot => ActionSlot.Party;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);
    public override string? Precondition(WorldState now) => now.Party.InParty ? "уже в пати" : null;
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PartyAccept(leaderWid, inviteId);

    public override Verdict Check(WorldState start, WorldState now)
        => now.Party.InParty && now.Party.LeaderWid == leaderWid ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>
/// Передать лидерство в пати игроку <paramref name="wid"/> (шлёт лидер; пати и раздел лута не меняются). Подтверждение — лидер в своей
/// пати сменился на него (виден через 1–2 с).
/// </summary>
public sealed class PartyLeaderAction(uint wid, string name) : GameAction
{
    public override string Name => $"передать лидерство в пати: {name}";
    public override ActionSlot Slot => ActionSlot.Party;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);
    public override string? Precondition(WorldState now) => now.Party.InParty && now.Party.LeaderWid == now.Host.Wid ? null : "не лидер пати";
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PartyLeader(wid);
    public override Verdict Check(WorldState start, WorldState now) => now.Party.InParty && now.Party.LeaderWid == wid ? Verdict.Confirmed() : Verdict.Pending;
}

/// <summary>Выйти из пати. Подтверждение — пати нет.</summary>
public sealed class PartyLeaveAction : GameAction
{
    public override string Name => "выйти из пати";
    public override ActionSlot Slot => ActionSlot.Party;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(3);
    public override string? Precondition(WorldState now) => now.Party.InParty ? null : "не в пати";
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PartyLeave();
    public override Verdict Check(WorldState start, WorldState now) => now.Party.InParty ? Verdict.Pending : Verdict.Confirmed();
}

/// <summary>
/// Раздел лута для пати, которую персонаж создаст следующей (свободный — любой подбирает дроп, случайный — шанс общий). Готовую пати
/// клиент не даёт менять. Подтверждение — сразу: до создания пати увидеть нечем.
/// </summary>
public sealed class PartyLootAction(bool free) : GameAction
{
    public override string Name => free ? "раздел лута пати: свободный" : "раздел лута пати: случайный";
    public override ActionSlot Slot => ActionSlot.Party;
    public override TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public override string? Precondition(WorldState now) => now.Party.InParty ? "в готовой пати раздел лута не меняется" : null;
    public override CallResult Send(GameControl control, WorldState now) => control.Calls.PartyLoot(free);
    public override Verdict Check(WorldState start, WorldState now) => Verdict.Confirmed();
}
