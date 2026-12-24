using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Calls;

public class GameCallerTests
{
    private const uint ModuleBase = 0x400000;
    // Где лежит указатель на базу — в тестах любой адрес
    private const uint BasePointer = ModuleBase + 0x100;
    private const uint DataAddress = 0x7000_0100;
    private const uint Host = 0x1FA1F868;
    private const uint Session = 0x3300_0000;
    // castSkill у PW Classic — метод объекта внутри связи: клиент сам зовёт его с this = связь + 0xF4
    private const uint CastSkillThis = Session + 0xF4;
    private static readonly ProfileData Profile = new ProfileCatalog().Load("pwclassic136").Data;

    private readonly MemoryImage _memory = new();
    private readonly FakeRunner _runner = new();

    private sealed class FakeRunner : IRemoteRunner
    {
        public List<(byte[]? Data, byte[] Stub)> Runs { get; } = [];
        public RemoteRunResult Result { get; set; } = new(RemoteRunStatus.Done);

        public RemoteRunResult Run(byte[]? data, Func<uint, byte[]> buildStub)
        {
            Runs.Add((data, buildStub(DataAddress)));
            return Result;
        }
    }

    public GameCallerTests()
    {
        // «Код клиента»: по адресу каждой функции — байты её сигнатуры (?? → 00)
        foreach (var function in Profile.Functions.Values)
            _memory.WriteBytes(ModuleBase + function.Rva, CodeFor(function.Signature!));
    }

    private static byte[] CodeFor(Signature signature)
        => signature.ToString().Split(' ').Select(b => b == "??" ? (byte)0 : Convert.ToByte(b, 16)).ToArray();

    private GameCaller Caller(ProfileData? profile = null) => new(_memory, _runner, ModuleBase, new GameRoots(_memory, BasePointer, profile ?? Profile), profile ?? Profile);

    private static uint Address(string name) => ModuleBase + Profile.Functions[name].Rva;

    // Персонаж в мире: цепочки профиля «база → game → персонаж» и «база → связь с сервером» ведут к ним
    private void PutHost(uint host = Host)
    {
        const uint basePtr = 0x1000_0000, game = 0x1001_0000;
        _memory.WriteUInt32(BasePointer, basePtr);
        _memory.WriteUInt32(basePtr + Profile.Base.Game, game);
        _memory.WriteUInt32(basePtr + Profile.Base.Session, Session);
        _memory.WriteUInt32(game + Profile.Host.Struct, host);
    }

    [Fact]
    public void SelectTargetRunsStubAtFunctionAddress()
    {
        PutHost();

        var result = Caller().SelectTarget(0x80104298);

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Null(run.Data);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.SelectTarget), CallingConvention.Thiscall, Host, [0x80104298]), run.Stub);
    }

    [Fact]
    public void OpenBankIsRefusedWhereClientHasNoSuchButton()
    {
        // PW Classic: кнопки «Банк» в сумке нет, в профиле нет и функции — отказ с причиной, а не падение
        PutHost();

        var result = Caller().OpenBank();

        Assert.False(result.Ok);
        Assert.Contains(GameFunctions.OpenRemotePanel, result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void OpenShopIsRefusedWhereClientHasNoSuchButton()
    {
        // Лавка — та же кнопка в сумке, что и банк: где её нет, отказ с причиной
        PutHost();

        var result = Caller().OpenShop();

        Assert.False(result.Ok);
        Assert.Contains(GameFunctions.OpenRemotePanel, result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Theory]
    [InlineData(false, 1u)]
    [InlineData(true, 3u)]
    public void RemotePanelNumberSaysBankOrShop(bool shop, uint panel)
    {
        // Comeback 1.3.6: одна функция на кнопки сумки, панель 1 — банк, 3 — лавка
        var open = new ProfileCatalog().Load("comeback136").Data.Functions[GameFunctions.OpenRemotePanel];
        var profile = new ProfileData { Functions = new() { [GameFunctions.OpenRemotePanel] = open } };
        _memory.WriteBytes(ModuleBase + open.Rva, CodeFor(open.Signature!));

        var result = shop ? Caller(profile).OpenShop() : Caller(profile).OpenBank();

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Equal(StubBuilder.Call(ModuleBase + open.Rva, CallingConvention.Stdcall, 0, [panel]), run.Stub);
    }

    private static (ProfileData Profile, GameFunction Send) SendPacketProfile()
    {
        // Comeback 1.3.6: отправка пакета — метод связи с сервером, как в профиле
        var send = new ProfileCatalog().Load("comeback136").Data.Functions[GameFunctions.SendPacket];
        return (new ProfileData { Base = Profile.Base, Host = Profile.Host, Packets = new() { SellEntrySize = 0x10 },
            Functions = new() { [GameFunctions.SendPacket] = send } }, send);
    }

    [Fact]
    public void BuyPacketIsLikeClientOne()
    {
        // Как у клиента: 0x25, услуга 1, длина данных (0x1C + 0xC·N), шесть нулей, число строк, строки (tid, место товара, сколько)
        var packet = GameCaller.BuyPacket(1, [(47u, 8, 1), (410u, 192, 50)]);

        var expected = new List<byte> { 0x25, 0x00 };
        foreach (var value in new uint[] { 1, 0x1C + 0xC * 2, 0, 0, 0, 0, 0, 0, 2, 47, 8, 1, 410, 192, 50 })
            expected.AddRange(BitConverter.GetBytes(value));
        Assert.Equal(expected, packet);
    }

    [Fact]
    public void BuyPacketIsLikePwClassicClient()
    {
        // PW Classic: одно нулевое число, длина данных 8 + 0xC·N, число строк на +0xE, записи с +0x12
        var packet = GameCaller.BuyPacket(1, [(47u, 8, 1)], headerZeros: 4);

        var expected = new List<byte> { 0x25, 0x00 };
        foreach (var value in new uint[] { 1, 8 + 0xC, 0, 1, 47, 8, 1 })
            expected.AddRange(BitConverter.GetBytes(value));
        Assert.Equal(expected, packet);
    }

    // Изготовить — как функция клиента 1.4.6 (rva 0x1D4CD0): 0x25, услуга 0xC, длина 0xC, навык, рецепт, сколько раз
    [Fact]
    public void MakeItemPacketIsLikeClientOne()
    {
        PutHost();
        var (sell, send) = SendPacketProfile();
        PutMakeWindow(service: 0, recipe: 0);
        var profile = new ProfileData { Base = sell.Base, Host = sell.Host, Ui = Profile.Ui, LoginScreen = Profile.LoginScreen,
            Packets = new() { MakeItemService = 0xC }, Functions = sell.Functions };
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));

        var result = Caller(profile).NpcMakeItem(671, 3);

        Assert.True(result.Ok, result.Details);
        var expected = new List<byte> { 0x25, 0x00 };
        foreach (var value in new uint[] { 0xC, 0xC, 0, 671, 3 })
            expected.AddRange(BitConverter.GetBytes(value));
        Assert.Equal(expected, Assert.Single(_runner.Runs).Data);
    }

    // Номер услуги не проверен (в профиле пусто) — отказ без пакета; Probe ставит свой для пробы
    [Fact]
    public void MakeItemWithoutServiceIsRefused()
    {
        PutHost();
        var (sell, send) = SendPacketProfile();
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));
        PutMakeWindow(service: 0, recipe: 0);
        var caller = Caller(new ProfileData { Base = sell.Base, Host = sell.Host, Ui = Profile.Ui, LoginScreen = Profile.LoginScreen,
            Packets = sell.Packets, Functions = sell.Functions });

        Assert.Contains("makeItemService", caller.NpcMakeItem(671, 1).Details);
        Assert.Empty(_runner.Runs);
        caller.MakeItemService = 0xC;
        Assert.True(caller.NpcMakeItem(671, 1).Ok);
    }

    private const uint MakeWindow = 0x3700_0000;

    // Окно изготовления в окнах мира: запись услуги NPC (0 — не открывали) и номер рецепта
    private void PutMakeWindow(uint service, uint recipe, string name = "Win_Produce", ProfileData? of = null)
    {
        const uint game = 0x1001_0000, managers = 0x1002_0000, nameAt = 0x3701_0000;
        var (ui, login) = ((of ?? Profile).Ui, (of ?? Profile).LoginScreen);
        _memory.WriteUInt32(game + ui.Managers, managers);
        _memory.WriteUInt32(managers + ui.Active, 1);
        _memory.WriteUInt32(managers + ui.InGame, GameUi);
        _memory.WriteUInt32(GameUi + ui.MakeDialog, MakeWindow);
        _memory.WriteUInt32(MakeWindow + login.DialogName, nameAt);
        _memory.WriteBytes(nameAt, System.Text.Encoding.ASCII.GetBytes(name + "\0"));
        _memory.WriteUInt32(MakeWindow + ui.MakeDialogService, service);
        _memory.WriteUInt32(MakeWindow + ui.MakeDialogRecipe, recipe);
    }

    // Окно изготовления не открывали: в номере рецепта мусор, на ответе «окончено» игра упала бы — до пакета ставим «не выбран».
    // Открывали — номер настоящий, не трогаем. Окно не то — не пишем и не изготавливаем
    [Theory]
    [InlineData("comeback136", 0u, 0x360034u, "Win_Produce", true, 0xFFFF_FFFFu)]
    [InlineData("comeback146", 0u, 0x360034u, "Win_Produce1", true, 0xFFFF_FFFFu)]
    [InlineData("pwclassic136", 0u, 0x360034u, "Win_Produce", true, 0xFFFF_FFFFu)]
    [InlineData("comeback136", 0x0FB8_5B10u, 5u, "Win_Produce", true, 5u)]
    [InlineData("comeback136", 0u, 0x360034u, "Win_Shop", false, 0x360034u)]
    public void MakeItemClearsGarbageRecipeOfNeverOpenedWindow(string server, uint service, uint recipe, string name, bool sent, uint left)
    {
        PutHost();
        var (sell, send) = SendPacketProfile();
        var data = new ProfileCatalog().Load(server).Data;
        PutMakeWindow(service, recipe, name, data);
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));
        var profile = new ProfileData { Base = sell.Base, Host = sell.Host, Ui = data.Ui, LoginScreen = data.LoginScreen,
            Packets = data.Packets, Functions = sell.Functions };

        Assert.Equal(sent, Caller(profile).NpcMakeItem(671, 3).Ok);

        Assert.Equal(sent ? 1 : 0, _runner.Runs.Count);
        Assert.Equal(left, _memory.ReadUInt32(MakeWindow + data.Ui.MakeDialogRecipe));
    }

    [Fact]
    public void BuySendsPacketThroughSession()
    {
        PutHost();
        var (sell, send) = SendPacketProfile();
        var profile = new ProfileData { Base = sell.Base, Host = sell.Host,
            Packets = new() { BuyService = 1, BuyHeaderZeros = 0x18 }, Functions = sell.Functions };
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));

        var result = Caller(profile).NpcBuy([(47u, 8, 1)]);

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Equal(GameCaller.BuyPacket(1, [(47u, 8, 1)]), run.Data);
    }

    [Theory]
    [InlineData(0u, 1, 1, "buyService")]
    [InlineData(1u, -1, 1, "неверная строка")]
    [InlineData(1u, 8, 0, "неверная строка")]
    public void BuyIsRefusedWithoutServiceOrWithBadLine(uint service, int index, int count, string why)
    {
        PutHost();
        var (sell, send) = SendPacketProfile();
        var profile = new ProfileData { Base = sell.Base, Host = sell.Host,
            Packets = new() { BuyService = service, BuyHeaderZeros = 0x18 }, Functions = sell.Functions };
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));

        var result = Caller(profile).NpcBuy([(47u, index, count)]);

        Assert.False(result.Ok);
        Assert.Contains(why, result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void SellPacketIsLikeClientOne()
    {
        // Как у клиента: 0x25, услуга 2, длина данных, число строк, строки (tid, ячейка, сколько, цена штуки)
        var packet = GameCaller.SellPacket([(new InventoryItem(5, 831, 0, 20, null, null) { Price = 7 }, 3),
            (new InventoryItem(9, 36309, 0, 1, null, null) { Price = 1500 }, 1)]);

        var expected = new List<byte> { 0x25, 0x00 };
        foreach (var value in new uint[] { 2, 36, 2, 831, 5, 3, 7, 36309, 9, 1, 1500 })
            expected.AddRange(BitConverter.GetBytes(value));
        Assert.Equal(expected, packet);
    }

    [Fact]
    public void SellSendsPacketThroughSession()
    {
        PutHost();
        var (profile, send) = SendPacketProfile();
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));
        var item = new InventoryItem(5, 831, 0, 20, null, null) { Price = 7 };

        var result = Caller(profile).NpcSell([(item, 20)]);

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Equal(GameCaller.SellPacket([(item, 20)]), run.Data);
        Assert.Equal(StubBuilder.Call(ModuleBase + send.Rva, CallingConvention.Thiscall, Session, [DataAddress, 30]), run.Stub);
    }

    [Theory]
    [InlineData(7, 21, "нет 21")]
    [InlineData(7, 0, "нет 0")]
    [InlineData(0, 5, "цена")]
    public void SellIsRefusedWithoutPriceOrCount(int price, int count, string why)
    {
        // Цена неизвестна (поле не найдено) или в ячейке нет столько — пакет не уходит
        PutHost();
        var (profile, send) = SendPacketProfile();
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));

        var result = Caller(profile).NpcSell([(new InventoryItem(5, 831, 0, 20, null, null) { Price = price }, count)]);

        Assert.False(result.Ok);
        Assert.Contains(why, result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void SellWithoutPriceIsLikePwClassicClient()
    {
        // PW Classic: запись 12 байт без цены, отправка — (0xA9, длина + 0xA9, пакет); цена не нужна
        PutHost();
        var classic = new ProfileCatalog().Load("pwclassic136").Data;
        var send = classic.Functions[GameFunctions.SendPacket];
        var profile = new ProfileData { Base = Profile.Base, Host = Profile.Host, Packets = classic.Packets,
            Functions = new() { [GameFunctions.SendPacket] = send } };
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));
        var item = new InventoryItem(31, 8796, 0, 1, null, null);

        var result = Caller(profile).NpcSell([(item, 1)]);

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        var expected = new List<byte> { 0x25, 0x00 };
        foreach (var value in new uint[] { 2, 16, 1, 8796, 31, 1 })
            expected.AddRange(BitConverter.GetBytes(value));
        Assert.Equal(expected, run.Data);
        Assert.Equal(StubBuilder.Call(ModuleBase + send.Rva, CallingConvention.Thiscall, Session, [0xA9, 26 + 0xA9, DataAddress]),
            run.Stub);
    }

    [Fact]
    public void SellIsRefusedWhereEntryIsUnknown()
    {
        PutHost();
        var (profile, send) = SendPacketProfile();
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));

        var result = Caller(new ProfileData { Base = profile.Base, Host = profile.Host, Functions = profile.Functions })
            .NpcSell([(new InventoryItem(5, 831, 0, 20, null, null) { Price = 7 }, 1)]);

        Assert.False(result.Ok);
        Assert.Contains("sellEntrySize", result.Details);
    }

    private GameCaller PartyCaller(PacketFormats packets)
    {
        PutHost();
        var (profile, send) = SendPacketProfile();
        _memory.WriteBytes(ModuleBase + send.Rva, CodeFor(send.Signature!));
        return Caller(new ProfileData { Base = profile.Base, Host = profile.Host, Packets = packets, Functions = profile.Functions });
    }

    private static readonly PacketFormats PartyPackets = new() { TeamInviteCommand = 0x1B, TeamAcceptCommand = 0x1C, TeamLeaveCommand = 0x1E, TeamLootCommand = 0x22, TeamLeaderCommand = 0x48 };

    [Fact]
    public void PartyCommandsAreSentAsPackets()
    {
        // Размеры как у клиента: пригласить 6 байт, принять 10, выйти 2, раздел лута 4, передать лидерство 6
        var caller = PartyCaller(PartyPackets);

        Assert.True(caller.PartyInvite(0x11223344).Ok);
        Assert.True(caller.PartyAccept(0x11223344, 7).Ok);
        Assert.True(caller.PartyLeave().Ok);
        Assert.True(caller.PartyLoot(true).Ok);
        Assert.True(caller.PartyLoot(false).Ok);
        Assert.True(caller.PartyLeader(0x11223344).Ok);

        Assert.Equal(
        [
            new byte[] { 0x1B, 0, 0x44, 0x33, 0x22, 0x11 },
            [0x1C, 0, 0x44, 0x33, 0x22, 0x11, 7, 0, 0, 0],
            [0x1E, 0],
            [0x22, 0, 1, 0],
            [0x22, 0, 0, 0],
            [0x48, 0, 0x44, 0x33, 0x22, 0x11],
        ], _runner.Runs.Select(r => r.Data).ToArray());
    }

    // «Принять воскрешение» — как кнопка окна смерти: 6 байт [0x57:2][0:4]; номера нет — отказ, ничего не шлём
    [Fact]
    public void ReviveAcceptIsSixBytePacket()
    {
        Assert.True(PartyCaller(new PacketFormats { ReviveAcceptCommand = 0x57 }).ReviveAccept().Ok);
        Assert.Equal([new byte[] { 0x57, 0, 0, 0, 0, 0 }], _runner.Runs.Select(r => r.Data).ToArray());

        var refused = PartyCaller(new PacketFormats()).ReviveAccept();
        Assert.False(refused.Ok);
        Assert.Contains("reviveAcceptCommand", refused.Details);
        Assert.Single(_runner.Runs);
    }

    [Fact]
    public void PartyCommandsAreRefusedWithoutNumberOrTarget()
    {
        var caller = PartyCaller(new PacketFormats());

        foreach (var (result, key) in new[] { (caller.PartyInvite(5), "teamInviteCommand"), (caller.PartyAccept(5, 1), "teamAcceptCommand"),
                     (caller.PartyLeave(), "teamLeaveCommand"), (caller.PartyLoot(true), "teamLootCommand"), (caller.PartyLeader(5), "teamLeaderCommand") })
        {
            Assert.False(result.Ok);
            Assert.Contains(key, result.Details);
        }

        var withNumbers = PartyCaller(PartyPackets);
        Assert.False(withNumbers.PartyInvite(0).Ok);
        Assert.False(withNumbers.PartyAccept(0, 1).Ok);
        Assert.False(withNumbers.PartyLeader(0).Ok);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void RepairAllAsksForItemMinusOne()
    {
        // Как «Да» в окне «Починить все»: предмет -1, где и ячейка — нули (в ecx и edx)
        var repair = new ProfileCatalog().Load("comeback136").Data.Functions[GameFunctions.RepairItem];
        var profile = new ProfileData { Functions = new() { [GameFunctions.RepairItem] = repair } };
        _memory.WriteBytes(ModuleBase + repair.Rva, CodeFor(repair.Signature!));

        var result = Caller(profile).RepairAll();

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Equal(StubBuilder.Call(ModuleBase + repair.Rva, CallingConvention.Cdecl, 0, [0xFFFFFFFF], 0, 0), run.Stub);
    }

    [Fact]
    public void NpcBankSendsEmptyPassword()
    {
        // Как клиент без пароля на банк: строка пароля — пустая, по адресу данных
        var result = Caller().NpcOpenBank();

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Equal(new byte[4], run.Data);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.NpcOpenStorage), CallingConvention.Stdcall, 0, [DataAddress]), run.Stub);
    }

    [Fact]
    public void LoginScreenButtonsAreMethodsOfTheWindowWithCommandString()
    {
        const uint field = 0x2322BFC8, login = 0x1C9914D8, select = 0x1D650B00;
        var caller = Caller();

        Assert.True(caller.SetText(field, "логин").Ok);
        Assert.True(caller.LoginConfirm(login).Ok);
        Assert.True(caller.SelectRole(select, 2).Ok);
        Assert.True(caller.SelectPlay(select).Ok);

        // Текст — UTF-16 с нулём, команды — как их передаёт кнопка: ANSI с нулём; this — окно или поле
        Assert.Equal(System.Text.Encoding.Unicode.GetBytes("логин\0"), _runner.Runs[0].Data);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.UiSetText), CallingConvention.Thiscall, field, [DataAddress]), _runner.Runs[0].Stub);
        Assert.Equal("confirm\0"u8.ToArray(), _runner.Runs[1].Data);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.LoginConfirm), CallingConvention.Thiscall, login, [DataAddress]), _runner.Runs[1].Stub);
        Assert.Equal("char2\0"u8.ToArray(), _runner.Runs[2].Data);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.SelectPlay), CallingConvention.Thiscall, select, []), _runner.Runs[3].Stub);
    }

    [Fact]
    public void MessageBoxOkIsTheCommandOfTheMessageWindow()
    {
        // «Да (Y)» окна-сообщения — команда «IDOK» в общую функцию окна, this — само окно
        const uint message = 0x070A5CF8;

        Assert.True(Caller().MessageBoxOk(message).Ok);

        var run = _runner.Runs.Single();
        Assert.Equal("IDOK\0"u8.ToArray(), run.Data);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.DialogCommand), CallingConvention.Thiscall, message, [DataAddress]), run.Stub);
    }

    [Fact]
    public void LoginScreenButtonWithoutWindowOrFunctionIsRefused()
    {
        Assert.False(Caller().LoginConfirm(0).Ok);
        // На PW Classic соглашения нет — и функции в профиле нет
        Assert.Contains("не найдена", Caller().AgreementAccept(0x1000).Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void ChangedBytesBeforeCallCancelIt()
    {
        var caller = Caller();
        // Клиент обновился / в памяти чужой код — уже после запуска бота
        _memory.WriteBytes(Address(GameFunctions.SelectTarget), [0xCC, 0xCC, 0xCC, 0xCC]);

        var result = caller.SelectTarget(1);

        Assert.False(result.Ok);
        Assert.Contains("не те байты", result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void MissingFunctionIsRefused()
    {
        var result = Caller(new ProfileData()).SelectTarget(1);

        Assert.False(result.Ok);
        Assert.Contains("не найдена", result.Details);
    }

    [Fact]
    public void ApplySkillIsThiscallOnHost()
    {
        // Персонажа вызов находит сам, свежим (раньше 1.3.6 брал его из снимка)
        PutHost(0x1FA1F868);

        Caller().ApplySkill(299, 0);

        Assert.Equal(StubBuilder.Call(Address(GameFunctions.HostApplySkill), CallingConvention.Thiscall, 0x1FA1F868, [299, 0, 0, 0xFFFFFFFF]),
            _runner.Runs.Single().Stub);
    }

    [Fact]
    public void CancelIsOneCallLikeEsc()
    {
        PutHost();

        var result = Caller().CancelAction();

        Assert.True(result.Ok, result.Details);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.CancelAction), CallingConvention.Thiscall, Session, []), _runner.Runs.Single().Stub);
    }

    [Fact]
    public void ThiscallWithoutHostIsRefused()
    {
        var result = Caller().ApplySkill(299, 0);

        Assert.False(result.Ok);
        Assert.Contains("не в мире", result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void ThiscallWithoutThisInProfileIsRefused()
    {
        var apply = Profile.Functions[GameFunctions.HostApplySkill];
        var profile = new ProfileData
        {
            Functions = new() { [GameFunctions.HostApplySkill] = new GameFunction { Rva = apply.Rva, Signature = apply.Signature, Convention = CallingConvention.Thiscall } },
        };

        var result = Caller(profile).ApplySkill(299, 0);

        Assert.False(result.Ok);
        Assert.Contains("this", result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void CastSkillPassesTargetsThroughData()
    {
        PutHost();

        Caller().CastSkill(330, 0x80116200);

        var run = _runner.Runs.Single();
        Assert.Equal(BitConverter.GetBytes(0x80116200u), run.Data);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.CastSkill), CallingConvention.Thiscall, CastSkillThis, [330, 0, 1, DataAddress]), run.Stub);
    }

    [Fact]
    public void CastSkillWithoutTargetHasZeroCount()
    {
        PutHost();

        Caller().CastSkill(329, 0);

        Assert.Equal(StubBuilder.Call(Address(GameFunctions.CastSkill), CallingConvention.Thiscall, CastSkillThis, [329, 0, 0, DataAddress]),
            _runner.Runs.Single().Stub);
    }

    [Fact]
    public void PetAttackSendsCommandOneWithPvpByte()
    {
        PutHost();

        Caller().PetAttack(0x8010429C);

        var run = _runner.Runs.Single();
        Assert.Equal([0], run.Data);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.PetCtrl), CallingConvention.Thiscall, Session, [0x8010429C, 1, DataAddress, 1]), run.Stub);
    }

    [Theory]
    [InlineData(1, 0u)]
    [InlineData(10, 9u)]
    public void SummonPetUsesZeroBasedCage(int cage, uint index)
    {
        PutHost();

        Caller().SummonPet(cage);

        Assert.Equal(StubBuilder.Call(Address(GameFunctions.SummonPet), CallingConvention.Thiscall, Host, [index]), _runner.Runs.Single().Stub);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(21)]
    public void SummonPetOutsideCagesIsRefused(int cage)
    {
        Assert.False(Caller().SummonPet(cage).Ok);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void UseItemFromBag()
    {
        Caller().UseItem(new InventoryItem(2, 8618, 0, 1, null, null));

        // Где (0 — сумка) и ячейка — в регистрах, как у клиента
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.UseItem), CallingConvention.Cdecl, 0, [8618, 1], ecx: 0, edx: 2), _runner.Runs.Single().Stub);
    }

    [Fact]
    public void MoveToBuildsThreeCallsWithPoint()
    {
        const uint host = 0x1FA1F868, workMan = 0x2222_0000;
        PutHost(host);
        _memory.WriteUInt32(host + Profile.Host.WorkMan, workMan);

        var result = Caller().MoveTo(new Position(-1800f, 220f, -110.5f));

        Assert.True(result.Ok, result.Details);
        var run = _runner.Runs.Single();
        Assert.Equal(BitConverter.GetBytes(-1800f).Concat(BitConverter.GetBytes(220f)).Concat(BitConverter.GetBytes(-110.5f)), run.Data!);
        Assert.Equal(StubBuilder.MoveTo(workMan, Address(GameFunctions.WorkCreate), Address(GameFunctions.WorkMoveSetDestination),
            [0, DataAddress], Address(GameFunctions.WorkStart), [1, null, 0]), run.Stub);
    }

    [Fact]
    public void TalkToStartsTraceWorkWithInteractReason()
    {
        // Как второй клик по NPC: работа «подойти» (2), цель — NPC с причиной 2 «действовать с целью»
        const uint host = 0x1FA1F868, workMan = 0x2222_0000, npc = 0x801054DA;
        PutHost(host);
        _memory.WriteUInt32(host + Profile.Host.WorkMan, workMan);

        var result = Caller().TalkTo(npc);

        Assert.True(result.Ok, result.Details);
        var run = _runner.Runs.Single();
        Assert.Null(run.Data);
        Assert.Equal(StubBuilder.TraceTo(workMan, Address(GameFunctions.WorkCreate), Address(GameFunctions.WorkTraceTarget), npc, 2,
            Address(GameFunctions.WorkTraceSetTarget), Address(GameFunctions.WorkStart), [1, null, 0]), run.Stub);
    }

    [Fact]
    public void MoveToTakesStartArgsFromProfile()
    {
        // Comeback 1.4.6: StartWork(1, work, 0) — на аргумент меньше, чем в 1.3.6
        const uint host = 0x1FA1F868, workMan = 0x2222_0000;
        PutHost(host);
        _memory.WriteUInt32(host + Profile.Host.WorkMan, workMan);
        var start = Profile.Functions[GameFunctions.WorkStart];
        var destination = Profile.Functions[GameFunctions.WorkMoveSetDestination];
        var profile = new ProfileData
        {
            Base = Profile.Base,
            Host = Profile.Host,
            Functions = new(Profile.Functions)
            {
                [GameFunctions.WorkStart] = new GameFunction { Rva = start.Rva, Signature = start.Signature, Convention = start.Convention,
                    Args = ["1", "work", "0"] },
                [GameFunctions.WorkMoveSetDestination] = new GameFunction { Rva = destination.Rva, Signature = destination.Signature,
                    Convention = destination.Convention, Args = ["type", "data"] },
            },
            MoveTypes = new MoveTypes { Direct = 0 },
        };

        var result = Caller(profile).MoveTo(new Position(1f, 2f, 3f));

        Assert.True(result.Ok, result.Details);
        Assert.Equal(StubBuilder.MoveTo(workMan, Address(GameFunctions.WorkCreate), Address(GameFunctions.WorkMoveSetDestination),
            [0, DataAddress], Address(GameFunctions.WorkStart), [1, null, 0]), _runner.Runs.Single().Stub);
    }

    // Comeback 1.4.6: «выбрать цель» — метод персонажа (this = перс, stdcall-очистка как у thiscall), «снять цель» — он же с 0
    private ProfileData HostMethodProfile(uint host)
    {
        const uint basePtr = 0x1000_0000, game = 0x1001_0000;
        _memory.WriteUInt32(BasePointer, basePtr);
        _memory.WriteUInt32(basePtr + 0x1C, game);
        _memory.WriteUInt32(game + 0x28, host);
        var select = Profile.Functions[GameFunctions.SelectTarget];
        GameFunction Method(params string[] args) => new() { Rva = select.Rva, Signature = select.Signature, Convention = CallingConvention.Thiscall,
            This = FunctionThis.Host, Args = [.. args] };
        return new ProfileData
        {
            Base = new BaseOffsets { Game = 0x1C },
            Host = new HostOffsets { Struct = 0x28 },
            Functions = new() { [GameFunctions.SelectTarget] = Method("wid"), [GameFunctions.Unselect] = Method("0") },
        };
    }

    [Fact]
    public void HostMethodGetsHostFromMemory()
    {
        const uint host = 0x2F37_2008;

        var result = Caller(HostMethodProfile(host)).SelectTarget(0x801040C0);

        Assert.True(result.Ok, result.Details);
        Assert.Equal(StubBuilder.Call(Address(GameFunctions.SelectTarget), CallingConvention.Thiscall, host, [0x801040C0]), _runner.Runs.Single().Stub);
    }

    [Fact]
    public void ArgsFromProfileCanBeNumbers()
    {
        const uint host = 0x2F37_2008;

        Caller(HostMethodProfile(host)).Unselect();

        Assert.Equal(StubBuilder.Call(Address(GameFunctions.SelectTarget), CallingConvention.Thiscall, host, [0]), _runner.Runs.Single().Stub);
    }

    [Fact]
    public void HostMethodWithoutHostIsRefused()
    {
        var result = Caller(HostMethodProfile(0)).SelectTarget(1);

        Assert.False(result.Ok);
        Assert.Contains("не в мире", result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Theory]
    [InlineData("pwclassic136")]
    [InlineData("comeback136")]
    [InlineData("comeback146")]
    public void ShippedProfilesDescribeEveryFunctionCorrectly(string id)
    {
        // Функции на своих местах — значит, всё, что осталось в Problems, — ошибка описания в профиле (её видно при «Старт»)
        var profile = new ProfileCatalog().Load(id).Data;
        var memory = new MemoryImage();
        foreach (var function in profile.Functions.Values)
            memory.WriteBytes(ModuleBase + function.Rva, CodeFor(function.Signature!));

        Assert.Empty(new GameCaller(memory, _runner, ModuleBase, new GameRoots(memory, BasePointer, profile), profile).Problems);
    }

    [Fact]
    public void ProfileMistakeIsKnownBeforeAnyCall()
    {
        var select = Profile.Functions[GameFunctions.SelectTarget];
        var profile = new ProfileData
        {
            Functions = new() { [GameFunctions.SelectTarget] = new GameFunction { Rva = select.Rva, Signature = select.Signature, Args = ["wid", "опечатка"] } },
        };

        var caller = Caller(profile);

        Assert.False(caller.Can(GameFunctions.SelectTarget));
        var problem = Assert.Single(caller.Problems);
        Assert.Equal(GameFunctions.SelectTarget, problem.Name);
        Assert.Contains("опечатка", problem.Why);
    }

    [Fact]
    public void UnknownArgInProfileIsRefused()
    {
        var select = Profile.Functions[GameFunctions.SelectTarget];
        var profile = new ProfileData
        {
            Functions = new() { [GameFunctions.SelectTarget] = new GameFunction { Rva = select.Rva, Signature = select.Signature, Args = ["wid", "опечатка"] } },
        };

        var result = Caller(profile).SelectTarget(1);

        Assert.False(result.Ok);
        Assert.Contains("опечатка", result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void RegistersFromProfile()
    {
        var useItem = Profile.Functions[GameFunctions.UseItem];
        var profile = new ProfileData
        {
            Functions = new()
            {
                [GameFunctions.UseItem] = new GameFunction
                {
                    Rva = useItem.Rva, Signature = useItem.Signature, Convention = CallingConvention.Cdecl,
                    Args = ["tid", "count"], Registers = new() { ["ecx"] = "where", ["edx"] = "slot" },
                },
            },
        };

        Caller(profile).UseItem(new InventoryItem(1, 8647, 0, 1, null, null));

        Assert.Equal(StubBuilder.Call(Address(GameFunctions.UseItem), CallingConvention.Cdecl, 0, [8647, 1], ecx: 0, edx: 1),
            _runner.Runs.Single().Stub);
    }

    [Fact]
    public void UnknownRegisterIsRefused()
    {
        var useItem = Profile.Functions[GameFunctions.UseItem];
        var profile = new ProfileData
        {
            Functions = new()
            {
                [GameFunctions.UseItem] = new GameFunction { Rva = useItem.Rva, Signature = useItem.Signature, Registers = new() { ["esi"] = "slot" } },
            },
        };

        var result = Caller(profile).UseItem(new InventoryItem(1, 8647, 0, 1, null, null));

        Assert.False(result.Ok);
        Assert.Contains("esi", result.Details);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void SessionMethodGetsSessionFromMemory()
    {
        const uint basePtr = 0x1000_0000, session = 0x3300_0000;
        _memory.WriteUInt32(BasePointer, basePtr);
        _memory.WriteUInt32(basePtr + 0x20, session);
        var cast = Profile.Functions[GameFunctions.CastSkill];
        var profile = new ProfileData
        {
            Base = new BaseOffsets { Session = 0x20 },
            Functions = new()
            {
                [GameFunctions.CastSkill] = new GameFunction
                {
                    Rva = cast.Rva, Signature = cast.Signature, Convention = CallingConvention.Thiscall, This = FunctionThis.Session,
                },
            },
        };

        Caller(profile).CastSkill(330, 0x80116200);

        Assert.Equal(StubBuilder.Call(Address(GameFunctions.CastSkill), CallingConvention.Thiscall, session, [330, 0, 1, DataAddress]),
            _runner.Runs.Single().Stub);
    }

    [Fact]
    public void ThisOffsetIsAddedToSession()
    {
        const uint basePtr = 0x1000_0000, session = 0x3300_0000;
        _memory.WriteUInt32(BasePointer, basePtr);
        _memory.WriteUInt32(basePtr + 0x20, session);
        var cancel = Profile.Functions[GameFunctions.CancelAction];
        var profile = new ProfileData
        {
            Base = new BaseOffsets { Session = 0x20 },
            Functions = new()
            {
                [GameFunctions.CancelAction] = new GameFunction
                {
                    Rva = cancel.Rva, Signature = cancel.Signature, Convention = CallingConvention.Thiscall, This = FunctionThis.Session,
                    ThisOffset = 0x40,
                },
            },
        };

        Caller(profile).CancelAction();

        Assert.Equal(StubBuilder.Call(Address(GameFunctions.CancelAction), CallingConvention.Thiscall, session + 0x40, []),
            _runner.Runs.Single().Stub);
    }

    [Fact]
    public void SessionMethodWithoutSessionOffsetIsRefused()
    {
        var cast = Profile.Functions[GameFunctions.CastSkill];
        var profile = new ProfileData
        {
            Functions = new() { [GameFunctions.CastSkill] = new GameFunction { Rva = cast.Rva, Signature = cast.Signature, This = FunctionThis.Session } },
        };

        Assert.False(Caller(profile).CastSkill(330, 1).Ok);
        Assert.Empty(_runner.Runs);
    }

    // Comeback 1.4.6: личка — метод связи, ник в начале данных, текст с 0x40, канал 0, WID, без предмета
    private ProfileData PrivateChatProfile()
    {
        var chat = new ProfileCatalog().Load("comeback146").Data.Functions[GameFunctions.PrivateChat];
        _memory.WriteBytes(ModuleBase + chat.Rva, CodeFor(chat.Signature!));
        return new ProfileData { Base = Profile.Base, Functions = new() { [GameFunctions.PrivateChat] = chat } };
    }

    [Fact]
    public void PrivateChatPutsNickAndTextIntoData()
    {
        var profile = PrivateChatProfile();
        PutHost();

        var result = Caller(profile).PrivateChat("Странник", ")))", 0x0123_4567);

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Equal(StubBuilder.Call(ModuleBase + profile.Functions[GameFunctions.PrivateChat].Rva, CallingConvention.Thiscall, Session,
            [DataAddress, DataAddress + 0x40, 0, 0x0123_4567, 0xFFFFFFFF, 0xFFFFFFFF]), run.Stub);
        var data = run.Data!;
        Assert.Equal("Странник\0", System.Text.Encoding.Unicode.GetString(data, 0, 18));
        Assert.All(data.Skip(18).Take(0x40 - 18), b => Assert.Equal(0, b));
        Assert.Equal(")))\0", System.Text.Encoding.Unicode.GetString(data, 0x40, data.Length - 0x40));
    }

    // Comeback 1.4.6: строка в чат у себя — метод окон мира ([[game + ui.managers] + ui.inGame], если там мир), как у окна чата
    private ProfileData ChatLineProfile(uint active = 1)
    {
        var comeback = new ProfileCatalog().Load("comeback146").Data;
        var add = comeback.Functions[GameFunctions.AddChatMessage];
        _memory.WriteBytes(ModuleBase + add.Rva, CodeFor(add.Signature!));
        const uint basePtr = 0x1000_0000, game = 0x1001_0000, managers = 0x1002_0000;
        _memory.WriteUInt32(BasePointer, basePtr);
        _memory.WriteUInt32(basePtr + Profile.Base.Game, game);
        _memory.WriteUInt32(game + comeback.Ui.Managers, managers);
        _memory.WriteUInt32(managers + comeback.Ui.Active, active);
        _memory.WriteUInt32(managers + comeback.Ui.InGame, GameUi);
        return new ProfileData { Base = Profile.Base, Ui = comeback.Ui, Functions = new() { [GameFunctions.AddChatMessage] = add } };
    }

    private const uint GameUi = 0x3400_0000;
    private const uint NpcWindow = 0x3500_0000;

    // Comeback 1.4.6: ответ вариантом окна NPC — метод самого окна ([окна мира + ui.npcDialog])
    private ProfileData NpcChooseProfile(uint window = NpcWindow)
    {
        var comeback = new ProfileCatalog().Load("comeback146").Data;
        var choose = comeback.Functions[GameFunctions.NpcDialogChoose];
        _memory.WriteBytes(ModuleBase + choose.Rva, CodeFor(choose.Signature!));
        const uint basePtr = 0x1000_0000, game = 0x1001_0000, managers = 0x1002_0000;
        _memory.WriteUInt32(BasePointer, basePtr);
        _memory.WriteUInt32(basePtr + Profile.Base.Game, game);
        _memory.WriteUInt32(game + comeback.Ui.Managers, managers);
        _memory.WriteUInt32(managers + comeback.Ui.Active, 1);
        _memory.WriteUInt32(managers + comeback.Ui.InGame, GameUi);
        _memory.WriteUInt32(GameUi + comeback.Ui.NpcDialog, window);
        return new ProfileData { Base = Profile.Base, Ui = comeback.Ui, Functions = new() { [GameFunctions.NpcDialogChoose] = choose } };
    }

    [Fact]
    public void NpcDialogChooseCallsNpcWindowWithOptionIndex()
    {
        var profile = NpcChooseProfile();

        var result = Caller(profile).NpcDialogChoose(2);

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Null(run.Data);
        Assert.Equal(StubBuilder.Call(ModuleBase + profile.Functions[GameFunctions.NpcDialogChoose].Rva, CallingConvention.Thiscall,
            NpcWindow, [2]), run.Stub);
    }

    [Fact]
    public void NpcDialogChooseRefusedWithoutNpcWindowOrFunction()
    {
        // Окна NPC в окнах мира нет — не вызывать с пустым this
        Assert.False(Caller(NpcChooseProfile(window: 0)).NpcDialogChoose(0).Ok);
        // PW Classic: функция не найдена — отказ с причиной
        Assert.False(Caller().NpcDialogChoose(0).Ok);
        Assert.Empty(_runner.Runs);
    }

    private const uint SkillWindow = 0x3600_0000;

    // Comeback 1.4.6: открыть окно «Умения» — метод самого окна ([окна мира + ui.skillDialog])
    private ProfileData SkillWindowProfile(uint window = SkillWindow)
    {
        var comeback = new ProfileCatalog().Load("comeback146").Data;
        var show = comeback.Functions[GameFunctions.SkillDialogShow];
        _memory.WriteBytes(ModuleBase + show.Rva, CodeFor(show.Signature!));
        const uint basePtr = 0x1000_0000, game = 0x1001_0000, managers = 0x1002_0000;
        _memory.WriteUInt32(BasePointer, basePtr);
        _memory.WriteUInt32(basePtr + Profile.Base.Game, game);
        _memory.WriteUInt32(game + comeback.Ui.Managers, managers);
        _memory.WriteUInt32(managers + comeback.Ui.Active, 1);
        _memory.WriteUInt32(managers + comeback.Ui.InGame, GameUi);
        _memory.WriteUInt32(GameUi + comeback.Ui.SkillDialog, window);
        return new ProfileData { Base = Profile.Base, Ui = comeback.Ui, Functions = new() { [GameFunctions.SkillDialogShow] = show } };
    }

    [Fact]
    public void OpenSkillDialogCallsSkillWindowWithTabZero()
    {
        var profile = SkillWindowProfile();

        var result = Caller(profile).OpenSkillDialog();

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Null(run.Data);
        Assert.Equal(StubBuilder.Call(ModuleBase + profile.Functions[GameFunctions.SkillDialogShow].Rva, CallingConvention.Thiscall,
            SkillWindow, [0]), run.Stub);
    }

    [Fact]
    public void OpenSkillDialogRefusedWithoutWindowOrFunction()
    {
        // Окна умений в окнах мира нет — не вызывать с пустым this
        Assert.False(Caller(SkillWindowProfile(window: 0)).OpenSkillDialog().Ok);
        // PW Classic: функция не найдена — отказ с причиной
        Assert.False(Caller().OpenSkillDialog().Ok);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void AddChatMessageGoesToGameUiWithLineInData()
    {
        var profile = ChatLineProfile();

        var result = Caller(profile).AddChatMessage("Вы говорите с &Друг&: )))", GameCaller.ChatChannelWhisper);

        Assert.True(result.Ok, result.Details);
        var run = Assert.Single(_runner.Runs);
        Assert.Equal(StubBuilder.Call(ModuleBase + profile.Functions[GameFunctions.AddChatMessage].Rva, CallingConvention.Thiscall, GameUi,
            [DataAddress, 4, 0xFFFFFFFF, 0, 0, 0, 0, 0]), run.Stub);
        Assert.Equal("Вы говорите с &Друг&: )))\0", System.Text.Encoding.Unicode.GetString(run.Data!));
    }

    [Fact]
    public void AddChatMessageRefusedOutsideWorldOrEmpty()
    {
        // Экран входа: окон мира нет — не вызывать
        Assert.False(Caller(ChatLineProfile(active: 0)).AddChatMessage("строка", GameCaller.ChatChannelWhisper).Ok);
        Assert.False(Caller(ChatLineProfile()).AddChatMessage("", GameCaller.ChatChannelWhisper).Ok);
        Assert.Empty(_runner.Runs);
    }

    [Theory]
    [InlineData("", "текст")]
    [InlineData("Ник", "")]
    [InlineData("ОченьОченьДлинныйНикБольшеТридцатиОдного", "текст")]
    public void PrivateChatRefusesEmptyOrTooLong(string nick, string text)
    {
        var profile = PrivateChatProfile();
        PutHost();

        Assert.False(Caller(profile).PrivateChat(nick, text).Ok);
        Assert.False(Caller(profile).PrivateChat("Ник", new string('a', GameCaller.MaxChatText + 1)).Ok);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public void RunnerTimeoutIsReported()
    {
        _runner.Result = new RemoteRunResult(RemoteRunStatus.Timeout, "поток в игре не закончился за 5 с");
        PutHost();

        var result = Caller().Unselect();

        Assert.False(result.Ok);
        Assert.Contains("5 с", result.Details);
    }

    // Вызовы из двух потоков: каждый уходит со своими данными, счёт отказов у сторожа окна не путается
    private sealed class ConcurrentRunner : IRemoteRunner
    {
        public ConcurrentBag<string> Stubs { get; } = [];

        public RemoteRunResult Run(byte[]? data, Func<uint, byte[]> buildStub)
        {
            Stubs.Add(Convert.ToBase64String(buildStub(DataAddress)));
            return new RemoteRunResult(RemoteRunStatus.Done);
        }
    }

    [Fact]
    public void CallsFromTwoThreadsKeepTheirOwnArguments()
    {
        // Мозг и водитель нового пути зовут игру каждый из своего потока, через один GameCaller и один сторож окна
        PutHost();
        var runner = new ConcurrentRunner();
        var watch = new WindowLossWatch(runner);
        var caller = new GameCaller(_memory, watch, ModuleBase, new GameRoots(_memory, BasePointer, Profile), Profile);
        using var start = new Barrier(2);
        var failed = new ConcurrentBag<string>();
        Task Calls(uint first) => Task.Run(() =>
        {
            start.SignalAndWait();
            for (var i = 0u; i < 1000; i++)
                if (caller.SelectTarget(first + i) is { Ok: false } refused)
                    failed.Add(refused.Details);
        });

        Assert.True(Task.WaitAll([Calls(0x80000000), Calls(0x90000000)], TimeSpan.FromSeconds(30)));

        Assert.Empty(failed);
        var expected = Enumerable.Range(0, 1000).SelectMany(i => new[] { 0x80000000u + (uint)i, 0x90000000u + (uint)i })
            .Select(wid => Convert.ToBase64String(StubBuilder.Call(Address(GameFunctions.SelectTarget), CallingConvention.Thiscall, Host, [wid])))
            .OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(expected, runner.Stubs.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Null(watch.Broken);
    }
}
