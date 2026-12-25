using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Notes.Core.Clients;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>Персонаж не в мире: экран выбора персонажа, загрузка, клиент закрывается.</summary>
public sealed class WorldNotReadyException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Читает <see cref="WorldState"/> из памяти клиента по смещениям профиля сервера. Только чтение.
/// Объект, пропавший посреди чтения (моб умер и удалён), просто не попадает в снимок.
/// </summary>
public sealed class WorldReader
{
    // Узел хэш-таблицы мира: +0x0 следующий узел в той же ячейке
    private const uint NextNode = 0x0;
    private const int MaxChain = 64;
    private const int MaxInventory = 256;
    // Больше в списке принятых не бывает (в окне «Активные N/60», с родителями — до 2×); и мобов/предметов в цели
    private const int MaxQuests = 128;
    private const int MaxQuestTargets = 8;
    private const uint MaxAvailableQuests = 256;
    // Всех заданий верхнего уровня у 1.4.6 — 2225
    private const uint MaxAllQuests = 16384;
    // Больше сданных игра не хранит (у персонажей 27–60 уровня — 113–131): больше — число прочиталось мусором. Корзин полной
    // таблицы и записей в ней (у 1.4.6 — 32 790 записей) с запасом
    private const int MaxQuestsDone = 2040;
    private const uint MaxTableBuckets = 1 << 20;
    private const int MaxTableQuests = 1 << 17;
    private static readonly System.Text.RegularExpressions.Regex Color = new(@"\^[0-9A-Fa-f]{6}");
    private const int MaxSkills = 256;
    private const int MaxAttacks = 64;
    // Скилл по площади задевает многих — больше в снимок не берём
    private const int MaxAttackTargets = 32;
    // Окно чата держит до 200 сообщений; больше не читаем, даже если список прочитался криво
    private const int MaxChat = 256;
    private const int MaxChatText = 512;
    // Запись бафа в векторе бафов: первые 2 байта — номер эффекта
    private const uint BuffSize = 18;
    // Значков над портретом столько не бывает: больше — вектор прочитался посреди перезаписи
    private const uint MaxBuffs = 64;

    private readonly IMemory _memory;
    private readonly GameRoots _roots;
    private readonly ProfileData _p;
    private readonly Func<int, string?> _skillName;
    private readonly Func<int, SkillKind> _skillKind;
    private readonly SkillRangeReader _ranges;
    private readonly SkillCostReader _costs;
    private readonly TeleportReader _teleports;
    private readonly ShopReader _shops;
    private readonly TeacherReader _teachers;
    private readonly TurnInReader _turnIns;
    private readonly NpcTalkReader _talk;
    private readonly MapReader _maps;
    private readonly ElementRecords _records;
    // Дальность оружия по tid: запись не меняется, пока клиент запущен
    private readonly Dictionary<uint, float?> _weaponRanges = [];
    private readonly int _hostSize;
    // Перс для водителя: только где, среда и скорости
    private readonly int _driveHostSize;
    private readonly int _npcSize;
    private readonly int _itemSize;
    private readonly int _playerSize;
    private readonly int _attackSize;
    private readonly Dictionary<uint, MineInfo?> _mines = [];
    private readonly Dictionary<uint, string?> _groups = [];
    private readonly Dictionary<uint, PetEssence> _petEssences = [];
    private readonly Dictionary<uint, (int, string?)> _foods = [];
    private readonly Dictionary<uint, (string? Name, string? Group)> _itemInfo = [];
    // Ники участников пати по WID: таблицу ников игры обходим, только когда в пати новый (или ник ещё не нашёлся — не чаще раза в 5 с)
    private readonly Dictionary<uint, string> _partyNames = [];
    private DateTime _partyNamesMissedAt = DateTime.MinValue;
    private readonly Dictionary<uint, (bool Aggressive, int Radius, Habitat? Habitat)> _monsters = [];
    // Записи заданий не меняются, пока жив клиент: границы уровня и сама запись — по адресу, один раз
    private readonly Dictionary<uint, (int Min, int Max, bool Rebirth)> _questLevels = [];
    private readonly Dictionary<uint, QuestInfo?> _questTemplates = [];
    // Текст сообщения чата не меняется — у каждого номера читаем один раз
    private Dictionary<int, ChatMessage> _chat = [];

    // Уровней в таблице опыта не больше (в 1.4.6 после 105 повторяется одно число) — защита от чтения мимо таблицы
    private const int MaxLevel = 200;

    // Где персонаж (MOVEENV_* клиента): 0 — земля, 1 — вода, 2 — воздух
    private const int MoveEnvWater = 1;
    private const int MoveEnvAir = 2;
    private const int SittingBit = 0x20;

    /// <param name="skillKind">Тип скилла по номеру (библиотека скиллов клиента); null — не знаем.</param>
    public WorldReader(IMemory memory, GameRoots roots, ProfileData profile, Func<int, string?>? skillName = null, Func<int, SkillKind>? skillKind = null)
    {
        _memory = memory;
        _roots = roots;
        _p = profile;
        _skillName = skillName ?? (_ => null);
        _skillKind = skillKind ?? (_ => SkillKind.Unknown);
        _ranges = new SkillRangeReader(memory, profile.Skill.Range);
        _costs = new SkillCostReader(memory, profile.Skill.Range);
        _teleports = new TeleportReader(memory, roots, profile);
        _shops = new ShopReader(memory, roots, profile);
        _teachers = new TeacherReader(memory, roots, profile);
        _turnIns = new TurnInReader(memory, roots, profile);
        _talk = new NpcTalkReader(memory, roots, profile);
        _maps = new MapReader(memory, profile.World.Maps);
        _records = new ElementRecords(memory, roots, profile);

        var h = profile.Host;
        _hostSize = BlockSize(h.NamePointer, h.CastFlag, h.Wid, h.Level, h.Hp, h.Mp, h.MaxHp, h.MaxMp, h.TargetId, h.PetFoodCooldown,
            h.HpPotionCooldown, h.HpPotionCooldownFull, h.MpPotionCooldown, h.MpPotionCooldownFull,
            h.Location + 8, h.Inventory, h.Bank, h.Equipment, h.QuestItems, h.Skills, h.SkillsCount, h.PassiveSkills, h.PassiveSkillsCount, h.PetManager, h.GatherTarget, h.WorkMan, h.GatherElapsed, h.GatherTotal, h.CastingSkill, h.MoveEnv, h.Sitting, h.ReviveOffer + 4, h.Exp, h.Chi, h.Money, h.StatPoints, h.Spirit, h.Status, h.Stats + 16, h.Class, h.JumpCount, h.JumpSpeed, h.RunSpeed, h.SwimSpeed, h.FlySpeed, h.AttackRange, h.TalkNpc);
        _driveHostSize = BlockSize(h.Location + 8, h.MoveEnv, h.RunSpeed, h.SwimSpeed, h.FlySpeed, h.JumpCount, h.JumpSpeed);
        var n = profile.Npc;
        // Расстояние из памяти не читаем — считаем из координат (WorldState); его смещение нужно только сверке в Probe selftest
        _npcSize = BlockSize(n.Wid, n.Tid, n.Type, n.State, n.Level, n.Hp, n.MaxHp, n.Target, n.CastTarget, n.AttackTarget, n.PetTarget, n.NamePointer, n.Location + 8, n.Essence,
            n.Returning, n.Pose, n.Effect, n.Extents == 0 ? 0 : n.Extents + 8);
        var g = profile.GroundItem;
        _itemSize = BlockSize(g.Id, g.Tid, g.Kind, g.NamePointer, g.Location + 8);
        var pl = profile.Player;
        _playerSize = BlockSize(pl.Wid, pl.NamePointer, pl.Location + 8, pl.Level, pl.Hp, pl.MaxHp, pl.Target, pl.Class);
        var a = profile.Attacks;
        _attackSize = BlockSize(a.Lived, a.Attacker, a.Skill, a.Targets, a.TargetCount);
    }

    /// <summary>Что читать сверх обычного (банк) — просит мозг.</summary>
    public WorldRequests Requests { get; } = new();

    public WorldState Read()
    {
        var watch = Stopwatch.StartNew();
        // Всемирное время: интервалы не ломает перевод часов (синхронизация, ручная правка), в общий файл ресурсов пишется
        // одинаково из всех копий бота; в местное — только для показа
        var time = DateTime.UtcNow;

        var game = GameAddress();
        var host = ReadHost(game, out var hostBlock);
        var world = _memory.ReadUInt32(game + _p.World.World);
        var w = _p.World;
        var npcs = ReadList(world, w.Npcs, _npcSize, ReadNpc, out var npcCount);
        var items = ReadList(world, w.GroundItems, _itemSize, ReadGroundItem, out var itemCount);
        var players = ReadList(world, w.Players, _playerSize, ReadPlayer, out var playerCount);
        var inventory = ReadInventory(Field(hostBlock, _p.Host.Inventory), out var slots);
        var skills = ReadSkills(Field(hostBlock, _p.Host.Skills), (int)Field(hostBlock, _p.Host.SkillsCount));
        var passive = _p.Host.PassiveSkills == 0 ? []
            : ReadSkills(Field(hostBlock, _p.Host.PassiveSkills), (int)Field(hostBlock, _p.Host.PassiveSkillsCount), passive: true);
        var pet = ReadPet(Field(hostBlock, _p.Host.PetManager));
        var bankSlots = 0;
        var bank = Requests.Bank && _p.Host.Bank != 0 ? ReadInventory(Field(hostBlock, _p.Host.Bank), out bankSlots) : null;
        var equipment = _p.Host.Equipment != 0 ? ReadInventory(Field(hostBlock, _p.Host.Equipment), out _) : [];
        var dialogOpen = ReadNpcDialogOpen();
        var party = ReadParty(game, hostBlock) ?? PartyInfo.None;

        return new WorldState(time, watch.Elapsed, host, npcs, items, inventory, skills, pet)
        {
            NpcCountInGame = npcCount,
            GroundItemCountInGame = itemCount,
            Players = WithPartyBuffs(players, party, host.Wid),
            PlayerCountInGame = playerCount,
            Map = _maps.Read(game, world),
            InventorySlots = slots,
            PassiveSkills = passive,
            Waypoints = _teleports.All(),
            OpenWaypoints = ReadOpenWaypoints(host.Address),
            TeleportRunes = _p.Packets.TeleportRunes.SelectMany(t => inventory.Where(i => i.Tid == t)).ToList(),
            WayRunes = _p.Packets.WayRunes.SelectMany(t => inventory.Where(i => i.Tid == t)).ToList(),
            TownScrolls = _p.Packets.TownScrolls.SelectMany(t => inventory.Where(i => i.Tid == t)).ToList(),
            Bank = bank,
            BankSlots = bankSlots,
            Quests = Requests.Quests ? ReadQuests() : null,
            AvailableQuests = Requests.Quests ? ReadAvailableQuests() : null,
            QuestsDone = Requests.Quests ? ReadQuestsDone() : null,
            QuestCandidates = Requests.Quests ? ReadQuestCandidates(host.Level) : null,
            QuestItems = Requests.Quests && _p.Host.QuestItems != 0 ? ReadInventory(Field(hostBlock, _p.Host.QuestItems), out _) : null,
            Equipment = equipment,
            WeaponRange = ReadWeaponRange(equipment),
            AttackRange = _p.Host.AttackRange != 0 && hostBlock.Float(_p.Host.AttackRange) is var range and > 0 and < 100 ? range : null,
            HasFlyer = _p.Host.Equipment == 0 || _p.Host.FlyerSlot is not { } flyer ? null : equipment.Any(i => i.Slot == flyer),
            Attacks = ReadAttacks(world),
            Chat = ReadChat(),
            NpcDialogOpen = dialogOpen,
            TalkNpc = _p.Host.TalkNpc == 0 ? null : hostBlock.UInt32(_p.Host.TalkNpc),
            NpcTalk = dialogOpen == true ? _talk.Read() : null,
            SkillDialogOpen = ReadSkillDialogOpen(),
            Party = party,
            MyBuffs = _p.Host.Buffs == 0 ? null : ReadBuffs(host.Address + _p.Host.Buffs),
            TargetBuffs = _p.Npc.Buffs == 0 || npcs.FirstOrDefault(n => n.Wid == host.TargetWid) is not { } target
                ? null
                : ReadBuffs(target.Address + _p.Npc.Buffs),
        };
    }

    // Значки — только участникам своей пати: в городе вокруг сотня чужих
    private List<PlayerInfo> WithPartyBuffs(List<PlayerInfo> players, PartyInfo party, uint me)
    {
        if (_p.Player.Buffs == 0 || !party.InParty)
            return players;
        var mates = new HashSet<uint>(party.Members.Select(m => m.Wid).Where(wid => wid != me));
        return players.Select(p => mates.Contains(p.Wid) ? p with { Buffs = ReadBuffs(p.Address + _p.Player.Buffs) } : p).ToList();
    }

    // Вектор бафов {начало, конец, …}: номера записей по порядку; не прочитался или похож на мусор — null
    private IReadOnlyList<int>? ReadBuffs(uint vector)
    {
        if (!MemoryBlock.TryRead(_memory, vector, 8, out var v))
            return null;
        var begin = v.UInt32(0);
        var size = v.UInt32(4) - begin;
        if (size == 0)
            return [];
        if (size % BuffSize != 0 || size > MaxBuffs * BuffSize || !MemoryBlock.TryRead(_memory, begin, (int)size, out var records))
            return null;
        return Enumerable.Range(0, (int)(size / BuffSize)).Select(i => (int)records.UInt16((uint)i * BuffSize)).ToList();
    }

    /// <summary>
    /// Перс для водителя нового пути (раз в 0,1 с, свой экземпляр читателя): только часть блока перса — где, в воде ли, летит ли,
    /// скорости, прыжки. Полётник — из последнего снимка (<paramref name="hasFlyer"/>): снаряжение 10 раз в секунду не читаем.
    /// </summary>
    /// <exception cref="WorldNotReadyException">Перс не в мире.</exception>
    public Travel.DriveHost ReadDriveHost(bool? hasFlyer = null)
    {
        var block = HostBlock(GameAddress(), _driveHostSize);
        var h = _p.Host;
        var env = h.MoveEnv == 0 ? (int?)null : block.Int32(h.MoveEnv);
        return new Travel.DriveHost(ReadPosition(block, h.Location), env is { } w ? w == MoveEnvWater : null,
            h.RunSpeed == 0 ? null : Speed(block.Float(h.RunSpeed)), h.SwimSpeed == 0 ? null : Speed(block.Float(h.SwimSpeed)),
            env is { } a ? a == MoveEnvAir : null, hasFlyer, h.FlySpeed == 0 ? null : Speed(block.Float(h.FlySpeed)),
            h.JumpCount == 0 ? null : block.Int32(h.JumpCount), h.JumpSpeed == 0 ? null : block.Float(h.JumpSpeed));
    }

    /// <summary>Куда ведёт мастер телепортации вида <paramref name="tid"/>, даже вне видимости (см. <see cref="TeleportReader.DestinationsOf"/>).</summary>
    public IReadOnlyList<TeleportPoint>? TeleportsOf(int tid, int sameKindAs) => _teleports.DestinationsOf(tid, sameKindAs);

    /// <summary>Только ник — для списка клиентов. null, если персонаж не в мире.</summary>
    public string? TryReadHostName()
    {
        try
        {
            var host = _memory.ReadUInt32(GameAddress() + _p.Host.Struct);
            return host != 0 && _memory.TryReadUInt32(host + _p.Host.NamePointer, out var name) ? ReadName(name) : null;
        }
        catch (Exception e) when (e is WorldNotReadyException or MemoryAccessException)
        {
            return null;
        }
    }

    private uint GameAddress()
    {
        try
        {
            var game = _roots.Game();
            if (game == 0)
                throw new WorldNotReadyException("Игра не загружена (game = 0)");
            return game;
        }
        catch (MemoryAccessException e)
        {
            throw new WorldNotReadyException("Не удалось найти игру в памяти клиента: " + e.Message, e);
        }
    }

    private MemoryBlock HostBlock(uint game, int size)
    {
        var address = _memory.ReadUInt32(game + _p.Host.Struct);
        if (address == 0 || !MemoryBlock.TryRead(_memory, address, size, out var block))
            throw new WorldNotReadyException("Персонаж не в мире (экран выбора персонажа или загрузка)");
        return block;
    }

    private HostState ReadHost(uint game, out MemoryBlock block)
    {
        block = HostBlock(game, _hostSize);
        var address = block.Address;
        var h = _p.Host;
        return new HostState(
            address,
            Field(block, h.Wid),
            ReadName(block.UInt32(h.NamePointer)),
            (int)Field(block, h.Level),
            block.Int32(h.Hp),
            block.Int32(h.MaxHp),
            block.Int32(h.Mp),
            h.MaxMp == 0 ? null : block.Int32(h.MaxMp),
            ReadPosition(block, h.Location),
            Field(block, h.TargetId),
            h.CastFlag != 0 && block.Byte(h.CastFlag) != 0,
            h.PetFoodCooldown == 0 ? 0 : Math.Max(0, block.Int32(h.PetFoodCooldown)))
        {
            CastingSkillId = h.CastingSkill == 0 ? null : ReadCastingSkill(block.UInt32(h.CastingSkill)),
            Gather = h.GatherElapsed == 0 || h.GatherTotal == 0 || IsGathering(block, h) is not { } digging ? null
                : new GatherProgress(digging, block.Int32(h.GatherElapsed), block.Int32(h.GatherTotal)),
            Flying = h.MoveEnv == 0 ? null : block.Int32(h.MoveEnv) == MoveEnvAir,
            InWater = h.MoveEnv == 0 ? null : block.Int32(h.MoveEnv) == MoveEnvWater,
            Sitting = h.Sitting == 0 ? null : (block.Int32(h.Sitting) & SittingBit) != 0,
            // Как у кнопки «Принять» окна смерти: число ≥ 0 — воскрешают
            ReviveOffered = h.ReviveOffer == 0 ? null : block.Float(h.ReviveOffer) >= 0,
            Exp = h.Exp == 0 ? null : block.Int32(h.Exp),
            Chi = h.Chi == 0 ? null : block.Int32(h.Chi),
            ExpToLevel = ReadExpToLevel((int)Field(block, h.Level)),
            Money = h.Money == 0 ? null : block.Int32(h.Money),
            StatPoints = h.StatPoints == 0 ? null : block.Int32(h.StatPoints),
            Spirit = h.Spirit == 0 ? null : block.Int32(h.Spirit),
            Status = h.Status == 0 ? null : block.Int32(h.Status),
            Stats = h.Stats == 0 ? null
                : new HostStats(block.Int32(h.Stats), block.Int32(h.Stats + 4), block.Int32(h.Stats + 8), block.Int32(h.Stats + 12)),
            Class = h.Class == 0 ? null : block.Int32(h.Class),
            Jumps = h.JumpCount == 0 ? null : block.Int32(h.JumpCount),
            JumpSpeed = h.JumpSpeed == 0 ? null : block.Float(h.JumpSpeed),
            RunSpeed = h.RunSpeed == 0 ? null : Speed(block.Float(h.RunSpeed)),
            SwimSpeed = h.SwimSpeed == 0 ? null : Speed(block.Float(h.SwimSpeed)),
            FlySpeed = h.FlySpeed == 0 ? null : Speed(block.Float(h.FlySpeed)),
            HpPotionCooldownMs = h.HpPotionCooldown == 0 ? null : Math.Max(0, block.Int32(h.HpPotionCooldown)),
            HpPotionCooldownFullMs = h.HpPotionCooldownFull == 0 ? null : Math.Max(0, block.Int32(h.HpPotionCooldownFull)),
            MpPotionCooldownMs = h.MpPotionCooldown == 0 ? null : Math.Max(0, block.Int32(h.MpPotionCooldown)),
            MpPotionCooldownFullMs = h.MpPotionCooldownFull == 0 ? null : Math.Max(0, block.Int32(h.MpPotionCooldownFull)),
        };
    }

    // Скорость из памяти — только разумная (м/с): мусор не должен сломать пути
    private static float? Speed(float value) => value is >= 1 and <= 50 ? value : null;

    // Таблица «опыт до уровня» в данных exe, по уровню: [таблица + уровень × 4]
    private int? ReadExpToLevel(int level)
        => level > 0 && level <= MaxLevel && _roots.ExpTable() is { } table && _memory.TryReadUInt32(table + (uint)level * 4, out var need)
            ? (int)need
            : null;

    /// <summary>Обходит хэш-таблицу менеджера мира (мобы или предметы на земле).</summary>
    private List<T> ReadList<T>(uint world, WorldListOffsets list, int objectSize, Func<MemoryBlock, T?> read, out int? countInGame)
        where T : class
    {
        var result = new List<T>();
        countInGame = null;
        if (world == 0 || list.Manager == 0 || !_memory.TryReadUInt32(world + list.Manager, out var manager) || manager == 0)
            return result;

        var w = _p.World;
        if (list.Count != 0 && _memory.TryReadUInt32(manager + list.Count, out var count))
            countInGame = (int)count;

        var slots = _memory.ReadUInt32(manager + list.SlotArray);
        if (!MemoryBlock.TryRead(_memory, slots, w.SlotCount * 4, out var slotBlock))
            return result;

        for (var i = 0; i < w.SlotCount; i++)
        {
            var node = slotBlock.UInt32((uint)i * 4);
            for (var depth = 0; node != 0 && depth < MaxChain; depth++)
            {
                if (!MemoryBlock.TryRead(_memory, node, (int)Math.Max(NextNode, w.ObjectInSlot) + 4, out var nodeBlock))
                    break;

                if (MemoryBlock.TryRead(_memory, nodeBlock.UInt32(w.ObjectInSlot), objectSize, out var obj) && read(obj) is { } value)
                    result.Add(value);

                node = nodeBlock.UInt32(NextNode);
            }
        }

        return result;
    }

    // Список ударов менеджера атак: узел +0x0 следующий, удар — с a.Event; у цели первое поле — WID
    private List<AttackEvent> ReadAttacks(uint world)
    {
        var a = _p.Attacks;
        var attacks = new List<AttackEvent>();
        if (world == 0 || a.Manager == 0 || !_memory.TryReadUInt32(world + a.Manager, out var manager) || manager == 0
            || !_memory.TryReadUInt32(manager + a.Head, out var node))
            return attacks;

        for (var i = 0; node != 0 && i < MaxAttacks; i++)
        {
            if (MemoryBlock.TryRead(_memory, node + a.Event, _attackSize, out var e))
            {
                var hits = new List<AttackHit>();
                var count = Math.Min(e.Int32(a.TargetCount), MaxAttackTargets);
                if (count > 0 && MemoryBlock.TryRead(_memory, e.UInt32(a.Targets), count * (int)a.TargetSize, out var targets))
                {
                    for (var t = 0u; t < count; t++)
                        hits.Add(new AttackHit(targets.UInt32(t * a.TargetSize), targets.Int32(t * a.TargetSize + a.TargetDamage),
                            targets.UInt32(t * a.TargetSize + a.TargetFlags)));
                }

                var skill = e.Int32(a.Skill);
                attacks.Add(new AttackEvent(node, e.Int32(a.Lived), e.UInt32(a.Attacker), skill, hits) { SkillName = skill == 0 ? null : _skillName(skill) });
            }

            if (!_memory.TryReadUInt32(node + NextNode, out node))
                break;
        }

        return attacks;
    }

    private NpcInfo? ReadNpc(MemoryBlock b)
    {
        var n = _p.Npc;
        var state = (NpcState)Field(b, n.State);
        var kind = (NpcKind)b.Int32(n.Type);

        // Кто атакован: обычное поле, а если оно пусто (0 или -1) — цель удара у бьющего, цель каста у кастующего,
        // у пета — на кого он идёт. В начале каста в обычном поле бывает свой WID моба — это тоже «пусто»
        var wid = b.UInt32(n.Wid);
        var target = Field(b, n.Target);
        if (target is 0 or uint.MaxValue || target == wid)
        {
            target = state switch
            {
                NpcState.Attacking when n.AttackTarget != 0 => Field(b, n.AttackTarget),
                NpcState.Casting when n.CastTarget != 0 => Field(b, n.CastTarget),
                _ when kind == NpcKind.Pet && n.PetTarget != 0 => Field(b, n.PetTarget),
                _ => target,
            };
        }

        // Только факты из памяти: цель как есть (застрявшую после отагра и «кто напал» толкует NpcTracker — нужна история)
        var npc = new NpcInfo(
            b.Address,
            wid,
            kind,
            state,
            target,
            ReadPosition(b, n.Location),
            ReadName(b.UInt32(n.NamePointer)),
            (int)Field(b, n.Hp))
        {
            Level = (int)Field(b, n.Level),
            MaxHp = (int)Field(b, n.MaxHp),
            Tid = (int)Field(b, n.Tid),
            Returning = n.Returning != 0 && (b.UInt32(n.Returning) & n.ReturningFlag) != 0,
            Pose = n.Pose == 0 ? NpcPose.Unknown : NpcStates.Pose(b.UInt32(n.Pose)),
            Effect = (int)Field(b, n.Effect),
            Body = n.Extents == 0 ? null : NpcBody.FromExtents(b.Float(n.Extents), b.Float(n.Extents + 4), b.Float(n.Extents + 8)),
        };
        if (kind == NpcKind.Npc && n.Essence != 0 && _teleports.Destinations(b.UInt32(n.Essence)) is { } teleports)
            npc = npc with { Teleports = teleports };
        if (kind == NpcKind.Npc && n.Essence != 0 && _shops.Goods(b.UInt32(n.Essence)) is { Count: > 0 } goods)
            npc = npc with { Shop = goods };
        if (kind == NpcKind.Npc && n.Essence != 0 && _teachers.Skills(b.UInt32(n.Essence)) is { } skills)
            npc = npc with { Teaches = skills };
        return n.Essence != 0 && ReadMonster(b.UInt32(n.Essence)) is { } m
            ? npc with { Aggressive = m.Aggressive, AggroRadius = m.Radius, Habitat = m.Habitat }
            : npc;
    }

    // Запись моба в справочнике не меняется, пока клиент запущен, — у каждой читаем один раз
    private (bool Aggressive, int Radius, Habitat? Habitat)? ReadMonster(uint record)
    {
        if (record == 0)
            return null;
        if (_monsters.TryGetValue(record, out var known))
            return known;

        var m = _p.MonsterEssence;
        if (!_memory.TryReadUInt32(record + m.Aggressive, out var aggressive) || !_memory.TryReadUInt32(record + m.AggroRadius, out var radius))
            return null;
        var habitat = m.Inhabit != 0 && _memory.TryReadUInt32(record + m.Inhabit, out var inhabit) ? Habitats.FromGame(unchecked((int)inhabit)) : null;
        return _monsters[record] = (aggressive != 0, unchecked((int)radius), habitat);
    }

    // Список чата: [список] — начало массива записей, [список + 4] — конец
    // Байт «окно показано» у окна разговора с NPC; окна или смещения нет в профиле — null
    private bool? ReadNpcDialogOpen()
    {
        var shown = _p.LoginScreen.DialogShown;
        if (shown == 0 || !_roots.TryNpcDialog(out var dialog))
            return null;
        var flag = new byte[1];
        return _memory.TryRead(dialog + shown, flag, 1) ? flag[0] != 0 : null;
    }

    // Окно «Умения» показано — тот же флаг показа, что у всех окон. У PW Classic для старых классов оно называется
    // Win_Skill<класс> и ищется по имени, а не по полю ui.skillDialog (там Win_SkillAction для классов 8/9)
    private bool? ReadSkillDialogOpen()
    {
        var shown = _p.LoginScreen.DialogShown;
        if (shown == 0)
            return null;
        uint dialog;
        var ui = _p.Ui;
        if (ui.SkillDialogNameFormat.Length > 0 && ui.SkillDialogNameMaxClass > 0
            && _roots.TryHost(out var host) && _p.Host.Class != 0
            && _memory.TryReadUInt32(host + _p.Host.Class, out var cls) && cls <= ui.SkillDialogNameMaxClass)
        {
            dialog = new LoginScreen(_memory, _roots, _p).FindDialogAny(string.Format(ui.SkillDialogNameFormat, cls));
            if (dialog == 0)
                return null;
        }
        else if (!_roots.TrySkillDialog(out dialog))
            return null;
        var flag = new byte[1];
        return _memory.TryRead(dialog + shown, flag, 1) ? flag[0] != 0 : null;
    }

    private IReadOnlyList<ChatMessage> ReadChat()
    {
        var c = _p.Chat;
        if (c.EntrySize == 0 || _roots.ChatList() is not { } list || !_memory.TryReadUInt32(list, out var begin)
            || !_memory.TryReadUInt32(list + 4, out var end) || end < begin)
            return [];

        var count = (int)Math.Min((end - begin) / c.EntrySize, MaxChat);
        if (count == 0 || !MemoryBlock.TryRead(_memory, begin, count * (int)c.EntrySize, out var block))
            return [];

        var messages = new List<ChatMessage>(count);
        var known = new Dictionary<int, ChatMessage>(count);
        for (var i = 0; i < count; i++)
        {
            var at = (uint)i * c.EntrySize;
            var number = block.Int32(at + c.Number);
            if (!_chat.TryGetValue(number, out var message))
            {
                var text = block.UInt32(at + c.Text);
                message = new ChatMessage(number, block.Byte(at + c.Channel), ReadName(text, MaxChatText),
                    block.UInt32(at + c.Sender));
            }

            messages.Add(message);
            known[number] = message;
        }

        _chat = known;
        return messages;
    }

    private PlayerInfo? ReadPlayer(MemoryBlock b)
    {
        var p = _p.Player;
        return new PlayerInfo(b.Address, b.UInt32(p.Wid), ReadName(b.UInt32(p.NamePointer)), ReadPosition(b, p.Location))
        {
            Level = (int)Field(b, p.Level),
            Hp = (int)Field(b, p.Hp),
            MaxHp = (int)Field(b, p.MaxHp),
            TargetWid = Field(b, p.Target),
            Class = p.Class == 0 ? null : b.Int32(p.Class),
        };
    }

    private GroundItem? ReadGroundItem(MemoryBlock b)
    {
        var g = _p.GroundItem;
        var name = b.UInt32(g.NamePointer);
        var item = new GroundItem(
            b.Address,
            b.UInt32(g.Id),
            b.UInt32(g.Tid),
            (GroundItemKind)b.Byte(g.Kind),
            ReadPosition(b, g.Location),
            ReadName(name));
        if (item.Kind == GroundItemKind.Item)
            return item with { Group = ReadGroup(item.Tid, name) };
        if (item.Kind != GroundItemKind.Resource)
            return item;

        var mine = ReadMine(item.Tid, name);
        return item with { Mine = mine, Special = !IsRegular(mine) };
    }

    // Обычный ресурс — копается нашим инструментом (киркой) без квеста. Остальное (квестовые трупы, ящики, печати, особые
    // инструменты) — «нересурс». Справочник не прочитался — считаем обычным
    private bool IsRegular(MineInfo? mine)
        => mine is null || _p.GatherTools.Count == 0 || (mine.Quest == 0 && _p.GatherTools.Contains(mine.Tool));

    // Записи справочника не меняются, пока клиент запущен, — по tid читаем один раз
    private MineInfo? ReadMine(uint tid, uint namePointer)
    {
        var m = _p.MineEssence;
        if (m.Size == 0 || namePointer < m.NameInRecord)
            return null;
        if (_mines.TryGetValue(tid, out var known))
            return known;
        if (!MemoryBlock.TryRead(_memory, namePointer - m.NameInRecord, (int)m.Size, out var r))
            return null;

        MineInfo? mine = null;
        if (r.UInt32(m.Id) == tid)
        {
            // Сколько за копку: два варианта {число, вероятность}; берём самый большой из возможных
            var most = Math.Max(r.Float(m.Amounts + 4) > 0 ? r.Int32(m.Amounts) : 0, r.Float(m.Amounts + 12) > 0 ? r.Int32(m.Amounts + 8) : 0);
            var yields = new Dictionary<uint, int>();
            for (var i = 0u; i < m.MaterialSlots; i++)
            {
                var material = r.UInt32(m.Materials + i * 8);
                if (material != 0 && r.Float(m.Materials + i * 8 + 4) > 0)
                    yields[material] = Math.Max(most, 1);
            }

            mine = new MineInfo(r.UInt32(m.Tool), r.UInt32(m.Quest), yields)
            {
                LevelRequired = m.LevelRequired == 0 ? 0 : r.Int32(m.LevelRequired),
            };
        }

        _mines[tid] = mine;
        return mine;
    }

    // Дальность атаки надетого оружия (место 0) — из его записи в справочнике; не оружие или не прочлось — null (не прочлось — в
    // следующем снимке ещё раз)
    private float? ReadWeaponRange(IReadOnlyList<InventoryItem> equipment)
    {
        var gear = _p.Gear;
        if (gear.WeaponAttackRange == 0 || equipment.FirstOrDefault(i => i.Slot == 0) is not { } weapon)
            return null;
        if (_weaponRanges.TryGetValue(weapon.Tid, out var known))
            return known;
        try
        {
            // Записи нет (справочник ещё не готов) — не запоминаем: в следующем снимке ещё раз
            if (_records.Find(weapon.Tid, out var kind) is not { } at)
                return null;
            var range = kind == gear.WeaponKind ? _memory.ReadFloat(at + gear.WeaponAttackRange) : (float?)null;
            return _weaponRanges[weapon.Tid] = range is > 0 and < 100 ? range : null;
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }

    // Группа лута — по типу из записи предмета; запись не меняется, пока клиент запущен, — по tid читаем один раз
    private string? ReadGroup(uint tid, uint namePointer)
    {
        if (_p.LootGroups.Count == 0)
            return null;
        if (_groups.TryGetValue(tid, out var known))
            return known;
        // Списком tid (корм пета: типа в его записи нет) — память не читаем
        if (_p.LootGroups.FirstOrDefault(g => g.Tids.Contains(tid)) is { } listed)
            return _groups[tid] = listed.Name;

        string? group = null;
        var unread = false;
        foreach (var e in _p.ItemEssences)
        {
            if (e.NameInRecord == 0 || namePointer < e.NameInRecord)
                continue;
            var record = namePointer - e.NameInRecord;
            if (!_memory.TryReadUInt32(record + e.Id, out var id) || !_memory.TryReadUInt32(record + e.Type, out var type))
            {
                unread = true;
                continue;
            }

            // Раскладка не та (или у предмета нет типа) — tid на месте не совпадёт
            if (id != tid)
                continue;
            group = _p.LootGroups.FirstOrDefault(g => g.Types.Contains(type))?.Name;
            break;
        }

        // Не прочиталось — в следующем снимке попробуем ещё
        if (group is not null || !unread)
            _groups[tid] = group;
        return group;
    }

    /// <summary>
    /// Основная вкладка банка. Не входит в снимок мира: нужна по требованию (перед переносом предметов), а не четыре раза в
    /// секунду. null — банка в профиле нет; список пуст — клиент ещё не получил его от сервера (банк открывают первый раз за вход).
    /// </summary>
    public IReadOnlyList<InventoryItem>? ReadBank(out int slots)
    {
        slots = 0;
        if (_p.Host.Bank == 0)
            return null;

        ReadHost(GameAddress(), out var hostBlock);
        return ReadInventory(Field(hostBlock, _p.Host.Bank), out slots);
    }

    // Участников пати — до 10; корзин в таблице ников у 1.4.6 — 1543
    private const int MaxPartyMembers = 10;
    private const int MaxNameBuckets = 16384;

    /// <summary>
    /// Пати персонажа (она же — в снимке мира, <see cref="WorldState.Party"/>): лидер, участники с HP/MP, ники — из таблицы ников
    /// игры. null — пати в профиле нет; <see cref="PartyInfo.None"/> — персонаж не в пати.
    /// </summary>
    public PartyInfo? ReadParty()
    {
        if (_p.Party.Team == 0)
            return null;

        var game = GameAddress();
        ReadHost(game, out var hostBlock);
        return ReadParty(game, hostBlock);
    }

    private PartyInfo? ReadParty(uint game, MemoryBlock hostBlock)
    {
        var t = _p.Party;
        if (t.Team == 0)
            return null;

        if (!_memory.TryReadUInt32(hostBlock.Address + t.Team, out var team) || team == 0
            || !_memory.TryReadUInt32(team + t.Leader, out var leader)
            || !_memory.TryReadUInt32(team + t.Members, out var array)
            || !_memory.TryReadUInt32(team + t.MemberCount, out var count) || count == 0 || count > MaxPartyMembers
            || !MemoryBlock.TryRead(_memory, array, (int)count * 4, out var pointers))
            return Requests.PartyInvites ? PartyInfo.None with { Invites = ReadPartyInvites() } : PartyInfo.None;

        var size = BlockSize(t.MemberWid, t.MemberLevel, t.MemberHp, t.MemberMp, t.MemberMaxHp, t.MemberMaxMp, t.MemberHasLocation,
            t.MemberLocation + 8, t.MemberClass);
        var read = new List<MemoryBlock>();
        for (var i = 0u; i < count; i++)
            if (MemoryBlock.TryRead(_memory, pointers.UInt32(i * 4), size, out var m))
                read.Add(m);

        var wids = read.Select(m => m.UInt32(t.MemberWid)).ToList();
        var missing = wids.Where(w => !_partyNames.ContainsKey(w)).ToList();
        if (missing.Count > 0 && DateTime.UtcNow - _partyNamesMissedAt > TimeSpan.FromSeconds(5))
        {
            foreach (var found in PartyNames(game, missing))
                if (found.Value.Length > 0)
                    _partyNames[found.Key] = found.Value;
            _partyNamesMissedAt = missing.All(_partyNames.ContainsKey) ? DateTime.MinValue : DateTime.UtcNow;
        }

        var members = read.Select(m =>
        {
            var wid = m.UInt32(t.MemberWid);
            return new PartyMember(wid, _partyNames.TryGetValue(wid, out var name) ? name : "", m.Int32(t.MemberLevel),
                m.Int32(t.MemberHp), m.Int32(t.MemberMaxHp), m.Int32(t.MemberMp), m.Int32(t.MemberMaxMp),
                m.Int32(t.MemberHasLocation) != 0 ? ReadPosition(m, t.MemberLocation) : null)
            {
                Class = t.MemberClass != 0 ? m.Int32(t.MemberClass) : null,
            };
        }).ToList();
        return new PartyInfo(leader, members) { FreeLoot = ReadFreeLoot(team) };
    }

    private bool? ReadFreeLoot(uint team)
    {
        var mode = _p.Party.Loot;
        if (mode == 0 || !_memory.TryReadUInt32(team + mode, out var value))
            return null;
        return (value & 0xFFFF) switch { 1 => true, 0 => false, _ => null };
    }

    // Список уведомлений клиента (мигающий значок), в нём — приглашения в пати и другие виды; берём только по имени вида
    private const int MaxInvites = 32;
    private const int MaxInviteTypeName = 32;

    /// <summary>Часы клиента для возраста приглашения (GetTickCount); в тестах подменяются.</summary>
    public Func<uint> TickCount { get; init; } = () => unchecked((uint)Environment.TickCount);

    private IReadOnlyList<PartyInvite> ReadPartyInvites()
    {
        var t = _p.Party;
        if (t.InviteEntrySize == 0 || t.InviteTypeName.Length == 0 || _roots.PartyInvites() is not { } root
            || !_memory.TryReadUInt32(root + t.InvitesList, out var begin) || !_memory.TryReadUInt32(root + t.InvitesList + 4, out var end)
            || end <= begin)
            return [];

        var count = (int)Math.Min((end - begin) / t.InviteEntrySize, MaxInvites);
        if (!MemoryBlock.TryRead(_memory, begin, count * (int)t.InviteEntrySize, out var block))
            return [];

        var now = TickCount();
        var wanted = System.Text.Encoding.ASCII.GetBytes(t.InviteTypeName);
        var invites = new List<PartyInvite>();
        for (var i = 0; i < count; i++)
        {
            var at = (uint)i * t.InviteEntrySize;
            if (!MemoryBlock.TryRead(_memory, block.UInt32(at + t.InviteType), Math.Min(wanted.Length + 1, MaxInviteTypeName), out var type)
                || !wanted.Select((b, k) => type.Byte((uint)k) == b).All(same => same) || type.Byte((uint)wanted.Length) != 0)
                continue;

            invites.Add(new PartyInvite(block.UInt32(at + t.InviteLeader), block.UInt32(at + t.InviteId),
                TimeSpan.FromMilliseconds(unchecked(now - block.UInt32(at + t.InviteBegan))),
                TimeSpan.FromMilliseconds(block.UInt32(at + t.InviteLife))));
        }

        return invites;
    }

    // Ники по WID из таблицы ников игры: корзины подряд, в каждой — цепочка узлов
    private Dictionary<uint, string> PartyNames(uint game, IReadOnlyCollection<uint> wids)
    {
        var t = _p.Party;
        var names = new Dictionary<uint, string>();
        if (t.NameTable == 0 || !_memory.TryReadUInt32(game + t.NameTable, out var begin)
            || !_memory.TryReadUInt32(game + t.NameTable + 4, out var end) || end <= begin || (end - begin) / 4 > MaxNameBuckets
            || !MemoryBlock.TryRead(_memory, begin, (int)(end - begin), out var buckets))
            return names;

        var nodeSize = BlockSize(NextNode, t.NameNodeWid, t.NameNodeName);
        for (var i = 0u; i < end - begin && names.Count < wids.Count; i += 4)
        {
            var node = buckets.UInt32(i);
            for (var chain = 0; node != 0 && chain < MaxChain && MemoryBlock.TryRead(_memory, node, nodeSize, out var n); chain++)
            {
                var wid = n.UInt32(t.NameNodeWid);
                if (wids.Contains(wid))
                    names[wid] = ReadName(n.UInt32(t.NameNodeName));
                node = n.UInt32(NextNode);
            }
        }

        return names;
    }

    /// <summary>
    /// Принятые задания, по порядку списка игры (родитель раньше своих подзаданий). Не входит в снимок мира — по требованию.
    /// null — заданий в профиле нет.
    /// </summary>
    public IReadOnlyList<QuestInfo>? ReadQuests()
    {
        var q = _p.Quests;
        if (_p.Host.Quests == 0 || q.EntrySize == 0)
            return null;

        var result = new List<QuestInfo>();
        ReadHost(GameAddress(), out var hostBlock);
        var book = Field(hostBlock, _p.Host.Quests);
        if (book == 0 || !_memory.TryReadUInt32(book + q.Active, out var list) || !MemoryBlock.TryRead(_memory, list, 1, out var head))
            return result;

        var count = Math.Min((int)head.Byte(0), MaxQuests);
        if (count == 0 || !MemoryBlock.TryRead(_memory, list + q.Entries, count * (int)q.EntrySize, out var entries))
            return result;

        var ids = new int[count];
        for (var i = 0; i < count; i++)
            ids[i] = entries.UInt16((uint)i * q.EntrySize + q.EntryId);

        for (var i = 0; i < count; i++)
        {
            var entry = (uint)i * q.EntrySize;
            var parent = entries.Byte(entry + q.EntryParent);
            // Запись не та (задание сдано, место в списке занято другим) — номер в ней не совпадёт
            if (ReadQuestTemplate(entries.UInt32(entry + q.EntryTemplate), ids[i], parent < count ? ids[parent] : 0,
                    k => entries.UInt16(entry + q.EntryKills + (uint)k * 2)) is { } quest)
                result.Add(q.EntryTaken == 0 || entries.UInt32(entry + q.EntryTaken) is var taken && taken == 0
                    ? quest
                    : quest with { TakenAt = DateTimeOffset.FromUnixTimeSeconds(taken) });
        }

        return result;
    }

    /// <summary>
    /// Сданные задания (<see cref="WorldState.QuestsDone"/>): номер и «провалено». В снимке — вместе с журналом
    /// (<see cref="WorldRequests.Quests"/>). null — в профиле их нет.
    /// </summary>
    public IReadOnlyList<QuestDone>? ReadQuestsDone()
    {
        var q = _p.Quests;
        if (_p.Host.Quests == 0 || q.Done == 0 || q.DoneSize == 0)
            return null;

        var result = new List<QuestDone>();
        ReadHost(GameAddress(), out var hostBlock);
        var book = Field(hostBlock, _p.Host.Quests);
        if (book == 0 || !_memory.TryReadUInt32(book + q.Done, out var list) || !MemoryBlock.TryRead(_memory, list, 2, out var head))
            return result;
        var count = (int)head.UInt16(0);
        if (count == 0 || count > MaxQuestsDone || !MemoryBlock.TryRead(_memory, list + q.DoneEntries, count * (int)q.DoneSize, out var entries))
            return result;
        for (var i = 0u; i < count; i++)
            result.Add(new QuestDone(entries.UInt16(i * q.DoneSize), (entries.Byte(i * q.DoneSize + q.DoneFlags) & 1) != 0));
        return result;
    }

    /// <summary>
    /// Полная таблица записей заданий игры: номер → адрес записи — и подзадания, и те, что выдаёт сервер сам (десятки тысяч, обход
    /// заметный — раз на клиент, не в снимок). null — в профиле её нет, список не найден или игра таблицу ещё грузит (вход в мир).
    /// </summary>
    public IReadOnlyDictionary<int, uint>? ReadQuestTable()
    {
        var q = _p.Quests;
        if (q.Table == 0 || q.TableNodeTemplate == 0 || _roots.QuestLists() is not { } variable)
            return null;

        var table = new Dictionary<int, uint>();
        if (!_memory.TryReadUInt32(variable, out var lists) || lists == 0
            || !_memory.TryReadUInt32(lists + q.Table, out var begin) || !_memory.TryReadUInt32(lists + q.Table + 4, out var end)
            || end <= begin || (end - begin) / 4 > MaxTableBuckets || !MemoryBlock.TryRead(_memory, begin, (int)(end - begin), out var buckets))
            return table;

        var nodeSize = BlockSize(NextNode, q.TableNodeId, q.TableNodeTemplate);
        for (var i = 0u; i < end - begin && table.Count < MaxTableQuests; i += 4)
        {
            var node = buckets.UInt32(i);
            // Цепочка длиннее MaxChain — кольцо или мусор: дальше не идём
            for (var chain = 0; node != 0 && chain < MaxChain && MemoryBlock.TryRead(_memory, node, nodeSize, out var n); chain++)
            {
                if (n.UInt32(q.TableNodeId) is var id and > 0 and <= ushort.MaxValue && n.UInt32(q.TableNodeTemplate) is var at and not 0)
                    table[(int)id] = at;
                node = n.UInt32(NextNode);
            }
        }
        return QuestTableWhole(table.Count) ? table : null;
    }

    // Прочитано столько записей, сколько в таблице по счётчику игры, — пока читали, она не менялась
    private bool QuestTableWhole(int read) => _p.Quests.TableCount == 0 || QuestTableStamp() is { } stamp && stamp.Count == read;

    /// <summary>
    /// Отпечаток полной таблицы заданий — дешёвая сверка «та же ли она» (<see cref="QuestChainsWatch"/>). null — в профиле таблицы или
    /// её счётчика нет либо не читается.
    /// </summary>
    public QuestTableStamp? QuestTableStamp()
    {
        var q = _p.Quests;
        return q.Table != 0 && q.TableCount != 0 && _roots.QuestLists() is { } variable && _memory.TryReadUInt32(variable, out var lists) && lists != 0
               && _memory.TryReadUInt32(lists + q.Table, out var begin) && _memory.TryReadUInt32(lists + q.Table + 4, out var end)
               && _memory.TryReadUInt32(lists + q.TableCount, out var count) ? new QuestTableStamp(begin, end, count) : null;
    }

    /// <summary>
    /// Связи всех заданий полной таблицы для цепочек (<see cref="QuestChains"/>): следующее после сдачи, предыдущие, классы.
    /// Тяжело — раз на клиент, в фоне. null — в профиле нет таблицы или предыдущих либо игра таблицу ещё грузит.
    /// </summary>
    public IReadOnlyList<QuestLink>? ReadQuestLinks()
    {
        var q = _p.Quests;
        if (q.PreviousCount == 0 || q.Previous == 0 || ReadQuestTable() is not { } table)
            return null;

        var size = BlockSize(q.Id, q.PreviousCount, q.Previous + MaxPreviousQuests * 4, q.ClassCount, q.Classes + MaxQuestClasses * 4,
            q.LeastPrevious, q.Award, q.CanRedo, q.NeedMoney);
        var links = new List<QuestLink>(table.Count);
        foreach (var (id, at) in table.Select(t => (t.Key, t.Value)))
        {
            if (!MemoryBlock.TryRead(_memory, at, size, out var t) || t.Int32(q.Id) != id)
                continue;
            List<int> Numbers(uint count, uint first, int max)
                => count == 0 || first == 0 ? []
                    : Enumerable.Range(0, Math.Min(Math.Max(t.Int32(count), 0), max)).Select(i => t.Int32(first + (uint)i * 4)).ToList();
            var next = q.Award != 0 && q.AwardNextQuest != 0 && t.UInt32(q.Award) is var award and not 0
                       && _memory.TryReadUInt32(award + q.AwardNextQuest, out var n) && n <= ushort.MaxValue ? (int)n : 0;
            var previous = Numbers(q.PreviousCount, q.Previous, MaxPreviousQuests);
            links.Add(new QuestLink(id, next, previous,
                q.LeastPrevious == 0 ? 0 : Math.Max(t.Int32(q.LeastPrevious), 0), Numbers(q.ClassCount, q.Classes, MaxQuestClasses))
            {
                Repurchase = q.CanRedo != 0 && q.NeedMoney != 0 && t.Byte(q.CanRedo) != 0 && t.Int32(q.NeedMoney) > 0
                             && GivesSameAgain(at, previous.Where(table.ContainsKey).Select(p => table[p])),
            });
        }
        // Запись не прочиталась или чужая, счётчик уже другой — игра начала грузить таблицу заново
        return links.Count == table.Count && QuestTableWhole(table.Count) ? links : null;
    }

    // Всё, что даёт задание, уже дали предыдущие (наградой или при взятии)
    private bool GivesSameAgain(uint quest, IEnumerable<uint> previous)
    {
        static IEnumerable<int> Rewards(QuestCard card) => (card.Quest.RewardChoices ?? []).SelectMany(c => c).Select(r => (int)r.Tid);
        if (ReadQuestCard(quest) is not { } card || Rewards(card).ToList() is not { Count: > 0 } rewards)
            return false;
        var had = previous.Select(ReadQuestCard).OfType<QuestCard>()
            .SelectMany(p => Rewards(p).Concat((p.GivenItems ?? []).Select(i => (int)i.Tid))).ToHashSet();
        return rewards.All(had.Contains);
    }

    /// <summary>
    /// Доступные задания — как вкладка «Доступные» окна «Задания», по порядку (прогресса у них нет). Не входит в снимок мира —
    /// по требованию. null — в профиле их нет или код с переменной не нашёлся.
    /// Игра сверяет этот список раз в несколько секунд, но заменяет, только когда появилось новое, — и «новое» ищет по минимальному
    /// уровню, а не по номеру; её окно «Задания» строит свой и этот не трогает. Поэтому сданное (<see cref="ReadQuestsDone"/>) убираем
    /// сами — кроме того, что берётся снова (<see cref="Brain.QuestQueue.ByJournal"/>), а точный ответ — у проверки игры
    /// (<see cref="Brain.QuestOffers"/>, для страницы — <see cref="Brain.PageOffers"/>).
    /// </summary>
    public IReadOnlyList<QuestInfo>? ReadAvailableQuests()
    {
        var q = _p.Quests;
        if (q.Available == 0 || _roots.QuestLists() is not { } variable)
            return null;

        var result = new List<QuestInfo>();
        if (!_memory.TryReadUInt32(variable, out var lists) || lists == 0
            || !_memory.TryReadUInt32(lists + q.Available, out var begin) || !_memory.TryReadUInt32(lists + q.Available + 4, out var end)
            || end <= begin)
            return result;

        var count = (int)Math.Min((end - begin) / 4, MaxAvailableQuests);
        if (!MemoryBlock.TryRead(_memory, begin, count * 4, out var pointers))
            return result;

        var done = new HashSet<int>((ReadQuestsDone() ?? []).Where(d => !d.Failed).Select(d => d.Id));
        for (var i = 0; i < count; i++)
        {
            var address = pointers.UInt32((uint)i * 4);
            if (ReadQuestTemplate(address, null, 0, null) is { } quest
                && !(done.Contains(quest.Id) && ReadQuestCard(address) is { } card && !Brain.QuestQueue.ByJournal(card)))
                result.Add(quest with { TimeLimitInside = SubtreeTimeLimit(address, quest.TimeLimit, 0) });
        }
        return result;
    }

    /// <summary>Задание с лимитом времени подзаданий (<see cref="QuestInfo.TimeLimitInside"/>): у кандидатов его не читаем — их сотни.</summary>
    public QuestInfo WithTimeLimitInside(QuestInfo quest)
        => QuestTemplateOf(quest.Id) is { } at ? quest with { TimeLimitInside = SubtreeTimeLimit(at, quest.TimeLimit, 0) } : quest;

    /// <summary>
    /// Кандидаты в «Доступные» (<see cref="WorldState.QuestCandidates"/>): все задания верхнего уровня, у которых уровень персонажа
    /// <paramref name="level"/> в границах записи, по порядку. null — в профиле их нет или код с переменной не нашёлся.
    /// </summary>
    public IReadOnlyList<QuestInfo>? ReadQuestCandidates(int level)
    {
        var q = _p.Quests;
        if (q.All == 0 || q.MinLevel == 0 || q.MaxLevel == 0 || _roots.QuestLists() is not { } variable)
            return null;

        var result = new List<QuestInfo>();
        if (level <= 0 || !_memory.TryReadUInt32(variable, out var lists) || lists == 0
            || !_memory.TryReadUInt32(lists + q.All, out var begin) || !_memory.TryReadUInt32(lists + q.All + 4, out var end)
            || end <= begin)
            return result;
        Forget(begin);

        var count = (int)Math.Min((end - begin) / 4, MaxAllQuests);
        if (!MemoryBlock.TryRead(_memory, begin, count * 4, out var pointers))
            return result;

        for (var i = 0; i < count; i++)
        {
            var address = pointers.UInt32((uint)i * 4);
            if (!_questLevels.TryGetValue(address, out var levels))
            {
                var size = BlockSize(q.MinLevel, q.MaxLevel, q.RebirthLevel);
                if (!MemoryBlock.TryRead(_memory, address, size, out var t))
                    continue;
                levels = (t.Int32(q.MinLevel), t.Int32(q.MaxLevel), q.RebirthLevel != 0 && t.UInt32(q.RebirthLevel) % 256 != 0);
                _questLevels[address] = levels;
            }

            // Как у окна: у заданий по уровню перерождения другой уровень — их не берём
            if (levels.Rebirth || (levels.Min > 0 && level < levels.Min) || (levels.Max > 0 && level > levels.Max))
                continue;
            if (!_questTemplates.TryGetValue(address, out var quest))
                _questTemplates[address] = quest = ReadQuestTemplate(address, null, 0, null) is { } read ? WithOptions(read, address) : null;
            if (quest is not null)
                result.Add(quest);
        }

        return result;
    }

    /// <summary>
    /// Уровни заданий верхнего уровня по названиям <paramref name="names"/> (правило «не брать» помнит только название); одно название у
    /// нескольких — от самого низкого до самого высокого. Обходит весь список — звать раз на название. null — списка нет (экран входа).
    /// </summary>
    public IReadOnlyDictionary<string, QuestLevels>? ReadQuestLevels(IEnumerable<string> names)
    {
        var q = _p.Quests;
        if (q.All == 0 || q.MinLevel == 0 || q.MaxLevel == 0 || _roots.QuestLists() is not { } variable
            || !_memory.TryReadUInt32(variable, out var lists) || lists == 0
            || !_memory.TryReadUInt32(lists + q.All, out var begin) || !_memory.TryReadUInt32(lists + q.All + 4, out var end) || end <= begin
            || !MemoryBlock.TryRead(_memory, begin, (int)Math.Min((end - begin) / 4, MaxAllQuests) * 4, out var pointers))
            return null;

        var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, QuestLevels>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0u; i < Math.Min((end - begin) / 4, MaxAllQuests); i++)
        {
            var address = pointers.UInt32(i * 4);
            var name = Color.Replace(_memory.ReadUnicodeString(address + q.Name, 32), "").Trim();
            if (!wanted.Contains(name) || !MemoryBlock.TryRead(_memory, address, BlockSize(q.MinLevel, q.MaxLevel), out var t))
                continue;
            var levels = QuestLevels.Of(t.Int32(q.MinLevel), t.Int32(q.MaxLevel));
            found[name] = !found.TryGetValue(name, out var was) || was == QuestLevels.None ? levels
                : levels == QuestLevels.None ? was
                : new(Math.Min(was.Min, levels.Min), was.Max == 0 || levels.Max == 0 ? 0 : Math.Max(was.Max, levels.Max));
        }
        return found;
    }

    // Открытые точки перса: указатель на номера (по 2 байта), следом — их число
    private HashSet<int>? ReadOpenWaypoints(uint host)
    {
        var at = _p.Teleports.OpenWaypoints;
        if (at == 0 || !MemoryBlock.TryRead(_memory, host + at, 8, out var head))
            return null;
        var count = (int)Math.Min(head.UInt32(4), MaxOpenWaypoints);
        var open = new HashSet<int>();
        if (count > 0 && MemoryBlock.TryRead(_memory, head.UInt32(0), count * 2, out var ids))
            for (var i = 0; i < count; i++)
                open.Add(ids.UInt16((uint)i * 2));
        return open;
    }

    // Точек в игре — 123, с запасом
    private const uint MaxOpenWaypoints = 1024;

    // Номер задания → адрес записи: строится при первой карточке и заново, когда игра пересоздала записи (Forget)
    private Dictionary<int, uint>? _questIndex;
    // Полная таблица заданий (номер → запись) для тех, кого нет среди «всех» и в журнале; null — ещё не читали
    private IReadOnlyDictionary<int, uint>? _table;
    // Какой таблица была при чтении: сменилась — прочитать заново. Не вышло (грузится) — не раньше _tableRetryAt: обход тяжёлый
    private QuestTableStamp? _tableStamp;
    private DateTime _tableRetryAt;
    // Начало списка всех заданий, при котором запомнены адреса записей
    private uint _questListBegin;

    // Перезаход в игру пересоздаёт записи заданий на новых адресах, старые — мусор: список переехал — забыть всё по адресам
    private void Forget(uint begin)
    {
        if (begin == _questListBegin)
            return;
        _questListBegin = begin;
        _questIndex = null;
        _table = null;
        _questTemplates.Clear();
        _questLevels.Clear();
    }

    private uint QuestListBegin()
    {
        var q = _p.Quests;
        return q.All != 0 && _roots.QuestLists() is { } variable && _memory.TryReadUInt32(variable, out var lists) && lists != 0
               && _memory.TryReadUInt32(lists + q.All, out var begin) ? begin : 0;
    }
    // Больше предыдущих заданий и классов запись не держит
    private const int MaxPreviousQuests = 20;
    private const int MaxQuestClasses = 12;
    private const int MaxQuestZones = 8;
    private const int MaxQuestText = 2048;

    /// <summary>
    /// Карточка задания <paramref name="id"/> — принятого или нет (<see cref="QuestCard"/>). Первый вызов обходит все записи и
    /// запоминает, где какая. null — записи нет или заданий нет в профиле.
    /// </summary>
    public QuestCard? ReadQuestCard(int id) => QuestTemplateOf(id) is { } at ? ReadQuestCard(at) : null;

    /// <summary>
    /// Адрес записи задания <paramref name="id"/>: среди «всех» и в журнале персонажа с подзаданиями (такие выдаёт сервер сам).
    /// Первый вызов обходит все записи и запоминает, где какая. null — нет такого или не читается.
    /// </summary>
    public uint? QuestTemplateOf(int id)
    {
        Forget(QuestListBegin());
        // Запись по адресу — уже другое задание (игра пересоздала записи) — строить заново
        if (_questIndex is not null && _questIndex.TryGetValue(id, out var known)
            && !(_memory.TryReadUInt32(known + _p.Quests.Id, out var stored) && stored == id))
            _questIndex = null;
        var index = _questIndex ?? new Dictionary<int, uint>();
        if (_questIndex is null)
        {
            foreach (var (number, address, _) in QuestTemplates())
                index[number] = address;
            // Списков ещё нет (клиент на экране входа) — не запоминать пустое
            if (index.Count > 0)
                _questIndex = index;
        }
        if (!index.ContainsKey(id))
        {
            // Нет среди «всех» (такие выдаёт сервер сам) — может быть в журнале: запись оттуда, с подзаданиями
            foreach (var (number, template) in JournalTemplates())
                IndexTree(index, number, template);
        }
        // Нет и в журнале — в полной таблице игры (звенья цепочек, которые выдаёт сервер)
        if (!index.ContainsKey(id) && InQuestTable(id) is { } listed)
            index[id] = listed;
        return index.TryGetValue(id, out var at) ? at : null;
    }

    // Запись задания по полной таблице. Таблица сменилась или по адресу уже другая запись (вход заново) — таблицу читаем ещё раз
    private uint? InQuestTable(int id)
    {
        for (var wrong = false; ; wrong = true)
        {
            if ((_table is null || wrong || QuestTableStamp() != _tableStamp) && DateTime.UtcNow >= _tableRetryAt)
            {
                var stamp = QuestTableStamp();
                if (ReadQuestTable() is { } read)
                    (_table, _tableStamp) = (read, stamp);
                else
                    _tableRetryAt = DateTime.UtcNow + QuestChainsWatch.Retry;
            }
            if (_table is null || !_table.TryGetValue(id, out var at))
                return null;
            if (_memory.TryReadUInt32(at + _p.Quests.Id, out var stored) && stored == id)
                return at;
            if (wrong)
            {
                // Срок ещё не наступил — таблицу сейчас не читали: не сдвигать, иначе при частых запросах он не наступит никогда
                if (DateTime.UtcNow >= _tableRetryAt)
                    _tableRetryAt = DateTime.UtcNow + QuestChainsWatch.Retry;
                return null;
            }
        }
    }

    // Запомнить запись и все её подзадания вглубь
    private void IndexTree(Dictionary<int, uint> index, int id, uint template, int depth = 0)
    {
        index[id] = template;
        if (depth >= 8)
            return;
        foreach (var child in Children(template))
            if (_memory.TryReadUInt32(child + _p.Quests.Id, out var number) && number is > 0 and <= ushort.MaxValue)
                IndexTree(index, (int)number, child, depth + 1);
    }

    // Принятые задания: номер и указатель на запись из списка игры (запись не проверяется)
    private List<(int Id, uint Template)> JournalTemplates()
    {
        var q = _p.Quests;
        var result = new List<(int, uint)>();
        if (_p.Host.Quests == 0 || q.EntrySize == 0)
            return result;
        ReadHost(GameAddress(), out var hostBlock);
        var book = Field(hostBlock, _p.Host.Quests);
        if (book == 0 || !_memory.TryReadUInt32(book + q.Active, out var list) || !MemoryBlock.TryRead(_memory, list, 1, out var head))
            return result;
        var count = Math.Min((int)head.Byte(0), MaxQuests);
        if (count == 0 || !MemoryBlock.TryRead(_memory, list + q.Entries, count * (int)q.EntrySize, out var entries))
            return result;
        for (var i = 0; i < count; i++)
            result.Add((entries.UInt16((uint)i * q.EntrySize + q.EntryId), entries.UInt32((uint)i * q.EntrySize + q.EntryTemplate)));
        return result;
    }

    /// <summary>Карточка задания по адресу его записи; null — запись не читается.</summary>
    public QuestCard? ReadQuestCard(uint address)
    {
        var q = _p.Quests;
        if (ReadQuestTemplate(address, null, ParentQuest(address), null) is not { } quest)
            return null;
        var size = BlockSize(q.Text, q.FinishType, q.SuggestedLevel, q.CanGiveUp, q.CanRedo, q.FailOnDeath, q.NeedItemCount, q.NeedItems,
            q.GivenItemCount, q.GivenItems, q.NeedMoney, q.NeedReputation, q.PreviousCount, q.Previous + MaxPreviousQuests * 4, q.ClassCount,
            q.Classes + MaxQuestClasses * 4, q.Frequency, q.NeedPeriod, q.MoneyWanted, q.Zones, q.ZoneCount, q.ZoneMap, q.WaitTime, q.MinLevel, q.MaxLevel, q.Award, q.AutoDeliver, q.DeliverInZone, q.DeliverMap,
            q.DeliverZoneCount, q.DeliverZones, q.ShowPrompt, q.Teamwork, q.TakenByParty, q.LeaveFails, q.LeastPrevious, q.RecordsDone, q.RandOne);
        if (!MemoryBlock.TryRead(_memory, address, size, out var t))
            return null;

        int? Int(uint offset) => offset == 0 ? null : t.Int32(offset);
        bool? Flag(uint offset) => offset == 0 ? null : t.Byte(offset) != 0;
        List<int>? Numbers(uint count, uint first, int max)
            => count == 0 || first == 0 ? null
                : Enumerable.Range(0, Math.Min(Math.Max(t.Int32(count), 0), max)).Select(i => t.Int32(first + (uint)i * 4)).ToList();
        List<QuestTarget>? Items(uint count, uint array)
            => count == 0 || array == 0 ? null : ReadQuestTargets(t.Int32(count), t.UInt32(array), q.ItemSize, q.ItemNeed, _ => null);

        string? text = null;
        if (q.Text != 0 && t.UInt32(q.Text) is var pointer and not 0)
            text = Color.Replace(ReadName(pointer, MaxQuestText), "").Trim();

        return new QuestCard(WithOptions(quest, address))
        {
            Text = text,
            // 2 — само, с подтверждением игрока
            ByNpc = q.FinishType == 0 ? null : t.Byte(q.FinishType) == 1,
            Frequency = Int(q.Frequency),
            NeedPeriod = Int(q.NeedPeriod),
            MinLevel = Int(q.MinLevel),
            MaxLevel = Int(q.MaxLevel),
            SuggestedLevel = Int(q.SuggestedLevel),
            CanGiveUp = Flag(q.CanGiveUp),
            CanRedo = Flag(q.CanRedo),
            FailOnDeath = Flag(q.FailOnDeath),
            Teamwork = Flag(q.Teamwork),
            TakenByParty = Flag(q.TakenByParty),
            LeaveFails = Flag(q.LeaveFails),
            NeedItems = Items(q.NeedItemCount, q.NeedItems),
            NeedMoney = Int(q.NeedMoney),
            NeedReputation = Int(q.NeedReputation),
            PreviousQuests = Numbers(q.PreviousCount, q.Previous, MaxPreviousQuests),
            LeastPrevious = Int(q.LeastPrevious),
            RandomOne = Flag(q.RandOne),
            RecordsDone = Flag(q.RecordsDone),
            Classes = Numbers(q.ClassCount, q.Classes, MaxQuestClasses),
            GivenItems = Items(q.GivenItemCount, q.GivenItems),
            MoneyWanted = Int(q.MoneyWanted),
            Zones = q.Zones == 0 || q.ZoneCount == 0 ? null : ReadZones(t.UInt32(q.Zones), t.Int32(q.ZoneCount)),
            ZoneMap = Int(q.ZoneMap),
            WaitSeconds = Int(q.WaitTime),
            AutoDeliver = Flag(q.AutoDeliver),
            DeliverZones = q.DeliverInZone == 0 || q.DeliverZones == 0 || q.DeliverZoneCount == 0 || t.Byte(q.DeliverInZone) == 0 ? null
                : ReadZones(t.UInt32(q.DeliverZones), t.Int32(q.DeliverZoneCount)),
            DeliverMap = q.DeliverInZone == 0 || t.Byte(q.DeliverInZone) == 0 ? null : Int(q.DeliverMap),
            ShowPrompt = Flag(q.ShowPrompt),
            Award = q.AwardExp == 0 || q.Award == 0 ? null : ReadAward(t.UInt32(q.Award)),
            Parts = Children(address).Select(c => ReadQuestTemplate(c, null, quest.Id, null)).Where(c => c is not null).ToList()!,
            Category = ReadQuestCategory(address),
        };
    }

    // Номер задания-родителя записи; 0 — верхнее (или указателя на родителя нет в профиле)
    private int ParentQuest(uint address)
        => _p.Quests.Parent != 0 && _memory.TryReadUInt32(address + _p.Quests.Parent, out var up) && up != 0
           && _memory.TryReadUInt32(up + _p.Quests.Id, out var id) && id <= ushort.MaxValue ? (int)id : 0;

    // Категория задания — у верхнего: окно игры кладёт подзадания в раздел верхнего (имени здесь нет — оно в строках клиента)
    private QuestCategory? ReadQuestCategory(uint address)
    {
        var q = _p.Quests;
        if (q.Category == 0)
            return null;
        for (var depth = 0; q.Parent != 0 && depth < 8 && _memory.TryReadUInt32(address + q.Parent, out var up) && up != 0; depth++)
            address = up;
        return _memory.TryReadUInt32(address + q.Category, out var id) && id < 1000 ? new QuestCategory((int)id) : null;
    }

    // Зоны задания: по 6 float — угол «от» (x, h, y) и угол «до»
    private List<QuestZone> ReadZones(uint array, int count)
    {
        var zones = new List<QuestZone>();
        count = Math.Min(Math.Max(count, 0), MaxQuestZones);
        if (array == 0 || count == 0 || !MemoryBlock.TryRead(_memory, array, count * 24, out var b))
            return zones;
        for (var i = 0u; i < count; i++)
            zones.Add(new QuestZone(ReadPosition(b, i * 24), ReadPosition(b, i * 24 + 12)));
        return zones;
    }

    private QuestAward? ReadAward(uint award)
    {
        var q = _p.Quests;
        if (award == 0 || !MemoryBlock.TryRead(_memory, award, BlockSize(q.AwardMoney, q.AwardExp, q.AwardSpirit, q.AwardReputation, q.AwardNextQuest), out var a))
            return null;
        return new QuestAward(a.Int32(q.AwardMoney), a.Int32(q.AwardExp), q.AwardSpirit == 0 ? 0 : a.Int32(q.AwardSpirit),
            q.AwardReputation == 0 ? 0 : a.Int32(q.AwardReputation)) { NextQuest = q.AwardNextQuest == 0 ? 0 : a.Int32(q.AwardNextQuest) };
    }

    // Подзадания записи по порядку (первое и дальше по соседям)
    private List<uint> Children(uint address)
    {
        var q = _p.Quests;
        var children = new List<uint>();
        if (q.FirstChild == 0 || q.NextSibling == 0 || !_memory.TryReadUInt32(address + q.FirstChild, out var child))
            return children;
        for (var n = 0; child != 0 && n < 64; n++)
        {
            children.Add(child);
            if (!_memory.TryReadUInt32(child + q.NextSibling, out child))
                break;
        }
        return children;
    }

    /// <summary>
    /// Все записи заданий: верхнего уровня и подзадания вглубь, по порядку дерева (тысячи записей — для Probe, не для снимка).
    /// Parent — адрес записи-родителя, 0 — верхний уровень.
    /// </summary>
    public IEnumerable<(int Id, uint Address, uint Parent)> QuestTemplates()
    {
        var q = _p.Quests;
        if (q.All == 0 || q.FirstChild == 0 || q.NextSibling == 0 || _roots.QuestLists() is not { } variable
            || !_memory.TryReadUInt32(variable, out var lists) || lists == 0
            || !_memory.TryReadUInt32(lists + q.All, out var begin) || !_memory.TryReadUInt32(lists + q.All + 4, out var end) || end <= begin)
            yield break;

        var count = (int)Math.Min((end - begin) / 4, MaxAllQuests);
        if (!MemoryBlock.TryRead(_memory, begin, count * 4, out var pointers))
            yield break;
        var stack = new Stack<(uint Address, uint Parent, int Depth)>();
        for (var i = count - 1; i >= 0; i--)
            stack.Push((pointers.UInt32((uint)i * 4), 0, 0));
        while (stack.Count > 0)
        {
            var (address, parent, depth) = stack.Pop();
            if (address == 0 || !_memory.TryReadUInt32(address + q.Id, out var number))
                continue;
            yield return ((int)number, address, parent);
            // Детей — в стек задом наперёд: выходят по порядку
            var children = new List<uint>();
            if (depth < 8 && _memory.TryReadUInt32(address + q.FirstChild, out var child))
                for (var n = 0; child != 0 && n < 64; n++)
                {
                    children.Add(child);
                    if (!_memory.TryReadUInt32(child + q.NextSibling, out child))
                        break;
                }
            for (var c = children.Count - 1; c >= 0; c--)
                stack.Push((children[c], address, depth + 1));
        }
    }

    // Задание «выполнить одно из подзаданий» — с подзаданиями-вариантами (по порядку, как в окне NPC)
    private QuestInfo WithOptions(QuestInfo quest, uint address)
    {
        var q = _p.Quests;
        if (q.ChooseOne == 0 || q.FirstChild == 0 || q.NextSibling == 0
            || !MemoryBlock.TryRead(_memory, address, BlockSize(q.ChooseOne, q.FirstChild), out var t) || t.Byte(q.ChooseOne) == 0)
            return quest;

        var options = new List<QuestInfo>();
        var child = t.UInt32(q.FirstChild);
        while (child != 0 && options.Count < MaxQuestTargets)
        {
            if (ReadQuestTemplate(child, null, quest.Id, null) is { } option)
                options.Add(option);
            if (!_memory.TryReadUInt32(child + q.NextSibling, out child))
                break;
        }

        return quest with { Options = options };
    }

    // Самый короткий лимит времени у задания и его подзаданий (по веткам вглубь); 0 — нигде нет
    private int SubtreeTimeLimit(uint address, int own, int depth)
    {
        var q = _p.Quests;
        var best = own;
        if (q.TimeLimit == 0 || q.FirstChild == 0 || q.NextSibling == 0 || depth > 3 || !_memory.TryReadUInt32(address + q.FirstChild, out var child))
            return best;
        for (var n = 0; child != 0 && n < MaxQuestTargets; n++)
        {
            if (_memory.TryReadUInt32(child + q.TimeLimit, out var limit))
            {
                var inner = SubtreeTimeLimit(child, (int)limit, depth + 1);
                if (inner > 0 && (best == 0 || inner < best))
                    best = inner;
            }
            if (!_memory.TryReadUInt32(child + q.NextSibling, out child))
                break;
        }
        return best;
    }

    // Запись задания: номер (с проверкой, если он известен), название, цель, кому сдать, мобы и предметы цели; не читается — null
    private QuestInfo? ReadQuestTemplate(uint address, int? id, int parent, Func<int, int>? kills)
    {
        var q = _p.Quests;
        var templateSize = BlockSize(q.Id, q.Goal, q.GiverNpc, q.AwardNpc, q.MonsterCount, q.Monsters, q.ItemCount, q.Items, q.TimeLimit, q.FinishType);
        if (!MemoryBlock.TryRead(_memory, address, templateSize, out var t))
            return null;
        var number = t.Int32(q.Id);
        if (id is { } expected ? number != expected : number is <= 0 or > ushort.MaxValue)
            return null;

        var goal = t.Int32(q.Goal);
        var monsters = ReadQuestTargets(t.Int32(q.MonsterCount), t.UInt32(q.Monsters), q.MonsterSize, 4,
            k => goal == QuestGoals.Kill && kills is not null ? kills(k) : null, q.MonsterDrop, q.MonsterDropNeed);
        var items = ReadQuestTargets(t.Int32(q.ItemCount), t.UInt32(q.Items), q.ItemSize, q.ItemNeed, _ => null);
        var name = Color.Replace(_memory.ReadUnicodeString(address + q.Name, 32), "").Trim();
        var (giver, award) = (Field(t, q.GiverNpc), Field(t, q.AwardNpc));
        // Сдаётся у NPC, а кому — в записи пусто (так у многих заданий, которые выдаёт сервер): кто принимает, знают списки NPC
        if (award == 0 && q.FinishType != 0 && t.Byte(q.FinishType) == 1)
            award = _turnIns.Npc(number, giver);
        return new QuestInfo(number, name, parent, goal, award, monsters, items)
        {
            GiverNpc = giver,
            RewardChoices = ReadRewardChoices(address),
            TimeLimit = q.TimeLimit == 0 ? 0 : Math.Max(0, t.Int32(q.TimeLimit)),
        };
    }

    // Награда на выбор: варианты и предметы в них; null — смещений нет в профиле или память не прочиталась
    private List<IReadOnlyList<RewardItem>>? ReadRewardChoices(uint template)
    {
        var q = _p.Quests;
        if (q.Award == 0 || q.AwardChoices == 0 || q.AwardChoiceSize == 0 || q.AwardItemSize == 0
            || !_memory.TryReadUInt32(template + q.Award, out var award))
            return null;
        if (award == 0)
            return [];
        if (!MemoryBlock.TryRead(_memory, award, BlockSize(q.AwardChoiceCount, q.AwardChoices), out var a))
            return null;

        var count = a.Int32(q.AwardChoiceCount);
        if (count <= 0)
            return [];
        if (count > MaxQuestTargets || !MemoryBlock.TryRead(_memory, a.UInt32(q.AwardChoices), count * (int)q.AwardChoiceSize, out var choices))
            return null;

        var result = new List<IReadOnlyList<RewardItem>>();
        for (var c = 0; c < count; c++)
        {
            var at = (uint)c * q.AwardChoiceSize;
            var items = new List<RewardItem>();
            var itemCount = Math.Min(choices.Int32(at + q.AwardChoiceItemCount), MaxQuestTargets);
            if (itemCount > 0 && MemoryBlock.TryRead(_memory, choices.UInt32(at + q.AwardChoiceItems), itemCount * (int)q.AwardItemSize, out var list))
                for (var i = 0; i < itemCount; i++)
                    items.Add(new RewardItem(list.UInt32((uint)i * q.AwardItemSize), list.Int32((uint)i * q.AwardItemSize + q.AwardItemCount)));
            result.Add(items);
        }

        return result;
    }

    private List<QuestTarget> ReadQuestTargets(int count, uint array, uint size, uint need, Func<int, int?> done, uint drop = 0,
        uint dropNeed = 0)
    {
        var result = new List<QuestTarget>();
        count = Math.Min(count, MaxQuestTargets);
        if (count <= 0 || size == 0 || !MemoryBlock.TryRead(_memory, array, count * (int)size, out var block))
            return result;

        for (var k = 0; k < count; k++)
        {
            var at = (uint)k * size;
            var item = drop != 0 && dropNeed != 0 && dropNeed + 4 <= size ? block.UInt32(at + drop) : 0;
            result.Add(new QuestTarget(block.UInt32(at), block.Int32(at + need), done(k))
            {
                DropItem = item,
                DropNeed = item != 0 ? block.Int32(at + dropNeed) : 0,
            });
        }

        return result;
    }

    private List<InventoryItem> ReadInventory(uint inventory, out int slots)
    {
        var result = new List<InventoryItem>();
        slots = 0;
        var inv = _p.Inventory;
        if (inventory == 0 || !MemoryBlock.TryRead(_memory, inventory, (int)Math.Max(inv.Items, inv.Size) + 4, out var bag))
            return result;

        var size = Math.Min(bag.Int32(inv.Size), MaxInventory);
        slots = Math.Max(size, 0);
        if (size <= 0 || !MemoryBlock.TryRead(_memory, bag.UInt32(inv.Items), size * 4, out var cells))
            return result;

        var itemSize = BlockSize(inv.ItemCategory, inv.ItemTid, inv.ItemCount, inv.ItemMaxCount, inv.ItemPrice,
            inv.ItemEquipMask == 0 ? 0 : inv.ItemEquipMask + 4, inv.ItemEssence, inv.FoodEssence);
        for (var slot = 0; slot < size; slot++)
        {
            var address = cells.UInt32((uint)slot * 4);
            if (!MemoryBlock.TryRead(_memory, address, itemSize, out var item))
                continue;

            var category = item.Int32(inv.ItemCategory);
            var tid = item.UInt32(inv.ItemTid);
            PotionInfo? potion = null;
            (int Loyalty, string? Name)? food = null;
            if (category == inv.CategoryPotion)
                potion = ReadPotion(item.UInt32(inv.ItemEssence));
            else if (category == inv.CategoryPetFood)
                food = ReadFood(tid, item.UInt32(inv.FoodEssence));

            var info = ReadItemInfo(tid, address);
            // Вещь (оружие, броня, украшение) — есть места, куда она надевается; у остальных предметов полей вещи нет
            var gear = inv.ItemEquipMask != 0 && (item.UInt32(inv.ItemEquipMask) | item.UInt32(inv.ItemEquipMask + 4)) != 0;
            var (now, max, noRepair) = gear ? ReadDurability(address) : default;
            result.Add(new InventoryItem(slot, tid, category, item.Int32(inv.ItemCount), potion, food?.Loyalty)
            {
                MaxCount = inv.ItemMaxCount == 0 ? 0 : item.Int32(inv.ItemMaxCount),
                Price = inv.ItemPrice == 0 ? 0 : item.Int32(inv.ItemPrice),
                Durability = now,
                MaxDurability = max,
                NoRepair = noRepair,
                Sockets = gear ? ReadSockets(address) : [],
                Addons = gear ? ReadAddons(address) : [],
                Wearable = gear,
                Maker = gear && inv.ItemMaker != 0 && _memory.TryReadUInt32(address + inv.ItemMaker, out var maker)
                    && ReadName(maker, 32).Trim() is { Length: > 0 } made ? made : null,
                Name = food?.Name ?? info.Name,
                Group = info.Group,
                IsPetEgg = inv.CategoryPetEgg != 0 && category == inv.CategoryPetEgg,
            });
        }

        return result;
    }

    // Прочность вещи (текущая, наибольшая, «не чинится»); полей нет в профиле или не прочлись — 0/0
    private (int Now, int Max, bool NoRepair) ReadDurability(uint item)
    {
        var inv = _p.Inventory;
        if (inv.ItemMaxDurability == 0 || !_memory.TryReadUInt32(item + inv.ItemDurability, out var now)
            || !_memory.TryReadUInt32(item + inv.ItemMaxDurability, out var max))
            return default;

        var noRepair = inv.ItemFlags != 0 && inv.FlagNoRepair != 0 && _memory.TryReadUInt32(item + inv.ItemFlags, out var flags)
            && (flags & inv.FlagNoRepair) != 0;
        return ((int)now, (int)max, noRepair);
    }

    /// <summary>Сколько самое большее ячеек, свойств и чисел у свойства: больше — значит, прочли не то.</summary>
    private const int MaxSockets = 8, MaxAddons = 32, MaxAddonParams = 3;

    // Ячейки вещи: tid камня, 0 — пустая
    private IReadOnlyList<uint> ReadSockets(uint item)
    {
        var inv = _p.Inventory;
        if (inv.ItemSockets == 0 || !_memory.TryReadUInt32(item + inv.ItemSockets, out var data)
            || !_memory.TryReadUInt32(item + inv.ItemSocketCount, out var count) || count == 0 || count > MaxSockets
            || !MemoryBlock.TryRead(_memory, data, (int)count * 4, out var block))
            return [];

        return Enumerable.Range(0, (int)count).Select(i => block.UInt32((uint)i * 4)).ToList();
    }

    // Дополнительные свойства вещи: номер свойства и его числа
    private IReadOnlyList<ItemAddon> ReadAddons(uint item)
    {
        var inv = _p.Inventory;
        if (inv.ItemAddons == 0 || inv.AddonSize == 0 || !_memory.TryReadUInt32(item + inv.ItemAddons, out var data)
            || !_memory.TryReadUInt32(item + inv.ItemAddonCount, out var count) || count == 0 || count > MaxAddons
            || !MemoryBlock.TryRead(_memory, data, (int)(count * inv.AddonSize), out var block))
            return [];

        var result = new List<ItemAddon>();
        for (var i = 0u; i < count; i++)
        {
            var at = i * inv.AddonSize;
            var n = Math.Min(Math.Max(block.Int32(at + inv.AddonParamCount), 0), MaxAddonParams);
            result.Add(new ItemAddon(block.Int32(at), Enumerable.Range(0, n).Select(p => block.Int32(at + inv.AddonParams + (uint)p * 4)).ToList()));
        }

        return result;
    }

    // Название и группа предмета сумки или банка. Описание — запись справочника, на которую указывает предмет (+0x0 — его tid);
    // где лежит указатель, у разных классов предметов разное, поэтому ищем его в начале предмета. Запись не меняется, пока клиент
    // запущен, — по tid ищем один раз (не прочли предмет — попробуем в другой раз)
    private (string? Name, string? Group) ReadItemInfo(uint tid, uint item)
    {
        var search = (int)_p.Inventory.EssenceSearch;
        if (search == 0)
            return default;
        if (_itemInfo.TryGetValue(tid, out var known))
            return known;
        if (!MemoryBlock.TryRead(_memory, item, search, out var b) && !MemoryBlock.TryRead(_memory, item, search /= 2, out b))
            return default;

        var listed = _p.LootGroups.FirstOrDefault(g => g.Tids.Contains(tid))?.Name;
        for (var offset = 0u; offset + 4 <= search; offset += 4)
        {
            var record = b.UInt32(offset);
            if (record < 0x10000 || record == item || !_memory.TryReadUInt32(record, out var id) || id != tid)
                continue;
            if (RecordName(record, out var essence) is not { } name)
                continue;

            var group = listed;
            if (group is null && essence is not null && _memory.TryReadUInt32(record + essence.Type, out var type))
                group = _p.LootGroups.FirstOrDefault(g => g.Types.Contains(type))?.Name;
            return _itemInfo[tid] = (name, group);
        }

        return _itemInfo[tid] = (null, listed);
    }

    // Название в записи справочника. Раскладки с типом (itemEssences) — название сразу за числом (тип, подтип), поэтому перед ним
    // два нулевых байта (старшие байты числа); у записи без типа название — сразу за tid. Пробуем с самого дальнего места: ближе
    // попадаются хвост названия или тип, прочитанный как буква
    private string? RecordName(uint record, out ItemEssenceOffsets? essence)
    {
        foreach (var e in _p.ItemEssences.Where(e => e.NameInRecord >= 2).OrderByDescending(e => e.NameInRecord))
        {
            if (_memory.TryReadUInt32(record + e.NameInRecord - 2, out var before) && (before & 0xFFFF) == 0
                && Printable(ReadName(record + e.NameInRecord, 32)) is { } typed)
            {
                essence = e;
                return typed;
            }
        }

        essence = null;
        return _p.Inventory.PlainName == 0 ? null : Printable(ReadName(record + _p.Inventory.PlainName, 32));
    }

    private static string? Printable(string text)
        => text.Trim().Length > 0 && text.All(ch => ch >= ' ' && ch != '\uFFFD') ? text.Trim() : null;

    // Описание корма в справочнике не меняется, пока клиент запущен, — по tid читаем один раз (не прочли — попробуем в другой раз)
    private (int Loyalty, string? Name)? ReadFood(uint tid, uint address)
    {
        if (_foods.TryGetValue(tid, out var known))
            return known;

        var f = _p.PetFood;
        if (address == 0 || !_memory.TryReadUInt32(address, out var id) || id != tid || !_memory.TryReadUInt32(address + f.Loyalty, out var loyalty))
            return null;
        var name = f.Name == 0 ? "" : ReadName(address + f.Name);
        return _foods[tid] = ((int)loyalty, name.Length > 0 ? name : null);
    }

    private PotionInfo? ReadPotion(uint essence)
    {
        var p = _p.Potion;
        if (!MemoryBlock.TryRead(_memory, essence, BlockSize(p.RequiredLevel, p.Hp, p.HpSeconds, p.Mp, p.MpSeconds), out var b))
            return null;

        return new PotionInfo(b.Int32(p.RequiredLevel), b.Int32(p.Hp), b.Int32(p.HpSeconds), b.Int32(p.Mp), b.Int32(p.MpSeconds));
    }

    // Номер скилла по указателю на его объект; 0 — не кастует (или объект не прочитался)
    private int ReadCastingSkill(uint skill)
        => skill != 0 && _memory.TryReadUInt32(skill + _p.Skill.Id, out var id) ? (int)id : 0;

    // passive — массив пассивных скиллов: объекты те же, только с отметкой SkillInfo.Passive
    private List<SkillInfo> ReadSkills(uint array, int count, bool passive = false)
    {
        var result = new List<SkillInfo>();
        count = Math.Min(count, MaxSkills);
        if (count <= 0 || !MemoryBlock.TryRead(_memory, array, count * 4, out var pointers))
            return result;

        var s = _p.Skill;
        var size = BlockSize(s.Id, s.Level, s.CooldownLeft, s.CooldownFull, s.Flags);
        for (var i = 0; i < count; i++)
        {
            if (!MemoryBlock.TryRead(_memory, pointers.UInt32((uint)i * 4), size, out var b))
                continue;

            var id = b.Int32(s.Id);
            var level = b.Int32(s.Level);
            var skill = pointers.UInt32((uint)i * 4);
            var cost = _costs.Read(skill, level);
            result.Add(new SkillInfo(id, level, b.Int32(s.CooldownLeft), b.Int32(s.CooldownFull), b.UInt32(s.Flags), _skillName(id))
            {
                Range = _ranges.Read(skill, level),
                ChiCost = cost.Chi,
                ManaCost = cost.Mana,
                Forms = cost.Forms,
                Kind = _skillKind(id),
                Passive = passive,
            });
        }

        return result;
    }

    private PetState? ReadPet(uint manager)
    {
        var m = _p.PetManager;
        if (manager == 0 || m.CageCount <= 0)
            return null;
        if (!MemoryBlock.TryRead(_memory, manager, BlockSize(m.ActiveCage, m.ActivePetWid, m.Cages + (uint)(m.CageCount - 1) * 4), out var b))
            return null;

        var cages = new List<PetInCage>();
        var pet = _p.Pet;
        for (var cage = 1; cage <= m.CageCount; cage++)
        {
            var address = b.UInt32(m.Cages + (uint)(cage - 1) * 4);
            if (!MemoryBlock.TryRead(_memory, address, BlockSize(pet.HpRatio, pet.Hunger, pet.Tid, pet.Essence, pet.Level), out var petBlock))
                continue;
            var tid = petBlock.UInt32(pet.Tid);
            var essence = pet.EssenceInhabit == 0 || pet.Essence == 0 ? null : ReadPetEssence(tid, petBlock.UInt32(pet.Essence));
            var level = (int)Field(petBlock, pet.Level);
            cages.Add(new PetInCage(cage, petBlock.Float(pet.HpRatio), petBlock.Int32(pet.Hunger))
            {
                Name = essence?.Name,
                Habitat = essence?.Habitat,
                Level = level,
                MaxHp = level > 0 && essence?.Hp is { } hp ? hp.MaxHp(level) : 0,
                Skills = ReadPetSkills(address),
            });
        }

        if (cages.Count == 0)
            return null;

        var active = b.Int32(m.ActiveCage);
        return new PetState(active >= 0 && active < m.CageCount ? active + 1 : null, b.UInt32(m.ActivePetWid), cages);
    }

    // Скиллы пета: ячейки подряд, пустая — номер 0
    private IReadOnlyList<SkillInfo> ReadPetSkills(uint pet)
    {
        var p = _p.Pet;
        if (p.Skills == 0 || p.SkillSlots == 0 || p.SkillStep == 0
            || !MemoryBlock.TryRead(_memory, pet + p.Skills, (int)(p.SkillSlots * p.SkillStep), out var b))
            return [];

        var skills = new List<SkillInfo>();
        for (var slot = 0u; slot < p.SkillSlots; slot++)
        {
            var at = slot * p.SkillStep;
            var id = b.Int32(at);
            if (id is <= 0 or > 0xFFFF)
                continue;
            skills.Add(new SkillInfo(id, b.Int32(at + p.SkillLevel), Math.Max(0, b.Int32(at + p.SkillCooldownLeft)),
                b.Int32(at + p.SkillCooldownFull), 0, _skillName(id)) { Kind = _skillKind(id) });
        }

        return skills;
    }

    // Запись питомца в справочнике не меняется, пока клиент запущен, — по tid читаем один раз (не нашли — попробуем в другой раз)
    private PetEssence? ReadPetEssence(uint tid, uint address)
    {
        if (_petEssences.TryGetValue(tid, out var known))
            return known;

        var p = _p.Pet;
        if (address == 0 || !MemoryBlock.TryRead(_memory, address, BlockSize(p.EssenceInhabit, p.EssenceLevelRequire, p.EssenceHpA, p.EssenceHpB, p.EssenceHpC),
                out var b) || b.UInt32(0) != tid)
            return null;

        var hp = p.EssenceLevelRequire == 0 || p.EssenceHpA == 0 || p.EssenceHpB == 0 || p.EssenceHpC == 0
            ? null
            : new PetHpFormula(b.Int32(p.EssenceLevelRequire), b.Float(p.EssenceHpA), b.Float(p.EssenceHpB), b.Float(p.EssenceHpC));
        return _petEssences[tid] = new PetEssence(ReadName(address + p.EssenceName), Habitats.FromGame(b.Int32(p.EssenceInhabit)), hp);
    }

    private sealed record PetEssence(string Name, Habitat? Habitat, PetHpFormula? Hp);

    /// <summary>Максимум HP пета, как его считает окно пета игры: всё во float — иначе на круглых числах разойдётся на 1.</summary>
    private sealed record PetHpFormula(int LevelRequire, float A, float B, float C)
    {
        public int MaxHp(int level) => (int)(float)((float)((float)(level - (float)(LevelRequire * B)) + C) * A);
    }

    private string ReadName(uint pointer, int maxChars = 64)
    {
        if (pointer == 0)
            return "";
        try
        {
            return _memory.ReadUnicodeString(pointer, maxChars);
        }
        catch (MemoryAccessException)
        {
            return "";
        }
    }

    private static Position ReadPosition(MemoryBlock b, uint offset) => new(b.Float(offset), b.Float(offset + 4), b.Float(offset + 8));

    // Копает ли — как сама игра: по работе «сбор» или по id ресурса; null — не знаем как. Обработчик «начало сбора» обычно
    // заводит работу «сбор» и id не пишет — по одному id бот не видел копания, бросал ресурс и думал, что его выкопал другой.
    // Прежний байт «0 — копает» не годился: в воде он 0 и без копания — бот без конца «прерывал копание» и стоял
    private bool? IsGathering(MemoryBlock b, HostOffsets h)
    {
        bool? byTarget = h.GatherTarget == 0 ? null : b.UInt32(h.GatherTarget) != 0;
        return byTarget == true ? true : HasGatherWork(b, h) ?? byTarget;
    }

    // Текущая работа персонажа — «сбор»; null — в профиле нет раскладки работ
    private bool? HasGatherWork(MemoryBlock b, HostOffsets h)
    {
        var work = _p.GatherWork;
        if (work.Current == 0 || h.WorkMan == 0)
            return null;
        // Не прочиталось (работа сменилась между чтениями) — «не копает»: на следующем снимке прочитается.
        // Работы списком — пустой список значит «не копает», а в массиве может лежать старая работа
        var manager = b.UInt32(h.WorkMan);
        if (work.CurrentCount != 0 && !(_memory.TryReadUInt32(manager + work.CurrentCount, out var count) && count != 0))
            return false;
        return _memory.TryReadUInt32(manager + work.Current, out var current) && current != 0
            && (work.CurrentCount == 0 || _memory.TryReadUInt32(current, out current) && current != 0)
            && _memory.TryReadUInt32(current + work.Type, out var type) && type == work.Gather
            && _memory.TryReadUInt32(current + work.Flag, out var flag) && (flag & 0xFF) != 0;
    }

    // Смещение 0 в профиле — «поле не найдено»: читать нечего (иначе прочиталось бы начало объекта, vtable)
    private static uint Field(MemoryBlock b, uint offset) => offset == 0 ? 0 : b.UInt32(offset);

    // Размер блока, в который влезают все поля (каждое — 4 байта)
    private static int BlockSize(params uint[] offsets) => (int)offsets.Max() + 4;
}
