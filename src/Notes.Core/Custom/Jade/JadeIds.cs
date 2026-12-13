namespace Notes.Core.Custom.Jade;

/// <summary>
/// Справочные данные квеста «Безумный камень», проверенные на PW Classic 1.3.6.
/// Перенос pwmt/jade.hpp и jade.cpp: tid яшмы, пороги уровней, NPC и квадрат котов.
/// Никаких адресов памяти здесь нет — только игровые идентификаторы и координаты.
/// </summary>
public static class JadeIds
{
    public const int ColorCount = 5;
    public const int LevelCount = 4;

    // Пороги уровней персонажа: 30..40 — яшма 1, 41..60 — 2, 61..80 — 3, 81+ — 4.
    public const int MinCharacterLevel = 30;
    public const int Level2CharacterLevel = 41;
    public const int Level3CharacterLevel = 61;
    public const int Level4CharacterLevel = 81;

    // tid яшмы по базе https://dbase.pwclassic.net/items/<id>:
    // белая 5292..5295, зелёная 5299..5302, красная 5313..5316,
    // чёрная 5306..5309, жёлтая 5320..5323 (уровни 1..4).
    private static readonly uint[,] Tids =
    {
        { 5292u, 5299u, 5313u, 5306u, 5320u },
        { 5293u, 5300u, 5314u, 5307u, 5321u },
        { 5294u, 5301u, 5315u, 5308u, 5322u },
        { 5295u, 5302u, 5316u, 5309u, 5323u },
    };

    // Квадрат ЗГД, в котором ищутся коты-продавцы.
    public const float CatZoneMinX = 520.0f;
    public const float CatZoneMaxX = 540.0f;
    public const float CatZoneMinZ = 640.0f;
    public const float CatZoneMaxZ = 660.0f;

    private static readonly JadeNpc[] StartNpcs =
    {
        // 30..60.
        new JadeNpc("Хоу Жень Си", 530.0f, 641.0f),
        // 61..90. worldX/worldZ — только западная пара «Ду Жо»: северная и восточная
        // увели бы персонажа в другой район города.
        new JadeNpc("Ду Жо", 532.0f, 642.0f, worldX: 1330.1f, worldZ: 929.2f),
        // 91+.
        new JadeNpc("Ду Жо", 533.0f, 645.0f, worldX: 1332.3f, worldZ: 956.6f),
    };

    private static readonly JadeNpc[] DeliveryNpcs =
    {
        new JadeNpc("Кравец Чэнь Сиэр", 545.0f, 686.0f), // level % 10 == 0
        new JadeNpc("Торговец Фэй Тон", 545.0f, 683.0f),
        new JadeNpc("Ремесленник Ли Пин'эр", 564.0f, 674.0f),
        // Живой кузнец стоит на (1638.0,1328.6), а не в табличной UI-точке (1610,1320).
        new JadeNpc("Кузнец Тан Цзянь", 563.0f, 682.0f, worldX: 1638.0f, worldZ: 1328.6f),
        new JadeNpc("Аптекарь Линь Гэн", 559.0f, 687.0f),
        new JadeNpc("Кравец Ху Фанбэй", 522.0f, 648.0f),
        new JadeNpc("Торговец Фу Цзюньянь", 550.0f, 621.0f),
        new JadeNpc("Ремесленник Го Сянъэр", 555.0f, 621.0f),
        new JadeNpc("Аптекарь Лю Вэймянь", 546.0f, 623.0f),
        new JadeNpc("Кравец Вэнь Итин", 549.0f, 628.0f),
    };

    /// <summary>tid яшмы нужного уровня и цвета; 0 — уровня/цвета нет.</summary>
    public static uint Tid(JadeLevel level, JadeColor color)
    {
        return Tid((int)level, color);
    }

    /// <summary>tid яшмы уровня 1..4; 0 — уровня/цвета нет.</summary>
    public static uint Tid(int level, JadeColor color)
    {
        if (level < 1 || level > LevelCount)
            return 0;
        int colorIndex = (int)color;
        if (colorIndex < 0 || colorIndex >= ColorCount)
            return 0;
        return Tids[level - 1, colorIndex];
    }

    /// <summary>Уровень яшмы по уровню персонажа; <see cref="JadeLevel.None"/> — квест недоступен.</summary>
    public static JadeLevel LevelForCharacterLevel(int level)
    {
        if (level < MinCharacterLevel)
            return JadeLevel.None;
        if (level < Level2CharacterLevel)
            return JadeLevel.Level1;
        if (level < Level3CharacterLevel)
            return JadeLevel.Level2;
        if (level < Level4CharacterLevel)
            return JadeLevel.Level3;
        return JadeLevel.Level4;
    }

    public static bool QuestAvailable(int level)
    {
        return level >= MinCharacterLevel;
    }

    /// <summary>Стартовый NPC по уровню персонажа; null — квест недоступен.</summary>
    public static JadeNpc? StartNpcForLevel(int level)
    {
        if (level < MinCharacterLevel)
            return null;
        if (level <= 60)
            return StartNpcs[0];
        if (level <= 90)
            return StartNpcs[1];
        return StartNpcs[2];
    }

    /// <summary>NPC сдачи по уровню персонажа: уровень % 10.</summary>
    public static JadeNpc? DeliveryNpcForLevel(int level)
    {
        if (level < 0)
            return null;
        return DeliveryNpcs[level % 10];
    }

    public static bool IsCatZone(float x, float z)
    {
        return x >= CatZoneMinX && x <= CatZoneMaxX && z >= CatZoneMinZ && z <= CatZoneMaxZ;
    }

    /// <summary>Потолки цены по умолчанию для уровней 1..4 (как в настройках 3.1).</summary>
    public static uint[] CreateDefaultMaxPriceByLevel()
    {
        return new uint[] { 0u, 0u, 10000u, 30000u };
    }

    public static string ColorName(JadeColor color)
    {
        return color switch
        {
            JadeColor.White => "белая",
            JadeColor.Green => "зелёная",
            JadeColor.Red => "красная",
            JadeColor.Black => "чёрная",
            JadeColor.Yellow => "жёлтая",
            _ => "?",
        };
    }

    public static string ColorAccusative(JadeColor color)
    {
        return color switch
        {
            JadeColor.White => "белую",
            JadeColor.Green => "зелёную",
            JadeColor.Red => "красную",
            JadeColor.Black => "чёрную",
            JadeColor.Yellow => "жёлтую",
            _ => "яшму",
        };
    }

    public static string ColorTitle(JadeColor color)
    {
        return color switch
        {
            JadeColor.White => "Белая",
            JadeColor.Green => "Зелёная",
            JadeColor.Red => "Красная",
            JadeColor.Black => "Чёрная",
            JadeColor.Yellow => "Жёлтая",
            _ => "Яшма",
        };
    }
}
