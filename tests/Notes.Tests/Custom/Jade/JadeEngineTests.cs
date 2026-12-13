using Notes.Core.Custom.Jade;
using Notes.Core.World;
using Xunit;

namespace Notes.Tests.Custom.Jade;

/// <summary>
/// Чистые преобразования боевого движка: координаты снимка ↔ мира, табличная точка NPC
/// и распознавание яшмового задания в журнале. Без памяти клиента и без бота.
/// </summary>
public class JadeEngineTests
{
    [Fact]
    public void PositionMapsToJadeWorldAxesAndBack()
    {
        var position = new Position(1330.1f, 220.5f, 929.2f);

        Vec3 point = JadeEngine.ToVec3(position);

        Assert.Equal(1330.1f, point.X);
        Assert.Equal(220.5f, point.Y);
        Assert.Equal(929.2f, point.Z);
        Assert.Equal(position, JadeEngine.ToPosition(point));
    }

    [Fact]
    public void ExplicitWorldPointWinsOverUiCoordinates()
    {
        var npc = new JadeNpc("Ду Жо", 532.0f, 642.0f, worldX: 1330.1f, worldZ: 929.2f);

        Assert.True(JadeEngine.TablePoint(npc, 220.0f, out Vec3 point, out bool exact));

        Assert.True(exact);
        Assert.Equal(1330.1f, point.X);
        Assert.Equal(220.0f, point.Y);
        Assert.Equal(929.2f, point.Z);
    }

    [Fact]
    public void UiPointConvertsWithPwClassicScale()
    {
        // Кузнец: UI (563, 682) → мир (1610.0, 1320.0) по коэффициентам профиля 3.1.
        var npc = new JadeNpc("Кузнец Тан Цзянь", 563.0f, 682.0f);

        Assert.True(JadeEngine.TablePoint(npc, 100.0f, out Vec3 point, out bool exact));

        Assert.False(exact);
        Assert.Equal(1610.0f, point.X, 1);
        Assert.Equal(100.0f, point.Y);
        Assert.Equal(1320.0f, point.Z, 1);
    }

    [Fact]
    public void MissingCoordinatesHaveNoTablePoint()
    {
        Assert.False(JadeEngine.TablePoint(new JadeNpc("Без точки", 0.0f, 0.0f), 0.0f, out _));
        Assert.False(JadeEngine.TablePoint(null!, 0.0f, out _));
    }

    [Theory]
    [InlineData("Безумный камень", true)]
    [InlineData("Безумный камень - Сила пяти элементов", true)]
    [InlineData("Ценный камень - Лучшая награда", true)]
    [InlineData("Победить мобов", false)]
    [InlineData("", false)]
    public void JadeQuestIsRecognizedByName(string name, bool expected)
    {
        Assert.Equal(expected, JadeEngine.IsJadeQuestName(name));
    }

    [Fact]
    public void JournalNeedsActiveJadeCollection()
    {
        var jade = new QuestTarget(JadeIds.Tid(3, JadeColor.White), 1, 0);
        var active = new QuestInfo(7417, "Ценный камень - Сила пяти элементов", 7416,
            QuestGoals.Collect, 0, [], [jade]);
        var readyToDeliver = new QuestInfo(7417, "Сила пяти элементов", 7416,
            QuestGoals.Collect, 0, [], [jade with { Done = 1 }]);
        var wrongItems = new QuestInfo(7417, "Ценный камень - Сила пяти элементов", 7416,
            QuestGoals.Collect, 0, [], [new QuestTarget(1234, 5, 0)]);
        var wrapper = new QuestInfo(7417, "Ценный камень - Сила пяти элементов", 7416,
            QuestGoals.Parts, 0, [], []);
        var talk = new QuestInfo(7417, "Ценный камень - Сила пяти элементов", 7416,
            QuestGoals.Talk, 0, [], []);
        var reward = new QuestInfo(7418, "Ценный камень - Лучшая награда", 7416,
            QuestGoals.Talk, 0, [], []);

        Assert.True(JadeEngine.IsActiveJadeCollection(active));
        // Камни уже собраны — задание ещё активно и готово к сдаче.
        Assert.True(JadeEngine.IsActiveJadeCollection(readyToDeliver));
        Assert.False(JadeEngine.IsActiveJadeCollection(wrongItems));
        Assert.False(JadeEngine.IsActiveJadeCollection(wrapper));
        Assert.False(JadeEngine.IsActiveJadeCollection(talk));
        Assert.False(JadeEngine.IsActiveJadeCollection(reward));
    }

    [Fact]
    public void QuestWithoutProgressStillMatchesByName()
    {
        // Профиль не прочитал цели — имя остаётся единственным признаком (Verified=false).
        var quest = new QuestInfo(7417, "Безумный камень - Сила пяти элементов", 7416,
            QuestGoals.Collect, 0, [], []);

        Assert.True(JadeEngine.IsActiveJadeCollection(quest));
    }

    [Fact]
    public void BehaviorUsesAutomaticJadeRules()
    {
        var settings = new JadeSettings { StageMask = 7 };

        var behavior = new JadeBehavior(settings);
        Options options = behavior.OrchestratorOptions;

        Assert.Equal(7u, options.TxMask);
        // В окне настроек больше нет: все цвета, награда и котобаза — автоматически.
        Assert.Equal(0x1Fu, options.AllowedColorMask);
        Assert.True(options.ClaimReward);
        Assert.Equal(5, options.MarketRefreshMinutes);
        Assert.Equal(JadeIds.CreateDefaultMaxPriceByLevel(), options.MaxPriceByLevel);
        Assert.True(options.DirectBuy);
        Assert.True(options.PersistState);
        Assert.Equal(0, options.ServerDayOffsetHours);
    }

    [Fact]
    public void NegativeStageMaskKeepsAllBits()
    {
        var settings = new JadeSettings { StageMask = -1 };

        Assert.Equal(0xFFFFFFFFu, new JadeBehavior(settings).OrchestratorOptions.TxMask);
    }
}
