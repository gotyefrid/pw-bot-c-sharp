using System.Linq;
using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Лавка NPC и оружие/броня из справочника в памяти (раскладка — как в comeback146.jsonc).</summary>
public class ShopReaderTests
{
    private const uint BasePointer = 0x0100_0000;
    private const uint Base = 0x0200_0000;
    private const uint Manager = 0x0300_0000;
    private const uint Buckets = 0x0310_0000;
    private const uint RecordArrays = 0x0320_0000;
    private const uint RecordSizes = 0x0330_0000;
    private const uint Nodes = 0x0340_0000;
    public const uint NpcRecord = 0x0400_0000;
    private const uint Host = 0x0500_0000;

    private const uint ServiceId = 2241, ArmorSubType = 127;
    public const uint SwordTid = 36, ArmorTid = 133;

    private static readonly ProfileData Profile = new ProfileCatalog().Load("comeback146").Data;
    private readonly MemoryImage _memory = new();
    private uint _nextNode = Nodes;

    public ShopReaderTests()
    {
        var e = Profile.ElementData;
        _memory.WriteUInt32(BasePointer, Base);
        _memory.WriteUInt32(Base + e.Manager, Manager);
        // Одна ячейка хэша: все записи — цепочкой
        _memory.WriteUInt32(Manager + e.Table + e.BucketCount, 1);
        _memory.WriteUInt32(Manager + e.Table + e.Buckets, Buckets);
        _memory.WriteUInt32(Buckets, 0);
        _memory.WriteUInt32(Manager + e.Records, RecordArrays);
        _memory.WriteUInt32(Manager + e.RecordSizes, RecordSizes);

        var s = Profile.Shop;
        var g = Profile.Gear;
        _memory.WriteUInt32(NpcRecord + s.NpcService, ServiceId);

        // Лавка: вкладка 0 «Мечи» — меч на месте 0, места 1…7 пустые, на месте 8 — ещё меч; вкладка 1 «Верх» — доспех на месте 2
        var service = Record(ServiceId, s.ServiceKind, 0xD28);
        Text(service + s.Pages + s.PageTitle, "Мечи");
        _memory.WriteUInt32(service + s.Pages + s.Goods, SwordTid);
        _memory.WriteUInt32(service + s.Pages + s.Goods + 8 * s.GoodSize, SwordTid);
        Text(service + s.Pages + s.PageSize + s.PageTitle, "Верх");
        _memory.WriteUInt32(service + s.Pages + s.PageSize + s.Goods + 2 * s.GoodSize, ArmorTid);

        var sword = Record(SwordTid, g.WeaponKind, 0x590);
        _memory.WriteUInt32(sword + 4, 1);
        Text(sword + 0xC, "Парные мечи");
        _memory.WriteUInt32(sword + g.WeaponRequirements, 6);
        _memory.WriteUInt32(sword + g.WeaponRequirements + 4, 5);
        _memory.WriteUInt32(sword + g.WeaponClasses, 0xFFF);
        _memory.WriteUInt32(sword + g.WeaponLevel, 2);
        _memory.WriteUInt32(sword + g.WeaponDamage, 10);
        _memory.WriteUInt32(sword + g.WeaponDamage + 4, 18);
        _memory.WriteUInt32(sword + g.WeaponDamage + 8, 20);
        _memory.WriteUInt32(sword + g.WeaponShopPrice, 80);

        var armor = Record(ArmorTid, g.ArmorKind, 0x46C);
        _memory.WriteUInt32(armor + 4, 125);
        _memory.WriteUInt32(armor + g.SubType, ArmorSubType);
        Text(armor + 0xC, "Броня-бригантина");
        _memory.WriteUInt32(armor + g.ArmorClasses, 0xFFF);
        _memory.WriteUInt32(armor + g.ArmorDefence, 60);
        _memory.WriteUInt32(armor + g.ArmorDefence + 4, 64);
        for (uint i = 0; i < 10; i++)
            _memory.WriteUInt32(armor + g.ArmorMagicDefences + i * 4, 25);
        _memory.WriteUInt32(armor + g.ArmorHp, 10);
        _memory.WriteUInt32(armor + g.ArmorHp + 4, 10);
        _memory.WriteUInt32(armor + g.ArmorShopPrice, 400);

        // Подтип доспеха: маска мест 16 — место 4
        var subType = Record(ArmorSubType, 6, 0x48);
        _memory.WriteUInt32(subType + g.SubTypeEquipMask, 16);
    }

    public ShopReader Reader() => new(_memory, new GameRoots(_memory, BasePointer, Profile), Profile);

    // Запись справочника: свой массив на каждый вид, номер в массиве — 0
    private uint Record(uint key, uint kind, uint size)
    {
        var e = Profile.ElementData;
        var record = 0x0600_0000 + kind * 0x1_0000;
        _memory.WriteUInt32(RecordArrays + kind * 4, record);
        _memory.WriteUInt32(RecordSizes + kind * 4, size);
        _memory.WriteBytes(record, new byte[size]);
        _memory.WriteUInt32(record, key);

        var node = _nextNode;
        _nextNode += 0x20;
        _memory.WriteUInt32(node, _memory.ReadUInt32(Buckets));
        _memory.WriteUInt32(node + e.NodeKind, kind);
        _memory.WriteUInt32(node + e.NodeSlot, 0);
        _memory.WriteUInt32(node + e.NodeKey, key);
        _memory.WriteUInt32(Buckets, node);
        return record;
    }

    private void Text(uint address, string text) => _memory.WriteBytes(address, Encoding.Unicode.GetBytes(text + "\0"));

    [Fact]
    public void GoodsComeFromSellServiceWithPlaceInShop()
    {
        var goods = Reader().Goods(NpcRecord);

        Assert.NotNull(goods);
        Assert.Collection(goods,
            g => Assert.Equal((0, "Мечи", 0, 0, SwordTid, "Парные мечи"), (g.Page, g.PageTitle, g.Slot, g.Index, g.Tid, g.Name)),
            // Пустые места пропущены, но место в лавке — как в записи: вкладка·32 + место
            g => Assert.Equal((0, 8, 8), (g.Page, g.Slot, g.Index)),
            g => Assert.Equal((1, "Верх", 2, 34, ArmorTid), (g.Page, g.PageTitle, g.Slot, g.Index, g.Tid)));
    }

    [Fact]
    public void NpcWithoutSellServiceIsNotTrader()
    {
        _memory.WriteUInt32(NpcRecord + Profile.Shop.NpcService, 0);

        Assert.Null(Reader().Goods(NpcRecord));
    }

    [Fact]
    public void WeaponAndArmorPropertiesAreRead()
    {
        var reader = Reader();

        var sword = reader.Gear(SwordTid);
        Assert.NotNull(sword);
        Assert.Equal((GearKind.Weapon, 0, 2, 6, 5, 10, 20, 80), (sword.Kind, sword.EquipSlot, sword.Level, sword.Strength, sword.Agility,
            sword.DamageLow, sword.DamageHigh, sword.ShopPrice));

        var armor = reader.Gear(ArmorTid);
        Assert.NotNull(armor);
        Assert.Equal((GearKind.Armor, 4, 62, 125, 10, 400), (armor.Kind, armor.EquipSlot, armor.Defence, armor.MagicDefence, armor.Hp,
            armor.ShopPrice));
    }

    [Fact]
    public void MagicRuneIsReadAndIsNotWearableGear()
    {
        var g = Profile.Gear;
        var rune = Record(1231, g.RuneKind, 0x170);
        Text(rune + 0xC, "Знак проклятого духа");
        _memory.WriteUInt32(rune + g.RuneDamageType, 1);
        _memory.WriteUInt32(rune + g.RuneDamage, 12);
        var reader = Reader();

        var magic = reader.Wearable(1231);
        Assert.NotNull(magic);
        Assert.Equal((GearKind.Rune, 0, 12, uint.MaxValue), (magic.Kind, magic.DamageLow, magic.MagicDamageLow, magic.Classes));
        // «Лучше ли надетого» и покупки видят только оружие и броню
        Assert.Null(reader.Gear(1231));
    }

    [Fact]
    public void PhysicalRuneGivesPhysicalDamage()
    {
        var g = Profile.Gear;
        var rune = Record(1221, g.RuneKind, 0x170);
        _memory.WriteUInt32(rune + g.RuneDamage, 10);

        var read = Reader().Wearable(1221)!;

        Assert.Equal((10, 10, 0, 0), (read.DamageLow, read.DamageHigh, read.MagicDamageLow, read.MagicDamageHigh));
    }

    [Fact]
    public void StoneIsReadWithItsSubType()
    {
        var g = Profile.Gear;
        var stone = Record(3649, g.StoneKind, 0x1B4);
        _memory.WriteUInt32(stone + g.MajorType, 1959);

        var read = Reader().Wearable(3649);

        Assert.NotNull(read);
        Assert.Equal((GearKind.Stone, 1959u), (read.Kind, read.Group));
        Assert.Null(Reader().Gear(3649));
    }

    [Fact]
    public void PricesFromReferenceWhenOpenShopIsAnotherOne()
    {
        var reader = Reader();
        var goods = reader.Goods(NpcRecord)!;
        // У перса лавка не этого NPC: на месте доспеха пусто — её ценам не верим, берём из справочника
        PutPacks(SwordTid, 85);

        var priced = reader.WithPrices(goods, Host);

        Assert.Equal(new int?[] { 80, 80, 400 }, priced.Select(g => g.Price));
    }

    [Fact]
    public void PricesFromOpenShopOfThisNpc()
    {
        var reader = Reader();
        var goods = reader.Goods(NpcRecord)!;
        PutPacks(SwordTid, 85, armorPrice: 410);

        var priced = reader.WithPrices(goods, Host);

        Assert.Equal(new int?[] { 85, 85, 410 }, priced.Select(g => g.Price));
    }

    // Вкладки лавки у перса: на вкладке 0 — меч на местах 0 и 8, на вкладке 1 — доспех на месте 2 (если armorPrice задана)
    private void PutPacks(uint tid, int price, int? armorPrice = null)
    {
        var s = Profile.Shop;
        var inv = Profile.Inventory;
        uint next = 0x0700_0000;
        for (uint page = 0; page < s.PageCount; page++)
        {
            var pack = next;
            next += 0x1000;
            var items = pack + 0x100;
            _memory.WriteUInt32(Host + s.HostPacks + page * 4, pack);
            _memory.WriteUInt32(pack + inv.Items, items);
            _memory.WriteUInt32(pack + inv.Size, 32);
            _memory.WriteBytes(items, new byte[32 * 4]);
        }

        void Item(uint page, uint slot, uint itemTid, int itemPrice)
        {
            var item = 0x0780_0000 + page * 0x1000 + slot * 0x80;
            _memory.WriteBytes(item, new byte[0x80]);
            _memory.WriteUInt32(item + inv.ItemTid, itemTid);
            _memory.WriteUInt32(item + s.ItemBuyPrice, (uint)itemPrice);
            var pack = _memory.ReadUInt32(Host + s.HostPacks + page * 4);
            _memory.WriteUInt32(_memory.ReadUInt32(pack + inv.Items) + slot * 4, item);
        }

        Item(0, 0, tid, price);
        Item(0, 8, tid, price);
        if (armorPrice is { } p)
            Item(1, 2, ArmorTid, p);
    }
}
