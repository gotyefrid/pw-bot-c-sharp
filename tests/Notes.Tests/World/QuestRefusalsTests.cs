using Notes.Core.World;
using Xunit;

namespace Notes.Tests.World;

/// <summary>Причина «нельзя взять» по коду проверки игры — с подробностями из карточки.</summary>
public class QuestRefusalsTests
{
    private static readonly QuestCard Card = new(new QuestInfo(1340, "Загадка", 0, QuestGoals.Kill, 3725, [], []))
    {
        MinLevel = 39, NeedReputation = 5000, PreviousQuests = [27350], Classes = [3, 4], NeedItems = [new QuestTarget(35842, 1, null)],
    };

    [Theory]
    [InlineData(7u, "мал уровень: нужен 39")]
    [InlineData(15u, "не сданы предыдущие задания: 27350")]
    [InlineData(13u, "не тот класс: друид, оборотень")]
    [InlineData(9u, "нет нужных предметов: 35842 ×1")]
    [InlineData(18u, "подзадание: его выдаёт задание-родитель")]
    [InlineData(19u, "брать должен лидер группы")]
    [InlineData(22u, "игра не даёт (код 22)")]
    [InlineData(10u, "мало репутации: нужно 5000")]
    public void Code_with_card_details(uint code, string text) => Assert.Equal(text, QuestRefusals.Text(code, Card));

    [Fact]
    public void Allowed_has_no_reason_and_card_is_optional()
    {
        Assert.Null(QuestRefusals.Text(QuestRefusals.Allowed, Card));
        Assert.Equal("мал уровень", QuestRefusals.Text(7));
    }
}
