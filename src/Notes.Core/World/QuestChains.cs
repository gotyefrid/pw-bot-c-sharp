using System;
using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.World;

/// <summary>
/// Связи задания для цепочек (из записи задания): что сервер выдаёт сразу после сдачи (<see cref="Next"/>, 0 — нет), какие
/// задания надо сдать раньше (<see cref="Previous"/>; <see cref="LeastPrevious"/> — сколько из них минимум, 0 — все), каким
/// классам можно (пусто — любому).
/// </summary>
public sealed record QuestLink(int Id, int Next, IReadOnlyList<int> Previous, int LeastPrevious, IReadOnlyList<int> Classes)
{
    /// <summary>
    /// Повторная покупка: за деньги и сколько угодно раз — то же, что уже дало предыдущее задание («Рейс» после задания о полёте).
    /// Цепочку не продолжает, автосбор не берёт; поставить в очередь отдельной строкой может игрок.
    /// </summary>
    public bool Repurchase { get; init; }
}

/// <summary>Чем кончается цепочка: последним звеном, развилкой (выбирает игрок) или кольцом (звено ссылается назад).</summary>
public enum QuestChainEnd { End, Fork, Ring }

/// <summary>
/// Цепочка задания: звенья по порядку (предыдущие раньше следующих; от любого звена — тот же список, кроме развилок), боковые
/// тупики и «любой из» в прошлом (показать серым), чем кончается и ветки развилки на конце.
/// </summary>
public sealed record QuestChain(IReadOnlyList<int> Links, IReadOnlyList<int> Side, QuestChainEnd End, IReadOnlyList<int> Branches);

/// <summary>
/// Цепочки заданий по связям всех заданий игры: связь берётся из обоих полей — «следующее после сдачи» и «предыдущие» (у
/// большинства «следующих» обратной ссылки нет). Держит только задания со связями.
/// </summary>
public sealed class QuestChains
{
    private readonly Dictionary<int, QuestLink> _links;
    // Номера всех заданий таблицы (и без связей): есть ли такое задание в игре
    private readonly HashSet<int> _all;
    private readonly Dictionary<int, List<int>> _after = [];
    private readonly Dictionary<int, List<int>> _before = [];
    // Обязательные предыдущие — только из записи («предыдущие», с LeastPrevious); после кого сервер выдаёт задание само
    // («следующее» у них) — «одно из»: выдаётся после любого
    private readonly Dictionary<int, List<int>> _required = [];
    private readonly Dictionary<int, List<int>> _givers = [];
    // Классы заданий с ограничением по классу (и вне цепочек: одиночное задание тоже бывает классовым)
    private readonly Dictionary<int, IReadOnlyList<int>> _classes;

    private readonly HashSet<int> _repurchases;

    public QuestChains(IEnumerable<QuestLink> links)
    {
        var all = links.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
        _all = [.. all.Keys];
        _repurchases = [.. all.Values.Where(l => l.Repurchase).Select(l => l.Id)];
        _classes = all.Values.Where(l => l.Classes.Count > 0).ToDictionary(l => l.Id, l => l.Classes);
        foreach (var l in all.Values)
        {
            if (all.ContainsKey(l.Next) && l.Next != l.Id)
            {
                Link(l.Id, l.Next);
                Add(_givers, l.Next, l.Id);
            }
            foreach (var p in l.Previous.Where(p => all.ContainsKey(p) && p != l.Id))
            {
                Link(p, l.Id);
                Add(_required, l.Id, p);
            }
        }
        _links = all.Values.Where(l => _after.ContainsKey(l.Id) || _before.ContainsKey(l.Id)).ToDictionary(l => l.Id);
    }

    /// <summary>Такое задание есть в полной таблице игры.</summary>
    public bool Exists(int id) => _all.Contains(id);

    /// <summary>Повторная покупка того, что уже дало предыдущее задание (<see cref="QuestLink.Repurchase"/>).</summary>
    public bool Repurchase(int id) => _repurchases.Contains(id);

    /// <summary>
    /// Задание — ветка развилки, где выбор не сделан (ни одна ветка не сдана и не взята — <paramref name="chosen"/>): ветки развилки;
    /// иначе null. Выбирает игрок: автосбор такое задание не ставит.
    /// </summary>
    public IReadOnlyList<int>? Choice(int id, int? cls, ICollection<int> chosen)
    {
        foreach (var before in Before(id, cls))
            if (Path(before, cls, chosen) is { End: QuestChainEnd.Fork } path && path.Branches.Contains(id) && !path.Branches.Any(chosen.Contains))
                return path.Branches;
        return null;
    }

    private void Link(int from, int to)
    {
        if (from == to)
            return;
        Add(_after, from, to);
        Add(_before, to, from);
    }

    private static void Add(Dictionary<int, List<int>> map, int key, int value)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        if (!list.Contains(value))
            list.Add(value);
    }

    /// <summary>
    /// Цепочка задания <paramref name="id"/> для класса <paramref name="cls"/> (null — любой) при сданных <paramref name="done"/>.
    /// Назад — все предыдущие из записи (слияние — обе ветки); «хватит N из предыдущих» и «выдаётся после любого из» (связь
    /// «следующее» от нескольких) — сданные или уже в цепочке, иначе варианты сбоку и дальше назад не идём. Вперёд — пока путь один, у каждого звена — и его остальные предыдущие; на развилке сданная ветка
    /// или ровно одна продолжающаяся (тупики — сбоку), иначе конец «развилка».
    /// </summary>
    public QuestChain Path(int id, int? cls, ICollection<int> done)
    {
        var members = new List<int>();
        var side = new List<int>();
        Back(id, cls, done, members, side, 0);

        var end = QuestChainEnd.End;
        var branches = new List<int>();
        List<int> order;
        while (true)
        {
            // Дальше — от последнего звена по порядку: обычно это само задание или выбранное следующее; у кольца с продолжением
            // (звено вернулось назад и пошло дальше) — то, от которого идёт продолжение
            order = Order(members, cls);
            var all = Onward(order[order.Count - 1], cls);
            var next = all.Where(n => !members.Contains(n)).ToList();
            if (next.Count == 0)
            {
                // Все следующие уже в цепочке — ссылка назад
                if (all.Count > 0)
                    end = QuestChainEnd.Ring;
                break;
            }
            // Следующее, до которого дойдём и через другое следующее, — не ветка, а звено дальше (474 нужны и 735, и 472 после него)
            if (next.Count > 1)
            {
                var reach = next.ToDictionary(n => n, n => Reach(n, cls));
                var direct = next.Where(n => !next.Any(o => o != n && reach[o].ContainsKey(n))).ToList();
                if (direct.Count > 0)
                    next = direct;
            }
            // Ветки потом сходятся в звене, которому нужны все, — это не выбор: цепочка идёт через все ветки до него
            if (next.Count > 1 && Meet(next, cls) is { } meet)
            {
                var withAll = new List<int>(members);
                var aside = new List<int>();
                Back(meet, cls, done, withAll, aside, 0);
                if (next.All(withAll.Contains))
                {
                    members = withAll;
                    side.AddRange(aside);
                    continue;
                }
            }
            var go = next.Count == 1 ? next[0] : Choose(next, cls, done);
            if (go is null)
            {
                end = QuestChainEnd.Fork;
                branches.AddRange(next);
                break;
            }
            side.AddRange(next.Where(n => n != go));
            Back(go.Value, cls, done, members, side, 0);
        }
        return new QuestChain(order, side.Distinct().Where(s => !members.Contains(s)).ToList(), end, branches);
    }

    // Ближайшее звено, куда ведут все ветки (меньше всего шагов от самой дальней ветки, потом от всех вместе); нет — null
    private int? Meet(List<int> branches, int? cls)
    {
        var reach = branches.Select(b => Reach(b, cls)).ToList();
        return reach[0].Keys.Where(n => reach.All(r => r.ContainsKey(n)))
            .OrderBy(n => reach.Max(r => r[n])).ThenBy(n => reach.Sum(r => r[n])).ThenBy(n => n).Select(n => (int?)n).FirstOrDefault();
    }

    // Куда ведёт звено вперёд и за сколько шагов (с ним самим)
    private Dictionary<int, int> Reach(int from, int? cls)
    {
        var steps = new Dictionary<int, int> { [from] = 0 };
        var queue = new Queue<int>([from]);
        while (queue.Count > 0 && steps.Count < MaxDepth)
        {
            var at = queue.Dequeue();
            foreach (var n in Onward(at, cls).Where(n => !steps.ContainsKey(n)))
            {
                steps[n] = steps[at] + 1;
                queue.Enqueue(n);
            }
        }
        return steps;
    }

    // Ветка развилки: сданная; нет — единственная, у которой есть продолжение; иначе выбирает игрок (null)
    private int? Choose(List<int> next, int? cls, ICollection<int> done)
    {
        var taken = next.Where(done.Contains).ToList();
        if (taken.Count == 1)
            return taken[0];
        var alive = next.Where(n => Onward(n, cls).Count > 0).ToList();
        return alive.Count == 1 ? alive[0] : null;
    }

    // Звено и все его нужные предыдущие вглубь (в members — после своих предыдущих)
    private void Back(int id, int? cls, ICollection<int> done, List<int> members, List<int> side, int depth)
    {
        // Глубже — данные с ошибкой: цепочек длиннее нескольких десятков нет
        if (members.Contains(id) || depth >= MaxDepth)
            return;
        var required = Of(_required, id, cls);
        var before = required;
        var least = _links.TryGetValue(id, out var link) ? link.LeastPrevious : 0;
        if (least > 0 && least < required.Count)
            before = OneOf(required, least, done, members, side);
        // Выдаётся после любого из нескольких — тот, что уже в цепочке или сдан; иначе выбирает игрок
        var givers = Of(_givers, id, cls).Where(g => !required.Contains(g)).ToList();
        before = before.Concat(givers.Count == 1 ? givers : OneOf(givers, 1, done, members, side)).ToList();
        // Звено — в цепочку до обхода: кольцо не уводит назад бесконечно; порядок наводит Order
        members.Add(id);
        foreach (var p in before)
            Back(p, cls, done, members, side, depth + 1);
    }

    private const int MaxDepth = 200;

    // Нужно least из вариантов: те, что уже в цепочке или сданы, остальные — сбоку; их меньше — выбирает игрок: все сбоку
    private static List<int> OneOf(List<int> variants, int least, ICollection<int> done, List<int> members, List<int> side)
    {
        var have = variants.Where(p => members.Contains(p) || done.Contains(p)).ToList();
        if (have.Count < least)
            have.Clear();
        side.AddRange(variants.Except(have));
        return have;
    }

    // Предыдущие раньше следующих; из готовых к ходу — меньший номер (один порядок, с какого звена ни открой); кольцо рвём на
    // меньшем номере
    private List<int> Order(List<int> members, int? cls)
    {
        var set = new HashSet<int>(members);
        var waits = members.ToDictionary(m => m, m => Before(m, cls).Count(set.Contains));
        var ready = new SortedSet<int>(members.Where(m => waits[m] == 0));
        var order = new List<int>(members.Count);
        while (order.Count < members.Count)
        {
            var m = ready.Count > 0 ? ready.Min : waits.Where(w => w.Value > 0).Min(w => w.Key);
            ready.Remove(m);
            waits[m] = -1;
            order.Add(m);
            foreach (var n in Next(m, cls).Where(n => set.Contains(n) && waits[n] > 0))
                if (--waits[n] == 0)
                    ready.Add(n);
        }
        return order;
    }

    private List<int> Next(int id, int? cls) => Of(_after, id, cls);
    // Куда цепочка идёт дальше: повторная покупка — не продолжение
    private List<int> Onward(int id, int? cls) => Next(id, cls).Where(n => !_repurchases.Contains(n)).ToList();
    private List<int> Before(int id, int? cls) => Of(_before, id, cls);

    private List<int> Of(Dictionary<int, List<int>> map, int id, int? cls)
        => map.TryGetValue(id, out var list) ? list.Where(n => Fits(n, cls)).ToList() : [];

    /// <summary>Задание подходит классу <paramref name="cls"/> (null — любой; задания нет в таблице — подходит).</summary>
    public bool Fits(int id, int? cls) => cls is not { } c || !_classes.TryGetValue(id, out var classes) || classes.Contains(c);

    /// <summary>
    /// Класс <paramref name="cls"/> когда-нибудь дойдёт до задания: оно ему подходит, и нужные до него сданы (<paramref name="done"/>)
    /// или тоже достижимы. «Рейс» открыт всем, но только после задания о полёте своей расы: чужой расе его не дадут никогда.
    /// </summary>
    public bool CanReach(int id, int? cls, ICollection<int> done) => cls is null || CanReach(id, cls, done, []);

    private bool CanReach(int id, int? cls, ICollection<int> done, Dictionary<int, bool> known)
    {
        if (done.Contains(id))
            return true;
        if (known.TryGetValue(id, out var was))
            return was;
        // Пока считаем — «дойдёт»: кольцо назад само себя не запрещает
        known[id] = true;
        return known[id] = Fits(id, cls) && Opened(id, p => CanReach(p, cls, done, known));
    }

    // Нужные до задания открыты: предыдущие из записи (все или сколько хватит), нет их — хоть одно из тех, после кого его выдают
    private bool Opened(int id, Func<int, bool> open)
    {
        if (_required.TryGetValue(id, out var required))
        {
            var least = _links.TryGetValue(id, out var link) ? link.LeastPrevious : 0;
            return required.Count(open) >= (least > 0 && least < required.Count ? least : required.Count);
        }
        return !_givers.TryGetValue(id, out var givers) || givers.Any(open);
    }
}
