using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Notes.Core.Resources;
using Notes.Core.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Notes.Tests.Resources;

/// <summary>Общий файл связок скиллов: видят все копии бота, правка одной связки не затирает другие, удалённая не возвращается.</summary>
public class ComboStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "notes-combos-" + Guid.NewGuid().ToString("N"));

    public ComboStoreTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // Две копии бота — два своих объекта на один файл
    private ComboStore Store() => new(Path.Combine(_folder, ComboStore.FileName));

    private static List<ComboRow> Rows(params int[] skills)
    {
        var rows = new List<ComboRow>();
        foreach (var skill in skills)
            rows.Add(new ComboRow
            {
                SkillId = skill,
                SkillName = $"с{skill}",
                Repeat = ComboRepeat.Interval,
                IntervalSeconds = 15,
                Conditions = [new ComboCondition { Check = ComboCheck.MobHp, Below = true, Value = 30 }],
            });
        return rows;
    }

    [Fact]
    public void NamesGetNextFreeNumber()
    {
        var store = Store();
        var first = store.Create();
        var second = store.Create();
        Assert.Equal("Связка 1", first.Name);
        Assert.Equal("Связка 2", second.Name);

        Assert.True(store.Rename(first.Id, "Мили"));
        Assert.False(store.Rename(second.Id, "мили"));
        Assert.False(store.Rename(second.Id, "  "));
        Assert.Equal("Связка 1", store.Create().Name);
    }

    [Fact]
    public void RowsRoundTripWithSettings()
    {
        var store = Store();
        var combo = store.Create();
        Assert.True(store.SaveRows(combo.Id, Rows(1, 2)));

        var saved = Store().Find(combo.Id)!;

        Assert.True(ComboStore.Same(Rows(1, 2), saved.Rows));
        Assert.Equal(ComboRepeat.Interval, saved.Rows[0].Repeat);
        Assert.Equal(ComboCheck.MobHp, saved.Rows[0].Conditions[0].Check);
        Assert.Contains("\"mobHp\"", File.ReadAllText(store.Path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OldFileWithoutEqualReadsAsBefore()
    {
        // Связки от версии без «=»: только «below»
        var store = Store();
        File.WriteAllText(store.Path, """
            { "version": 1, "combos": [ { "id": "a", "name": "Старая", "rows": [ { "skillId": 1, "conditions": [
              { "check": "MobHp", "below": true, "value": 30 }, { "check": "MyMp", "below": false, "value": 20 } ] } ] } ] }
            """);

        var conditions = store.Find("a")!.Rows[0].Conditions;

        Assert.Equal([ComboCompare.Below, ComboCompare.Above], conditions.ConvertAll(c => c.Compare));
        Assert.Equal(["HP моба < 30%", "моя MP > 20%"], conditions.ConvertAll(c => c.Text));
    }

    [Fact]
    public void EqualIsSavedOnlyWhenSet()
    {
        var store = Store();
        var rows = Rows(1);
        rows[0].Conditions.Add(new ComboCondition { Check = ComboCheck.MyHp, Compare = ComboCompare.Equal, Value = 50 });
        var combo = store.Create(rows);

        var conditions = Store().Find(combo.Id)!.Rows[0].Conditions;

        Assert.Equal([ComboCompare.Below, ComboCompare.Equal], conditions.ConvertAll(c => c.Compare));
        // «equal» — только у условия с «=»: остальные пишутся как раньше
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(store.Path), "\"equal\""));
    }

    [Fact]
    public void CreateCopiesRows()
    {
        var rows = Rows(7);
        var combo = Store().Create(rows);
        rows[0].SkillId = 8;

        Assert.Equal(7, Store().Find(combo.Id)!.Rows[0].SkillId);
    }

    [Fact]
    public void SyncLoadsRowsChangedByOtherCopy()
    {
        var combo = Store().Create(Rows(1));
        var combat = new CombatSettings { ComboId = combo.Id, Combo = Rows(1) };
        Assert.Equal(ComboSync.Unchanged, Store().Sync(combat));

        Store().SaveRows(combo.Id, Rows(3, 4));

        Assert.Equal(ComboSync.Loaded, Store().Sync(combat));
        Assert.Equal([3, 4], combat.Combo.ConvertAll(r => r.SkillId));
    }

    [Fact]
    public void DeletedComboIsNotRestored()
    {
        var store = Store();
        var combo = store.Create(Rows(1));
        var combat = new CombatSettings { ComboId = combo.Id, Combo = Rows(1) };
        Assert.True(store.Remove(combo.Id));

        Assert.Equal(ComboSync.Deleted, Store().Sync(combat));
        Assert.Equal("", combat.ComboId);
        Assert.Empty(combat.Combo);
        Assert.Null(store.Find(combo.Id));
    }

    [Fact]
    public void LostFileGetsComboBackFromCharacter()
    {
        var combat = new CombatSettings { ComboId = "abc", Combo = Rows(5) };

        Assert.Equal(ComboSync.Restored, Store().Sync(combat));

        var restored = Store().Find("abc")!;
        Assert.Equal("Связка 1", restored.Name);
        Assert.Equal(5, restored.Rows[0].SkillId);
    }

    [Fact]
    public void NotSelectedIsUnchanged()
    {
        var combat = new CombatSettings { Combo = Rows(5) };
        Assert.Equal(ComboSync.Unchanged, Store().Sync(combat));
        Assert.Empty(Store().All());
    }

    // ── Обычная атака ───────────────────────────────────────────────────────

    // Старая копия бота читает «Обычную атаку» без ошибки: это обычная строка, номер скилла — число; ни новых полей, ни новых слов.
    // Скилла с таким номером у перса нет — старая копия эту строку пропускает
    [Fact]
    public void NormalAttackRowIsPlainRowForOldCopies()
    {
        var store = Store();
        var combo = store.Create([.. Rows(1), ComboRow.NormalAttackRow()]);

        var rows = (JArray)JObject.Parse(File.ReadAllText(store.Path))["combos"]![0]!["rows"]!;
        Assert.Equal(Keys(rows[0]), Keys(rows[1]));
        Assert.Equal(JTokenType.Integer, rows[1]["skillId"]!.Type);
        JsonConvert.DeserializeObject<List<ComboRow>>(rows.ToString(),
            new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error, Converters = { new StringEnumConverter() } });
        Assert.Equal(2, Store().Find(combo.Id)!.Rows.Count);
    }

    // «Ждать подтверждения» включено (как у всех до этой настройки) — в файл не пишется; выключено — пишется и читается
    [Fact]
    public void WaitConfirmIsSavedOnlyWhenOff()
    {
        var store = Store();
        var rows = Rows(1, 2);
        rows[1].WaitConfirm = false;
        var combo = store.Create(rows);

        var file = (JArray)JObject.Parse(File.ReadAllText(store.Path))["combos"]![0]!["rows"]!;
        Assert.Null(file[0]["waitConfirm"]);
        Assert.Equal(false, (bool?)file[1]["waitConfirm"]);
        Assert.Equal([true, false], Store().Find(combo.Id)!.Rows.ConvertAll(r => r.WaitConfirm));
    }

    [Fact]
    public void OldFileWithoutWaitConfirmWaits()
    {
        var store = Store();
        File.WriteAllText(store.Path, """{ "version": 1, "combos": [ { "id": "a", "name": "Старая", "rows": [ { "skillId": 1 } ] } ] }""");

        Assert.True(store.Find("a")!.Rows[0].WaitConfirm);
    }

    private static List<string> Keys(JToken row) => ((JObject)row).Properties().Select(p => p.Name).ToList();

    private static CombatSettings Fighter(string comboId, List<ComboRow> rows, bool sword = true)
        => new() { UseSkill = true, UseCombo = true, UseSword = sword, ComboId = comboId, Combo = rows };

    // Связка общая, а старый переключатель был у персонажа свой: строку получает копия связки, сама она и другие персонажи — как были
    [Fact]
    public void SwordMovesIntoCopyOfSharedCombo()
    {
        var shared = Store().Create(Rows(1));
        var sword = Fighter(shared.Id, Rows(1));
        var noSword = Fighter(shared.Id, Rows(1), sword: false);

        Assert.NotNull(Store().MoveSword(sword));
        Assert.Null(Store().MoveSword(noSword));

        Assert.False(sword.UseSword);
        var copy = Store().Find(sword.ComboId)!;
        Assert.NotEqual(shared.Id, copy.Id);
        Assert.Equal("Связка 1 + обычная атака", copy.Name);
        Assert.Equal([1, CombatSettings.NormalAttack], copy.Rows.ConvertAll(r => r.SkillId));
        Assert.Empty(copy.Rows[1].Conditions);
        Assert.Equal(ComboRepeat.Always, copy.Rows[1].Repeat);
        Assert.True(ComboStore.Same(copy.Rows, sword.Combo));
        Assert.Equal([1], Store().Find(shared.Id)!.Rows.ConvertAll(r => r.SkillId));
        Assert.Equal(shared.Id, noSword.ComboId);
    }

    [Fact]
    public void SecondCharacterWithSwordGetsSameCopy()
    {
        var shared = Store().Create(Rows(1));
        var first = Fighter(shared.Id, Rows(1));
        var second = Fighter(shared.Id, Rows(1));

        Store().MoveSword(first);
        Store().MoveSword(second);

        Assert.Equal(first.ComboId, second.ComboId);
        Assert.Equal(2, Store().All().Count);
    }

    [Fact]
    public void SwordWithoutSavedComboGoesToCharacterRows()
    {
        var combat = Fighter("", Rows(2));

        Assert.NotNull(Store().MoveSword(combat));

        Assert.Equal([2, CombatSettings.NormalAttack], combat.Combo.ConvertAll(r => r.SkillId));
        Assert.Empty(Store().All());
    }

    [Fact]
    public void ComboEndingWithNormalAttackIsKept()
    {
        List<ComboRow> rows = [.. Rows(1), ComboRow.NormalAttackRow()];
        var shared = Store().Create(rows);
        var combat = Fighter(shared.Id, ComboStore.Copy(rows));

        Assert.Null(Store().MoveSword(combat));

        Assert.False(combat.UseSword);
        Assert.Equal(shared.Id, combat.ComboId);
        Assert.Single(Store().All());
    }

    // Один скилл атаки: обычная атака остаётся запасной, связки не трогаем
    [Fact]
    public void SwordWithSingleSkillIsNotMoved()
    {
        var combat = new CombatSettings { UseSkill = true, UseSword = true, AttackSkillId = 299 };

        Assert.Null(Store().MoveSword(combat));

        Assert.True(combat.UseSword);
        Assert.Empty(Store().All());
    }
}
