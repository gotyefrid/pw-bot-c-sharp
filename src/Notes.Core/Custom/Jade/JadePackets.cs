using System;

namespace Notes.Core.Custom.Jade;

/// <summary>
/// Пакеты лавки игрока (кота) для PW Classic 1.3.6. Чистые функции без памяти и игры:
/// точные байты проверяются тестами, отправляет их <see cref="JadeRuntime"/> через SendPacket.
/// Формат снят с C++-агента 3.1 (dllmain.cpp: OpenPlayerShop, BuyJadeDirect, ClosePlayerShop).
/// </summary>
public static class JadePackets
{
    /// <summary>Открыть лавку кота: 23 00 + role id (4 байта LE), всего 6 байт.</summary>
    public static byte[] Open(uint roleId)
    {
        var packet = new byte[6];
        packet[0] = 0x23;
        packet[1] = 0x00;
        BitConverter.GetBytes(roleId).CopyTo(packet, 2);
        return packet;
    }

    /// <summary>
    /// Купить яшму напрямую: 36 байт. +0 0x25, +2 0x13, +6 0x1A, +10 shop id,
    /// +22 число товаров = 1, +26 tid, +30 полка, +34 0x01; остальное нули.
    /// Цена в пакет не входит — её проверяет вызывающий по прочитанной лавке.
    /// </summary>
    public static byte[] Buy(uint shopId, uint slot, uint tid)
    {
        var packet = new byte[36];
        packet[0] = 0x25;
        packet[2] = 0x13;
        packet[6] = 0x1A;
        BitConverter.GetBytes(shopId).CopyTo(packet, 10);
        BitConverter.GetBytes(1u).CopyTo(packet, 22);
        BitConverter.GetBytes(tid).CopyTo(packet, 26);
        BitConverter.GetBytes(slot).CopyTo(packet, 30);
        packet[34] = 0x01;
        return packet;
    }

    /// <summary>Закрыть лавку: 24 00 13 00 00 00 (Escape не меняет host+0x1058, поэтому шлём пакет).</summary>
    public static byte[] Close()
    {
        return new byte[] { 0x24, 0x00, 0x13, 0x00, 0x00, 0x00 };
    }
}
