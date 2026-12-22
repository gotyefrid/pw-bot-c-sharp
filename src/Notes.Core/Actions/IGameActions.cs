using System.Collections.Generic;
using Notes.Core.Calls;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Actions;

/// <summary>
/// Всё, что бот умеет делать в игре вызовами функций клиента (<see cref="GameCaller"/>; в тестах — подставные). Клавиши — потом,
/// отдельным способом в <see cref="GameControl"/>. Методы только отправляют команду; сработала ли она, решает
/// <see cref="ActionRunner"/> по снимкам.
/// </summary>
public interface IGameActions
{
    /// <summary>Как выполняются действия: «вызовы» / «клавиши».</summary>
    string Mode { get; }

    /// <summary>
    /// Что доступно на этом клиенте. Нет <see cref="Capability.Move"/> — мозг не ходит сам (подбор «как мышкой» всё равно подводит
    /// к предмету); нет <see cref="Capability.Cancel"/> —
    /// пет ждёт, пока персонаж освободится.
    /// </summary>
    Capabilities Capabilities { get; }

    CallResult SelectTarget(uint wid);
    CallResult Unselect();
    CallResult NormalAttack();

    /// <summary>Скилл пакетом, без подхода. target 0 — без цели.</summary>
    CallResult CastSkill(int skillId, uint targetWid);

    /// <summary>Скилл как нажатием кнопки: клиент сам подходит на дальность. target 0 — текущая цель.</summary>
    CallResult ApplySkill(int skillId, uint targetWid);

    CallResult PetAttack(uint targetWid);

    /// <summary>Скилл пета: цель — моб (атака, проклятие) или сам пет (бафф).</summary>
    CallResult PetSkill(int skillId, uint targetWid);

    /// <summary>Отменить текущее действие (каст, копание) — как Esc.</summary>
    CallResult CancelAction();

    /// <summary>Открыть банк (хранилище) из сумки — где угодно, в том числе в бою.</summary>
    CallResult OpenBank();

    /// <summary>Открыть лавку (торговля и ремонт) из сумки, как кнопкой в сумке.</summary>
    CallResult OpenShop();

    /// <summary>Продать в открытой лавке: ячейка сумки — сколько штук.</summary>
    CallResult NpcSell(IReadOnlyList<(InventoryItem Item, int Count)> items);

    /// <summary>
    /// Купить у NPC, с которым начат разговор: tid, место товара в его лавке (<see cref="World.ShopGood.Index"/>) и сколько штук.
    /// </summary>
    CallResult NpcBuy(IReadOnlyList<(uint Tid, int Index, int Count)> goods);

    /// <summary>Починить всё в открытой лавке.</summary>
    CallResult RepairAll();

    /// <summary>Закрыть окно разговора с NPC, как кнопкой «Назад».</summary>
    CallResult NpcDialogClose();

    /// <summary>Ответить вариантом окна разговора с NPC (номер с 0), как щелчком по строке.</summary>
    CallResult NpcDialogChoose(int index);

    /// <summary>Закрыть лавку, как крестиком.</summary>
    CallResult ShopDialogClose();

    /// <summary>Открыть окно «Умения», как клавишей (открытое — прячет: звать при закрытом).</summary>
    CallResult OpenSkillDialog();

    /// <summary>Встать в ближайшем городе после смерти, как кнопкой окна смерти.</summary>
    CallResult ReviveInTown();

    /// <summary>Принять воскрешение от другого игрока, как кнопкой «Принять» окна смерти.</summary>
    CallResult ReviveAccept();

    /// <summary>Начать разговор с NPC (как кликом): откроется окно со списком услуг.</summary>
    CallResult NpcHello(uint wid);

    /// <summary>Открыть банк у банкира (пункт «Услуги хранения»): стоя рядом с ним, разговор не нужен.</summary>
    CallResult NpcOpenBank();

    /// <summary>Сдать задание NPC, с которым начат разговор.</summary>
    CallResult NpcReturnTask(int taskId, int choice = 0);

    /// <summary>Взять задание у NPC, с которым начат разговор.</summary>
    CallResult NpcAcceptTask(int taskId);

    /// <summary>Изготовить у NPC, с которым начат разговор: рецепт <paramref name="recipe"/>, <paramref name="count"/> раз (навык <paramref name="skill"/>).</summary>
    CallResult NpcMakeItem(int recipe, int count, int skill = 0);

    /// <summary>Можно ли взять задания сейчас (проверка игры): ответы в <see cref="CallResult.Values"/>, 0 — можно.</summary>
    CallResult QuestChecks(IReadOnlyList<int> taskIds);

    /// <summary>Выучить скилл у NPC, с которым начат разговор.</summary>
    CallResult NpcLearnSkill(int skillId);

    /// <summary>Телепорт у мастера телепортации, с которым начат разговор: строка <paramref name="index"/> его списка (с 0).</summary>
    CallResult NpcTeleport(int index);

    /// <summary>Телепорт руной переноса из сумки в точку телепорта <paramref name="waypoint"/>.</summary>
    CallResult TeleportRune(InventoryItem rune, int waypoint);

    /// <summary>«Ассист»: взять в цель то же, что у члена пати.</summary>
    CallResult TeamAssist(uint wid);

    /// <summary>Пригласить игрока в пати.</summary>
    CallResult PartyInvite(uint wid);

    /// <summary>Принять приглашение лидера: его WID и номер приглашения.</summary>
    CallResult PartyAccept(uint leaderWid, uint inviteId);

    /// <summary>Выйти из пати.</summary>
    CallResult PartyLeave();

    /// <summary>Передать лидерство в пати игроку <paramref name="wid"/> (шлёт лидер).</summary>
    CallResult PartyLeader(uint wid);

    /// <summary>Раздел лута будущей пати: свободный или случайный.</summary>
    CallResult PartyLoot(bool free);

    /// <summary>Медитация: сесть (<paramref name="sit"/>) или встать.</summary>
    CallResult Meditate(bool sit);

    /// <summary>Надеть вещь из ячейки сумки <paramref name="bagSlot"/> в ячейку экипировки <paramref name="equipSlot"/>.</summary>
    CallResult EquipItem(int bagSlot, int equipSlot);

    /// <summary>Вложить свободные очки: сколько добавить в выносливость, интеллект, силу и ловкость (как «Сохранить» в окне характеристик).</summary>
    CallResult AddStats(int vitality, int energy, int strength, int agility);

    /// <summary>«Следовать» за игроком: ведёт сам клиент.</summary>
    CallResult Follow(uint wid);

    /// <summary>Написать в личку игроку по нику (<paramref name="wid"/> 0 — только по нику).</summary>
    CallResult PrivateChat(string nick, string text, uint wid = 0);

    /// <summary>Прыжок, как «Пробелом» (в воздухе — второй).</summary>
    CallResult Jump();

    /// <summary>Вывести питомца из яйца (ячейка сумки) у NPC, с которым начат разговор.</summary>
    CallResult NpcHatchPet(int slot, uint eggTid);

    /// <summary>Подойти к NPC и заговорить, как вторым кликом по нему (игра сама ведёт перса).</summary>
    CallResult TalkTo(uint wid);

    /// <summary>Перенести N штук из ячейки сумки в другую ячейку сумки; в пустую — разделить стопку.</summary>
    CallResult BagMove(int fromSlot, int toSlot, int count);

    /// <summary>Поменять местами ячейку сумки и ячейку банка (основная вкладка): в пустую ячейку — перенос стопки целиком.</summary>
    CallResult BankExchange(int bagSlot, int bankSlot);

    /// <summary>Доложить N штук из ячейки сумки на стопку того же предмета в банке (основная вкладка): стопки сливаются.</summary>
    CallResult BankPutCount(int bagSlot, int bankSlot, int count);


    /// <summary>Подобрать как кликом мыши: клиент подходит сам.</summary>
    CallResult PickupObject(GroundItem item);

    CallResult UseItem(InventoryItem item);
    CallResult SummonPet(int cage);

    /// <summary>Умеет ли отзывать пета (<see cref="RecallPet"/>). Нет — пет остаётся призванным.</summary>

    /// <summary>Отозвать призванного пета в клетку.</summary>
    CallResult RecallPet();

    /// <summary>Бежать в точку по прямой, как клик по земле.</summary>
    CallResult MoveTo(Position point);

    /// <summary>Собрать ресурс (трава, руда) как кликом мыши: PickupObject с gather — клиент подходит и копает сам.</summary>
    CallResult Gather(GroundItem resource);

    /// <summary>Кнопка «Полёт»: на земле — взлететь, в воздухе — сесть.</summary>
    CallResult ToggleFly();

    /// <summary>Лететь в точку вместе с её высотой (только в воздухе).</summary>
    CallResult FlyTo(Position point);
}
