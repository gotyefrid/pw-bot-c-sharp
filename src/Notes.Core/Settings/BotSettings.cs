using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Notes.Core.Clients;
using Notes.Core.Clicker;
using Notes.Core.World;
using Newtonsoft.Json;

namespace Notes.Core.Settings;

/// <summary>
/// Все настройки бота. Значения по умолчанию — как в старом боте (BotForm + ini).
/// Окно меняет «свой» экземпляр, бот получает копию (<see cref="Clone"/>) — правки в окне не попадают в бота посреди решения.
/// О любой правке — своей или в частях (цель, бой, лут, банки, пет, обход, кликер) — сообщает <see cref="Edited"/>.
/// </summary>
public sealed class BotSettings
{
    private BotMode _mode = BotMode.FarmMobs;
    private TargetSettings _target = new();
    private CombatSettings _combat = new();
    private LootSettings _loot = new();
    private PotionSettings _potions = new();
    private MeditationSettings _meditation = new();
    private PetSettings _pet = new();
    private RouteSettings _route = new();
    private ClickerSettings _clicker = new();
    private QuestSettings _quests = new();
    private ExpDrainSettings _expDrain = new();
    private RepairSettings _repair = new();
    private FollowSettings _follow = new();
    private WalkSettings _walk = new();
    private PartyHealSettings _partyHeal = new();
    private DevelopSettings _develop = new();
    private BuffSettings _buffs = new();

    public BotSettings()
    {
        foreach (var part in new SettingsPart[] { _target, _combat, _loot, _potions, _meditation, _pet, _route, _clicker, _quests, _expDrain, _repair, _follow, _walk, _partyHeal, _develop, _buffs })
            part.PropertyChanged += PartChanged;
    }

    /// <summary>Что-то поменяли (окно привязкой или кодом). Подключение (<see cref="Connection"/>) — не сюда: оно своё у окна.</summary>
    public event Action? Edited;

    /// <summary>Чем занимается бот у этого персонажа.</summary>
    public BotMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value)
                return;
            _mode = value;
            Edited?.Invoke();
        }
    }

    public ConnectionSettings Connection { get; set; } = new();

    /// <summary>Что показывать в логе окна. Своё у окна, как <see cref="Connection"/>: в <see cref="Edited"/> не идёт.</summary>
    public LogViewSettings LogView { get; set; } = new();

    /// <summary>Уведомления о сообщениях в чате — в Telegram. Свои у окна, одни на всех персонажей: в <see cref="Edited"/> не идут.</summary>
    public ChatNotifySettings ChatNotify { get; set; } = new();
    public TargetSettings Target { get => _target; set => Part(ref _target, value); }
    public CombatSettings Combat { get => _combat; set => Part(ref _combat, value); }
    public LootSettings Loot { get => _loot; set => Part(ref _loot, value); }
    public PotionSettings Potions { get => _potions; set => Part(ref _potions, value); }
    public MeditationSettings Meditation { get => _meditation; set => Part(ref _meditation, value); }
    public PetSettings Pet { get => _pet; set => Part(ref _pet, value); }
    public RouteSettings Route { get => _route; set => Part(ref _route, value); }
    public ClickerSettings Clicker { get => _clicker; set => Part(ref _clicker, value); }
    public QuestSettings Quests { get => _quests; set => Part(ref _quests, value); }
    public ExpDrainSettings ExpDrain { get => _expDrain; set => Part(ref _expDrain, value); }
    public RepairSettings Repair { get => _repair; set => Part(ref _repair, value); }
    public FollowSettings Follow { get => _follow; set => Part(ref _follow, value); }

    /// <summary>Наш путь: прыжки, обход агра, телепорт в дальнем пути.</summary>
    public WalkSettings Walk { get => _walk; set => Part(ref _walk, value); }

    /// <summary>Лечение и воскрешение участников пати (лекарь: жрец, мистик).</summary>
    public PartyHealSettings PartyHeal { get => _partyHeal; set => Part(ref _partyHeal, value); }
    public BuffSettings Buffs { get => _buffs; set => Part(ref _buffs, value); }

    /// <summary>Развитие персонажа: очки характеристик и скиллы.</summary>
    public DevelopSettings Develop { get => _develop; set => Part(ref _develop, value); }

    /// <summary>Группа вкладок: собираются в пати и держат её (режим «Выполнение квестов»).</summary>

    // Часть заменили целиком (чтение файла, Normalize): слушаем новую
    private void Part<T>(ref T field, T value) where T : SettingsPart
    {
        if (ReferenceEquals(field, value))
            return;
        if (field is not null)
            field.PropertyChanged -= PartChanged;
        field = value;
        if (value is not null)
            value.PropertyChanged += PartChanged;
        Edited?.Invoke();
    }

    private void PartChanged(object? sender, PropertyChangedEventArgs e) => Edited?.Invoke();

    public BotSettings Clone()
    {
        var copy = SettingsJson.Parse(SettingsJson.Serialize(this));
        copy.Target.NoStartTrip = Target.NoStartTrip; // не в файле — переносим сами
        return copy;
    }

    // ── Сохранённые точки: свои у центра фарма (TargetSettings.FarmPoints) и у места для смертей (ExpDrainSettings.DeathPoints) ──

    /// <summary>Новая точка «<paramref name="prefix"/> N» (первый свободный номер в этом списке) в <paramref name="at"/>.</summary>
    public static FarmPoint AddPoint(List<FarmPoint> points, string prefix, Position at, bool flying = false, bool inWater = false)
    {
        var n = 1;
        while (FindPoint(points, $"{prefix} {n}") is not null)
            n++;
        var point = FarmPoint.At($"{prefix} {n}", at, flying, inWater);
        points.Add(point);
        return point;
    }

    public static FarmPoint? FindPoint(List<FarmPoint> points, string name)
        => points.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Почему точке нельзя дать это название; null — можно. Повтор — только в своём списке; <paramref name="reserved"/> — пункт
    /// списка вместо точки («Точка старта»).
    /// </summary>
    public static string? WhyNotName(List<FarmPoint> points, FarmPoint point, string name, params string[] reserved)
    {
        name = name.Trim();
        if (name.Length == 0)
            return "название пустое";
        if (reserved.Any(r => string.Equals(r, name, StringComparison.OrdinalIgnoreCase))
            || FindPoint(points, name) is { } other && other != point)
            return $"точка «{name}» уже есть";
        return null;
    }

    /// <summary>Переименовать точку: если она выбрана в своём списке (центр фарма, место для смертей) — там новое название.</summary>
    public void RenamePoint(FarmPoint point, string name)
    {
        name = name.Trim();
        if (Target.SelectedFarmPoint == point)
            Target.FarmCenter = name;
        if (ExpDrain.FindDeathPoint() == point)
            ExpDrain.DeathPoint = name;
        if (Meditation.FindPoint() == point)
            Meditation.Point = name;
        point.Name = name;
    }

    /// <summary>Удалить точку: если она была выбрана — центр фарма станет точкой старта, смерти — на месте фарма.</summary>
    public void RemovePoint(FarmPoint point)
    {
        if (Target.SelectedFarmPoint == point)
            Target.FarmCenter = "";
        if (ExpDrain.FindDeathPoint() == point)
            ExpDrain.DeathPoint = "";
        if (Meditation.FindPoint() == point)
            Meditation.Point = "";
        Target.FarmPoints.Remove(point);
        ExpDrain.DeathPoints.Remove(point);
        Meditation.Points.Remove(point);
    }

    /// <summary>Приводит значения к допустимым (после ручной правки файла или старой версии).</summary>
    public BotSettings Normalize()
    {
        Connection ??= new();
        Connection.ClientPaths ??= new Dictionary<string, string>();
        LogView ??= new();
        LogView.Hidden ??= [];
        ChatNotify ??= new();
        ChatNotify.Token = ChatNotify.Token?.Trim() ?? "";
        ChatNotify.ChatId = ChatNotify.ChatId?.Trim() ?? "";
        Target ??= new();
        Combat ??= new();
        Loot ??= new();
        Potions ??= new();
        Meditation ??= new();
        Pet ??= new();
        Route ??= new();
        Clicker ??= new();
        Quests ??= new();
        ExpDrain ??= new();
        Repair ??= new();
        Follow ??= new();
        Walk ??= new();
        PartyHeal ??= new();
        Develop ??= new();
        Develop.Migrate();
        Develop.SkillLimits = SkillLimit.Clean(Develop.SkillLimits);
        Develop.StatGoals = StatGoal.Clean(Develop.StatGoals);
        PartyHeal.Rows = HealRow.Clean(PartyHeal.Rows);
        Buffs ??= new();
        Buffs.Rows = BuffRow.Clean(Buffs.Rows);
        Buffs.ManaFloor = Clamp(Buffs.ManaFloor, 0, 100);
        Buffs.PartyRadius = Clamp(Buffs.PartyRadius, 5, 60);

        Target.MobNames = MobNameFilter.Clean(Target.MobNames);
        Target.MobTimeoutSeconds = Clamp(Target.MobTimeoutSeconds, 10, 3600);
        Target.FarmRadius = Clamp(Target.FarmRadius, 0, 500);
        Target.SelectDistance = Clamp(Target.SelectDistance, 10, 200);
        Target.WalkUpTo = Clamp(Target.WalkUpTo, 0, 3000);
        Target.TravelHeight = Clamp(Target.TravelHeight, 0, MaxFlightHeight);
        Target.FarmPoints = FarmPoint.Clean(Target.FarmPoints);
        Route.RespawnWaitSeconds = Clamp(Route.RespawnWaitSeconds, 0, 600);
        Target.FarmCenter = Target.FarmCenter?.Trim() ?? "";
        Combat.ComeCloserDistance = Clamp(Combat.ComeCloserDistance, 1, 30);
        Combat.ComboId = Combat.ComboId?.Trim() ?? "";
        Combat.Combo = ComboRow.Clean(Combat.Combo);
        MoveOldSword();
        Pet.Skills = ComboRow.Clean(Pet.Skills);
        Loot.ItemNames = MobNameFilter.Clean(Loot.ItemNames);
        Loot.ResourceNames = MobNameFilter.Clean(Loot.ResourceNames);
        Loot.StashNames = MobNameFilter.Clean(Loot.StashNames);
        Loot.SellNames = MobNameFilter.Clean(Loot.SellNames);
        Loot.Attempts = Clamp(Loot.Attempts, 1, 20);
        Loot.Radius = Clamp(Loot.Radius, 1, 30);
        Potions.HpPercent = Clamp(Potions.HpPercent, 0, 100);
        Potions.MpPercent = Clamp(Potions.MpPercent, 0, 100);
        Potions.KeepHp = Clamp(Potions.KeepHp, 0, 9999);
        Potions.KeepMp = Clamp(Potions.KeepMp, 0, 9999);
        Potions.HpPotion = Potions.HpPotion?.Trim() ?? "";
        Potions.MpPotion = Potions.MpPotion?.Trim() ?? "";
        Meditation.HpPercent = Clamp(Meditation.HpPercent, 0, 100);
        Meditation.MpPercent = Clamp(Meditation.MpPercent, 0, 100);
        Meditation.StandHpPercent = Clamp(Meditation.StandHpPercent, 1, 100);
        Meditation.StandMpPercent = Clamp(Meditation.StandMpPercent, 1, 100);
        Meditation.Point = Meditation.Point?.Trim() ?? "";
        Meditation.Points = FarmPoint.Clean(Meditation.Points);
        Meditation.FlightHeight = Clamp(Meditation.FlightHeight, 0, MaxFlightHeight);
        // Клеток у серверов разное число (1.3.6 — 10, Comeback 1.4.6 — 20); точный предел проверяет вызов по профилю
        Pet.Cage = Clamp(Pet.Cage, 1, 32);
        Pet.HealPercent = Clamp(Pet.HealPercent, 0, 100);
        Pet.GroundPet = Pet.GroundPet?.Trim() ?? "";
        Pet.AirPet = Pet.AirPet?.Trim() ?? "";
        Pet.WaterPet = Pet.WaterPet?.Trim() ?? "";
        Pet.Food = Pet.Food?.Trim() ?? "";
        Route.RouteId = Route.RouteId?.Trim() ?? "";
        Route.Points = RoutePoint.Clean(Route.Points);
        Route.DangerLevel = Clamp(Route.DangerLevel, 0, 150);
        Route.DangerMobs = MobNameFilter.Clean(Route.DangerMobs);
        Clicker.Steps = ClickerStep.Clean(Clicker.Steps);
        Quests.FightRadius = Clamp(Quests.FightRadius, 0, 500);
        Quests.SkipNames = MobNameFilter.Clean(Quests.SkipNames);
        Quests.StoneNames = MobNameFilter.Clean(Quests.StoneNames);
        Follow.Leader = Follow.Leader?.Trim() ?? "";
        Follow.Distance = Clamp(Follow.Distance, FollowSettings.MinDistance, FollowSettings.MaxDistance);
        Walk.AggroMargin = Clamp(Walk.AggroMargin, 0, 30);
        Walk.FlyFrom = Clamp(Walk.FlyFrom, 0, 9999);
        ExpDrain.MaxLevel = Clamp(ExpDrain.MaxLevel, 1, 150);
        ExpDrain.StartPercent = Clamp(ExpDrain.StartPercent, 1, 100);
        // «До» не меньше «от» — не правим молча (окно поменяло бы второе поле само), слив пишет об этом в лог
        ExpDrain.TargetPercent = Clamp(ExpDrain.TargetPercent, 0, 99);
        ExpDrain.Mobs = Clamp(ExpDrain.Mobs, 1, 10);
        ExpDrain.FirstFlightHeight = Clamp(ExpDrain.FirstFlightHeight, 0, MaxFlightHeight);
        ExpDrain.FlightHeight = Clamp(ExpDrain.FlightHeight, 0, MaxFlightHeight);
        ExpDrain.FarmFlightHeight = Clamp(ExpDrain.FarmFlightHeight, 0, MaxFlightHeight);
        ExpDrain.DeathPoint = ExpDrain.DeathPoint?.Trim() ?? "";
        ExpDrain.DeathPoints = FarmPoint.Clean(ExpDrain.DeathPoints);
        ExpDrain.DeathMobNames = MobNameFilter.Clean(ExpDrain.DeathMobNames);
        MoveOldDeathPoint();
        Repair.BelowPercent = Clamp(Repair.BelowPercent, 1, 99);
        Repair.FlightHeight = Clamp(Repair.FlightHeight, 0, MaxFlightHeight);
        if (Repair.Npc is { } npc)
            npc.Name = npc.Name?.Trim() ?? "";
        if (Repair.Npc is { Name.Length: 0 })
            Repair.Npc = null;
        return this;
    }

    // Старый переключатель «Обычная атака» без скилла атаки (или со скиллом «Обычная атака») — это и есть скилл атаки «Обычная
    // атака». Со своим скиллом атаки он остаётся запасным, со связкой — до переноса в строку связки (ComboStore.MoveSword)
    private void MoveOldSword()
    {
        if (!Combat.UseSword || Combat.UseSkill && (Combat.UseCombo || Combat.AttackSkillId != CombatSettings.NormalAttack))
            return;
        Combat.UseSkill = true;
        Combat.UseCombo = false;
        Combat.AttackSkillId = CombatSettings.NormalAttack;
        Combat.UseSword = false;
    }

    // Раньше точка для смертей была одной из точек фарма: выбранную — в свой список. У фарма остаётся, только если она там центр
    private void MoveOldDeathPoint()
    {
        var name = ExpDrain.DeathPoint;
        if (name.Length == 0 || FindPoint(ExpDrain.DeathPoints, name) is not null || FindPoint(Target.FarmPoints, name) is not { } old)
            return;
        ExpDrain.DeathPoints.Add(FarmPoint.At(old.Name, old.Position, old.Flying, old.InWater));
        if (Target.SelectedFarmPoint != old)
            Target.FarmPoints.Remove(old);
    }

    /// <summary>Высота полёта в настройках — как на экране игры: выше потолка игры (71) не бывает.</summary>
    public const int MaxFlightHeight = (int)(Travel.AirMap.Ceiling / 10);

    private static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));
    private static float Clamp(float value, float min, float max) => Math.Min(max, Math.Max(min, value));
}

public enum BotMode
{
    /// <summary>Бить мобов (основной режим).</summary>
    FarmMobs,
    /// <summary>Собирать ресурсы: обход точек маршрута (<see cref="RouteSettings"/>).</summary>
    GatherResources,
    /// <summary>Кликер: шаги сценария по кругу (<see cref="ClickerSettings"/>).</summary>
    Clicker,
    /// <summary>Выполнение квестов: стартовые задания «убить» и «поговорить» (<see cref="Brain.QuestBehavior"/>).</summary>
    LevelUp,
    /// <summary>Следовать за главным персонажем другой вкладки: идти следом, бить его цель, брать и сдавать его задания (<see cref="FollowSettings"/>).</summary>
    Follow,
}

public sealed class ConnectionSettings
{
    /// <summary>Профиль сервера (файл в Profiles).</summary>
    public string ServerId { get; set; } = "pwclassic136";

    /// <summary>Переименовывать окна клиентов в ник персонажа.</summary>
    public bool RenameWindows { get; set; } = true;

    /// <summary>
    /// Управление окном извне (канал <see cref="Control.ControlPipe"/>, мост MCP tools/Notes.Mcp): статус, старт, стоп. В окне
    /// галочки нет — включается в settings.json; читается при запуске окна.
    /// </summary>
    public bool Control { get; set; }

    /// <summary>
    /// Окно агента: игровые команды извне (идти, задания, скиллы, бой ботом по списку мобов) — для персонажей, которых ведёт агент
    /// (эксперимент). В окне с фармящими ботами не включать: без флага эти команды отказывают. Читается при запуске окна.
    /// </summary>
    public bool Agent { get; set; }

    /// <summary>С кем бот работал последним — при запуске выбирается его клиент.</summary>
    public string LastCharacter { get; set; } = "";

    /// <summary>
    /// Порт страницы заданий: запоминается при первом открытии, дальше окно пробует его же (занят — берёт свободный и этот не
    /// перезаписывает: второе окно бота не отнимает адрес у первого); 0 — ещё не выбран.
    /// </summary>
    public int PagePort { get; set; }

    /// <summary>
    /// «Игра» сервера: путь к его exe по id сервера — чтобы патчить и проверять патч, когда клиент не запущен.
    /// Заполняется сама (у запущенных клиентов сервера один exe; подключение) или кнопкой «Выбрать…». В списке
    /// клиентов — только запущенные из этого exe.
    /// </summary>
    public Dictionary<string, string> ClientPaths { get; set; } = new();
}

/// <summary>
/// Кому и о каких сообщениях в чате писать в Telegram, пока бот запущен. Пустой токен или chat_id — не пишем.
/// </summary>
public sealed class ChatNotifySettings
{
    /// <summary>Токен Telegram-бота (от @BotFather).</summary>
    public string Token { get; set; } = "";

    /// <summary>Кому писать: chat_id (свой — у @userinfobot).</summary>
    public string ChatId { get; set; } = "";

    /// <summary>Личные сообщения.</summary>
    public bool Private { get; set; } = true;

    /// <summary>Сообщения в группе.</summary>
    public bool Group { get; set; }

    /// <summary>Сообщения в клане.</summary>
    public bool Clan { get; set; }

    /// <summary>Сообщения в общем чате.</summary>
    public bool Common { get; set; }

    /// <summary>Персонаж погиб, пока работал бот (не в сливе опыта).</summary>
    public bool Death { get; set; } = true;

    /// <summary>Бот стоит и сам дальше не пойдёт (слив опыта брошен вдали от фарма): почему и что поправить.</summary>
    public bool Stuck { get; set; } = true;

    /// <summary>Есть кому и через кого писать.</summary>
    [JsonIgnore]
    public bool CanSend => Token.Length > 0 && ChatId.Length > 0;
}

/// <summary>Что показывать в логе окна (в файл пишется всё).</summary>
public sealed class LogViewSettings
{
    /// <summary>Только предупреждения и ошибки.</summary>
    public bool OnlyImportant { get; set; }

    /// <summary>Скрытые источники (<see cref="Logging.LogSources"/>): скрытые, а не показанные — новый источник сразу виден.</summary>
    public List<string> Hidden { get; set; } = [Logging.LogSources.Damage];
}

public sealed class TargetSettings : SettingsPart
{
    private bool _killMobs = true;
    /// <summary>Нападать на мобов (старое «Kill Mobs»). Выключено — бот только лечится/кормит пета.</summary>
    public bool KillMobs { get => _killMobs; set => Set(ref _killMobs, value); }

    private bool _preferAggressive = true;
    /// <summary>Сначала бить моба, который бьёт перса или пета (старое «Find agr mob»).</summary>
    public bool PreferAggressive { get => _preferAggressive; set => Set(ref _preferAggressive, value); }

    private bool _petTakesAggro = true;
    /// <summary>
    /// Снимать мобов с себя петом: моба, который бьёт перса, бьём сразу (и перс, и пет), даже посреди боя с тем, кто бьёт пета, —
    /// пет прочнее, пусть держит обоих. Без призванного пета не действует.
    /// </summary>
    public bool PetTakesAggro { get => _petTakesAggro; set => Set(ref _petTakesAggro, value); }

    private bool _useMobList;
    /// <summary>Нападать только на мобов из списка названий (старое «Check ID»).</summary>
    public bool UseMobList { get => _useMobList; set => Set(ref _useMobList, value); }

    private List<string> _mobNames = [];
    /// <summary>Названия мобов. Одно название — много мобов с разными WID.</summary>
    public List<string> MobNames { get => _mobNames; set => Set(ref _mobNames, value); }

    private int _mobTimeoutSeconds = 120;
    /// <summary>Сколько секунд биться с одним мобом, прежде чем бросить.</summary>
    public int MobTimeoutSeconds { get => _mobTimeoutSeconds; set => Set(ref _mobTimeoutSeconds, value); }

    private int _selectDistance = 70;
    /// <summary>
    /// Брать в цель не дальше, м: дальнего моба клиент видит, но в цель не берёт — бот сначала подходит на это расстояние (по прямой,
    /// с высотой).
    /// </summary>
    public int SelectDistance { get => _selectDistance; set => Set(ref _selectDistance, value); }

    private int _farmRadius = 60;
    /// <summary>
    /// Радиус фарма, м: новые цели (мобы, ресурсы) — только не дальше этого от центра фарма (<see cref="FarmCenter"/>).
    /// Моб, который бьёт перса или пета, — всегда. 0 — без ограничения.
    /// </summary>
    public int FarmRadius { get => _farmRadius; set => Set(ref _farmRadius, value); }

    private List<FarmPoint> _farmPoints = [];
    /// <summary>Сохранённые точки фарма персонажа.</summary>
    public List<FarmPoint> FarmPoints { get => _farmPoints; set => Set(ref _farmPoints, value); }

    private string _farmCenter = "";
    /// <summary>Центр фарма — название точки из <see cref="FarmPoints"/>; пусто (или точки нет) — точка старта (где стоял перс при «Старт»).</summary>
    public string FarmCenter { get => _farmCenter; set => Set(ref _farmCenter, value); }

    private bool _returnToCenter = true;
    /// <summary>Делать нечего — бежать в центр фарма и ждать мобов там.</summary>
    public bool ReturnToCenter { get => _returnToCenter; set => Set(ref _returnToCenter, value); }

    private ApproachPath _returnPath = ApproachPath.Smart;
    /// <summary>Как бежать в центр: нашим путём или напрямик (отдельно от подхода к мобу).</summary>
    public ApproachPath ReturnPath { get => _returnPath; set => Set(ref _returnPath, value); }

    private bool _reviveAndReturn;
    /// <summary>Умер (не слив опыта) — встать в ближнем городе и вернуться в центр фарма; выключено — бот останавливается.</summary>
    public bool ReviveAndReturn { get => _reviveAndReturn; set => Set(ref _reviveAndReturn, value); }

    private int _walkUpTo = 150;
    /// <summary>
    /// «Старт» не в центре фарма: центр ближе этого — идём пешком нашим путём (<see cref="Brain.Trip"/>), дальше — летим.
    /// Полётника нет — пешком всегда; центр в воздухе — летим всегда.
    /// </summary>
    public int WalkUpTo { get => _walkUpTo; set => Set(ref _walkUpTo, value); }

    /// <summary>Тестам: «Старт» никуда не ведёт (сценарии не про дорогу к центру). В окне такого нет.</summary>
    [JsonIgnore]
    internal bool NoStartTrip { get; set; }

    private float _travelHeight = 23;
    /// <summary>На какой высоте лететь к центру фарма при «Старт» — как в игре (в памяти — в 10 раз больше).</summary>
    public float TravelHeight { get => _travelHeight; set => Set(ref _travelHeight, value); }

    /// <summary>Выбранная точка фарма; null — центр — точка старта.</summary>
    [JsonIgnore]
    public FarmPoint? SelectedFarmPoint
        => FarmCenter.Length == 0 ? null : FarmPoints.FirstOrDefault(p => string.Equals(p.Name, FarmCenter, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Обход ресурсов: точки по порядку (после последней — первая), у каждой свои «что копать» и радиус поиска, а также
/// «в воздухе» — тогда бот сам взлетает (в воде сначала всплывает).
/// </summary>
public sealed class RouteSettings : SettingsPart
{
    private string _routeId = "";
    /// <summary>
    /// Выбранный маршрут из общего файла маршрутов (<see cref="Resources.RouteStore"/>, видят все персонажи); "" — не выбран.
    /// Его точки окно кладёт в <see cref="Points"/>.
    /// </summary>
    public string RouteId { get => _routeId; set => Set(ref _routeId, value); }

    private List<RoutePoint> _points = [];
    /// <summary>
    /// Точки обхода по порядку — копия точек выбранного маршрута (по ним идёт бот). Записаны в полёте — бот летит на их высоте.
    /// </summary>
    public List<RoutePoint> Points { get => _points; set => Set(ref _points, value); }

    private int _respawnWaitSeconds = 30;
    /// <summary>
    /// Ждать у точки нужный ей ресурс, если до его появления осталось не больше стольких секунд (0 — не ждать). См.
    /// <see cref="Brain.RespawnWait"/>.
    /// </summary>
    public int RespawnWaitSeconds { get => _respawnWaitSeconds; set => Set(ref _respawnWaitSeconds, value); }

    private int _dangerLevel;
    /// <summary>Опасны агрессивные мобы от этого уровня (0 — по уровню не считаем). См. <see cref="Brain.DangerZones"/>.</summary>
    public int DangerLevel { get => _dangerLevel; set => Set(ref _dangerLevel, value); }

    private List<string> _dangerMobs = [];
    /// <summary>Агрессивные мобы с этими названиями опасны при любом уровне (боссы).</summary>
    public List<string> DangerMobs { get => _dangerMobs; set => Set(ref _dangerMobs, value); }

    private bool _avoidFights;
    /// <summary>
    /// Не драться совсем: от любого напавшего (агрессивного или нет, любого уровня) уходить вверх, как от опасного, потом
    /// возвращаться на точку. Выключено — слабых напавших бьём, уходим только от опасных. См. <see cref="Brain.DangerZones.Flee"/>.
    /// </summary>
    public bool AvoidFights { get => _avoidFights; set => Set(ref _avoidFights, value); }

    private bool _chooseTravel = true;
    /// <summary>
    /// Сам выбирать, пешком или лётом: сел (бой, пет) у точки «в воздухе» — к ресурсу лётом, только если так быстрее. Выключено —
    /// все переходы лётом (и к точкам «на земле»), на землю — только для боя и с наземным петом, позванным заранее.
    /// </summary>
    public bool ChooseTravel { get => _chooseTravel; set => Set(ref _chooseTravel, value); }
}

/// <summary>
/// Точка маршрута и что копать у неё: всё подряд, только из списка или всё, кроме списка. Например, у точки, где второй
/// ресурс часто появляется у агрессивного моба, — «только» лёгкий или «кроме» опасного.
/// </summary>
public sealed class RoutePoint
{
    public string Name { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float Height { get; set; }

    /// <summary>
    /// Точка в воздухе: бот летит к ней и копает с полётника — с земли взлетает сам, из воды сначала всплывает.
    /// Выключено — точка на земле: летел — у неё слезает и копает пешком, шёл — идёт пешком. В файле поля нет (точка
    /// записана до галки) — в воздухе: так почти все точки обхода.
    /// </summary>
    public bool Flying { get; set; } = true;

    /// <summary>Радиус поиска ресурсов вокруг этой точки, м (5–500). У каждой точки свой.</summary>
    public int Radius { get; set; } = 100;

    public LootListMode ListMode { get; set; } = LootListMode.All;

    /// <summary>Названия ресурсов для <see cref="ListMode"/>.</summary>
    public List<string> Resources { get; set; } = [];

    [JsonIgnore]
    public Position Position => new(X, Height, Y);

    public static RoutePoint At(string name, Position p, bool flying = false, int radius = 100)
        => new() { Name = name, X = p.X, Y = p.Y, Height = p.Height, Flying = flying, Radius = radius };

    /// <summary>Обычный ресурс копать здесь.</summary>
    public bool Wants(string? name) => LootFilter.ByList(ListMode, Resources, name);

    /// <summary>«Нересурс» (квестовый, особый) назван явно — копать без условий; «кроме списка» значит «не трогать».</summary>
    public bool Lists(string? name) => LootFilter.NamedExplicitly(ListMode, Resources, name);

    /// <summary>Для лога и окна: «все ресурсы», «только: …», «кроме: …».</summary>
    public string Describe() => ListMode switch
    {
        _ when Resources.Count == 0 && ListMode == LootListMode.OnlyListed => "ничего (список пуст)",
        LootListMode.OnlyListed => "только: " + string.Join(", ", Resources),
        LootListMode.ExceptListed when Resources.Count > 0 => "кроме: " + string.Join(", ", Resources),
        _ => "все ресурсы",
    };

    /// <summary>Без пустых названий и повторов (без учёта регистра), радиус — в пределы 5–500 м.</summary>
    public static List<RoutePoint> Clean(IEnumerable<RoutePoint?>? points)
        => (points ?? [])
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Name))
            .Select(p =>
            {
                p!.Name = p.Name.Trim();
                p.Radius = Math.Min(500, Math.Max(5, p.Radius));
                p.Resources = MobNameFilter.Clean(p.Resources);
                return p;
            })
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
}

/// <summary>
/// Прокачка (<see cref="Brain.QuestBehavior"/>): какие задания не брать никогда и каким не сдаваться после отказа; правит страница
/// заданий. Порядок задаёт очередь заданий (<see cref="Brain.QuestQueue"/>). Старые поля <c>pinnedNames</c> (закреплённые) и
/// <c>forceNames</c> («всё равно брать») в файлах при чтении пропускаются и больше не пишутся.
/// </summary>
public sealed class QuestSettings : SettingsPart
{
    // Сбор тысяч ресурсов, задания других городов, «Функции» (расширения банка, сумки, гардероба) и задания, которые не берём по решению
    // владельца («Первая Проба» с подзаданиями, «Потерянный змей»). Только для новых персонажей: у кого есть файл — его список
    private List<string> _skipNames =
    [
        "Рудокоп", "Небо иллюзий", "Небо наваждений", "Странствующий дух", "Пять стихий", "Сила зооморфов", "[24]Дилемма банкира",
        "Расширение гардероба", "Склад", "[40]Увелич. сумки (отвяз.)", "[40]Увелич. сумки (привяз.)", "Первая Проба", "Потерянный змей",
        "Знаменитая Ло Ла",
    ];

    /// <summary>Камни души, которые бывают наградой на выбор: названия без уровня — как в профиле (<c>rewardGear.stones</c>).</summary>
    public static readonly string[] StoneChoices = ["Рубиновый камень", "Сапфировый камень", "Янтарный камень", "Изумрудный камень"];

    private List<string> _stoneNames = ["Янтарный камень"];

    /// <summary>
    /// Какие камни души брать в награду на выбор — по убыванию важности (два подходящих — берётся тот, что выше в списке). Нет ни
    /// одного из них среди вариантов — первая награда. Пусто — камни не оцениваются, тоже первая.
    /// </summary>
    public List<string> StoneNames { get => _stoneNames; set => Set(ref _stoneNames, value); }

    private int _fightRadius = 60;

    /// <summary>
    /// Предел погони за мобом задания, м: бот не гонится за мобом, который ушёл дальше этого от места, где он стоял при выборе (его увели,
    /// он бежит домой), и берёт другого. Моб, который бьёт перса или пета, — всегда. 0 — без предела. Пока только в файле настроек.
    /// </summary>
    public int FightRadius { get => _fightRadius; set => Set(ref _fightRadius, value); }

    private bool _autoGather;

    /// <summary>
    /// «Собирать автоматически по окончании»: очередь заданий кончилась (или пуста при «Старт») — бот собирает новую сам; нет — сдаёт
    /// готовое и встаёт. Меняется на странице заданий.
    /// </summary>
    public bool AutoGather { get => _autoGather; set => Set(ref _autoGather, value); }

    /// <summary>Названия заданий, как в окне «Задания» (без учёта регистра).</summary>
    public List<string> SkipNames { get => _skipNames; set => Set(ref _skipNames, value); }

    /// <summary>Задание с таким названием не брать.</summary>
    public bool Skips(string name) => Has(SkipNames, name);

    internal static bool Has(IEnumerable<string> names, string name) => names.Any(s => Same(s, name));

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}


/// <summary>Наш путь (вкладка «Общее», карточка «Автопуть»). Старый ключ «smart» в файлах настроек просто пропускается.</summary>
public sealed class WalkSettings : SettingsPart
{
    private bool _jumps = true;
    /// <summary>Прыгать в пути (походы мозга и агента): на уступы, через камни, на склонах — где быстрее обхода. Спуски с края — всегда.</summary>
    public bool Jumps { get => _jumps; set => Set(ref _jumps, value); }

    private bool _avoidAggro;
    /// <summary>
    /// Везде обходить агр мобов (и к мобу в цели — в обход чужого агра). false — только где бот обходит его и так: в полёте,
    /// к ресурсам, по точкам маршрута.
    /// </summary>
    public bool AvoidAggro { get => _avoidAggro; set => Set(ref _avoidAggro, value); }

    private bool _directWhileBuilding = true;
    /// <summary>
    /// Пока карта места строится (или сетка грузится) — идти напрямик; выключено — стоять и ждать карту (<see cref="Travel.NavCosts.DirectWhileBuilding"/>).
    /// </summary>
    public bool DirectWhileBuilding { get => _directWhileBuilding; set => Set(ref _directWhileBuilding, value); }

    private int _aggroMargin = 5;
    /// <summary>Запас к радиусу агра моба, м: при обходе и зона моба у ресурсов (<see cref="Brain.DangerZones"/>) — один на всё.</summary>
    public int AggroMargin { get => _aggroMargin; set => Set(ref _aggroMargin, value); }

    private bool _teleport = true;
    /// <summary>
    /// Дальний путь агента («идти») — через мастера телепортации, если тот рядом и переносит заметно ближе к цели
    /// (<see cref="Travel.TeleportPlan"/>): 200 монет за полминуты и больше. Какие точки открыты у перса, бот не знает: не
    /// перенесло — больше туда не просит и идёт пешком. Включено по умолчанию.
    /// </summary>
    public bool Teleport { get => _teleport; set => Set(ref _teleport, value); }

    private bool _portalSkill;
    /// <summary>
    /// Дальний путь — через «Городской портал», если с ним быстрее хотя бы на минуту (<see cref="Brain.PortalJump"/>): перенос в ближайший
    /// город, дальше — обычный путь. Выключено по умолчанию.
    /// </summary>
    public bool PortalSkill { get => _portalSkill; set => Set(ref _portalSkill, value); }

    private bool _portalScroll;
    /// <summary>То же предметом «Портал в город»: одна штука за перенос. Выключено по умолчанию.</summary>
    public bool PortalScroll { get => _portalScroll; set => Set(ref _portalScroll, value); }

    private bool _portalRune;
    /// <summary>То же руной переноса, к открытой точке телепорта ближе к цели, если с ней быстрее хотя бы на две минуты. Выключено по умолчанию.</summary>
    public bool PortalRune { get => _portalRune; set => Set(ref _portalRune, value); }

    private bool _useFlight;
    /// <summary>
    /// Походы мозга (задания, лут, пет…) сами выбирают: идти или лететь — по <see cref="FlyFrom"/>, а короче — что быстрее (<see cref="Brain.FlightChoice"/>). Выключено по
    /// умолчанию: у старых персонажей ключа нет — ходят как раньше. Обход ресурсов, сбор, перелёты к фарму, ремонту и банку летают по
    /// своим настройкам, этот переключатель их не трогает.
    /// </summary>
    public bool UseFlight { get => _useFlight; set => Set(ref _useFlight, value); }

    private int _flyFrom = 100;
    /// <summary>«путь более, м»: дорога пешком длиннее этого — лететь, даже если пешком быстрее; 0 — лететь всегда, когда можно.</summary>
    public int FlyFrom { get => _flyFrom; set => Set(ref _flyFrom, value); }
}

/// <summary>
/// «Следовать»: за кем идти (главный — персонаж другой вкладки этого окна бота) и что за ним повторять. Бой у помощника — из
/// «Общего».
/// </summary>
public sealed class FollowSettings : SettingsPart
{
    public const float MinDistance = 0.1f;
    public const float MaxDistance = 50;

    private string _leader = "";
    private float _distance = 5;
    private bool _assist = true;
    private bool _quests = true;
    private bool _sameReward = true;
    private bool _fly = true;
    private bool _skills = true;
    private bool _jump = true;
    private bool _portal = true;
    private bool _teleport = true;
    private FollowPath _path = FollowPath.Direct;

    /// <summary>Ник главного; пусто — не выбран.</summary>
    public string Leader { get => _leader; set => Set(ref _leader, value ?? ""); }

    /// <summary>Отстал дальше этого, м, — догонять (дробное: 0,2 — держаться вплотную).</summary>
    public float Distance { get => _distance; set => Set(ref _distance, value); }

    /// <summary>Бить того, кого бьёт главный (или его пет): по удару в списке ударов игры или с начала каста главного по мобу в цели.</summary>
    public bool Assist { get => _assist; set => Set(ref _assist, value); }

    /// <summary>Брать и сдавать те же задания, что главный.</summary>
    public bool Quests { get => _quests; set => Set(ref _quests, value); }

    /// <summary>Награду на выбор брать ту же, что главный; выключено — по своему классу, как в «Выполнении квестов».</summary>
    public bool SameReward { get => _sameReward; set => Set(ref _sameReward, value); }

    /// <summary>Главный взлетел — взлетать и лететь за ним; выключено — идти под ним по земле.</summary>
    public bool Fly { get => _fly; set => Set(ref _fly, value); }

    /// <summary>Учить и поднимать скиллы, как главный: у того же NPC, у которого учился он.</summary>
    public bool Skills { get => _skills; set => Set(ref _skills, value); }

    /// <summary>Прыгать, как главный: прыгнул он — прыгаем, прыгнул второй раз — второй (двойной).</summary>
    public bool Jump { get => _jump; set => Set(ref _jump, value); }

    /// <summary>Главный кастует «Городской портал» — кастовать тоже (если не в откате).</summary>
    public bool Portal { get => _portal; set => Set(ref _portal, value); }

    /// <summary>Главный телепортировался у мастера телепортации рядом — телепортироваться туда же у того же мастера.</summary>
    public bool Teleport { get => _teleport; set => Set(ref _teleport, value); }

    /// <summary>Как идти к главному по земле.</summary>
    public FollowPath Path { get => _path; set => Set(ref _path, value); }
}

/// <summary>Как помощник идёт к главному по земле (<see cref="FollowSettings.Path"/>).</summary>
public enum FollowPath
{
    /// <summary>По прямой, как клик по земле: препятствия главный обходит или перепрыгивает сам, помощник повторяет.</summary>
    Direct,
    /// <summary>Нашим путём в обход камней, домов и деревьев (водитель, <see cref="Travel.Driver"/>).</summary>
    Obstacles,
    /// <summary>Как <see cref="Obstacles"/>: нашим путём. Отдельное значение — для файлов настроек, где выбран «автопуть клиента».</summary>
    Client,
}

/// <summary>Кликер: сценарий — шаги по порядку, по кругу (<see cref="ClickerBehavior"/>).</summary>
public sealed class ClickerSettings : SettingsPart
{
    private List<ClickerStep> _steps = [];
    public List<ClickerStep> Steps { get => _steps; set => Set(ref _steps, value); }
}

/// <summary>Сохранённая точка фарма: название и где (координаты как в снимке).</summary>
public sealed class FarmPoint
{
    public string Name { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float Height { get; set; }

    /// <summary>Персонаж был в воздухе, когда точку запомнили: прилетев, не садиться, а зависнуть на её высоте.</summary>
    public bool Flying { get; set; }

    /// <summary>Персонаж был в воде: прилетев, нырнуть до её высоты.</summary>
    public bool InWater { get; set; }

    [JsonIgnore]
    public Position Position => new(X, Height, Y);

    public static FarmPoint At(string name, Position p, bool flying = false, bool inWater = false)
        => new() { Name = name, X = p.X, Y = p.Y, Height = p.Height, Flying = flying, InWater = inWater };

    /// <summary>Без пустых названий и повторов (без учёта регистра).</summary>
    public static List<FarmPoint> Clean(IEnumerable<FarmPoint?>? points)
        => (points ?? [])
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => { p!.Name = p.Name.Trim(); return p; })
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
}

public sealed class CombatSettings : SettingsPart
{
    /// <summary>
    /// «Обычная атака» вместо номера скилла — в скилле атаки (<see cref="AttackSkillId"/>) и в строке связки
    /// (<see cref="ComboRow.SkillId"/>). Есть у всех классов на всех серверах. Номер больше любого скилла игры (до 65535): копия бота
    /// старой версии читает такую строку связки как скилл, которого у перса нет, и просто пропускает её.
    /// </summary>
    public const int NormalAttack = 1_000_000;

    public const string NormalAttackName = "Обычная атака";

    private bool _useSkill;
    public bool UseSkill { get => _useSkill; set => Set(ref _useSkill, value); }

    private int _attackSkillId = 299;
    /// <summary>ID атакующего скилла. 299 — по умолчанию в старом боте.</summary>
    public int AttackSkillId { get => _attackSkillId; set => Set(ref _attackSkillId, value); }

    private bool _useCombo;
    /// <summary>Бить связкой скиллов (<see cref="Combo"/>) вместо одного скилла.</summary>
    public bool UseCombo { get => _useCombo; set => Set(ref _useCombo, value); }

    private string _comboId = "";
    /// <summary>
    /// Выбранная связка из общего файла связок (<see cref="Resources.ComboStore"/>, видят все персонажи); "" — не выбрана.
    /// Её строки окно кладёт в <see cref="Combo"/>.
    /// </summary>
    public string ComboId { get => _comboId; set => Set(ref _comboId, value); }

    private List<ComboRow> _combo = [];
    /// <summary>Строки связки по порядку — копия строк выбранной связки (по ним бьёт бот).</summary>
    public List<ComboRow> Combo { get => _combo; set => Set(ref _combo, value); }

    private bool _useSword;
    /// <summary>
    /// Перенесено из старого переключателя «Обычная атака», в окне его нет: скиллу атаки жать нечего (перезарядка, мало ярости или
    /// маны) — бить обычной атакой. Без скилла атаки старый переключатель становится скиллом атаки «Обычная атака»
    /// (<see cref="BotSettings.Normalize"/>), со связкой — её строкой (<see cref="Resources.ComboStore.MoveSword"/>). Игрок выбрал
    /// атаку в окне — выключается.
    /// </summary>
    public bool UseSword { get => _useSword; set => Set(ref _useSword, value); }

    private bool _comeCloser;
    /// <summary>Сначала подойти к мобу на <see cref="ComeCloserDistance"/>, потом бить (скиллом, атакой или только петом).</summary>
    public bool ComeCloser { get => _comeCloser; set => Set(ref _comeCloser, value); }

    private float _comeCloserDistance = 8;
    public float ComeCloserDistance { get => _comeCloserDistance; set => Set(ref _comeCloserDistance, value); }

    // Как подходить к мобу, больше не выбирается: камни, дома и деревья обходит наш путь (водитель).
    // Старый ключ «ApproachPath» в файлах настроек просто пропускается
}

/// <summary>Как бежать в центр фарма (<see cref="TargetSettings.ReturnPath"/>).</summary>
public enum ApproachPath
{
    /// <summary>Наш путь (<see cref="Travel.Driver"/>): в обход гор, камней, домов; карты места нет — напрямик, пока строится.</summary>
    Smart,
    /// <summary>По прямой, как клик по земле.</summary>
    Direct,
}

public sealed class LootSettings : SettingsPart
{
    private bool _enabled;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private int _attempts = 4;
    /// <summary>Сколько раз подбирать после смерти моба.</summary>
    public int Attempts { get => _attempts; set => Set(ref _attempts, value); }

    private int _radius = 5;
    /// <summary>
    /// Радиус подбора, м — от места смерти моба (лут падает в 2–3 м от трупа). Больше — бот тянется за старым лутом
    /// прошлых мобов по цепочке.
    /// </summary>
    public int Radius { get => _radius; set => Set(ref _radius, value); }

    private bool _pickMoney = true;
    public bool PickMoney { get => _pickMoney; set => Set(ref _pickMoney, value); }
    private bool _pickItems = true;
    public bool PickItems { get => _pickItems; set => Set(ref _pickItems, value); }

    private bool _pickResources;
    /// <summary>
    /// Копать ресурсы в радиусе фарма: сначала все ресурсы, потом мобы. Нужна кирка в сумке. Не зависит от <see cref="Enabled"/>:
    /// можно копать, не подбирая лут с мобов, и наоборот. Что копать — <see cref="ResourceMode"/> и <see cref="ResourceNames"/>.
    /// </summary>
    public bool PickResources { get => _pickResources; set => Set(ref _pickResources, value); }

    private LootListMode _listMode = LootListMode.All;
    /// <summary>Как использовать <see cref="ItemNames"/>: не использовать / только они / все, кроме них. Монет не касается — у них <see cref="PickMoney"/>.</summary>
    public LootListMode ListMode { get => _listMode; set => Set(ref _listMode, value); }

    private List<string> _itemNames = [];
    /// <summary>Названия лута с мобов (как в игре: «Мягкий мех»). Ресурсов не касается — у них свой <see cref="ResourceNames"/>.</summary>
    public List<string> ItemNames { get => _itemNames; set => Set(ref _itemNames, value); }

    private LootListMode _resourceMode = LootListMode.All;
    /// <summary>Какие ресурсы копать в радиусе фарма: все / только из <see cref="ResourceNames"/> / все, кроме них.</summary>
    public LootListMode ResourceMode { get => _resourceMode; set => Set(ref _resourceMode, value); }

    private List<string> _resourceNames = [];
    /// <summary>Названия ресурсов для <see cref="ResourceMode"/> («Железная руда»).</summary>
    public List<string> ResourceNames { get => _resourceNames; set => Set(ref _resourceNames, value); }

    private bool _stashToBank;
    /// <summary>
    /// Убирать в банк предметы из <see cref="StashNames"/>: открыть банк из сумки, переложить, закрыть. Только где банк открывается из
    /// сумки (Comeback). Не зависит от <see cref="Enabled"/>.
    /// </summary>
    public bool StashToBank { get => _stashToBank; set => Set(ref _stashToBank, value); }

    private List<string> _stashNames = [];
    /// <summary>Что убирать в банк: названия предметов или группы лута («Предметы ДК»). Пусто — ничего.</summary>
    public List<string> StashNames { get => _stashNames; set => Set(ref _stashNames, value); }

    private List<string> _sellNames = [];
    /// <summary>
    /// Что продавать, когда сумка почти полна: названия или группы лута. Пусто (по умолчанию) — ничего: выбирает игрок. Ценное, снятое ботом, не хуже надетого,
    /// банки, корм и выбранное «Убирать в банк» не продаётся (<see cref="LootFilter.Sells"/>, <see cref="Brain.SellBehavior.Why"/>).
    /// </summary>
    public List<string> SellNames { get => _sellNames; set => Set(ref _sellNames, value); }

    private bool _openTickets;
    /// <summary>
    /// Открывать счастливые билеты (группа «Счастливые билеты»: карта, билет, мешок, коробка, звезда) из сумки, как правой кнопкой.
    /// Не зависит от <see cref="Enabled"/>: откроет и те, что уже лежали в сумке.
    /// </summary>
    public bool OpenTickets { get => _openTickets; set => Set(ref _openTickets, value); }

    private bool _wearBetter;
    /// <summary>
    /// Надевать из сумки оружие и броню лучше надетого по всему важному классу и «своё» украшение в пустое место
    /// (<see cref="Brain.WearBest"/>). Снятое остаётся в сумке и не продаётся. По умолчанию выключено.
    /// </summary>
    public bool WearBetter { get => _wearBetter; set => Set(ref _wearBetter, value); }
}

public enum LootListMode
{
    /// <summary>Подбирать всё (список не используется).</summary>
    All,
    /// <summary>Белый список: только предметы из списка.</summary>
    OnlyListed,
    /// <summary>Чёрный список: всё, кроме предметов из списка.</summary>
    ExceptListed,
}

/// <summary>Развитие персонажа.</summary>
public sealed class DevelopSettings : SettingsPart
{
    // null — настройки до галочки (см. Migrate); в файл — всегда значение галочки
    private bool? _autoStats;
    [JsonProperty("autoStats")]
    private bool? SavedAutoStats { get => AutoStats; set => _autoStats = value; }
    /// <summary>Вкладывать свободные очки характеристик самому (вложенное не вынуть, поэтому по умолчанию — нет).</summary>
    [JsonIgnore]
    public bool AutoStats { get => _autoStats == true; set => Set(ref _autoStats, value); }

    // Старый ключ выбранного сценария очков (сценарий теперь один): только прочитать — для Migrate, в файл не пишется
    private bool _hadBuild;
    [JsonProperty("statBuild")]
    private string? OldStatBuild { set => _hadBuild = value?.Trim().Length > 0; }

    /// <summary>Настройки до галочки: сценарий был выбран — бот вкладывал сам, галочка включена.</summary>
    internal void Migrate() => _autoStats ??= _hadBuild;

    private bool _ownPlan;
    /// <summary>Очки — по своей раскачке (<see cref="StatGoals"/>), а не под вещи класса.</summary>
    public bool OwnPlan { get => _ownPlan; set => Set(ref _ownPlan, value); }

    private List<StatGoal> _statGoals = [];
    /// <summary>Своя раскачка: сколько своих характеристик должно быть к уровню (<see cref="Brain.Develop.StatPlan"/>).</summary>
    public List<StatGoal> StatGoals { get => _statGoals; set => Set(ref _statGoals, value ?? []); }

    private StatStart? _statStart;
    /// <summary>Откуда идёт прямая к целям; ставит окно, когда цели сменились (<see cref="Brain.Develop.StatPlan.KeepStart"/>).</summary>
    public StatStart? StatStart { get => _statStart; set => Set(ref _statStart, value); }

    private bool _autoSkills;
    /// <summary>Учить скиллы класса самому: всё, что можно выучить сейчас, кроме ограничений <see cref="SkillLimits"/>.</summary>
    public bool AutoSkills { get => _autoSkills; set => Set(ref _autoSkills, value); }

    public const int MaxLearnEvery = 50;
    private int _learnEvery = 5;
    /// <summary>Учить скиллы, когда уровень персонажа кратен этому числу (5 → 5, 10, 15…): <see cref="Brain.LearnSchedule"/>.</summary>
    public int LearnEvery { get => _learnEvery; set => Set(ref _learnEvery, Math.Max(1, Math.Min(MaxLearnEvery, value))); }

    private List<SkillLimit> _skillLimits = [];
    /// <summary>Исключения из «учить всё»: скилл не выше уровня (0 — не учить вовсе).</summary>
    public List<SkillLimit> SkillLimits { get => _skillLimits; set => Set(ref _skillLimits, value); }

    private int? _keepMoney;
    /// <summary>Сколько денег оставлять на ремонт и банки (скилл учится, только если после покупки останется не меньше); null — по уровню
    /// (<see cref="Brain.DevelopBehavior.AutoKeepMoney"/>).</summary>
    public int? KeepMoney { get => _keepMoney; set => Set(ref _keepMoney, value is { } v ? Math.Max(0, v) : null); }
}

/// <summary>Цель своей раскачки: к уровню <see cref="Level"/> — столько своих характеристик, без прибавки вещей.</summary>
public class StatGoal
{
    public const int MaxValue = 9999;

    public int Level { get; set; }
    public int Strength { get; set; }
    public int Agility { get; set; }
    public int Vitality { get; set; }
    public int Energy { get; set; }

    [JsonIgnore]
    public World.HostStats Stats => new(Vitality, Energy, Strength, Agility);

    /// <summary>Без пустых строк, числа — 0…<see cref="MaxValue"/>.</summary>
    public static List<StatGoal> Clean(IEnumerable<StatGoal?>? goals)
    {
        static int Fit(int value) => Math.Max(0, Math.Min(MaxValue, value));
        return (goals ?? []).OfType<StatGoal>().Select(g => new StatGoal
        {
            Level = Fit(g.Level), Strength = Fit(g.Strength), Agility = Fit(g.Agility), Vitality = Fit(g.Vitality), Energy = Fit(g.Energy),
        }).ToList();
    }
}

/// <summary>Начало прямой: уровень и свои характеристики, когда задали цели <see cref="Goals"/> (сменились — начало уже не то).</summary>
public sealed class StatStart : StatGoal
{
    public string Goals { get; set; } = "";
    /// <summary>Чьё начало: файл настроек могли скопировать другому персонажу.</summary>
    public string Nick { get; set; } = "";
    public string Server { get; set; } = "";
}

/// <summary>Ограничение скилла <see cref="Skill"/>: учить не выше <see cref="MaxLevel"/> (0 — не учить вовсе).</summary>
public sealed class SkillLimit
{
    public int Skill { get; set; }
    /// <summary>Название — для окна и лога (бот сверяет по номеру).</summary>
    public string Name { get; set; } = "";
    public int MaxLevel { get; set; }

    /// <summary>Можно ли боту выучить уровень <paramref name="level"/> скилла: строки нет — можно. Спрашивает всё, что учит само.</summary>
    public static bool Allows(IEnumerable<SkillLimit> limits, int skill, int level)
        => limits.FirstOrDefault(l => l.Skill == skill) is not { } limit || level <= limit.MaxLevel;

    /// <summary>Без пустых и повторов (по номеру — последняя), уровень в 0…99.</summary>
    public static List<SkillLimit> Clean(IEnumerable<SkillLimit?>? limits)
        => (limits ?? []).Where(l => l is not null && l.Skill > 0).Reverse().GroupBy(l => l!.Skill).Select(g => g.First()!).Reverse()
            .Select(l => new SkillLimit { Skill = l.Skill, Name = l.Name?.Trim() ?? "", MaxLevel = Math.Max(0, Math.Min(99, l.MaxLevel)) })
            .ToList();
}

/// <summary>
/// Лечение пати: строки сверху вниз, как связка скиллов, — скилл и порог HP участника; бот берёт первую строку, у которой есть кого
/// лечить (HP ниже порога) и скилл готов (<see cref="Brain.PartyHeal"/>). Строк нет — строки по умолчанию для сервера (профиль,
/// <see cref="Profiles.ClassSkills.Heal"/>). Воскрешать — скиллом воскрешения из профиля (<see cref="Profiles.ClassSkills.Revive"/>).
/// </summary>
public sealed class PartyHealSettings : SettingsPart
{
    private bool _enabled = true;
    /// <summary>Лечить участников пати (и себя) строками <see cref="Rows"/>.</summary>
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private List<HealRow> _rows = [];
    /// <summary>Строки лечения по порядку; пусто — по умолчанию для сервера.</summary>
    public List<HealRow> Rows { get => _rows; set => Set(ref _rows, value); }

    private bool _revive = true;
    /// <summary>Воскрешать погибших участников пати.</summary>
    public bool Revive { get => _revive; set => Set(ref _revive, value); }
}

/// <summary>Строка лечения: скилл <see cref="SkillId"/> — участнику пати, у кого HP ниже <see cref="Below"/> %.</summary>
public sealed class HealRow
{
    public int SkillId { get; set; }

    /// <summary>Название скилла, запомненное при выборе: для окна и лога, когда перс не в игре.</summary>
    public string SkillName { get; set; } = "";

    /// <summary>Порог: лечить того, у кого HP ниже стольких процентов.</summary>
    public int Below { get; set; } = 70;

    /// <summary>Выключенная строка пропускается.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>«Воодушевление» — по запомненному названию; названия нет — «скилл 115».</summary>
    [Newtonsoft.Json.JsonIgnore]
    public string Title => SkillName.Length > 0 ? $"«{SkillName}»" : $"скилл {SkillId}";

    /// <summary>Без пустых строк, порог — 1…100.</summary>
    public static List<HealRow> Clean(IEnumerable<HealRow?>? rows)
        => (rows ?? []).Where(r => r is not null && r.SkillId > 0)
            .Select(r => new HealRow { SkillId = r!.SkillId, SkillName = r.SkillName?.Trim() ?? "", Below = Math.Max(1, Math.Min(100, r.Below)), Enabled = r.Enabled })
            .ToList();
}

/// <summary>
/// Бафы на себе и на пати: бот смотрит значки и накладывает, чего нет (<see cref="Brain.PartyBuffs"/>). Строки — по одной на скилл.
/// </summary>
public sealed class BuffSettings : SettingsPart
{
    private bool _enabled;
    /// <summary>Держать бафы строками <see cref="Rows"/>.</summary>
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private bool _inCombat;
    /// <summary>Бафать и в бою (подход к мобу и каст боя не прерываются); нет — ждать конца боя.</summary>
    public bool InCombat { get => _inCombat; set => Set(ref _inCombat, value); }

    private int _manaFloor = 20;
    /// <summary>Не бафать, когда MP ниже стольких процентов.</summary>
    public int ManaFloor { get => _manaFloor; set => Set(ref _manaFloor, value); }

    private int _partyRadius = 25;
    /// <summary>Кто из пати «рядом»: не дальше стольких метров от персонажа (с высотой). Одно на все бафы.</summary>
    public int PartyRadius { get => _partyRadius; set => Set(ref _partyRadius, value); }

    private List<BuffRow> _rows = [];
    public List<BuffRow> Rows { get => _rows; set => Set(ref _rows, value); }
}

/// <summary>Кому баф. Названия — в файле настроек: не переименовывать.</summary>
public enum BuffWhere
{
    /// <summary>Только себе.</summary>
    Self,
    /// <summary>Скилл по области: один каст — себе и всем рядом.</summary>
    Party,
    /// <summary>Скилл на цель: по касту себе и каждому рядом.</summary>
    Each,
}

/// <summary>Строка бафа: скилл <see cref="SkillId"/>, по значку <see cref="Buff"/> видно, что баф есть.</summary>
public sealed class BuffRow
{
    public int SkillId { get; set; }

    /// <summary>Название скилла, запомненное при выборе: для окна и лога, когда перс не в игре.</summary>
    public string SkillName { get; set; } = "";

    /// <summary>Номер значка бафа; 0 — не знаем: бот кастует раз на себя и запоминает новый значок.</summary>
    public int Buff { get; set; }
    public string BuffName { get; set; } = "";

    public BuffWhere Where { get; set; }

    /// <summary>Выключенная строка пропускается.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>«Аура стали» — по запомненному названию; названия нет — «скилл 115».</summary>
    [Newtonsoft.Json.JsonIgnore]
    public string Title => SkillName.Length > 0 ? $"«{SkillName}»" : $"скилл {SkillId}";

    public BuffRow Copy() => (BuffRow)MemberwiseClone();

    /// <summary>Без пустых строк и повторов скилла (остаётся первая).</summary>
    public static List<BuffRow> Clean(IEnumerable<BuffRow?>? rows)
        => (rows ?? []).Where(r => r is not null && r.SkillId > 0).GroupBy(r => r!.SkillId).Select(g => g.First()!.Copy())
            .Select(r =>
            {
                (r.SkillName, r.BuffName, r.Buff) = (r.SkillName?.Trim() ?? "", r.BuffName?.Trim() ?? "", Math.Max(0, r.Buff));
                r.Where = Enum.IsDefined(typeof(BuffWhere), r.Where) ? r.Where : BuffWhere.Self;
                return r;
            }).ToList();
}

public sealed class PotionSettings : SettingsPart
{
    private bool _useHp = true;
    /// <summary>Пить банки HP.</summary>
    public bool UseHp { get => _useHp; set => Set(ref _useHp, value); }

    private int _hpPercent = 80;
    /// <summary>Пить банку HP, когда HP ниже этого процента.</summary>
    public int HpPercent { get => _hpPercent; set => Set(ref _hpPercent, value); }

    private string _hpPotion = "";
    /// <summary>Какую банку HP пить — название; пусто — «Авто»: самую слабую подходящую по уровню.</summary>
    public string HpPotion { get => _hpPotion; set => Set(ref _hpPotion, value); }

    private bool _useMp = true;
    /// <summary>Пить банки MP.</summary>
    public bool UseMp { get => _useMp; set => Set(ref _useMp, value); }

    private int _mpPercent = 30;
    /// <summary>Пить банку MP, когда MP ниже этого процента (как у HP). Старое «mpBelow» в единицах не читаем.</summary>
    public int MpPercent { get => _mpPercent; set => Set(ref _mpPercent, value); }

    private string _mpPotion = "";
    /// <summary>Какую банку MP пить — название; пусто — «Авто», как у <see cref="HpPotion"/>.</summary>
    public string MpPotion { get => _mpPotion; set => Set(ref _mpPotion, value); }

    private int _keepHp;
    /// <summary>Сколько банок HP держать в сумке: меньше — докупить у торговца; 0 — не покупать.</summary>
    public int KeepHp { get => _keepHp; set => Set(ref _keepHp, value); }

    private int _keepMp;
    /// <summary>Сколько банок MP держать в сумке, как <see cref="KeepHp"/>.</summary>
    public int KeepMp { get => _keepMp; set => Set(ref _keepMp, value); }
}

/// <summary>Как сравнивать HP или MP с порогом медитации.</summary>
public enum MeditationCompare
{
    /// <summary>Меньше порога.</summary>
    Below,
    /// <summary>Меньше или равно.</summary>
    AtMost,
    /// <summary>Больше порога.</summary>
    Above,
    /// <summary>Больше или равно.</summary>
    AtLeast,
}

/// <summary>
/// Медитация: сесть, когда нет боя и HP или MP (или оба) по порогу, и встать, когда все включённые восстановились до
/// своих порогов «вставать при» (<see cref="StandHpPercent"/>, <see cref="StandMpPercent"/>).
/// </summary>
public sealed class MeditationSettings : SettingsPart
{
    private bool _enabled;
    /// <summary>Медитировать.</summary>
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private bool _useHp = true;
    /// <summary>Условие по HP.</summary>
    public bool UseHp { get => _useHp; set => Set(ref _useHp, value); }

    private MeditationCompare _hpCompare = MeditationCompare.Below;
    public MeditationCompare HpCompare { get => _hpCompare; set => Set(ref _hpCompare, value); }

    private int _hpPercent = 50;
    /// <summary>Порог HP, %.</summary>
    public int HpPercent { get => _hpPercent; set => Set(ref _hpPercent, value); }

    private bool _useMp = true;
    /// <summary>Условие по MP.</summary>
    public bool UseMp { get => _useMp; set => Set(ref _useMp, value); }

    private MeditationCompare _mpCompare = MeditationCompare.Below;
    public MeditationCompare MpCompare { get => _mpCompare; set => Set(ref _mpCompare, value); }

    private int _mpPercent = 40;
    /// <summary>Порог MP, %.</summary>
    public int MpPercent { get => _mpPercent; set => Set(ref _mpPercent, value); }

    private bool _requireBoth;
    /// <summary>Садиться, только когда выполнены оба включённых условия; false — любое.</summary>
    public bool RequireBoth { get => _requireBoth; set => Set(ref _requireBoth, value); }

    private int _standHpPercent = 95;
    /// <summary>Вставать, когда HP поднялось до этого процента (если условие по HP включено).</summary>
    public int StandHpPercent { get => _standHpPercent; set => Set(ref _standHpPercent, value); }

    private int _standMpPercent = 95;
    /// <summary>Вставать, когда MP поднялось до этого процента (если условие по MP включено).</summary>
    public int StandMpPercent { get => _standMpPercent; set => Set(ref _standMpPercent, value); }

    private string _point = "";
    /// <summary>
    /// Где медитировать — название точки из <see cref="Points"/>; пусто (или точки нет) — «Здесь»: в воздухе сесть на землю под
    /// собой, на земле — на месте.
    /// </summary>
    public string Point { get => _point; set => Set(ref _point, value); }

    private List<FarmPoint> _points = [];
    /// <summary>Точки медитации — свои, не точки фарма.</summary>
    public List<FarmPoint> Points { get => _points; set => Set(ref _points, value); }

    private float _flightHeight = 23;
    /// <summary>На какой высоте лететь к точке медитации и обратно на фарм — как в игре (в памяти — в 10 раз больше).</summary>
    public float FlightHeight { get => _flightHeight; set => Set(ref _flightHeight, value); }

    /// <summary>Точка медитации; null — «Здесь».</summary>
    public FarmPoint? FindPoint()
        => Point.Length == 0 ? null : Points.FirstOrDefault(p => string.Equals(p.Name, Point, StringComparison.OrdinalIgnoreCase));
}

public sealed class PetSettings : SettingsPart
{
    private bool _enabled = true;
    /// <summary>Пользоваться петом. Выключено или пета нет (не друид) — всё про пета пропускается.</summary>
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private int _cage = 1;
    /// <summary>Клетка 1..N — если сервер не говорит, где питомец живёт (иначе — <see cref="GroundPet"/>/<see cref="AirPet"/>).</summary>
    public int Cage { get => _cage; set => Set(ref _cage, value); }

    private string _groundPet = "";
    /// <summary>Кого звать на земле — название питомца; пусто — первого, кто живёт на земле.</summary>
    public string GroundPet { get => _groundPet; set => Set(ref _groundPet, value); }

    private string _airPet = "";
    /// <summary>Кого звать в воздухе (персонаж летит) — название питомца; пусто — первого, кто летает.</summary>
    public string AirPet { get => _airPet; set => Set(ref _airPet, value); }

    private string _waterPet = "";
    /// <summary>Кого звать в воде — название питомца; пусто — первого, кто живёт в воде.</summary>
    public string WaterPet { get => _waterPet; set => Set(ref _waterPet, value); }

    private bool _onlyForFight;
    /// <summary>
    /// Пет только на время боя: напали (или бот начал бой) — призвать, боя нет минуту — отозвать. Отозванного не
    /// кормим. Для обхода ресурсов: пет не ест между боями.
    /// </summary>
    public bool OnlyForFight { get => _onlyForFight; set => Set(ref _onlyForFight, value); }

    private int _healPercent = 70;
    /// <summary>Лечить пета, когда его HP ниже этого процента.</summary>
    public int HealPercent { get => _healPercent; set => Set(ref _healPercent, value); }

    private bool _feed = true;
    /// <summary>Кормить голодного пета. Выключено — не кормим совсем.</summary>
    public bool Feed { get => _feed; set => Set(ref _feed, value); }

    private string _food = "";
    /// <summary>
    /// Чем кормить — название корма; пусто — любым. Выбранного нет в сумке или пет его не ест — любым другим, сначала самым
    /// простым (меньше верности).
    /// </summary>
    public string Food { get => _food; set => Set(ref _food, value); }

    private bool _useSkills;
    /// <summary>Жать скиллы пета по строкам <see cref="Skills"/> (<see cref="Brain.PetSkillBehavior"/>).</summary>
    public bool UseSkills { get => _useSkills; set => Set(ref _useSkills, value); }

    private List<ComboRow> _skills = [];
    /// <summary>
    /// Скиллы пета: строки как у связки — скилл пета, условия, как часто; жмётся первая подходящая. Скилла нет у призванного
    /// пета — строка пропускается: так одни строки годятся для разных петов.
    /// </summary>
    public List<ComboRow> Skills { get => _skills; set => Set(ref _skills, value); }
}

/// <summary>
/// Слив опыта (режим «Бить мобов»): не качаться выше <see cref="MaxLevel"/>. На этом уровне при опыте от
/// <see cref="StartPercent"/> % бот собирает на себя мобов, умирает, встаёт в ближнем городе и прилетает обратно — пока опыт
/// не станет не больше <see cref="TargetPercent"/> %. Как — <see cref="Brain.ExpDrainBehavior"/>.
/// </summary>
public sealed class ExpDrainSettings : SettingsPart
{
    private bool _enabled;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private int _maxLevel = 30;
    /// <summary>Выше этого уровня не качаться: на нём и сливаем.</summary>
    public int MaxLevel { get => _maxLevel; set => Set(ref _maxLevel, value); }

    private int _startPercent = 80;
    /// <summary>Начинать слив, когда опыта столько процентов от нужного до уровня.</summary>
    public int StartPercent { get => _startPercent; set => Set(ref _startPercent, value); }

    private int _targetPercent = 10;
    /// <summary>Сливать, пока опыта больше этого процента.</summary>
    public int TargetPercent { get => _targetPercent; set => Set(ref _targetPercent, value); }

    private int _mobs = 5;
    /// <summary>Сколько мобов собрать на себя (по одному выстрелу в каждого): амулет восстанавливает HP, один моб не убьёт.</summary>
    public int Mobs { get => _mobs; set => Set(ref _mobs, value); }

    private float? _firstFlightHeight;
    /// <summary>
    /// На какой высоте лететь к месту слива из города у фарма (умерли на месте фарма: первая смерть слива; точки для смертей нет —
    /// каждый раз) — как в игре. В файле от прошлых версий поля нет — как <see cref="FlightHeight"/>.
    /// </summary>
    public float FirstFlightHeight { get => _firstFlightHeight ?? _flightHeight; set => Set(ref _firstFlightHeight, value); }

    private float _flightHeight = 23;
    /// <summary>
    /// На какой высоте лететь к месту слива из города у точки для смертей (умерли там — основной круг слива) — как в игре (в памяти —
    /// в 10 раз больше): выше домов, деревьев и гор по пути.
    /// </summary>
    public float FlightHeight { get => _flightHeight; set => Set(ref _flightHeight, value); }

    private float? _farmFlightHeight;
    /// <summary>
    /// На какой высоте лететь из города на место фарма после слива (слили или слив бросили) — как в игре. В файле от прошлых
    /// версий поля нет — как <see cref="FlightHeight"/>.
    /// </summary>
    public float FarmFlightHeight { get => _farmFlightHeight ?? _flightHeight; set => Set(ref _farmFlightHeight, value); }

    private string _deathPoint = "";
    /// <summary>
    /// Где умирать — название точки из <see cref="DeathPoints"/>; пусто (или точки нет) — на месте фарма. Первая смерть —
    /// всё равно там, где фармим (уже на месте), сюда летим со второй; слили — летим на место фарма.
    /// </summary>
    public string DeathPoint { get => _deathPoint; set => Set(ref _deathPoint, value); }

    private List<FarmPoint> _deathPoints = [];
    /// <summary>Точки для смертей — свои, не точки фарма (<see cref="TargetSettings.FarmPoints"/>).</summary>
    public List<FarmPoint> DeathPoints { get => _deathPoints; set => Set(ref _deathPoints, value); }

    private List<string> _deathMobNames = [];
    /// <summary>От каких мобов умирать в точке для смертей; пусто — от любых. На месте фарма — всегда от любых.</summary>
    public List<string> DeathMobNames { get => _deathMobNames; set => Set(ref _deathMobNames, value); }

    /// <summary>Точка для смертей; null — умирать на месте фарма.</summary>
    public FarmPoint? FindDeathPoint()
        => DeathPoint.Length == 0 ? null : DeathPoints.FirstOrDefault(p => string.Equals(p.Name, DeathPoint, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Ремонт надетого (режим «Бить мобов»): самая поношенная вещь ниже <see cref="BelowPercent"/> % прочности — починить всё у
/// <see cref="Npc"/> (долететь, поговорить, «Починить всё», обратно на фарм) или из сумки (<see cref="FromBag"/>). Как —
/// <see cref="Brain.RepairBehavior"/>.
/// </summary>
public sealed class RepairSettings : SettingsPart
{
    private bool _enabled;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private int _belowPercent = 5;
    /// <summary>Чинить, когда прочность какой-нибудь надетой вещи ниже этого процента (вещи «не чинится» не в счёт).</summary>
    public int BelowPercent { get => _belowPercent; set => Set(ref _belowPercent, value); }

    private bool _fromBag;
    /// <summary>Чинить в лавке из сумки, без NPC: только где сервер это умеет (<see cref="Profiles.Capability.RemoteRepair"/>).</summary>
    public bool FromBag { get => _fromBag; set => Set(ref _fromBag, value); }

    private RepairNpc? _npc;
    /// <summary>У кого чинить: NPC, которого выбрали, стоя рядом с ним; null — не выбран.</summary>
    public RepairNpc? Npc { get => _npc; set => Set(ref _npc, value); }

    private float _flightHeight = 23;
    /// <summary>На какой высоте лететь к NPC и обратно на фарм — как в игре (в памяти — в 10 раз больше).</summary>
    public float FlightHeight { get => _flightHeight; set => Set(ref _flightHeight, value); }
}

/// <summary>
/// NPC для ремонта: имя, вид (tid; 0 — сервер не показывает, как 1.3.6) и где стоял, когда выбрали. На месте ищем по виду, если
/// он известен, иначе по имени.
/// </summary>
public sealed class RepairNpc
{
    public int Tid { get; set; }
    public string Name { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float Height { get; set; }

    [JsonIgnore]
    public Position Position => new(X, Height, Y);

    /// <summary>Это он: тот же вид (оба известны) или то же имя.</summary>
    public bool Is(NpcInfo npc)
        => Tid != 0 && npc.Tid != 0 ? npc.Tid == Tid : string.Equals(npc.Name?.Trim(), Name.Trim(), StringComparison.CurrentCultureIgnoreCase);

    public static RepairNpc At(int tid, string name, Position p) => new() { Tid = tid, Name = name, X = p.X, Y = p.Y, Height = p.Height };
}

/// <summary>Подбирать ли предмет с земли — единственное место, где это решается.</summary>
public static class LootFilter
{
    /// <param name="group">Группа лута предмета («Оружие», «Предметы ДК»): в списке может стоять она вместо названия.</param>
    public static bool Allows(LootSettings loot, GroundItemKind kind, string? name, string? group = null)
    {
        // Ресурс копается, а не подбирается — подбором никогда (см. AllowsGather)
        if (kind == GroundItemKind.Resource)
            return false;
        // Монеты — только галкой «Монеты»: список лута — про предметы (в «только из списка» монеты не пропадают)
        if (kind == GroundItemKind.Money)
            return loot.PickMoney;
        if (kind == GroundItemKind.Item && !loot.PickItems)
            return false;

        return ByList(loot.ListMode, loot.ItemNames, name, group);
    }

    public static bool Allows(LootSettings loot, GroundItem item) => Allows(loot, item.Kind, item.Name, item.Group);

    /// <summary>
    /// Убрать ли предмет сумки в банк: «Убирать в банк» включено, и предмет (название или группа) в его списке. <paramref name="keep"/> —
    /// что не трогать никогда (камни подготовленных квестов, <see cref="Brain.QuestGuide.Kept"/>).
    /// </summary>
    public static bool Stashes(LootSettings loot, InventoryItem item, IReadOnlyCollection<uint>? keep = null)
        => loot.StashToBank && Listed(loot.StashNames, item.Name, item.Group) && keep?.Contains(item.Tid) != true;

    /// <summary>
    /// Продать ли предмет сумки: он (название или группа) в списке «Продавать», не в списке «Убирать в банк» (сначала банк — даже
    /// если банк выключен), не банка и не корм. Ценное и не хуже надетого отсекает продажа справочником (<see cref="Brain.SellBehavior.Why"/>).
    /// </summary>
    public static bool Sells(LootSettings loot, InventoryItem item, IReadOnlyCollection<uint>? keep = null)
        => Listed(loot.SellNames, item.Name, item.Group) && !Listed(loot.StashNames, item.Name, item.Group) && item.Potion is null && item.FoodLoyalty is null
           && keep?.Contains(item.Tid) != true;

    /// <summary>Копать ли ресурс в радиусе фарма: «Копать ресурсы» включено, и список ресурсов разрешает (подбор лута ни при чём).</summary>
    public static bool AllowsGather(LootSettings loot, string? name)
        => loot.PickResources && ByList(loot.ResourceMode, loot.ResourceNames, name);

    /// <summary>
    /// Копать ли «нересурс» (квестовый, особый): «Копать ресурсы» включено, и название явно в списке ресурсов — в режимах «все»
    /// и «только из списка». «Кроме списка» значит «эти не трогать».
    /// </summary>
    public static bool ListsForGather(LootSettings loot, string? name)
        => loot.PickResources && NamedExplicitly(loot.ResourceMode, loot.ResourceNames, name);

    /// <summary>
    /// Пропускает ли список: «все» — всех, «только» — названных, «кроме» — всех, кроме названных. Названо — само название
    /// или группа предмета (<paramref name="group"/>).
    /// </summary>
    public static bool ByList(LootListMode mode, IReadOnlyCollection<string> names, string? name, string? group = null)
        => mode switch
        {
            LootListMode.OnlyListed => Listed(names, name, group),
            LootListMode.ExceptListed => !Listed(names, name, group),
            _ => true,
        };

    private static bool Listed(IReadOnlyCollection<string> names, string? name, string? group)
        => MobNameFilter.Contains(names, name) || MobNameFilter.Contains(names, group);

    /// <summary>Название явно выбрано (в режимах «все» и «только»); «кроме списка» — значит «не трогать».</summary>
    public static bool NamedExplicitly(LootListMode mode, IReadOnlyCollection<string> names, string? name)
        => mode != LootListMode.ExceptListed && MobNameFilter.Contains(names, name);
}

/// <summary>Сравнение названий (мобов, предметов): без учёта регистра и пробелов по краям.</summary>
public static class MobNameFilter
{
    public static List<string> Clean(IEnumerable<string>? names)
        => (names ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Можно ли нападать на моба с таким названием при этих настройках. «Только из списка» с пустым списком — никого:
    /// новые цели бот не выбирает, бьёт только напавших (их список не касается).
    /// </summary>
    public static bool Allows(TargetSettings target, string? mobName)
        => !target.UseMobList || Contains(target.MobNames, mobName);

    /// <summary>«Только из списка», а список пуст — новых целей нет.</summary>
    public static bool ListIsEmpty(TargetSettings target) => target.UseMobList && target.MobNames.Count == 0;

    public static bool Contains(IEnumerable<string> names, string? name)
    {
        var trimmed = name?.Trim() ?? "";
        return trimmed.Length > 0 && names.Any(n => string.Equals(n.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
