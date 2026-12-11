using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows.Media;
using Notes.App.Mvvm;
using Notes.Core.Settings;

namespace Notes.App;

/// <summary>Скилл в списке окна связки: иконка (только в игре), название и пометка «не изучен».</summary>
/// <param name="Missing">Персонаж в игре, а этого скилла у него нет.</param>
/// <param name="MissingText">Пометка для <paramref name="Missing"/>: «не изучен», у скиллов пета — «нет у петов».</param>
public sealed record ComboSkillChoice(int Id, string Name, ImageSource? Icon, bool Missing, string MissingText = "не изучен")
{
    public string Title => Missing ? $"{Name} ({MissingText})" : Name;
}

/// <summary>
/// Строка таблицы связки: номер, «вкл», скилл, условия одной строкой, как часто, «ждать». Галочка «вкл» правится прямо в
/// таблице — о правке говорит панели.
/// </summary>
public sealed class ComboLine(int number, ComboRow row, Action edited) : ObservableObject
{
    private ComboSkillChoice? _skill;

    public ComboRow Row { get; } = row;

    public string Number { get; } = $"{number}.";

    public bool Enabled
    {
        get => Row.Enabled;
        set
        {
            if (Row.Enabled == value)
                return;
            Row.Enabled = value;
            OnPropertyChanged();
            edited();
        }
    }

    /// <summary>Название скилла; нет у персонажа в игре — «(не изучен)» (у скиллов пета — «(нет у петов)»).</summary>
    public string Title => _skill?.Title ?? (Row.SkillName.Length > 0 ? Row.SkillName : $"скилл {Row.SkillId}");

    public ImageSource? Icon => _skill?.Icon;

    /// <summary>Скилла нет у персонажа — строка серая: бот её пропускает.</summary>
    public bool Missing => _skill?.Missing == true;

    public string When => ComboEditing.ConditionsText(Row);

    public string RepeatText => ComboEditing.RepeatText(Row);

    public string WaitText => Row.WaitReady ? "да" : "";

    /// <summary>Скилл строки из списка окна (иконка, изучен ли).</summary>
    public void Show(ComboSkillChoice? skill)
    {
        _skill = skill;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(Missing));
    }

    /// <summary>Поменяли поля строки.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(When));
        OnPropertyChanged(nameof(RepeatText));
        OnPropertyChanged(nameof(WaitText));
    }
}

/// <summary>Проверка в списке условия: «HP моба, %».</summary>
public sealed record ComboCheckChoice(ComboCheck Check, string Title);

/// <summary>Эффект моба в условии связки; 0 — любой.</summary>
public sealed record ComboEffectChoice(int Id, string Name);

/// <summary>Сравнение числа: «&lt;», «&gt;», «=».</summary>
public sealed record ComboOpChoice(ComboCompare Compare, string Title);

/// <summary>Эффект моба: «есть» / «нет».</summary>
public sealed record ComboEffectOpChoice(bool Below, string Title);

/// <summary>
/// Условие в окне строки связки: что проверяем, больше/меньше и число или про какой скилл. Правка — сразу в условие (копии
/// строки в <see cref="Panels.ComboRowDraft"/>), о ней говорит <c>edited</c>.
/// </summary>
public sealed class ComboConditionLine(ComboCondition condition, ObservableCollection<ComboSkillChoice> skills, Action edited) : ObservableObject
{
    private static readonly IReadOnlyList<ComboCheckChoice> AllChecks =
        ComboEditing.Checks.Select(c => new ComboCheckChoice(c, ComboEditing.CheckTitle(c))).ToList();

    private static readonly IReadOnlyList<ComboOpChoice> AllOps =
        [new(ComboCompare.Below, "<"), new(ComboCompare.Above, ">"), new(ComboCompare.Equal, "=")];

    private static readonly IReadOnlyList<ComboEffectOpChoice> AllEffectOps = [new(false, "есть"), new(true, "нет")];

    private static readonly IReadOnlyList<ComboEffectChoice> AllEffects =
        [new(0, "любой эффект"), .. Core.World.MobEffects.All.Select(e => new ComboEffectChoice(e.Id, e.Name))];

    // Списки — свойства экземпляра: привязка окна к статическому свойству через строку не находит его
    public IReadOnlyList<ComboCheckChoice> Checks => AllChecks;

    public IReadOnlyList<ComboOpChoice> Ops => AllOps;

    public IReadOnlyList<ComboEffectOpChoice> EffectOps => AllEffectOps;

    public IReadOnlyList<ComboEffectChoice> Effects => AllEffects;

    public ComboCondition Condition { get; } = condition;

    /// <summary>Скиллы для проверок про скилл — все изученные (список общий у условий, его пересобирает панель связок).</summary>
    public ObservableCollection<ComboSkillChoice> Skills { get; } = skills;

    public ComboCheck Check
    {
        get => Condition.Check;
        set
        {
            if (Condition.Check == value)
                return;
            ComboEditing.ChangeCheck(Condition, value);
            // Новая проверка про скилл, а скилл не выбран — первый из списка
            if (Condition.AboutSkill && Condition.SkillId <= 0 && Skills.FirstOrDefault(s => !s.Missing) is { } first)
            {
                Condition.SkillId = first.Id;
                Condition.SkillName = first.Name;
            }
            Reselect();
            edited();
        }
    }

    public bool AboutSkill => Condition.AboutSkill;

    public bool AboutNumber => !Condition.AboutSkill && !Condition.AboutEffect && !Condition.AboutBuff;

    public bool AboutEffect => Condition.AboutEffect;

    public bool AboutBuff => Condition.AboutBuff;

    /// <summary>
    /// Баф цели для выбора в окне: номер строкой, как имя варианта списка; проверка не про баф — null, чтобы список бафов не
    /// собирался зря при каждой правке числа.
    /// </summary>
    public string? BuffId
    {
        get => AboutBuff ? Value.ToString(CultureInfo.InvariantCulture) : null;
        set
        {
            if (AboutBuff && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                Value = id;
        }
    }

    /// <summary>Баф цели: название выбранного — пишется при выборе (номер — в <see cref="BuffId"/>).</summary>
    public string BuffName
    {
        get => Condition.BuffName;
        set
        {
            if (Condition.BuffName == (value ?? ""))
                return;
            Condition.BuffName = value ?? "";
            OnPropertyChanged();
            edited();
        }
    }

    /// <summary>Эффект моба и баф цели: true — «нет».</summary>
    public bool Below
    {
        get => Condition.Below;
        set
        {
            if (Condition.Below == value)
                return;
            Condition.Below = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Compare));
            edited();
        }
    }

    /// <summary>Число: меньше, больше или равно.</summary>
    public ComboCompare Compare
    {
        get => Condition.Compare;
        set
        {
            if (Condition.Compare == value)
                return;
            Condition.Compare = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Below));
            edited();
        }
    }

    public int Value
    {
        get => Condition.Value;
        set
        {
            // Границы — как у файла связок: иначе файл и персонаж разойдутся и строки перечитаются посреди ввода
            value = Math.Min(100000, Math.Max(0, value));
            if (Condition.Value == value)
                return;
            Condition.Value = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BuffId));
            edited();
        }
    }

    public int SkillId
    {
        get => Condition.SkillId;
        set
        {
            // 0 — пересборка списка скиллов сбросила выбор: это не выбор игрока
            if (value <= 0 || Condition.SkillId == value)
                return;
            Condition.SkillId = value;
            Condition.SkillName = Skills.FirstOrDefault(s => s.Id == value)?.Name ?? Condition.SkillName;
            OnPropertyChanged();
            edited();
        }
    }

    /// <summary>Перечитать всё (поменялась проверка или пересобран список скиллов).</summary>
    public void Reselect()
    {
        OnPropertyChanged(nameof(Check));
        OnPropertyChanged(nameof(AboutSkill));
        OnPropertyChanged(nameof(AboutNumber));
        OnPropertyChanged(nameof(AboutEffect));
        OnPropertyChanged(nameof(AboutBuff));
        OnPropertyChanged(nameof(BuffId));
        OnPropertyChanged(nameof(BuffName));
        OnPropertyChanged(nameof(Below));
        OnPropertyChanged(nameof(Compare));
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(SkillId));
    }
}
