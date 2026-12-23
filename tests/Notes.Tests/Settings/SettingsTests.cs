using System;
using System.IO;
using System.Linq;
using Notes.Core.Logging;
using Notes.Core.Settings;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Settings;

public class SettingsTests
{
    [Fact]
    public void DefaultsMatchOldBot()
    {
        var s = new BotSettings();

        Assert.Equal(80, s.Potions.HpPercent);
        Assert.Equal(30, s.Potions.MpPercent);
        Assert.Equal(70, s.Pet.HealPercent);
        Assert.Equal(1, s.Pet.Cage);
        Assert.True(s.Pet.Feed);
        Assert.Equal("", s.Pet.Food);
        Assert.Equal(8f, s.Combat.ComeCloserDistance);
        Assert.Equal(4, s.Loot.Attempts);
        Assert.Equal(299, s.Combat.AttackSkillId);
        Assert.True(s.Connection.RenameWindows);
        Assert.Equal(120, s.Target.MobTimeoutSeconds);
        Assert.Equal(60, s.Target.FarmRadius);
    }

    [Fact]
    public void CloneIsIndependent()
    {
        var window = new BotSettings();
        window.Target.MobNames.Add("Волк");

        var bot = window.Clone();
        window.Target.MobNames.Add("Медведь");
        window.Pet.Enabled = false;

        Assert.Equal(["Волк"], bot.Target.MobNames);
        Assert.True(bot.Pet.Enabled);
    }

    [Fact]
    public void MissingFieldsGetDefaultsAndUnknownAreIgnored()
    {
        // Файл от другой версии бота: части полей нет, есть лишнее (и убранные ключи, как «свой путь» walk.smart)
        var s = SettingsJson.Parse("""{ "pet": { "cage": 3 }, "oldThing": 1, "potions": { "hpPercent": 50, "extra": true }, "walk": { "smart": false, "aggroMargin": 7 } }""");

        Assert.Equal(3, s.Pet.Cage);
        Assert.True(s.Pet.Enabled);
        Assert.Equal(50, s.Potions.HpPercent);
        Assert.Equal(30, s.Potions.MpPercent);
        Assert.Equal(4, s.Loot.Attempts);
        Assert.Equal(7, s.Walk.AggroMargin);
    }

    [Fact]
    public void OldFileWithoutUseFlight_WalksAsBefore()
    {
        // Персонаж из прошлой версии: ключа walk.useFlight нет — походы пешком, как раньше; сбор по маршруту — по своей галочке
        var s = SettingsJson.Parse("""{ "walk": { "jumps": false, "teleport": true }, "route": { "chooseTravel": false } }""");

        Assert.False(s.Walk.UseFlight);
        Assert.Equal(100, s.Walk.FlyFrom);
        Assert.False(s.Route.ChooseTravel);
    }

    // «Вкладывать очки сам»: по умолчанию выключено; старый файл с выбранным сценарием (выбора больше нет) — включено (бот вкладывал),
    // без сценария — нет; старый ключ в файл не пишется
    [Fact]
    public void AutoStats_DefaultOff_OldFileWithBuildOn()
    {
        Assert.False(new BotSettings().Develop.AutoStats);
        Assert.True(SettingsJson.Parse("""{ "develop": { "statBuild": "barbarian-tank" } }""").Develop.AutoStats);
        Assert.False(SettingsJson.Parse("""{ "develop": { "statBuild": "" } }""").Develop.AutoStats);
        Assert.False(SettingsJson.Parse("""{ "develop": { "statBuild": "barbarian-tank", "autoStats": false } }""").Develop.AutoStats);

        var s = new BotSettings();
        Assert.False(SettingsJson.Parse(SettingsJson.Serialize(s)).Develop.AutoStats);
        Assert.DoesNotContain("statBuild", SettingsJson.Serialize(SettingsJson.Parse("""{ "develop": { "statBuild": "barbarian-tank" } }""")));
        s.Develop.AutoStats = true;
        Assert.Contains("\"autoStats\": true", SettingsJson.Serialize(s));
        Assert.True(SettingsJson.Parse(SettingsJson.Serialize(s)).Develop.AutoStats);
    }

    // Скиллы: по умолчанию не учим; ограничения — без пустых и повторов (последняя), уровень 0…99; старый ключ сценария — без ошибки
    [Fact]
    public void SkillLimits_CleanedAndSaved()
    {
        Assert.False(new BotSettings().Develop.AutoSkills);
        var s = SettingsJson.Parse("""
            { "develop": { "skillBuild": "priest-heal", "autoSkills": true, "skillLimits": [
              { "skill": 113, "name": " Молитва ", "maxLevel": 3 }, { "skill": 0, "maxLevel": 1 }, null,
              { "skill": 18, "maxLevel": 200 }, { "skill": 113, "name": "Молитва", "maxLevel": 0 } ] } }
            """);
        Assert.True(s.Develop.AutoSkills);
        Assert.Equal([(18, "", 99), (113, "Молитва", 0)], s.Develop.SkillLimits.Select(l => (l.Skill, l.Name, l.MaxLevel)));
        var again = SettingsJson.Parse(SettingsJson.Serialize(s));
        Assert.Equal([(18, "", 99), (113, "Молитва", 0)], again.Develop.SkillLimits.Select(l => (l.Skill, l.Name, l.MaxLevel)));

        // Запас денег: не задан — по уровню (null); своё число сохраняется, меньше нуля — 0
        Assert.Null(again.Develop.KeepMoney);
        again.Develop.KeepMoney = 5000;
        Assert.Equal(5000, SettingsJson.Parse(SettingsJson.Serialize(again)).Develop.KeepMoney);
        Assert.Equal(0, SettingsJson.Parse("""{ "develop": { "keepMoney": -3 } }""").Develop.KeepMoney);
    }

    [Fact]
    public void UseFlightSurvivesSaveAndLoad()
    {
        var s = new BotSettings();
        s.Walk.UseFlight = true;

        Assert.True(SettingsJson.Parse(SettingsJson.Serialize(s)).Walk.UseFlight);
    }

    [Theory]
    [InlineData(250, 250)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(100000, 9999)]
    public void FlyFrom_SavedWithinLimits(int value, int expected)
    {
        var s = new BotSettings();
        SettingsPath.Write(s, "walk.flyFrom", value);

        Assert.Equal(expected, SettingsJson.Parse(SettingsJson.Serialize(s)).Walk.FlyFrom);
    }

    [Fact]
    public void NullGroupBecomesDefault()
    {
        var s = SettingsJson.Parse("""{ "pet": null, "target": { "mobNames": null } }""");

        Assert.Equal(1, s.Pet.Cage);
        Assert.Empty(s.Target.MobNames);
    }

    [Fact]
    public void OutOfRangeValuesAreClamped()
    {
        var s = SettingsJson.Parse("""{ "pet": { "cage": 42, "healPercent": -5 }, "potions": { "hpPercent": 300 } }""");

        Assert.Equal(32, s.Pet.Cage);
        Assert.Equal(0, s.Pet.HealPercent);
        Assert.Equal(100, s.Potions.HpPercent);
    }

    [Fact]
    public void MobNamesAreCleaned()
    {
        var s = SettingsJson.Parse("""{ "target": { "mobNames": [" Волк ", "волк", "", "  ", "Медведь"] } }""");

        Assert.Equal(["Волк", "Медведь"], s.Target.MobNames);
    }

    [Theory]
    [InlineData(false, "Медведь", true)] // список выключен — любой моб
    [InlineData(true, "Волк", true)]
    [InlineData(true, "  волк ", true)] // регистр и пробелы не важны
    [InlineData(true, "Медведь", false)]
    [InlineData(true, null, false)] // имя не прочиталось — не нападаем
    public void MobListFiltersByName(bool useList, string? mobName, bool allowed)
    {
        var target = new TargetSettings { UseMobList = useList, MobNames = ["Волк", "Кабан"] };

        Assert.Equal(allowed, MobNameFilter.Allows(target, mobName));
    }

    [Fact]
    public void EmptyMobListAllowsNobody()
    {
        // «Только мобы из списка» с пустым списком — никого (раньше было «всех», и это удивляло)
        Assert.False(MobNameFilter.Allows(new TargetSettings { UseMobList = true }, "Медведь"));
        Assert.True(MobNameFilter.Allows(new TargetSettings { UseMobList = false }, "Медведь"));
    }

    [Theory]
    [InlineData(LootListMode.All, "Монета", GroundItemKind.Money, true)]
    [InlineData(LootListMode.All, "Залежь меди", GroundItemKind.Resource, false)] // ресурс — никогда
    [InlineData(LootListMode.OnlyListed, "мягкий мех ", GroundItemKind.Item, true)]
    [InlineData(LootListMode.OnlyListed, "Разорванный мех", GroundItemKind.Item, false)]
    [InlineData(LootListMode.OnlyListed, "", GroundItemKind.Item, false)] // название не прочиталось — не в белом списке
    [InlineData(LootListMode.ExceptListed, "Мягкий мех", GroundItemKind.Item, false)]
    [InlineData(LootListMode.ExceptListed, "Разорванный мех", GroundItemKind.Item, true)]
    public void LootListFiltersByName(LootListMode mode, string name, GroundItemKind kind, bool allowed)
    {
        var loot = new LootSettings { ListMode = mode, ItemNames = ["Мягкий мех"] };

        Assert.Equal(allowed, LootFilter.Allows(loot, kind, name));
    }

    [Theory]
    [InlineData(LootListMode.OnlyListed, "Предметы ДК", true)]
    [InlineData(LootListMode.OnlyListed, null, false)]
    [InlineData(LootListMode.ExceptListed, "Предметы ДК", false)]
    [InlineData(LootListMode.ExceptListed, null, true)]
    public void LootListFiltersByGroup(LootListMode mode, string? group, bool allowed)
    {
        // В списке группа, а не название: «Бивень» проходит как предмет ДК
        var loot = new LootSettings { ListMode = mode, ItemNames = ["Предметы ДК"] };

        Assert.Equal(allowed, LootFilter.Allows(loot, GroundItemKind.Item, "Бивень", group));
    }

    [Theory]
    [InlineData(LootListMode.OnlyListed)]
    [InlineData(LootListMode.ExceptListed)]
    public void MoneyIgnoresItemList(LootListMode mode)
    {
        // Монеты решает только галка: «только мех» их не отсекает, «кроме монет» в списке — тоже
        var loot = new LootSettings { ListMode = mode, ItemNames = ["Мягкий мех", "Монета"] };

        Assert.True(LootFilter.Allows(loot, GroundItemKind.Money, "Монета"));
        loot.PickMoney = false;
        Assert.False(LootFilter.Allows(loot, GroundItemKind.Money, "Монета"));
    }

    [Fact]
    public void LootKindSwitches()
    {
        var onlyMoney = new LootSettings { PickItems = false };

        Assert.True(LootFilter.Allows(onlyMoney, GroundItemKind.Money, "Монета"));
        Assert.False(LootFilter.Allows(onlyMoney, GroundItemKind.Item, "Мягкий мех"));
        Assert.False(LootFilter.Allows(new LootSettings { PickMoney = false }, GroundItemKind.Money, "Монета"));
    }

    [Fact]
    public void LogViewHidesDamageByDefaultAndKeepsChoice()
    {
        // Старый файл без раздела — урон скрыт; выбор переживает сохранение, пустой список — всё показано
        Assert.Equal([LogSources.Damage], SettingsJson.Parse("{}").LogView.Hidden);

        var s = SettingsJson.Parse("""{ "logView": { "onlyImportant": true, "hidden": [] } }""");
        var again = SettingsJson.Parse(SettingsJson.Serialize(s)).LogView;

        Assert.True(again.OnlyImportant);
        Assert.Empty(again.Hidden);
        Assert.Empty(SettingsJson.Parse("""{ "logView": { "hidden": null } }""").LogView.Hidden);
    }

    [Fact]
    public void LootSettingsSurviveSaveAndLoad()
    {
        var s = SettingsJson.Parse("""{ "loot": { "listMode": "ExceptListed", "itemNames": ["Разорванный мех", " разорванный мех"] } }""");

        Assert.Equal(LootListMode.ExceptListed, s.Loot.ListMode);
        Assert.Equal(["Разорванный мех"], s.Loot.ItemNames);
        Assert.Equal(LootListMode.ExceptListed, SettingsJson.Parse(SettingsJson.Serialize(s)).Loot.ListMode);
    }

    [Fact]
    public void FarmResourceListIsSeparateFromLoot()
    {
        var s = SettingsJson.Parse("""{ "loot": { "resourceMode": "OnlyListed", "resourceNames": ["Железная руда", " железная руда"] } }""");

        Assert.Equal(LootListMode.OnlyListed, s.Loot.ResourceMode);
        Assert.Equal(["Железная руда"], s.Loot.ResourceNames);
        Assert.Empty(s.Loot.ItemNames);
        var again = SettingsJson.Parse(SettingsJson.Serialize(s)).Loot;
        Assert.Equal(LootListMode.OnlyListed, again.ResourceMode);
        Assert.Equal(["Железная руда"], again.ResourceNames);
    }

    [Fact]
    public void BotWorksWithoutPet()
    {
        // Не друид: пет выключен, остальные настройки не зависят от него
        var s = SettingsJson.Parse("""{ "pet": { "enabled": false } }""");

        Assert.False(s.Pet.Enabled);
        Assert.True(s.Target.KillMobs);
    }
}

public class SettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "notes-settings-" + Guid.NewGuid().ToString("N"));

    private string File(string name) => Path.Combine(_directory, name);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void NoFileGivesDefaults()
    {
        var s = new SettingsStore(File("settings.json")).Load(out var problem);

        Assert.Null(problem);
        Assert.Equal(80, s.Potions.HpPercent);
    }

    [Fact]
    public void SaveAndLoadRoundTrip()
    {
        var store = new SettingsStore(File("settings.json"));
        var saved = new BotSettings();
        saved.Target.UseMobList = true;
        saved.Target.MobNames = ["Волк", "Кабан"];
        saved.Pet.Enabled = false;
        saved.Combat.ComeCloserDistance = 5.5f;
        saved.Target.FarmPoints = [FarmPoint.At("Поляна", new Position(-1800.5f, 220f, -110f))];
        saved.Target.FarmCenter = "Поляна";

        store.Save(saved);
        store.Save(saved); // второй раз — подмена существующего файла
        var loaded = store.Load(out var problem);

        Assert.Null(problem);
        Assert.Equal(["Волк", "Кабан"], loaded.Target.MobNames);
        Assert.False(loaded.Pet.Enabled);
        Assert.Equal(5.5f, loaded.Combat.ComeCloserDistance);
        Assert.Equal(new Position(-1800.5f, 220f, -110f), loaded.Target.SelectedFarmPoint?.Position);
        Assert.False(System.IO.File.Exists(File("settings.json.tmp")));
    }

    [Fact]
    public void SavedFileIsReadableJsonWithRussianNames()
    {
        var store = new SettingsStore(File("settings.json"));
        var s = new BotSettings();
        s.Target.MobNames = ["Волк"];

        store.Save(s);

        var text = System.IO.File.ReadAllText(File("settings.json"));
        Assert.Contains("\"Волк\"", text);
        Assert.Contains("\"mobNames\"", text);
    }

    [Fact]
    public void BrokenFileIsKeptAndDefaultsUsed()
    {
        Directory.CreateDirectory(_directory);
        System.IO.File.WriteAllText(File("settings.json"), "{ это не json");

        var s = new SettingsStore(File("settings.json")).Load(out var problem);

        Assert.NotNull(problem);
        Assert.Equal(80, s.Potions.HpPercent);
        Assert.Equal("{ это не json", System.IO.File.ReadAllText(File("settings.json.bad")));
    }

    [Fact]
    public void AnyEditIsReportedOnceAndSameValueIsNot()
    {
        // Окно привязано к полям напрямую и узнаёт о правке от самих настроек
        var s = new BotSettings();
        var edits = 0;
        s.Edited += () => edits++;

        s.Target.FarmRadius = 30;
        s.Route.DangerLevel = 30;
        s.Pet.GroundPet = "Пчела";
        s.Mode = BotMode.GatherResources;
        s.Target.FarmRadius = 30;

        Assert.Equal(4, edits);
    }

    [Fact]
    public void ReplacedPartIsWatchedAndOldOneIsNot()
    {
        var s = new BotSettings();
        var old = s.Loot;
        var edits = 0;
        s.Edited += () => edits++;

        s.Loot = new LootSettings();
        old.Attempts = 9;
        s.Loot.Attempts = 9;

        Assert.Equal(2, edits);
    }

    [Fact]
    public void LoadedSettingsReportEditsToo()
    {
        var s = SettingsJson.Parse("""{ "target": { "farmRadius": 40 } }""");
        var edits = 0;
        s.Edited += () => edits++;

        s.Target.FarmRadius = 50;

        Assert.Equal(1, edits);
    }

    [Fact]
    public void LevelUpModeStaysAfterNormalize()
    {
        var s = new BotSettings { Mode = BotMode.LevelUp }.Normalize();

        Assert.Equal(BotMode.LevelUp, s.Mode);
    }

    // Старый переключатель «Обычная атака» без скилла атаки — теперь скилл атаки «Обычная атака» (и со связкой: без скилла она не била)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldSwordWithoutSkillBecomesNormalAttackSkill(bool useCombo)
    {
        var s = SettingsJson.Parse($$"""{ "combat": { "useSkill": false, "useCombo": {{(useCombo ? "true" : "false")}}, "attackSkillId": 299, "useSword": true } }""");

        Assert.True(s.Combat.UseSkill);
        Assert.False(s.Combat.UseCombo);
        Assert.Equal(CombatSettings.NormalAttack, s.Combat.AttackSkillId);
        Assert.False(s.Combat.UseSword);
    }

    // Свой скилл атаки или связка — остаются, обычная атака — запасной (у связки её переносит в строку ComboStore.MoveSword)
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OldSwordWithSkillStaysAsFallback(bool useCombo)
    {
        var s = SettingsJson.Parse($$"""{ "combat": { "useSkill": true, "useCombo": {{(useCombo ? "true" : "false")}}, "attackSkillId": 299, "useSword": true } }""");

        Assert.True(s.Combat.UseSkill);
        Assert.Equal(useCombo, s.Combat.UseCombo);
        Assert.Equal(299, s.Combat.AttackSkillId);
        Assert.True(s.Combat.UseSword);
    }

    [Fact]
    public void NoSwordNoSkillStaysOff()
    {
        var s = SettingsJson.Parse("""{ "combat": { "useSkill": false, "attackSkillId": 299, "useSword": false } }""");

        Assert.False(s.Combat.UseSkill);
        Assert.Equal(299, s.Combat.AttackSkillId);
    }

    // «Всё равно брать» убрано (его заменяет очередь): старый список в файле пропускается, остальные настройки целы, обратно не пишется
    [Fact]
    public void OldForceListInFile_IsIgnoredAndNotWrittenBack()
    {
        var s = SettingsJson.Parse("""{ "quests": { "skipNames": ["Рудокоп"], "forceNames": ["Старый маяк"], "fightRadius": 40 } }""");

        Assert.Equal(["Рудокоп"], s.Quests.SkipNames);
        Assert.Equal(40, s.Quests.FightRadius);
        Assert.DoesNotContain("force", SettingsJson.Serialize(s), StringComparison.OrdinalIgnoreCase);
    }

    // Закреплённые живут до сдачи задания или перезапуска окна: старый список в файле пропускается и при сохранении исчезает
    [Fact]
    public void OldPinnedListInFile_IsIgnoredAndNotWrittenBack()
    {
        var s = SettingsJson.Parse("""{ "quests": { "skipNames": ["Рудокоп"], "pinnedNames": ["Волки", "Медведи"] } }""");

        Assert.Equal(["Рудокоп"], s.Quests.SkipNames);
        Assert.DoesNotContain("pinned", SettingsJson.Serialize(s), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OldFileWithoutQuestLists_OpensWithEmptyOnes()
    {
        var q = SettingsJson.Parse("""{ "quests": { "skipNames": ["Рудокоп"] } }""").Quests;

        Assert.Equal(["Рудокоп"], q.SkipNames);
        Assert.NotEmpty(q.StoneNames);
    }

    [Fact]
    public void QuestFightRadius_DefaultsTo60_ZeroKept_NormalizeClamps()
    {
        Assert.Equal(60, SettingsJson.Parse("""{ "quests": { "skipNames": [] } }""").Quests.FightRadius);
        Assert.Equal(0, SettingsJson.Parse("""{ "quests": { "fightRadius": 0 } }""").Quests.FightRadius);

        var s = new BotSettings();
        s.Quests.FightRadius = 9000;
        s.Normalize();
        Assert.Equal(500, s.Quests.FightRadius);
    }

    [Fact]
    public void QuestLists_NormalizeTrimsAndDropsDuplicates()
    {
        var s = new BotSettings();
        s.Quests.SkipNames = ["Маяк ", "  ", "МАЯК"];

        s.Normalize();

        Assert.Equal(["Маяк"], s.Quests.SkipNames);
    }
}
