using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Notes.Core.GameFiles;

namespace Notes.Core.Profiles;

// Данные профиля сервера — 1:1 с JSON-файлом в Profiles/*.jsonc.
// Все смещения — uint, в JSON пишутся строкой "0x...". Смещение 0 = «на этом сервере нет/не найдено»:
// такое поле не читается (иначе прочиталось бы начало объекта). Пустая строка "" — «не проверено на этом клиенте», тоже 0.
// Пояснения «как нашли» — комментариями в самом JSON, здесь только краткий смысл полей.

public sealed class ProfileData
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";

    public BaseOffsets Base { get; init; } = new();
    public HostOffsets Host { get; init; } = new();

    public PetManagerOffsets PetManager { get; init; } = new();
    public PetOffsets Pet { get; init; } = new();
    public WorldOffsets World { get; init; } = new();
    public NpcOffsets Npc { get; init; } = new();
    public PlayerOffsets Player { get; init; } = new();
    public PartyOffsets Party { get; init; } = new();
    public GroundItemOffsets GroundItem { get; init; } = new();
    public MineEssenceOffsets MineEssence { get; init; } = new();
    /// <summary>Раскладки записей предметов с типом (оружие, банки, снаряды…) — для групп лута. Пусто — групп нет.</summary>
    public List<ItemEssenceOffsets> ItemEssences { get; init; } = new();
    /// <summary>Группы лута по типу предмета («Оружие», «Предметы ДК») или списком tid («Корм пета»): в списке лута выбираются вместо
    /// названий. Пусто — групп нет.</summary>
    public List<LootGroup> LootGroups { get; init; } = new();
    public MonsterEssenceOffsets MonsterEssence { get; init; } = new();
    public InventoryOffsets Inventory { get; init; } = new();
    public PotionOffsets Potion { get; init; } = new();
    public PetFoodOffsets PetFood { get; init; } = new();
    public SkillOffsets Skill { get; init; } = new();
    public AttackOffsets Attacks { get; init; } = new();
    public ChatOffsets Chat { get; init; } = new();
    public QuestOffsets Quests { get; init; } = new();
    public ClassSkills Skills { get; init; } = new();
    /// <summary>Инструменты для сбора ресурсов (tid кирки): без них бот не копает. Пусто — неизвестно, не копаем.</summary>
    public List<uint> GatherTools { get; init; } = new();
    public GatherWorkOffsets GatherWork { get; init; } = new();
    public MoveTypes MoveTypes { get; init; } = new();
    public PacketFormats Packets { get; init; } = new();
    public TeleportOffsets Teleports { get; init; } = new();
    public ElementDataOffsets ElementData { get; init; } = new();
    public ShopOffsets Shop { get; init; } = new();
    public TeacherOffsets Teacher { get; init; } = new();
    public TurnInOffsets TurnIn { get; init; } = new();
    public GearOffsets Gear { get; init; } = new();
    public RewardGearData RewardGear { get; init; } = new();
    /// <summary>Что сделать у NPC сразу после сдачи задания: номер задания → шаги.</summary>
    public Dictionary<int, QuestScript> QuestScripts { get; init; } = new();
    public UiOffsets Ui { get; init; } = new();
    public NpcTalkOffsets NpcTalk { get; init; } = new();
    public LoginScreenOffsets LoginScreen { get; init; } = new();
    public GameFilesData GameFiles { get; init; } = new();
    /// <summary>Карта пришедшего с сервера кода (<see cref="ServerCodeOffsets"/>): null — на этом клиенте не проверяли.</summary>
    public ServerCodeOffsets? ServerCode { get; init; }

    /// <summary>Функции клиента для прямого вызова, ключи — <see cref="GameFunctions"/>.</summary>
    public Dictionary<string, GameFunction> Functions { get; init; } = new();

    /// <summary>
    /// Рецепт правки exe клиента для билда этого сервера: null — правки не нужны (PW Classic)
    /// или рецепт для его билда ещё не собран (comeback136).
    /// </summary>
    public ClientPatchRecipe? Patch { get; init; }

    /// <summary>
    /// Сторож клиента (pwprotector) для проверки перед подключением: null — файл не проверен на этом клиенте.
    /// </summary>
    public ProtectorSpec? Protector { get; init; }

    /// <summary>
    /// Постоянные аргументы exe клиента при запуске из бота (как в bat рядом с клиентом); логин, пароль и роль бот добавляет
    /// сам. Пусто — запуск для сервера не проверен, «Открыть» в «Персонажах» не запускает.
    /// </summary>
    public List<string> LaunchArguments { get; init; } = new();
}

/// <summary>
/// Окна игры: менеджеры окон = [game + Managers]; окна в мире (CECGameUIMan) = [менеджеры + InGame], если
/// [менеджеры + Active] = 1 (сейчас в мире, а не на экране входа); окно разговора с NPC = [окна в мире + NpcDialog], окно лавки —
/// [окна в мире + ShopDialog], окно «Умения» — [окна в мире + SkillDialog]. 0 — не найдено.
/// </summary>
public sealed class UiOffsets
{
    public uint Managers { get; init; }
    public uint InGame { get; init; }
    public uint Active { get; init; }
    public uint NpcDialog { get; init; }
    public uint ShopDialog { get; init; }
    public uint SkillDialog { get; init; }
    /// <summary>Окно изготовления у NPC: [окна в мире + MakeDialog]; его поля — ниже (<see cref="Calls.GameCaller.NpcMakeItem"/>).</summary>
    public uint MakeDialog { get; init; }
    /// <summary>Поле окна изготовления: запись услуги NPC, для которого его открывали; 0 — в этом клиенте ещё не открывали.</summary>
    public uint MakeDialogService { get; init; }
    /// <summary>Поле окна изготовления: номер выбранного рецепта; меньше 0 — не выбран.</summary>
    public uint MakeDialogRecipe { get; init; }
    /// <summary>
    /// Имя окна умений для классов не выше <see cref="SkillDialogNameMaxClass"/> (формат string.Format, например «Win_Skill{0}»):
    /// такое окно ищется в списке окон по имени (<see cref="LoginScreenOffsets.Dialogs"/>), потому что в CECGameUIMan у него
    /// нет своего поля. Пусто — окно умений всегда по <see cref="SkillDialog"/>.
    /// </summary>
    public string SkillDialogNameFormat { get; init; } = "";
    /// <summary>Наибольший номер класса, для которого окно умений называется по <see cref="SkillDialogNameFormat"/> (0 — не использовать).</summary>
    public uint SkillDialogNameMaxClass { get; init; }
    /// <summary>
    /// Номер строки в interfaces\ingame.stf клиента — «Вы говорите с &amp;%s&amp;: %s»: так окно чата пишет у себя отправленную
    /// личку. 0 — не найдено: бот после лички из Telegram строку у себя не пишет.
    /// </summary>
    public uint WhisperSentText { get; init; }
}

/// <summary>
/// Что внутри окна разговора с NPC (<see cref="UiOffsets.NpcDialog"/>): текст и варианты ответа. Текст элемента окна — по
/// <see cref="LoginScreenOffsets.ControlText"/>. 0 — не найдено: бот окно видит, но не читает.
/// </summary>
public sealed class NpcTalkOffsets
{
    /// <summary>Поле окна: список вариантов ответа (элемент-список).</summary>
    public uint Options { get; init; }
    /// <summary>Поле окна: текст разговора (элемент-текст).</summary>
    public uint Content { get; init; }
    /// <summary>
    /// Строки элемента-списка: [список + ListItems] — массив строк подряд по <see cref="ItemSize"/> байт; в начале строки — указатель
    /// на её текст (UTF-16).
    /// </summary>
    public uint ListItems { get; init; }
    /// <summary>Сколько строк в элементе-списке (int).</summary>
    public uint ListCount { get; init; }
    /// <summary>Размер строки элемента-списка, байт.</summary>
    public uint ItemSize { get; init; }
}

/// <summary>
/// Окна клиента изнутри (библиотека AUI): по ним бот видит экран входа — логин, ошибку, выбор персонажа — и сообщения в мире.
/// Текущий менеджер окон — [менеджеры + <see cref="UiOffsets.InGame"/>]: на экране входа CECLoginUIMan, в мире CECGameUIMan,
/// 0 — грузится. <see cref="Dialogs"/> 0 — не найдено: вход только через аргументы запуска.
/// </summary>
public sealed class LoginScreenOffsets
{
    /// <summary>[менеджер + Dialogs] и [+4] — начало и конец массива окон (указатели).</summary>
    public uint Dialogs { get; init; }
    /// <summary>Имя окна: указатель на строку ANSI («Win_Login»).</summary>
    public uint DialogName { get; init; }
    /// <summary>Байт «окно показано».</summary>
    public uint DialogShown { get; init; }
    /// <summary>Элемент окна в фокусе (поле ввода, куда идут буквы).</summary>
    public uint DialogFocus { get; init; }
    /// <summary>Голова списка элементов окна: узел — [узел + ControlNext] следующий, [узел + ControlItem] элемент.</summary>
    public uint Controls { get; init; }
    public uint ControlNext { get; init; }
    public uint ControlItem { get; init; }
    /// <summary>Имя элемента: указатель на строку ANSI («Lbl_Ping»).</summary>
    public uint ControlName { get; init; }
    /// <summary>Текст элемента: указатель на строку UTF-16 (у поля пароля пусто).</summary>
    public uint ControlText { get; init; }
    /// <summary>Байт «отмечен» у переключателя (персонаж на выборе).</summary>
    public uint RadioChecked { get; init; }
    /// <summary>Байт «элемент показан»: у пустых мест на выборе персонажа 0. 0 в профиле — не проверяется.</summary>
    public uint ControlShown { get; init; }
    /// <summary>Где окно на экране: x и [+4] y (int, клиентские координаты окна игры).</summary>
    public uint DialogPosition { get; init; }
    /// <summary>Где элемент в окне: x, [+4] y, [+8] ширина, [+0xC] высота (int, от угла окна). 0 — щёлкать нельзя.</summary>
    public uint ControlPosition { get; init; }

    /// <summary>Начала текстов ошибки входа «неверный логин или пароль»: повторять вход бесполезно.</summary>
    public List<string> WrongPassword { get; init; } = new();
    /// <summary>Начала текстов «нет связи с сервером»: войти ещё раз позже.</summary>
    public List<string> NoServer { get; init; } = new();
    /// <summary>Начала текстов окна «связь с сервером разорвана» в мире: персонаж выпал из игры — переподключиться.</summary>
    public List<string> Disconnected { get; init; } = new();
}

/// <summary>Устройство пакетов, которые бот собирает сам (где у команды нет своей функции в клиенте).</summary>
/// <summary>
/// Скрипт задания: шаги сверх обычного «взять — сделать — сдать». Шаг — <c>{ "kind": вид, поля }</c>; виды и их поля — в
/// Brain/Quests (QuestStepKinds), здесь шаги хранятся как есть. Новый момент скрипта (например, «после взятия») — новое поле.
/// </summary>
public sealed class QuestScript
{
    /// <summary>Сразу после сдачи, пока окно разговора с NPC открыто; по порядку.</summary>
    public List<JObject> After { get; init; } = new();
}

public sealed class PacketFormats
{
    /// <summary>
    /// Размер записи в пакете продажи: 0x10 — tid, ячейка, сколько, цена штуки; 0xC — без цены. 0 — не найдено (продажа недоступна).
    /// </summary>
    public uint SellEntrySize { get; init; }

    /// <summary>
    /// Номер услуги NPC «купить» (данные — 6 нулевых чисел, число записей и записи {tid, место товара в лавке NPC, сколько}).
    /// 0 — не найдено (покупка недоступна).
    /// </summary>
    public uint BuyService { get; init; }

    /// <summary>
    /// Сколько нулевых байт перед числом строк в данных покупки (0x25, услуга <see cref="BuyService"/>): 0x18 — шесть нулевых чисел
    /// (Comeback 1.3.6/1.4.6), 0x4 — одно (PW Classic 1.3.6). 0 — устройство пакета покупки не найдено.
    /// </summary>
    public uint BuyHeaderZeros { get; init; }

    /// <summary>Номер услуги NPC «выучить скилл» (данные — номер скилла). 0 — не найдено.</summary>
    public uint LearnSkillService { get; init; }

    /// <summary>
    /// 1 — сервер учит скиллам где угодно, из окна «Умения», без учителя рядом (проверено в игре); 0 — только у учителя: сам бот
    /// скиллы не учит.
    /// </summary>
    public uint LearnAnywhere { get; init; }

    /// <summary>Номер услуги NPC «вывести питомца из яйца» (данные — ячейка яйца в сумке и его tid). 0 — не найдено.</summary>
    public uint HatchPetService { get; init; }

    /// <summary>
    /// Номер услуги NPC «изготовить» (данные — навык из записи услуги изготовления, номер рецепта, сколько раз). 0 — не найдено или
    /// в игре не проверено (изготовление недоступно).
    /// </summary>
    public uint MakeItemService { get; init; }

    /// <summary>Команда «ассист»: взять в цель то же, что в цели у члена пати (данные — его WID). 0 — не найдено.</summary>
    public uint TeamAssistCommand { get; init; }

    /// <summary>Команда «пригласить в пати» (данные — WID приглашаемого, 4 байта). 0 — не найдено.</summary>
    public uint TeamInviteCommand { get; init; }

    /// <summary>Команда «принять приглашение в пати» (данные — WID лидера и номер приглашения, по 4 байта). 0 — не найдено.</summary>
    public uint TeamAcceptCommand { get; init; }

    /// <summary>Команда «выйти из пати» (без данных). 0 — не найдено.</summary>
    public uint TeamLeaveCommand { get; init; }

    /// <summary>Команда «раздел лута будущей пати» (данные — режим, 2 байта: 0 случайный, 1 свободный). 0 — не найдено.</summary>
    public uint TeamLootCommand { get; init; }

    /// <summary>Команда «передать лидерство» (данные — WID нового лидера, 4 байта; шлёт лидер пати). 0 — не найдено.</summary>
    public uint TeamLeaderCommand { get; init; }

    /// <summary>Команда «медитация: сесть» (без данных). 0 — не найдено.</summary>
    public uint SitDownCommand { get; init; }

    /// <summary>Команда «медитация: встать» (без данных). 0 — не найдено.</summary>
    public uint StandUpCommand { get; init; }

    /// <summary>Команда «надеть» (данные — ячейка сумки и ячейка экипировки, по байту). 0 — не найдено.</summary>
    public uint EquipItemCommand { get; init; }

    /// <summary>Команда «принять воскрешение» (кнопка окна смерти; данные — 4 нулевых байта). 0 — не найдено.</summary>
    public uint ReviveAcceptCommand { get; init; }

    /// <summary>Команда «вложить свободные очки» (данные — 4 числа: выносливость, интеллект, сила, ловкость). 0 — не найдено.</summary>
    public uint AddStatsCommand { get; init; }

    /// <summary>Сообщение игре «следовать за игроком» (в очередь сообщений, postMessage; параметр — его WID). 0 — не найдено.</summary>
    public uint FollowMessage { get; init; }

    /// <summary>Сообщение игре «прыжок» (в очередь сообщений, postMessage; без параметров). 0 — не найдено.</summary>
    public uint JumpMessage { get; init; }

    /// <summary>Номер услуги NPC «телепорт» (данные — номер строки в списке точек мастера). 0 — не найдено.</summary>
    public uint TransmitService { get; init; }

    /// <summary>Команда «использовать предмет с параметром» (руна переноса — номер точки). 0 — не найдено.</summary>
    public uint UseItemWithArg { get; init; }

    /// <summary>Руны переноса (tid) — порядок: какую брать первой (обычная раньше идеальной). Пусто — нет.</summary>
    public List<uint> TeleportRunes { get; init; } = new();

    /// <summary>Руны, которые тратит автопуть в дальнем пути (tid), дешёвая первой; пусто — не тратит.</summary>
    public List<uint> WayRunes { get; init; } = new();

    /// <summary>Какие предметы — «Портал в город» (tid), по порядку, в котором тратить; пусто — не знаем.</summary>
    public List<uint> TownScrolls { get; init; } = new();
}

/// <summary>
/// Чему учит NPC: запись справочника вида <see cref="ServiceKind"/>, её номер — в записи NPC на <see cref="NpcService"/>, в ней
/// <see cref="SkillCount"/> мест с номерами скиллов. 0 — не найдено для сервера.
/// </summary>
public sealed class TeacherOffsets
{
    public uint NpcService { get; init; }
    public uint ServiceKind { get; init; }
    public uint Skills { get; init; }
    public uint SkillCount { get; init; }
    /// <summary>Карта учителей каждой ветви после возвышения: десятка статуса перса → номер карты; пусто — не знаем.</summary>
    public Dictionary<int, int> BranchMaps { get; init; } = new();
}

/// <summary>
/// Какие задания принимает NPC: запись справочника вида <see cref="ServiceKind"/>, её номер — в записи NPC (вид <see cref="NpcKind"/>) на
/// <see cref="NpcService"/>, в ней <see cref="QuestCount"/> мест с номерами заданий. 0 — не найдено для сервера.
/// </summary>
public sealed class TurnInOffsets
{
    public uint NpcKind { get; init; }
    public uint NpcService { get; init; }
    public uint ServiceKind { get; init; }
    public uint Quests { get; init; }
    public uint QuestCount { get; init; }
}

/// <summary>
/// Телепорт у NPC: таблица точек игры (массив по <see cref="WaypointSize"/>; адреса указателя и числа — из кода по
/// <see cref="WaypointsFind"/>) и список мастера — запись справочника вида <see cref="ServiceKind"/>, её номер — в записи NPC на
/// <see cref="NpcService"/>. 0 / null — не найдено для сервера.
/// </summary>
public sealed class TeleportOffsets
{
    public Signature? WaypointsFind { get; init; }
    /// <summary>Где в сигнатуре адрес переменной «указатель на массив точек».</summary>
    public uint WaypointsAt { get; init; }
    /// <summary>Где в сигнатуре адрес переменной «число точек».</summary>
    public uint WaypointCountAt { get; init; }
    public uint WaypointSize { get; init; }
    /// <summary>Название (UTF-16, строка в самой записи).</summary>
    public uint WaypointName { get; init; }
    /// <summary>Координаты: x, высота, y (float).</summary>
    public uint WaypointPosition { get; init; }
    /// <summary>Номер карты точки (int, как <see cref="World.MapInfo.Id"/>): координаты — этой карты. 0 — не найдено (карта точки не известна).</summary>
    public uint WaypointMap { get; init; }
    /// <summary>В записи NPC: номер его услуги телепорта (0 — не мастер).</summary>
    public uint NpcService { get; init; }
    /// <summary>Вид записи справочника «услуга телепорта».</summary>
    public uint ServiceKind { get; init; }
    public uint DestinationCount { get; init; }
    public uint Destinations { get; init; }
    public uint DestinationSize { get; init; }
    public uint DestinationFee { get; init; }
    /// <summary>В персе: указатель на открытые точки (номера по 2 байта), следом (+4) — их число. 0 — не найдено.</summary>
    public uint OpenWaypoints { get; init; }
}

/// <summary>
/// Лавка NPC-торговца. Товары — запись справочника вида <see cref="ServiceKind"/> (услуга «продажа»), её номер — в записи NPC на
/// <see cref="NpcService"/>: <see cref="PageCount"/> вкладок по <see cref="PageSize"/> байт с <see cref="Pages"/>, у вкладки
/// название (UTF-16, 8 знаков) на <see cref="PageTitle"/> и <see cref="GoodsCount"/> мест по <see cref="GoodSize"/> байт с
/// <see cref="Goods"/> (+0x0 — tid, 0 — место пустое). Цена покупки — у предметов лавки, которые клиент собирает, когда открыта
/// лавка: [перс + <see cref="HostPacks"/>] — по указателю на вкладку, предметы как в сумке, цена штуки — <see cref="ItemBuyPrice"/>.
/// 0 — не найдено для сервера.
/// </summary>
public sealed class ShopOffsets
{
    public uint NpcService { get; init; }
    /// <summary>В записи NPC — номер его услуги изготовления (запись справочника); 0 — не найдено.</summary>
    public uint NpcMakeService { get; init; }
    public uint ServiceKind { get; init; }
    public uint Pages { get; init; }
    public uint PageCount { get; init; }
    public uint PageSize { get; init; }
    public uint PageTitle { get; init; }
    public uint Goods { get; init; }
    public uint GoodsCount { get; init; }
    public uint GoodSize { get; init; }
    public uint HostPacks { get; init; }
    public uint ItemBuyPrice { get; init; }
    /// <summary>В заголовке вкладки — три числа подряд: какой вклад гильдии и репутация нужны, чтобы покупать с неё; 0 — таких лавок нет.</summary>
    public uint PageNeeds { get; init; }
    /// <summary>У товара за tid — два числа подряд: сколько вклада он стоит, кроме монет; 0 — таких лавок нет.</summary>
    public uint GoodNeeds { get; init; }
    /// <summary>Цена покупки в справочнике по виду записи вещи (кроме экипировки — она в <see cref="GearOffsets"/>); вида нет — цену не знаем.</summary>
    public Dictionary<int, uint> ItemPrices { get; init; } = new();
    /// <summary>1 — сервер покупает из сумки (лавка кнопкой сумки, вдали от NPC): проверено в игре; 0 — продаём у торговца.</summary>
    public uint SellFromBag { get; init; }
    /// <summary>1 — сервер продаёт из сумки (банки, лавка кнопкой сумки): проверено в игре; 0 — покупаем у торговца.</summary>
    public uint BuyFromBag { get; init; }
}

/// <summary>
/// Свойства оружия и брони в справочнике (записи вида <see cref="WeaponKind"/> и <see cref="ArmorKind"/>) — для «лучше ли надетого».
/// Требования подряд по 4 байта: сила, ловкость, интеллект, выносливость. Классы — маска (бит = номер класса). Куда надевается
/// броня — маска мест в записи её подтипа (номер подтипа — <see cref="SubType"/> записи вещи) на <see cref="SubTypeEquipMask"/>;
/// оружие — всегда место 0. Числа «от–до» — два поля подряд. 0 — не найдено для сервера.
/// </summary>
public sealed class GearOffsets
{
    public uint WeaponKind { get; init; }
    public uint ArmorKind { get; init; }
    /// <summary>Тип вещи в записи (у оружия — группа: мечи, луки…; у украшения — ожерелье, пояс, кольцо).</summary>
    public uint MajorType { get; init; }
    public uint SubType { get; init; }
    public uint SubTypeEquipMask { get; init; }
    public uint WeaponRequirements { get; init; }
    public uint WeaponClasses { get; init; }
    public uint WeaponLevel { get; init; }
    /// <summary>Физ. урон: нижний и верхний предел (у оружия — три поля: нижний, верхний «от», верхний «до»; берём первое и третье).</summary>
    public uint WeaponDamage { get; init; }
    public uint WeaponMagicDamage { get; init; }
    /// <summary>Цена покупки у NPC.</summary>
    public uint WeaponShopPrice { get; init; }
    /// <summary>Дальность атаки оружия (float, м): с неё бьёт обычная атака — у лука далеко, у меча рядом.</summary>
    public uint WeaponAttackRange { get; init; }
    public uint ArmorRequirements { get; init; }
    public uint ArmorClasses { get; init; }
    public uint ArmorLevel { get; init; }
    public uint ArmorDefence { get; init; }
    /// <summary>Маг. защиты — 5 пар «от–до» (металл, дерево, вода, огонь, земля).</summary>
    public uint ArmorMagicDefences { get; init; }
    public uint ArmorHp { get; init; }
    public uint ArmorMp { get; init; }
    public uint ArmorShopPrice { get; init; }
    public uint DecorationKind { get; init; }
    public uint DecorationRequirements { get; init; }
    public uint DecorationClasses { get; init; }
    public uint DecorationLevel { get; init; }
    /// <summary>Физ. урон украшения — пара «от–до».</summary>
    public uint DecorationDamage { get; init; }
    public uint DecorationMagicDamage { get; init; }
    public uint DecorationDefence { get; init; }
    /// <summary>Маг. защиты — 5 пар «от–до», как у брони.</summary>
    public uint DecorationMagicDefences { get; init; }
    public uint DecorationDodge { get; init; }
    public uint DecorationShopPrice { get; init; }
    /// <summary>
    /// Как игра обращается с вещью — маска (бит 0x40 — привязывается при надевании); у оружия, брони и украшения — своё место в записи.
    /// </summary>
    public uint WeaponProcType { get; init; }
    public uint ArmorProcType { get; init; }
    public uint DecorationProcType { get; init; }
    /// <summary>Вид записи знака атаки (даёт прибавку к атаке оружия): тип урона и прибавка — смещениями ниже.</summary>
    public uint RuneKind { get; init; }
    /// <summary>Тип урона знака: 0 — физ. атака, 1 — маг. атака.</summary>
    public uint RuneDamageType { get; init; }
    /// <summary>Прибавка знака к атаке.</summary>
    public uint RuneDamage { get; init; }
    /// <summary>Вид записи камня души; его подтип (кого усиливает) лежит там же, где тип вещи (<see cref="MajorType"/>).</summary>
    public uint StoneKind { get; init; }
}

/// <summary>
/// Какую награду задания брать по классу (номера классов — как в игре): виды брони (подтипы записи брони; подтипа нет ни в одном
/// списке — броня для всех), кто какую броню носит, группы оружия класса, тип «кольцо» у украшений, подтипы камней души. Пусто — выбора нет: первая награда.
/// </summary>
public sealed class RewardGearData
{
    public List<uint> HeavyArmor { get; init; } = new();
    public List<uint> LightArmor { get; init; } = new();
    public List<uint> MagicArmor { get; init; } = new();
    public List<int> HeavyClasses { get; init; } = new();
    public List<int> LightClasses { get; init; } = new();
    /// <summary>Носят магическую броню; им же — маг. оружие и кольца на маг. урон.</summary>
    public List<int> MagicClasses { get; init; } = new();
    /// <summary>Класс → группы оружия (тип записи оружия).</summary>
    public Dictionary<int, List<uint>> ClassWeapons { get; init; } = new();
    /// <summary>
    /// Класс → группы оружия, под требования которых вкладываются очки (<see cref="Brain.Develop.StatFloor"/>); класса нет — все его
    /// группы из <see cref="ClassWeapons"/>. Что класс может надеть и взять наградой, не меняет.
    /// </summary>
    public Dictionary<int, List<uint>> StatWeapons { get; init; } = new();
    /// <summary>Тип украшения «кольцо»: у него важен урон, у остальных — защита.</summary>
    public uint Ring { get; init; }
    /// <summary>Камни души: название камня (без уровня), как в настройках заданий → подтип камня в справочнике.</summary>
    public Dictionary<string, uint> Stones { get; init; } = new();
}

/// <summary>
/// Справочник игры в памяти: менеджер = [база + <see cref="Manager"/>], хэш «номер записи → (вид, номер в массиве вида)» —
/// менеджер + <see cref="Table"/>; запись = [[менеджер + <see cref="Records"/>] + вид×4] + номер × [[менеджер + <see cref="RecordSizes"/>] + вид×4].
/// 0 — не найдено для сервера.
/// </summary>
public sealed class ElementDataOffsets
{
    public uint Manager { get; init; }
    public uint Table { get; init; }
    public uint Buckets { get; init; }
    public uint BucketCount { get; init; }
    public uint NodeKind { get; init; }
    public uint NodeSlot { get; init; }
    public uint NodeKey { get; init; }
    public uint Records { get; init; }
    public uint RecordSizes { get; init; }
}

/// <summary>
/// Тип точки для SetDestination (аргумент «type» в args функции workMoveSetDestination): по прямой, как клик по земле, и с высотой.
/// </summary>
public sealed class MoveTypes
{
    /// <summary>По прямой (как клик по земле). У известных клиентов — 0.</summary>
    public uint Direct { get; init; }
    /// <summary>Точка в пространстве (с высотой) — для полёта. 0 — не найдена (в полёте летим только по прямой на своей высоте).</summary>
    public uint Fly { get; init; }
}

/// <summary>
/// Копает ли — по текущей «работе» перса, как сама игра (где нет <see cref="HostOffsets.GatherTarget"/>): работа
/// [[перс + <see cref="HostOffsets.WorkMan"/>] + <see cref="Current"/>] типа <see cref="Gather"/> с байтом <see cref="Flag"/> не 0.
/// <see cref="Current"/> 0 — не так на этом сервере.
/// </summary>
public sealed class GatherWorkOffsets
{
    /// <summary>[менеджер работ + Current] — работа, которая идёт сейчас (0 — никакой).</summary>
    public uint Current { get; init; }
    /// <summary>
    /// Не 0 — работы лежат списком: [менеджер + Current] — массив работ, [менеджер + CurrentCount] — их число, копание — первая
    /// в массиве (так у client.exe PW Classic: свой список у каждого уровня работ).
    /// </summary>
    public uint CurrentCount { get; init; }
    /// <summary>[работа + Type] — её тип.</summary>
    public uint Type { get; init; }
    /// <summary>Тип работы «сбор».</summary>
    public uint Gather { get; init; }
    /// <summary>Байт работы «сбор»: не 0 — идёт копание.</summary>
    public uint Flag { get; init; }
}

/// <summary>Файлы клиента (configs.pck и др.).</summary>
public sealed class GameFilesData
{
    /// <summary>Ключи архивов .pck; нет в профиле — стандартные.</summary>
    public PckFormat Pck { get; init; } = new();
    /// <summary>
    /// Тексты дополнительных свойств вещей: тип свойства (из item_ext_prop.txt) → [фраза клиента, как получить каждое число].
    /// Пусто — не найдено (бот покажет номер свойства и числа).
    /// </summary>
    public Dictionary<int, List<string>> AddonTexts { get; init; } = new();
    /// <summary>
    /// Файл областей мира от папки клиента (<see cref="GameFiles.TownAreas"/>): куда ведёт портал в город. Пусто — на сервере не проверен:
    /// переносов в дальнем пути (<see cref="Brain.PortalJump"/>) нет.
    /// </summary>
    public string TownAreas { get; init; } = "";
}

/// <summary>От базы. Где она сама, бот находит в коде клиента (<see cref="BasePointerSearch"/>) — в профиле её нет.</summary>
public sealed class BaseOffsets
{
    /// <summary>[база + Game] = game.</summary>
    public uint Game { get; init; }
    /// <summary>[база + Session] — объект связи с сервером (в нём SendGameData); this для функций с "this": "session".</summary>
    public uint Session { get; init; }
    /// <summary>[game + GameMessages] — очередь сообщений игры; this для функций с "this": "messages" (плюс thisOffset).</summary>
    public uint GameMessages { get; init; }
}

/// <summary>Персонаж (CECHostPlayer): [game + Struct].</summary>
public sealed class HostOffsets
{
    public uint Struct { get; init; }
    /// <summary>Указатель на ник (UTF-16).</summary>
    public uint NamePointer { get; init; }
    /// <summary>Байт «персонаж кастует».</summary>
    public uint CastFlag { get; init; }
    public uint Wid { get; init; }
    public uint Level { get; init; }
    public uint Hp { get; init; }
    public uint Mp { get; init; }
    public uint MaxHp { get; init; }
    public uint MaxMp { get; init; }
    /// <summary>Бафы и дебафы перса: вектор записей по 18 байт, номер эффекта — первые 2 байта; 0 — не найдено.</summary>
    public uint Buffs { get; init; }
    /// <summary>Опыт на текущем уровне (int). 0 — не найдено.</summary>
    public uint Exp { get; init; }
    /// <summary>Ярость (ци) — int 0…399, 100 — одна капля. 0 — не найдено.</summary>
    public uint Chi { get; init; }
    /// <summary>Максимум ярости (ци) — предел полной шкалы, зависит от культивации. 0 — не найдено.</summary>
    public uint MaxChi { get; init; }
    /// <summary>Класс перса (int, номер как у <see cref="PlayerOffsets.Class"/>). 0 — не найдено.</summary>
    public uint Class { get; init; }
    /// <summary>Деньги перса (int, как внизу сумки). 0 — не найдено.</summary>
    public uint Money { get; init; }
    /// <summary>Свободные очки характеристик (int, «Доступно» в окне характеристик). 0 — не найдено.</summary>
    public uint StatPoints { get; init; }
    /// <summary>Дух (int, «Текущий дух» в окне «Умения»). 0 — не найдено.</summary>
    public uint Spirit { get; init; }
    /// <summary>Статус (ранг, int; строка «Статус» в окне персонажа) — нужен для изучения скиллов. 0 — не найдено.</summary>
    public uint Status { get; init; }
    /// <summary>Характеристики — четыре int подряд: выносливость, интеллект, сила, ловкость (с вещами). 0 — не найдено.</summary>
    public uint Stats { get; init; }
    /// <summary>
    /// Код, который читает таблицу «опыт до следующего уровня» по уровню перса: на месте <see cref="ExpTableAt"/> — адрес X,
    /// нужно на уровне L — [X + L × 4]. null — не найдено для сервера.
    /// </summary>
    public Signature? ExpTableFind { get; init; }
    public uint ExpTableAt { get; init; }
    /// <summary>WID текущей цели.</summary>
    public uint TargetId { get; init; }
    /// <summary>Перезарядка корма пета, мс осталось (0 — можно кормить).</summary>
    public uint PetFoodCooldown { get; init; }
    /// <summary>Перезарядка банок HP (int), мс осталось: 0 — можно пить. 0 в профиле — не найдено.</summary>
    public uint HpPotionCooldown { get; init; }
    /// <summary>Полная перезарядка банок HP (int), мс; 0 — банку HP с захода в игру ещё не пили. 0 в профиле — не найдено.</summary>
    public uint HpPotionCooldownFull { get; init; }
    /// <summary>Перезарядка банок MP (int), мс осталось: 0 — можно пить. 0 в профиле — не найдено.</summary>
    public uint MpPotionCooldown { get; init; }
    /// <summary>Полная перезарядка банок MP (int), мс; 0 — банку MP с захода в игру ещё не пили. 0 в профиле — не найдено.</summary>
    public uint MpPotionCooldownFull { get; init; }
    /// <summary>Счётчик прыжков (int): 0 — на земле, 1 — прыгнул, 2 — двойной прыжок. 0 — не найдено.</summary>
    public uint JumpCount { get; init; }
    /// <summary>Скорость вверх в прыжке (float, м/с): +9 в начале, 0 в верхней точке, дальше минус. 0 — не найдено.</summary>
    public uint JumpSpeed { get; init; }
    /// <summary>Скорость бега (float, м/с), как «Скорость» в окне персонажа. 0 — не найдено.</summary>
    public uint RunSpeed { get; init; }
    /// <summary>Скорость плавания (float, м/с), с бафами (сервер присылает вместе с бегом). 0 — не найдено.</summary>
    public uint SwimSpeed { get; init; }
    /// <summary>Скорость полёта (float, м/с): базовые 5 + обычный полёт полётника (без ускорения). 0 — не найдено.</summary>
    public uint FlySpeed { get; init; }
    /// <summary>Дальность обычной атаки (float, м): итог от сервера — оружие, прибавки скиллов и вещей, тело перса. 0 — не найдено.</summary>
    public uint AttackRange { get; init; }
    /// <summary>Координаты: X, высота, Y — три float подряд.</summary>
    public uint Location { get; init; }
    /// <summary>Указатель на объект скилла, который кастуется сейчас (0 — не кастует); номер — по <see cref="SkillOffsets.Id"/>.</summary>
    public uint CastingSkill { get; init; }
    /// <summary>Id ресурса, который копается: не 0 — идёт копание. Пишется не при каждом копании — главный признак <see cref="ProfileData.GatherWork"/>; 0 в профиле — поле не найдено.</summary>
    public uint GatherTarget { get; init; }
    /// <summary>Полоска копания: сколько мс прошло.</summary>
    public uint GatherElapsed { get; init; }
    /// <summary>Полоска копания: сколько мс всего.</summary>
    public uint GatherTotal { get; init; }
    /// <summary>[перс + WorkMan] — менеджер «работ» (CECHPWorkMan).</summary>
    public uint WorkMan { get; init; }
    /// <summary>[перс + Inventory] — сумка.</summary>
    public uint Inventory { get; init; }
    /// <summary>[перс + Bank] — основная вкладка банка (хранилища); устроена как сумка. 0 — не найдено.</summary>
    public uint Bank { get; init; }
    /// <summary>[перс + Equipment] — надетые вещи (ячейка = место: 0 — оружие…); устроены как сумка. 0 — не найдено.</summary>
    public uint Equipment { get; init; }
    /// <summary>Ячейка полётника в надетых вещах (<see cref="Equipment"/>); null — не найдено (пустое в профиле).</summary>
    public int? FlyerSlot { get; init; }
    /// <summary>[перс + QuestItems] — сумка заданий (предметы заданий); устроена как сумка. 0 — не найдено.</summary>
    public uint QuestItems { get; init; }
    /// <summary>[перс + Quests] — объект заданий персонажа (<see cref="QuestOffsets"/>). 0 — не найдено.</summary>
    public uint Quests { get; init; }
    /// <summary>[перс + Skills] — массив указателей на скиллы.</summary>
    public uint Skills { get; init; }
    public uint SkillsCount { get; init; }
    /// <summary>[перс + PassiveSkills] — массив указателей на пассивные скиллы (объекты — как у <see cref="Skills"/>). 0 — не найдено.</summary>
    public uint PassiveSkills { get; init; }
    public uint PassiveSkillsCount { get; init; }
    /// <summary>[перс + PetManager] — менеджер петов.</summary>
    public uint PetManager { get; init; }
    /// <summary>Где персонаж (int): 0 — на земле, 1 — в воде, 2 — в воздухе (как MOVEENV_* в клиенте). 0 в профиле — не найдено.</summary>
    public uint MoveEnv { get; init; }
    /// <summary>[перс + Sitting] — флаги состояния (int): бит 0x20 — сидит в медитации. 0 в профиле — не найдено.</summary>
    public uint Sitting { get; init; }
    /// <summary>
    /// [перс + ReviveOffer] — «вас воскрешают» (float): ≥ 0 — другой игрок предложил воскрешение (доля опыта, которую снимет смерть),
    /// −1 — нет. 0 в профиле — не найдено.
    /// </summary>
    public uint ReviveOffer { get; init; }
    /// <summary>[перс + TalkNpc] — WID NPC, с которым идёт разговор; 0 — ни с кем. 0 в профиле — не найдено.</summary>
    public uint TalkNpc { get; init; }
}

public sealed class PetManagerOffsets
{
    /// <summary>Номер призванной клетки (с 0), -1 — пета нет.</summary>
    public uint ActiveCage { get; init; }
    /// <summary>Массив указателей на петов по клеткам: [менеджер + Cages + (клетка-1)*4].</summary>
    public uint Cages { get; init; }
    public int CageCount { get; init; }
    /// <summary>WID призванного пета (в списке мобов он с типом 9).</summary>
    public uint ActivePetWid { get; init; }
}

/// <summary>Пет в клетке.</summary>
public sealed class PetOffsets
{
    /// <summary>HP в долях (float 0..1).</summary>
    public uint HpRatio { get; init; }
    /// <summary>Сытость.</summary>
    public uint Hunger { get; init; }
    /// <summary>tid питомца (номер записи в справочнике) — для проверки, что указатель привёл в его запись.</summary>
    public uint Tid { get; init; }
    /// <summary>Указатель на запись питомца в справочнике игры (PET_ESSENCE); 0 — не найдено: название и среда не читаются.</summary>
    public uint Essence { get; init; }
    /// <summary>Название в записи (UTF-16).</summary>
    public uint EssenceName { get; init; }
    /// <summary>Где живёт (int, inhabit_type), см. <see cref="World.Habitats.FromGame"/>.</summary>
    public uint EssenceInhabit { get; init; }
    /// <summary>Уровень (int); 0 — не найдено: HP в единицах не считается.</summary>
    public uint Level { get; init; }
    /// <summary>
    /// Для максимума HP, как в окне пета: (уровень − LevelRequire × HpB + HpC) × HpA. LevelRequire — int, остальное — float.
    /// </summary>
    public uint EssenceLevelRequire { get; init; }
    public uint EssenceHpA { get; init; }
    public uint EssenceHpB { get; init; }
    public uint EssenceHpC { get; init; }
    /// <summary>
    /// Скиллы пета: <see cref="SkillSlots"/> ячеек подряд с шагом <see cref="SkillStep"/>, в начале ячейки — номер скилла (int, 0 —
    /// пусто). 0 в профиле — не найдено: скиллы пета не читаются.
    /// </summary>
    public uint Skills { get; init; }
    public uint SkillSlots { get; init; }
    public uint SkillStep { get; init; }
    /// <summary>В ячейке скилла: уровень (int).</summary>
    public uint SkillLevel { get; init; }
    /// <summary>В ячейке скилла: сколько осталось перезарядки, мс (int).</summary>
    public uint SkillCooldownLeft { get; init; }
    /// <summary>В ячейке скилла: полная перезарядка, мс (int).</summary>
    public uint SkillCooldownFull { get; init; }
}

public sealed class WorldOffsets
{
    /// <summary>[game + World] — мир.</summary>
    public uint World { get; init; }
    /// <summary>Сколько ячеек в хэш-таблице любого списка мира.</summary>
    public int SlotCount { get; init; }
    /// <summary>[ячейка + ObjectInSlot] — объект.</summary>
    public uint ObjectInSlot { get; init; }
    /// <summary>Мобы/NPC/петы.</summary>
    public WorldListOffsets Npcs { get; init; } = new();
    /// <summary>Предметы на земле.</summary>
    public WorldListOffsets GroundItems { get; init; } = new();
    /// <summary>Другие игроки рядом (без нашего персонажа).</summary>
    public WorldListOffsets Players { get; init; } = new();
    /// <summary>На какой карте перс (основной мир, подземелье).</summary>
    public MapOffsets Maps { get; init; } = new();
}

/// <summary>
/// Карта перса: номер в мире и таблица карт игры (хэш-таблица в game: узел +0x0 следующий, +0x4 запись карты, +0x8 номер).
/// 0 — не найдено для сервера: карта всегда основной мир.
/// </summary>
public sealed class MapOffsets
{
    /// <summary>[мир + Id] — номер карты (int).</summary>
    public uint Id { get; init; }
    /// <summary>[game + Table] — массив ячеек таблицы карт.</summary>
    public uint Table { get; init; }
    /// <summary>[game + Slots] — сколько ячеек.</summary>
    public uint Slots { get; init; }
    /// <summary>[запись + Folder] — папка карты в maps (строка ASCII: «world», «a08»).</summary>
    public uint Folder { get; init; }
    /// <summary>[запись + Name] — название (UTF-16: «Зеленый курган»); 0 — не читать.</summary>
    public uint Name { get; init; }
}

/// <summary>Один список мира — хэш-таблица в своём менеджере. У разных списков раскладка менеджера может отличаться.</summary>
public sealed class WorldListOffsets
{
    /// <summary>[мир + Manager] — менеджер; 0 — списка на этом сервере нет.</summary>
    public uint Manager { get; init; }
    /// <summary>[менеджер + SlotArray] — массив ячеек.</summary>
    public uint SlotArray { get; init; }
    /// <summary>[менеджер + Count] — сколько объектов в списке (для самопроверки); 0 — не читать.</summary>
    public uint Count { get; init; }
}

/// <summary>Моб/NPC/пет в мире.</summary>
public sealed class NpcOffsets
{
    public uint Wid { get; init; }
    /// <summary>Вид моба или NPC (tid), как в заданиях и файлах клиента; 0 — не найдено для этого сервера.</summary>
    public uint Tid { get; init; }
    /// <summary>6 моб, 7 NPC, 9 пет.</summary>
    public uint Type { get; init; }
    /// <summary>1 стоит, 2 физ. атака, 3 каст, 4 мёртв, 5 идёт (в боте — <see cref="World.NpcState"/>).</summary>
    public uint State { get; init; }
    /// <summary>Уровень моба (0 — поле не найдено для этого сервера).</summary>
    public uint Level { get; init; }
    /// <summary>Только у выбранной цели.</summary>
    public uint Hp { get; init; }
    /// <summary>Максимум HP — тоже только у выбранной цели. 0 — не найдено (процент HP цели не знаем).</summary>
    public uint MaxHp { get; init; }
    /// <summary>
    /// Расстояние до персонажа, которое держит сама игра (float, по горизонтали). Бот его не читает — считает из координат;
    /// нужно только Probe selftest: сверка «расчёт = память» ловит ошибку в смещении позиции на новом клиенте. 0 — не найдено.
    /// </summary>
    public uint Distance { get; init; }
    /// <summary>WID того, кого бьёт моб; 0 — нейтрален.</summary>
    public uint Target { get; init; }
    /// <summary>
    /// WID того, в кого моб кастует (0 — поля нет). Нужен, если у кастующего <see cref="Target"/> пуст: так у заклинателей
    /// Comeback 1.4.6 — иначе бот не видит, что моб бьёт пета.
    /// </summary>
    public uint CastTarget { get; init; }
    /// <summary>
    /// WID того, кого моб бьёт рукой (0 — поля нет). Нужен, если у бьющего <see cref="Target"/> пуст: так у Comeback 1.4.6 моб,
    /// заагрившийся на перса, пока тот бил другого, — иначе бот не видит, что его бьют.
    /// </summary>
    public uint AttackTarget { get; init; }
    /// <summary>
    /// WID того, на кого идёт пет (0 — поля нет). Читается только у петов, если <see cref="Target"/> пуст: так у client.exe
    /// PW Classic, где общего поля цели нет, а пет по приказу бежит к цели и бьёт — иначе бот не видит, что пет взял цель.
    /// </summary>
    public uint PetTarget { get; init; }
    public uint NamePointer { get; init; }
    public uint Location { get; init; }
    /// <summary>Указатель на запись моба в справочнике игры (MONSTER_ESSENCE, см. <see cref="MonsterEssenceOffsets"/>); 0 — не найден.</summary>
    public uint Essence { get; init; }
    /// <summary>Поле флагов, где <see cref="ReturningFlag"/> — «бросил цель, возвращается (неуязвим)»; 0 — не найдено.</summary>
    public uint Returning { get; init; }
    public uint ReturningFlag { get; init; }
    /// <summary>Что делает модель моба — номер действия (стоит, идёт, бежит, боевая стойка, падает; <see cref="World.NpcPose"/>); 0 — не найдено.</summary>
    public uint Pose { get; init; }
    /// <summary>Эффект моба — надпись под рамкой цели (<see cref="World.MobEffects"/>); 0 — не найдено.</summary>
    public uint Effect { get; init; }
    /// <summary>
    /// Размер модели: три float — половина ширины по X, половина роста, половина ширины по Y (ящик модели без поворота). Из него —
    /// радиус и рост тела NPC (<see cref="World.NpcInfo.Body"/>); 0 — не найдено.
    /// </summary>
    public uint Extents { get; init; }
    /// <summary>Бафы и дебафы моба или пета — как <see cref="HostOffsets.Buffs"/>, только у выделенной цели; 0 — не найдено.</summary>
    public uint Buffs { get; init; }
}

/// <summary>
/// Принятые задания: [перс + <see cref="HostOffsets.Quests"/>] — объект заданий, в нём список принятых (как в окне «Задания»).
/// Запись списка ссылается на запись задания из tasks.data, которую игра держит в памяти: название, цель, кому сдать.
/// Смещения в записи списка не выровнены (поля подряд, без пропусков).
/// </summary>
public sealed class QuestOffsets
{
    /// <summary>[объект заданий + Active] — список принятых: байт +0 — сколько в нём записей.</summary>
    public uint Active { get; init; }
    /// <summary>С какого места списка идут записи.</summary>
    public uint Entries { get; init; }
    public uint EntrySize { get; init; }
    /// <summary>Номер задания (ushort).</summary>
    public uint EntryId { get; init; }
    /// <summary>Байт: номер записи-родителя в списке (0xFF — задание верхнего уровня).</summary>
    public uint EntryParent { get; init; }
    /// <summary>Указатель на запись задания.</summary>
    public uint EntryTemplate { get; init; }
    /// <summary>Сколько убито: ushort на каждого моба из цели, по порядку.</summary>
    public uint EntryKills { get; init; }
    /// <summary>Когда взято (unix-время, секунды) — для остатка времени у заданий с лимитом; 0 — не найдено.</summary>
    public uint EntryTaken { get; init; }

    /// <summary>Номер задания в записи — для проверки, что попали в нужную.</summary>
    public uint Id { get; init; }
    /// <summary>Название (UTF-16, может начинаться с кода цвета «^RRGGBB»).</summary>
    public uint Name { get; init; }
    /// <summary>Тип цели (int): 1 — убить мобов, 2 — собрать предметы, 3 — поговорить с NPC (<see cref="World.QuestGoals"/>).</summary>
    public uint Goal { get; init; }
    /// <summary>Кто даёт задание — tid NPC («Персонаж, дающий задание» в окне); 0 — не найдено.</summary>
    public uint GiverNpc { get; init; }
    /// <summary>Кому сдать — tid NPC (как «Персонаж, дающий награду» в окне); 0 — некому.</summary>
    public uint AwardNpc { get; init; }
    /// <summary>Лимит времени на задание (int, секунды; 0 — без лимита); поле не выровнено. 0 — не найдено.</summary>
    public uint TimeLimit { get; init; }
    /// <summary>Мобы цели: число (int) и указатель на массив записей по <see cref="MonsterSize"/> байт: +0 tid моба, +4 сколько убить.</summary>
    public uint MonsterCount { get; init; }
    public uint Monsters { get; init; }
    public uint MonsterSize { get; init; }
    /// <summary>В записи моба цели: tid предмета, который падает с моба в сумку заданий, и сколько его нужно; 0 — не найдено.</summary>
    public uint MonsterDrop { get; init; }
    public uint MonsterDropNeed { get; init; }
    /// <summary>Предметы цели: число (int) и указатель на массив записей по <see cref="ItemSize"/> байт: +0 tid, +<see cref="ItemNeed"/> сколько.</summary>
    public uint ItemCount { get; init; }
    public uint Items { get; init; }
    public uint ItemSize { get; init; }
    public uint ItemNeed { get; init; }

    /// <summary>
    /// Код, который пишет глобальную переменную с объектом списков заданий; в нём на месте <see cref="AvailableAt"/> — адрес
    /// переменной. null — не найдено для сервера.
    /// </summary>
    public Signature? AvailableFind { get; init; }
    public uint AvailableAt { get; init; }
    /// <summary>[объект + Available] — доступные задания (вкладка «Доступные»): начало, +4 конец массива указателей на записи.</summary>
    public uint Available { get; init; }
    /// <summary>[объект + All] — все задания верхнего уровня: начало, +4 конец массива указателей на записи (из них окно отбирает «Доступные»).</summary>
    public uint All { get; init; }
    /// <summary>В записи задания: уровень персонажа от и до (int, 0 — без границы), байт «уровень — перерождения» (не 0 — такие пропускаем).</summary>
    public uint MinLevel { get; init; }
    public uint MaxLevel { get; init; }
    public uint RebirthLevel { get; init; }
    /// <summary>В записи задания: указатели на первое подзадание и на следующее рядом (0 — нет).</summary>
    public uint FirstChild { get; init; }
    public uint NextSibling { get; init; }
    /// <summary>В записи задания: байт «выполнить одно из подзаданий» — NPC выдаёт подзадание, а не само задание.</summary>
    public uint ChooseOne { get; init; }
    /// <summary>В записи задания: байт «случайное подзадание» — нужно одно из подзаданий, какое — решает сервер.</summary>
    public uint RandOne { get; init; }

    /// <summary>В записи задания: указатель на награду за выполнение (поле не выровнено); 0 — не найдено для сервера.</summary>
    public uint Award { get; init; }
    /// <summary>В награде: сколько вариантов на выбор (int) и указатель на массив вариантов по <see cref="AwardChoiceSize"/> байт.</summary>
    public uint AwardChoiceCount { get; init; }
    public uint AwardChoices { get; init; }
    public uint AwardChoiceSize { get; init; }
    /// <summary>В варианте: сколько предметов (int) и указатель на массив по <see cref="AwardItemSize"/> байт: +0 tid, +<see cref="AwardItemCount"/> сколько.</summary>
    public uint AwardChoiceItemCount { get; init; }
    public uint AwardChoiceItems { get; init; }
    public uint AwardItemSize { get; init; }
    public uint AwardItemCount { get; init; }

    // Карточка задания (World.QuestCard) — поля записи задания; 0 — не найдено для сервера
    /// <summary>Указатель на текст задания (UTF-16, с кодами цвета «^RRGGBB»).</summary>
    public uint Text { get; init; }
    /// <summary>Байт «как сдаётся»: 1 — у NPC (кому сдать), 0 — само, 2 — само с подтверждением.</summary>
    public uint FinishType { get; init; }
    /// <summary>Как часто можно брать (int): 0 — без ограничения, 1 — раз в день, 2 — в неделю, 3 — в месяц, 4 — в год.</summary>
    public uint Frequency { get; init; }
    /// <summary>Ступень культивации, нужная для взятия (int, 0 — любая).</summary>
    public uint NeedPeriod { get; init; }
    /// <summary>Рекомендуемый уровень (int).</summary>
    public uint SuggestedLevel { get; init; }
    /// <summary>Байты: можно отказаться, можно повторить, провал при смерти.</summary>
    public uint CanGiveUp { get; init; }
    public uint CanRedo { get; init; }
    public uint FailOnDeath { get; init; }
    /// <summary>Байты признаков пати: «командное» (зачёт убийств всей пати), «берётся пати» (берёт лидер), «выход из пати — провал».</summary>
    public uint Teamwork { get; init; }
    public uint TakenByParty { get; init; }
    public uint LeaveFails { get; init; }
    /// <summary>Предметы, нужные для взятия: число (int) и указатель на записи как у предметов цели (<see cref="ItemSize"/>, <see cref="ItemNeed"/>).</summary>
    public uint NeedItemCount { get; init; }
    public uint NeedItems { get; init; }
    /// <summary>Предметы, которые игра выдаёт при взятии: число (int) и указатель на такие же записи.</summary>
    public uint GivenItemCount { get; init; }
    public uint GivenItems { get; init; }
    /// <summary>Деньги и репутация, нужные для взятия (int).</summary>
    public uint NeedMoney { get; init; }
    public uint NeedReputation { get; init; }
    /// <summary>Сданные раньше задания, нужные для взятия: число (int) и номера подряд (int, до 20).</summary>
    public uint PreviousCount { get; init; }
    public uint Previous { get; init; }
    /// <summary>Классы, которым можно взять: число (int, 0 — любой) и номера подряд (int, до 12).</summary>
    public uint ClassCount { get; init; }
    public uint Classes { get; init; }
    /// <summary>Цель «собрать»: сколько денег принести (int).</summary>
    public uint MoneyWanted { get; init; }
    /// <summary>Цель «дойти до места»: указатель на зоны (по 6 float: от x, h, y, до x, h, y), их число (int), номер карты (int).</summary>
    public uint Zones { get; init; }
    public uint ZoneCount { get; init; }
    public uint ZoneMap { get; init; }
    /// <summary>Цель «подождать»: секунд (int).</summary>
    public uint WaitTime { get; init; }
    /// <summary>Байт «выдаётся само»: игра сама просит сервер выдать задание, как только его можно взять (без NPC).</summary>
    public uint AutoDeliver { get; init; }
    /// <summary>
    /// Взять можно только в зоне: байт-флаг, номер карты (int), число зон (int) и указатель на зоны (как у <see cref="Zones"/>).
    /// С <see cref="AutoDeliver"/> — задание выдаётся само при входе в зону.
    /// </summary>
    public uint DeliverInZone { get; init; }
    public uint DeliverMap { get; init; }
    public uint DeliverZoneCount { get; init; }
    public uint DeliverZones { get; init; }
    /// <summary>Байт «показывать подсказку»: игра пишет на экран, что задание взято или выполнено.</summary>
    public uint ShowPrompt { get; init; }
    /// <summary>
    /// В награде (<see cref="Award"/>): деньги, опыт, дух, репутация (int). Читаются, только если <see cref="AwardExp"/> не 0: деньги
    /// лежат в самом начале награды (+0).
    /// </summary>
    public uint AwardMoney { get; init; }
    public uint AwardExp { get; init; }
    public uint AwardSpirit { get; init; }
    public uint AwardReputation { get; init; }
    /// <summary>В награде: номер задания (int), которое сервер выдаёт сразу после этого (0 — нет).</summary>
    public uint AwardNextQuest { get; init; }

    /// <summary>
    /// [объект заданий + Done] — сданные задания: ushort сколько, с <see cref="DoneEntries"/> — записи по <see cref="DoneSize"/>
    /// байт: ushort номер, байт пометок на <see cref="DoneFlags"/> (бит 0 — провалено). 0 — не найдено.
    /// </summary>
    public uint Done { get; init; }
    public uint DoneEntries { get; init; }
    public uint DoneSize { get; init; }
    public uint DoneFlags { get; init; }
    /// <summary>
    /// [объект списков + Table] — полная таблица записей заданий: начало, +4 конец массива корзин; узел: +0 следующий,
    /// +<see cref="TableNodeId"/> номер, +<see cref="TableNodeTemplate"/> запись. 0 — не найдено.
    /// </summary>
    public uint Table { get; init; }
    /// <summary>[объект списков + TableCount] — сколько записей в полной таблице (int, счётчик игры). 0 — не найдено: не сверяем.</summary>
    public uint TableCount { get; init; }
    public uint TableNodeId { get; init; }
    public uint TableNodeTemplate { get; init; }
    /// <summary>В записи задания: байт «после сдачи пишется в сданные» (0 у дневных и повторяемых).</summary>
    public uint RecordsDone { get; init; }
    /// <summary>В записи задания: int «сколько предыдущих сдать минимум» (0 — все).</summary>
    public uint LeastPrevious { get; init; }
    /// <summary>В записи задания: int — категория (раздел окна «Задания»: «Основные», «Сюжет»…), 100 и больше; 0 — не найдено.</summary>
    public uint Category { get; init; }
    /// <summary>В записи задания: указатель на запись-родителя (0 у верхнего) — категория подзадания у верхнего; 0 — не найдено.</summary>
    public uint Parent { get; init; }
    /// <summary>
    /// Номера строк в interfaces\ingame.stf: название категории N — <see cref="CategoryNames"/> + N, цвет «^RRGGBB» —
    /// <see cref="CategoryColors"/> + N. 0 — не найдено.
    /// </summary>
    public uint CategoryNames { get; init; }
    public uint CategoryColors { get; init; }
}

/// <summary>
/// Сообщения чата — список, который показывает окно чата (последние ~200). Где он, бот находит по коду клиента
/// (<see cref="CodeDataSearch"/>): [список] — начало массива записей, [список + 4] — конец.
/// </summary>
public sealed class ChatOffsets
{
    /// <summary>Код, который работает со списком; в нём на месте <see cref="At"/> — адрес списка. null — не найдено для сервера.</summary>
    public Signature? Find { get; init; }
    public uint At { get; init; }
    /// <summary>Размер записи о сообщении.</summary>
    public uint EntrySize { get; init; }
    /// <summary>Канал (младший байт).</summary>
    public uint Channel { get; init; }
    /// <summary>Указатель на текст (UTF-16, с кодами цвета «^RRGGBB»).</summary>
    public uint Text { get; init; }
    /// <summary>Номер сообщения: у каждого следующего на 1 больше.</summary>
    public uint Number { get; init; }
    /// <summary>WID отправителя (у системных −1).</summary>
    public uint Sender { get; init; }
    /// <summary>
    /// Фраза игры после смерти персонажа, «%s» — кто убил (игрок или моб), без кодов цвета. Пусто — не знаем.
    /// </summary>
    public string KilledBy { get; init; } = "";
    /// <summary>Фраза игры после гибели пета (кто убил, не пишет). Пусто — не знаем.</summary>
    public string PetDied { get; init; } = "";
    /// <summary>
    /// Номера ошибок сервера про пати — строк configs\server_error.txt клиента: их текст игра пишет в чат, бот — в лог вкладки
    /// (<see cref="World.PartyErrorLog"/>). Пусто — не проверено.
    /// </summary>
    public List<uint> PartyErrors { get; init; } = new();
    /// <summary>Номера каналов, о сообщениях в которых бот может сообщить в Telegram.</summary>
    public ChatChannels Channels { get; init; } = new();
}

/// <summary>Номера каналов чата (<see cref="ChatOffsets.Channel"/>); null — на этом клиенте не проверен (пустое в профиле).</summary>
public sealed class ChatChannels
{
    /// <summary>Общий (вокруг персонажа).</summary>
    public int? Common { get; init; }
    /// <summary>Группа (пати).</summary>
    public int? Group { get; init; }
    /// <summary>Клан.</summary>
    public int? Clan { get; init; }
    /// <summary>Личные сообщения.</summary>
    public int? Private { get; init; }
}

/// <summary>
/// Другой игрок рядом. Уровень, HP и цель игра знает не про всех (у остальных 0) — сервер присылает их не всегда.
/// </summary>
public sealed class PlayerOffsets
{
    public uint Wid { get; init; }
    public uint NamePointer { get; init; }
    public uint Location { get; init; }
    public uint Level { get; init; }
    public uint Hp { get; init; }
    public uint MaxHp { get; init; }
    /// <summary>WID того, кого игрок держит в цели; 0 — никого или неизвестно.</summary>
    public uint Target { get; init; }
    /// <summary>Класс (int, номер как в игре: 0 воин … 5 убийца … 7 жрец, см. <see cref="World.PlayerClasses"/>).</summary>
    public uint Class { get; init; }
    /// <summary>Бафы и дебафы игрока — как <see cref="HostOffsets.Buffs"/>, клиент знает их у участников своей пати; 0 — не найдено.</summary>
    public uint Buffs { get; init; }
}

/// <summary>
/// Пати: [перс + Team] — объект пати (0 — не в пати); в нём WID лидера и массив указателей на участников. Ников в записи
/// участника нет — они в общей таблице «WID → ник» игры (<see cref="NameTable"/>).
/// </summary>
public sealed class PartyOffsets
{
    /// <summary>От персонажа: указатель на объект пати. 0 — не найдено (пати не читаем).</summary>
    public uint Team { get; init; }
    public uint Leader { get; init; }
    /// <summary>Массив указателей на участников и их число.</summary>
    public uint Members { get; init; }
    public uint MemberCount { get; init; }

    public uint MemberWid { get; init; }
    public uint MemberLevel { get; init; }
    public uint MemberHp { get; init; }
    public uint MemberMp { get; init; }
    public uint MemberMaxHp { get; init; }
    public uint MemberMaxMp { get; init; }
    /// <summary>int: 1 — координаты участника известны.</summary>
    public uint MemberHasLocation { get; init; }
    public uint MemberLocation { get; init; }
    /// <summary>Класс (int, номер как у <see cref="PlayerOffsets.Class"/>). 0 — не найдено.</summary>
    public uint MemberClass { get; init; }

    /// <summary>От объекта пати: раздел лута (2 байта, 1 — свободный, 0 — случайный). 0 — не найдено.</summary>
    public uint Loot { get; init; }

    /// <summary>
    /// Код клиента, который кладёт уведомление в список (<see cref="InvitesAt"/>); в нём на этом месте — адрес списков
    /// уведомлений. null — приглашения не читаем.
    /// </summary>
    public Signature? InvitesFind { get; init; }
    public uint InvitesAt { get; init; }
    /// <summary>
    /// От найденного адреса до списка уведомлений нужного вида (системные): список — [начало, конец, …], запись — по
    /// <see cref="InviteEntrySize"/> байт.
    /// </summary>
    public uint InvitesList { get; init; }
    public uint InviteEntrySize { get; init; }
    /// <summary>Указатель на имя вида уведомления (ANSI).</summary>
    public uint InviteType { get; init; }
    /// <summary>Имя вида, которое у приглашения в пати.</summary>
    public string InviteTypeName { get; init; } = "";
    /// <summary>Сколько живёт уведомление, мс.</summary>
    public uint InviteLife { get; init; }
    /// <summary>Когда появилось: GetTickCount клиента.</summary>
    public uint InviteBegan { get; init; }
    /// <summary>WID того, кто зовёт.</summary>
    public uint InviteLeader { get; init; }
    /// <summary>Номер приглашения.</summary>
    public uint InviteId { get; init; }

    /// <summary>От game: таблица ников — начало массива корзин, за ним (+4) его конец. Узел: +0 следующий, WID, указатель на ник.</summary>
    public uint NameTable { get; init; }
    public uint NameNodeWid { get; init; }
    public uint NameNodeName { get; init; }
}

/// <summary>Запись моба в справочнике игры (MONSTER_ESSENCE): нападает ли сам, с какого расстояния, где обитает.</summary>
public sealed class MonsterEssenceOffsets
{
    /// <summary>Нападает сам (int: 1 — агрессивный, 0 — нет).</summary>
    public uint Aggressive { get; init; }
    /// <summary>Радиус агра, м (int): подошли ближе — агрессивный нападает.</summary>
    public uint AggroRadius { get; init; }
    /// <summary>Где обитает (int, inhabit_type — как у питомцев, см. <see cref="World.Habitats.FromGame"/>); 0 — не найдено.</summary>
    public uint Inhabit { get; init; }
}

public sealed class GroundItemOffsets
{
    public uint Id { get; init; }
    public uint Tid { get; init; }
    /// <summary>Байт: 1 предмет, 2 ресурс, 3 монеты. Следующий байт — не вид (у части вещей там 1, всё поле — 0x101).</summary>
    public uint Kind { get; init; }
    /// <summary>
    /// Расстояние до персонажа, которое держит сама игра (float, в 3D — с высотой). Бот его не читает — считает из
    /// координат; нужно только Probe selftest (сверка «расчёт = память»). 0 — не найдено.
    /// </summary>
    public uint Distance { get; init; }
    public uint NamePointer { get; init; }
    public uint Location { get; init; }
}

/// <summary>
/// Запись ресурса в справочнике игры (MINE_ESSENCE из elements.data): указатель на название у предмета на земле
/// ведёт внутрь неё, запись = [название] − <see cref="NameInRecord"/>. Size = 0 — не найдено для сервера.
/// </summary>
public sealed class MineEssenceOffsets
{
    public uint NameInRecord { get; init; }
    /// <summary>Сколько байт записи читать.</summary>
    public uint Size { get; init; }
    /// <summary>tid ресурса — для проверки, что попали в нужную запись.</summary>
    public uint Id { get; init; }
    /// <summary>Чем копать (tid инструмента), 0 — без инструмента.</summary>
    public uint Tool { get; init; }
    /// <summary>Что даёт: ячейки {tid, вероятность float}.</summary>
    public uint Materials { get; init; }
    public int MaterialSlots { get; init; }
    /// <summary>Сколько за копку: {число, вероятность float} × 2.</summary>
    public uint Amounts { get; init; }
    /// <summary>Нужен взятый квест (его номер), 0 — не нужен.</summary>
    public uint Quest { get; init; }
    /// <summary>С какого уровня персонажа копается (int). 0 в профиле — поле не найдено, уровень не проверяем.</summary>
    public uint LevelRequired { get; init; }
    /// <summary>Номер списка справочника с ресурсами (вид записи у <see cref="World.ElementRecords.Find"/>); 0 — не найдено.</summary>
    public uint Kind { get; init; }
}

/// <summary>
/// Запись предмета с типом в справочнике игры (WEAPON_ESSENCE, MATERIAL_ESSENCE, PROJECTILE_ESSENCE… из elements.data):
/// указатель на название у предмета на земле ведёт внутрь неё, запись = [название] − <see cref="NameInRecord"/>.
/// </summary>
public sealed class ItemEssenceOffsets
{
    public uint NameInRecord { get; init; }
    /// <summary>tid предмета — для проверки, что раскладка та: у записи другого вида здесь чужое число.</summary>
    public uint Id { get; init; }
    /// <summary>Тип («Мечи», «Восстанавливает ЖС», «Стрела») — по нему группа лута.</summary>
    public uint Type { get; init; }
}

/// <summary>Группа лута: все предметы типов <see cref="Types"/> и с tid из <see cref="Tids"/> под одним названием в списке лута.</summary>
public sealed class LootGroup
{
    public string Name { get; init; } = "";
    public List<uint> Types { get; init; } = new();
    /// <summary>Предметы списком tid — когда в их записи нет типа (корм пета).</summary>
    public List<uint> Tids { get; init; } = new();
}

public sealed class InventoryOffsets
{
    public uint Items { get; init; }
    public uint Size { get; init; }
    public uint ItemCategory { get; init; }
    public uint ItemTid { get; init; }
    public uint ItemCount { get; init; }
    /// <summary>Сколько всего влезает в стопку (0 — поле не найдено).</summary>
    public uint ItemMaxCount { get; init; }
    /// <summary>Цена продажи одной штуки в лавке (0 — поле не найдено).</summary>
    public uint ItemPrice { get; init; }
    /// <summary>Прочность вещи — текущая и наибольшая, в сотых (в игре 46/66 — здесь 4600/6600); 0 — поле не найдено.</summary>
    public uint ItemDurability { get; init; }
    public uint ItemMaxDurability { get; init; }
    /// <summary>Флаги вещи и бит «не чинится» в них (клиент пропускает такую вещь в «Починить все»); 0 — не найдено.</summary>
    public uint ItemFlags { get; init; }
    public uint FlagNoRepair { get; init; }
    /// <summary>Куда надевается (маска мест, 8 байт): не 0 — это вещь, у неё прочность, ячейки и свойства; 0 — поле не найдено.</summary>
    public uint ItemEquipMask { get; init; }
    /// <summary>Ячейки под камни: указатель на массив tid (по 4 байта, 0 — пустая) и их число.</summary>
    public uint ItemSockets { get; init; }
    public uint ItemSocketCount { get; init; }
    /// <summary>Дополнительные свойства: указатель на массив записей и их число; в записи — номер свойства (+0), сколько чисел, числа.</summary>
    public uint ItemAddons { get; init; }
    public uint ItemAddonCount { get; init; }
    /// <summary>Имя создателя вещи: указатель на строку UTF-16 (пустая — создателя нет); 0 — поле не найдено.</summary>
    public uint ItemMaker { get; init; }
    public uint AddonSize { get; init; }
    public uint AddonParamCount { get; init; }
    public uint AddonParams { get; init; }
    /// <summary>Описание (шаблон) банки и большинства предметов.</summary>
    public uint ItemEssence { get; init; }
    /// <summary>Описание корма пета (у него другой класс предмета).</summary>
    public uint FoodEssence { get; init; }
    public int CategoryPotion { get; init; }
    public int CategoryPetFood { get; init; }
    /// <summary>Категория яйца питомца; 0 — не найдено.</summary>
    public uint CategoryPetEgg { get; init; }
    /// <summary>Сколько байт предмета просматривать в поисках указателя на его описание (0 — названий и групп у предметов нет).</summary>
    public uint EssenceSearch { get; init; }
    /// <summary>Где название в описании без типа (tid +0, название сразу за ним).</summary>
    public uint PlainName { get; init; }
}

/// <summary>Описание банки.</summary>
public sealed class PotionOffsets
{
    /// <summary>Вид записи банки в справочнике игры (товар лавки — банка); 0 — не знаем, банки в лавках не видны.</summary>
    public uint Kind { get; init; }
    public uint RequiredLevel { get; init; }
    public uint Hp { get; init; }
    public uint HpSeconds { get; init; }
    public uint Mp { get; init; }
    public uint MpSeconds { get; init; }
}

/// <summary>Описание корма (+0 — tid корма).</summary>
public sealed class PetFoodOffsets
{
    public uint Loyalty { get; init; }
    /// <summary>Название (UTF-16); 0 — не читаем.</summary>
    public uint Name { get; init; }
}

/// <summary>Объект скилла.</summary>
public sealed class SkillOffsets
{
    public uint Id { get; init; }
    public uint Level { get; init; }
    /// <summary>Сколько мс перезарядки осталось (0 — готов).</summary>
    public uint CooldownLeft { get; init; }
    public uint CooldownFull { get; init; }
    /// <summary>Младший бит — «на перезарядке».</summary>
    public uint Flags { get; init; }

    /// <summary>Где искать дальность и стоимость скилла (описание); <see cref="SkillRangeOffsets.Element"/> 0 — не найдено.</summary>
    public SkillRangeOffsets Range { get; init; } = new();

    /// <summary>Что нужно для изучения уровня скилла — методы таблицы описания; <see cref="SkillLearnOffsets.Level"/> 0 — не найдено.</summary>
    public SkillLearnOffsets Learn { get; init; } = new();
}

/// <summary>
/// Описание скилла (stub): объект скилла + <see cref="Element"/> → ElementSkill, его + <see cref="Stub"/> → описание.
/// В описании — дальность (<see cref="World.SkillRangeReader"/>), стоимость в ярости и мане.
/// </summary>
/// <summary>
/// Места методов в таблице описания скилла: что нужно для изучения уровня N (дух, уровень перса, книга — tid, деньги). Метод — «вернуть
/// 0» или «число из таблицы по уровню» (<see cref="World.SkillNeedReader"/>). 0 — не найдено.
/// </summary>
public sealed class SkillLearnOffsets
{
    public uint Spirit { get; init; }
    public uint Level { get; init; }
    public uint Book { get; init; }
    public uint Money { get; init; }

    /// <summary>Наибольший уровень скилла — поле самого описания (от его начала, не метод).</summary>
    public uint MaxLevel { get; init; }

    /// <summary>Класс скилла (как у перса: 0 воин … ) — поле самого описания; по нему бот знает все скиллы класса.</summary>
    public uint Class { get; init; }

    /// <summary>Требуемый статус перса (int) — поле самого описания.</summary>
    public uint Status { get; init; }

    /// <summary>Предыдущие скиллы — поле самого описания: начало и конец массива пар (номер, уровень) по 8 байт. 0 — не найдено.</summary>
    public uint Previous { get; init; }
}

public sealed class SkillRangeOffsets
{
    /// <summary>Описание: стоимость в ярости (int); 0 — не требует.</summary>
    public uint ChiCost { get; init; }

    /// <summary>Описание: в каких обликах скилл работает, байт (1 человек, 2 облик класса, 4 чужое превращение, 3 — первые два).</summary>
    public uint Forms { get; init; }

    /// <summary>Таблица описания [stub]: функция стоимости маны (float; обычно A × уровень + B).</summary>
    public uint ManaCostFunction { get; init; }

    /// <summary>Таблица описания [stub]: функция времени атаки, мс (int).</summary>
    public uint AttackTimeFunction { get; init; }

    /// <summary>Объект скилла → ElementSkill.</summary>
    public uint Element { get; init; }

    /// <summary>ElementSkill → описание скилла (stub).</summary>
    public uint Stub { get; init; }

    /// <summary>Описание: тип скилла, байт (1 атака, 3 проклятие, 8, остальные).</summary>
    public uint Kind { get; init; }

    /// <summary>Описание: вид дальности, байт (2 и 5 — на себя).</summary>
    public uint RangeKind { get; init; }

    /// <summary>Описание: флаг пересчёта дальности атаки, байт (не 0 — не знаем, как считать).</summary>
    public uint Scaled { get; init; }

    /// <summary>Таблица описания: смещение функции дальности.</summary>
    public uint Function { get; init; }
}

/// <summary>
/// Удары, которые игра сейчас показывает (менеджер атак мира): кто, кого, сколько урона. Узел списка: +0x0 следующий; у цели
/// первое поле — WID. <see cref="Manager"/> 0 — не найдено.
/// </summary>
public sealed class AttackOffsets
{
    /// <summary>[мир + Manager] — менеджер атак.</summary>
    public uint Manager { get; init; }
    /// <summary>[менеджер + Head] — первый узел списка ударов.</summary>
    public uint Head { get; init; }
    /// <summary>Удар в узле — с этого смещения; дальше смещения от него.</summary>
    public uint Event { get; init; }
    /// <summary>Сколько мс удар уже в списке.</summary>
    public uint Lived { get; init; }
    /// <summary>WID того, кто бьёт.</summary>
    public uint Attacker { get; init; }
    /// <summary>Скилл; 0 — обычная атака.</summary>
    public uint Skill { get; init; }
    /// <summary>Адрес массива целей.</summary>
    public uint Targets { get; init; }
    public uint TargetCount { get; init; }
    /// <summary>Сколько байт одна цель в массиве.</summary>
    public uint TargetSize { get; init; }
    /// <summary>В цели: флаги удара.</summary>
    public uint TargetFlags { get; init; }
    /// <summary>В цели: урон.</summary>
    public uint TargetDamage { get; init; }
}

/// <summary>
/// Карта пришедшего с сервера кода: приёмник серверных команд античита (1.4.6 — 0x4B9300) регистрирует каждый блок в
/// std::map, ключ — слово из пакета, значение — исполняемый буфер. Карта живёт до конца сеанса, поэтому бот её только
/// читает (Probe code): что сервер прислал и когда. <see cref="MapHead"/> 0 — не проверено на этом клиенте.
/// </summary>
public sealed class ServerCodeOffsets
{
    /// <summary>
    /// Смещение головы карты от начала модуля (как rva у функций — у клиента ASLR): VA − база образа (0x400000).
    /// Найти в новом билде: приёмник — по прологу 55 8B EC 83 E4 F8 83 EC 14 53 56 8B 75 0C 57 83 FE 02 0F 82
    /// (1.4.6 — 0x4B9300), он берёт критическую секцию по 0xCF1A20 и зовёт 0x4B8CC0; поиск по ключу (0x4BA140) и
    /// вставка (0x4B9FF0) работают с одним и тем же ecx — это и есть голова (в 1.4.6 VA 0xCF1A3C).
    /// </summary>
    public uint MapHead { get; init; }
    /// <summary>Ключ от этого и выше — свои команды клиента (0xFFEA = 65514), ниже — присланные сервером.</summary>
    public uint OwnKeyMin { get; init; }
    /// <summary>Сколько байт кода читать из каждой записи (потом ищем в них строки).</summary>
    public uint CodeBytes { get; init; }
}

/// <summary>ID скиллов класса (пока друид).</summary>
public sealed class ClassSkills
{
    public int HealPet { get; init; }
    public int RevivePet { get; init; }
    public int DefaultAttack { get; init; }
    /// <summary>«Городской портал» — телепорт в город. 0 — не найдено.</summary>
    public int TownPortal { get; init; }
    public List<int> NotAttack { get; init; } = new();

    /// <summary>
    /// Лечащие скиллы (одна цель) — строки лечения пати по умолчанию, по порядку: какой скилл и при HP участника ниже скольких
    /// процентов. Пусто — не знаем: лечение пати — только строками, которые игрок задал сам.
    /// </summary>
    public List<HealDefault> Heal { get; init; } = new();

    /// <summary>Скиллы воскрешения игрока (цель — труп участника пати). Пусто — не знаем: воскрешать нечем.</summary>
    public List<int> Revive { get; init; } = new();

    /// <summary>Облики классов (тигр, лиса). Пусто — не знаем: бафы об облике не думают.</summary>
    public List<FormSkills> Forms { get; init; } = new();
}

/// <summary>Облик класса: свой значок и скиллы, которыми в него входят и из него выходят, сильные первыми.</summary>
public sealed class FormSkills
{
    public int Icon { get; init; }
    public List<int> Skills { get; init; } = new();
}

/// <summary>Строка лечения по умолчанию: скилл <see cref="Skill"/> — тому, у кого HP ниже <see cref="Below"/> %.</summary>
public sealed class HealDefault
{
    public int Skill { get; init; }
    public int Below { get; init; }
}

public enum CallingConvention
{
    /// <summary>Пакеты серверу c2s_SendCmd*: аргументы в стеке, стек чистит вызывающий.</summary>
    Cdecl,
    /// <summary>Методы объектов клиента: this в ecx.</summary>
    Thiscall,
    /// <summary>Аргументы в стеке, стек чистит сама функция (ret N). Так собраны функции Comeback 1.4.6.</summary>
    Stdcall,
}

public sealed class GameFunction
{
    /// <summary>Смещение от начала модуля (адрес в IDA/x32dbg = 0x400000 + Rva).</summary>
    public uint Rva { get; init; }
    /// <summary>Начало функции. Не совпало по адресу — ищем по всему коду; не нашли — не вызываем.</summary>
    public Signature? Signature { get; init; }
    public CallingConvention Convention { get; init; }
    /// <summary>Откуда взять this у thiscall: host — персонаж, session — связь с сервером (бот находит их сам, свежими на каждом вызове).</summary>
    public FunctionThis This { get; init; }
    /// <summary>Метод объекта, вложенного в персонаж или связь: this = (персонаж или связь) + сдвиг. Обычно 0.</summary>
    public uint ThisOffset { get; init; }
    /// <summary>
    /// Аргументы по порядку: имена значений, которые даёт бот («wid», «data», у workStart — «work»…), или числа («0», «0xFFFFFFFF»).
    /// Нет в профиле — порядок по умолчанию (как у PW Classic 1.3.6), см. методы GameCaller.
    /// </summary>
    public List<string>? Args { get; init; }
    /// <summary>Аргументы в регистрах: «ecx»/«edx» → имя значения или число (как в Args).</summary>
    public Dictionary<string, string>? Registers { get; init; }
}

public enum FunctionThis
{
    None,
    /// <summary>Персонаж: [[[модуль + база] + game] + host.struct].</summary>
    Host,
    /// <summary>Объект связи с сервером: [[модуль + база] + base.session].</summary>
    Session,
    /// <summary>Окно разговора с NPC (CDlgNPC): см. <see cref="UiOffsets"/>.</summary>
    NpcDialog,
    /// <summary>Окно лавки (CDlgShop): см. <see cref="UiOffsets"/>.</summary>
    ShopDialog,
    /// <summary>Окно «Умения» (CDlgSkillAction): см. <see cref="UiOffsets"/>.</summary>
    SkillDialog,
    /// <summary>Окна мира (CECGameUIMan): [менеджеры + inGame], см. <see cref="UiOffsets"/>.</summary>
    GameUi,
    /// <summary>Объект заданий персонажа: [перс + host.quests].</summary>
    Quests,
    /// <summary>Очередь сообщений игры: [game + base.gameMessages].</summary>
    Messages,
}

/// <summary>Имена функций в профиле.</summary>
public static class GameFunctions
{
    public const string SelectTarget = "selectTarget";
    public const string Unselect = "unselect";
    public const string NormalAttack = "normalAttack";
    public const string UseItem = "useItem";
    public const string OpenRemotePanel = "openRemotePanel";
    public const string NpcHello = "npcHello";
    public const string PrivateChat = "privateChat";
    public const string AddChatMessage = "addChatMessage";
    public const string NpcOpenStorage = "npcOpenStorage";
    public const string NpcReturnTask = "npcReturnTask";
    public const string NpcAcceptTask = "npcAcceptTask";
    public const string QuestCheck = "questCheck";
    public const string PostMessage = "postMessage";
    public const string BagMove = "bagMove";
    public const string BankExchange = "bankExchange";
    public const string BankPutCount = "bankPutCount";
    public const string SendPacket = "sendPacket";
    public const string RepairItem = "repairItem";
    public const string NpcDialogClose = "npcDialogClose";
    public const string NpcDialogChoose = "npcDialogChoose";
    public const string ShopDialogClose = "shopDialogClose";
    public const string SkillDialogShow = "skillDialogShow";
    public const string ReviveInTown = "reviveInTown";
    public const string CastSkill = "castSkill";
    public const string CancelAction = "cancelAction";
    public const string SummonPet = "summonPet";
    public const string RecallPet = "recallPet";
    public const string PetCtrl = "petCtrl";
    public const string HostApplySkill = "hostApplySkill";
    public const string HostPickupObject = "hostPickupObject";
    public const string HostFly = "hostFly";
    public const string WorkCreate = "workCreate";
    public const string WorkMoveSetDestination = "workMoveSetDestination";
    public const string WorkStart = "workStart";
    public const string WorkTraceTarget = "workTraceTarget";
    public const string WorkTraceSetTarget = "workTraceSetTarget";
    public const string UiSetText = "uiSetText";
    public const string LoginConfirm = "loginConfirm";
    public const string SelectRole = "selectRole";
    public const string SelectPlay = "selectPlay";
    public const string AgreementAccept = "agreementAccept";
    public const string DialogCommand = "dialogCommand";
}
