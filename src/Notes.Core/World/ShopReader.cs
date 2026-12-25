using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;

namespace Notes.Core.World;

/// <summary>
/// Товар лавки NPC: вкладка <see cref="Page"/> (с 0, название — <see cref="PageTitle"/>) и место на ней <see cref="Slot"/>.
/// <see cref="Index"/> — место товара в лавке для пакета покупки. <see cref="Price"/> — цена штуки (null — не знаем: лавку не
/// открывали, а у вещи в справочнике цены не читаем). <see cref="Gear"/> — свойства, если это оружие или броня.
/// </summary>
public sealed record ShopGood(int Page, string? PageTitle, int Slot, int Index, uint Tid, string? Name)
{
    public int? Price { get; init; }
    public GearInfo? Gear { get; init; }
    /// <summary>Сколько сервер возьмёт за штуку, по справочнику (лавку открывать не нужно); null — цену этого вида вещей не знаем.</summary>
    public int? Cost { get; init; }
    /// <summary>Кроме монет нужен вклад гильдии или репутация.</summary>
    public bool NeedsMore { get; init; }
    /// <summary>Что лечит, если это банка (<see cref="PotionOffsets.Kind"/>).</summary>
    public PotionInfo? Potion { get; init; }
}

/// <summary>Торговец карты по файлу клиента: tid, место (одно из мест NPC) и его товары.</summary>
public sealed record Vendor(int Tid, string? Name, Position At, IReadOnlyList<ShopGood> Goods)
{
    /// <summary>Номер его лавки (услуга торговли, запись справочника); 0 — не знаем.</summary>
    public int Service { get; init; }
}

/// <summary>NPC карты по файлу клиента с нужной услугой (алхимик): tid, имя, место (одно из мест NPC).</summary>
public sealed record ServiceNpc(int Tid, string? Name, Position At);

/// <summary>Оружие, броня, украшение (ожерелье, пояс, кольцо), знак атаки или камень души (два последних не надеваются на место).</summary>
public enum GearKind { Weapon, Armor, Decoration, Rune, Stone }

/// <summary>
/// Оружие, броня или украшение из справочника: куда надевается (<see cref="EquipSlot"/>, место экипировки; у украшения — первое из
/// <see cref="EquipSlots"/>; -1 — не читается),
/// кому (маска классов, требования) и что даёт. Урон и защита — средние «от–до»; маг. защита — сумма средних пяти стихий.
/// </summary>
public sealed record GearInfo(uint Tid, string? Name, GearKind Kind, int EquipSlot)
{
    /// <summary>Вид: у оружия — группа (мечи, луки…), у брони — подтип (тяжёлый нагрудник, мантия…), у украшения — тип (кольцо…), у камня — подтип (рубиновый, янтарный…).</summary>
    public uint Group { get; init; }
    /// <summary>Уклонение (у украшений).</summary>
    public int Dodge { get; init; }
    public int Level { get; init; }
    public uint Classes { get; init; }
    public int Strength { get; init; }
    public int Agility { get; init; }
    public int Energy { get; init; }
    public int Vitality { get; init; }
    public int DamageLow { get; init; }
    public int DamageHigh { get; init; }
    public int MagicDamageLow { get; init; }
    public int MagicDamageHigh { get; init; }
    public int Defence { get; init; }
    public int MagicDefence { get; init; }
    public int Hp { get; init; }
    public int Mp { get; init; }
    /// <summary>Цена покупки у NPC (из справочника); 0 — не знаем.</summary>
    public int ShopPrice { get; init; }
    /// <summary>Привязывается при надевании (после — не передать и не продать): бот такое сам не надевает.</summary>
    public bool BindsOnEquip { get; init; }
    /// <summary>Подтип оружия (лук, арбалет, праща, меч…: от него снаряды и скиллы класса); 0 — не читаем или не оружие.</summary>
    public uint SubType { get; init; }
    /// <summary>Места экипировки маской (бит = место; у кольца — два); 0 — не читаем (у оружия и брони — только <see cref="EquipSlot"/>).</summary>
    public uint EquipSlots { get; init; }
}

/// <summary>
/// Лавки NPC и свойства вещей из справочника игры (<see cref="ShopOffsets"/>, <see cref="GearOffsets"/>). Справочник не
/// меняется, пока клиент запущен: товары NPC и вещи читаем по одному разу.
/// </summary>
public sealed class ShopReader(IMemory memory, GameRoots roots, ProfileData profile)
{
    // Больше вкладок и мест у лавки клиент не знает — с запасом
    private const uint MaxPages = 16;
    private const uint MaxGoods = 64;
    private readonly ElementRecords _records = new(memory, roots, profile);
    private readonly Dictionary<uint, IReadOnlyList<ShopGood>?> _byNpc = [];
    private readonly Dictionary<uint, GearInfo?> _gear = [];
    private readonly Dictionary<uint, string?> _names = [];
    private readonly Dictionary<uint, PotionInfo?> _potions = [];

    /// <summary>Читает ли сервер лавки (всё нужное есть в профиле).</summary>
    public bool Known => profile.Shop.NpcService != 0 && profile.Shop.ServiceKind != 0 && _records.Known;

    /// <summary>Товары NPC по его записи (npc.essence); null — не торговец или не читается. Цен здесь нет — см. <see cref="WithPrices"/>.</summary>
    public IReadOnlyList<ShopGood>? Goods(uint npcRecord)
    {
        var s = profile.Shop;
        if (npcRecord == 0 || !Known)
            return null;
        if (_byNpc.TryGetValue(npcRecord, out var known))
            return known;
        try
        {
            if (!memory.TryReadUInt32(npcRecord + s.NpcService, out var service))
                return null;
            return _byNpc[npcRecord] = service == 0 ? null : ReadGoods(service);
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Товары NPC по его tid (как <see cref="Goods"/>); <paramref name="sameKindAs"/> — tid любого NPC: запись другого вида (моб,
    /// вещь) — не торговец.
    /// </summary>
    public IReadOnlyList<ShopGood>? GoodsOf(int tid, int sameKindAs)
    {
        try
        {
            uint npcKind = 0;
            if (tid <= 0 || sameKindAs > 0 && _records.Find((uint)sameKindAs, out npcKind) is null
                || _records.Find((uint)tid, out var kind) is not { } record || sameKindAs > 0 && kind != npcKind)
                return null;
            return Goods(record);
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }

    /// <summary>Номер лавки NPC (услуга торговли) по его tid; 0 — не торговец, не NPC (вид записи не как у <paramref name="sameKindAs"/>) или не читается.</summary>
    public uint SellServiceOf(int tid, int sameKindAs) => ServiceOf(tid, sameKindAs, profile.Shop.NpcService);

    /// <summary>Номер услуги изготовления NPC по его tid (<see cref="ShopOffsets.NpcMakeService"/>); 0 — нет или не читается.</summary>
    public uint MakeServiceOf(int tid, int sameKindAs) => ServiceOf(tid, sameKindAs, profile.Shop.NpcMakeService);

    private uint ServiceOf(int tid, int sameKindAs, uint offset)
    {
        try
        {
            uint npcKind = 0;
            if (offset == 0 || tid <= 0 || _records.Find((uint)sameKindAs, out npcKind) is null
                || _records.Find((uint)tid, out var kind) is not { } record || kind != npcKind)
                return 0;
            return memory.TryReadUInt32(record + offset, out var service) ? service : 0;
        }
        catch (MemoryAccessException)
        {
            return 0;
        }
    }

    /// <summary>Банка по tid: запись вида <see cref="PotionOffsets.Kind"/> — те же поля, что у описания банки в сумке; null — не банка.</summary>
    public PotionInfo? Potion(uint tid)
    {
        var p = profile.Potion;
        if (p.Kind == 0)
            return null;
        if (_potions.TryGetValue(tid, out var known))
            return known;
        try
        {
            return _potions[tid] = _records.Find(tid, out var kind) is { } record && kind == p.Kind
                ? new PotionInfo(memory.ReadInt32(record + p.RequiredLevel), memory.ReadInt32(record + p.Hp), memory.ReadInt32(record + p.HpSeconds),
                    memory.ReadInt32(record + p.Mp), memory.ReadInt32(record + p.MpSeconds))
                : null;
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Цены покупки: у предметов лавки, которые клиент раскладывает, когда она открыта (<see cref="ShopOffsets.HostPacks"/>);
    /// годятся, только если на всех местах те же tid, что у этого NPC (иначе там лавка другого). Нет — цена из справочника у
    /// оружия и брони.
    /// </summary>
    public IReadOnlyList<ShopGood> WithPrices(IReadOnlyList<ShopGood> goods, uint host)
    {
        var packs = PackPrices(host, goods);
        var result = new List<ShopGood>(goods.Count);
        foreach (var g in goods)
        {
            var price = packs is not null && packs.TryGetValue(g.Index, out var p) ? p : g.Gear?.ShopPrice is > 0 and var shop ? shop : (int?)null;
            result.Add(g with { Price = price });
        }
        return result;
    }

    /// <summary>Оружие или броня по tid; null — не оружие и не броня (или не читается).</summary>
    public GearInfo? Gear(uint tid) => Wearable(tid) is { Kind: GearKind.Weapon or GearKind.Armor } gear ? gear : null;

    /// <summary>Оружие, броня, украшение, знак атаки или камень души по tid; null — другое (или не читается).</summary>
    public GearInfo? Wearable(uint tid)
    {
        if (_gear.TryGetValue(tid, out var known))
            return known;
        try
        {
            return _gear[tid] = ReadGear(tid);
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Всё оружие, броня и украшения справочника (для требований вещей по уровням, <see cref="Brain.Develop.StatFloor"/>): читается
    /// раз — справочник не меняется, пока клиент запущен; не читается — пусто (и в следующий раз пробуем снова).
    /// </summary>
    public IReadOnlyList<GearInfo> AllGear()
    {
        // Окно и мозг спрашивают из разных потоков — обходить таблицу один раз
        lock (_allGate)
        {
            if (_all is not null)
                return _all;
            var g = profile.Gear;
            try
            {
                var all = new List<GearInfo>();
                foreach (var kind in new[] { g.WeaponKind, g.ArmorKind, g.DecorationKind }.Where(k => k != 0))
                    all.AddRange(_records.Keys(kind).Select(Wearable).OfType<GearInfo>());
                return _all = all;
            }
            catch (MemoryAccessException)
            {
                return [];
            }
        }
    }

    private readonly object _allGate = new();

    private IReadOnlyList<GearInfo>? _all;

    /// <summary>Название вещи по tid (записи с типом — <see cref="ProfileData.ItemEssences"/>, без типа — сразу за tid); null — нет.</summary>
    public string? Name(uint tid)
    {
        if (_names.TryGetValue(tid, out var known))
            return known;
        try
        {
            return _names[tid] = _records.Find(tid, out _) is { } record ? RecordName(record) : null;
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }

    private IReadOnlyList<ShopGood>? ReadGoods(uint service)
    {
        var s = profile.Shop;
        if (_records.Find(service, out var kind) is not { } record || kind != s.ServiceKind)
            return null;
        var goods = new List<ShopGood>();
        var pages = Math.Min(s.PageCount, MaxPages);
        var count = Math.Min(s.GoodsCount, MaxGoods);
        for (uint page = 0; page < pages; page++)
        {
            var at = record + s.Pages + page * s.PageSize;
            var block = MemoryBlock.Read(memory, at, (int)(s.Goods + count * s.GoodSize));
            var title = Text(block, s.PageTitle, 16);
            var pageNeeds = s.PageNeeds != 0 && Enumerable.Range(0, 3).Any(i => block.Int32(s.PageNeeds + (uint)i * 4) != 0);
            for (uint slot = 0; slot < count; slot++)
            {
                var tid = block.UInt32(s.Goods + slot * s.GoodSize);
                if (tid == 0)
                    continue;
                goods.Add(new ShopGood((int)page, title, (int)slot, (int)(page * count + slot), tid, Name(tid))
                {
                    Gear = Gear(tid), Potion = Potion(tid), Cost = Cost(tid),
                    NeedsMore = pageNeeds || s.GoodNeeds != 0 && (block.Int32(s.Goods + slot * s.GoodSize + s.GoodNeeds) | block.Int32(s.Goods + slot * s.GoodSize + s.GoodNeeds + 4)) != 0,
                });
            }
        }
        return goods;
    }

    // Цена покупки по справочнику: у экипировки — её поле, у остальных видов — своё (ShopOffsets.ItemPrices)
    private int? Cost(uint tid)
    {
        var price = Wearable(tid)?.ShopPrice ?? 0;
        if (price <= 0 && _records.Find(tid, out var kind) is { } record && profile.Shop.ItemPrices.TryGetValue((int)kind, out var at) && at != 0)
            price = memory.ReadInt32(record + at);
        return price > 0 ? Brain.Quests.QuestGoods.Charge(price) : null;
    }

    /// <summary>Запись <paramref name="tid"/> — NPC (вид — <see cref="TurnInOffsets.NpcKind"/>).</summary>
    public bool IsNpc(int tid)
    {
        try
        {
            return tid > 0 && profile.TurnIn.NpcKind != 0 && _records.Find((uint)tid, out var kind) is not null && kind == profile.TurnIn.NpcKind;
        }
        catch (MemoryAccessException)
        {
            return false;
        }
    }

    // Цены с открытой лавки: место товара → цена штуки; null — лавка не открыта или в ней товары другого NPC
    private Dictionary<int, int>? PackPrices(uint host, IReadOnlyList<ShopGood> goods)
    {
        var s = profile.Shop;
        var inv = profile.Inventory;
        if (host == 0 || s.HostPacks == 0 || s.ItemBuyPrice == 0 || goods.Count == 0)
            return null;
        try
        {
            var prices = new Dictionary<int, int>();
            foreach (var g in goods)
            {
                var pack = memory.ReadUInt32(host + s.HostPacks + (uint)g.Page * 4);
                if (pack == 0 || memory.ReadInt32(pack + inv.Size) <= g.Slot)
                    return null;
                var item = memory.ReadUInt32(memory.ReadUInt32(pack + inv.Items) + (uint)g.Slot * 4);
                if (item == 0 || memory.ReadUInt32(item + inv.ItemTid) != g.Tid)
                    return null;
                prices[g.Index] = memory.ReadInt32(item + s.ItemBuyPrice);
            }
            return prices;
        }
        catch (MemoryAccessException)
        {
            return null;
        }
    }

    private GearInfo? ReadGear(uint tid)
    {
        var g = profile.Gear;
        if (g.WeaponKind == 0 && g.ArmorKind == 0 && g.DecorationKind == 0 && g.RuneKind == 0 && g.StoneKind == 0
            || _records.Find(tid, out var kind) is not { } record)
            return null;
        if (g.RuneKind != 0 && kind == g.RuneKind && g.RuneDamageType != 0)
        {
            var b = MemoryBlock.Read(memory, record, (int)_records.SizeOf(kind));
            var bonus = b.Int32(g.RuneDamage);
            var magic = b.Int32(g.RuneDamageType) == 1;
            // Знак надевает любой класс; своё или чужое решает тип урона
            return new GearInfo(tid, RecordName(record), GearKind.Rune, -1)
            {
                Classes = uint.MaxValue,
                DamageLow = magic ? 0 : bonus, DamageHigh = magic ? 0 : bonus,
                MagicDamageLow = magic ? bonus : 0, MagicDamageHigh = magic ? bonus : 0,
            };
        }
        if (g.StoneKind != 0 && kind == g.StoneKind && g.MajorType != 0)
            return new GearInfo(tid, RecordName(record), GearKind.Stone, -1)
            {
                Group = MemoryBlock.Read(memory, record, (int)_records.SizeOf(kind)).UInt32(g.MajorType), Classes = uint.MaxValue,
            };
        if (kind == g.WeaponKind && g.WeaponDamage != 0)
        {
            var size = _records.SizeOf(kind);
            var b = MemoryBlock.Read(memory, record, (int)size);
            var req = g.WeaponRequirements;
            return new GearInfo(tid, RecordName(record), GearKind.Weapon, 0)
            {
                Group = g.MajorType == 0 ? 0 : b.UInt32(g.MajorType),
                SubType = g.SubType == 0 ? 0 : b.UInt32(g.SubType),
                Level = b.Int32(g.WeaponLevel),
                Classes = b.UInt32(g.WeaponClasses),
                Strength = b.Int32(req), Agility = b.Int32(req + 4), Energy = b.Int32(req + 8), Vitality = b.Int32(req + 12),
                // Урон: нижний, верхний «от», верхний «до» — берём нижний и верхний «до»
                DamageLow = b.Int32(g.WeaponDamage), DamageHigh = b.Int32(g.WeaponDamage + 8),
                MagicDamageLow = b.Int32(g.WeaponMagicDamage), MagicDamageHigh = b.Int32(g.WeaponMagicDamage + 8),
                ShopPrice = g.WeaponShopPrice == 0 ? 0 : b.Int32(g.WeaponShopPrice),
                BindsOnEquip = Binds(b, g.WeaponProcType),
            };
        }
        if (kind == g.ArmorKind && g.ArmorDefence != 0)
        {
            var size = _records.SizeOf(kind);
            var b = MemoryBlock.Read(memory, record, (int)size);
            var slot = LowestSlot(EquipMask(b.UInt32(g.SubType)));
            if (slot < 0)
                return null;
            var req = g.ArmorRequirements;
            var magic = 0;
            for (uint i = 0; i < 5; i++)
                magic += Average(b, g.ArmorMagicDefences + i * 8);
            return new GearInfo(tid, RecordName(record), GearKind.Armor, slot)
            {
                Group = b.UInt32(g.SubType),
                Level = b.Int32(g.ArmorLevel),
                Classes = b.UInt32(g.ArmorClasses),
                Strength = b.Int32(req), Agility = b.Int32(req + 4), Energy = b.Int32(req + 8), Vitality = b.Int32(req + 12),
                Defence = Average(b, g.ArmorDefence),
                MagicDefence = magic,
                Hp = g.ArmorHp == 0 ? 0 : Average(b, g.ArmorHp),
                Mp = g.ArmorMp == 0 ? 0 : Average(b, g.ArmorMp),
                ShopPrice = g.ArmorShopPrice == 0 ? 0 : b.Int32(g.ArmorShopPrice),
                BindsOnEquip = Binds(b, g.ArmorProcType),
            };
        }
        if (kind == g.DecorationKind && g.DecorationDefence != 0)
        {
            var size = _records.SizeOf(kind);
            var b = MemoryBlock.Read(memory, record, (int)size);
            var req = g.DecorationRequirements;
            var magic = 0;
            for (uint i = 0; i < 5; i++)
                magic += Average(b, g.DecorationMagicDefences + i * 8);
            var mask = g.SubType == 0 ? 0 : EquipMask(b.UInt32(g.SubType));
            return new GearInfo(tid, RecordName(record), GearKind.Decoration, LowestSlot(mask))
            {
                EquipSlots = mask,
                Group = g.MajorType == 0 ? 0 : b.UInt32(g.MajorType),
                Level = b.Int32(g.DecorationLevel),
                Classes = b.UInt32(g.DecorationClasses),
                Strength = b.Int32(req), Agility = b.Int32(req + 4), Energy = b.Int32(req + 8), Vitality = b.Int32(req + 12),
                // Урон у украшения — пара «от–до» (не три поля, как у оружия)
                DamageLow = b.Int32(g.DecorationDamage), DamageHigh = b.Int32(g.DecorationDamage + 4),
                MagicDamageLow = b.Int32(g.DecorationMagicDamage), MagicDamageHigh = b.Int32(g.DecorationMagicDamage + 4),
                Defence = Average(b, g.DecorationDefence),
                MagicDefence = magic,
                Dodge = g.DecorationDodge == 0 ? 0 : Average(b, g.DecorationDodge),
                ShopPrice = g.DecorationShopPrice == 0 ? 0 : b.Int32(g.DecorationShopPrice),
                BindsOnEquip = Binds(b, g.DecorationProcType),
            };
        }
        return null;
    }

    // Маска мест экипировки в записи подтипа брони или украшения; 0 — не читается
    private uint EquipMask(uint subType)
    {
        var g = profile.Gear;
        return g.SubTypeEquipMask != 0 && _records.Find(subType, out _) is { } record && memory.TryReadUInt32(record + g.SubTypeEquipMask, out var mask)
            ? mask
            : 0;
    }

    /// <summary>Место — младший бит маски мест; маски нет — -1.</summary>
    public static int LowestSlot(uint mask)
    {
        if (mask == 0)
            return -1;
        var slot = 0;
        while ((mask & 1) == 0)
        {
            mask >>= 1;
            slot++;
        }
        return slot;
    }

    // Бит «привязывается при надевании» в маске свойств вещи; места в профиле нет — не знаем (false)
    private const uint BindOnEquip = 0x40;
    private static bool Binds(MemoryBlock b, uint at) => at != 0 && (b.UInt32(at) & BindOnEquip) != 0;

    private static int Average(MemoryBlock b, uint at) => (b.Int32(at) + b.Int32(at + 4)) / 2;

    // Название в записи: раскладки с типом — с самого дальнего места (перед названием два нулевых байта старших байтов числа),
    // без типа — сразу за tid (inventory.plainName)
    private string? RecordName(uint record)
    {
        foreach (var e in profile.ItemEssences.OrderByDescending(e => e.NameInRecord))
        {
            if (e.NameInRecord < 2 || !memory.TryReadUInt32(record + e.NameInRecord - 2, out var before) || (before & 0xFFFF) != 0)
                continue;
            if (Printable(ReadText(record + e.NameInRecord)) is { } typed)
                return typed;
        }
        return profile.Inventory.PlainName == 0 ? null : Printable(ReadText(record + profile.Inventory.PlainName));
    }

    private string ReadText(uint address)
        => MemoryBlock.TryRead(memory, address, 64, out var b) ? Text(b, 0, 64) ?? "" : "";

    private static string? Printable(string text)
        => text.Trim().Length > 0 && text.All(ch => ch >= ' ' && ch != '�') ? text.Trim() : null;

    // Строка UTF-16 внутри блока, не длиннее maxBytes
    private static string? Text(MemoryBlock block, uint offset, uint maxBytes)
    {
        var chars = new StringBuilder();
        for (uint i = 0; i + 1 < maxBytes; i += 2)
        {
            var c = (char)block.UInt16(offset + i);
            if (c == '\0')
                break;
            chars.Append(c);
        }
        return chars.Length == 0 ? null : chars.ToString();
    }
}
