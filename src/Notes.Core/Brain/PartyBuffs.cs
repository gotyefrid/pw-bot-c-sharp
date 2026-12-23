using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Settings;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>Баф строки у участника пати.</summary>
public enum MateBuff
{
    Has,
    Lacks,
    /// <summary>Рядом, но список значков пуст и ещё не проверен: у вернувшегося в видимость клиент показывает пустой, хотя бафы есть.</summary>
    Unsure,
    /// <summary>Клиент его не видит (далеко, другая карта) или значки на этом сервере не читаются: есть ли баф — неизвестно.</summary>
    Unseen,
    /// <summary>Виден, но дальше «Рядом, м».</summary>
    Far,
    Dead,
}

/// <param name="Distance">До него, м; null — не виден.</param>
public sealed record MateLook(string Nick, uint Wid, float? Distance, MateBuff State)
{
    public bool Near => State is MateBuff.Has or MateBuff.Lacks or MateBuff.Unsure;
}

/// <summary>Что видно по строке в снимке.</summary>
/// <param name="SelfHas">Есть ли баф у себя; null — значок строки или свои значки неизвестны.</param>
/// <param name="Mates">Участники пати, кроме себя; у строки «На себя» и без значка — пусто.</param>
public sealed record RowLook(BuffRow Row, bool Learned, bool? SelfHas, IReadOnlyList<MateLook> Mates)
{
    public IEnumerable<MateLook> Lacking => Mates.Where(m => m.State == MateBuff.Lacks);

    /// <summary>Баф нужен: у себя или у кого-то рядом его нет, либо значок ещё не узнан.</summary>
    public bool Needed => Learned && (Row.Buff == 0 || SelfHas == false || Lacking.Any());

    /// <summary>«нет на себе, нет у: Бета, Гамма»; нужды нет — пусто.</summary>
    public string NeedText => Row.Buff == 0 ? "значок не знаю — бафну раз и запомню"
        : string.Join(", ", new[] { SelfHas == false ? "нет на себе" : "", Lacking.Any() ? "нет у: " + string.Join(", ", Lacking.Select(m => m.Nick)) : "" }.Where(t => t.Length > 0));
}

/// <summary>Пауза после неудачи.</summary>
/// <param name="Refused">true — игра не приняла каст; false — каст прошёл, а значка нет.</param>
/// <param name="Long">Три неудачи подряд.</param>
public sealed record BuffPause(TimeSpan Left, bool Refused, bool Long);

/// <summary>Что знает поведение и чего нет в снимке.</summary>
public sealed record BuffSituation
{
    /// <summary>Напали или идёт бой или лут.</summary>
    public bool Fighting { get; init; }

    /// <summary>Чем занят так, что ждём; null — свободен или только идёт.</summary>
    public string? Busy { get; init; }

    /// <summary>Персонаж идёт или летит: путь можно остановить.</summary>
    public bool Walking { get; init; }

    /// <summary>Пауза по скиллу и цели (WID; 0 — сам).</summary>
    public Func<int, uint, BuffPause?> Paused { get; init; } = (_, _) => null;

    /// <summary>Сколько уже держится нужда по скиллу.</summary>
    public Func<int, TimeSpan> Wanted { get; init; } = _ => TimeSpan.MaxValue;

    /// <summary>Сколько уже отстояли в очереди баферов.</summary>
    public TimeSpan Queued { get; init; } = TimeSpan.MaxValue;

    /// <summary>Кто из пати прямо сейчас кастует этот скилл (ник); null — никто или не знаем.</summary>
    public Func<int, string?> CastBy { get; init; } = _ => null;

    /// <summary>Учебный каст был, значок не определился.</summary>
    public Func<int, bool> LearnFailed { get; init; } = _ => false;
}

public enum BuffActKind
{
    Cast,
    /// <summary>Каст на себя, чтобы узнать значок.</summary>
    Learn,
    /// <summary>Взять участника в цель — клиент пришлёт его настоящие значки.</summary>
    Check,
}

/// <param name="Wid">Кого: 0 — себя или по области.</param>
/// <param name="Expect">У кого после каста должен появиться значок (WID; 0 — у себя).</param>
/// <param name="Why">Чего не хватает — для лога.</param>
public sealed record BuffAct(BuffActKind Kind, BuffRow Row, uint Wid, string Nick, IReadOnlyList<uint> Expect, string Why)
{
    /// <summary>««Аура стали»» или ««Благословение» → Бета».</summary>
    public string Title => Nick.Length > 0 ? $"{Row.Title} → {Nick}" : Row.Title;
}

public enum BuffDot
{
    Has,
    Lacks,
    /// <summary>Значок строки неизвестен.</summary>
    Unknown,
    /// <summary>Пауза после неудачи.</summary>
    Paused,
}

/// <summary>Состояние строки — для окна.</summary>
public sealed record BuffNote(string Text, BuffDot Dot);

/// <param name="Note">Одна строка «что делаю или почему жду».</param>
/// <param name="Waiting">Баф нужен, а каста нет: <paramref name="Note"/> — причина. Неудачи и паузы — нет: их бот уже записал в лог.</param>
/// <param name="Rows">Скилл строки → её состояние.</param>
public sealed record BuffPlan(BuffAct? Act, string Note, bool Waiting, IReadOnlyDictionary<int, BuffNote> Rows);

/// <summary>
/// Бафы на себе и на пати — чистое решение по снимку (<see cref="PartyBuffBehavior"/> исполняет, окно показывает). Бот смотрит не на
/// время, а на значки: есть — не трогает, чей бы баф ни был; нет — накладывает. Себе — всегда, участнику пати — когда он рядом и видно,
/// что бафа у него нет; кого не видно, у того бафы неизвестны, а не «нет».
/// </summary>
public static class PartyBuffs
{
    /// <summary>Нужда держится столько — кастуем: после телепорта и загрузки карты список значков бывает пуст снимок-другой.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Очередь баферов: каждый ждёт столько на каждого, кто в пати перед ним, — иначе два бафера с одним бафом кастуют его в один такт
    /// каждый раз, когда он кончается. Хватает на обычный каст (до 2 с) и на то, чтобы значок увидели остальные. Считает поведение: только пока
    /// бафать можно, и заново, когда баф положил кто-то другой, — первый работает.
    /// </summary>
    public static readonly TimeSpan QueueStep = TimeSpan.FromSeconds(3);

    /// <summary>Включённые строки глазами персонажа.</summary>
    /// <param name="checkedMate">Пустому списку значков этого участника можно верить; null — верить всем.</param>
    public static IReadOnlyList<RowLook> Look(WorldState w, BuffSettings s, Func<uint, bool>? checkedMate = null)
        => s.Rows.Where(r => r.Enabled).Select(r => new RowLook(r, w.Skill(r.SkillId) is not null,
            r.Buff == 0 || w.MyBuffs is null ? null : w.MyBuffs.Contains(r.Buff),
            r.Buff == 0 || r.Where == BuffWhere.Self ? [] : Mates(w, r, Reach(w, s, r), checkedMate))).ToList();

    // На цель дальше дальности скилла не достать; у баффа по области радиус неизвестен — только «Рядом, м»
    private static float Reach(WorldState w, BuffSettings s, BuffRow row)
        => row.Where == BuffWhere.Each && w.Skill(row.SkillId)?.Range is > 0 and { } range ? Math.Min(range, s.PartyRadius) : s.PartyRadius;

    private static List<MateLook> Mates(WorldState w, BuffRow row, float reach, Func<uint, bool>? checkedMate)
        => w.Party.Members.Where(m => m.Wid != w.Host.Wid).Select(m =>
        {
            var player = w.Players.FirstOrDefault(p => p.Wid == m.Wid);
            var distance = player is null ? (float?)null : w.Host.Position.DistanceTo(player.Position);
            var state = m.MaxHp > 0 && m.Hp <= 0 ? MateBuff.Dead
                : player?.Buffs is not { } buffs ? MateBuff.Unseen
                : distance > reach ? MateBuff.Far
                : buffs.Contains(row.Buff) ? MateBuff.Has
                : buffs.Count == 0 && checkedMate?.Invoke(m.Wid) == false ? MateBuff.Unsure
                : MateBuff.Lacks;
            return new MateLook(m.Name.Length > 0 ? m.Name : player?.Name is { Length: > 0 } name ? name : "участник", m.Wid, distance, state);
        }).ToList();

    public static BuffPlan Decide(WorldState w, BuffSettings s, IReadOnlyList<RowLook> looks, BuffSituation now)
    {
        var rows = new Dictionary<int, BuffNote>();
        if (!s.Enabled)
            return new BuffPlan(null, "Выключено", false, rows);
        if (looks.Count == 0)
            return new BuffPlan(null, "Бафов в списке нет", false, rows);
        if (w.MyBuffs is null)
            return new BuffPlan(null, "Значки на этом сервере не читаются — бафы не держу", false, rows);

        var common = Common(w, s, now);
        // Важнее всего — действие, потом общая причина, потом первая строка с нуждой
        BuffAct? act = null, check = null;
        string? commonNote = null, rowNote = null;
        var waiting = false;
        foreach (var look in looks)
        {
            var (row, dot) = (look.Row, look.Row.Buff == 0 ? BuffDot.Unknown : BuffDot.Lacks);
            void Say(string text, BuffDot d) => rows[row.SkillId] = new BuffNote(text, d);
            void Wait(string text, BuffDot d, bool failed = false)
            {
                Say(text, d);
                waiting |= !failed && rowNote is null;
                rowNote ??= $"{row.Title}: {text}";
            }

            if (!look.Learned)
            {
                Say("не выучен", BuffDot.Unknown);
                rowNote ??= $"{row.Title} не выучен";
                continue;
            }
            if (row.Buff == 0 && now.LearnFailed(row.SkillId))
            {
                Wait("значок не определился — выбери в окне", BuffDot.Unknown, failed: true);
                continue;
            }

            var (target, pause) = Target(look, now);
            if (target is null)
            {
                if (pause is not null)
                    Wait(pause, BuffDot.Paused, failed: true);
                else if (look.Mates.Where(m => m.State == MateBuff.Unsure).OrderBy(m => m.Distance).FirstOrDefault() is { } unsure)
                {
                    Say($"проверяю: {unsure.Nick}", BuffDot.Has);
                    check ??= new BuffAct(BuffActKind.Check, row, unsure.Wid, unsure.Nick, [], "");
                }
                else
                    Say("есть", BuffDot.Has);
                continue;
            }

            var need = look.NeedText;
            var wanted = now.Wanted(row.SkillId);
            var skill = w.Skill(row.SkillId)!;
            if (!skill.IsReady)
                Wait($"{need} — откат {Math.Ceiling(skill.CooldownLeftMs / 1000.0):0} с", dot);
            else if (common is not null)
            {
                Say($"{need} — {char.ToLower(common[0])}{common.Substring(1)}", dot);
                commonNote ??= common;
            }
            else if (w.SkillShortage(skill) is { } lack)
                Wait(lack, dot);
            else if (wanted < Settle)
                Wait(need, dot);
            else if (target.Kind == BuffActKind.Cast && row.Where != BuffWhere.Self && now.CastBy(row.SkillId) is { } other)
                Wait($"уже бафает {other}", dot);
            else if (target.Kind == BuffActKind.Cast && Queue(w, look) - now.Queued is var left && left > TimeSpan.Zero)
                Wait($"жду {Math.Ceiling(left.TotalSeconds):0} с — вдруг бафнет другой", dot);
            else
            {
                Say(need, dot);
                act ??= target;
            }
        }

        // Проверка меняет цель: в бою и посреди дела — потом
        if (act is null && !now.Fighting && now.Busy is null)
            act = check;
        var note = act is { Kind: BuffActKind.Check } ? $"Смотрю бафы: {act.Nick}"
            : act is not null ? $"Бафну {act.Title}"
            : commonNote ?? rowNote ?? "Все бафы на месте";
        return new BuffPlan(act, note, act is null && (commonNote is not null || waiting), rows);
    }

    /// <summary>Почему сейчас нельзя ни одну строку; null — можно.</summary>
    public static string? Common(WorldState w, BuffSettings s, BuffSituation now)
        => w.Host.MpPercent < s.ManaFloor ? $"Мана {w.Host.MpPercent} % — жду {s.ManaFloor} %"
            : now.Fighting && !s.InCombat ? "Бой — бафну после"
            : now.Busy is { } busy ? $"Жду: {busy}"
            : now.Fighting && now.Walking ? "Жду: подхожу к мобу"
            : null;

    // Кому кастовать; никому — почему (пауза) или null: все с бафом. Пауза по себе держит всю строку, кроме короткой у «На каждого»:
    // себе не вышло — другим можно
    private static (BuffAct? Act, string? Pause) Target(RowLook look, BuffSituation now)
    {
        if (!look.Needed)
            return (null, null);
        var row = look.Row;
        var own = now.Paused(row.SkillId, 0);
        if (own is not null && (row.Where != BuffWhere.Each || own.Long))
            return (null, SelfPause(own));
        if (row.Buff == 0)
            return (new BuffAct(BuffActKind.Learn, row, 0, "", [0], look.NeedText), null);

        var self = look.SelfHas == false && own is null;
        var mates = look.Lacking.Where(m => now.Paused(row.SkillId, m.Wid) is null).OrderBy(m => m.Distance).ToList();
        if (row.Where == BuffWhere.Party && (self || mates.Count > 0))
            return (new BuffAct(BuffActKind.Cast, row, 0, "", [.. self ? new uint[] { 0 } : [], .. mates.Select(m => m.Wid)], look.NeedText), null);
        if (self)
            return (new BuffAct(BuffActKind.Cast, row, 0, "", [0], look.NeedText), null);
        if (mates.Count > 0)
            return (new BuffAct(BuffActKind.Cast, row, mates[0].Wid, mates[0].Nick, [mates[0].Wid], look.NeedText), null);
        if (own is not null)
            return (null, SelfPause(own));
        var mate = look.Lacking.First();
        var pause = now.Paused(row.SkillId, mate.Wid)!;
        return (null, $"{(pause.Refused ? "не прошло" : "не достаёт")}: {mate.Nick} — снова через {Left(pause.Left)}");
    }

    private static string SelfPause(BuffPause p)
        => p.Refused ? $"не прошло — снова через {Left(p.Left)}"
            : p.Long ? $"значок не появляется — проверь значок, пауза {Left(p.Left)}"
            : $"значок не появляется — снова через {Left(p.Left)}";

    private static string Left(TimeSpan t) => t.TotalSeconds <= 90 ? $"{Math.Ceiling(t.TotalSeconds):0} с" : $"{Math.Ceiling(t.TotalMinutes):0} мин";

    // Место — по порядку WID в пати: он у всех клиентов один. Рядом никого или баф только себе — не ждём
    private static TimeSpan Queue(WorldState w, RowLook look)
        => look.Mates.Any(m => m.Near) ? TimeSpan.FromTicks(QueueStep.Ticks * w.Party.Members.Count(m => m.Wid < w.Host.Wid)) : TimeSpan.Zero;

    /// <summary>Строка состояния карточки: кого из пати бот видит и у всех ли есть бафы.</summary>
    /// <param name="partyReadable">Значки участников на этом сервере читаются.</param>
    public static string Summary(WorldState w, IReadOnlyList<RowLook> looks, bool partyReadable)
    {
        if (!w.Party.InParty)
            return "Вне пати — бафаю себя";
        var party = looks.Where(l => l.Row.Where != BuffWhere.Self).ToList();
        if (party.Count == 0)
            return "Бафаю только себя";
        if (!partyReadable)
            return "Значки пати на этом сервере не читаются — бафаю только себя";
        var known = party.Where(l => l.Row.Buff != 0).ToList();
        if (known.Count == 0)
            return "Значок бафа пати ещё не знаю";
        var mates = known[0].Mates;
        var near = mates.Count(m => m.Near);
        var unseen = mates.Count(m => m.State == MateBuff.Unseen);
        if (near == 0)
            return $"В пати {w.Party.Members.Count}, рядом 0{(unseen > 0 ? $", не вижу {unseen}" : "")} — бафаю себя";
        var lacking = known.SelectMany(l => l.Lacking).Select(m => m.Wid).Distinct().Count();
        var unsure = known.SelectMany(l => l.Mates).Any(m => m.State == MateBuff.Unsure);
        return $"Рядом {near}{(unseen > 0 ? $", не вижу {unseen}" : "")}, "
               + (lacking == 1 ? "у одного нет" : lacking > 1 ? $"у {lacking} нет" : unsure ? "бафы проверяю" : "у всех есть");
    }

    /// <summary>«Я — есть · Бета — нет · Гамма — не вижу (далеко или другая карта)» — у кого баф строки есть.</summary>
    public static string Who(RowLook look)
    {
        static string Text(MateBuff state) => state switch
        {
            MateBuff.Has => "есть",
            MateBuff.Lacks => "нет",
            MateBuff.Unsure => "ещё не проверил",
            MateBuff.Far => "далеко",
            MateBuff.Dead => "погиб",
            _ => "не вижу (далеко или другая карта)",
        };
        return string.Join(" · ", new[] { $"Я — {(look.SelfHas switch { true => "есть", false => "нет", _ => "не знаю" })}" }
            .Concat(look.Mates.Select(m => $"{m.Nick} — {Text(m.State)}")));
    }

    /// <summary>Состояние строки, когда бот не запущен: только то, что видно.</summary>
    public static BuffNote Idle(RowLook look)
        => !look.Learned ? new("не выучен", BuffDot.Unknown)
            : look.Row.Buff == 0 ? new("значок не знаю", BuffDot.Unknown)
            : look.SelfHas is null ? new("неизвестно", BuffDot.Unknown)
            : look.Needed ? new(look.NeedText, BuffDot.Lacks)
            : new("есть", BuffDot.Has);
}
