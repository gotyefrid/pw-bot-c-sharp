using System;
using System.Linq;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Бафы участников пати из памяти клиента: свои по пати — читаем, прохожих — нет. На «бумажной» памяти.</summary>
public class PartyBuffsReadTests
{
    private static readonly ProfileData Real = new ProfileCatalog().Load("comeback146").Data;
    private const uint BasePointer = 0x009B_3EEC, Base = 0x1000_0000, Game = 0x1001_0000, Host = 0x1002_0000, Team = 0x1003_0000,
        Manager = 0x1004_0000, World = 0x1005_0000, Slots = 0x1006_0000, Objects = 0x1010_0000;
    private const uint Me = 0x100, Mate = 0x200, Stranger = 0x300;
    private readonly MemoryImage _memory = new();
    private uint _players;

    private static ProfileData Profile(uint buffs)
    {
        var p = Real.Player;
        return new ProfileData
        {
            Base = Real.Base, Host = Real.Host, Party = Real.Party,
            World = new WorldOffsets { World = Real.World.World, SlotCount = Real.World.SlotCount, ObjectInSlot = Real.World.ObjectInSlot, Players = Real.World.Players },
            Player = new PlayerOffsets { Wid = p.Wid, NamePointer = p.NamePointer, Location = p.Location, Level = p.Level, Hp = p.Hp, MaxHp = p.MaxHp, Target = p.Target, Class = p.Class, Buffs = buffs },
        };
    }

    private WorldState Read(uint? buffs = null)
    {
        var profile = Profile(buffs ?? Real.Player.Buffs);
        return new WorldReader(_memory, new GameRoots(_memory, BasePointer, profile), profile).Read();
    }

    public PartyBuffsReadTests()
    {
        _memory.Map(BasePointer, 4);
        _memory.WriteUInt32(BasePointer, Base);
        _memory.Map(Base, 0x100);
        _memory.WriteUInt32(Base + Real.Base.Game, Game);
        _memory.Map(Game, 0x100);
        _memory.WriteUInt32(Game + Real.Host.Struct, Host);
        _memory.WriteUInt32(Game + Real.World.World, World);
        _memory.Map(Host, 0x4000);
        _memory.WriteUInt32(Host + Real.Host.Wid, Me);
        _memory.WriteUInt32(Host + Real.Host.MaxHp, 100);
        _memory.WriteUInt32(Host + Real.Host.Level, 10);
        _memory.Map(World, 0x100);
        _memory.WriteUInt32(World + Real.World.Players.Manager, Manager);
        _memory.Map(Manager, 0x100);
        _memory.WriteUInt32(Manager + Real.World.Players.SlotArray, Slots);
        _memory.Map(Slots, Real.World.SlotCount * 4);

        _memory.Map(Team, 0x200);
        _memory.WriteUInt32(Host + Real.Party.Team, Team);
        _memory.WriteUInt32(Team + Real.Party.Leader, Me);
        _memory.WriteUInt32(Team + Real.Party.Members, Team + 0x80);
        _memory.WriteUInt32(Team + Real.Party.MemberCount, 2);
        foreach (var (wid, i) in new[] { (Me, 0u), (Mate, 1u) })
        {
            _memory.WriteUInt32(Team + 0x80 + i * 4, Team + 0x90 + i * 0x60);
            _memory.WriteUInt32(Team + 0x90 + i * 0x60 + Real.Party.MemberWid, wid);
        }
    }

    // Игрок в списке мира: узел корзины → объект; бафы — вектор записей по 18 байт.
    private void Player(uint wid, params ushort[] buffs)
    {
        var at = Objects + _players * 0x1_0000;
        _memory.Map(at, 0x4000);
        _memory.WriteUInt32(Slots + _players++ * 4, at + 0x3000);
        _memory.WriteUInt32(at + 0x3000 + Real.World.ObjectInSlot, at);
        _memory.WriteUInt32(at + Real.Player.Wid, wid);
        _memory.WriteUInt32(at + Real.Player.Buffs, at + 0x2000);
        _memory.WriteUInt32(at + Real.Player.Buffs + 4, at + 0x2000 + (uint)buffs.Length * 18);
        for (var i = 0; i < buffs.Length; i++)
            _memory.WriteBytes(at + 0x2000 + (uint)i * 18, BitConverter.GetBytes(buffs[i]));
    }

    private static PlayerInfo Of(WorldState w, uint wid) => w.Players.Single(p => p.Wid == wid);

    [Fact]
    public void Mate_buffs_are_read_stranger_ones_are_not()
    {
        Player(Mate, 65, 28);
        Player(Stranger, 65);

        var w = Read();

        Assert.Equal([65, 28], Of(w, Mate).Buffs!);
        Assert.Null(Of(w, Stranger).Buffs);
    }

    [Fact]
    public void Mate_without_buffs_is_empty_not_unknown()
    {
        Player(Mate);

        Assert.Empty(Of(Read(), Mate).Buffs!);
    }

    [Fact]
    public void Server_without_offset_gives_unknown()
    {
        Player(Mate, 65);

        Assert.Null(Of(Read(buffs: 0), Mate).Buffs);
    }

    [Fact]
    public void Garbage_vector_gives_unknown()
    {
        Player(Mate, 65);
        _memory.WriteUInt32(Objects + Real.Player.Buffs + 4, Objects + 0x2000 + 7);

        Assert.Null(Of(Read(), Mate).Buffs);
    }

    // Значки бафов у участников пати: тот же класс, что персонаж (host.buffs), смещение своё у каждого клиента
    [Theory]
    [InlineData("comeback146", 0x444u)]
    [InlineData("comeback136", 0x394u)]
    [InlineData("pwclassic136", 0x374u)]
    public void Profile_offset(string id, uint expected) => Assert.Equal(expected, new ProfileCatalog().Load(id).Data.Player.Buffs);
}
