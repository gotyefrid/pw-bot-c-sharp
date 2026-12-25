using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.Profiles;
using Xunit;

namespace Notes.Tests.Profiles;

public class ProfileCatalogTests
{
    private readonly ProfileCatalog _catalog = new();

    [Fact]
    public void PwClassicIsEmbedded()
    {
        Assert.Contains("pwclassic136", _catalog.Ids);
    }

    [Fact]
    public void PwClassicKeyFacts()
    {
        // Клиент client.exe — ветки Comeback: перс +0x2C от game (у Comeback +0x28)
        var data = _catalog.Load("pwclassic136").Data;

        Assert.Equal("PW Classic 1.3.6", data.Name);
        Assert.Equal(0x1Cu, data.Base.Game);
        Assert.Equal(0x2Cu, data.Host.Struct);
        Assert.Equal(0x2B8u, data.Npc.State);
        Assert.Equal(769, data.World.SlotCount);
        Assert.Equal(0x10u, data.Skill.CooldownLeft);
        Assert.Equal(20, data.PetManager.CageCount);
        Assert.Equal(299, data.Skills.DefaultAttack);
        Assert.Equal([167, 329, 330], data.Skills.NotAttack);
    }

    [Theory]
    [InlineData("pwclassic136")]
    [InlineData("comeback136")]
    [InlineData("comeback146")]
    public void AllFunctionsHaveAddressAndLongSignature(string id)
    {
        var functions = _catalog.Load(id).Data.Functions;

        Assert.All(functions, f =>
        {
            Assert.NotEqual(0u, f.Value.Rva);
            Assert.NotNull(f.Value.Signature);
            Assert.True(f.Value.Signature!.FixedCount >= 10, $"{f.Key}: слишком короткая сигнатура");
        });
    }

    [Theory]
    [InlineData("pwclassic136")]
    [InlineData("comeback136")]
    [InlineData("comeback146")]
    public void EveryServerCanSwimUpWithExistingMoveFunction(string id)
    {
        // Отдельной функции «всплыть» нет: это уже найденное движение «плыть в точку» вверх (moveTypes.fly). Новый оффсет не
        // нужен, но функция движения и кнопка «Полёт» должны быть у каждого клиента — иначе всплытие не собрать.
        var profile = _catalog.Load(id);

        Assert.True(profile.Capabilities.Has(Capability.FlyTo));
        Assert.NotEqual(0u, profile.Data.MoveTypes.Fly);
        foreach (var name in new[]
                 {
                     GameFunctions.WorkCreate, GameFunctions.WorkMoveSetDestination, GameFunctions.WorkStart, GameFunctions.HostFly,
                 })
            Assert.Contains(name, profile.Data.Functions.Keys);
    }

    [Theory]
    [InlineData("pwclassic136")]
    [InlineData("comeback136")]
    [InlineData("comeback146")]
    public void EveryServerCanDoTheSame(string id)
    {
        // Бот на всех серверах умеет одно и то же: одинаковые функции, все возможности. Кроме того, чего в клиенте нет вовсе
        // (банк из сумки — только Comeback; на PW Classic банк открывается у банкира): там возможность честно недоступна, с причиной
        var profile = _catalog.Load(id);
        var hasRemoteBank = id != "pwclassic136";
        // Кнопки экрана входа и разговор с NPC вариантом — не во всех сборках; бот обходится без них (клавиши/свои действия)
        static bool Everywhere(string function) => function is not (GameFunctions.QuestCheck or GameFunctions.UiSetText
            or GameFunctions.LoginConfirm or GameFunctions.SelectRole or GameFunctions.SelectPlay or GameFunctions.AgreementAccept
            or GameFunctions.DialogCommand or GameFunctions.NpcDialogChoose or GameFunctions.SkillDialogShow);

        Assert.Equal(
            _catalog.Load("comeback136").Data.Functions.Keys
                .Where(k => hasRemoteBank || k != GameFunctions.OpenRemotePanel)
                .Where(Everywhere)
                .OrderBy(k => k),
            profile.Data.Functions.Keys.Where(Everywhere).OrderBy(k => k));
        // Лавка из сумки (ремонт без NPC) — та же кнопка сумки, что и банк
        Assert.All(Enum.GetValues(typeof(Capability)).Cast<Capability>()
                .Where(c => hasRemoteBank || c is not (Capability.RemoteBank or Capability.RemoteRepair))
                // Продажа и покупка из сумки — нигде пока не проверены в игре: продаём и покупаем у торговца
                .Where(c => c is not (Capability.RemoteSell or Capability.RemoteBuy))
                // Скиллы без учителя — только 1.4.6: на 1.3.6 их учат у NPC
                .Where(c => c != (id == "comeback146" ? Capability.LearnAtTeacher : Capability.LearnAnywhere)),
            c => Assert.Null(profile.Capabilities.WhyNot(c)));
        Assert.True(profile.Capabilities.Has(Capability.Party));
        Assert.True(profile.Capabilities.Has(Capability.PartyLeader));
        Assert.True(profile.Capabilities.Has(Capability.ReviveAccept));
        Assert.NotEmpty(profile.Data.Skills.Heal);
        Assert.NotEmpty(profile.Data.Skills.Revive);
        // Дальность оружия (подход обычной атакой): у 1.4.6/1.3.6 запись вида 4 того же размера, у PW Classic короче на 4 байта
        Assert.Equal(id == "pwclassic136" ? 0x288u : 0x28Cu, profile.Data.Gear.WeaponAttackRange);
        Assert.Equal(hasRemoteBank, profile.Capabilities.Has(Capability.RemoteBank));
        Assert.Equal(hasRemoteBank, profile.Capabilities.Has(Capability.RemoteRepair));
        Assert.Equal(id == "comeback146", profile.Capabilities.Has(Capability.LearnAnywhere));
        Assert.Equal(id != "comeback146", profile.Capabilities.Has(Capability.LearnAtTeacher));
        Assert.Equal(id != "comeback146" ? [(2, 121), (3, 122)] : [], profile.Data.Teacher.BranchMaps.Select(b => (b.Key, b.Value)).OrderBy(b => b.Key));
        // Какой скилл нужен раньше — чтобы не просить у учителя того, что он не даст
        Assert.Equal(id != "comeback146", profile.Data.Skill.Learn.Previous != 0);
        // Учат только у учителя — профиль обязан уметь его узнать, иначе «выучить» уйдёт любому NPC
        Assert.Equal(id != "comeback146", profile.Data.Host.TalkNpc != 0 && profile.Data.Teacher is { NpcService: not 0, ServiceKind: not 0, Skills: not 0, SkillCount: not 0 });
        Assert.False(profile.Capabilities.Has(Capability.RemoteSell));
        Assert.False(profile.Capabilities.Has(Capability.RemoteBuy));
        // Группы лута — данные игры, одни на всех; их названия хранятся в настройках персонажа
        Assert.NotEmpty(profile.Data.LootGroups);
        static IEnumerable<string> Groups(ServerProfile p) =>
            p.Data.LootGroups.Select(g => $"{g.Name}: типы {string.Join(",", g.Types)}, tid {string.Join(",", g.Tids)}");
        Assert.Equal(Groups(_catalog.Load("comeback136")), Groups(profile));
    }

    [Fact]
    public void ComebackHasOnlyWhatWasFound()
    {
        var profile = _catalog.Load("comeback146");

        Assert.Equal("Comeback 1.4.6", profile.Name);
        // Лечение пати по умолчанию и воскрешение — номера скиллов по текстам клиента 1.4.6
        Assert.Equal([(115, 50), (113, 70), (116, 80), (1381, 70)], profile.Data.Skills.Heal.Select(h => (h.Skill, h.Below)));
        Assert.Equal([18, 548], profile.Data.Skills.Revive);
        Assert.Equal(0x57u, profile.Data.Packets.ReviveAcceptCommand);
        Assert.Equal(0xCB8u, profile.Data.Host.ReviveOffer);
        Assert.Equal(0x20u, profile.Data.World.Npcs.SlotArray);
        // Выбор цели — метод персонажа: this берётся из памяти, «снять цель» — он же с нулём
        var select = profile.Data.Functions[GameFunctions.SelectTarget];
        Assert.Equal(FunctionThis.Host, select.This);
        Assert.Equal(["wid"], select.Args);
        Assert.Equal(["0"], profile.Data.Functions[GameFunctions.Unselect].Args);
        Assert.True(profile.Capabilities.Has(Capability.RecallPet));
        // Камни и яшма — по типу из справочника (проверено на живом клиенте: «Желтая яшма 3 ур.» 5322 — тип 5287)
        Assert.Equal([1956u, 1957u, 1958u, 1959u, 1960u], profile.Data.LootGroups.Single(g => g.Name == "Камни").Types);
        Assert.Equal([5287u], profile.Data.LootGroups.Single(g => g.Name == "Яшма").Types);
        Assert.Equal([761u], profile.Data.LootGroups.Single(g => g.Name == "Нефриты").Types);
        Assert.Equal([13632u, 13633u, 13634u, 13635u, 13636u, 13637u], profile.Data.LootGroups.Single(g => g.Name == "Сведения о Бездушных").Tids);
        Assert.Equal([23343u], profile.Data.LootGroups.Single(g => g.Name == "Кристалл дружбы").Tids);
        Assert.Equal(61, profile.Data.LootGroups.Single(g => g.Name == "Книги").Tids.Count);
        Assert.Equal([6348u, 5571u, 6347u], profile.Data.LootGroups.Single(g => g.Name == "Пилюля Тыквенная голова").Tids);
    }

    [Fact]
    public void ChatOnEveryServer()
    {
        // Список чата и фразы «кто убил» / «пет погиб» проверены на всех трёх клиентах
        foreach (var id in new[] { "comeback146", "comeback136", "pwclassic136" })
        {
            var chat = _catalog.Load(id).Data.Chat;
            Assert.NotNull(chat.Find);
            Assert.Equal(7u, chat.At);
            Assert.Contains("%s", chat.KilledBy);
            Assert.Equal("Питомец погиб.", chat.PetDied);
        }
    }

    [Fact]
    public void LaunchArgumentsOnEveryServer()
    {
        // Из bat рядом с клиентами всех трёх серверов: одинаковые до user:
        foreach (var id in new[] { "comeback146", "comeback136", "pwclassic136" })
            Assert.Equal(["startbypatcher", "game:cpw", "console:1"], _catalog.Load(id).Data.LaunchArguments);
    }

    [Fact]
    public void Comeback136IsPortedFrom146()
    {
        // Та же ветка клиента, что 1.4.6, другая сборка: все функции 1.4.6 на новых адресах, у перса сдвинуты поля
        var p136 = _catalog.Load("comeback136").Data;
        var p146 = _catalog.Load("comeback146").Data;

        Assert.Equal("Comeback 1.3.6", _catalog.Load("comeback136").Name);
        Assert.Equal(0x5A8u, p136.Host.TargetId);
        Assert.Equal(0x790u, p136.Host.MoveEnv);
        Assert.Equal(p146.Npc.State, p136.Npc.State);
    }

    [Fact]
    public void UnknownServerIsReported()
    {
        var error = Assert.Throws<ArgumentException>(() => _catalog.Load("nope"));
        Assert.Contains("pwclassic136", error.Message);
    }

    [Fact]
    public void FileNextToExeOverridesEmbedded()
    {
        var directory = Path.Combine(Path.GetTempPath(), "notes-profiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "pwclassic136.jsonc"),
                """
                // переопределённый профиль
                { "id": "pwclassic136", "name": "Тест", "base": { "game": "0x123" } }
                """);

            var data = new ProfileCatalog(directory).Load("pwclassic136").Data;

            Assert.Equal("Тест", data.Name);
            Assert.Equal(0x123u, data.Base.Game);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public class ProfileJsonTests
{
    [Fact]
    public void HexAndDecimalNumbersAreAccepted()
    {
        var data = ProfileJson.Parse("""{ "host": { "hp": "0x46C", "mp": 1136, "level": "1124" } }""");

        Assert.Equal(0x46Cu, data.Host.Hp);
        Assert.Equal(1136u, data.Host.Mp);
        Assert.Equal(1124u, data.Host.Level);
    }

    [Fact]
    public void EmptyOffsetIsNotFound()
    {
        // Ключ есть, значения нет — на этом клиенте не проверено: поле не читается
        var data = ProfileJson.Parse("""{ "host": { "hp": "", "mp": "0x470" } }""");

        Assert.Equal((0u, 0x470u), (data.Host.Hp, data.Host.Mp));
    }

    [Fact]
    public void EmptySignatureIsNotFound()
    {
        // Пустая строка вместо сигнатуры — тоже «не проверено»: искать нечего, а не ошибка разбора профиля
        var data = ProfileJson.Parse("""{ "chat": { "find": "", "at": "" } }""");

        Assert.Null(data.Chat.Find);
    }

    [Fact]
    public void TypoInFieldNameIsAnError()
    {
        // Опечатка не должна молча превращаться в смещение 0
        Assert.ThrowsAny<Exception>(() => ProfileJson.Parse("""{ "host": { "hpp": "0x46C" } }"""));
    }

    [Fact]
    public void BadHexIsAnError()
    {
        Assert.ThrowsAny<Exception>(() => ProfileJson.Parse("""{ "host": { "hp": "0xZZ" } }"""));
    }

    [Fact]
    public void BrokenHexInPatchRecipeIsAnError()
    {
        // Опечатка в байтах рецепта патча ловится при загрузке профиля — как любая другая ошибка в нём
        var json = """
            { "patch": { "originalSha256": "aa", "patchedSha256": "bb",
                         "edits": [ { "offset": "0x100", "expected": "74 4G", "new": "90 90" } ] } }
            """;

        Assert.ThrowsAny<Exception>(() => ProfileJson.Parse(json));
    }

    [Fact]
    public void PatchBytesAreParsedWithOrWithoutSpaces()
    {
        var data = ProfileJson.Parse("""
            { "patch": { "edits": [ { "offset": "0x100", "expected": "74 4F", "new": "9090" } ] } }
            """);

        var edit = data.Patch!.Edits.Single();
        Assert.Equal(new byte[] { 0x74, 0x4F }, edit.Expected);
        Assert.Equal(new byte[] { 0x90, 0x90 }, edit.New);
    }

    [Fact]
    public void FunctionIsParsed()
    {
        var data = ProfileJson.Parse("""
            { "functions": { "selectTarget": { "rva": "0x1F0330", "convention": "cdecl", "signature": "56 6A 06 E8 ?? ?? ?? ??" } } }
            """);

        var function = data.Functions[GameFunctions.SelectTarget];
        Assert.Equal(0x1F0330u, function.Rva);
        Assert.Equal("56 6A 06 E8 ?? ?? ?? ??", function.Signature!.ToString());
    }

    [Fact]
    public void SerializeAndParseAgain()
    {
        var original = new ProfileCatalog().Load("pwclassic136").Data;

        var copy = ProfileJson.Parse(ProfileJson.Serialize(original));

        Assert.Equal(original.Host.TargetId, copy.Host.TargetId);
        Assert.Equal(original.Functions.Keys.OrderBy(k => k), copy.Functions.Keys.OrderBy(k => k));
        Assert.Equal(original.Functions[GameFunctions.WorkStart].Signature!.ToString(), copy.Functions[GameFunctions.WorkStart].Signature!.ToString());
    }
}
