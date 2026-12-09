using Notes.Core.GameFiles;
using Notes.Core.Travel;

namespace Notes.Tests.Fakes;

/// <summary>
/// Местность для тестов мозга (<see cref="Notes.Core.Brain.BrainContext.Land"/>): настоящая <see cref="Land"/> на ровной земле,
/// с кирпичами и водой из <see cref="Notes.Tests.Travel.Bricks"/> (<c>Box</c>, <c>Ramp</c>, <c>Pool</c>).
/// </summary>
internal static class FakeLand
{
    /// <summary>Ровная земля на высоте <paramref name="ground"/>, вода (null — суша везде) и тела.</summary>
    public static Land Flat(float ground = 0, SceneWater? water = null, params ConvexBrush[] bodies) => new((_, _) => ground, bodies, water);
}
