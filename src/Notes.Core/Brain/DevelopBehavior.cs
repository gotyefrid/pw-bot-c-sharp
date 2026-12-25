using System;
using System.Collections.Generic;
using System.Linq;
using Notes.Core.Actions;
using Notes.Core.Brain.Develop;
using Notes.Core.Brain.Team;
using Notes.Core.Logging;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Brain;

/// <summary>
/// Развитие персонажа: свободные очки характеристик, если включено <see cref="Settings.DevelopSettings.AutoStats"/>, — до требований
/// вещей класса своего уровня (<see cref="StatFloor"/>, справочник — <see cref="GearCatalog.All"/>; вещь своего уровня должна
/// надеваться), остальное — в выносливость (<see cref="StatBuild.Plan"/>), или по целям игрока
/// (<see cref="Settings.DevelopSettings.OwnPlan"/>, <see cref="StatPlan"/>), одним действием <see cref="AddStatsAction"/>. Галочка
/// выключена или требований вещей нет — ничего (вложенное не вынуть). Вне боя, не посреди другого дела и разговора с NPC. Не вышло — снова через <see cref="FailPause"/>.
/// Игра показывает характеристики с вещами: считаем от своих (<see cref="StatBuild.Own"/>) и вкладываем, только если свои и свободные
/// сходятся с уровнем (<see cref="StatBuild.Total"/>) — иначе бонус не тот (комплект, баф, свойство без текста) или уровень и очки
/// пришли разными пакетами и снимок между ними. И только когда уровень, очки, характеристики и надетое не менялись <see cref="Steady"/>:
/// сменённая вещь видна сразу, а характеристики с её бонусом приходят следом. Почему сейчас не вкладывает — <see cref="Note"/> (для окна).
/// <para>
/// Скиллы, при <see cref="Settings.DevelopSettings.AutoSkills"/>, — когда наступила учёба (<see cref="LearnSchedule"/>: уровень кратен N),
/// до конца: всё, на что хватает; не хватает ни на что — копим, учёба не закрывается. Где сервер учит без учителя
/// (<see cref="Capability.LearnAnywhere"/>) — на месте, иначе — один поход к учителям (<see cref="LearnErrand"/>). Учим все скиллы класса
/// (<see cref="BrainContext.SkillsOfClass"/>), кроме ограничений <see cref="Settings.DevelopSettings.SkillLimits"/>; какой учить —
/// <see cref="NextSkill"/> (требования — из клиента, <see cref="BrainContext.SkillNeed"/>); строка для окна — <see cref="SkillNote"/>;
/// открыть окно «Умения» (на 1.4.6 без
/// него «Служба недоступна»), выучить, закрыть (открытое окно мешает разговорам с NPC). Сервер отказал — этот скилл до нового уровня
/// перса не пробуем. Банки важнее: пока банок меньше «держать» (<see cref="PotionStockBehavior.Needs"/>), скиллы не учим — цену банки
/// бот не читает (5г), так деньги сначала уходят на банки. Выше наибольшего уровня скилла не учим. Окно не закрылось за
/// <see cref="CloseTries"/> попытки — скиллы не учим до нового уровня (иначе вечное «учу скилл» и задания стоят). «Стоп» посреди
/// учёбы — окно закрывается.
/// </para>
/// </summary>
/// <param name="home">Куда вернуться от учителя («Бить мобов»): тогда на другую карту не ходим. null — ведёт сам режим.</param>
/// <param name="stay">Почему сейчас к учителю не ходить (группа в «Бить мобов»); null — можно.</param>
/// <param name="team">Табло заданий: в группе (<paramref name="groups"/>) к учителю идут все вместе, когда и куда — говорит оно
/// (<see cref="TeamBoard.Trip"/>); null — каждый сам.</param>
public sealed class DevelopBehavior(Func<BrainContext, Spot?>? home = null, Func<BrainContext, string?>? stay = null,
    TeamBoard? team = null, Group.GroupBoard? groups = null)
    : IBehavior, IMultiStepBehavior, IWatchingBehavior, IDeadWatchingBehavior
{
    /// <summary>Что учить: уровень <see cref="Level"/> скилла <see cref="Goal"/>; <see cref="Saving"/> — не хватает духа или денег (копим).</summary>
    public sealed record SkillStep(TeachSkill Goal, int Level, SkillNeed? Need, string? Saving);

    private enum Stage { Open, Learn, Close }

    private static readonly TimeSpan SkillsEvery = TimeSpan.FromSeconds(10);
    // Окно «Умения» показывается сразу, а ответ сервера на разговор с «учителем умений» — следом
    private static readonly TimeSpan OpenPause = TimeSpan.FromMilliseconds(300);
    private const int CloseTries = 3;
    private static readonly TimeSpan FailPause = TimeSpan.FromMinutes(1);
    // Сколько снимок должен держаться: вещь сменили — надетое в снимке сразу новое, а характеристики сервер присылает следом
    private static readonly TimeSpan Steady = TimeSpan.FromSeconds(3);

    private GameAction? _sent;
    private SkillStep? _learn;
    private Stage _stage;
    private DateTime _learnAt, _skillsAt;
    private string? _saving;
    private int _closeTries;
    // Окно «Умения» не закрылось: уровень перса тогда — до нового скиллы не учим
    private int? _offLevel;
    // Для «Стоп»: Reset без хода — закрыть окно через последний ход
    private BrainContext? _c;
    // Сервер не дал выучить: скилл → уровень перса тогда
    private readonly Dictionary<int, int> _refused = [];
    private readonly LearnSchedule _schedule = new();
    private readonly LearnErrand _errand = new(home);
    // Чем кончилась прошлая учёба — в строку окна до следующей; учили ли что-то в этой
    private string? _last;
    private bool _lastProblem, _learnedAny;
    private bool _dead;
    // Поход группы (LearnTrip.Since), в котором учимся
    private DateTime? _joined;
    // Нужда в учёбе по свежему снимку, пока ждём группу в городе, — не чаще
    private static readonly TimeSpan TripEvery = TimeSpan.FromSeconds(1);
    private DateTime _needAt;
    private DateTime _retryAt;
    private string? _seen;
    private DateTime _seenAt;

    public string Name => "развитие";

    /// <summary>Что с очками сейчас — для окна: вкладываю или почему нет. null — мозг ещё не ходил.</summary>
    public DevelopNote? Note { get; private set; }
    /// <summary>Что со скиллами — для окна: учу, коплю или почему нет. null — мозг ещё не ходил.</summary>
    public DevelopNote? SkillNote { get; private set; }
    // Ход дошёл до нас в этом шаге мозга; нет — причину решает Observe (ход занял кто-то выше)
    private bool _ticked;
    public string? Status { get; private set; }
    public string? InMiddle => _learn is not null || _errand.Talking ? "учу скилл" : null;

    public bool Tick(BrainContext c)
    {
        _c = c;
        _ticked = true;
        Status = null;
        var w = c.World;
        var develop = c.Settings.Develop;
        // Новая ступень: пустые походы и запас на дорогу — с нуля, хоть прошлая учёба и не закончена
        if (_schedule.Look(w.Host.Level, develop.LearnEvery, $"{develop.KeepMoney}|{string.Join(",", develop.SkillLimits.Select(l => $"{l.Skill}:{l.MaxLevel}"))}"))
            _errand.Forget();
        if (_sent is not null)
        {
            if (!c.Mine.Any(a => ReferenceEquals(a, _sent)))
                _sent = null;
            else
            {
                Status = _learn is { } learning ? $"учу «{learning.Goal.Name}» до {learning.Level}" : "вкладываю очки";
                if (_learn is not null)
                    Note = Wait("учу скилл — очки после");
                return true;
            }
        }
        if (_learn is { } step)
        {
            Note = Wait("учу скилл — очки после");
            return Learning(c, step);
        }
        // Уровень, очки, характеристики и надетое: сменилось что-то — ждём Steady (в любом состоянии, чтобы смена во время боя тоже считалась)
        var seen = $"{w.Host.Level}|{w.Host.StatPoints}|{w.Host.Stats}|"
            + string.Join(";", w.Equipment.Select(i => $"{i.Slot}:{i.Tid}:{i.Addons.Count}:{GearCompare.Broken(i)}"));
        if (seen != _seen)
            (_seen, _seenAt) = (seen, c.Now);
        if (!_errand.Active && Points(c) || Skills(c))
            return true;
        Status ??= _saving;
        return false;
    }

    private bool Points(BrainContext c)
    {
        var w = c.World;
        if (!c.Settings.Develop.AutoStats)
            return Not(new DevelopNote("Очки не трогаю — распределяете сами", DevelopNoteKind.Idle));
        if (w.Host.StatPoints is not { } free || free <= 0)
            return Not(NoPoints);
        if (w.Host.Stats is not { } stats)
            return Not(Wait("характеристики персонажа ещё не прочитаны"));
        if (c.Aggressor is not null || c.Fight.Busy)
            return Not(Wait("бой — вложу, когда закончится"));
        if (w.NpcDialogOpen == true)
            return Not(Wait("открыт разговор с NPC"));
        if (c.InMiddle is { } busy)
            return Not(Wait($"бот занят: {busy}"));
        if (c.Now < _retryAt)
            return Not(Wait($"игра не приняла очки — повторю через {Math.Max(1, (_retryAt - c.Now).TotalSeconds):0} с"));
        if (c.Now - _seenAt < Steady)
            return Not(Wait($"жду, пока характеристики устоятся ({Steady.TotalSeconds:0} с после смены вещей, уровня или очков)"));

        var ownPlan = c.Settings.Develop.OwnPlan;
        if (w.Host.Class is null && !ownPlan)
            return Refuse(c, "develop-class", "класс персонажа неизвестен");
        var own = StatBuild.Own(stats, w.Equipment, c.Catalog?.Invoke()?.Addons);
        if (own is null || own.Vitality + own.Energy + own.Strength + own.Agility + free != StatBuild.Total(w.Host.Level))
        {
            return Refuse(c, "develop-sum", own is null
                ? "свойства надетых вещей не прочитать"
                : $"характеристики без вещей ({own.Strength}/{own.Agility}/{own.Vitality}/{own.Energy}) и {free} свободных"
                  + $" не сходятся с уровнем {w.Host.Level} (должно быть {StatBuild.Total(w.Host.Level)})");
        }
        if (ownPlan)
            return Planned(c, new StatNow(w.Host.Level, own, free, w.Host.Name));
        var floor = StatFloor.For(c.Catalog?.Invoke()?.All?.Invoke(), w.Host.Class!.Value, c.RewardGear);
        if (floor.Stats(w.Host.Level) is not { } need)
            return Refuse(c, "develop-gear", StatSheet.GearUnknown);
        var add = StatBuild.Plan(own, free, need);
        return Invest(c, add, GearNote(floor, w.Host.Level, add));
    }

    // «Своя раскачка»: до прямой к целям игрока, остальное ждёт следующих уровней
    private bool Planned(BrainContext c, StatNow now)
    {
        var develop = c.Settings.Develop;
        var start = StatPlan.StartOf(develop, develop.StatGoals, now);
        var plan = new StatPlan(develop.StatGoals, start, now);
        if (plan.Problem is { } problem)
            return Refuse(c, "develop-plan", problem);
        if (start is null)
            return Not(Wait("запоминаю, с чего начать свою раскачку"));
        var done = plan.Done;
        if (done && !_planDone)
            c.Log.Info(PlanDone);
        _planDone = done;
        if (done)
            return Not(new DevelopNote(PlanDone, DevelopNoteKind.Idle));
        var add = plan.Add;
        return StatBuild.Text(add).Length == 0 ? Not(new DevelopNote($"Своя раскачка. {plan.Next}", DevelopNoteKind.Waiting))
            : Invest(c, add, " — своя раскачка");
    }

    private const string PlanDone = "Своя раскачка: все цели пройдены — очки больше не вкладываю";
    // Про пройденные цели в лог уже сказали
    private bool _planDone;

    private bool Invest(BrainContext c, HostStats add, string why)
    {
        var action = new AddStatsAction(add.Vitality, add.Energy, add.Strength, add.Agility);
        if (c.Send(action) != SubmitStatus.Sent)
            return Not(Wait("игра занята — пробую снова"));
        _sent = action;
        Note = new DevelopNote($"Вкладываю: {StatBuild.Text(add)}{why}", DevelopNoteKind.Doing);
        c.Log.Info($"Вкладываю очки: {StatBuild.Text(add)}{why}");
        Status = $"вкладываю очки: {StatBuild.Text(add)}";
        return true;
    }

    /// <summary>
    /// « — под вещи: ловкость до 62 («Лук» 20-го ур.), остальное — в выносливость»: требования вещей, в которые идут очки
    /// <paramref name="add"/>; нет — пусто.
    /// </summary>
    public static string GearNote(StatFloor floor, int level, HostStats add)
    {
        var needs = floor.At(level).Where(n => StatBuild.Of(add, n.Stat) > 0).ToList();
        if (needs.Count == 0)
            return "";
        var rest = StatBuild.Of(add, StatBuild.Rest) > 0 && needs.All(n => n.Stat != StatBuild.Rest) ? ", остальное — в выносливость" : "";
        return $" — под вещи: {StatFloor.Text(needs, level)}{rest}";
    }

    private static readonly DevelopNote NoPoints = new("Свободных очков нет", DevelopNoteKind.Idle);

    private static DevelopNote Wait(string why) => new($"Не вкладываю: {why}", DevelopNoteKind.Waiting);

    private bool Not(DevelopNote note)
    {
        Note = note;
        return false;
    }

    // Мешает то, что само не пройдёт: в лог раз в час и в окно
    private bool Refuse(BrainContext c, string key, string why)
    {
        c.Say(key, $"Очки не вкладываю: {why}", LogLevel.Warning, 3600);
        return Not(new DevelopNote($"Не вкладываю: {why}", DevelopNoteKind.Problem));
    }

    public void ObserveDead(BrainContext c)
    {
        if (!_dead)
            _errand.Died();
        _dead = true;
    }

    // Ход занял кто-то выше (бой, ремонт, задание…) — до Points не дошло: причина отсюда
    public void Observe(BrainContext c, IBehavior? acted)
    {
        _dead = false;
        if (_ticked)
        {
            _ticked = false;
            return;
        }
        var w = c.World;
        Note = !c.Settings.Develop.AutoStats ? new DevelopNote("Очки не трогаю — распределяете сами", DevelopNoteKind.Idle)
            : w.Host.StatPoints is not > 0 ? NoPoints
            : c.Aggressor is not null || c.Fight.Busy ? Wait("бой — вложу, когда закончится")
            : w.NpcDialogOpen == true ? Wait("открыт разговор с NPC")
            : Wait($"бот занят: {acted?.Status ?? acted?.Name ?? "другим делом"}");
    }

    private static DevelopNote SkillWait(string text) => new($"Скиллы: {text}", DevelopNoteKind.Waiting);

    private bool Skills(BrainContext c)
    {
        var w = c.World;
        var settings = c.Settings.Develop;
        // Группе говорим заново каждый раз; «ещё не считали» — прошлое
        var need = c.Learn;
        c.Learn = null;
        if (!settings.AutoSkills)
        {
            if (_errand.Active)
                _errand.Cancel(c);
            (_saving, SkillNote) = (null, new DevelopNote("Скиллы не учу — учите сами", DevelopNoteKind.Idle));
            return false;
        }
        var here = c.Runner.Capabilities.Has(Capability.LearnAnywhere);
        if (!here && c.Runner.Capabilities.WhyNot(Capability.LearnAtTeacher) is { } no)
        {
            (_saving, SkillNote) = (null, new DevelopNote($"Скиллы не учу: {no}", DevelopNoteKind.Problem));
            return false;
        }
        // Взяли в группу посреди похода: к учителю не идём, учёба остаётся наступившей
        if (_errand.Going && stay?.Invoke(c) is { } leave)
        {
            _errand.Interrupt(c);
            Stay(c, leave);
            // Закрытие окна сменит строку: вернуть причину сразу после него
            _skillsAt = DateTime.MinValue;
        }
        var group = here || team is null ? "" : groups?.GroupOf(w.Host.Name) ?? "";
        var trip = group.Length > 0 ? team!.Trip(group, c.Now) : null;
        // Группа учёбу закончила — и этот поход кончен; в группу взяли по дороге — дальше только с ней
        if (_errand.Going && group.Length > 0 && (trip is null || _joined != trip.Since))
        {
            if (_joined is { } was && team!.TripEnded(group, was, w.Host.Name) is { Ended: true } end)
                _errand.Conclude(c, end.Why, end.Empty);
            else
                _errand.Interrupt(c);
            if (_errand.Result is { } how)
                Finished(how, _errand.Problem);
            _skillsAt = DateTime.MinValue;
        }
        if (group.Length == 0)
            _joined = null;
        _errand.City = group.Length == 0 ? null : (map, at) => trip?.City?.Near(map, at) == true;
        if (!_errand.Active)
        {
            if (!_schedule.Due)
            {
                (_saving, _skillsAt) = (null, DateTime.MinValue);
                SkillNote = new DevelopNote($"Скиллы: {(_last is null ? "" : _last + "; ")}следующая учёба на {_schedule.NextLevel}-м уровне",
                    _lastProblem ? DevelopNoteKind.Problem : DevelopNoteKind.Idle);
                return false;
            }
            // Группа уже идёт в мой город — не ждём: пока не начали мы, поход стоит
            var called = trip?.City is { } to && trip.Learners.Contains(w.Host.Name) && need?.Places.Any(p => to.Near(p.Map, p.At)) == true;
            // Копка важнее только стоянки: поход её оборвал бы
            if (c.Now < _skillsAt && !called || c.Aggressor is not null || c.Fight.Busy || w.NpcDialogOpen == true || c.InMiddle is not null
                || !here && (w.Host.Gather is { Active: true } || c.Runner.Pending.Any(a => a is GatherAction)))
            {
                c.Learn = need;
                return false;
            }
            _skillsAt = c.Now + (trip is null ? SkillsEvery : TripEvery);
        }
        if (w.Host.Class is not { } cls)
        {
            SkillNote = new DevelopNote("Скиллы: класс персонажа ещё неизвестен", DevelopNoteKind.Waiting);
            return false;
        }
        var skills = c.SkillsOfClass?.Invoke(cls) ?? [];
        if (skills.Count == 0)
        {
            SkillNote = new DevelopNote("Скиллы не учу: список скиллов класса не прочитан (описания ещё грузятся или на этом сервере не найдены)",
                DevelopNoteKind.Problem);
            return false;
        }
        if (_offLevel == w.Host.Level)
        {
            SkillNote = new DevelopNote("Скиллы не учу до нового уровня: окно «Умения» не закрылось", DevelopNoteKind.Problem);
            return false;
        }
        var keepMoney = settings.KeepMoney ?? AutoKeepMoney(w.Host.Level);
        bool Refused(int skill) => _refused.TryGetValue(skill, out var level) && level == w.Host.Level;
        IReadOnlyList<SkillTeacher> teachers = [], everyone = [];
        var ofClass = skills;
        if (!here)
        {
            teachers = c.Teachers?.Invoke(w) ?? [];
            if (teachers.Count == 0)
            {
                SkillNote = new DevelopNote("Скиллы не учу: учителя ещё не прочитаны (нужен любой NPC рядом)", DevelopNoteKind.Waiting);
                return false;
            }
            // Учителя другой ветви стоят на своей карте, пускают ли туда чужих — не проверено: не ходим
            everyone = teachers;
            if (w.Host.Status is { } status)
                teachers = teachers.Where(t => t.Branch == 0 || t.Branch == status / 10).ToList();
            // Чему не учит никто (пустышки в описаниях, скиллы только по событиям) — не в счёт
            skills = skills.Where(s => teachers.Any(t => t.Skills.Contains(s.Id))).ToList();
        }
        // Свои не учат, а чужая ветвь научила бы
        bool OnlyForeign() => NextSkill(ofClass.Where(s => everyone.Any(t => t.Skills.Contains(s.Id))).ToList(), settings.SkillLimits, w, c.SkillNeed, Refused, 0, !here) is not null;
        SkillStep? Next(IReadOnlyList<Settings.SkillLimit> limits, IReadOnlyCollection<int>? taught = null, int road = 0)
            => NextSkill(taught is null ? skills : skills.Where(s => taught.Contains(s.Id)).ToList(), limits, w, c.SkillNeed, Refused, keepMoney + road, !here);
        IReadOnlyCollection<int> CanLearn()
            => Ready(skills, settings.SkillLimits, w, c.SkillNeed, Refused, true).Where(r => Lack(w, r.Need, keepMoney).Count == 0).Select(r => r.Skill.Id).ToList();
        if (_errand.Active)
            return AtTeacher();
        var step = Next(settings.SkillLimits, road: _errand.RoadMoney);
        _saving = null;
        if (step is null)
        {
            // Без ограничений было бы что учить (или на что копить) — держат они
            return Finished(settings.SkillLimits.Count > 0 && Next([]) is not null
                ? "держат «Ограничения» — поднимите уровень у нужного скилла"
                : _refused.Values.Contains(w.Host.Level) ? "сервер дал не всё, причина в логе"
                : OnlyForeign() ? "остальному учат только учителя другой ветви развития" : "всё доступное выучено");
        }
        // Учили и на остальное не хватает — остальное на следующей учёбе
        if (step.Saving is not null && _learnedAny)
            return Finished($"на остальное не хватает ({step.Saving})");
        // Лавки в сумке нет — за недостающими банками ходят, только когда их почти не осталось: ждать полного запаса — не учиться никогда
        var potions = PotionStockBehavior.Needs(w, c.Settings.Potions);
        if (c.Runner.Capabilities.Has(Capability.RemoteBuy) ? potions.Count > 0 : potions.Any(n => n.Urgent))
        {
            _saving = "скиллы — после банок: их меньше, чем «держать»";
            SkillNote = SkillWait("после банок — их меньше, чем «держать»");
            return false;
        }
        if (step.Saving is { } saving)
        {
            if (_errand.RoadMoney > 0)
                saving += " — в прошлый раз деньги ушли по дороге, беру с запасом";
            _saving = saving;
            SkillNote = SkillWait(saving);
            c.Say($"develop-saving-{step.Goal.Id}-{step.Level}", $"Скиллы: {saving}", LogLevel.Info, 3600);
            return false;
        }
        if (!here)
        {
            if (WhyStay(c, everyone, group.Length > 0) is { } why)
                return Stay(c, why);
            return group.Length == 0 ? AtTeacher() : WithGroup();
        }
        SkillNote = new DevelopNote($"Скиллы: учу «{step.Goal.Name}» ур. {step.Level}", DevelopNoteKind.Doing);
        c.Log.Info($"Учу «{step.Goal.Name}» до {step.Level}");
        (_learn, _stage, _closeTries) = (step, Stage.Open, 0);
        return Learning(c, step);

        // Пора и есть на что: сказать группе; пойдёт она — учиться в её городе
        bool WithGroup()
        {
            if (team!.LearnSpent(group, w.Host.Name, _schedule.Stage))
                return Finished($"ходил с группой к учителям без толку, до следующей ступени не иду{(team.LearnFailed(group, c.Now) is { } spent ? $": {spent.Why}" : "")}", problem: true);
            var places = _errand.Places(c, teachers, CanLearn());
            // Дороги нет ни к кому: почему — скажет сам поход
            if (places.Count == 0)
                return AtTeacher();
            c.Learn = new LearnNeed(_schedule.Stage, places);
            // Начинаем, когда о нас знает табло: до первого хода заданий наших фактов там нет, и поход кончился бы без нас
            if (trip?.City is { } city && trip.Learners.Contains(w.Host.Name) && places.Any(p => city.Near(p.Map, p.At)))
            {
                _joined = trip.Since;
                return AtTeacher();
            }
            return Stay(c, trip is not null ? "группа идёт учиться"
                : team.LearnFailed(group, c.Now) is { } failed ? $"учёба группы сорвалась ({failed.Why}) — снова не раньше {failed.Until.ToLocalTime():HH:mm}"
                : "жду группу — пойдём учиться все вместе, когда закончим начатое");
        }

        bool AtTeacher()
        {
            var busy = _errand.Tick(c, teachers, taught => Next(settings.SkillLimits, taught), CanLearn, skill => _refused[skill] = w.Host.Level);
            if (group.Length > 0 && _errand is { Going: true, Learned: > 0 })
                team!.LearnedSkill(group, w.Host.Name);
            Status = _errand.Status;
            if (Status is { } doing)
                SkillNote = new DevelopNote(char.ToUpper(doing[0]) + doing.Substring(1), DevelopNoteKind.Doing);
            if (_errand.Result is { } result)
                Finished(result, _errand.Problem);
            else if (group.Length > 0 && _errand.Going)
            {
                // Здесь учить больше некому — остались другие города; иначе — что было
                if (_errand.Waiting && c.Now >= _needAt)
                    (need, _needAt) = (new LearnNeed(_schedule.Stage, _errand.Places(c, teachers, CanLearn())), c.Now + TripEvery);
                c.Learn = need;
                if (_errand.Waiting)
                    Stay(c, "здесь больше учить некому — жду, куда пойдёт группа");
            }
            return busy;
        }
    }

    // Учёба закрыта: дальше — на следующей ступени
    private bool Finished(string how, bool problem = false)
    {
        _schedule.Done();
        _errand.Forget();
        (_last, _lastProblem, _learnedAny, _saving) = (how, problem, false, null);
        return false;
    }

    // Почему к учителю пока не идём (teachers — все, и чужой ветви: на их карте не подземелье, выход знаем): учёба не закрывается, причина пройдёт — пойдём
    // В группе задание на время ждёт табло: оно раньше учёбы у всех
    private string? WhyStay(BrainContext c, IReadOnlyList<SkillTeacher> teachers, bool grouped)
    {
        var w = c.World;
        if (stay?.Invoke(c) is { } no)
            return no;
        if (c.Now < _errand.RetryAt)
            return $"учитель не отвечает, снова через {Math.Ceiling((_errand.RetryAt - c.Now).TotalMinutes):0} мин";
        var map = LearnErrand.Here(w);
        if (map != GameFiles.GameMaps.WorldId && !teachers.Any(t => t.Places.Any(p => p.Map == map)))
            return "пойду к учителю, когда выйду из подземелья";
        return !grouped && w.Quests?.FirstOrDefault(q => q.SecondsLeft(c.Now) > 0) is { } timed
            ? $"пойду к учителю после задания на время «{timed.Name}»" : null;
    }

    private bool Stay(BrainContext c, string why)
    {
        SkillNote = SkillWait(why);
        c.Say("develop-stay", $"Скиллы: {why}", LogLevel.Info, 3600);
        return false;
    }

    /// <summary>
    /// Какой скилл класса учить, по одному уровню: следующий уровень каждого скилла, кроме ограничений (<paramref name="limits"/>:
    /// не выше уровня, 0 — не учить), отказов сервера (<paramref name="refused"/>), выше наибольшего уровня, младше уровня перса и без
    /// книги в сумке, не по статусу перса, без предыдущих скиллов. Требований не знаем — не учим (вслепую по всему классу — одни отказы); невыученный, у которого 1-й уровень без
    /// требования уровня перса, — не у учителя (врождённый, за задание): не учим. Из оставшихся — самый ранний по уровню перса, потом
    /// по духу и деньгам; на него не хватает — следующий, на который хватает; ни на что не хватает — копим на самый дешёвый. null —
    /// учить нечего. Деньги: после покупки должно остаться не меньше <paramref name="keepMoney"/> (на ремонт и банки: ремонт без денег
    /// останавливает бота). У учителя (<paramref name="taught"/>: скиллы — только из его списка) первый уровень без требования — обычный скилл.
    /// </summary>
    public static SkillStep? NextSkill(IReadOnlyList<TeachSkill> skills, IReadOnlyList<Settings.SkillLimit> limits, WorldState w,
        Func<int, int, SkillNeed?>? need, Func<int, bool> refused, int keepMoney = 0, bool taught = false)
    {
        var order = Ready(skills, limits, w, need, refused, taught);
        if (order.FirstOrDefault(r => Lack(w, r.Need, keepMoney).Count == 0) is { Skill: not null } go)
            return new SkillStep(go.Skill, go.Level, go.Need, null);
        if (order.OrderBy(r => r.Need.Spirit ?? 0).ThenBy(r => r.Need.Money ?? 0).FirstOrDefault() is { Skill: not null } cheapest)
            return new SkillStep(cheapest.Skill, cheapest.Level, cheapest.Need,
                $"коплю на «{cheapest.Skill.Name}» ур. {cheapest.Level}: {string.Join(", ", Lack(w, cheapest.Need, keepMoney))}");
        return null;
    }

    // Что сервер дал бы выучить, хватило бы духа и денег, — по порядку NextSkill
    private static List<(TeachSkill Skill, int Level, SkillNeed Need)> Ready(IReadOnlyList<TeachSkill> skills, IReadOnlyList<Settings.SkillLimit> limits,
        WorldState w, Func<int, int, SkillNeed?>? need, Func<int, bool> refused, bool taught)
    {
        var ready = new List<(TeachSkill Skill, int Level, SkillNeed Need)>();
        foreach (var skill in skills)
        {
            var learned = w.LearnedSkill(skill.Id)?.Level ?? 0;
            var level = learned + 1;
            if (!Settings.SkillLimit.Allows(limits, skill.Id, level) || refused(skill.Id))
                continue;
            if (need?.Invoke(skill.Id, level) is not { } n || n.MaxLevel is { } max && level > max)
                continue;
            if (learned == 0 && (n.Level is null || n.Level <= 0 && !taught) || n.Level > w.Host.Level || n.Book is > 0 and var book && w.Inventory.All(i => i.Tid != (uint)book))
                continue;
            if (n.Status is { } status && w.Host.Status is { } has && !SkillNeed.StatusFits(status, has) || !n.PreviousKnown(w))
                continue;
            ready.Add((skill, level, n));
        }
        return ready.OrderBy(r => r.Need.Level ?? 0).ThenBy(r => r.Need.Spirit ?? 0).ThenBy(r => r.Need.Money ?? 0).ThenBy(r => r.Skill.Id).ToList();
    }

    /// <summary>
    /// «Добавить все» в «Ограничениях»: строки для скиллов класса, которых в <paramref name="limits"/> ещё нет, по названию — предел равен
    /// нынешнему уровню (не выучен — 0), поэтому учить нечего, пока предел не поднят.
    /// </summary>
    public static List<Settings.SkillLimit> MissingLimits(IReadOnlyList<TeachSkill> skills, IReadOnlyList<Settings.SkillLimit> limits, WorldState w)
    {
        var have = new HashSet<int>(limits.Select(l => l.Skill));
        return skills.Where(s => have.Add(s.Id)).OrderBy(s => s.Name, StringComparer.CurrentCulture)
            .Select(s => new Settings.SkillLimit { Skill = s.Id, Name = s.Name, MaxLevel = w.LearnedSkill(s.Id)?.Level ?? 0 }).ToList();
    }

    private static List<string> Lack(WorldState w, SkillNeed n, int keepMoney)
    {
        var lack = new List<string>();
        if (n.Spirit is > 0 and var spirit && w.Host.Spirit is { } has && has < spirit)
            lack.Add($"дух {has} из {spirit}");
        if (n.Money is > 0 and var money && w.Host.Money is { } purse && purse - money < keepMoney)
            lack.Add(keepMoney > 0 ? $"деньги {purse} из {money + keepMoney} (запас {keepMoney})" : $"деньги {purse} из {money}");
        return lack;
    }

    /// <summary>
    /// Запас денег на ремонт и банки, если не задан в настройках: 20·L². Цену ремонта (repairfee вещи) и банок (только в открытой лавке)
    /// бот не читает, а и то и другое растёт с уровнем вещей примерно как квадрат уровня: 10-й — 2 000, 30-й — 18 000, 60-й — 72 000.
    /// </summary>
    public static int AutoKeepMoney(int level) => 20 * Math.Max(1, level) * Math.Max(1, level);

    // Окно «Умения» открыть (нет на сервере или уже открыто — сразу учить), выучить, закрыть; напали до учёбы — сразу закрыть
    private bool Learning(BrainContext c, SkillStep step)
    {
        var w = c.World;
        Status = $"учу «{step.Goal.Name}» до {step.Level}";
        if (_stage != Stage.Close && c.Aggressor is not null)
        {
            c.Log.Info($"Напали — «{step.Goal.Name}» выучу позже");
            _stage = Stage.Close;
        }
        switch (_stage)
        {
            case Stage.Open when w.SkillDialogOpen == false:
                return Send(c, new OpenSkillDialogAction());
            case Stage.Open:
                (_stage, _learnAt) = (Stage.Learn, c.Now);
                return Learning(c, step);
            case Stage.Learn:
                return c.Now < _learnAt || Send(c, new LearnSkillAction(step.Goal.Id));
            default:
                if (w.SkillDialogOpen == true && _closeTries >= CloseTries)
                {
                    c.Log.Warning($"Окно «Умения» не закрылось за {CloseTries} попытки — скиллы не учу до нового уровня персонажа");
                    (_offLevel, _learn, Status) = (w.Host.Level, null, null);
                    return false;
                }
                if (w.SkillDialogOpen == true)
                {
                    if (!Send(c, new CloseSkillDialogAction()))
                        return false;
                    _closeTries++;
                    return true;
                }
                _learn = null;
                Status = null;
                return false;
        }
    }

    // Не ушло (место действия занято) — ход не держим, попробуем на следующем
    private bool Send(BrainContext c, GameAction action)
    {
        if (c.Send(action) != SubmitStatus.Sent)
            return false;
        _sent = action;
        return true;
    }

    public void OnOutcome(BrainContext c, ActionOutcome outcome)
    {
        _errand.OnOutcome(c, outcome);
        if (!ReferenceEquals(outcome.Action, _sent))
            return;
        _sent = null;
        var ok = outcome.Status == ActionStatus.Confirmed;
        switch (outcome.Action)
        {
            case AddStatsAction when !ok:
                c.Say("develop-failed", $"Очки вложить не вышло: {outcome.Details}", LogLevel.Warning, 600);
                _retryAt = c.Now + FailPause;
                break;
            case OpenSkillDialogAction when _learn is { } step:
                if (ok)
                    (_stage, _learnAt) = (Stage.Learn, c.Now + OpenPause);
                else
                {
                    c.Say("develop-skill-window", $"Окно «Умения» не открылось ({outcome.Details}) — «{step.Goal.Name}» позже", LogLevel.Warning, 600);
                    (_learn, _skillsAt) = (null, c.Now + FailPause);
                }
                break;
            case LearnSkillAction when _learn is { } step:
                _learnedAny |= ok;
                if (ok)
                    c.Log.Info($"Выучил «{step.Goal.Name}» до {step.Level}{Spent(step.Need)}");
                else
                {
                    _refused[step.Goal.Id] = c.World.Host.Level;
                    c.Log.Warning($"Сервер не дал выучить «{step.Goal.Name}» до {step.Level} ({outcome.Details}) — до нового уровня не пробую");
                }
                _stage = Stage.Close;
                // Следующий скилл — сразу, а не через SkillsEvery
                _skillsAt = c.Now;
                break;
        }
    }

    internal static string Spent(SkillNeed? need)
        => string.Join(", ", new[] { ("дух", need?.Spirit), ("деньги", need?.Money) }.Where(p => p.Item2 > 0).Select(p => $"{p.Item1} −{p.Item2}"))
            is { Length: > 0 } text ? ": " + text : "";

    public void Reset()
    {
        // «Стоп» посреди учёбы: открытое окно держит разговор с «учителем умений» — со следующего «Старт» NPC не говорили бы
        // Хода нет — отправить от себя напрямую исполнителю и не ждать итога (мозг больше не ходит)
        if (_learn is not null && _c is { World.SkillDialogOpen: true } c)
        {
            var close = new CloseSkillDialogAction();
            if (c.Executor.Submit(this, close, c.World).Sent)
                c.Executor.Forget(close);
        }
        (_sent, _retryAt, _seen, _learn, _saving, _skillsAt, _offLevel, Status) = (null, DateTime.MinValue, null, null, null, DateTime.MinValue, null, null);
        (Note, SkillNote, _ticked) = (null, null, false);
        (_last, _lastProblem, _learnedAny, _dead) = (null, false, false, false);
        (_joined, _needAt) = (null, default);
        if (_c is not null)
        {
            _c.Learn = null;
            team?.ForgetLearner(_c.World.Host.Name);
        }
        _schedule.Reset();
        _errand.Reset();
        _refused.Clear();
    }
}
