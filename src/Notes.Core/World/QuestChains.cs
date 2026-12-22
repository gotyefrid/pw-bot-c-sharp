using System.Collections.Generic;
using System.Linq;

namespace Notes.Core.World;

/// <summary>
/// Связи задания для цепочек (из записи задания): что сервер выдаёт сразу после сдачи (<see cref="Next"/>, 0 — нет), какие
/// задания надо сдать раньше (<see cref="Previous"/>, при <see cref="AnyPrevious"/> хватит одного), каким классам можно (пусто —
/// любому).
/// </summary>
public sealed record QuestLink(int Id, int Next, IReadOnlyList<int> Previous, bool AnyPrevious, IReadOnlyList<int> Classes);

/// <summary>Чем кончается цепочка: последним звеном, развилкой (выбирает игрок) или кольцом (звено ссылается назад).</summary>
public enum QuestChainEnd { End, Fork, Ring }

/// <summary>
/// Цепочка задания: звенья по порядку (пройденные, само задание, будущие), боковые тупики и «любой из» в прошлом (показать
/// серым), чем кончается и ветки развилки на конце.
/// </summary>
public sealed record QuestChain(IReadOnlyList<int> Links, IReadOnlyList<int> Side, QuestChainEnd End, IReadOnlyList<int> Branches);

/// <summary>
/// Цепочки заданий по связям всех заданий игры: связь берётся из обоих полей — «следующее после сдачи» и «предыдущие» (у
/// большинства «следующих» обратной ссылки нет).
/// </summary>
public sealed class QuestChains
{
    private readonly Dictionary<int, QuestLink> _links;
    private readonly Dictionary<int, List<int>> _after = [];
    private readonly Dictionary<int, List<int>> _before = [];

    public QuestChains(IEnumerable<QuestLink> links)
    {
        _links = links.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var l in _links.Values)
        {
            if (_links.ContainsKey(l.Next))
                Link(l.Id, l.Next);
            foreach (var p in l.Previous.Where(_links.ContainsKey))
                Link(p, l.Id);
        }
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
    /// Назад — все предыдущие (слияние — обе ветки); «хватит одного» — сданное, иначе варианты сбоку и дальше назад не идём.
    /// Вперёд — пока путь один; на развилке сданная ветка или ровно одна продолжающаяся (тупики — сбоку), иначе конец «развилка».
    /// </summary>
    public QuestChain Path(int id, int? cls, ICollection<int> done)
    {
        var seen = new HashSet<int> { id };
        var side = new List<int>();
        var back = new List<int>();
        Back(id, cls, done, seen, back, side, 0);

        var links = new List<int>(back) { id };
        var end = QuestChainEnd.End;
        var branches = new List<int>();
        for (var at = id; ;)
        {
            var next = Next(at, cls);
            if (next.Count == 0)
                break;
            if (next.Any(seen.Contains))
            {
                end = QuestChainEnd.Ring;
                break;
            }
            var go = next.Count == 1 ? next[0] : Choose(next, cls, done);
            if (go is null)
            {
                end = QuestChainEnd.Fork;
                branches.AddRange(next);
                break;
            }
            side.AddRange(next.Where(n => n != go));
            seen.UnionWith(next);
            links.Add(go.Value);
            at = go.Value;
        }
        return new QuestChain(links, side, end, branches);
    }

    // Ветка развилки: сданная; нет — единственная, у которой есть продолжение; иначе выбирает игрок (null)
    private int? Choose(List<int> next, int? cls, ICollection<int> done)
    {
        var taken = next.Where(done.Contains).ToList();
        if (taken.Count == 1)
            return taken[0];
        var alive = next.Where(n => Next(n, cls).Count > 0).ToList();
        return alive.Count == 1 ? alive[0] : null;
    }

    // Предыдущие звенья раньше своих следующих
    private void Back(int id, int? cls, ICollection<int> done, HashSet<int> seen, List<int> back, List<int> side, int depth)
    {
        var before = Before(id, cls).Where(p => !seen.Contains(p)).ToList();
        if (before.Count > 1 && _links[id].AnyPrevious)
        {
            var chosen = before.FirstOrDefault(done.Contains);
            if (chosen == 0)
            {
                side.AddRange(before);
                seen.UnionWith(before);
                return;
            }
            before = [chosen];
        }
        seen.UnionWith(before);
        // Глубже — данные с ошибкой: цепочек длиннее нескольких десятков нет
        if (depth >= MaxDepth)
            return;
        foreach (var p in before)
        {
            Back(p, cls, done, seen, back, side, depth + 1);
            back.Add(p);
        }
    }

    private const int MaxDepth = 200;

    private List<int> Next(int id, int? cls) => Of(_after, id, cls);
    private List<int> Before(int id, int? cls) => Of(_before, id, cls);

    private List<int> Of(Dictionary<int, List<int>> map, int id, int? cls)
        => map.TryGetValue(id, out var list) ? list.Where(n => Fits(n, cls)).ToList() : [];

    private bool Fits(int id, int? cls) => cls is not { } c || _links[id].Classes.Count == 0 || _links[id].Classes.Contains(c);
}
