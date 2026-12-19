using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Notes.Core.World;

namespace Notes.Core.Travel;

/// <summary>Что водителю нужно от сетки вокруг перса (<see cref="NavMap"/>; в тестах — подделка). Ответы — задачами, водитель не ждёт.</summary>
public interface IDriveMap
{
    Task<NavRoute> FindPath(Position from, Position to, NavCosts? costs = null);

    /// <summary>
    /// Цена пути от точки через точки пути по сетке, как она сейчас; null — непроходим (<see cref="NavMap.RouteCost(Position, IReadOnlyList{NavPoint}, NavCosts?)"/>).
    /// Точки — с видом отрезка: отрезок-переход считается ценой перехода, а не лучом по сетке.
    /// </summary>
    Task<float?> RouteCost(Position from, IReadOnlyList<NavPoint> points, NavCosts? costs = null);

    /// <summary>Место застревания — запрет на срок; поиск, спрошенный после, его обходит.</summary>
    Task AddStuck(Position at, float radius, TimeSpan life);

    /// <summary>Переход, на котором промахнулись (с этими концами), — запрет на срок: поиск и цена остатка пути его не пускают.</summary>
    Task BanLink(Position from, Position to, TimeSpan life);

    void SetNpcs(IEnumerable<NavNpc> npcs);

    void SetMobs(IEnumerable<NavMob> mobs, float margin);

    /// <summary>Квадрат у точки и построена ли там сетка — по складу, без загрузки в память; null — за краем карты.</summary>
    (int Quad, bool Built)? Stored(float x, float y);

    /// <summary>Подгрузить место у точки заранее (не ждать ответа).</summary>
    void Want(Position at);

    /// <summary>Версия сетки: растёт при любой её перемене (кусок загрузился или перестроился, препятствие, запрет перехода).</summary>
    int Version { get; }
}

public enum DriveStatus
{
    /// <summary>Идёт по пути сетки.</summary>
    Walking,

    /// <summary>Идёт напрямик к цели: квадрат не построен, начало вне сетки или сетка не загрузилась за 10 с.</summary>
    Direct,

    /// <summary>Ищет первый путь или ждёт загрузки сетки (стоит, не идёт напрямик — урок 05.12: холодный кеш, взлёт +116 м).</summary>
    Waiting,

    /// <summary>Переход: прыжок или спуск с края (<see cref="JumpStep"/>).</summary>
    Link,

    Arrived,
    Failed,

    /// <summary>Остановлен снаружи.</summary>
    Stopped,
}

public enum DriveMove
{
    /// <summary>Бежать в точку («напрямик», как клик по земле).</summary>
    Run,

    /// <summary>Плыть в точку с её высотой (в игре — «лететь в точку»: обычный ход в воде держит глубину).</summary>
    Swim,

    /// <summary>Стоять: бежать в своё место (иначе перс добегает до последней посланной точки).</summary>
    Stand,

    /// <summary>Лететь в точку с её высотой; в своё место — зависнуть.</summary>
    Fly,

    /// <summary>Взлететь («Полёт»).</summary>
    TakeOff,

    /// <summary>Сесть («Полёт» в воздухе: слезть с полётника, дальше падает до земли).</summary>
    Land,

    /// <summary>Прыжок («Пробел»; в воздухе — второй). Бег к месту — отдельной командой после отрыва: вместе с прыжком игра её не берёт.</summary>
    Jump,
}

/// <summary>Команда игре. Команда живёт в игре, пока её не заменят: водитель шлёт её только при смене.</summary>
public readonly record struct DriveCommand(DriveMove Move, Position To);

/// <summary>
/// Перс для водителя: ноги и «плывёт» из памяти (null — флага на сервере нет: по файлам), скорости бега, плавания и полёта с бафами
/// (null — не прочитаны: цены по умолчанию), летит ли (null — поле не найдено для сервера) и есть ли полётник. Прыжки: сколько раз
/// прыгнул, пока в воздухе (0 — на земле, 1, 2 — двойной), и скорость вверх, м/с (минус — падает); null — поле не найдено.
/// </summary>
public readonly record struct DriveHost(Position At, bool? InWater = null, float? Run = null, float? Swim = null, bool? Flying = null,
    bool? HasFlyer = null, float? Fly = null, int? Jumps = null, float? RiseSpeed = null);

/// <summary>Как идти.</summary>
public sealed record DriveOptions
{
    /// <summary>Дошёл: по горизонтали не дальше, м; по высоте — на этаже цели (не дальше max(1 м, допуск)), в воде — не сверяем.</summary>
    public float Tolerance { get; init; } = 1;

    /// <summary>К чему идём — для лога, окна и картинки.</summary>
    public string What { get; init; } = "";

    /// <summary>Не дошёл за это время — «не дойти»; null — без предела.</summary>
    public TimeSpan? Limit { get; init; }

    /// <summary>Обходить агр мобов (<see cref="Driver"/> ставит их препятствиями с запасом <see cref="AggroMargin"/> + 2 м).</summary>
    public bool AvoidAggro { get; init; }

    public float AggroMargin { get; init; }

    public NavCosts? Costs { get; init; }

    /// <summary>Лететь (<see cref="AirDrive"/>): цены полёта, высота перелёта; null — по земле.</summary>
    public AirCosts? Air { get; init; }

    /// <summary>
    /// В воздухе: у цели сесть (после остановки, на сушу и вне агра: иначе — на ближайшую такую в 40 м); иначе — зависнуть. Уже на
    /// земле у цели — «дошёл» без взлёта (сесть здесь).
    /// </summary>
    public bool Land { get; init; }

    /// <summary>
    /// Сесть не у сторожа цели (моб, чей агр накрывает цель): в стороне, вне его агра — поход кончится там, не у цели. Только для
    /// тех, кто после такой посадки не шлёт новый поход к той же цели (иначе взлёт и посадка по кругу).
    /// </summary>
    public bool LandAwayFromGuard { get; init; }

    /// <summary>
    /// Подойти на дальность к цели (объекту), м, по прямой с высотой (<see cref="Travel.Reach"/>): пешком — к месту на дальности на
    /// её этаже, в полёте — к самой цели; «дошёл» — в дальности. null — к самой точке с допуском <see cref="Tolerance"/>.
    /// </summary>
    public float? Reach { get; init; }

    /// <summary>К чему идём, если цель — место рядом с ним (встать у NPC): мобы у него — не помеха пути.</summary>
    public Position? Near { get; init; }

    /// <summary>У цели — «стоять» и ждать покоя: сдвиг меньше 0,05 м за шаг 3 шага подряд или 2 с; потом «дошёл».</summary>
    public bool Settle { get; init; }

    /// <summary>
    /// Кончить в воде на высоте цели (точка «в воде»): плыть к ней («плыть в точку» с её высотой), с полёта — слезть над ней и
    /// нырнуть; «дошёл» — по прямой с высотой ближе 2 м.
    /// </summary>
    public bool Dive { get; init; }

    /// <summary>
    /// Точки подхода по порядку (вход на мост, проход в стене): к каждой, потом к цели (<see cref="ViaDrive"/>); недостижимая — мимо.
    /// null — сразу к цели.
    /// </summary>
    public IReadOnlyList<Position>? Via { get; init; }
}

/// <summary>Снимок водителя: что видят поведения (статус, почему, к чему идём, точки пути и номер следующей).</summary>
public sealed record DriveState(DriveStatus Status, string Reason, Position Goal, string What, IReadOnlyList<NavPoint> Points, int Next, int Stuck)
{
    public static readonly DriveState Idle = new(DriveStatus.Stopped, "", default, "", [], 0, 0);

    public bool Done => Status is DriveStatus.Arrived or DriveStatus.Failed or DriveStatus.Stopped;

    /// <summary>Номер похода у <see cref="Driver"/> (<see cref="IDriver.Go"/>); 0 — походов не было.</summary>
    public int Trip { get; init; }

    /// <summary>К чему идём, если цель — место рядом с ним (<see cref="DriveOptions.Near"/>): для препятствий (<see cref="DriveWorldOf"/>).</summary>
    public Position? Near { get; init; }
}

/// <summary>Шаг водителя: команда (null — старая ещё в силе), строки в лог, квадрат, который попросить построить.</summary>
public sealed record DriveStep(DriveCommand? Command, IReadOnlyList<string> Log, int? Build)
{
    public static readonly DriveStep None = new(null, [], null);
}

/// <summary>
/// Ведение по земле — чистая логика без потоков и без игры: <see cref="Tick"/> раз в 0,1 с (свой цикл — <see cref="Driver"/>).
/// Путь просит у сетки и не ждёт ответа: задачу проверяет в следующих шагах. Время — только из <c>now</c>.
/// <para>
/// Путь от перса заново раз в 0,5 с; новый заменяет старый, только если остаток старого непроходим или новый дешевле на секунду
/// бега и на 10 %. Бег — к ближайшему повороту дальше 0,45 м; за 1 м до поворота, если следующая точка видна напрямую, — сразу к
/// ней. Этаж: ноги дальше 1 м от пола пути — путь заново. Застрял (стоит 1,5 с или 2,5 с не ближе к точке) — место впереди
/// запрещается на минуту, путь в обход; больше 8 раз подряд (30 м пути от места — счёт заново) — «не дойти». Цель занята или
/// недостижима — дошёл до ближайшего места, ближе нельзя: «дошёл» с причиной, если до цели от него не дальше 5 м (иначе «не
/// дойти»). Цель дальше 200 м — участками (шли к самой цели — назад к участкам с 230 м): путь к точке на прямой к цели по
/// построенному, у неё — следующий; квадраты впереди по прямой строятся заранее. Конец — «стоять» (последний бег уже к месту у
/// цели — нет: игра встанет там сама).
/// </para>
/// <para>
/// Переход (точка пути с видом перехода, следующая — его конец): у начала — шаг <see cref="JumpStep"/>; на время перехода нет
/// застревания, «не на этаже» и нового пути (у начала ближе 2 м — только вынужденный). Сел у места — путь заново оттуда, где перс;
/// промах (сел дальше 3 м или не на этаже места, не оторвался, упёрся до края, плывёт у начала) — этот переход запрещён в сетке на
/// минуту, путь заново; второй промах прыжка — дальше без прыжков.
/// </para>
/// <para>
/// Срыв (выпрямленный путь жмётся к краю проходимого, а за краем обрыв): шёл по пути — и за несколько секунд оказался на 4 м ниже
/// вне перехода — место, откуда сорвался, запрещается в сетке на 10 мин (круг шире застревания), путь в обход; больше 3 срывов за
/// поход — «не дойти» (иначе круг «сорвался — путь тот же — снова сорвался» до предела похода).
/// </para>
/// </summary>
public sealed class GroundDrive : IDrive
{
    public static readonly TimeSpan Replan = TimeSpan.FromSeconds(0.5);
    // Точка пройдена ближе этого по горизонтали: на углах путь у стен и бортиков (допуск 1 м — упирался в бортик у пандуса), м
    public const float TurnTolerance = 0.45f;
    // За столько до поворота — к следующей точке, если она видна (игра пропускает команду, данную сразу после прихода в точку), м
    public const float Lookahead = 1f;
    // Этаж: ноги не дальше этого от пола пути (пандус 28° — до 0,3; уступ 0,6 — тот же этаж; плита — от 1,4), м
    public const float FloorGap = 1f;
    // Плывёт на столько ниже поверхности (замер 03.12, 1.4.6), м
    public const float SwimBelow = 1.4f;
    // Самая большая глубина плавания: у самого рослого перса (у остальных — от SwimBelow до неё), м
    public const float SwimBelowMax = 1.75f;
    // Без флага памяти: вода над ногами глубже этого — плывёт, м
    private const float SwimDepth = 1f;
    // Плывёт к берегу на своей глубине, пока точка на суше или мели дальше этого, м
    private const float ShoreReach = 3f;
    // Застрял: сдвиг меньше StillMove (3D: сход с плиты — ход) за StandStill или не ближе к точке на Closer за NoCloser (сервер
    // откидывает назад сквозь Камень грёз)
    public static readonly TimeSpan StandStill = TimeSpan.FromSeconds(1.5), NoCloser = TimeSpan.FromSeconds(2.5);
    private const float StillMove = 0.3f, Closer = 0.3f;
    // Место застревания: круг в StuckAhead м впереди (перс радиуса 0,6 уже в нём — может только выйти), на StuckLife
    private const float StuckAhead = 1.2f, StuckRadius = 0.7f;
    public static readonly TimeSpan StuckLife = TimeSpan.FromSeconds(60);
    public const int MaxStuck = 8;
    // Счёт застреваний — подряд, а не за поход: прошёл от места последнего застревания столько по прямой — счёт с нуля (место
    // обойдено удачно). Больше круга запрета (StuckRadius) и обхода у стены, но меньше десяти секунд бега; общий для земли и воздуха, м
    public const float StuckForget = 30f;
    public static readonly TimeSpan NoMeshLogEvery = TimeSpan.FromSeconds(30), LoadingWait = TimeSpan.FromSeconds(10);
    // Сошёл с этажа — путь заново не чаще этого (падает с плиты — несколько шагов подряд)
    private static readonly TimeSpan FloorReplanEvery = TimeSpan.FromSeconds(1);
    // Конец пути не у цели (поиск не уложился в предел, этаж) — путь заново оттуда, не больше раз; новый путь должен вести ближе к
    // цели хотя бы на RestartProgress м
    public const int MaxRestarts = 3;
    private const float RestartProgress = 1f;
    // Та же команда — ближе этого к посланной, м
    private const float SameCommand = 0.3f;
    // Новый путь заменяет годный старый, только если дешевле на секунду бега и на 10 % (иначе у цели перс петлял между почти равными)
    private const float BetterBy = NavCosts.RunSpeed, BetterShare = 0.1f;
    // «Рядовой» новый путь (все точки в стольких м от старого) — без строки в лог
    private const float SameRoute = 3f;
    // Ответ «цель недостижима, ближайшее место N» не спрашивается заново, пока версия сетки та же, перс идёт по пути (не дальше OffRoute
    // от него) и прошло меньше NearestKeep: сам по себе ответ не меняется, а полный перебор сетки — до 300 мс на каждые 0,5 с. Срок —
    // для перемен, которых версия не видит (запрет перехода истёк)
    private static readonly TimeSpan NearestKeep = TimeSpan.FromSeconds(5);
    private const float OffRoute = 3f;
    // Цель недостижима, путь — до ближайшего места: «дошёл», только если оно не дальше этого от цели (3D), м; допуск похода и дальность
    // подхода больше — они. Дальше — «не дойти»: иначе поход к двери за закрытым проходом (свой запретный столб) кончался «дошёл» в сотне метров
    private const float NearestArrive = 5f;
    // Дальняя цель — участками: точка участка на прямой к цели не дальше LegLength (в памяти — квадраты у перса и у точки), по
    // построенному (проверка через LegStep); ближе LegNear к ней — следующий участок
    public const float LegLength = 200f;
    private const float LegStep = 16f, LegNear = 50f;
    // Идём к самой цели — назад к участкам только дальше LegLength + LegBack (обход по дуге около 200 м от цели иначе переключал бы
    // «участок ↔ цель» туда-сюда: новый путь на каждое, а пустые участки доводили до «не приближают»), м
    private const float LegBack = 30f;
    // Участок не приблизил к цели хотя бы на LegProgress — «пустой»; больше MaxIdleLegs подряд — «не дойти»
    private const float LegProgress = 25f;
    private const int MaxIdleLegs = 3;
    // Путь к точке участка длиннее прямой до неё в DetourRatio раз и на DetourMin м (точка на плато, за ущельем: 2,5 км ради цели в
    // 700 м) — раз на участок пробуем другие: саму цель (не дальше DetourGoal, глубоким поиском — обычный в ущелье не уложится) и точки
    // участка левее и правее прямой (DetourAngles, обычным). Годится вариант, что доходит до своей точки и приближает к цели хотя бы на
    // LegProgress (вбок вдоль стены — нет: такие участки «пустые», после MaxIdleLegs — «не дойти»). Мерило — длина пути + прямая от его
    // конца до цели; другой — только если короче DetourGain от нынешнего
    private const float DetourRatio = 2.5f, DetourMin = 150f, DetourGoal = 1000f, DetourGain = 0.75f;
    private static readonly float[] DetourAngles = [45, -45, 90, -90];
    // Квадраты впереди по прямой к цели (до BuildReach м, через BuildStep) — непостроенный строить заранее, проверка раз в BuildEvery
    private const float BuildReach = 2048f, BuildStep = 32f;
    public static readonly TimeSpan BuildEvery = TimeSpan.FromSeconds(10);
    // На дальность: место встать пройдено ближе этого (до цели тогда не дальше дальности), м
    private const float StandTolerance = 0.5f;
    // Встать и ждать покоя: сдвиг меньше Still за шаг StillTicks шагов подряд, но не дольше SettleMax
    private const float Still = 0.05f;
    private const int StillTicks = 3;
    public static readonly TimeSpan SettleMax = TimeSpan.FromSeconds(2);
    // Конец в воде: «дошёл» по прямой с высотой ближе этого; ближе DiveNear по горизонтали — плыть прямо к цели с её высотой, м
    public const float DiveTolerance = 2f;
    private const float DiveNear = 3f;
    // Переход: у начала ближе LinkHold новый путь не принимается (иначе пересчёт гоняет между местами соседних переходов); подход
    // под углом больше 45° (косинус Turn) на ходу (сдвиг за шаг от Moving) — «стоять» перед прыжком; сел дальше MissFar от места —
    // промах, м; столько промахов — дальше без прыжков
    private const float LinkHold = 2f, Turn = 0.7071f, Moving = 0.1f, MissFar = 3f;
    public const int MaxMisses = 2;
    // Срыв: ниже последнего места на пути на SlipDrop не позже SlipWindow после него и не дальше SlipReach по горизонтали (м). Место
    // срыва — самое высокое место на пути за SlipWindow не дальше SlipEdge от последнего (путь в гору: край; сползал по новому
    // пути от места на склоне — оно ниже края); запрет — круг SlipRadius на SlipLife: обход уводит от края, срок — на повторы
    // похода к той же цели. Больше MaxSlips срывов за поход — «не дойти»
    private const float SlipDrop = 4f, SlipReach = 30f, SlipEdge = 8f, SlipRadius = 3f;
    public static readonly TimeSpan SlipWindow = TimeSpan.FromSeconds(10), SlipLife = TimeSpan.FromMinutes(10);
    public const int MaxSlips = 3;

    private readonly IDriveMap _map;
    private readonly Land _land;
    // Цель (к чему идём, в снимке) и куда ведём путь: она сама или место на дальности от неё
    private Position _aim, _goal;
    private readonly DriveOptions _options;
    // Куда ищем путь сейчас: цель или точка участка
    private Position _leg;
    private bool _legDone, _toGoal;
    // Обход для этого участка уже проверен; к самой цели дальше участка — обход выбрал её или путь к ней уже нашёлся
    private bool _legChecked, _goalDirect;
    // Поиски обхода: для какой точки участка, мерило её пути, кандидаты (точка, сама ли цель, поиск)
    private (Position Leg, float Score, List<(Position At, bool Goal, Task<NavRoute> Route)> Tries)? _detour;
    private float? _legLeft;
    private int _legsIdle;
    private DateTime _buildCheckAt;
    // «Автопуть не работает» сказано — при пути по сетке сказать, что снова работает
    private bool _downLogged;
    private static readonly NavCosts Default = new();
    // Цены шага: из настроек и скоростей перса сейчас (бафы меняют их по ходу)
    private NavCosts _costs = Default;

    private DriveStatus _status = DriveStatus.Waiting;
    private string _reason = "ищу путь";
    private DateTime? _start;
    private NavRoute? _route;
    private int _next;
    private bool _routeEnded;
    private int _restarts;

    private Task<NavRoute>? _plan;
    private Task<float?>? _planOld;
    // Цель и точка, к которым спрошен путь: сдвинулись, пока искали, — ответ не нужен (спросить заново)
    private (Position Goal, Position Leg) _planAsk;
    // Последний ответ «ближайшее место» (Nearest): к чему спрошен, версия сетки при вопросе и когда принят; null — ответ был другой
    private ((Position Goal, Position Leg) Ask, int Version, DateTime At)? _nearest;
    private int _planVersion;
    // Обычный поиск упёрся в предел — дальше глубокий (NavCosts.Deep), пересчёт не чаще DeepReplan: до нового участка (или цели
    // вместо участка) или пока глубокий не уложится в обычный предел. Сдвиг цели (MoveGoal) его не сбрасывает: иначе к движущейся
    // цели — обычный (выброшен), глубокий (цель снова сдвинулась — выброшен) по кругу
    private bool _deep;
    private bool _planDeep;
    // Что и глубокий не уложился, сказано в лог (раз на переход к глубокому, не каждые DeepReplan)
    private bool _deepTold;
    private static readonly TimeSpan DeepReplan = TimeSpan.FromSeconds(5);
    private bool _planForce, _force;
    // Цель сдвинулась (MoveGoal): новый путь — без строки в лог, старый держим до него
    private bool _planMoved, _moved;
    private Position _at;
    // Ждём покоя у цели (Settle): с какого времени, где был на прошлом шаге, сколько шагов стоит, с чем «дошёл»
    private DateTime? _settleSince;
    private Position _settleLast;
    private int _settleStill;
    private string _settleReason = "";
    private DateTime _nextPlan;
    private (int Index, Task<float?> Task)? _peek;
    private int _peekedAt = -1;
    private DateTime _floorReplanAt;

    private DateTime? _waitSince;
    private DateTime? _noMeshLog;

    private Position _stillAt, _target;
    private DateTime _stillSince;
    private float _best;
    private DateTime _bestSince;
    private int _stuck;
    private Position _stuckAt;

    private DriveCommand? _sent;
    private DriveCommand? _out;
    private List<string> _log = new();
    private int? _build;
    private Floor? _goalFloor;
    // Переход: шаг, промахи за поход, без прыжков (2 промаха), «счётчик прыжков не прочитан» сказано; где перс был шагом раньше
    private JumpStep? _jump;
    private int _misses;
    private bool _noJumps, _jumpsUnknownLogged;
    private Position _was;
    // Где шёл по пути (не дальше OffRoute от отрезка) за последние SlipWindow; срывов за поход
    private readonly List<(DateTime At, Position Pos)> _trail = new();
    private int _slips;

    public GroundDrive(IDriveMap map, Land land, Position goal, DriveOptions? options = null)
    {
        _map = map;
        _land = land;
        _aim = _goal = _leg = goal;
        _options = options ?? new DriveOptions();
    }

    /// <summary>Цель (к чему идём).</summary>
    public Position Goal => _aim;

    public DriveOptions Options => _options;

    public bool Done => _status is DriveStatus.Arrived or DriveStatus.Failed or DriveStatus.Stopped;

    public DriveState State => new(_status, _reason, _aim, _options.What, _route?.Points ?? [], _next, _stuck);

    /// <summary>Шаг ведения: перс сейчас в <paramref name="host"/>.</summary>
    public DriveStep Tick(DateTime now, DriveHost host)
    {
        if (Done)
            return DriveStep.None;
        (_was, _at) = (_at, host.At);
        var at = _at;
        var swim = Swimming(host);
        if (_stuck > 0 && Flat(at, _stuckAt) >= StuckForget)
            _stuck = 0;
        if (_settleSince is not null)
            return Settling(now, at, swim);
        _costs = (_options.Costs ?? Default).WithSpeeds(host.Run, host.Swim);
        if (_start is null)
        {
            _start = now;
            _nextPlan = now;
            if (_options.Reach is not null)
                _goal = _leg = Place(at);
            Reset(now, at, _goal);
            Log($"Иду{About()}: {_aim}, по прямой {at.HorizontalDistanceTo(_aim):0} м"
                + (_options.Reach is { } reach ? $", на дальность {reach:0.#} м" : ""));
        }
        if (_costs.Jumps && (_noJumps || host.Jumps is null))
        {
            _costs = _costs with { Jumps = false };
            if (host.Jumps is null && !_jumpsUnknownLogged)
            {
                _jumpsUnknownLogged = true;
                Log("Прыжки выключены: счётчик прыжков перса не прочитан");
            }
        }
        if (_options.Limit is { } limit && now - _start >= limit)
        {
            Finish(DriveStatus.Failed, $"не дошёл за {limit.TotalSeconds:0} с", at, swim);
            return Emit();
        }
        // В переходе «дошёл» — только после посадки (не в воздухе над целью)
        if (_status != DriveStatus.Link && Reached(at, swim) is { } arrived)
        {
            Arrive(now, at, swim, arrived);
            return Emit();
        }
        // Конец в воде: у цели — прямо к ней с её высотой (путь сетки — по поверхности)
        if (_options.Dive && swim && Flat(at, _goal) <= DiveNear)
        {
            Send(new DriveCommand(DriveMove.Swim, _goal with { Height = Math.Max(_goal.Height, _land.GroundAt(_goal.X, _goal.Y) ?? float.MinValue) }));
            return Emit();
        }

        WatchSlip(now, at, swim);
        if (Done)
            return Emit();
        Collect(now, at, swim);
        if (Done)
            return Emit();
        CollectDetour(at);
        Legs(at, swim);
        if (Done)
            return Emit();
        BuildAhead(now, at);
        Plan(now, MapPoint(at, swim));

        if (_status == DriveStatus.Waiting)
        {
            if (_waitSince is not { } since)
                return Emit();
            // Сетка грузится — ждём LoadingWait, потом напрямик; напрямик нельзя (настройка) — ждём, сколько нужно
            if (now - since < LoadingWait || !_costs.DirectWhileBuilding)
            {
                Send(Stand(at, swim));
                return Emit();
            }
            GoDirect(now, at, $"сетка не загрузилась за {LoadingWait.TotalSeconds:0} с — иду напрямик");
            Down($"Автопуть не работает: {_reason}");
        }

        var target = _status == DriveStatus.Walking ? Follow(now, at, swim) : _leg;
        if (Done)
            return Emit();
        if (_status == DriveStatus.Link)
            return Jumping(now, host);
        // Промах у начала перехода — стоять и ждать путь отсюда
        if (_status == DriveStatus.Waiting)
            return Emit();
        CheckStuck(now, at, target, swim, host.Flying);
        if (Done)
            return Emit();
        Send(swim ? new DriveCommand(DriveMove.Swim, SwimPoint(target, at)) : new DriveCommand(DriveMove.Run, target));
        return Emit();
    }

    /// <summary>Остановить: «стоять».</summary>
    public DriveStep Stop(DriveHost host)
    {
        if (Done)
            return DriveStep.None;
        Finish(DriveStatus.Stopped, "остановлен", host.At, Swimming(host));
        return Emit();
    }

    /// <summary>
    /// Цель сдвинулась: место на дальности — заново, путь к новой цели — со следующего шага; пока его нет, идём по старому (без
    /// «Иду…» и без ожидания). Ждали покоя у цели — идём дальше.
    /// </summary>
    public void MoveGoal(Position goal)
    {
        if (Done)
            return;
        _aim = goal;
        _goal = _options.Reach is null || _start is null ? goal : Place(_at);
        if (_start is null)
            _leg = _goal;
        (_goalFloor, _restarts, _settleSince, _routeEnded) = (null, 0, null, false);
        (_force, _moved, _detour, _goalDirect) = (true, true, null, false);
    }

    // ── Путь ──

    // Место встать пешком на дальности от цели — на её этаже, где можно встать
    private Position Place(Position at)
        => Reach.Stand(at, _aim, Math.Max(StandTolerance, _options.Reach!.Value - Reach.Margin), (x, y) => _land.FootingNear(x, y, _aim.Height));

    private void Plan(DateTime now, Position at)
    {
        if (_plan is not null || (now < _nextPlan && !_force) || Hold(at, _force))
            return;
        if (!_force && NearestStands(now, at))
        {
            // Поиск не нужен, но место у перса подгружать, как делал бы поиск
            _nextPlan = now + Replan;
            _map.Want(at);
            return;
        }
        _planDeep = _deep;
        (_planForce, _planMoved, _force, _moved, _nextPlan) = (_force, _moved, false, false, now + (_planDeep ? DeepReplan : Replan));
        _planVersion = _map.Version;
        _plan = _map.FindPath(at, _leg, _planDeep ? _costs.Deep : _costs);
        _planAsk = (_goal, _leg);
        _planOld = _status == DriveStatus.Walking && _route is not null && !_planForce
            ? _map.RouteCost(at, _route.Points.Skip(_next).ToList(), _costs)
            : null;
    }

    // Ответ «ближайшее место» ещё годится: идём по пути к нему, сетка та же (поиск дал бы тот же путь с конца, что уже пройден)
    private bool NearestStands(DateTime now, Position at)
    {
        if (_nearest is not { } n || n.Ask != (_goal, _leg) || n.Version != _map.Version || now - n.At >= NearestKeep
            || _status != DriveStatus.Walking || _route is null)
            return false;
        var points = _route.Points;
        for (var i = Math.Max(1, _next); i < points.Count; i++)
            if (AirNav.SegmentDistance(points[i - 1].At, points[i].At, at) <= OffRoute)
                return true;
        return false;
    }

    // Ответ поиска пришёл (и цена остатка старого пути) — решить, что с ним делать
    private void Collect(DateTime now, Position at, bool swim)
    {
        if (_plan is not { IsCompleted: true } plan || _planOld is { IsCompleted: false })
            return;
        var route = plan.Status == TaskStatus.RanToCompletion
            ? plan.Result
            : NavRoute.Fail(NavRouteStatus.StartOff, $"поиск упал: {plan.Exception?.GetBaseException().Message}");
        var checkedOld = _planOld is not null;
        float? oldCost = _planOld is { Status: TaskStatus.RanToCompletion } old ? old.Result : null;
        var (force, moved) = (_planForce, _planMoved);
        (_plan, _planOld) = (null, null);
        // Цель или точка участка сменились, пока искали (ответ «вне сетки» по старой не должен ронять поход) — спросить заново
        if (_planAsk != (_goal, _leg))
        {
            (_force, _moved) = (true, _moved || moved);
            return;
        }
        // Спрошен до перехода — не брать; вынужденный — спросить снова после
        if (Hold(at, force))
        {
            (_force, _moved) = (_force || force, _moved || moved);
            return;
        }

        // Обычный поиск упёрся в предел (обход горы, подъём на плато) — сразу глубокий; путь «до лучшего места» не берём: по нему перс
        // уходил в тупик и бродил минутами, а глубокий находил путь
        if (route.Status == NavRouteStatus.TooLong && !_planDeep)
        {
            (_deep, _deepTold, _force, _moved) = (true, false, true, _moved || moved);
            return;
        }
        if (_planDeep && route.Status == NavRouteStatus.TooLong && !_deepTold)
        {
            _deepTold = true;
            Log($"Глубокий поиск не уложился ({route.Reason})");
        }
        // Глубокий уложился бы и в половину обычного предела (дошли до места, где путь короткий) — дальше обычный, раз в Replan.
        // Половина — запас: у самого предела следующий обычный снова не уложится, и пошло бы «обычный — глубокий» по кругу
        if (_planDeep && route.Status != NavRouteStatus.TooLong && route.Iterations < _costs.MaxIterations / 2)
            _deep = false;
        _nearest = route.Status == NavRouteStatus.Nearest && route.HasPath ? (_planAsk, _planVersion, now) : null;
        switch (route.Status)
        {
            case NavRouteStatus.NoMesh:
                var building = $"строится карта квадрата {route.Quad} (готово {(route.Built ?? 0) * 100:0} %)";
                if (!_costs.DirectWhileBuilding)
                {
                    WaitMesh(now, building);
                    return;
                }
                GoDirect(now, at, $"нет сетки: квадрат {route.Quad} строится");
                if (_noMeshLog is null || now - _noMeshLog >= NoMeshLogEvery)
                {
                    _noMeshLog = now;
                    Down($"Автопуть не работает: {building} — иду напрямик");
                }
                return;
            case NavRouteStatus.Loading:
                // Уже идём (по пути или напрямик) — не останавливаться; ждать — только если идти не по чему
                if (_status != DriveStatus.Waiting || _waitSince is not null)
                    return;
                (_waitSince, _reason) = (now, "сетка грузится");
                Log($"Жду: сетка грузится (квадрат {route.Quad})");
                return;
            case NavRouteStatus.StartOff:
                if (_status == DriveStatus.Walking && !force && oldCost is not null)
                    return;
                if (_status != DriveStatus.Direct)
                {
                    GoDirect(now, at, $"{route.Reason} — иду напрямик");
                    Down($"Автопуть не работает: {_reason}");
                }
                return;
            case NavRouteStatus.GoalOff:
                // Точка участка вне сетки (в скале, в теле) — на LegStep ближе к персу по той же прямой, но не ближе LegNear (иначе
                // участок сразу кончится); вся прямая в скале — к точке напрямик, у неё — следующий участок
                if (_leg != _goal)
                {
                    var length = Flat(at, _leg);
                    if (length - LegStep >= LegNear)
                    {
                        var k = (length - LegStep) / length;
                        (_leg, _force) = (LegPoint(at.X + (_leg.X - at.X) * k, at.Y + (_leg.Y - at.Y) * k, at.Height), true);
                        Log($"Участок: точка вне сетки — ближе, {length - LegStep:0} м по прямой к цели");
                        return;
                    }
                    GoDirect(now, at, $"участок: {route.Reason} — напрямик");
                    Log($"Участок: вся прямая вне сетки — иду напрямик ({route.Reason})");
                }
                // Обход выбрал саму цель, а она теперь вне сетки — назад к участкам (до неё ещё далеко)
                else if (_goalDirect)
                {
                    (_goalDirect, _toGoal, _force) = (false, false, true);
                    Log($"К цели напрямую: {route.Reason} — снова участками");
                }
                else
                    Fail($"не дойти: {route.Reason}", at, swim);
                return;
        }
        if (!route.HasPath)
        {
            // Путь из одной точки — уже на месте (дошёл ли — решает проверка цели); цель занята — ближе нельзя, дошёл; точка участка — следующий
            if (_leg != _goal)
                _legDone = true;
            else if (route.Status == NavRouteStatus.Nearest)
                ArriveAtNearest(now, at, at, swim, route);
            else if (route.Status != NavRouteStatus.Found)
                Fail($"не дойти: {route.Reason}", at, swim);
            return;
        }
        // Путь заново с конца прежнего (поиск не уложился в предел) не ближе к цели — лучшее место уже здесь: не дойти сразу
        if (_routeEnded && _leg == _goal && route.Status == NavRouteStatus.TooLong
            && Flat(route.Points[route.Points.Count - 1].At, _goal) > Flat(at, _goal) - RestartProgress)
        {
            Fail($"не дойти: {route.Reason}", at, swim);
            return;
        }
        if (_status != DriveStatus.Walking || _route is null || force)
            Adopt(route, now, at, force && !moved ? "заново" : null, moved);
        else if (checkedOld && oldCost is null)
            Adopt(route, now, at, "старый перекрыт");
        else if (oldCost is { } cost && Better(route, cost))
            Adopt(route, now, at, $"быстрее: цена {cost:0} → {route.Cost:0}");
        // Путь к самой цели нашёлся — держаться его, пока цель та же: обход (в гору к мосту) уводит дальше LegLength + LegBack, и
        // участки по прямой вели бы назад под мост — «участок ↔ цель» по кругу
        if (_leg == _goal && _toGoal && route.Status == NavRouteStatus.Found)
            _goalDirect = true;
        Detour(at, route);
    }

    // Путь к точке участка намного длиннее прямой (или и глубокий не уложился) — спросить обходы (раз на участок, пока идём по нему)
    private void Detour(Position at, NavRoute route)
    {
        if (_leg == _goal || _legChecked || _detour is not null)
            return;
        var straight = Flat(at, _leg);
        var unknown = route.Status == NavRouteStatus.TooLong;
        if (straight < LegNear || !unknown && (route.Length <= DetourRatio * straight || route.Length - straight <= DetourMin))
            return;
        _legChecked = true;
        float dx = (_leg.X - at.X) / straight, dy = (_leg.Y - at.Y) / straight;
        var tries = new List<(Position, bool, Task<NavRoute>)>();
        if (Flat(at, _goal) <= DetourGoal)
            tries.Add((_goal, true, _map.FindPath(at, _goal, _costs.Deep)));
        foreach (var angle in DetourAngles)
        {
            double a = angle * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
            var point = LegPoint(at.X + (float)(dx * cos - dy * sin) * straight, at.Y + (float)(dx * sin + dy * cos) * straight, at.Height);
            tries.Add((point, false, _map.FindPath(at, point, _costs)));
        }
        _detour = (_leg, unknown ? float.MaxValue : Score(route), tries);
    }

    // Мерило пути участка: его длина + прямая от конца до цели
    private float Score(NavRoute route) => route.Length + Flat(route.Points[route.Points.Count - 1].At, _goal);

    // Обходы посчитаны — приближает к цели и короче заметно: точка участка — конец лучшего (или сама цель)
    private void CollectDetour(Position at)
    {
        if (_detour is not { } detour || detour.Tries.Any(t => !t.Route.IsCompleted))
            return;
        _detour = null;
        // Участок сменился, пока считали (дошли, точка в скале — ближе) — ответ не про него
        if (detour.Leg != _leg)
            return;
        var left = Flat(at, _goal);
        var best = detour.Tries
            .Where(t => t.Route.Status == TaskStatus.RanToCompletion && t.Route.Result is { HasPath: true, Status: NavRouteStatus.Found or NavRouteStatus.Nearest })
            .Select(t => (t.At, t.Goal, Route: t.Route.Result, End: t.Route.Result.Points[t.Route.Result.Points.Count - 1].At))
            // «Ближайшее место» — только у самой точки варианта (точка в скале), а не где-то по дороге к ней
            .Where(t => t.Route.Status == NavRouteStatus.Found || t.End.DistanceTo(t.At) <= NearestArrive)
            .Where(t => Flat(t.End, _goal) <= left - LegProgress)
            .Select(t => (t.At, t.Goal, t.Route, Score: Score(t.Route)))
            .OrderBy(t => t.Score).FirstOrDefault();
        var was = detour.Score == float.MaxValue ? "не посчитался" : $"{detour.Score:0} м";
        if (best.Route is null || best.Score >= detour.Score * DetourGain)
        {
            Log($"Участок: путь к точке на прямой длинный ({was}), обхода короче нет");
            return;
        }
        if (best.Goal && best.Route.Status == NavRouteStatus.Found)
            (_leg, _toGoal, _goalDirect) = (_goal, true, true);
        else
            _leg = best.Route.Points[best.Route.Points.Count - 1].At;
        (_force, _deep, _legDone) = (true, false, false);
        Log($"Участок: путь к точке на прямой {was} — {(best.Goal ? "к самой цели" : "в обход")}: {best.Route.Length:0} м пути + "
            + $"{best.Score - best.Route.Length:0} м до цели по прямой");
    }

    private bool Better(NavRoute route, float oldCost)
    {
        if ((route.Status == NavRouteStatus.Found) != (_route!.Status == NavRouteStatus.Found))
            return route.Status == NavRouteStatus.Found;
        var gain = oldCost - route.Cost;
        return gain >= BetterBy && gain >= BetterShare * oldCost;
    }

    private void Adopt(NavRoute route, DateTime now, Position at, string? why, bool silent = false)
    {
        var quiet = silent && _status == DriveStatus.Walking
                    || why is null && _status == DriveStatus.Walking && _route is not null && Similar(_route, _next, route);
        var wasDirect = _status == DriveStatus.Direct && _downLogged;
        _downLogged = false;
        // Путь начинается переходом (перс у его начала) — с него
        (_route, _next, _routeEnded, _peek, _peekedAt) = (route, LinkAt(route.Points[0]) is null ? 1 : 0, false, null, -1);
        // Шёл и идёт дальше — счёт «стою» не сбрасывать: рядовой новый путь раз в 0,5 с иначе прятал бы застревание
        if (_status == DriveStatus.Walking)
            Retarget(now, at, route.Points[_next].At);
        else
            Reset(now, at, route.Points[_next].At);
        (_status, _reason, _waitSince) = (DriveStatus.Walking, route.Reason, null);
        if (!quiet)
            Log($"{(wasDirect ? "Автопуть работает. " : "")}Путь{(why is null ? "" : $" ({why})")}: {route.Length:0} м, ~{route.Seconds:0} с, "
                + $"точек {route.Points.Count}{(route.Status == NavRouteStatus.Found ? "" : " — " + route.Reason)}");
    }

    // Напрямик нельзя (настройка): стоять и ждать карту — поиск повторяется сам, карта готова — путь по ней
    private void WaitMesh(DateTime now, string building)
    {
        if (_status != DriveStatus.Waiting)
            (_status, _route, _next, _peek) = (DriveStatus.Waiting, null, 0, null);
        _waitSince ??= now;
        _reason = $"жду: {building}";
        if (_noMeshLog is null || now - _noMeshLog >= NoMeshLogEvery)
        {
            _noMeshLog = now;
            Log($"Жду: {building} — напрямик не иду (выключено в «Автопуть»)");
        }
    }

    private void GoDirect(DateTime now, Position at, string reason)
    {
        if (_status != DriveStatus.Direct)
        {
            (_status, _route, _next, _peek, _waitSince) = (DriveStatus.Direct, null, 0, null, null);
            Reset(now, at, _leg);
        }
        _reason = reason;
    }

    // ── Дальняя цель — участками ──

    // Цель дальше участка — путь к точке на прямой к ней: не дальше LegLength и по построенному (край готового — конец участка;
    // готового впереди нет — точка дальше, поиск ответит «нет сетки»: напрямик и стройка). У точки участка или в конце пути к ней —
    // следующий; следующее место подгружается заранее. Участки подряд не приближают к цели — «не дойти».
    private void Legs(Position at, bool swim)
    {
        var left = Flat(at, _goal);
        if (left <= LegLength || _toGoal && (_goalDirect || left <= LegLength + LegBack))
        {
            // От участков — к самой цели: поиск заново с обычного (цель сдвинулась — нет)
            if (!_toGoal)
                _deep = false;
            _toGoal = true;
            if (_leg != _goal)
                (_leg, _force) = (_goal, true);
            return;
        }
        _toGoal = false;
        if (_leg != _goal && !_legDone && Flat(at, _leg) > LegNear)
            return;
        _legDone = false;
        if (_legLeft is { } before && left > before - LegProgress)
        {
            if (++_legsIdle > MaxIdleLegs)
            {
                Fail($"не дойти: участки не приближают к цели ({MaxIdleLegs} подряд)", at, swim);
                return;
            }
        }
        else
            _legsIdle = 0;
        _legLeft = left;
        float dx = (_goal.X - at.X) / left, dy = (_goal.Y - at.Y) / left;
        var reach = 0f;
        for (var d = LegStep; d <= LegLength + 1e-3f; d += LegStep)
        {
            if (_map.Stored(at.X + dx * d, at.Y + dy * d) is not { Built: true })
                break;
            reach = d;
        }
        var length = reach >= LegNear ? reach : LegLength;
        (_leg, _deep, _legChecked) = (LegPoint(at.X + dx * length, at.Y + dy * length, at.Height), false, false);
        var next = Math.Min(left, length + LegLength);
        _map.Want(LegPoint(at.X + dx * next, at.Y + dy * next, at.Height));
        _force = true;
        Log($"Участок: {length:0} м по прямой к цели{(reach >= LegNear ? "" : " (дальше карты нет)")}, до цели {left:0} м");
    }

    // Точка участка: пол — рельеф или вода над ним (сетка на воде — по поверхности)
    private Position LegPoint(float x, float y, float fallback)
        => new(x, Math.Max(_land.GroundAt(x, y) ?? fallback, _land.WaterSurface(x, y) ?? float.MinValue), y);

    // Непостроенный квадрат впереди на прямой к цели — попросить строить, пока до него далеко
    private void BuildAhead(DateTime now, Position at)
    {
        if (now < _buildCheckAt)
            return;
        _buildCheckAt = now + BuildEvery;
        var left = Flat(at, _goal);
        if (left < 1)
            return;
        float dx = (_goal.X - at.X) / left, dy = (_goal.Y - at.Y) / left;
        for (var d = 0f; d <= Math.Min(left, BuildReach); d += BuildStep)
            if (_map.Stored(at.X + dx * d, at.Y + dy * d) is { Built: false } place)
            {
                _build ??= place.Quad;
                return;
            }
    }

    // ── Ведение по точкам ──

    private Position Follow(DateTime now, Position at, bool swim)
    {
        var points = _route!.Points;
        while (_next < points.Count - 1 && Passed(at, points[_next], swim))
        {
            if (LinkAt(points[_next]) is { } kind)
            {
                StartLink(now, at, swim, kind);
                return points[_next].At;
            }
            Advance(now, at);
        }
        if (_next == points.Count - 1 && Passed(at, points[_next], swim))
        {
            EndOfRoute(now, at, swim);
            return points[_next].At;
        }

        // Поворот заранее: следующая точка видна напрямую — к ней (начало перехода не срезать: прыгать — с него)
        if (_peek is { Task.IsCompleted: true } peek)
        {
            _peek = null;
            if (peek.Index == _next && peek.Task.Status == TaskStatus.RanToCompletion && peek.Task.Result is not null)
                Advance(now, at);
        }
        if (_peek is null && _peekedAt != _next && _next < points.Count - 1 && LinkAt(points[_next]) is null
            && Flat(at, points[_next].At) <= Lookahead)
        {
            _peek = (_next, _map.RouteCost(MapPoint(at, swim), [points[_next + 1]], _costs));
            _peekedAt = _next;
        }

        if (!swim && now >= _floorReplanAt && OffFloor(at, points) is { } floor)
        {
            _floorReplanAt = now + FloorReplanEvery;
            _force = true;
            Log($"Не на этаже пути: ноги {at.Height:0.0}, пол пути {floor:0.0} — путь заново");
        }
        return points[_next].At;
    }

    private bool Passed(Position at, NavPoint point, bool swim)
        => Flat(at, point.At) <= TurnTolerance && (swim || point.Area == NavArea.Water || Math.Abs(at.Height - point.At.Height) <= FloorGap);

    private void Advance(DateTime now, Position at)
    {
        _next++;
        _peek = null;
        Retarget(now, at, _route!.Points[_next].At);
    }

    // Дошёл до последней точки, а цель не «дошли»
    private void EndOfRoute(DateTime now, Position at, bool swim)
    {
        if (_routeEnded)
            return;
        _routeEnded = true;
        var route = _route!;
        // Конец участка — следующий; пока путь по нему не найден (квадрат грузится) — по прямой, а не стоять
        if (_leg != _goal)
        {
            _legDone = true;
            GoDirect(now, at, "участок пройден, ищу путь дальше");
            return;
        }
        // Цель занята (NPC, камень) или недостижима — дошёл до ближайшего места, ближе нельзя
        if (route.Status == NavRouteStatus.Nearest)
        {
            ArriveAtNearest(now, at, route.Points[route.Points.Count - 1].At, swim, route);
            return;
        }
        var why = route.Status == NavRouteStatus.TooLong ? route.Reason : "конец пути не у цели";
        if (++_restarts > MaxRestarts)
        {
            Fail($"не дойти: {why}", at, swim);
            return;
        }
        _force = true;
        Log($"Конец пути ({why}) — путь заново отсюда ({_restarts}/{MaxRestarts})");
    }

    // Пол пути под персом (пол столба, ближайший к высоте отрезка в этом месте) дальше 1 м от ног — упал с моста или плиты (или
    // забрался не туда); на воде не сверяем. Пол — число, иначе null
    private float? OffFloor(Position at, IReadOnlyList<NavPoint> points)
    {
        if (_next == 0)
            return null;
        var (a, b) = (points[_next - 1], points[_next]);
        if (a.Area == NavArea.Water)
            return null;
        float dx = b.At.X - a.At.X, dy = b.At.Y - a.At.Y;
        var t = Math.Max(0, Math.Min(1, ((at.X - a.At.X) * dx + (at.Y - a.At.Y) * dy) / Math.Max(1e-6f, dx * dx + dy * dy)));
        var h = a.At.Height + t * (b.At.Height - a.At.Height);
        if (_land.FloorNear(at.X, at.Y, h) is not { } floor || floor.Kind == FloorKind.Water)
            return null;
        return Math.Abs(at.Height - floor.Height) > FloorGap ? floor.Height : null;
    }

    // ── Срыв ──

    // Идёт по пути — запомнить место; вне пути (или напрямик) оказался на SlipDrop ниже последнего места на пути — срыв
    private void WatchSlip(DateTime now, Position at, bool swim)
    {
        var here = MapPoint(at, swim);
        if (_status == DriveStatus.Walking && OnRoute(here))
        {
            _trail.RemoveAll(t => now - t.At > SlipWindow);
            _trail.Add((now, here));
            return;
        }
        if (_trail.Count == 0 || _status is not (DriveStatus.Walking or DriveStatus.Direct))
            return;
        var last = _trail[_trail.Count - 1].Pos;
        if (now - _trail[_trail.Count - 1].At > SlipWindow || Flat(here, last) > SlipReach)
        {
            _trail.Clear();
            return;
        }
        var drop = last.Height - here.Height;
        if (drop < SlipDrop)
            return;
        var edge = _trail.Where(t => Flat(t.Pos, last) <= SlipEdge).OrderByDescending(t => t.Pos.Height).First().Pos;
        _trail.Clear();
        if (++_slips > MaxSlips)
        {
            Fail($"не дойти: срываюсь с пути ({MaxSlips} раза), последний — у {edge}", at, swim);
            return;
        }
        _map.AddStuck(edge, SlipRadius, SlipLife);
        _force = true;
        Log($"Сорвался с пути у {edge}: ноги {at.Height:0.0}, ниже на {edge.Height - here.Height:0.0} м — место запрещено на "
            + $"{SlipLife.TotalMinutes:0} мин, путь в обход ({_slips}/{MaxSlips})");
    }

    // Не дальше OffRoute (с высотой) от отрезка пути, по которому идёт
    private bool OnRoute(Position p)
    {
        var points = _route!.Points;
        return _next == 0 ? p.DistanceTo(points[0].At) <= OffRoute : AirNav.SegmentDistance(points[_next - 1].At, points[_next].At, p) <= OffRoute;
    }

    // ── Переход ──

    private static NavLinkKind? LinkAt(NavPoint point) => NavLink.KindOf(point.Area);

    // Новый путь не принимается: в переходе — никакой, у начала перехода ближе LinkHold — только вынужденный (застрял, цель сдвинулась)
    private bool Hold(Position at, bool force)
        => _status == DriveStatus.Link
           || !force && _status == DriveStatus.Walking && _route is { } route && LinkAt(route.Points[_next]) is not null
           && Flat(at, route.Points[_next].At) < LinkHold;

    // Перс у начала перехода (точка _next), конец — следующая точка
    private void StartLink(DateTime now, Position at, bool swim, NavLinkKind kind)
    {
        _peek = null;
        if (swim)
        {
            Missed("плывёт у начала перехода");
            return;
        }
        var (from, to) = (_route!.Points[_next].At, _route.Points[_next + 1].At);
        float mx = at.X - _was.X, my = at.Y - _was.Y, lx = to.X - from.X, ly = to.Y - from.Y;
        var moving = (float)Math.Sqrt(mx * mx + my * my);
        var turn = moving >= Moving && mx * lx + my * ly < Turn * moving * (float)Math.Sqrt(lx * lx + ly * ly);
        _jump = new JumpStep(kind, from, to, now, turn, _costs.Run, _land.Jumps);
        // Спуск и прыжок вниз — не срыв: место на пути — заново с конца перехода
        _trail.Clear();
        (_status, _reason) = (DriveStatus.Link, kind == NavLinkKind.Descent ? "спуск" : "прыжок");
        var (dh, flat) = (to.Height - from.Height, Flat(from, to));
        Log(kind switch
        {
            NavLinkKind.Descent => $"Спуск {-dh:0.#} м: {from} → {to}",
            NavLinkKind.Jump2 => $"Прыжок (двойной) {dh:+0.0;-0.0} м на {flat:0} м",
            NavLinkKind.SlopeJump => $"Прыжок по склону {dh:+0.0;-0.0} м на {flat:0} м",
            NavLinkKind.DescentJump => $"Спуск прыжком {-dh:0.#} м на {flat:0} м: {from} → {to}",
            _ => $"Прыжок {dh:+0.0;-0.0} м на {flat:0} м",
        });
    }

    private DriveStep Jumping(DateTime now, DriveHost host)
    {
        var jump = _jump!;
        // Команды шага — как есть: второе нажатие прыжка с того же места — тоже команда
        if (jump.Tick(now, host, _land) is { } command)
            _sent = _out = command;
        if (jump.Done)
            Landed(now, host, jump);
        return Emit();
    }

    // Переход кончился: сел у места — дальше по старому пути с конца перехода, новый — сразу и без строки в лог; иначе промах
    private void Landed(DateTime now, DriveHost host, JumpStep jump)
    {
        _jump = null;
        var at = host.At;
        // Сел в воду — плывёт на 1,4 м ниже поверхности, а место перехода — на поверхности: высоту сверять с ней
        var (far, dh) = (Flat(at, jump.To), MapPoint(at, Swimming(host)).Height - jump.To.Height);
        var miss = jump.NoTakeoff ? "не оторвался"
            : jump.Blocked ? "упёрся до края"
            : far > MissFar ? $"сел в {far:0.0} м от места"
            : Math.Abs(dh) > FloorGap ? $"сел на {Math.Abs(dh):0.0} м {(dh < 0 ? "ниже" : "выше")} места"
            : null;
        if (miss is not null)
        {
            Missed(miss);
            return;
        }
        Log($"Сел в {far:0.0} м от места за {(now - jump.Since).TotalSeconds:0.0} с");
        _next++;
        (_status, _reason) = (DriveStatus.Walking, _route!.Reason);
        Reset(now, at, _route.Points[_next].At);
        // «Тихо» — как при сдвиге цели: новый путь без строки «заново»
        (_force, _moved) = (true, true);
    }

    // Промах: переход запрещается в сетке на срок (она общая для походов: новый поход его тоже обходит), стоять (последняя команда в
    // силе) и ждать новый путь отсюда. Прыжки — MaxMisses промахов, дальше без прыжков; спуск — только запрет этого спуска
    private void Missed(string why)
    {
        _jump = null;
        var (from, to) = (_route!.Points[_next], _route.Points[_next + 1]);
        _ = _map.BanLink(from.At, to.At, StuckLife);
        if (LinkAt(from) == NavLinkKind.Descent)
            Log($"Промах: {why} — этот спуск запрещён на {StuckLife.TotalSeconds:0} с, путь заново");
        else
        {
            _misses++;
            Log($"Промах: {why} — путь заново" + (_misses <= MaxMisses ? $" ({_misses}/{MaxMisses})" : ""));
            if (_misses == MaxMisses)
            {
                _noJumps = true;
                Log("Дальше без прыжков");
            }
        }
        (_status, _reason, _route, _next, _peek, _waitSince) = (DriveStatus.Waiting, "ищу путь", null, 0, null, null);
        _force = true;
    }

    // ── Застревание ──

    private void CheckStuck(DateTime now, Position at, Position target, bool swim, bool? flying)
    {
        if (at.DistanceTo(_stillAt) >= StillMove)
            (_stillAt, _stillSince) = (at, now);
        var distance = Flat(at, target);
        if (distance < _best - Closer)
            (_best, _bestSince) = (distance, now);
        var why = now - _stillSince >= StandStill ? "стою" : now - _bestSince >= NoCloser ? "не ближе к точке" : null;
        if (why is null)
            return;
        _stuckAt = at;
        if (++_stuck > MaxStuck)
        {
            Fail($"не дойти: застреваю ({MaxStuck} мест)", at, swim);
            return;
        }
        if (_status == DriveStatus.Walking)
        {
            var ahead = Ahead(at, target);
            _map.AddStuck(ahead, StuckRadius, StuckLife);
            _force = true;
            Log($"Застрял ({why}) у {at}, {Beneath(at, flying)} — место {ahead} запрещено на {StuckLife.TotalSeconds:0} с, путь в обход ({_stuck}/{MaxStuck})");
        }
        else
            Log($"Застрял ({why}) у {at}, {Beneath(at, flying)} — команда заново ({_stuck}/{MaxStuck})");
        _sent = null;
        Reset(now, at, target);
    }

    // Для строки «Застрял»: летит ли перс и какой пол под ногами по местности (только лог)
    private string Beneath(Position at, bool? flying)
        => $"полёт: {(flying is { } f ? f ? "да" : "нет" : "неизвестно")}, "
           + (_land.Support(at.X, at.Y, at.Height) is { } floor ? $"пол {floor.Height:0.0}" : "пола нет");

    // Место впереди по ходу: к точке, а у самой точки — по отрезку к ней
    private Position Ahead(Position at, Position target)
    {
        float dx = target.X - at.X, dy = target.Y - at.Y;
        if (dx * dx + dy * dy < 0.09f && _route is { } route && _next > 0)
            (dx, dy) = (target.X - route.Points[_next - 1].At.X, target.Y - route.Points[_next - 1].At.Y);
        var length = (float)Math.Sqrt(dx * dx + dy * dy);
        return length < 1e-3f ? at : new Position(at.X + dx / length * StuckAhead, at.Height, at.Y + dy / length * StuckAhead);
    }

    // Счёт застревания заново: стоять — с этого места, «ближе» — к этой точке
    private void Reset(DateTime now, Position at, Position target)
    {
        (_stillAt, _stillSince) = (at, now);
        (_target, _best, _bestSince) = (target, Flat(at, target), now);
    }

    // Новая точка (другое место, а не та же из нового пути) — «ближе» считать к ней; «стою» — как было
    private void Retarget(DateTime now, Position at, Position target)
    {
        if (target.DistanceTo(_target) >= SameCommand)
            (_target, _best, _bestSince) = (target, Flat(at, target), now);
    }

    // ── Цель, вода, команды ──

    // Дошёл: на дальности (или у места встать на ней — ближе нельзя) либо у точки; причина «дошёл» ("" — просто дошёл), null — нет
    private string? Reached(Position at, bool swim)
    {
        if (_options.Reach is not { } reach)
            return ArrivedAt(at, swim, _options.Tolerance) ? "" : null;
        if (Reach.InReach(at, _aim, reach, !swim, _land))
            return "";
        return ArrivedAt(at, swim, StandTolerance) ? $"ближе не встать: до цели {at.DistanceTo(_aim):0.0} м" : null;
    }

    // Ближайшее место недостижимой цели (end — конец пути): рядом с целью — дошёл, ближе нельзя; далеко — не дойти
    private void ArriveAtNearest(DateTime now, Position at, Position end, bool swim, NavRoute route)
    {
        var (target, spare) = _options.Reach is { } reach ? (_aim, reach) : (_goal, 0f);
        if (end.DistanceTo(target) <= Math.Max(NearestArrive, Math.Max(_options.Tolerance, spare)))
            Arrive(now, at, swim, $"ближе нельзя: {route.Reason}");
        else
            Fail($"не дойти: {route.Reason}", at, swim);
    }

    // Дошёл: с ожиданием покоя (Settle) — сначала «стоять», «дошёл» — когда встал
    private void Arrive(DateTime now, Position at, bool swim, string reason)
    {
        if (!_options.Settle)
        {
            Finish(DriveStatus.Arrived, reason, at, swim, stand: !StopsThere(swim));
            return;
        }
        (_settleSince, _settleLast, _settleStill, _settleReason) = (now, at, 0, reason);
        _sent = null;
        Send(Stand(at, swim));
    }

    // Последний бег — в место, где тоже «дошёл»: игра встанет там сама. «Стоять» поверх него — второй стоп подряд: следующую
    // команду (копание сразу после похода) игра тогда пропускала — на 1.3.6 «копание не началось» почти каждый раз
    // (или последняя — «стоять» здесь же: над местом прыжка)
    private bool StopsThere(bool swim)
        => !swim && _sent is { } last && (last.Move == DriveMove.Run && Reached(last.To, swim) is not null
                                          || last.Move == DriveMove.Stand && Flat(last.To, _at) < SameCommand);

    private DriveStep Settling(DateTime now, Position at, bool swim)
    {
        _settleStill = at.DistanceTo(_settleLast) < Still ? _settleStill + 1 : 0;
        _settleLast = at;
        if (_settleStill >= StillTicks || now - _settleSince!.Value >= SettleMax)
            Finish(DriveStatus.Arrived, _settleReason, at, swim, stand: false);
        return Emit();
    }

    private bool ArrivedAt(Position at, bool swim, float tolerance)
    {
        if (_options.Dive && swim)
            return at.DistanceTo(_goal) <= Math.Max(DiveTolerance, tolerance);
        if (Flat(at, _goal) > tolerance)
            return false;
        if (swim)
            return true;
        _goalFloor ??= _land.GoalFloor(_goal.X, _goal.Y, _goal.Height);
        if (_goalFloor is { Kind: FloorKind.Water })
            return true;
        return SameFloor(_land, at, _goalFloor?.Height ?? _goal.Height, tolerance);
    }

    /// <summary>
    /// Ноги на этаже пола цели (<paramref name="floorHeight"/>): перепад до <see cref="FloorGap"/> — да; больше допуска — нет; между
    /// ними (цель на крутом склоне, перс в трёх метрах по горизонтали) — да, только если у перса нет другого пола ближе к полу цели,
    /// чем тот, на котором он стоит (иначе он под плитой или мостом). Местность пола не знает — по допуску. Нужна и <see cref="AirDrive"/>.
    /// </summary>
    public static bool SameFloor(Land land, Position at, float floorHeight, float tolerance)
    {
        var gap = Math.Abs(at.Height - floorHeight);
        if (gap <= FloorGap)
            return true;
        return gap <= tolerance && (land.FloorNear(at.X, at.Y, floorHeight) is not { } near || Math.Abs(at.Height - near.Height) <= FloorGap);
    }

    // Где перс для сетки: плывёт — на поверхности (пол воды в сетке — поверхность, а перс на 1,4 м ниже: «начало вне сетки»). В броде
    // (вода мельче NavSettings.Ford) пол сетки — дно, там перс на своей высоте
    private Position MapPoint(Position at, bool swim)
        => swim && _land.WaterSurface(at.X, at.Y) is { } surface && surface > at.Height
           && (_land.GroundAt(at.X, at.Y) is not { } ground || surface - ground >= NavSettings.Ford)
            ? at with { Height = surface } : at;

    private bool Swimming(DriveHost host)
        => host.InWater ?? _land.WaterSurface(host.At.X, host.At.Y) is { } surface && surface - host.At.Height >= SwimDepth;

    // Точка для «плыть»: над водой — на 1,4 м ниже поверхности (или ниже, если сама точка ниже: цель на дне), не ниже дна; на
    // берегу и на мели дальше ShoreReach — не выше своей глубины: к точке выше себя игра плывёт медленнее (1.3.6: подъём 1,2 м
    // на 22 м — 2,65 м/с вместо 2,96)
    private Position SwimPoint(Position p, Position at)
    {
        var ground = _land.GroundAt(p.X, p.Y) ?? float.MinValue;
        var surface = _land.WaterSurface(p.X, p.Y);
        var height = surface is { } s && s - ground >= Land.WetDepth ? Math.Max(ground, Math.Min(s - SwimBelow, p.Height)) : p.Height;
        if (at.HorizontalDistanceTo(p) > ShoreReach)
            height = Math.Min(height, Math.Max(at.Height, (surface ?? at.Height) - SwimBelow));
        return p with { Height = height };
    }

    private static DriveCommand Stand(Position at, bool swim) => new(swim ? DriveMove.Swim : DriveMove.Stand, at);

    private void Send(DriveCommand command)
    {
        if (_sent is { } sent && sent.Move == command.Move && sent.To.DistanceTo(command.To) < SameCommand)
            return;
        _sent = _out = command;
    }

    // Конец — «стоять» (уже стоит после ожидания покоя — без новой команды: «привет» сразу за ней ждал бы её конца)
    private void Finish(DriveStatus status, string reason, Position at, bool swim, bool stand = true)
    {
        (_status, _reason) = (status, reason);
        if (stand)
        {
            _sent = null;
            Send(Stand(at, swim));
        }
        Log(status switch
        {
            DriveStatus.Arrived => $"Дошёл{About()}" + (reason.Length > 0 ? $" ({reason})" : ""),
            DriveStatus.Stopped => $"Остановлен{About()}",
            _ => $"Не дошёл{About()}: {reason}",
        });
    }

    private void Fail(string reason, Position at, bool swim) => Finish(DriveStatus.Failed, reason, at, swim);

    private string About() => _options.What.Length > 0 ? $" к {_options.What}" : "";

    private void Log(string line) => _log.Add(line);

    private void Down(string line)
    {
        _downLogged = true;
        Log(line);
    }

    private DriveStep Emit()
    {
        var step = _out is null && _log.Count == 0 && _build is null ? DriveStep.None : new DriveStep(_out, _log, _build);
        (_out, _build) = (null, null);
        if (_log.Count > 0)
            _log = new List<string>();
        return step;
    }

    // Все точки нового пути — у старого (с непройденной части), и наоборот
    private static bool Similar(NavRoute old, int next, NavRoute route)
    {
        var rest = old.Points.Skip(Math.Max(0, next - 1)).Select(p => p.At).ToList();
        var fresh = route.Points.Select(p => p.At).ToList();
        return fresh.All(p => Near(p, rest)) && rest.All(p => Near(p, fresh));
    }

    private static bool Near(Position p, List<Position> line)
    {
        if (line.Count == 1)
            return Flat(p, line[0]) <= SameRoute;
        for (var i = 1; i < line.Count; i++)
        {
            var (a, b) = (line[i - 1], line[i]);
            float dx = b.X - a.X, dy = b.Y - a.Y;
            var t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / Math.Max(1e-6f, dx * dx + dy * dy)));
            float px = a.X + t * dx - p.X, py = a.Y + t * dy - p.Y;
            if (px * px + py * py <= SameRoute * SameRoute)
                return true;
        }
        return false;
    }

    private static float Flat(Position a, Position b) => a.HorizontalDistanceTo(b);
}
