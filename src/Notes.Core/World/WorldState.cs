using System;
using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.World;

/// <summary>Координаты в мире: X, высота, Y (как лежат в памяти).</summary>
public readonly record struct Position(float X, float Height, float Y)
{
    public float DistanceTo(Position other)
    {
        var dx = X - other.X;
        var dh = Height - other.Height;
        var dy = Y - other.Y;
        return (float)Math.Sqrt(dx * dx + dh * dh + dy * dy);
    }

    /// <summary>Расстояние по земле (без высоты): мобы на склоне не «выпадают» из радиуса.</summary>
    public float HorizontalDistanceTo(Position other)
    {
        var dx = X - other.X;
        var dy = Y - other.Y;
        return (float)Math.Sqrt(dx * dx + dy * dy);
    }

    public bool IsFinite => !float.IsNaN(X) && !float.IsInfinity(X) && !float.IsNaN(Height) && !float.IsInfinity(Height) && !float.IsNaN(Y) && !float.IsInfinity(Y);

    public override string ToString() => $"({X:0.0}; {Y:0.0}; h {Height:0.0})";
}

/// <summary>
/// Где объект относительно персонажа. Считается из позиций (<see cref="Between"/>), а не берётся из памяти: число в памяти
/// игры у моба — по горизонтали, у предмета на земле — в 3D, а расчёт одинаков для всех и совпадает с памятью до сотых.
/// </summary>
/// <param name="Horizontal">По земле, м.</param>
/// <param name="Vertical">Высота объекта минус высота персонажа, м: плюс — объект выше, минус — ниже.</param>
public readonly record struct Offset(float Horizontal, float Vertical)
{
    /// <summary>С какой разницы по высоте её стоит показывать: «12 м (выше 30 м)».</summary>
    private const float NotableHeight = 5f;

    /// <summary>Кратчайшее, с высотой: √(по земле² + по высоте²).</summary>
    public float Direct => (float)Math.Sqrt(Horizontal * Horizontal + Vertical * Vertical);

    /// <summary>
    /// Как близко по земле надо встать, чтобы объект был в <paramref name="distance"/> по прямой (на этой разнице высот); выше
    /// (ниже) дистанции — 0: только встать под ним (над ним).
    /// </summary>
    public float FlatWithin(float distance) => (float)Math.Sqrt(Math.Max(0, distance * distance - Vertical * Vertical));

    /// <summary>
    /// Пешком ближе не подойти: по прямой, с высотой, не дальше <paramref name="distance"/>; объект выше (ниже) дистанции — уже
    /// стоим под ним (над ним), ближе <paramref name="under"/> по земле — высоту пешком не набрать.
    /// </summary>
    public bool WithinOnFoot(float distance, float under) => Horizontal <= Math.Max(FlatWithin(distance), under);

    /// <summary>Где <paramref name="target"/> относительно <paramref name="origin"/> (персонажа).</summary>
    public static Offset Between(Position origin, Position target) => new(origin.HorizontalDistanceTo(target), target.Height - origin.Height);

    /// <summary>«12,0 м» — по земле; заметная разница по высоте — «12,0 м (выше 30 м)».</summary>
    public override string ToString()
        => Math.Abs(Vertical) < NotableHeight
            ? $"{Horizontal:0.0} м"
            : $"{Horizontal:0.0} м ({(Vertical > 0 ? "выше" : "ниже")} {Math.Abs(Vertical):0} м)";
}

/// <summary>
/// Всё, на чём бот принимает решения, прочитанное одним проходом. Неизменяемый: читается целиком, потом передаётся мозгу.
/// Расстояния до мобов и предметов (<see cref="NpcInfo.Offset"/>, <see cref="GroundItem.Offset"/>) — от персонажа в этом
/// снимке: привязывает их только сборка снимка (этот конструктор), поэтому они не расходятся с позициями.
/// <see cref="Time"/> — когда прочитан, всемирное время (UTC); в местное — только для показа.
/// </summary>
public sealed record WorldState(
    DateTime Time,
    TimeSpan ReadDuration,
    HostState Host,
    IReadOnlyList<NpcInfo> Npcs,
    IReadOnlyList<GroundItem> GroundItems,
    IReadOnlyList<InventoryItem> Inventory,
    IReadOnlyList<SkillInfo> Skills,
    PetState? Pet)
{
    /// <summary>Мобы, NPC и петы — с расстояниями от персонажа в этом снимке.</summary>
    public IReadOnlyList<NpcInfo> Npcs { get; init; } = Npcs.Select(n => n with { Origin = Host.Position }).ToList();

    /// <summary>Предметы и ресурсы на земле — с расстояниями от персонажа в этом снимке.</summary>
    public IReadOnlyList<GroundItem> GroundItems { get; init; } = GroundItems.Select(i => i with { Origin = Host.Position }).ToList();

    private readonly IReadOnlyList<PlayerInfo> _players = [];

    /// <summary>Другие игроки рядом — с расстояниями от персонажа в этом снимке; пусто — нет или на этом сервере не найдены.</summary>
    public IReadOnlyList<PlayerInfo> Players
    {
        get => _players;
        init => _players = value.Select(p => p with { Origin = Host.Position }).ToList();
    }

    /// <summary>Сколько объектов в списках по данным самой игры (для самопроверки: прочитали всё ли); null — поле не найдено.</summary>
    public int? NpcCountInGame { get; init; }
    public int? GroundItemCountInGame { get; init; }
    public int? PlayerCountInGame { get; init; }

    public NpcInfo? Target => Host.TargetWid == 0 ? null : Npcs.FirstOrDefault(n => n.Wid == Host.TargetWid);

    /// <summary>
    /// Номера бафов и дебафов цели (как в configs\buff_str.txt). Клиент знает их только у выделенной цели, моба или пета;
    /// null — неизвестно: цели нет, в цели игрок или место бафов на этом сервере не найдено.
    /// </summary>
    public IReadOnlyList<int>? TargetBuffs { get; init; }

    /// <summary>Номера бафов и дебафов перса (как в configs\buff_str.txt); null — неизвестно: место бафов на этом сервере не найдено.</summary>
    public IReadOnlyList<int>? MyBuffs { get; init; }

    public IEnumerable<NpcInfo> Mobs => Npcs.Where(n => n.Kind == NpcKind.Mob);

    /// <summary>
    /// Кого можно взять в цель кликом: живые мобы, NPC и чужие петы. Свой пет — нет: он всегда рядом, и «ближайшей целью»
    /// всегда был бы он. Игроков (<see cref="Players"/>) здесь нет.
    /// </summary>
    public IEnumerable<NpcInfo> Targetable
        => Npcs.Where(n => (n.Kind is NpcKind.Mob or NpcKind.Npc or NpcKind.Pet) && !n.IsDead && n.Wid != Pet?.ActiveWid);

    /// <summary>
    /// Моб напал на перса или пета: жив, не возвращается (возвращающийся неуязвим и уже не наш, хотя цель может ещё
    /// показывать нас) и его цель — мы. Цель толкует <see cref="NpcTracker"/>: держит её за мобом между ударами, снимает
    /// застрявшую после отагра (<see cref="NpcInfo.Aggro"/>).
    /// Что моб делает сейчас (бьёт, стоит, бежит за убегающим), не важно.
    /// </summary>
    public bool AttacksUs(NpcInfo mob)
        => !mob.IsDead && !mob.Returning && mob.TargetWid != 0 && (mob.TargetWid == Host.Wid || mob.TargetWid == Pet?.ActiveWid);

    /// <summary>
    /// Пет бьёт моба: моб у него в цели, и пет не стоит (бьёт, кастует или бежит к нему). Цель у пета после боя остаётся, а
    /// возродившийся моб бывает с тем же WID — стоящий пет с такой целью не дерётся. Состояние не найдено для сервера — верим цели.
    /// </summary>
    public bool PetFights(uint mobWid)
        => Pet is { IsSummoned: true } pet && Npcs.FirstOrDefault(n => n.Wid == pet.ActiveWid) is { } p
           && p.TargetWid == mobWid && p.State != NpcState.Standing;

    public SkillInfo? Skill(int id) => Skills.FirstOrDefault(s => s.Id == id);

    /// <summary>
    /// Пассивные скиллы перса (<see cref="SkillInfo.Passive"/>): нажать их нельзя, поэтому их нет в <see cref="Skills"/>. Пусто — нет
    /// или на этом сервере не найдены.
    /// </summary>
    public IReadOnlyList<SkillInfo> PassiveSkills { get; init; } = [];

    /// <summary>Выученный скилл с этим номером — активный или пассивный; null — не выучен (или пассивные на сервере не найдены).</summary>
    public SkillInfo? LearnedSkill(int id) => Skill(id) ?? PassiveSkills.FirstOrDefault(s => s.Id == id);

    /// <summary>
    /// Чего не хватает персу на скилл: «мало ярости: 30 из 100», «мало маны: 12 из 41». null — всего хватает, скилла нет или
    /// стоимость не знаем (тогда решит игра).
    /// </summary>
    public string? SkillShortage(int id) => Skill(id) is { } skill ? SkillShortage(skill) : null;

    /// <inheritdoc cref="SkillShortage(int)"/>
    public string? SkillShortage(SkillInfo skill)
        => skill.ChiCost is > 0 and { } chi && Host.Chi is { } have && have < chi ? $"мало ярости: {have} из {chi}"
            : skill.ManaCost is > 0 and { } mana && Host.Mp < mana ? $"мало маны: {Host.Mp} из {Math.Ceiling(mana):0}"
            : null;

    /// <summary>
    /// Окно разговора с NPC (Win_NPC) показано: разговор или задание-сообщение (его игра показывает в том же окне без NPC
    /// рядом). null — на этом сервере окно не найдено.
    /// </summary>
    public bool? NpcDialogOpen { get; init; }

    /// <summary>WID NPC, с которым идёт разговор (0 — ни с кем); null — на этом сервере не читаем: скиллы учат и без учителя.</summary>
    public uint? TalkNpc { get; init; }

    /// <summary>Почему сейчас не просить выучить скилл: разговор не с тем, кто ему учит. null — можно.</summary>
    public string? WhyNotLearn(int skill)
        => TalkNpc is not { } wid || wid != 0 && Npcs.Any(n => n.Wid == wid && n.Teaches?.Contains(skill) == true) ? null
            : $"на этом сервере скиллы учат только у учителя: сначала заговорите с тем, кто учит скиллу {skill}";

    /// <summary>
    /// Текст и варианты ответа открытого окна разговора с NPC; null — окно закрыто или на этом сервере его содержимое не найдено.
    /// </summary>
    public NpcTalk? NpcTalk { get; init; }

    /// <summary>
    /// Окно «Умения» (Win_SkillAction) показано: на Comeback скилл учится только при нём (иначе сервер — «Служба недоступна»).
    /// null — на этом сервере окно не найдено.
    /// </summary>
    public bool? SkillDialogOpen { get; init; }

    /// <summary>Сообщения окна чата, старые первыми; пусто — нет или на этом сервере не найдены.</summary>
    public IReadOnlyList<ChatMessage> Chat { get; init; } = [];

    /// <summary>Пати персонажа (сам он — тоже в списке); не в пати или на этом сервере не найдена — <see cref="PartyInfo.None"/>.</summary>
    public PartyInfo Party { get; init; } = PartyInfo.None;

    /// <summary>Удары, которые игра сейчас показывает; пусто — нет или на этом сервере не найдены.</summary>
    public IReadOnlyList<AttackEvent> Attacks { get; init; } = [];

    /// <summary>Карта перса (основной мир, подземелье); null — не знаем (не найдено для сервера): считаем основным миром.</summary>
    public MapInfo? Map { get; init; }

    /// <summary>Папка карты в maps клиента: «world», «a08».</summary>
    public string MapFolder => Map?.Folder ?? MapInfo.MainWorld;

    /// <summary>Сколько ячеек в сумке (0 — неизвестно).</summary>
    public int InventorySlots { get; init; }

    /// <summary>Все точки телепорта игры (номер, название, где); пусто — таблица не найдена для сервера.</summary>
    public IReadOnlyList<TeleportPoint> Waypoints { get; init; } = [];

    /// <summary>Номера точек телепорта (<see cref="TeleportPoint.Id"/>), открытых у перса; null — не знаем (не найдено для сервера).</summary>
    public IReadOnlyCollection<int>? OpenWaypoints { get; init; }

    /// <summary>Руны переноса в сумке — в порядке профиля (обычная раньше идеальной); пусто — нет или не найдены для сервера.</summary>
    public IReadOnlyList<InventoryItem> TeleportRunes { get; init; } = [];

    /// <summary>Руны для автопути в сумке (<c>packets.wayRunes</c> профиля, дешёвая первой); пусто — нет или сервер не проверен.</summary>
    public IReadOnlyList<InventoryItem> WayRunes { get; init; } = [];

    /// <summary>«Портал в город» в сумке (<c>packets.townScrolls</c> профиля, по порядку); нет или сервер не проверен — пусто.</summary>
    public IReadOnlyList<InventoryItem> TownScrolls { get; init; } = [];

    /// <summary>
    /// Основная вкладка банка. null — не читали (не просили, см. <see cref="WorldRequests"/>, или банка в профиле нет); пусто при
    /// <see cref="BankSlots"/> = 0 — клиент ещё не получил банк от сервера (его открывают первый раз за вход).
    /// </summary>
    public IReadOnlyList<InventoryItem>? Bank { get; init; }

    /// <summary>Сколько ячеек в основной вкладке банка (0 — неизвестно).</summary>
    public int BankSlots { get; init; }

    /// <summary>
    /// Принятые задания, как в окне «Задания» (родитель раньше подзаданий). null — не читали (не просили, см.
    /// <see cref="WorldRequests"/>, или заданий в профиле нет).
    /// </summary>
    public IReadOnlyList<QuestInfo>? Quests { get; init; }

    /// <summary>
    /// Сданные задания (дневные и повторяемые игра сюда не пишет), читаются вместе с <see cref="Quests"/>; null — не читали или
    /// на этом сервере не найдены.
    /// </summary>
    public IReadOnlyList<QuestDone>? QuestsDone { get; init; }

    /// <summary>
    /// Доступные задания — сохранённый список игры без уже сданных (бывает устаревшим: <see cref="WorldReader.ReadAvailableQuests"/>),
    /// читаются вместе с <see cref="Quests"/>; null — не читали или не найдены.
    /// </summary>
    public IReadOnlyList<QuestInfo>? AvailableQuests { get; init; }

    /// <summary>
    /// Кандидаты в «Доступные»: задания верхнего уровня, подходящие по уровню персонажа, по порядку окна. Что из них можно взять
    /// сейчас, решает проверка игры (<see cref="Actions.IGameActions.QuestChecks"/>) — так окно и строит «Доступные». Читаются
    /// вместе с <see cref="Quests"/>; null — не читали или не найдены.
    /// </summary>
    public IReadOnlyList<QuestInfo>? QuestCandidates { get; init; }

    /// <summary>Сумка заданий (предметы для заданий — не в обычной сумке); читается вместе с <see cref="Quests"/>; null — не читали.</summary>
    public IReadOnlyList<InventoryItem>? QuestItems { get; init; }

    /// <summary>Сколько предметов <paramref name="tid"/> в сумке заданий.</summary>
    public int QuestItemCount(uint tid) => QuestItems?.Where(i => i.Tid == tid).Sum(i => i.Count) ?? 0;

    /// <summary>Сколько есть предмета цели задания: что знает игра (Done) или сумка заданий плюс обычная сумка.</summary>
    public int QuestItemHave(QuestTarget item) => item.Done ?? QuestItemCount(item.Tid) + Inventory.Where(b => b.Tid == item.Tid).Sum(b => b.Count);

    /// <summary>Надетые вещи (ячейка — место: 0 — оружие…); пусто — ничего не надето или на этом сервере не найдены.</summary>
    public IReadOnlyList<InventoryItem> Equipment { get; init; } = [];

    /// <summary>Дальность атаки надетого оружия, м (с неё бьёт обычная атака: лук — далеко, меч — рядом); null — оружия нет или на этом сервере не найдено.</summary>
    public float? WeaponRange { get; init; }

    /// <summary>Дальность обычной атаки от сервера, м: оружие, прибавки (пассивка лучника, бафы, вещи) и тело перса; null — не найдено.</summary>
    public float? AttackRange { get; init; }

    /// <summary>Надет полётник: можно взлетать. null — не знаем (ячейка или надетые вещи не найдены для этого сервера).</summary>
    public bool? HasFlyer { get; init; }

    /// <summary>Есть надетая поношенная вещь, которую можно починить.</summary>
    public bool NeedsRepair => Equipment.Any(i => i.NeedsRepair);

    /// <summary>Все ячейки сумки заняты.</summary>
    public bool BagFull => InventorySlots > 0 && Inventory.Count >= InventorySlots;

    /// <summary>
    /// Влезет ли предмет с земли: монеты — всегда (идут в кошелёк); сумка не полна — да;
    /// полна — только если такой же предмет уже лежит неполной стопкой. Ресурс при полной сумке — если всё, что он может дать
    /// (по справочнику игры), ляжет в начатые стопки целиком, даже самая большая копка.
    /// </summary>
    public bool FitsInBag(GroundItem item)
    {
        if (item.Kind == GroundItemKind.Money || !BagFull)
            return true;
        if (item.Kind != GroundItemKind.Resource)
            return RoomInStacks(item.Tid) > 0;
        return item.Mine is { Yields.Count: > 0 } mine && mine.Yields.All(y => RoomInStacks(y.Key) >= y.Value);
    }

    private int RoomInStacks(uint tid)
        => Inventory.Where(i => i.Tid == tid && i.MaxCount > 0).Sum(i => Math.Max(0, i.MaxCount - i.Count));
}

/// <summary>Карта: номер в игре, папка в maps клиента («world», «a08»), название («Зеленый курган»; null — не прочитано).</summary>
public sealed record MapInfo(int Id, string Folder, string? Name)
{
    /// <summary>Папка основного мира.</summary>
    public const string MainWorld = "world";

    public override string ToString() => Name is { Length: > 0 } name ? $"{name} ({Folder})" : Folder;
}

public sealed record HostState(
    uint Address,
    uint Wid,
    string Name,
    int Level,
    int Hp,
    int MaxHp,
    int Mp,
    /// <summary>null — смещение ещё не найдено для этого сервера.</summary>
    int? MaxMp,
    Position Position,
    uint TargetWid,
    bool IsCasting,
    /// <summary>Сколько мс осталось до конца перезарядки корма пета (0 — можно кормить или поле не найдено).</summary>
    int PetFoodCooldownMs)
{
    /// <summary>Какой скилл кастуется: 0 — никакой; null — поле не найдено для этого сервера (знаем только «кастует»).</summary>
    public int? CastingSkillId { get; init; }

    /// <summary>Полоска копания; null — поля не найдены для этого сервера.</summary>
    public GatherProgress? Gather { get; init; }

    /// <summary>Персонаж в воздухе (на полётнике); null — поле не найдено для этого сервера.</summary>
    public bool? Flying { get; init; }

    /// <summary>Персонаж в воде; null — поле не найдено для этого сервера.</summary>
    public bool? InWater { get; init; }

    /// <summary>Персонаж сидит в медитации; null — поле не найдено для этого сервера.</summary>
    public bool? Sitting { get; init; }

    /// <summary>
    /// Мёртвого воскрешают: другой игрок прочитал воскрешение, можно принять (кнопка «Принять» окна смерти); null — поле не найдено
    /// для этого сервера.
    /// </summary>
    public bool? ReviveOffered { get; init; }

    /// <summary>Опыт на текущем уровне; null — поле не найдено для этого сервера.</summary>
    public int? Exp { get; init; }

    /// <summary>Ярость (100 — одна капля); null — поле не найдено для этого сервера.</summary>
    public int? Chi { get; init; }

    /// <summary>Сколько опыта нужно до следующего уровня (как в окне персонажа); null — таблица не найдена для этого сервера.</summary>
    public int? ExpToLevel { get; init; }

    /// <summary>Опыт в процентах от нужного до уровня (может быть больше 100 и меньше 0); null — опыт или таблица неизвестны.</summary>
    /// <summary>Деньги перса; null — поле не найдено для этого сервера.</summary>
    public int? Money { get; init; }

    /// <summary>Свободные очки характеристик; null — поле не найдено для этого сервера.</summary>
    public int? StatPoints { get; init; }

    /// <summary>Дух (на него учат скиллы); null — поле не найдено для этого сервера.</summary>
    public int? Spirit { get; init; }

    /// <summary>Статус (ранг: 0–9 общие, 20/22 и 30 — ветки) — для изучения скиллов; null — поле не найдено для этого сервера.</summary>
    public int? Status { get; init; }

    /// <summary>Характеристики (с вещами); null — поле не найдено для этого сервера.</summary>
    public HostStats? Stats { get; init; }

    /// <summary>Класс, номер как в игре (<see cref="PlayerClasses"/>); null — поле не найдено для этого сервера.</summary>
    public int? Class { get; init; }

    /// <summary>Сколько раз прыгнул, пока в воздухе: 0 — на земле, 1 — прыжок, 2 — двойной; null — поле не найдено для этого сервера.</summary>
    public int? Jumps { get; init; }

    /// <summary>Скорость вверх в прыжке, м/с (0 — верхняя точка, минус — падает); null — поле не найдено для этого сервера.</summary>
    public float? JumpSpeed { get; init; }

    /// <summary>Скорость бега, м/с (с вещами и бафами); null — поле не найдено для этого сервера.</summary>
    public float? RunSpeed { get; init; }

    /// <summary>Скорость плавания, м/с (с бафами); null — поле не найдено для этого сервера.</summary>
    public float? SwimSpeed { get; init; }

    /// <summary>Скорость полёта, м/с (с полётником); null — поле не найдено для этого сервера.</summary>
    public float? FlySpeed { get; init; }

    /// <summary>
    /// Сколько мс осталось до конца перезарядки банок HP (0 — можно пить); null — поле не найдено для этого сервера.
    /// У банок HP и MP перезарядки свои: банка MP на откате HP пьётся.
    /// </summary>
    public int? HpPotionCooldownMs { get; init; }

    /// <summary>Полная перезарядка банок HP, мс (0 — с захода в игру банку HP не пили); null — поле не найдено для этого сервера.</summary>
    public int? HpPotionCooldownFullMs { get; init; }

    /// <summary>Сколько мс осталось до конца перезарядки банок MP (0 — можно пить); null — поле не найдено для этого сервера.</summary>
    public int? MpPotionCooldownMs { get; init; }

    /// <summary>Полная перезарядка банок MP, мс (0 — с захода в игру банку MP не пили); null — поле не найдено для этого сервера.</summary>
    public int? MpPotionCooldownFullMs { get; init; }

    public double? ExpPercent => Exp is { } exp && ExpToLevel is > 0 and { } need ? exp * 100.0 / need : null;

    public int HpPercent => MaxHp > 0 ? Hp * 100 / MaxHp : 0;

    /// <summary>null — максимум MP неизвестен (поле не найдено для сервера).</summary>
    public int? MpPercent => MaxMp > 0 ? Mp * 100 / MaxMp : null;
    public bool IsDead => Hp <= 0;
}

/// <summary>Полоска копания ресурса. После конца или срыва <see cref="ElapsedMs"/> и <see cref="TotalMs"/> остаются последними.</summary>
public sealed record GatherProgress(bool Active, int ElapsedMs, int TotalMs)
{
    /// <summary>Полоска дошла до конца (с запасом на кадр).</summary>
    public bool Finished => TotalMs > 0 && ElapsedMs >= TotalMs - 300;
}

public enum NpcKind
{
    Other = 0,
    Mob = 6,
    Npc = 7,
    Pet = 9,
}

/// <summary>Что делает моб — поле состояния в памяти игры (числа те же, что у клиента).</summary>
public enum NpcState
{
    /// <summary>0 — поле не найдено для сервера; так же и незнакомое число.</summary>
    Unknown = 0,
    Standing = 1,
    Attacking = 2,
    Casting = 3,
    Dead = 4,
    Moving = 5,
}

/// <summary>
/// Что делает модель моба — номер действия в памяти игры. Боевая стойка и бег у живого моба — только в бою: стойка встаёт
/// в момент агра, раньше бега, цели и первого удара. С кем бой — не говорит.
/// </summary>
public enum NpcPose
{
    /// <summary>Поле не найдено для сервера или незнакомое число.</summary>
    Unknown,
    Standing,
    Walking,
    Running,
    /// <summary>Боевая стойка.</summary>
    Fighting,
    /// <summary>Падает — умирает (у трупа потом бывает и боевая стойка).</summary>
    Falling,
}

/// <summary>Почему считаем, что моб напал на перса или пета (<see cref="NpcInfo.Aggro"/>).</summary>
public enum AggroSign
{
    None,
    /// <summary>Его цель — мы: общее поле цели моба.</summary>
    Target,
    /// <summary>Бьёт или кастует в нас — цель действия.</summary>
    Action,
    /// <summary>Его удар по нам в списке ударов игры.</summary>
    Hit,
    /// <summary>Подтверждения сейчас нет, держим прежнее: стоит между ударами, цель мигнула.</summary>
    Held,
}

public static class NpcStates
{
    /// <summary>Номер действия модели в памяти игры → <see cref="NpcPose"/>.</summary>
    public static NpcPose Pose(uint action) => action switch
    {
        0 or 1 => NpcPose.Standing,
        4 => NpcPose.Walking,
        7 => NpcPose.Running,
        8 => NpcPose.Falling,
        13 => NpcPose.Fighting,
        _ => NpcPose.Unknown,
    };

    /// <summary>Для людей (окно, Probe): «стоит», «бьёт»…; null — незнакомое состояние.</summary>
    public static string? Text(this NpcState state) => state switch
    {
        NpcState.Standing => "стоит",
        NpcState.Attacking => "бьёт",
        NpcState.Casting => "кастует",
        NpcState.Dead => "мёртв",
        NpcState.Moving => "идёт",
        _ => null,
    };
}

/// <summary>
/// Другой игрок рядом. Уровень, HP и цель игра знает не про всех — у остальных 0.
/// </summary>
public sealed record PlayerInfo(uint Address, uint Wid, string Name, Position Position)
{
    /// <summary>Откуда считается <see cref="Offset"/> — где персонаж в этом снимке. Ставит только сборка снимка.</summary>
    internal Position Origin { get; init; }

    /// <summary>Где игрок относительно персонажа.</summary>
    public Offset Offset => Offset.Between(Origin, Position);

    /// <summary>0 — неизвестен.</summary>
    public int Level { get; init; }

    /// <summary>0 — неизвестно.</summary>
    public int Hp { get; init; }
    public int MaxHp { get; init; }

    /// <summary>Кого держит в цели (WID); 0 — никого или неизвестно.</summary>
    public uint TargetWid { get; init; }

    /// <summary>Класс, номер как в игре (<see cref="PlayerClasses"/>); null — поле не найдено для сервера.</summary>
    public int? Class { get; init; }

    /// <summary>
    /// Номера бафов и дебафов (как <see cref="WorldState.MyBuffs"/>) — только у участников своей пати; null — неизвестно: не в пати, не
    /// прочитались или на этом сервере не найдены. Пусто — ещё не «бафов нет»: у вернувшегося в видимость список пуст, пока его не выделить
    /// (<see cref="Brain.MateBuff.Unsure"/>).
    /// </summary>
    public IReadOnlyList<int>? Buffs { get; init; }

    /// <summary>Убийца: умеет уходить в инвиз — пока он невидим, игра его не показывает вовсе.</summary>
    public bool IsAssassin => Class == PlayerClasses.Assassin;
}

public sealed record NpcInfo(
    uint Address,
    uint Wid,
    NpcKind Kind,
    NpcState State,
    /// <summary>Кого бьёт (WID перса или пета); 0 — никого.</summary>
    uint TargetWid,
    Position Position,
    string Name,
    /// <summary>Игра знает HP только у выбранной цели; у остальных 0.</summary>
    int Hp)
{
    /// <summary>Откуда считается <see cref="Offset"/> — где персонаж в этом снимке. Ставит только сборка снимка.</summary>
    internal Position Origin { get; init; }

    /// <summary>Где моб относительно персонажа. Из позиции: <c>with { Position = … }</c> его тоже пересчитает.</summary>
    public Offset Offset => Offset.Between(Origin, Position);

    /// <summary>Уровень; 0 — неизвестен (поле не найдено для сервера).</summary>
    public int Level { get; init; }

    /// <summary>Максимум HP — как и HP, только у выбранной цели; 0 — неизвестен.</summary>
    public int MaxHp { get; init; }

    /// <summary>HP в процентах; 0 — максимум неизвестен.</summary>
    public int HpPercent => MaxHp > 0 ? Hp * 100 / MaxHp : 0;

    /// <summary>Вид (tid), как в заданиях и файлах клиента; 0 — неизвестен (поле не найдено для сервера).</summary>
    public int Tid { get; init; }

    /// <summary>Нападает сам (агрессивный); null — неизвестно (запись моба не найдена для сервера).</summary>
    public bool? Aggressive { get; init; }

    /// <summary>С какого расстояния агрессивный нападает, м; 0 — неизвестно.</summary>
    public int AggroRadius { get; init; }

    /// <summary>Где обитает (земля, вода, воздух — бывает несколько); null — неизвестно (поле не найдено для сервера).</summary>
    public Habitat? Habitat { get; init; }

    /// <summary>Мастер телепортации: куда ведёт (строки его списка); null — не мастер или не найдено для сервера.</summary>
    public IReadOnlyList<TeleportPoint>? Teleports { get; init; }

    /// <summary>Торговец: товары его лавки (без цен — см. <see cref="ShopReader.WithPrices"/>); null — не торгует или не найдено для сервера.</summary>
    public IReadOnlyList<ShopGood>? Shop { get; init; }

    /// <summary>Учитель: номера скиллов, которым учит; null — не учит или не найдено для сервера.</summary>
    public IReadOnlyList<int>? Teaches { get; init; }

    /// <summary>Живёт здесь (по справочнику); неизвестно — false.</summary>
    public bool Lives(Habitat where) => Habitat is { } h && (h & where) != 0;

    /// <summary>
    /// Бросил цель и возвращается на место — неуязвим и не нападает (false и там, где поле не найдено). Цель (<see cref="TargetWid"/>)
    /// при этом может ещё показывать нас.
    /// </summary>
    public bool Returning { get; init; }

    /// <summary>Что делает модель: стоит, идёт, бежит, боевая стойка; <see cref="NpcPose.Unknown"/> — поле не найдено для сервера.</summary>
    public NpcPose Pose { get; init; }

    /// <summary>Эффект моба — надпись под рамкой цели (<see cref="MobEffects"/>): «Усиленная атака», «Берсерк»; 0 — нет или неизвестно.</summary>
    public int Effect { get; init; }

    /// <summary>Название эффекта (<see cref="MobEffects.Name"/>); null — эффекта нет.</summary>
    public string? EffectName => MobEffects.Name(Effect);

    /// <summary>Размер тела по модели: радиус и рост; null — неизвестен (поле не найдено для сервера или модель ещё не загрузилась).</summary>
    public NpcBody? Body { get; init; }

    /// <summary>
    /// Почему цель (<see cref="TargetWid"/>) — перс или пет: что это подтвердило; ставит <see cref="NpcTracker"/>.
    /// <see cref="AggroSign.None"/> — цель не наша или моб не толковали (снимок прямо из читателя).
    /// </summary>
    public AggroSign Aggro { get; init; }

    /// <summary>Боевая стойка или бег: моб в бою (с кем — не говорит).</summary>
    public bool InCombatPose => !IsDead && Pose is NpcPose.Fighting or NpcPose.Running;

    public bool IsDead => State == NpcState.Dead;
}

/// <summary>
/// Тело моба или NPC по ящику его модели: <see cref="Radius"/> — круг на земле, в который ящик помещается при любом повороте,
/// <see cref="Height"/> — рост от ног, м.
/// </summary>
public readonly record struct NpcBody(float Radius, float Height)
{
    /// <summary>Больше этого полуширина или полурост — не ящик модели, а мусор в памяти (модель не загрузилась), м.</summary>
    private const float Largest = 50f;

    /// <summary>
    /// Из половин ящика модели (по X, рост, по Y): радиус — половина диагонали ящика по земле, рост — две половины. Ящик не
    /// повёрнут вместе с моделью, поэтому круг берёт его углы. Нули, отрицательные и огромные числа — null.
    /// </summary>
    public static NpcBody? FromExtents(float x, float height, float y)
        => Good(x) && Good(height) && Good(y) ? new NpcBody((float)Math.Sqrt(x * x + y * y), 2 * height) : null;

    private static bool Good(float half) => half > 0 && half <= Largest;
}

public enum GroundItemKind
{
    Unknown = 0,
    Item = 1,
    /// <summary>Ресурс — копается, не подбирается.</summary>
    Resource = 2,
    Money = 3,
}

public sealed record GroundItem(uint Address, uint Id, uint Tid, GroundItemKind Kind, Position Position, string Name)
{
    /// <summary>Откуда считается <see cref="Offset"/> — где персонаж в этом снимке. Ставит только сборка снимка.</summary>
    internal Position Origin { get; init; }

    /// <summary>Где предмет относительно персонажа. Из позиции: <c>with { Position = … }</c> его тоже пересчитает.</summary>
    public Offset Offset => Offset.Between(Origin, Position);

    /// <summary>Для ресурса — его запись в справочнике игры; null — не ресурс или запись не найдена для сервера.</summary>
    public MineInfo? Mine { get; init; }

    /// <summary>Группа лута из профиля («Оружие», «Корм пета») по типу или tid предмета; null — не из групп.</summary>
    public string? Group { get; init; }

    /// <summary>
    /// «Нересурс»: копается, но не киркой или только по квесту (трупы, ящики, печати). Бот копает его, только если название
    /// явно в списке, — и тогда без условий. В точки ресурсов не попадает, в окне виден только в выборе «рядом».
    /// </summary>
    public bool Special { get; init; }
}

/// <summary>Ресурс по справочнику игры: чем копать (0 — ничем), нужен ли квест (0 — нет), что даёт: tid → самое большее за копку.</summary>
public sealed record MineInfo(uint Tool, uint Quest, IReadOnlyDictionary<uint, int> Yields)
{
    /// <summary>С какого уровня персонажа копается (0 — любой или неизвестно); раньше игра отвечает «недостаточно высокий уровень».</summary>
    public int LevelRequired { get; init; }
}

public sealed record InventoryItem(int Slot, uint Tid, int Category, int Count, PotionInfo? Potion, int? FoodLoyalty)
{
    /// <summary>Максимум в стопке (0 — неизвестно).</summary>
    public int MaxCount { get; init; }

    /// <summary>Цена продажи одной штуки в лавке, как её шлёт клиент (0 — неизвестно).</summary>
    public int Price { get; init; }

    /// <summary>Прочность надетой вещи, текущая и наибольшая, в сотых, как в памяти (в игре 46/66 — здесь 4600/6600); 0/0 — нет или неизвестно.</summary>
    public int Durability { get; init; }
    public int MaxDurability { get; init; }

    /// <summary>Вещь не чинится (клиент пропускает её в «Починить все»).</summary>
    public bool NoRepair { get; init; }

    /// <summary>Ячейки вещи под камни: tid камня, 0 — пустая; пусто — ячеек нет или это не вещь.</summary>
    public IReadOnlyList<uint> Sockets { get; init; } = [];

    /// <summary>Дополнительные свойства вещи (в подсказке: «Магическая атака +29»); пусто — нет или это не вещь.</summary>
    public IReadOnlyList<ItemAddon> Addons { get; init; } = [];

    /// <summary>Надевается (оружие, броня, украшение, полётник): у предмета есть места экипировки.</summary>
    public bool Wearable { get; init; }

    /// <summary>Имя создателя вещи (в подсказке: «Изготовлено: …»); null — создателя нет или не читается.</summary>
    public string? Maker { get; init; }

    /// <summary>Надетая вещь поношена и её можно починить.</summary>
    public bool NeedsRepair => !NoRepair && MaxDurability > 0 && Durability < MaxDurability;

    /// <summary>Название из справочника игры (null — неизвестно).</summary>
    public string? Name { get; init; }

    /// <summary>Группа лута («Предметы ДК», «Банки»); null — не из группы или неизвестно.</summary>
    public string? Group { get; init; }

    public bool IsPetFood => FoodLoyalty is not null;

    /// <summary>Яйцо питомца: из него дрессировщик выводит питомца в клетку.</summary>
    public bool IsPetEgg { get; init; }
}

/// <summary>Дополнительное свойство вещи: номер свойства в справочнике игры и его числа (как хранит клиент).</summary>
public sealed record ItemAddon(int Id, IReadOnlyList<int> Params);

public sealed record PotionInfo(int RequiredLevel, int Hp, int HpSeconds, int Mp, int MpSeconds);

/// <summary>Принятое задание, как в окне «Задания».</summary>
/// <param name="ParentId">Номер задания-родителя (в окне — строка выше), 0 — задание верхнего уровня.</param>
/// <param name="Goal">Тип цели, см. <see cref="QuestGoals"/>.</param>
/// <param name="AwardNpc">Кому сдать — tid NPC; 0 — некому.</param>
public sealed record QuestInfo(int Id, string Name, int ParentId, int Goal, uint AwardNpc, IReadOnlyList<QuestTarget> Monsters,
    IReadOnlyList<QuestTarget> Items)
{
    /// <summary>Кто даёт задание — tid NPC; 0 — неизвестно.</summary>
    public uint GiverNpc { get; init; }

    /// <summary>
    /// Задание «выполнить одно из подзаданий»: NPC выдаёт не его, а одно из <see cref="Options"/> (взять само — отказ). Пусто —
    /// обычное задание (берётся само, подзадания игра выдаёт по порядку).
    /// </summary>
    public IReadOnlyList<QuestInfo> Options { get; init; } = [];

    /// <summary>
    /// Награда на выбор: варианты по порядку окна сдачи (номер с 0 — для сдачи), в каждом — предметы. Пусто — выбора нет; null — не
    /// знаем (на этом сервере не найдено).
    /// </summary>
    public IReadOnlyList<IReadOnlyList<RewardItem>>? RewardChoices { get; init; }

    /// <summary>Лимит времени, секунды; 0 — без лимита (или на сервере не найдено). Не успел — задание пропадает (провалено).</summary>
    public int TimeLimit { get; init; }

    /// <summary>Лимит времени у задания или у одного из его подзаданий (самый короткий) — видно ещё до взятия; 0 — нет.</summary>
    public int TimeLimitInside { get; init; }

    /// <summary>Когда взято (у принятых); null — неизвестно.</summary>
    public DateTimeOffset? TakenAt { get; init; }

    /// <summary>Сколько секунд осталось к моменту <paramref name="now"/>; null — лимита нет или не знаем, когда взято.</summary>
    public int? SecondsLeft(DateTimeOffset now) =>
        TimeLimit > 0 && TakenAt is { } taken ? Math.Max(0, TimeLimit - (int)(now - taken).TotalSeconds) : null;
}

/// <summary>Предмет награды за задание: tid и сколько.</summary>
public sealed record RewardItem(uint Tid, int Count);

/// <summary>Кого убить или что собрать: tid, сколько нужно и сколько уже (у предметов null — считать по сумке).</summary>
public sealed record QuestTarget(uint Tid, int Need, int? Done)
{
    /// <summary>У моба цели: предмет, который с него падает в сумку заданий (0 — нет: цель — число убийств), и сколько его нужно.</summary>
    public uint DropItem { get; init; }
    public int DropNeed { get; init; }
}

/// <summary>Типы цели задания (номера — как в клиенте).</summary>
public static class QuestGoals
{
    /// <summary>Своей цели нет — задание из подзаданий (в окне у него ветка ниже).</summary>
    public const int Parts = 0;
    public const int Kill = 1;
    public const int Collect = 2;
    public const int Talk = 3;
    /// <summary>Дойти до места: зоны — в карточке задания (<see cref="QuestCard.Zones"/>).</summary>
    public const int Reach = 4;
    /// <summary>
    /// Подождать (секунды — <see cref="QuestCard.WaitSeconds"/>); 0 секунд — выполняется сразу при взятии: награда приходит, в
    /// журнал не попадает.
    /// </summary>
    public const int Instant = 5;

    public static string Text(int goal) => goal switch
    {
        Parts => "подзадания",
        Kill => "убить",
        Collect => "собрать",
        Talk => "поговорить с NPC",
        Reach => "дойти до места",
        Instant => "подождать (0 с — сразу при взятии)",
        6 => "ответить на вопрос",
        7 => "мини-игра",
        8 => "охранять NPC",
        9 => "проводить NPC до места",
        10 => "событие (общий счётчик)",
        11 => "уйти из места",
        12 => "найти клад",
        13 => "убить игроков",
        14 => "превратиться",
        15 => "достичь уровня",
        16 => "выполнить действие",
        _ => $"тип {goal}",
    };
}


/// <summary>
/// Удар (обычная атака или скилл по цели), который игра сейчас показывает: от ответа сервера до попадания, 0,4…2 с. Один удар
/// виден в нескольких снимках подряд — новые выделяет <see cref="AttackTracker"/>.
/// </summary>
/// <param name="Node">Узел списка в памяти игры: после удара игра отдаёт его следующему.</param>
/// <param name="LivedMs">Сколько мс удар уже в списке.</param>
/// <param name="Skill">Скилл; 0 — обычная атака.</param>
public sealed record AttackEvent(uint Node, int LivedMs, uint AttackerWid, int Skill, IReadOnlyList<AttackHit> Hits)
{
    /// <summary>Название скилла из файлов игры; null — обычная атака или название не прочитано.</summary>
    public string? SkillName { get; init; }
}

/// <summary>Что досталось одной цели удара: урон, как его показывает игра (0 и меньше — без урона), и флаги удара.</summary>
public sealed record AttackHit(uint TargetWid, int Damage, uint Flags);

public sealed record SkillInfo(int Id, int Level, int CooldownLeftMs, int CooldownFullMs, uint Flags, string? Name)
{
    public bool IsReady => CooldownLeftMs == 0;

    /// <summary>Дальность, как в подсказке скилла, м; null — скилл на себя, не знаем или на этом сервере не найдено.</summary>
    public float? Range { get; init; }

    /// <summary>Сколько ярости тратит (100 — одна капля, 0 — не тратит); null — не знаем или на этом сервере не найдено.</summary>
    public int? ChiCost { get; init; }

    /// <summary>Сколько маны тратит; null — не знаем (код функции маны незнакомый) или на этом сервере не найдено.</summary>
    public float? ManaCost { get; init; }

    /// <summary>В каких обликах работает: 1 — человек, 2 — облик своего класса (тигр, лиса), 4 — чужое превращение; null — не знаем.</summary>
    public int? Forms { get; init; }

    /// <summary>Работает в человеке, а в тигре и лисе — нет.</summary>
    public bool HumanOnly => Forms is { } forms && (forms & 3) == 1;

    /// <summary>Тип скилла из библиотеки скиллов клиента; <see cref="SkillKind.Unknown"/> — не знаем.</summary>
    public SkillKind Kind { get; init; }

    /// <summary>Пассивный: действует сам, нажать нельзя (в окне «Умения» — «Пассивные»), лежит в <see cref="WorldState.PassiveSkills"/>.</summary>
    public bool Passive { get; init; }
}

/// <summary>Тип скилла, как его знает игра (поле описания скилла в elementskill*.dll; другие числа — пассивные, предметные и т. п.).</summary>
public enum SkillKind : byte
{
    Unknown = 0,
    /// <summary>Атака: бьёт цель.</summary>
    Attack = 1,
    /// <summary>Бафф: на себя или своего.</summary>
    Bless = 2,
    /// <summary>Проклятие (дебафф) на цель.</summary>
    Curse = 3,
    /// <summary>Бафф пета на себя: «Прочная шкура» (1.4.6).</summary>
    PetBless = 10,
}

public static class SkillKinds
{
    /// <summary>
    /// Бьёт врага (атака или проклятие): жать на моба. Остальное игра у пета жмёт на самого пета — так шлёт кнопка панели пета
    /// (тип 1 или 3 — цель перса, иначе — сам пет). Как найти: обработчик кнопки скилла пета шлёт приказ пету 4, перед ним
    /// GNET::ElementSkill::GetType и «cmp al, 1 / cmp al, 3» — тогда цель [перс + цель], иначе WID призванного пета.
    /// </summary>
    public static bool HitsEnemy(this SkillKind kind) => kind is SkillKind.Attack or SkillKind.Curse;
}

/// <summary>
/// Петы персонажа. null в <see cref="WorldState.Pet"/> — петов нет вовсе (не друид / клетки пустые): это нормально.
/// </summary>
public sealed record PetState(int? ActiveCage, uint ActiveWid, IReadOnlyList<PetInCage> Cages)
{
    public bool IsSummoned => ActiveCage is not null && ActiveWid != 0;

    public PetInCage? InCage(int cage) => Cages.FirstOrDefault(p => p.Cage == cage);

    /// <summary>Призванный пет (его клетка); null — не призван.</summary>
    public PetInCage? Summoned => IsSummoned && ActiveCage is { } cage ? InCage(cage) : null;
}

/// <summary>Пет в клетке (1..10).</summary>
public sealed record PetInCage(int Cage, float HpRatio, int Hunger)
{
    /// <summary>Название из справочника игры; null — не прочитано (поля не найдены для этого сервера).</summary>
    public string? Name { get; init; }

    /// <summary>Где может жить (призываться); null — не знаем для этого сервера.</summary>
    public Habitat? Habitat { get; init; }

    public int HpPercent => (int)Math.Round(HpRatio * 100);

    /// <summary>Уровень; 0 — не прочитан.</summary>
    public int Level { get; init; }

    /// <summary>Максимум HP, как в окне пета; 0 — неизвестен (поля не найдены для этого сервера).</summary>
    public int MaxHp { get; init; }

    /// <summary>HP в единицах, как в окне пета: максимум × доля; null — максимум неизвестен.</summary>
    public int? Hp => MaxHp > 0 ? (int)(float)(MaxHp * HpRatio) : null;

    // По доле, а не по процентам: 0.3 % HP округлится до 0, но пет жив
    public bool IsAlive => HpRatio > 0;

    /// <summary>Как в старом боте: сытость больше 0 — пора кормить.</summary>
    public bool IsHungry => Hunger > 0;

    /// <summary>Скиллы пета (кнопки панели пета) с перезарядкой; пусто — нет или на этом сервере не найдено.</summary>
    public IReadOnlyList<SkillInfo> Skills { get; init; } = [];

    public SkillInfo? Skill(int id) => Skills.FirstOrDefault(s => s.Id == id);

    public bool Lives(Habitat where) => Habitat is { } h && (h & where) != 0;

    /// <summary>Можно ли призвать там, где персонаж: где живёт, а на земле — и летающего (летающие призываются и на земле).</summary>
    public bool CanSummon(Habitat where) => Lives(where) || where == World.Habitat.Ground && Lives(World.Habitat.Air);
}

/// <summary>Где обитает питомец или моб: на земле, в воде, в воздухе (бывает несколько сразу).</summary>
[Flags]
public enum Habitat
{
    Ground = 1,
    Water = 2,
    Air = 4,
}

public static class Habitats
{
    /// <summary>Поле справочника (inhabit_type клиента): 0 земля, 1 вода, 2 воздух, 3 земля+вода, 4 земля+воздух, 5 вода+воздух, 6 везде.</summary>
    public static Habitat? FromGame(int inhabit) => inhabit switch
    {
        0 => Habitat.Ground,
        1 => Habitat.Water,
        2 => Habitat.Air,
        3 => Habitat.Ground | Habitat.Water,
        4 => Habitat.Ground | Habitat.Air,
        5 => Habitat.Water | Habitat.Air,
        6 => Habitat.Ground | Habitat.Water | Habitat.Air,
        _ => null,
    };

    public static string Text(Habitat? habitat)
        => habitat is not { } h ? "?"
            : string.Join(", ", new[] { (Habitat.Ground, "земля"), (Habitat.Water, "вода"), (Habitat.Air, "воздух") }
                .Where(x => (h & x.Item1) != 0).Select(x => x.Item2));
}

/// <summary>Характеристики перса, как в окне: выносливость, интеллект, сила, ловкость.</summary>
public sealed record HostStats(int Vitality, int Energy, int Strength, int Agility);
