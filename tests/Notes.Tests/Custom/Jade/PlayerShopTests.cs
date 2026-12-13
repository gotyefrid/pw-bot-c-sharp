using System;
using System.Collections.Generic;
using Notes.Core.Custom.Jade;
using Notes.Core.Memory;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Custom.Jade;

/// <summary>
/// Лавка кота без игры: точные байты пакетов 0x23/0x24/0x25, список торгующих игроков
/// и чтение открытой витрины с двумя одинаковыми снимками по фейковой памяти.
/// </summary>
public class PlayerShopTests
{
    private const uint ModuleBase = 0x00400000;
    private const uint ModuleSize = 0x01000000;
    private const uint Host = 0x10000000;
    private const uint Container = 0x10700000;
    private const uint ItemArray = 0x10800000;
    private const uint GoodArray = 0x10900000;
    private const uint ItemBase = 0x11000000;

    // ── Пакеты ────────────────────────────────────────────────────────────────

    [Fact]
    public void OpenPacketIsCommandAndRoleIdLittleEndian()
    {
        byte[] packet = JadeRuntime.BuildOpenPacket(0x80101628);

        Assert.Equal(new byte[] { 0x23, 0x00, 0x28, 0x16, 0x10, 0x80 }, packet);
    }

    [Fact]
    public void ClosePacketIsSixBytes()
    {
        Assert.Equal(new byte[] { 0x24, 0x00, 0x13, 0x00, 0x00, 0x00 },
            JadeRuntime.BuildClosePacket());
    }

    [Fact]
    public void BuyPacketFollowsBuyJadeDirect()
    {
        byte[] packet = JadeRuntime.BuildBuyPacket(0x80123456, 3, 5294);

        Assert.Equal(36, packet.Length);
        Assert.Equal(0x25, packet[0]);
        Assert.Equal(0x13, packet[2]);
        Assert.Equal(0x1A, packet[6]);
        Assert.Equal(new byte[] { 0x56, 0x34, 0x12, 0x80 },
            new[] { packet[10], packet[11], packet[12], packet[13] });
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00 },
            new[] { packet[22], packet[23], packet[24], packet[25] });
        Assert.Equal(new byte[] { 0xAE, 0x14, 0x00, 0x00 },
            new[] { packet[26], packet[27], packet[28], packet[29] });
        Assert.Equal(new byte[] { 0x03, 0x00, 0x00, 0x00 },
            new[] { packet[30], packet[31], packet[32], packet[33] });
        Assert.Equal(0x01, packet[34]);
        Assert.Equal(0x00, packet[35]);

        // Всё, что не описано в BuyJadeDirect, остаётся нулём.
        foreach (int index in new[] { 1, 3, 4, 5, 7, 8, 9, 14, 15, 16, 17, 18, 19, 20, 21 })
            Assert.Equal(0, packet[index]);
    }

    // ── Список котов ──────────────────────────────────────────────────────────

    [Fact]
    public void ReadShopsFindsOnlyTradingPlayersAndKeepsNewestShop()
    {
        var memory = new MemoryImage();
        uint low = Player(memory, 0x10100000, 0x80001234, "Кот-1", 0x101, 2, 3);
        uint high = Player(memory, 0x10200000, 0x80001234, "Кот-1", 0x102, 2, 5);
        Player(memory, 0x10300000, 0x80005678, "Не торгует", 0x201, 1, 1);
        Player(memory, 0x10400000, 0x80009ABC, "", 0x301, 2, 2);

        var playerAlpha = new PlayerInfo(low, 0x80001234, "Кот-1", new Position(533, 220, 643));
        var playerBeta = new PlayerInfo(high, 0x80001234, "Кот-1", new Position(534, 221, 644));
        var playerGamma = new PlayerInfo(0x10300000, 0x80005678, "Не торгует", new Position(1, 2, 3));
        var playerDelta = new PlayerInfo(0x10400000, 0x80009ABC, "", new Position(4, 5, 6));

        WorldState world = World(playerAlpha, playerBeta, playerGamma, playerDelta);
        var reader = new PlayerShopReader(memory, ModuleBase, ModuleSize);

        List<PlayerShopView> shops = reader.ReadShops(world);

        Assert.Single(shops);
        Assert.Equal(0x80001234u, shops[0].RoleId);
        Assert.Equal(high, shops[0].Address);
        Assert.Equal(0x102u, shops[0].ShopId);
        Assert.Equal(5u, shops[0].ItemCount);
        Assert.Equal(534f, shops[0].Position.X);
        Assert.Equal(221f, shops[0].Position.Y);
        Assert.Equal(644f, shops[0].Position.Z);
        Assert.True(shops[0].InShopMode);
    }

    // ── Открытая лавка ────────────────────────────────────────────────────────

    [Fact]
    public void ReadOpenShopWaitsForTwoEqualSnapshots()
    {
        var memory = new MemoryImage();
        WriteShop(memory, 0x12345678, (5294, 4771, 655, 3), (5299, 100, 2, 7));
        ulong clock = 1000;
        var reader = new PlayerShopReader(memory, ModuleBase, ModuleSize, () => clock);

        Assert.False(reader.ReadOpenShop(Host, 0x80001234, out _, out string first));
        Assert.Contains("стабилизировалась", first);

        clock = 1100;
        Assert.False(reader.ReadOpenShop(Host, 0x80001234, out _, out string second));
        Assert.Contains("250", second);

        clock = 1300;
        Assert.True(reader.ReadOpenShop(Host, 0x80001234, out OpenShopView shop, out string error), error);

        Assert.Equal(0x12345678u, shop.ShopId);
        Assert.Equal(0x80001234u, shop.CatWid);
        Assert.Equal(2, shop.Items.Count);
        Assert.Equal(5294u, shop.Items[0].Tid);
        Assert.Equal(4771u, shop.Items[0].Price);
        Assert.Equal(655u, shop.Items[0].Count);
        Assert.True(shop.Items[0].SlotKnown);
        Assert.Equal(3u, shop.Items[0].Slot);
        Assert.Equal(7u, shop.Items[1].Slot);

        // Ту же лавку можно перечитать без нового 0x23.
        clock = 1400;
        Assert.True(reader.ReadOpenShop(Host, 0x80001234, out OpenShopView again, out error), error);
        Assert.Equal(shop.ShopId, again.ShopId);
    }

    [Fact]
    public void ReadOpenShopRejectsOldShopAndRespectsOpenGrace()
    {
        var memory = new MemoryImage();
        WriteShop(memory, 0x12345678, (5294, 4771, 655, 3));
        ulong clock = 0;
        var reader = new PlayerShopReader(memory, ModuleBase, ModuleSize, () => clock);

        reader.NoteOpenSent(0x11111111, 0x80001234);
        clock = 500;
        Assert.False(reader.ReadOpenShop(Host, 0x80001234, out _, out string grace));
        Assert.Contains("открывается", grace);

        // Прошлое окно осталось: shop id не сменился после 0x23.
        memory.WriteUInt32(Host + JadeOffsets.Host.ShopId, 0x11111111);
        clock = 1100;
        Assert.False(reader.ReadOpenShop(Host, 0x80001234, out _, out string old));
        Assert.Contains("прошлую лавку", old);
    }

    [Fact]
    public void ReadOpenShopRejectsEmptyAndHugeShops()
    {
        var memory = new MemoryImage();
        WriteShop(memory, 0x12345678);
        ulong clock = 0;
        var reader = new PlayerShopReader(memory, ModuleBase, ModuleSize, () => clock);
        Assert.False(reader.ReadOpenShop(Host, 1, out _, out string empty));
        Assert.Contains("пуста", empty);

        memory.WriteUInt32(Container + JadeOffsets.PlayerShop.Count, 201);
        clock = 500;
        Assert.False(reader.ReadOpenShop(Host, 1, out _, out string huge));
        Assert.Contains("201", huge);
    }

    // ── Помощники ─────────────────────────────────────────────────────────────

    private static uint Player(MemoryImage memory, uint address, uint roleId, string name,
        uint shopId, uint shopMode, uint itemCount)
    {
        memory.WriteUInt32(address + JadeOffsets.Player.ShopMode, shopMode);
        memory.WriteUInt32(address + JadeOffsets.Player.ShopId, shopId);
        memory.WriteUInt32(address + JadeOffsets.Player.ShopItemCount, itemCount);
        memory.WriteUInt32(address + JadeOffsets.Player.RoleId, roleId);
        return address;
    }

    private static void WriteShop(MemoryImage memory, uint shopId,
        params (uint Tid, uint Price, uint Count, uint Slot)[] items)
    {
        memory.WriteUInt32(Host + JadeOffsets.Host.ShopId, shopId);
        memory.WriteUInt32(Host + JadeOffsets.PlayerShop.Container, Container);
        memory.WriteUInt32(Container, 0x00401000); // vtable внутри модуля
        memory.WriteUInt32(Container + JadeOffsets.PlayerShop.Count, (uint)items.Length);
        memory.WriteUInt32(Container + JadeOffsets.PlayerShop.ItemArray, ItemArray);
        memory.WriteUInt32(Container + JadeOffsets.PlayerShop.GoodArray, GoodArray);

        for (int i = 0; i < items.Length; i++)
        {
            uint item = ItemBase + (uint)i * 0x100;
            memory.WriteUInt32(ItemArray + (uint)i * 4, item);
            memory.WriteUInt32(item + JadeOffsets.PlayerShop.Entry.Tid, items[i].Tid);
            memory.WriteUInt32(item + JadeOffsets.PlayerShop.Entry.Price, items[i].Price);
            memory.WriteUInt32(item + JadeOffsets.PlayerShop.Entry.Count, items[i].Count);
            memory.WriteUInt32(GoodArray + JadeOffsets.PlayerShop.GoodStride * (uint)i
                               + JadeOffsets.PlayerShop.Good.Slot, items[i].Slot);
        }
    }

    private static WorldState World(params PlayerInfo[] players)
    {
        var host = new HostState(Host, 0x80000001, "Главный", 63, 100, 100, 100, 100,
            new Position(0, 0, 0), 0, false, 0);
        return new WorldState(DateTime.UtcNow, TimeSpan.Zero, host,
            Array.Empty<NpcInfo>(), Array.Empty<GroundItem>(), Array.Empty<InventoryItem>(),
            Array.Empty<SkillInfo>(), null)
        {
            Players = players,
        };
    }
}
