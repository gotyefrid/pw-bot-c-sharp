using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Notes.Core.Logging;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Котобаза https://dbase.pwclassic.net/cats: 20 страниц предметов
/// (/cats/item/&lt;tid&gt;?server=classic, 5 цветов × 4 уровня), разбор HTML,
/// кэш на 5 минут и план закупки. Сеть всегда уходит в Task.Run: тик бота
/// не ждёт HTTP. При полном сбое прежние предложения и план сохраняются.
/// </summary>
public sealed class JadeMarket
{
    public const string DefaultHost = "dbase.pwclassic.net";
    public const string DefaultServer = "classic";
    public const string UserAgent = "PW-Multitool/4.0";

    private const int TimeoutMs = 8000;
    private const ulong CacheTtlMs = 300000; // 5 минут
    private const uint PriceTolerancePercent = 10;
    private const float DistanceEpsilon = 0.001f;

    private static readonly Stopwatch DefaultClock = Stopwatch.StartNew();

    private readonly object _lock = new();
    private readonly ILogger? _log;
    private readonly Func<ulong> _nowMs;
    private readonly Func<uint, string> _fetchPage;

    private List<JadeOffer> _offers = new();
    private JadeShoppingPlan _plan = new();
    private bool _ready;
    private ulong _lastRefreshMs;
    private Task<bool>? _refreshTask;
    private string _lastWarning = "";
    private int _lastPagesRequested;
    private int _lastPagesFailed;

    static JadeMarket()
    {
        // .NET Framework 4.8 по умолчанию может не включить TLS 1.2.
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
    }

    public JadeMarket(ILogger? log = null, Func<ulong>? nowMs = null)
        : this(log, nowMs, null)
    {
    }

    /// <summary>Для тестов: подменить часы и загрузку страницы, не трогая сеть.</summary>
    internal JadeMarket(ILogger? log, Func<ulong>? nowMs, Func<uint, string>? fetchPage)
    {
        _log = log;
        _nowMs = nowMs ?? (() => (ulong)DefaultClock.ElapsedMilliseconds);
        _fetchPage = fetchPage ?? FetchPage;
    }

    /// <summary>Кэш уже заполнен хотя бы одним успешным обновлением.</summary>
    public bool Ready
    {
        get
        {
            lock (_lock)
                return _ready;
        }
    }

    /// <summary>Монотонное время последнего успешного обновления, мс.</summary>
    public ulong LastRefreshMs
    {
        get
        {
            lock (_lock)
                return _lastRefreshMs;
        }
    }

    /// <summary>Последнее предупреждение котобазы; пусто — ошибок не было.</summary>
    public string LastWarning
    {
        get
        {
            lock (_lock)
                return _lastWarning;
        }
    }

    /// <summary>Сколько страниц предметов запрашивалось в последнем обновлении (обычно 20).</summary>
    public int LastPagesRequested
    {
        get
        {
            lock (_lock)
                return _lastPagesRequested;
        }
    }

    /// <summary>Сколько страниц в последнем обновлении не разобралось (сеть, пустая или битая вёрстка).</summary>
    public int LastPagesFailed
    {
        get
        {
            lock (_lock)
                return _lastPagesFailed;
        }
    }

    /// <summary>Снимок предложений: копия, чтобы оркестратор не видел полузамену.</summary>
    public List<JadeOffer> Offers
    {
        get
        {
            lock (_lock)
                return new List<JadeOffer>(_offers);
        }
    }

    /// <summary>Последний построенный план. При ошибке обновления остаётся прежним.</summary>
    public JadeShoppingPlan Plan
    {
        get
        {
            lock (_lock)
                return _plan;
        }
    }

    /// <summary>
    /// Обновляет котобазу, если кэш старше 5 минут, и строит план для текущего
    /// уровня/позиции. Сеть не блокирует вызывающий поток: HTTP идёт в Task.Run.
    /// Ошибка не затирает прошлый план — возвращается он же, в <see cref="LastWarning"/>
    /// появляется причина.
    /// </summary>
    public Task<JadeShoppingPlan> RefreshIfStaleAsync(int characterLevel, Vec3 playerPosition)
    {
        Task<bool> refresh;
        lock (_lock)
        {
            ulong now = _nowMs();
            if (_ready && now >= _lastRefreshMs && now - _lastRefreshMs < CacheTtlMs)
            {
                _plan = BuildPlanCore(characterLevel, playerPosition, _offers);
                return Task.FromResult(_plan);
            }

            refresh = _refreshTask ?? StartRefreshLocked();
        }

        return FinishRefreshAsync(refresh, characterLevel, playerPosition);
    }

    /// <summary>
    /// Перечитать котобазу по кнопке, не глядя на возраст кэша. Сеть не блокирует
    /// вызывающий поток; при сбое прежние предложения и план сохраняются.
    /// </summary>
    public Task<JadeShoppingPlan> RefreshNowAsync(int characterLevel, Vec3 playerPosition)
    {
        Task<bool> refresh;
        lock (_lock)
        {
            // Завершённая задача могла ещё не очиститься: начинаем новую.
            refresh = _refreshTask is { IsCompleted: false } running
                ? running
                : StartRefreshLocked();
        }

        return FinishRefreshAsync(refresh, characterLevel, playerPosition);
    }

    /// <summary>
    /// План по текущему кэшу предложений. Синхронный и дешёвый: сеть не трогает.
    /// </summary>
    public JadeShoppingPlan BuildPlan(int characterLevel, Vec3 playerPosition)
    {
        lock (_lock)
        {
            _plan = BuildPlanCore(characterLevel, playerPosition, _offers);
            return _plan;
        }
    }

    /// <summary>
    /// Чистый расчёт плана по готовым предложениям. Медиана минимальных цен
    /// продавцов + 10 %, затем отбрасывание price=0/count=0 и слишком дорогих.
    /// Сортировка стабильная: расстояние до персонажа, затем цена.
    /// </summary>
    public static JadeShoppingPlan BuildPlan(int characterLevel, Vec3 playerPosition,
        IEnumerable<JadeOffer> offers)
    {
        return BuildPlanCore(characterLevel, playerPosition, offers ?? new JadeOffer[0]);
    }

    /// <summary>
    /// Разбор страницы /cats/item/&lt;tid&gt;. Берёт только лавки в квадрате котов;
    /// цена и остаток — первые две ячейки class="text-center". Пробелы и &amp;nbsp;
    /// внутри цены не разделяют число: «4 890» и «14&amp;nbsp;490» читаются как 4890/14490.
    /// </summary>
    public static bool ParseItemPage(string html, uint tid, out List<JadeOffer> offers,
        out string error)
    {
        offers = new List<JadeOffer>();
        error = "";
        if (string.IsNullOrEmpty(html))
        {
            error = "пустой HTML страницы предмета " + TidText(tid);
            return false;
        }

        int cursor = 0;
        while ((cursor = html.IndexOf("<tr", cursor, StringComparison.Ordinal)) >= 0)
        {
            int rowEnd = html.IndexOf("</tr>", cursor, StringComparison.Ordinal);
            if (rowEnd < 0)
                break;

            string row = html.Substring(cursor, rowEnd - cursor);
            cursor = rowEnd + "</tr>".Length;

            int ownerLink = row.IndexOf("/cats/cat/", StringComparison.Ordinal);
            if (ownerLink < 0)
                continue;

            int idIndex = ownerLink + "/cats/cat/".Length;
            if (!TryReadUnsigned(row, ref idIndex, out uint catId) || catId == 0)
                continue;

            int ownerOpen = row.IndexOf('>', idIndex);
            if (ownerOpen < 0)
                continue;
            int ownerClose = row.IndexOf("</a>", ownerOpen + 1, StringComparison.Ordinal);
            if (ownerClose < 0)
                continue;
            string owner = DecodeEntities(
                row.Substring(ownerOpen + 1, ownerClose - ownerOpen - 1)).Trim();

            int shopLink = row.IndexOf("/cats/cat/", ownerClose, StringComparison.Ordinal);
            if (shopLink < 0)
                continue;
            int shopOpen = row.IndexOf('>', shopLink);
            if (shopOpen < 0)
                continue;
            int shopClose = row.IndexOf("</a>", shopOpen + 1, StringComparison.Ordinal);
            if (shopClose < 0)
                continue;
            string title = DecodeEntities(
                row.Substring(shopOpen + 1, shopClose - shopOpen - 1)).Trim();

            const string clipMarker = "data-clipboard-text=\"";
            int clip = row.IndexOf(clipMarker, shopClose, StringComparison.Ordinal);
            if (clip < 0)
                continue;
            int clipStart = clip + clipMarker.Length;
            int clipEnd = row.IndexOf('"', clipStart);
            if (clipEnd < 0)
                continue;
            if (!ParseTwoInts(row.Substring(clipStart, clipEnd - clipStart),
                    out int x, out int z))
            {
                continue;
            }
            if (!JadeIds.IsCatZone(x, z))
                continue;

            int cellCursor = clipEnd;
            if (!ParseCellInt(row, ref cellCursor, out uint price))
                continue;
            if (!ParseCellInt(row, ref cellCursor, out uint count))
                continue;
            if (price == 0 || count == 0)
                continue;

            offers.Add(new JadeOffer
            {
                CatId = catId,
                Title = title,
                Owner = owner,
                X = x,
                Z = z,
                Tid = tid,
                Price = price,
                Count = count,
            });
        }

        if (offers.Count == 0)
        {
            error = "на странице предмета " + TidText(tid) + " нет лавок в ЗГД";
            return false;
        }
        return true;
    }

    private Task<bool> StartRefreshLocked()
    {
        Task<bool> task = Task.Run(RefreshCore);
        _refreshTask = task;
        return task;
    }

    private async Task<JadeShoppingPlan> FinishRefreshAsync(Task<bool> refresh,
        int characterLevel, Vec3 playerPosition)
    {
        try
        {
            await refresh.ConfigureAwait(false);
        }
        catch
        {
            // RefreshCore ловит ошибки сам; сюда попадать не должны.
        }

        lock (_lock)
        {
            if (ReferenceEquals(_refreshTask, refresh))
                _refreshTask = null;
            // При неудаче _offers остались прежними — план не теряется.
            _plan = BuildPlanCore(characterLevel, playerPosition, _offers);
            return _plan;
        }
    }

    private bool RefreshCore()
    {
        var offers = new List<JadeOffer>();
        int failed = 0;
        int requested = 0;
        string lastError = "";

        for (int level = 1; level <= JadeIds.LevelCount; level++)
        {
            for (int color = 0; color < JadeIds.ColorCount; color++)
            {
                uint tid = JadeIds.Tid(level, (JadeColor)color);
                if (tid == 0)
                    continue;
                requested++;

                try
                {
                    string html = _fetchPage(tid);
                    if (ParseItemPage(html, tid, out List<JadeOffer> pageOffers,
                            out string parseError))
                    {
                        offers.AddRange(pageOffers);
                    }
                    else
                    {
                        failed++;
                        lastError = parseError;
                    }
                }
                catch (Exception exception)
                {
                    failed++;
                    lastError = exception.Message;
                }
            }
        }

        lock (_lock)
        {
            _lastPagesRequested = requested;
            _lastPagesFailed = failed;
            if (offers.Count == 0)
            {
                _lastWarning = "котобаза: предложения яшмы не получены (страниц с ошибкой: " +
                               failed.ToString(CultureInfo.InvariantCulture) + ")" +
                               (lastError.Length == 0 ? "" : ": " + lastError);
                _log?.Warning(_lastWarning);
                return false;
            }

            _offers = offers;
            _ready = true;
            _lastRefreshMs = _nowMs();
            _lastWarning = "";
            return true;
        }
    }

    private string FetchPage(uint tid)
    {
        string url = "https://" + DefaultHost + "/cats/item/" +
                     tid.ToString(CultureInfo.InvariantCulture) + "?server=" + DefaultServer;
        using var web = new TimeoutWebClient { Encoding = Encoding.UTF8 };
        web.Headers[HttpRequestHeader.UserAgent] = UserAgent;
        string html = web.DownloadString(url);
        if (html.Length == 0)
            throw new WebException("пустой ответ базы котов");
        return html;
    }

    private sealed class TimeoutWebClient : WebClient
    {
        protected override WebRequest GetWebRequest(Uri address)
        {
            var request = (HttpWebRequest)base.GetWebRequest(address)!;
            request.Timeout = TimeoutMs;
            request.ReadWriteTimeout = TimeoutMs;
            return request;
        }
    }

    private static JadeShoppingPlan BuildPlanCore(int characterLevel, Vec3 playerPosition,
        IEnumerable<JadeOffer> offers)
    {
        var plan = new JadeShoppingPlan
        {
            CharacterLevel = characterLevel,
            JadeLevel = (int)JadeIds.LevelForCharacterLevel(characterLevel),
        };
        plan.Valid = plan.JadeLevel != 0;
        if (!plan.Valid)
            return plan;

        List<JadeOffer> source = offers as List<JadeOffer> ?? new List<JadeOffer>(offers);
        for (int colorIndex = 0; colorIndex < JadeIds.ColorCount; colorIndex++)
        {
            JadeItemPlan item = plan.Items[colorIndex];
            item.Color = (JadeColor)colorIndex;
            item.Tid = JadeIds.Tid(plan.JadeLevel, item.Color);

            // Рыночная цена — медиана минимальных цен котов на этот tid.
            // Один кот с несколькими стопками не должен давить рынок.
            var minBySeller = new Dictionary<ulong, uint>();
            for (int index = 0; index < source.Count; index++)
            {
                JadeOffer offer = source[index];
                if (offer.Tid != item.Tid || offer.Price == 0 || offer.Count == 0)
                    continue;

                ulong seller;
                if (offer.CatId != 0)
                    seller = offer.CatId;
                else if (offer.CatWid != 0)
                    seller = 0x100000000UL | offer.CatWid;
                else
                    seller = 0x200000000UL | (uint)index;

                if (!minBySeller.TryGetValue(seller, out uint seen) || offer.Price < seen)
                    minBySeller[seller] = offer.Price;
            }

            var prices = new List<uint>(minBySeller.Values);
            prices.Sort();

            uint referencePrice = 0;
            if (prices.Count > 0)
            {
                if (prices.Count < 3)
                {
                    referencePrice = prices[0];
                }
                else if ((prices.Count & 1) == 1)
                {
                    referencePrice = prices[prices.Count / 2];
                }
                else
                {
                    ulong left = prices[prices.Count / 2 - 1];
                    ulong right = prices[prices.Count / 2];
                    referencePrice = (uint)((left + right) / 2);
                }
            }

            ulong cap = referencePrice == 0
                ? 0
                : ((ulong)referencePrice * (100 + PriceTolerancePercent) + 99) / 100;
            item.AvgPrice = cap > uint.MaxValue ? uint.MaxValue : (uint)cap;

            var filtered = new List<JadeOffer>();
            foreach (JadeOffer offer in source)
            {
                if (offer.Tid != item.Tid || offer.Price == 0 || offer.Count == 0)
                    continue;
                if (item.AvgPrice == 0 || offer.Price > item.AvgPrice)
                    continue;
                filtered.Add(offer);
            }

            // OrderBy стабилен, как std::stable_sort в C++. Отдельный компаратор
            // повторяет допуск 0.001 м: почти равные расстояния решает цена.
            var comparer = new OfferDistanceComparer(playerPosition);
            foreach (JadeOffer offer in filtered.OrderBy(offer => offer, comparer))
                item.Offers.Add(offer);

            if (item.Offers.Count > 0)
                item.Chosen = 0;
        }

        return plan;
    }

    private sealed class OfferDistanceComparer : IComparer<JadeOffer>
    {
        private readonly Vec3 _player;

        public OfferDistanceComparer(Vec3 player)
        {
            _player = player;
        }

        public int Compare(JadeOffer? left, JadeOffer? right)
        {
            if (ReferenceEquals(left, right))
                return 0;
            if (left is null)
                return -1;
            if (right is null)
                return 1;

            float leftDistance = _player.DistanceXZ(new Vec3(left.X, 0.0f, left.Z));
            float rightDistance = _player.DistanceXZ(new Vec3(right.X, 0.0f, right.Z));
            if (Math.Abs(leftDistance - rightDistance) > DistanceEpsilon)
                return leftDistance < rightDistance ? -1 : 1;
            return left.Price.CompareTo(right.Price);
        }
    }

    private static bool ParseCellInt(string row, ref int cursor, out uint value)
    {
        value = 0;
        const string marker = "class=\"text-center\"";
        int markerIndex = row.IndexOf(marker, cursor, StringComparison.Ordinal);
        if (markerIndex < 0)
            return false;

        int open = row.IndexOf('>', markerIndex);
        if (open < 0)
            return false;
        int close = row.IndexOf('<', open + 1);
        if (close < 0)
            return false;

        // В ячейке цены встречается «4 890» и «14&nbsp;490»: пробелы не разделяют
        // поля, поэтому цифры склеиваются, а пробелы/сущности пропускаются.
        string decoded = DecodeEntities(row.Substring(open + 1, close - open - 1)).Trim();
        ulong number = 0;
        bool any = false;
        foreach (char ch in decoded)
        {
            if (ch >= '0' && ch <= '9')
            {
                number = number * 10 + (uint)(ch - '0');
                if (number > uint.MaxValue)
                    return false;
                any = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                continue;
            }
            else
            {
                return false;
            }
        }

        if (!any)
            return false;

        value = (uint)number;
        cursor = close;
        return true;
    }

    private static bool ParseTwoInts(string text, out int first, out int second)
    {
        first = 0;
        second = 0;
        int index = 0;
        if (!TryReadUnsigned(text, ref index, out uint a))
            return false;
        if (!TryReadUnsigned(text, ref index, out uint b))
            return false;
        first = (int)a;
        second = (int)b;
        return true;
    }

    private static bool TryReadUnsigned(string text, ref int index, out uint value)
    {
        value = 0;
        while (index < text.Length && (text[index] < '0' || text[index] > '9'))
            index++;
        if (index >= text.Length)
            return false;

        ulong number = 0;
        while (index < text.Length && text[index] >= '0' && text[index] <= '9')
        {
            number = number * 10 + (uint)(text[index] - '0');
            if (number > uint.MaxValue)
                return false;
            index++;
        }
        value = (uint)number;
        return true;
    }

    private static string DecodeEntities(string text)
    {
        if (text.IndexOf('&') < 0)
            return text;

        var result = new StringBuilder(text.Length);
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] != '&')
            {
                result.Append(text[index]);
                continue;
            }

            int semi = text.IndexOf(';', index + 1);
            if (semi < 0 || semi - index > 12)
            {
                result.Append('&');
                continue;
            }

            string entity = text.Substring(index + 1, semi - index - 1);
            switch (entity)
            {
                case "amp":
                    result.Append('&');
                    break;
                case "lt":
                    result.Append('<');
                    break;
                case "gt":
                    result.Append('>');
                    break;
                case "quot":
                    result.Append('"');
                    break;
                case "apos":
                    result.Append('\'');
                    break;
                case "nbsp":
                    result.Append(' ');
                    break;
                default:
                    if (entity.Length > 1 && entity[0] == '#' &&
                        TryParseCodePoint(entity, out int codePoint))
                    {
                        result.Append(char.ConvertFromUtf32(codePoint));
                    }
                    else
                    {
                        result.Append(text, index, semi - index + 1);
                    }
                    break;
            }
            index = semi;
        }
        return result.ToString();
    }

    private static bool TryParseCodePoint(string entity, out int codePoint)
    {
        codePoint = 0;
        bool hex = entity.Length > 1 && (entity[1] == 'x' || entity[1] == 'X');
        int index = hex ? 2 : 1;
        if (index >= entity.Length)
            return false;

        long value = 0;
        for (; index < entity.Length; index++)
        {
            char ch = entity[index];
            int digit;
            if (ch >= '0' && ch <= '9')
                digit = ch - '0';
            else if (hex && ch >= 'a' && ch <= 'f')
                digit = 10 + ch - 'a';
            else if (hex && ch >= 'A' && ch <= 'F')
                digit = 10 + ch - 'A';
            else
                return false;

            value = value * (hex ? 16 : 10) + digit;
            if (value > 0x10FFFF)
                return false;
        }

        if (value <= 0 || value > 0x10FFFF)
            return false;
        if (value >= 0xD800 && value <= 0xDFFF)
            return false;

        codePoint = (int)value;
        return true;
    }

    private static string TidText(uint tid)
    {
        return tid.ToString(CultureInfo.InvariantCulture);
    }
}
