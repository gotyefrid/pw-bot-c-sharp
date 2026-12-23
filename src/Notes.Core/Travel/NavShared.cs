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
/// препятствиями у каждой свой. Держит общее тот, кто загрузил часть: выгрузили все — память отдана.
/// </summary>
internal static class NavShared
{
    private sealed class MeshEntry
    {
        public (NavSettings Settings, NavLink[] Links, DtMeshData? Data)? Built;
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
    /// Кусок без препятствий: собран раньше с теми же параметрами и переходами — копия, иначе <paramref name="build"/>. Тот же кусок собирает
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
            entry.Built ??= (settings, links.ToArray(), build());
            var (forSettings, forLinks, data) = entry.Built.Value;
            if (!forLinks.SequenceEqual(links) || forSettings != settings)
                return build();
            return data is null ? null : Copy(data);
        }
        finally
        {
            Monitor.Exit(entry);
        }
    }

    // Своё у сетки — то, что Detour меняет, когда связывает куски: первая связь многоугольника и концы переходов (вершины)
    private static DtMeshData Copy(DtMeshData from) => new()
    {
        header = from.header,
        polys = Array.ConvertAll(from.polys, p => new DtPoly(p)),
        verts = from.header.offMeshConCount > 0 ? (float[])from.verts.Clone() : from.verts,
        detailMeshes = from.detailMeshes,
        detailVerts = from.detailVerts,
        detailTris = from.detailTris,
        bvTree = from.bvTree,
        offMeshCons = from.offMeshCons,
        polyBounds = from.polyBounds,
    };
}
