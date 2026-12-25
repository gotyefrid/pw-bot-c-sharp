using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Tests.Fakes;

/// <summary>
/// Подставной мир для сценариев: меняем поля и берём снимок (<see cref="Snapshot"/>), время двигаем <see cref="Wait"/>.
/// </summary>
internal sealed class FakeWorld
{
    public const uint HostWid = 0x0015A420;
    public const uint PetWid = 0x80116200;

    // Как у настоящего снимка — всемирное время
    public DateTime Time { get; private set; } = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
    public string Name { get; set; } = "Перс";
    public uint Wid { get; set; } = HostWid;
    public int Hp { get; set; } = 400;
    public int MaxHp { get; set; } = 500;
    public int Mp { get; set; } = 300;

    /// <summary>null — сервер не показывает максимум MP.</summary>
    public int? MaxMp { get; set; } = 500;
    public int Level { get; set; } = 10;

    /// <summary>Карта перса; null — не прочитана.</summary>
    public MapInfo? Map { get; set; }

    /// <summary>Опыт и сколько нужно до уровня; null — не найдено на сервере.</summary>
    public int? Exp { get; set; }
    public int? ExpToLevel { get; set; }
    public int? Money { get; set; }
    public int? Class { get; set; }
    public HostStats? Stats { get; set; }
    public int? StatPoints { get; set; }
    public int? Spirit { get; set; }
    public int? Status { get; set; }

    /// <summary>Ярость (100 — одна капля); null — не найдено на сервере.</summary>
    public int? Chi { get; set; }
    public Position Position { get; set; } = new(0, 0, 0);
    public uint TargetWid { get; set; }
    public int PetFoodCooldownMs { get; set; }

    /// <summary>Перезарядка банок HP и MP, мс осталось; null — не найдено на сервере.</summary>
    public int? HpPotionCooldownMs { get; set; }
    public int? MpPotionCooldownMs { get; set; }
    public bool Casting { get; set; }

    /// <summary>Какой скилл кастуется (0 — никакой, null — сервер не показывает).</summary>
    public int? CastingSkillId { get; set; } = 0;
    public List<NpcInfo> Npcs { get; } = [];
    public List<PlayerInfo> Players { get; } = [];
    public List<GroundItem> Ground { get; } = [];
    public List<InventoryItem> Bag { get; } = [];
    public List<TeleportPoint> Waypoints { get; } = [];
    public HashSet<int>? OpenWaypoints { get; set; }
    /// <summary>Какие tid в сумке — руны переноса (как packets.teleportRunes профиля).</summary>
    public List<uint> Runes { get; } = [];
    /// <summary>Какие tid в сумке — руны автопути, по порядку (как packets.wayRunes профиля).</summary>
    public List<uint> WayRunes { get; } = [];
    /// <summary>Какие tid в сумке — «Портал в город» (как packets.townScrolls профиля).</summary>
    public List<uint> Scrolls { get; } = [];
    /// <summary>Надетое (ячейка = место), с прочностью.</summary>
    public List<InventoryItem> Equipment { get; } = [];

    /// <summary>Дальность атаки надетого оружия, м; null — не знаем.</summary>
    public float? WeaponRange { get; set; }
    public float? AttackRange { get; set; }
    public List<SkillInfo> Skills { get; } = [];
    /// <summary>Пассивные скиллы (отметку Passive ставит тот, кто добавляет).</summary>
    public List<SkillInfo> PassiveSkills { get; } = [];
    /// <summary>Удары, которые «показывает игра».</summary>
    public List<AttackEvent> Attacks { get; } = [];
    public List<ChatMessage> Chat { get; } = [];
    public PartyInfo Party { get; set; } = PartyInfo.None;

    /// <summary>Идёт ли макрос; null — не знаем.</summary>

    /// <summary>Полоска копания (null — сервер её не показывает).</summary>
    public GatherProgress? Gather { get; set; }

    /// <summary>В воздухе (null — сервер не показывает).</summary>
    public bool? Flying { get; set; } = false;
    /// <summary>Скорости перса, м/с; null — не прочитаны (путь берёт прежние).</summary>
    public float? RunSpeed { get; set; }
    public float? FlySpeed { get; set; }
    public int? Jumps { get; set; } = 0;

    /// <summary>Скорость вверх/вниз, м/с (в падении минус); null — сервер не показывает.</summary>
    public float? JumpSpeed { get; set; } = 0;

    /// <summary>Надет полётник; null — не знаем (как на сервере без ячейки полётника в профиле).</summary>
    public bool? HasFlyer { get; set; }

    /// <summary>В воде (null — сервер не показывает).</summary>
    public bool? InWater { get; set; } = false;

    /// <summary>Сидит в медитации; null — признак не найден.</summary>
    public bool? Sitting { get; set; } = false;

    /// <summary>Мёртвого воскрешают (игра предлагает «Принять»); null — поле не найдено.</summary>
    public bool? ReviveOffered { get; set; } = false;

    /// <summary>Ячеек в сумке (0 — неизвестно).</summary>
    public int BagSlots { get; set; }

    /// <summary>null — петов нет совсем (не друид).</summary>
    public PetState? Pet { get; set; }

    /// <summary>Основная вкладка банка; null — не читали.</summary>
    public List<InventoryItem>? Bank { get; set; }
    public int BankSlots { get; set; }

    /// <summary>Принятые задания; null — не читали.</summary>
    public List<QuestInfo>? Quests { get; set; }

    /// <summary>Доступные задания; null — не читали.</summary>
    public List<QuestInfo>? AvailableQuests { get; set; }
    public List<QuestInfo>? QuestCandidates { get; set; }
    public List<QuestDone>? QuestsDone { get; set; }
    public List<InventoryItem>? QuestItems { get; set; }
    public bool? NpcDialogOpen { get; set; }
    public uint? TalkNpc { get; set; }
    public NpcTalk? NpcTalk { get; set; }
    public bool? SkillDialogOpen { get; set; }

    /// <summary>Бафы выделенной цели; null — неизвестно.</summary>
    public List<int>? TargetBuffs { get; set; }

    /// <summary>Бафы перса; null — неизвестно.</summary>
    public List<int>? MyBuffs { get; set; }

    public FakeWorld Wait(double seconds)
    {
        Time = Time.AddSeconds(seconds);
        return this;
    }

    /// <summary>Снимок. Расстояния до мобов и предметов снимок считает сам — из позиций, от того места, где сейчас персонаж.</summary>
    public WorldState Snapshot() => new(
        Time, TimeSpan.Zero,
        new HostState(0x1FA1F868, Wid, Name, Level, Hp, MaxHp, Mp, MaxMp, Position, TargetWid, Casting, PetFoodCooldownMs)
            { Gather = Gather, CastingSkillId = CastingSkillId, Flying = Flying, Jumps = Jumps, JumpSpeed = JumpSpeed, InWater = InWater, Sitting = Sitting, ReviveOffered = ReviveOffered, Exp = Exp, ExpToLevel = ExpToLevel, Chi = Chi, Money = Money, Class = Class, Stats = Stats, StatPoints = StatPoints, Spirit = Spirit, Status = Status, RunSpeed = RunSpeed, FlySpeed = FlySpeed, HpPotionCooldownMs = HpPotionCooldownMs, MpPotionCooldownMs = MpPotionCooldownMs },
        Npcs.ToList(), Ground.ToList(), Bag.ToList(), Skills.ToList(), Pet) { InventorySlots = BagSlots, PassiveSkills = PassiveSkills.ToList(), Waypoints = Waypoints.ToList(), OpenWaypoints = OpenWaypoints, TeleportRunes = Bag.Where(i => Runes.Contains(i.Tid)).ToList(), WayRunes = WayRunes.SelectMany(t => Bag.Where(i => i.Tid == t)).ToList(), TownScrolls = Bag.Where(i => Scrolls.Contains(i.Tid)).ToList(), Bank = Bank?.ToList(), BankSlots = BankSlots, Attacks = Attacks.ToList(), Players = Players.ToList(), Chat = Chat.ToList(), Quests = Quests?.ToList(), AvailableQuests = AvailableQuests?.ToList(), QuestCandidates = QuestCandidates?.ToList(), QuestsDone = QuestsDone?.ToList(), QuestItems = QuestItems?.ToList(), HasFlyer = HasFlyer, Equipment = Equipment.ToList(), WeaponRange = WeaponRange, AttackRange = AttackRange, Party = Party, NpcDialogOpen = NpcDialogOpen, TalkNpc = TalkNpc, NpcTalk = NpcTalk, SkillDialogOpen = SkillDialogOpen, TargetBuffs = TargetBuffs?.ToList(), MyBuffs = MyBuffs?.ToList(), Map = Map };

    /// <param name="state">Не задано: с целью — бьёт, без — стоит.</param>
    public NpcInfo AddMob(uint wid, string name, float distance, uint targetWid = 0, NpcState? state = null, int hp = 0,
        int maxHp = 0)
    {
        var mob = new NpcInfo(wid, wid, NpcKind.Mob, state ?? (targetWid != 0 ? NpcState.Attacking : NpcState.Standing), targetWid,
            new Position(distance, 0, 0), name, hp) { MaxHp = maxHp };
        Npcs.Add(mob);
        return mob;
    }

    public void Replace(NpcInfo npc, Func<NpcInfo, NpcInfo> change)
    {
        var index = Npcs.FindIndex(n => n.Wid == npc.Wid);
        Npcs[index] = change(Npcs[index]);
    }

    public InventoryItem AddPotion(int slot, uint tid, int count, int hp = 0, int mp = 0, int level = 0, int seconds = 10, string? name = null)
    {
        var item = new InventoryItem(slot, tid, 9, count, new PotionInfo(level, hp, hp > 0 ? seconds : 0, mp, mp > 0 ? seconds : 0), null) { Name = name };
        Bag.Add(item);
        return item;
    }

    public InventoryItem AddFood(int slot, uint tid, int count, int loyalty, string? name = null)
    {
        var item = new InventoryItem(slot, tid, 27, count, null, loyalty) { Name = name };
        Bag.Add(item);
        return item;
    }

    /// <summary>Стопка в ячейке стала на 1 меньше (игра приняла предмет).</summary>
    public void Consume(int slot)
    {
        var index = Bag.FindIndex(i => i.Slot == slot);
        Bag[index] = Bag[index] with { Count = Bag[index].Count - 1 };
    }

    /// <param name="chi">Сколько ярости тратит (null — не знаем).</param>
    /// <param name="mana">Сколько маны тратит (null — не знаем).</param>
    /// <param name="kind">Тип скилла (атака, бафф…); <see cref="SkillKind.Unknown"/> — не знаем.</param>
    public SkillInfo AddSkill(int id, int cooldownLeftMs = 0, int? chi = null, float? mana = null, SkillKind kind = SkillKind.Unknown)
    {
        var skill = new SkillInfo(id, 1, cooldownLeftMs, 3000, 0, $"скилл {id}") { ChiCost = chi, ManaCost = mana, Kind = kind };
        Skills.Add(skill);
        return skill;
    }

    public void SetCooldown(int id, int ms)
    {
        var index = Skills.FindIndex(s => s.Id == id);
        Skills[index] = Skills[index] with { CooldownLeftMs = ms };
    }

    /// <summary>Пет в клетке; summoned — призван (появляется в списке мобов с типом 9).</summary>
    /// <summary>Несколько петов с названиями и средой; active — призванная клетка.</summary>
    public void SetPets(int? active, params PetInCage[] cages)
        => Pet = new PetState(active, active is null ? 0 : PetWid, cages);

    /// <summary>Где живёт пет из <see cref="SetPet"/>; null — не знаем (как без найденных полей).</summary>
    public Habitat? PetHabitat { get; set; }

    public void SetPet(int cage, float hpRatio = 1, int hunger = 0, bool summoned = true)
    {
        Pet = new PetState(summoned ? cage : null, summoned ? PetWid : 0, [new PetInCage(cage, hpRatio, hunger) { Habitat = PetHabitat }]);
        Npcs.RemoveAll(n => n.Kind == NpcKind.Pet);
        if (summoned)
            Npcs.Add(new NpcInfo(1, PetWid, NpcKind.Pet, NpcState.Standing, 0, new Position(2, 0, 0), "Пет", 0));
    }
}

/// <summary>Действия и клавиши, которые ничего не делают в игре, а запоминают, что их просили (по порядку, в одном списке).</summary>
internal sealed class FakeActions : IGameActions, IGameKeys
{
    public List<string> Calls { get; } = [];
    public CallResult Result { get; set; } = CallResult.Done;

    /// <summary>Вызовы, которые начинаются с этих слов («move», «gather»), не отправляются — отказ, как у клиента без функции.</summary>
    public HashSet<string> Refuse { get; } = [];

    public string Mode => "тест";

    public Capabilities Capabilities { get; set; } = Capabilities.All;

    private CallResult Record(string call)
    {
        Calls.Add(call);
        return Refuse.Any(call.StartsWith) ? CallResult.Refused($"тест: «{call}» не отправлен") : Result;
    }

    public CallResult SelectTarget(uint wid) => Record($"select {wid:X}");
    public CallResult Unselect() => Record("unselect");
    public CallResult NormalAttack() => Record("attack");
    public CallResult CastSkill(int skillId, uint targetWid) => Record($"cast {skillId} {targetWid:X}");
    public CallResult ApplySkill(int skillId, uint targetWid) => Record($"apply {skillId} {targetWid:X}");
    public CallResult PetAttack(uint targetWid) => Record($"pet-attack {targetWid:X}");
    public CallResult PetSkill(int skillId, uint targetWid) => Record($"pet-skill {skillId} {targetWid:X}");
    public CallResult CancelAction() => Record("cancel");
    public CallResult OpenBank() => Record("bank");
    public CallResult OpenShop() => Record("shop");
    public CallResult ReviveInTown() => Record("revive-town");
    public CallResult ReviveAccept() => Record("revive-accept");
    public CallResult RepairAll() => Record("repair-all");
    public CallResult NpcSell(IReadOnlyList<(InventoryItem Item, int Count)> items)
        => Record("sell " + string.Join(" ", items.Select(i => $"{i.Item.Slot}x{i.Count}")));
    public CallResult NpcHello(uint wid) => Record("npc-hello");
    public CallResult NpcDialogClose() => Record("npc-back");
    public CallResult NpcDialogChoose(int index) => Record($"npc-choose {index}");
    public CallResult ShopDialogClose() => Record("shop-close");

    public CallResult NpcBuy(IReadOnlyList<(uint Tid, int Index, int Count)> goods)
        => Record("buy " + string.Join(" ", goods.Select(g => $"{g.Tid}@{g.Index}x{g.Count}")));
    public CallResult OpenSkillDialog() => Record("skills-open");
    public CallResult NpcOpenBank() => Record("npc-bank");
    public CallResult NpcReturnTask(int taskId, int choice = 0) => Record(choice == 0 ? $"return-task {taskId}" : $"return-task {taskId} награда {choice}");
    public CallResult NpcAcceptTask(int taskId) => Record($"accept-task {taskId}");
    public CallResult NpcMakeItem(int recipe, int count, int skill = 0)
    {
        var recorded = Record($"make {recipe}x{count}");
        return recorded.Ok && Make is { } make ? make(recipe, count) : recorded;
    }

    /// <summary>Чем на самом деле изготовить (рецепт, сколько); null — только запомнить.</summary>
    public Func<int, int, CallResult>? Make { get; set; }
    public CallResult NpcLearnSkill(int skillId) => Record($"learn-skill {skillId}");
    public CallResult NpcTeleport(int index) => Record($"teleport {index}");
    public CallResult TeleportRune(InventoryItem rune, int waypoint) => Record($"rune {rune.Tid} {waypoint}");
    public CallResult TeamAssist(uint wid) => Record($"assist {wid:X}");
    public CallResult PartyInvite(uint wid) => Record($"party-invite {wid:X}");
    public CallResult PartyAccept(uint leaderWid, uint inviteId) => Record($"party-accept {leaderWid:X} {inviteId}");
    public CallResult PartyLeave() => Record("party-leave");
    public CallResult PartyLeader(uint wid) => Record($"party-leader {wid:X}");
    public CallResult PartyLoot(bool free) => Record(free ? "party-loot free" : "party-loot random");
    public CallResult Meditate(bool sit) => Record(sit ? "sit" : "stand");
    public CallResult EquipItem(int bagSlot, int equipSlot) => Record($"equip {bagSlot} {equipSlot}");
    public CallResult AddStats(int vitality, int energy, int strength, int agility) => Record($"stats {vitality} {energy} {strength} {agility}");
    public CallResult Follow(uint wid) => Record($"follow {wid:X}");
    public CallResult PrivateChat(string nick, string text, uint wid = 0) => Record($"whisper {nick}: {text}");

    public CallResult Jump() => Record("jump");

    /// <summary>Ответы проверки «можно взять» по номеру задания; нет в словаре — 0 (можно).</summary>
    public Dictionary<int, uint> QuestCheckAnswers { get; } = [];
    public int QuestCheckCalls { get; private set; }

    public CallResult QuestChecks(IReadOnlyList<int> taskIds)
    {
        QuestCheckCalls++;
        return CallResult.Done with { Values = taskIds.Select(id => QuestCheckAnswers.TryGetValue(id, out var code) ? code : 0u).ToList() };
    }
    public CallResult NpcHatchPet(int slot, uint eggTid) => Record($"hatch-pet {slot} {eggTid}");
    public CallResult TalkTo(uint wid) => Record($"talk {wid:X}");
    public CallResult BagMove(int fromSlot, int toSlot, int count) => Record($"bag-move {fromSlot} {toSlot} {count}");
    public CallResult BankExchange(int bagSlot, int bankSlot) => Record($"bank-exchange {bagSlot} {bankSlot}");
    public CallResult BankPutCount(int bagSlot, int bankSlot, int count) => Record($"bank-put-count {bagSlot} {bankSlot} {count}");
    public CallResult PickupObject(GroundItem item) => Record($"pickup-approach {item.Id:X}");
    public CallResult UseItem(InventoryItem item) => Record($"use {item.Slot}");
    public CallResult SummonPet(int cage) => Record($"summon {cage}");
    public CallResult RecallPet() => Record("recall");
    public CallResult MoveTo(Position point)
    {
        MovePoints.Add(point);
        return Record($"move {point}");
    }

    /// <summary>Куда просили идти — по порядку.</summary>
    public List<Position> MovePoints { get; } = [];
    public CallResult Gather(GroundItem resource) => Record($"gather {resource.Id:X}");
    public CallResult ToggleFly() => Record("fly-toggle");
    public CallResult FlyTo(Position point)
    {
        FlyPoints.Add(point);
        return Record($"fly {point}");
    }

    /// <summary>Куда просили лететь — по порядку (в <see cref="Calls"/> точка текстом, с запятой или точкой по культуре).</summary>
    public List<Position> FlyPoints { get; } = [];
    public CallResult Press(KeyStroke key) => Record($"key {key}");
}
