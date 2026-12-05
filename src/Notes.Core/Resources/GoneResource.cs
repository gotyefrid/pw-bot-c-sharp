using System;
using System.Collections.Generic;
using Notes.Core.World;

namespace Notes.Core.Resources;

/// <summary>Ресурс, который пропал у нас на глазах (ближе <see cref="SpotBook.SureVisible"/>): выкопали мы или кто-то другой.</summary>
/// <param name="At">Где он лежал.</param>
/// <param name="Time">Когда пропал: первый снимок без него (время снимка).</param>
/// <param name="Who">«мы», «другой»; пусто — сервер не показывает полоску копания, кто выкопал — не видно.</param>
public sealed record GoneResource(string Name, Position At, DateTime Time, string Who);

/// <summary>Что блокнот ресурсов видел сам: какие ресурсы пропали у нас на глазах. Обход ждёт у точки их появления.</summary>
public interface IGoneResources
{
    /// <summary>
    /// Ресурсы, пропавшие у нас на глазах (этой копией бота) не дальше <paramref name="radius"/> м по карте от
    /// <paramref name="center"/> и с тех пор не появлявшиеся. Время пропажи из общего файла (от других копий) сюда не идёт.
    /// </summary>
    IReadOnlyList<GoneResource> GoneNear(Position center, float radius);
}
