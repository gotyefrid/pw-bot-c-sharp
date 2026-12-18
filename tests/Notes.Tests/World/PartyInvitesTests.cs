using System;
using System.Text;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Раздел лута и приглашения в пати из памяти клиента (раскладка comeback146) — на «бумажной» памяти.</summary>
public class PartyInvitesTests
{
    // Раскладка пати и уведомлений — как в статическом разборе exe 1.4.6; значения профиля из игры подставляются отдельно
    private static readonly ProfileData Profile = new()
    {
        Base = new ProfileCatalog().Load("comeback146").Data.Base,
        Host = new ProfileCatalog().Load("comeback146").Data.Host,
        Party = new PartyOffsets
        {
            Team = 0x910, Leader = 0x4, Members = 0x14, MemberCount = 0x18, MemberWid = 0xC, Loot = 0x8,
            InvitesList = 0x20, InviteEntrySize = 0x1C, InviteType = 0x0, InviteTypeName = "Game_InviteGroup",
            InviteLife = 0x8, InviteBegan = 0xC, InviteLeader = 0x10, InviteId = 0x14,
        },
    };
    private const uint BasePointer = 0x009B_3EEC, Base = 0x1000_0000, Game = 0x1001_0000, Host = 0x1002_0000, Team = 0x1003_0000,
        Notices = 0x1004_0000, Types = 0x1005_0000, Now = 5_000_000;
    private readonly MemoryImage _memory = new();

    private static readonly PartyOffsets P = Profile.Party;

    private WorldReader Reader()
    {
        var reader = new WorldReader(_memory, new GameRoots(_memory, BasePointer, Profile, partyInvites: Notices), Profile) { TickCount = () => Now };
        reader.Requests.PartyInvites = true;
        return reader;
    }

    public PartyInvitesTests()
    {
        _memory.Map(BasePointer, 4);
        _memory.WriteUInt32(BasePointer, Base);
        _memory.Map(Base, 0x100);
        _memory.WriteUInt32(Base + Profile.Base.Game, Game);
        _memory.Map(Game, 0x100);
        _memory.WriteUInt32(Game + Profile.Host.Struct, Host);
        _memory.Map(Host, 0x4000);
        _memory.Map(Types, 0x100);
        _memory.WriteBytes(Types, Encoding.ASCII.GetBytes("Game_InviteGroup\0Game_Trade\0"));
        _memory.Map(Notices, 0x400);
    }

    // Три списка уведомлений по 16 байт: начало, конец, ёмкость, число; нужный вид — InvitesList
    private void Notice(int index, uint type, uint life, uint began, uint leader, uint id)
    {
        var entry = 0x200 + (uint)index * P.InviteEntrySize;
        var at = Notices + entry;
        _memory.WriteUInt32(at + P.InviteType, type);
        _memory.WriteUInt32(at + P.InviteLife, life);
        _memory.WriteUInt32(at + P.InviteBegan, began);
        _memory.WriteUInt32(at + P.InviteLeader, leader);
        _memory.WriteUInt32(at + P.InviteId, id);
        _memory.WriteUInt32(Notices + P.InvitesList, Notices + 0x200);
        _memory.WriteUInt32(Notices + P.InvitesList + 4, Notices + 0x200 + (uint)(index + 1) * P.InviteEntrySize);
    }

    private void InParty(uint loot)
    {
        _memory.Map(Team, 0x100);
        _memory.WriteUInt32(Host + P.Team, Team);
        _memory.WriteUInt32(Team + P.Leader, 0xAA);
        _memory.WriteUInt32(Team + P.Loot, loot);
        _memory.Map(Team + 0x80, 0x100);
        _memory.WriteUInt32(Team + P.Members, Team + 0x80);
        _memory.WriteUInt32(Team + P.MemberCount, 1);
        _memory.WriteUInt32(Team + 0x80, Team + 0xC0);
        _memory.WriteUInt32(Team + 0xC0 + P.MemberWid, 0xAA);
    }

    [Fact]
    public void Invite_outside_party_is_read_with_leader_number_and_age()
    {
        Notice(0, Types, 20000, Now - 3500, 0x1234, 77);

        var party = Reader().ReadParty()!;

        Assert.False(party.InParty);
        var invite = Assert.Single(party.Invites);
        Assert.Equal((0x1234u, 77u, TimeSpan.FromMilliseconds(3500), TimeSpan.FromSeconds(20)), (invite.LeaderWid, invite.Id, invite.Age, invite.Life));
        Assert.False(invite.Expired);
    }

    [Fact]
    public void Other_kinds_of_notice_are_skipped()
    {
        Notice(0, Types + 0x11, 20000, Now - 100, 0x1, 1);
        Notice(1, Types, 20000, Now - 100, 0x2, 2);

        var party = Reader().ReadParty()!;

        Assert.Equal(0x2u, Assert.Single(party.Invites).LeaderWid);
    }

    [Fact]
    public void Age_survives_wrap_of_tick_counter()
    {
        // GetTickCount переполняется раз в 49 дней: приглашение появилось до сброса, читаем после
        Notice(0, Types, 20000, uint.MaxValue - 999, 0x1, 1);
        var reader = new WorldReader(_memory, new GameRoots(_memory, BasePointer, Profile, partyInvites: Notices), Profile) { TickCount = () => 1000 };
        reader.Requests.PartyInvites = true;

        Assert.Equal(TimeSpan.FromMilliseconds(2000), Assert.Single(reader.ReadParty()!.Invites).Age);
    }

    [Fact]
    public void Old_invite_is_marked_expired()
    {
        Notice(0, Types, 20000, Now - 20000, 0x1, 1);

        Assert.True(Assert.Single(Reader().ReadParty()!.Invites).Expired);
    }

    [Fact]
    public void Garbage_list_gives_no_invites()
    {
        // Конец раньше начала, указатель на вид в никуда
        _memory.WriteUInt32(Notices + P.InvitesList, Notices + 0x200);
        _memory.WriteUInt32(Notices + P.InvitesList + 4, Notices + 0x100);
        Assert.Empty(Reader().ReadParty()!.Invites);

        Notice(0, 0x7000_0000, 20000, Now, 0x1, 1);
        Assert.Empty(Reader().ReadParty()!.Invites);
    }

    [Fact]
    public void No_list_in_roots_gives_no_invites()
    {
        Notice(0, Types, 20000, Now, 0x1, 1);

        var reader = new WorldReader(_memory, new GameRoots(_memory, BasePointer, Profile), Profile);
        reader.Requests.PartyInvites = true;

        Assert.Empty(reader.ReadParty()!.Invites);
    }

    [Fact]
    public void Invites_are_not_read_unless_requested()
    {
        Notice(0, Types, 20000, Now - 100, 0x1234, 77);

        Assert.Empty(new WorldReader(_memory, new GameRoots(_memory, BasePointer, Profile, partyInvites: Notices), Profile) { TickCount = () => Now }
            .ReadParty()!.Invites);
    }

    [Theory]
    [InlineData(1u, true)]
    [InlineData(0u, false)]
    public void Party_loot_mode_is_read(uint value, bool free)
    {
        Notice(0, Types, 20000, Now, 0x1, 1);
        InParty(value | 0xFFFF_0000);

        var party = Reader().ReadParty()!;

        Assert.True(party.InParty);
        Assert.Equal(free, party.FreeLoot);
        Assert.Empty(party.Invites);
    }

    [Fact]
    public void Unknown_loot_value_is_null()
    {
        InParty(7);

        Assert.Null(Reader().ReadParty()!.FreeLoot);
    }
}
