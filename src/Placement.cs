using System.Numerics;
using Meitou.Data.Gameplay.Construction;
using Meitou.Modding;

namespace Fiefdom;

/// <summary>
/// Building in a Fiefdom town: any furniture the game keeps indoors (shop counters, beds, ovens, benches, other mods' furniture too) may also
/// stand outdoors inside a Fiefdom town. Uses <see cref="ModContext.AddPlacementRule"/> directly (standard on MeitouClient 0.27.0+).
/// </summary>
static class Placement
{
    /// <summary>
    /// Registers the outdoor furniture placement waiver for Fiefdom towns.
    /// </summary>
    public static void Register(ModContext context)
    {
        context.AddPlacementRule(new PlacementRule
        {
            Waive = static (ask, failure) => MayStandOutdoors((int)failure, ask.Position, ask.Parent),
        });
        context.Log("furniture may stand outdoors in Fiefdom towns");
    }

    /// <summary>
    /// Whether the game's "must be placed inside a building" is lifted: for furniture standing outdoors inside a Fiefdom town. Asked on the
    /// interface's thread for each ghost, so it reads only the published view.
    /// </summary>
    public static bool MayStandOutdoors(int failure, Vector3 position, string? parent) =>
        MayStandOutdoors(failure, position, parent, FiefdomSystem.View.Areas);

    internal static bool MayStandOutdoors(int failure, Vector3 position, string? parent, IReadOnlyList<TownArea> areas)
    {
        if (failure != (int)PlacementFailure.MustBeInside || parent is not null) return false;

        var at = new Vector2(position.X, position.Z);
        foreach (var area in areas)
        {
            if (area.Town <= 0) continue;
            if (Vector2.DistanceSquared(at, area.Centre) <= area.Radius * area.Radius) return true;
        }

        return false;
    }
}
