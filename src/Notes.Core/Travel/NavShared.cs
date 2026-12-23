using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using DotRecast.Detour;

namespace Notes.Core.Travel;

/// <summary>
/// Общее для сеток процесса: группа в одном месте держит один квадрат в шести <see cref="NavMap"/>. Часть склада читается один раз, кусок
/// без препятствий собирается один раз (это почти всё время загрузки), каждая сетка получает копию со своими связями; кусок с
/// препятствиями у каждой свой. Держит общее тот, кто загрузил часть: выгрузили все — память отдана. Отдельного образца нет: он удваивал бы
/// куски персонажа, который в квадрате один, а процесс 32-битный.
/// </summary>
internal static class NavShared
{
    private sealed class MeshEntry
    {
        // С чем собран; null — ещё не собирали
        public (NavSettings Settings, IReadOnlyList<NavLink> Links)? For;
        public bool Empty;
        // У кого кусок сейчас есть: копию можно снять с любого
        public readonly List<WeakReference<DtMeshData>> Holders = new();
    }

    // Частей у карты — до 16 на квадрат: пустые записи выгруженных не копятся
    private static readonly ConcurrentDictionary<string, WeakReference<NavPart?>> Parts = new(StringComparer.OrdinalIgnoreCase);
    // Ключ — сам массив сжатого слоя: он один на всех, пока общая часть
    private static readonly ConditionalWeakTable<byte[], MeshEntry> Meshes = new();

    /// <summary>Часть склада; её уже держит другая сетка — та же. Нет в складе — null (не запоминается).</summary>
    public static NavPart? Part(string key, Func<NavPart?> read)
    {
        var entry = Parts.GetOrAdd(key, _ => new WeakReference<NavPart?>(null));
        lock (entry)
        {
            if (entry.TryGetTarget(out var have) && have is not null)
                return have;
            var part = read();
            entry.SetTarget(part);
            return part;
        }
    }

    /// <summary>
    /// Кусок без препятствий: собран раньше с теми же параметрами и переходами и ещё жив у какой-то сетки — копия, иначе <paramref name="build"/>. Тот же кусок собирает
    /// другая сетка — ждём её: это не дольше, чем собрать самим. Замок один, внутри других не берём.
    /// </summary>
    public static DtMeshData? Mesh(byte[] layer, NavSettings settings, IReadOnlyList<NavLink> links, Func<DtMeshData?> build)
    {
        var entry = Meshes.GetOrCreateValue(layer);
        // Не lock: шестеро идут по кускам шаг в шаг, и он крутился бы в ожидании каждого. Сон — первый уходит вперёд, остальные догоняют копиями
        while (!Monitor.TryEnter(entry))
            Thread.Sleep(1);
        try
        {
            if (entry.For is { } made && (made.Settings != settings || !made.Links.SequenceEqual(links)))
                return build();
            if (entry.Empty)
                return null;
            DtMeshData? live = null;
            entry.Holders.RemoveAll(h =>
            {
                if (!h.TryGetTarget(out var data))
                    return true;
                live ??= data;
                return false;
            });
            var mine = live is null ? build() : Copy(live);
            entry.For ??= (settings, links);
            if (mine is null)
                entry.Empty = true;
            else
                entry.Holders.Add(new WeakReference<DtMeshData>(mine));
            return mine;
        }
        finally
        {
            Monitor.Exit(entry);
        }
    }

    // Своё у сетки — то, что Detour меняет, когда связывает куски: первая связь многоугольника (AddTile ставит её заново) и концы
    // переходов (вершины). Хозяин from в это время может их менять — концы берём не у него, а из самих переходов
    private static DtMeshData Copy(DtMeshData from)
    {
        var verts = from.verts;
        if (from.header.offMeshConCount > 0)
        {
            verts = (float[])verts.Clone();
            foreach (var con in from.offMeshCons)
                for (var end = 0; end < 2; end++)
                {
                    var v = from.polys[con.poly].verts[end] * 3;
                    (verts[v], verts[v + 1], verts[v + 2]) = (con.pos[end].X, con.pos[end].Y, con.pos[end].Z);
                }
        }
        return new DtMeshData
        {
            header = from.header,
            polys = Array.ConvertAll(from.polys, p => new DtPoly(p)),
            verts = verts,
            detailMeshes = from.detailMeshes,
            detailVerts = from.detailVerts,
            detailTris = from.detailTris,
            bvTree = from.bvTree,
            offMeshCons = from.offMeshCons,
            polyBounds = from.polyBounds,
        };
    }
}
