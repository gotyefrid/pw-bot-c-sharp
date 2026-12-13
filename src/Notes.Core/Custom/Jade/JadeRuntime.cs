using System;
using Notes.Core.Actions;
using Notes.Core.Calls;
using Notes.Core.Memory;
using Notes.Core.Profiles;
using Notes.Core.World;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Живая часть автояшмы: чтение лавок котов и пакеты открытия/покупки/закрытия.
/// Пока только транспортные операции — боевой движок и подключение к режиму будут отдельно.
///
/// Пакеты отправляются через <see cref="GameCaller.SendRawPacket"/> (SendPacket игры), поэтому
/// для действий нужен GameCaller с правом вызова. Команды только на чтение работают и без него.
/// </summary>
public sealed class JadeRuntime
{
    private readonly IMemory _memory;
    private readonly GameRoots _roots;
    private readonly Func<byte[], CallResult>? _sendPacket;
    private readonly IGameKeys? _keys;
    private readonly PlayerShopReader _shops;
    private readonly ProfileData _profile;

    /// <param name="caller">Вызовы игры; null — только чтение (jade-shops/jade-read).</param>
    /// <param name="moduleBase">Начало exe клиента для проверки vtable контейнера лавки.</param>
    /// <param name="moduleSize">Размер exe клиента; 0 — проверяется только читаемость vtable.</param>
    /// <param name="nowMs">Монотонные миллисекунды (для тестов); null — часы процесса.</param>
    /// <param name="keys">Клавиши окна игры: после пакета 0x24 окно лавки закрывается Escape; null — только пакет.</param>
    public JadeRuntime(IMemory memory, GameRoots roots, ProfileData profile, GameCaller? caller,
        uint moduleBase = 0, uint moduleSize = 0, Func<ulong>? nowMs = null, IGameKeys? keys = null)
        : this(memory, roots, profile, caller is null ? null : caller.SendRawPacket,
            moduleBase, moduleSize, nowMs, keys)
    {
    }

    /// <summary>Для тестов: отправка пакета подменяется делегатом, без GameCaller.</summary>
    internal JadeRuntime(IMemory memory, GameRoots roots, ProfileData profile,
        Func<byte[], CallResult>? sendPacket, uint moduleBase, uint moduleSize,
        Func<ulong>? nowMs, IGameKeys? keys)
    {
        _memory = memory;
        _roots = roots;
        _profile = profile;
        _sendPacket = sendPacket;
        _keys = keys;
        _shops = new PlayerShopReader(memory, moduleBase, moduleSize, nowMs);
    }

    /// <summary>Профиль сервера, с которым создан рантайм (нужен вызывающему для проверок).</summary>
    public ProfileData Profile => _profile;

    /// <summary>Кот, лавку которого открывали последней; 0 — не открывали.</summary>
    public uint ActiveCatRoleId => _shops.ActiveCatRoleId;

    /// <summary>Shop id лавки, подтверждённой двумя снимками; 0 — ещё нет.</summary>
    public uint LastShopId => _shops.LastShopId;

    /// <summary>Коты рядом, которые торгуют (shopMode == 2).</summary>
    public System.Collections.Generic.List<PlayerShopView> ReadPlayerShops(WorldState world)
    {
        return _shops.ReadShops(world);
    }

    /// <summary>
    /// Открыть лавку кота пакетом 0x23. false — пакет не ушёл или персонаж не в мире.
    /// </summary>
    public bool Open(uint roleId, out string error)
    {
        error = "";
        if (roleId == 0)
        {
            error = "role id кота не задан";
            return false;
        }
        if (_sendPacket is null)
        {
            error = "вызовы игры не подключены";
            return false;
        }
        if (!_roots.TryHost(out uint host) || host == 0)
        {
            error = "персонаж не в мире";
            return false;
        }

        // Запоминаем id окна до пакета: если сервер не переключит витрину, чтение откажет.
        uint oldShopId = 0;
        try
        {
            _memory.TryReadUInt32(host + JadeOffsets.Host.ShopId, out oldShopId);
        }
        catch (MemoryAccessException)
        {
            oldShopId = 0;
        }
        _shops.NoteOpenSent(oldShopId, roleId);

        CallResult result = _sendPacket(BuildOpenPacket(roleId));
        if (!result.Ok)
        {
            error = result.Details.Length > 0 ? result.Details : "пакет 0x23 не отправлен";
            return false;
        }
        return true;
    }

    /// <summary>Открыть лавку кота; причину отказа — в <see cref="Open(uint, out string)"/>.</summary>
    public bool Open(uint roleId) => Open(roleId, out _);

    /// <summary>
    /// Прочитать открытую лавку. false — рано (grace/первый снимок) или окно показывает
    /// прошлую лавку; подробности в <paramref name="error"/>.
    /// </summary>
    public bool ReadOpenShop(uint hostAddress, uint catRoleId, out OpenShopView shop, out string error)
    {
        return _shops.ReadOpenShop(hostAddress, catRoleId, out shop, out error);
    }

    /// <summary>
    /// Купить одну яшму пакетом 0x25 (BuyJadeDirect). shopId — из host+0x1058,
    /// slot/tid/price — из прочитанной витрины; price лишь для лога, в пакет не входит.
    /// </summary>
    public bool Buy(uint shopId, uint slot, uint tid, uint price, out string error)
    {
        error = "";
        if (_sendPacket is null)
        {
            error = "вызовы игры не подключены";
            return false;
        }
        if (shopId == 0)
        {
            error = "shop id лавки не задан";
            return false;
        }
        if (tid == 0)
        {
            error = "tid яшмы не задан";
            return false;
        }

        CallResult result = _sendPacket(BuildBuyPacket(shopId, slot, tid));
        if (!result.Ok)
        {
            error = result.Details.Length > 0 ? result.Details : "пакет 0x25 не отправлен";
            return false;
        }

        _ = price; // цена проверена читателем лавки; в пакете её нет
        return true;
    }

    /// <summary>Купить яшму; причину отказа — в <see cref="Buy(uint, uint, uint, uint, out string)"/>.</summary>
    public bool Buy(uint shopId, uint slot, uint tid, uint price)
        => Buy(shopId, slot, tid, price, out _);

    /// <summary>
    /// Прочитать открытое окно разговора с NPC по смещениям <see cref="JadeOffsets.Dialog"/>.
    /// false — окно закрыто, пустое или не читается (для оркестратора это «диалога нет»).
    /// Варианты отдаются как есть, с цветовыми кодами: их снимает нормализация яшмы.
    /// </summary>
    public bool ReadDialog(out DialogView dialog, out string error)
    {
        dialog = new DialogView();
        error = "";
        if (!_roots.TryNpcDialog(out uint window))
        {
            error = "окно разговора с NPC закрыто";
            return false;
        }

        if (!_memory.TryReadUInt32(window + JadeOffsets.Dialog.Visible, out uint visible) ||
            (visible & 0xFF) == 0)
        {
            error = "окно разговора с NPC скрыто";
            return false;
        }

        if (!_memory.TryReadUInt32(window + JadeOffsets.Dialog.List, out uint list) || list == 0 ||
            !_memory.TryReadUInt32(list + JadeOffsets.Dialog.ListCount, out uint count) ||
            count == 0 ||
            !_memory.TryReadUInt32(list + JadeOffsets.Dialog.ListArray, out uint array) ||
            array == 0)
        {
            error = "варианты ответа ещё не загрузились";
            return false;
        }

        if (count > 32)
            count = 32;

        dialog.WindowId = window;
        dialog.WindowKind = 1;
        for (uint index = 0; index < count; index++)
        {
            string text = "";
            uint item = array + index * JadeOffsets.Dialog.ItemSize;
            if (_memory.TryReadUInt32(item + JadeOffsets.Dialog.ItemText, out uint textPtr) &&
                textPtr != 0)
            {
                try
                {
                    text = _memory.ReadUnicodeString(textPtr + JadeOffsets.Dialog.TextSkip, 128);
                }
                catch (MemoryAccessException)
                {
                    // Строку перестроили между чтением указателя и текста — вариант пустой.
                }
            }

            dialog.Options.Add(new DialogOption
            {
                Index = index,
                Text = text,
                TextHash = JadeDialog.Fnv1a64(JadeDialog.NormalizeDialogText(text)),
                Kind = JadeDialog.ClassifyDialogText(text),
            });
        }

        dialog.Open = true;
        dialog.Fingerprint = JadeDialog.DialogFingerprint(dialog.WindowId,
            dialog.WindowKind, dialog.Options);
        return true;
    }

    /// <summary>
    /// Закрыть лавку пакетом 0x24 и окно Win_PShop2 клавишей Escape. Как ClosePlayerShop
    /// в C++ 3.1: пакет закрывает торговлю на сервере, окно остаётся и перекрывает автопуть.
    /// false — пакет не ушёл или Esc не отправилась.
    /// </summary>
    public bool Close(out string error)
    {
        error = "";
        _shops.NoteClosed();
        if (_sendPacket is null)
        {
            error = "вызовы игры не подключены";
            return false;
        }

        CallResult result = _sendPacket(BuildClosePacket());
        bool packetOk = result.Ok;
        if (!packetOk)
            error = result.Details.Length > 0 ? result.Details : "пакет 0x24 не отправлен";

        CallResult escape = PressEscape();
        if (!escape.Ok)
            error = Join(error, escape.Details.Length > 0 ? escape.Details : "Esc не отправлена");
        return packetOk && escape.Ok;
    }

    /// <summary>Shop id открытой сейчас лавки (host + 0x1058); false — нет окна или не прочитался.</summary>
    public bool ReadShopId(out uint shopId, out string error)
    {
        shopId = 0;
        error = "";
        if (!_roots.TryHost(out uint host) || host == 0)
        {
            error = "персонаж не в мире";
            return false;
        }
        if (!_memory.TryReadUInt32(host + JadeOffsets.Host.ShopId, out shopId) || shopId == 0)
        {
            shopId = 0;
            error = "shop id открытой лавки не прочитан";
            return false;
        }
        return true;
    }

    private CallResult PressEscape()
    {
        if (_keys is null)
            return CallResult.Done;
        if (!KeyStroke.TryParse("Esc", out KeyStroke escape))
            return CallResult.Refused("клавиша Escape не разобралась");
        return _keys.Press(escape);
    }

    private static string Join(string left, string right)
        => left.Length == 0 ? right : right.Length == 0 ? left : left + "; " + right;

    /// <summary>Закрыть лавку; причину отказа — в <see cref="Close(out string)"/>.</summary>
    public bool Close() => Close(out _);

    /// <summary>Забыть открытую лавку (смена персонажа/сессии).</summary>
    public void Reset() => _shops.Reset();

    /// <summary>Пакет открытия лавки: 23 00 + role id LE (6 байт).</summary>
    public static byte[] BuildOpenPacket(uint roleId) => JadePackets.Open(roleId);

    /// <summary>Пакет покупки яшмы: 36 байт по BuyJadeDirect.</summary>
    public static byte[] BuildBuyPacket(uint shopId, uint slot, uint tid)
        => JadePackets.Buy(shopId, slot, tid);

    /// <summary>Пакет закрытия лавки: 24 00 13 00 00 00.</summary>
    public static byte[] BuildClosePacket() => JadePackets.Close();
}
