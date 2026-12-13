using System;
using System.Collections.Generic;
using System.Diagnostics;
using Notes.Core.Memory;
using Notes.Core.World;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Чтение лавок игроков (котов) по смещениям <see cref="JadeOffsets"/>: кто торгует рядом и что
/// лежит в открытой витрине. Только чтение памяти, вызовов игры нет.
///
/// Открытая лавка читается в два одинаковых снимка с паузой 250 мс: клиент успевает переложить
/// витрину после пакета 0x23, и первый снимок часто бывает старым или неполным. Повторные вызовы
/// не блокируют поток: первый возвращает false «ещё стабилизируется», следующий — готовый снимок.
/// </summary>
public sealed class PlayerShopReader
{
    // Больше товаров в лавке игрока клиент не показывает (как в C++ 3.1).
    private const uint MaxShopItems = 200;

    private static readonly Stopwatch DefaultClock = Stopwatch.StartNew();

    private readonly IMemory _memory;
    private readonly uint _moduleBase;
    private readonly uint _moduleSize;
    private readonly Func<ulong> _nowMs;

    // Состояние одной открытой лавки. Живёт между вызовами ReadOpenShop в одном процессе.
    private uint _activeCatRoleId;
    private uint _lastShopId;
    private bool _verifiedOpen;
    private bool _sameCatOpen;

    private bool _haveOpenedAt;
    private ulong _openedAtMs;

    private bool _havePending;
    private uint _pendingShopId;
    private List<ShopItemView> _pendingItems = new();
    private ulong _pendingAtMs;

    /// <param name="moduleBase">Начало exe клиента: по нему проверяется vtable контейнера лавки.</param>
    /// <param name="moduleSize">Размер exe клиента; 0 — границы неизвестны, проверяется только читаемость.</param>
    /// <param name="nowMs">Монотонные миллисекунды (для тестов); null — часы процесса.</param>
    public PlayerShopReader(IMemory memory, uint moduleBase = 0, uint moduleSize = 0,
        Func<ulong>? nowMs = null)
    {
        _memory = memory;
        _moduleBase = moduleBase;
        _moduleSize = moduleSize;
        _nowMs = nowMs ?? (() => (ulong)DefaultClock.ElapsedMilliseconds);
    }

    /// <summary>Последняя подтверждённая (два одинаковых снимка) лавка; 0 — ещё не читали.</summary>
    public uint LastShopId => _lastShopId;

    /// <summary>Лавка подтверждена двумя снимками; false — окно ещё не готово или сменилось.</summary>
    public bool VerifiedOpen => _verifiedOpen;

    /// <summary>Кот, лавку которого открывали последним (0 — не открывали).</summary>
    public uint ActiveCatRoleId => _activeCatRoleId;

    /// <summary>
    /// Коты рядом, которые торгуют (shopMode == 2). RoleId — WID игрока из снимка (+0x49C),
    /// name/position — оттуда же, shopId/itemCount — из его записи. Одинаковые role id
    /// схлопываются: остаётся запись с большим shop id/числом товаров (как в C++ 3.1).
    /// </summary>
    public List<PlayerShopView> ReadShops(WorldState world)
    {
        var result = new List<PlayerShopView>();
        var indexByRole = new Dictionary<uint, int>();

        foreach (PlayerInfo player in world.Players)
        {
            if (player.Address == 0 || string.IsNullOrWhiteSpace(player.Name))
                continue;

            if (!_memory.TryReadUInt32(player.Address + JadeOffsets.Player.ShopMode, out uint shopMode)
                || shopMode != 2)
                continue;

            _memory.TryReadUInt32(player.Address + JadeOffsets.Player.ShopId, out uint shopId);
            _memory.TryReadUInt32(player.Address + JadeOffsets.Player.ShopItemCount, out uint itemCount);

            uint roleId = player.Wid;
            uint key = roleId != 0 ? roleId : player.Address;
            var shop = new PlayerShopView
            {
                RoleId = roleId,
                Wid = player.Wid,
                Address = player.Address,
                Name = player.Name,
                // WorldState.Position: X, Height, Y; Vec3 яшмы: X, вверх, Z.
                Position = new Vec3(player.Position.X, player.Position.Height, player.Position.Y),
                InShopMode = true,
                ShopId = shopId,
                ItemCount = itemCount,
            };

            if (indexByRole.TryGetValue(key, out int seen))
            {
                PlayerShopView old = result[seen];
                // Та же запись встретилась дважды: берём ту, где лавка «новее» (shop id или товаров больше).
                if (shopId <= old.ShopId && itemCount <= old.ItemCount)
                    continue;
                result[seen] = shop;
            }
            else
            {
                indexByRole[key] = result.Count;
                result.Add(shop);
            }
        }

        return result;
    }

    /// <summary>
    /// Прочитать открытую лавку. false — рано (grace после 0x23, первый снимок, витрину ещё
    /// перекладывает) или окно показывает прошлую лавку; причина в <paramref name="error"/>.
    /// true — <paramref name="shop"/> подтверждён двумя одинаковыми снимками.
    /// </summary>
    public bool ReadOpenShop(uint hostAddress, uint catRoleId, out OpenShopView shop, out string error)
    {
        shop = new OpenShopView { CatWid = catRoleId };
        error = "";

        if (hostAddress == 0)
        {
            error = "персонаж не в мире";
            return false;
        }

        ulong now = _nowMs();
        if (_haveOpenedAt && now >= _openedAtMs && now - _openedAtMs < 1000)
        {
            error = "лавка ещё открывается (прошло меньше секунды после пакета 0x23)";
            return false;
        }

        if (!_memory.TryReadUInt32(hostAddress + JadeOffsets.Host.ShopId, out uint shopId) || shopId == 0)
        {
            error = "shop id открытой лавки не найден (host+0x1058 = 0)";
            return false;
        }

        // Ту же лавку можно перечитывать, не открывая заново; чужую/прошлую — нельзя.
        _sameCatOpen = catRoleId != 0 && catRoleId == _activeCatRoleId && _verifiedOpen
                       && shopId == _lastShopId;
        if (!_sameCatOpen && _lastShopId != 0 && shopId == _lastShopId)
        {
            error = $"окно показывает прошлую лавку (shop id 0x{shopId:X8} не сменился)";
            return false;
        }

        if (!_memory.TryReadUInt32(hostAddress + JadeOffsets.PlayerShop.Container, out uint container)
            || container == 0)
        {
            error = "контейнер лавки не найден (host+0x10D4 = 0)";
            return false;
        }

        if (!_memory.TryReadUInt32(container, out uint vtable) || !IsModuleAddress(vtable))
        {
            error = $"контейнер лавки не похож на объект игры (vtable 0x{vtable:X8})";
            return false;
        }

        if (!_memory.TryReadUInt32(container + JadeOffsets.PlayerShop.Count, out uint count))
        {
            error = "число товаров в лавке не прочитано";
            return false;
        }
        if (count > MaxShopItems)
        {
            error = $"подозрительное число товаров в лавке: {count} (больше {MaxShopItems})";
            return false;
        }
        if (count == 0)
        {
            error = "лавка пуста";
            return false;
        }

        if (!ReadItems(container, count, out List<ShopItemView> items, out error))
            return false;

        if (!_havePending || shopId != _pendingShopId || !SameItems(_pendingItems, items))
        {
            _havePending = true;
            _pendingShopId = shopId;
            _pendingItems = items;
            _pendingAtMs = now;
            error = $"лавка ещё не стабилизировалась (первый снимок, товаров {items.Count})";
            return false;
        }

        if (now < _pendingAtMs || now - _pendingAtMs < 250)
        {
            error = "ждём второй снимок лавки (250 мс)";
            return false;
        }

        _verifiedOpen = true;
        _lastShopId = shopId;
        _activeCatRoleId = catRoleId;
        _sameCatOpen = false;
        shop = new OpenShopView
        {
            CatWid = catRoleId,
            ShopId = shopId,
            Items = items,
        };
        return true;
    }

    /// <summary>Запомнить отправку 0x23: grace 1 с и запрет принять старое окно по shop id.</summary>
    public void NoteOpenSent(uint hostShopIdBefore, uint catRoleId)
    {
        // Если сервер не переключит витрину, ReadOpenShop увидит тот же shop id и откажет.
        _lastShopId = hostShopIdBefore;
        _activeCatRoleId = catRoleId;
        _verifiedOpen = false;
        _sameCatOpen = false;
        _haveOpenedAt = true;
        _openedAtMs = _nowMs();
        ClearPending();
    }

    /// <summary>Начали закрывать лавку: подтверждение снимается, окно должно исчезнуть.</summary>
    public void NoteClosed()
    {
        _verifiedOpen = false;
        _sameCatOpen = false;
        ClearPending();
    }

    /// <summary>Забыть всё: смена персонажа/сессии или перезапуск чтения.</summary>
    public void Reset()
    {
        _activeCatRoleId = 0;
        _lastShopId = 0;
        _verifiedOpen = false;
        _sameCatOpen = false;
        _haveOpenedAt = false;
        _openedAtMs = 0;
        ClearPending();
    }

    private bool ReadItems(uint container, uint count, out List<ShopItemView> items, out string error)
    {
        items = new List<ShopItemView>();
        error = "";

        if (!_memory.TryReadUInt32(container + JadeOffsets.PlayerShop.ItemArray, out uint itemArray)
            || itemArray == 0)
        {
            error = "массив предметов лавки не найден";
            return false;
        }

        // Полки есть не у всех клиентов/лавок: без них товар читается, но покупать по нему нельзя.
        _memory.TryReadUInt32(container + JadeOffsets.PlayerShop.GoodArray, out uint goodArray);

        for (uint i = 0; i < count; i++)
        {
            if (!_memory.TryReadUInt32(itemArray + i * 4, out uint item) || item == 0)
                continue;

            if (!_memory.TryReadUInt32(item + JadeOffsets.PlayerShop.Entry.Tid, out uint tid) || tid == 0)
                continue;

            _memory.TryReadUInt32(item + JadeOffsets.PlayerShop.Entry.Price, out uint price);

            uint stock = 1;
            if (_memory.TryReadUInt32(item + JadeOffsets.PlayerShop.Entry.Count, out uint readStock))
                stock = readStock;

            var row = new ShopItemView
            {
                Tid = tid,
                Price = price,
                Count = stock,
                SlotKnown = false,
            };

            if (goodArray != 0)
            {
                uint record = goodArray + JadeOffsets.PlayerShop.GoodStride * i;
                if (_memory.TryReadUInt32(record + JadeOffsets.PlayerShop.Good.Slot, out uint slot))
                {
                    row.Slot = slot;
                    row.SlotKnown = true;
                }
            }

            items.Add(row);
        }

        if (items.Count == 0)
        {
            error = "товары лавки не прочитаны";
            return false;
        }
        return true;
    }

    private bool IsModuleAddress(uint address)
    {
        if (_moduleBase != 0 && _moduleSize != 0)
            return address >= _moduleBase && address - _moduleBase < _moduleSize;

        // Границы модуля не передали (например, старый вызов): требуем хотя бы читаемый адрес образа.
        return address >= 0x00400000 && address < 0x80000000
               && _memory.TryRead(address, new byte[4], 4);
    }

    private static bool SameItems(List<ShopItemView> before, List<ShopItemView> after)
    {
        if (before.Count != after.Count)
            return false;

        for (int i = 0; i < before.Count; i++)
        {
            ShopItemView a = before[i];
            ShopItemView b = after[i];
            if (a.Tid != b.Tid || a.Price != b.Price || a.Count != b.Count
                || a.Slot != b.Slot || a.SlotKnown != b.SlotKnown)
                return false;
        }
        return true;
    }

    private void ClearPending()
    {
        _havePending = false;
        _pendingShopId = 0;
        _pendingItems = new List<ShopItemView>();
        _pendingAtMs = 0;
    }
}
