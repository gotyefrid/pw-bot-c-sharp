# DotRecast в Notes

Исходники [DotRecast](https://github.com/ikpil/DotRecast) (C#-перевод Recast & Detour, лицензия Zlib — `LICENSE.txt`), модули
Core, Recast, Detour, TileCache — под .NET Framework 4.8. Навсетка для пути по земле (`src/Notes.Core/Travel`).

Наши правки (в коде помечены `Notes:`):
- `Compat/Net48.cs` — заменители того, чего нет в net48 (`MathF`, `Math.Clamp`, `Index`/`Range` и т. п.); вызовы `Math.Clamp`,
  `Array.Fill`, `float.IsFinite`, `HashCode.Combine`, `MemoryMarshal.CreateSpan` переведены на `RcCompat`; три места в `RcIO`,
  `RcByteBuffer` — без перегрузок со `Span`.
- `TileCache/DtTileCacheObstacle`, `DtTileCache` — у препятствия-цилиндра свой вид пола (`area`): 0 — непроходимо, как в
  оригинале, иначе — проходимо со своей ценой (агр мобов). Разметка в два прохода: непроходимое не перекрывается.
- `TileCache/DtTileCacheBuilder.MarkCylinderArea` — проходимый вид пола не делает проходимой непроходимую клетку.
- `TileCache/DtTileCache.AddTile`, `RemoveTile` — куски подгружаются и выгружаются при живых препятствиях: новый кусок
  получают препятствия, которые его задевают; выгруженный забывается в препятствиях и в очереди перестройки (в оригинале
  препятствие знает только куски, что были при его постановке, а `Update` после выгрузки падал на «Invalid tile salt»).
- `TileCache/DtTileCacheBuilder.RemoveVertex` — ошибка перевода: ребро дыры переносилось из чужих ячеек (`[(n − 1) · 3] + 1`
  вместо `[(n − 1) · 3 + 1]`), `Triangulate` выходил за массив — кусок не загружался.
- `TileCache/DtTileCacheBuilder.AddUniqueLast` — у области больше 16 соседей: лишние не записываются (в оригинале — выход за
  массив; на настоящих картах — у области земли среди колец полосы у стен).
- `Detour/DtDetour.DT_OFFMESH_CON_CLIMB`, `DtNavMesh.BaseOffMeshLinks`, `ConnectExtOffMeshLinks`, `DtNavMeshBuilder.CreateNavMeshData` —
  концы переходов (off-mesh) ищутся с допуском по высоте 1,5 м, а не ступенька: сетка без detail-mesh врёт по высоте до 1,25 м в
  городе, переход молча не связывался. Дальше 7 м по высоте (`DT_OFFMESH_CON_FLOOR`) — другой этаж, не связываются: многоугольник
  находится по коробке, и конец перехода у подножия цеплялся за склон на 14 м выше.
- `Detour/DtNavMeshBuilder.CreateNavMeshData`, `DtNavMesh.ConnectExtOffMeshLinks` — у куска +2 связи на каждый переход (конец в
  соседнем куске в оригинале места не получал: на склоне с сотней переходов связи кончались, кусок не загружался); связей не
  хватило — конец не связывается, а не выход за массив.
