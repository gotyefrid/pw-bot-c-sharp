namespace Notes.Core.Custom.Jade;

/// <summary>
/// Смещения памяти для лавок игроков (котов) на PW Classic 1.3.6, x86.
/// Проверены в C++-агенте 3.1 (профиль pwclassic136.json, запись 02.11.2026) и перенесены сюда,
/// чтобы не менять общий профиль сервера под одну задачу. Host — это персонаж в мире
/// (<see cref="Notes.Core.World.WorldState.Host"/>.Address), а не запись кота в списке игроков.
///
/// Как найти заново на новом клиенте:
/// 1. Подойти к коту и открыть его лавку. Найти в памяти перса указатель на контейнер лавки
///    (host + 0x10D4): по нему лежит витрина с товарами. У контейнера +0x18 — число товаров,
///    +0xC — массив указателей на предметы, +0x24 — записи полок (шаг 0x10).
/// 2. В предмете: +0xC tid, +0x14 остаток, +0x1C цена. В записи полки: +0 — номер ячейки.
/// 3. У кота в списке игроков: +0x660 режим лавки (2 — торгует), +0x66C shop id,
///    +0x670 число товаров. Role id/Wid кота — +0x49C (в C#-снимке это PlayerInfo.Wid).
/// 4. Shop id уже открытой лавки лежит у перса: host + 0x1058.
/// 5. Проверка — Probe: jade-shops, jade-open, jade-read. Если смещения съехали, читать
///    контейнер лавки и сравнивать с окном игры (число товаров, tid, цена, полка).
/// </summary>
public static class JadeOffsets
{
    /// <summary>Открытая лавка игрока: контейнер витрины у персонажа.</summary>
    public static class PlayerShop
    {
        /// <summary>host + 0x10D4 → контейнер открытой лавки (CWndBooth или подобный объект).</summary>
        public const uint Container = 0x10D4;

        /// <summary>container + 0x18 → сколько товаров в витрине (не больше 200).</summary>
        public const uint Count = 0x18;

        /// <summary>container + 0xC → массив указателей на предметы (по 4 байта).</summary>
        public const uint ItemArray = 0xC;

        /// <summary>container + 0x24 → массив записей полок; шаг <see cref="GoodStride"/>.</summary>
        public const uint GoodArray = 0x24;

        /// <summary>Шаг записи полки в массиве хороших товаров.</summary>
        public const uint GoodStride = 0x10;

        /// <summary>Поля предмета в витрине кота.</summary>
        public static class Entry
        {
            /// <summary>item + 0xC → tid предмета (яшма: 5292..5323).</summary>
            public const uint Tid = 0xC;

            /// <summary>item + 0x14 → остаток в стопке (сколько можно купить).</summary>
            public const uint Count = 0x14;

            /// <summary>item + 0x1C → цена за штуку (как в окне лавки).</summary>
            public const uint Price = 0x1C;
        }

        /// <summary>Поля записи полки.</summary>
        public static class Good
        {
            /// <summary>good + 0x0 → номер ячейки товара в витрине (slot для пакета покупки).</summary>
            public const uint Slot = 0x0;
        }
    }

    /// <summary>Кот в списке игроков (запись CECElsePlayer).</summary>
    public static class Player
    {
        /// <summary>player + 0x660 → режим лавки: 2 — персонаж торгует (лавка открыта).</summary>
        public const uint ShopMode = 0x660;

        /// <summary>player + 0x66C → shop id его лавки.</summary>
        public const uint ShopId = 0x66C;

        /// <summary>player + 0x670 → сколько товаров в его лавке.</summary>
        public const uint ShopItemCount = 0x670;

        /// <summary>player + 0x49C → role id (WID персонажа в C#-снимке мира).</summary>
        public const uint RoleId = 0x49C;
    }

    /// <summary>Персонаж в мире.</summary>
    public static class Host
    {
        /// <summary>host + 0x1058 → shop id открытой сейчас лавки; 0 — окно закрыто.</summary>
        public const uint ShopId = 0x1058;
    }

    /// <summary>
    /// Журнал заданий и координаты NPC на карте: UI→мир. Коэффициенты из профиля C++ 3.1
    /// pwclassic136, проверены живыми походами к NPC яшмы. При обновлении клиента менять здесь;
    /// в общий профиль сервера не переносим, чтобы не трогать его под одну задачу.
    /// Как найти заново: взять в журнале заданий UI-точку NPC (X/Z) и сравнить с его мировой
    /// позицией в снимке мира у двух разных NPC — из двух пар считается scale и offset.
    /// </summary>
    public static class Map
    {
        /// <summary>worldX = ScaleX * uiX + OffsetX.</summary>
        public const float WorldScaleX = 9.3286f;
        public const float WorldOffsetX = -3642.04f;

        /// <summary>worldZ = ScaleZ * uiZ + OffsetZ.</summary>
        public const float WorldScaleZ = 9.77f;
        public const float WorldOffsetZ = -5343.14f;
    }

    /// <summary>
    /// Окно разговора с NPC (CDlgNPC) на PW Classic 1.3.6. Смещения из профиля C++ 3.1
    /// (dialog.visible/list/listCount), проверены на живом диалоге Ду Жо 11.12.2026:
    /// список вариантов — dialog+0x254, число — list+0x188, массив строк — list+0x17C,
    /// шаг записи 0x818, указатель на текст — в начале записи, сам текст UTF-16 через 2 байта.
    /// В C#-профиле сервера эти поля пустые, поэтому читаем отдельно здесь.
    /// </summary>
    public static class Dialog
    {
        /// <summary>dialog + 0x90 → байт «окно показано» (читаем dword, смотрим младший байт).</summary>
        public const uint Visible = 0x90;

        /// <summary>dialog + 0x254 → элемент-список вариантов ответа.</summary>
        public const uint List = 0x254;

        /// <summary>list + 0x188 → сколько вариантов в списке (не больше 32).</summary>
        public const uint ListCount = 0x188;

        /// <summary>list + 0x17C → массив записей вариантов.</summary>
        public const uint ListArray = 0x17C;

        /// <summary>Шаг записи варианта в массиве.</summary>
        public const uint ItemSize = 0x818;

        /// <summary>item + 0 → указатель на текст варианта (UTF-16 начинается через 2 байта).</summary>
        public const uint ItemText = 0x0;

        /// <summary>Сдвиг UTF-16 текста от указателя: перед строкой 2 байта служебного поля.</summary>
        public const uint TextSkip = 2;
    }
}
