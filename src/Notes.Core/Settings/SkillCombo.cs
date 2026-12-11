using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Newtonsoft.Json;

namespace Notes.Core.Settings;

/// <summary>
/// Строка связки скиллов: какой скилл, при каких условиях жать и как часто. Бот смотрит строки сверху вниз и жмёт первую
/// подходящую (<see cref="Brain.SkillComboPicker"/>).
/// </summary>
public sealed class ComboRow
{
    public int SkillId { get; set; }

    /// <summary>Название скилла, запомненное при выборе: для окна и лога, когда перс не в игре или скилла у него нет.</summary>
    public string SkillName { get; set; } = "";

    /// <summary>Выключенная строка пропускается, как будто её нет.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Все условия сразу; пусто — всегда.</summary>
    public List<ComboCondition> Conditions { get; set; } = [];

    /// <summary>
    /// Условия выполнены, а скилл на перезарядке: false — строку пропустить, смотреть ниже; true — ждать этот скилл, ниже не
    /// смотреть (жёсткая очередь «строго 1 → 2 → 3»).
    /// </summary>
    public bool WaitReady { get; set; }

    public ComboRepeat Repeat { get; set; } = ComboRepeat.Always;

    /// <summary>Для <see cref="ComboRepeat.Interval"/>: не чаще раза в столько секунд.</summary>
    public int IntervalSeconds { get; set; } = 10;

    /// <summary>
    /// true — нажатый скилл ждёт подтверждения игры (перезарядка или каст), пока ждёт — другие строки не жмутся. false — строка
    /// нажата, как только команда ушла, на следующем ходу бот смотрит другие строки; не приняла игра — бот не узнает. В файл
    /// пишется, только когда выключено: копии бота без этой настройки читают файл связок как раньше.
    /// </summary>
    [DefaultValue(true)]
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool WaitConfirm { get; set; } = true;

    /// <summary>Строка «Обычная атака» без условий, «каждый раз».</summary>
    public static ComboRow NormalAttackRow() => new() { SkillId = CombatSettings.NormalAttack, SkillName = CombatSettings.NormalAttackName };

    /// <summary>«Огненный шар» — по запомненному названию; названия нет — «скилл 123».</summary>
    [JsonIgnore]
    public string Title => SkillName.Length > 0 ? $"«{SkillName}»" : $"скилл {SkillId}";

    /// <summary>Без пустых строк и условий, значения — в пределах.</summary>
    public static List<ComboRow> Clean(IEnumerable<ComboRow?>? rows)
        => (rows ?? [])
            .Where(r => r is not null && r.SkillId > 0)
            .Select(r =>
            {
                r!.SkillName = r.SkillName?.Trim() ?? "";
                r.Conditions = (r.Conditions ?? []).Where(c => c is not null).Select(c => c.Clean()).ToList();
                r.IntervalSeconds = Math.Min(3600, Math.Max(1, r.IntervalSeconds));
                return r;
            })
            .ToList();
}

/// <summary>Как часто можно жать строку.</summary>
public enum ComboRepeat
{
    /// <summary>Каждый раз, как дойдёт очередь.</summary>
    Always,

    /// <summary>Один раз за бой с мобом.</summary>
    OncePerFight,

    /// <summary>Не чаще раза в <see cref="ComboRow.IntervalSeconds"/> секунд (и между боями).</summary>
    Interval,
}

/// <summary>Условие строки связки: что проверяем, больше, меньше или равно, с чем сравниваем.</summary>
public sealed class ComboCondition
{
    public ComboCheck Check { get; set; }

    /// <summary>
    /// Для числовых проверок: true — меньше <see cref="Value"/>, false — больше (если не <see cref="Equal"/>). Для эффекта моба и
    /// бафа (цели или своего): true — его нет.
    /// </summary>
    public bool Below { get; set; }

    /// <summary>
    /// Для числовых проверок: равно <see cref="Value"/> (у дробного значения — целая часть), <see cref="Below"/> не важно. В файл
    /// пишется, только когда включено: связки без него читаются как раньше, по <see cref="Below"/>.
    /// </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool Equal { get; set; }

    /// <summary>Как сравнивать число — одним полем для окна: из <see cref="Below"/> и <see cref="Equal"/>.</summary>
    [JsonIgnore]
    public ComboCompare Compare
    {
        get => Equal ? ComboCompare.Equal : Below ? ComboCompare.Below : ComboCompare.Above;
        set
        {
            Equal = value == ComboCompare.Equal;
            Below = value == ComboCompare.Below;
        }
    }

    /// <summary>Проценты (HP, MP, HP пета), метры (дистанция), секунды (время боя), число мобов, номер эффекта или бафа.</summary>
    public int Value { get; set; }

    /// <summary>Для проверок про скилл (<see cref="ComboCheck.SkillReady"/> и др.): какой скилл.</summary>
    public int SkillId { get; set; }

    /// <summary>Название скилла <see cref="SkillId"/>, запомненное при выборе.</summary>
    public string SkillName { get; set; } = "";

    /// <summary>
    /// Для <see cref="ComboCheck.TargetBuff"/> и <see cref="ComboCheck.MyBuff"/>: название бафа <see cref="Value"/>, запомненное при выборе, — для окна и лога без
    /// подключения к игре. В файл пишется, только когда есть.
    /// </summary>
    [DefaultValue("")]
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string BuffName { get; set; } = "";

    /// <summary>Проверка про скилл, а не число.</summary>
    [JsonIgnore]
    public bool AboutSkill => Check is ComboCheck.SkillReady or ComboCheck.SkillCooling or ComboCheck.LastSkill;

    /// <summary>Проверка про моба или бой с ним: без моба (скилл пета, когда бьют пета) не выполнена.</summary>
    [JsonIgnore]
    public bool AboutMob => Check is ComboCheck.MobHp or ComboCheck.Distance or ComboCheck.FightSeconds or ComboCheck.PetDistance
        or ComboCheck.MobEffect or ComboCheck.TargetBuff;

    /// <summary>Проверка про эффект моба: «есть / нет» и какой эффект.</summary>
    [JsonIgnore]
    public bool AboutEffect => Check == ComboCheck.MobEffect;

    /// <summary>Проверка про баф или дебаф цели или свой: «есть / нет» и какой.</summary>
    [JsonIgnore]
    public bool AboutBuff => Check is ComboCheck.TargetBuff or ComboCheck.MyBuff;

    /// <summary>Баф условия «баф цели» или «мой баф»: «Кровотечение»; не выбран — так и пишем.</summary>
    [JsonIgnore]
    public string BuffText => Value <= 0 ? "(баф не выбран)" : BuffName.Length > 0 ? $"«{BuffName}»" : $"баф {Value}";

    /// <summary>Эффект условия «эффект моба»: «Берсерк»; 0 — «любой эффект».</summary>
    [JsonIgnore]
    public string EffectText => Value == 0 ? "любой эффект" : $"«{World.MobEffects.Name(Value)}»";

    /// <summary>Как условие читается в окне и логе: «HP моба &lt; 30%», «HP моба = 30%», «готов «Молния»».</summary>
    [JsonIgnore]
    public string Text
    {
        get
        {
            var skill = SkillName.Length > 0 ? $"«{SkillName}»" : $"скилл {SkillId}";
            var op = Compare switch
            {
                ComboCompare.Below => "<",
                ComboCompare.Equal => "=",
                _ => ">",
            };
            return Check switch
            {
                ComboCheck.MobHp => $"HP моба {op} {Value}%",
                ComboCheck.MyHp => $"моё HP {op} {Value}%",
                ComboCheck.MyMp => $"моя MP {op} {Value}%",
                ComboCheck.Distance => $"до моба {op} {Value} м",
                ComboCheck.FightSeconds => $"бой идёт {op} {Value} с",
                ComboCheck.PetDistance => $"пет до моба {op} {Value} м",
                ComboCheck.PetAttackers => $"бьют пета {op} {Value}",
                ComboCheck.MyAttackers => $"бьют меня {op} {Value}",
                ComboCheck.PetHp => $"HP пета {op} {Value}%",
                ComboCheck.SkillReady => $"готов {skill}",
                ComboCheck.SkillCooling => $"на перезарядке {skill}",
                ComboCheck.LastSkill => $"последним был {skill}",
                ComboCheck.MobEffect => $"у моба {(Below ? "нет" : "есть")} {EffectText}",
                ComboCheck.TargetBuff => $"у цели {(Below ? "нет" : "есть")} {BuffText}",
                ComboCheck.MyBuff => $"у меня {(Below ? "нет" : "есть")} {BuffText}",
                _ => Check.ToString(),
            };
        }
    }

    public ComboCondition Clean()
    {
        Value = Math.Min(100000, Math.Max(0, Value));
        SkillName = SkillName?.Trim() ?? "";
        BuffName = BuffName?.Trim() ?? "";
        return this;
    }

    /// <summary>Подходит ли число под сравнение: «=» — по целой части (HP 30,7 % — это «= 30»).</summary>
    public bool Fits(float value) => Compare switch
    {
        ComboCompare.Below => value < Value,
        ComboCompare.Equal => Math.Floor(value) == Value,
        _ => value > Value,
    };
}

/// <summary>Как числовое условие связки сравнивает с <see cref="ComboCondition.Value"/>: меньше, больше или равно.</summary>
public enum ComboCompare
{
    Below,
    Above,
    Equal,
}

/// <summary>Что проверяет условие связки. Только то, что бот уже точно читает из игры.</summary>
public enum ComboCheck
{
    /// <summary>HP цели, %.</summary>
    MobHp,

    /// <summary>Своё HP, %.</summary>
    MyHp,

    /// <summary>Своя мана, %.</summary>
    MyMp,

    /// <summary>Расстояние до цели, м.</summary>
    Distance,

    /// <summary>Сколько секунд идёт бой с этим мобом.</summary>
    FightSeconds,

    /// <summary>Скилл <see cref="ComboCondition.SkillId"/> готов (не на перезарядке).</summary>
    SkillReady,

    /// <summary>Скилл <see cref="ComboCondition.SkillId"/> на перезарядке.</summary>
    SkillCooling,

    /// <summary>Последним в этом бою связка нажала скилл <see cref="ComboCondition.SkillId"/>.</summary>
    LastSkill,

    /// <summary>
    /// У моба есть эффект <see cref="ComboCondition.Value"/> (<see cref="World.MobEffects"/>; 0 — любой), с
    /// <see cref="ComboCondition.Below"/> — нет его.
    /// </summary>
    MobEffect,

    /// <summary>Расстояние от призванного пета до цели, м (с высотой). Пета нет или не виден — не выполнено.</summary>
    PetDistance,

    /// <summary>
    /// Сколько мобов вокруг бьют призванного пета (живые, не убегают домой, цель — пет), не только цель. Пета нет — не выполнено.
    /// </summary>
    PetAttackers,

    /// <summary>HP призванного пета, %. Пета нет — не выполнено.</summary>
    PetHp,

    /// <summary>Сколько мобов вокруг бьют перса (живые, не убегают домой, цель — перс), не только цель.</summary>
    MyAttackers,

    /// <summary>
    /// У моба в цели есть баф или дебаф <see cref="ComboCondition.Value"/> (номер из configs\buff_str.txt), с
    /// <see cref="ComboCondition.Below"/> — нет его. Бафы цели не читаются (моб не выделен, сервер без них) — не выполнено.
    /// </summary>
    TargetBuff,

    /// <summary>
    /// У перса есть баф или дебаф <see cref="ComboCondition.Value"/> (номер из configs\buff_str.txt; облик тигра — тоже баф), с
    /// <see cref="ComboCondition.Below"/> — нет его. Моб не нужен. Бафы перса не читаются (сервер без них) — не выполнено.
    /// </summary>
    MyBuff,
}
